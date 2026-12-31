using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record LlamaCppSlotOptions
{
    public Uri BaseUrl { get; init; } = new("http://127.0.0.1:8080");
    public string ModelName { get; init; } = "local-actor";
    public ImmutableArray<int> ActorSlotIds { get; init; } = [0, 1, 2, 3];
    public int PreCortexSlotId { get; init; } = 4;
    public int PreCortexMaxContext { get; init; } = 4096;
    public IReadOnlyDictionary<string, int>? LoraAdapterIdMap { get; init; }
    public JsonSerializerOptions? PreCortexJsonOptions { get; init; }
}

/// <summary>
/// llama-server multi-slot KV-pinned adapter:
/// - Parameterized ActorSlotIds [0..K-1] managed via LRU by PinSlotKey
/// - Dedicated PreCortexSlotId = K (lora: [], n_ctx <= 4096, json_schema / GBNF)
/// - Actor-First GPU Preemption (cancels active PreCortex CTS immediately)
/// - LoRA Slot Isolation (sends POST /slots/{id}?action=erase on PinSlotKey mismatch/eviction)
/// </summary>
public sealed class LlamaCppSlotAdapter : IModelGateway, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly LlamaCppSlotOptions _options;

    private readonly object _poolLock = new();
    private readonly Dictionary<int, string?> _slotKeyMap = new();
    private readonly LinkedList<int> _lruOrder = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = new();
    private readonly Dictionary<int, SemaphoreSlim> _slotLocks = new();
    private readonly SemaphoreSlim _preCortexLock = new(1, 1);

    private readonly object _preemptionLock = new();
    private CancellationTokenSource? _activePreCortexCts;

    private int _eraseCount;
    private int _preemptionCount;

    public LlamaCppSlotAdapter(LlamaCppSlotOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new LlamaCppSlotOptions();
        if (_options.ActorSlotIds.IsDefaultOrEmpty)
        {
            throw new ArgumentException("ActorSlotIds must contain at least one slot.", nameof(options));
        }

        if (_options.ActorSlotIds.Contains(_options.PreCortexSlotId))
        {
            throw new ArgumentException("PreCortexSlotId must be disjoint from ActorSlotIds.", nameof(options));
        }

        if (httpClient is null)
        {
            _httpClient = new HttpClient { BaseAddress = _options.BaseUrl };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            if (_httpClient.BaseAddress is null)
            {
                _httpClient.BaseAddress = _options.BaseUrl;
            }
        }

        foreach (int slotId in _options.ActorSlotIds)
        {
            _slotKeyMap[slotId] = null;
            var node = _lruOrder.AddLast(slotId);
            _lruNodes[slotId] = node;
            _slotLocks[slotId] = new SemaphoreSlim(1, 1);
        }
    }

    public int EraseCount => Volatile.Read(ref _eraseCount);
    public int PreemptionCount => Volatile.Read(ref _preemptionCount);

    public bool IsPreCortexActive
    {
        get
        {
            lock (_preemptionLock)
            {
                return _activePreCortexCts is not null;
            }
        }
    }

    public IReadOnlyDictionary<int, string?> GetSlotKeyMapSnapshot()
    {
        lock (_poolLock)
        {
            return new Dictionary<int, string?>(_slotKeyMap);
        }
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        // Actor-First GPU Preemption: immediately cancel any in-flight PreCortex work
        CancelActivePreCortex();

        (int slotId, SemaphoreSlim slotLock) = await AcquireActorSlotAsync(stage.PinSlotKey, ct).ConfigureAwait(false);
        try
        {
            var messages = StagePromptFormatter.BuildCanonicalChatMessages(stage, includeTier2: true);
            var lora = ResolveLoraSpecs(stage.ActiveLoraAdapterId);

            var requestDto = new ChatCompletionRequestDto(
                Model: _options.ModelName,
                Messages: messages,
                MaxTokens: options.MaxTokens,
                Temperature: options.Temperature,
                TopP: options.TopP,
                Stream: true,
                StreamOptions: new StreamOptionsDto(IncludeUsage: true),
                ResponseFormat: new ResponseFormatDto("text"),
                CachePrompt: true,
                IdSlot: slotId,
                Lora: lora);

            using var content = new StringContent(
                ModelGatewayJsonContext.SerializeDeterministic(requestDto, ModelGatewayJsonContext.Deterministic.ChatCompletionRequestDto),
                Encoding.UTF8,
                "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = content
            };

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await foreach (var chunk in StagePromptFormatter.ReadOpenAiSseAsync(response, ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        finally
        {
            slotLock.Release();
        }
    }

    public async Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        CancellationTokenSource linkedCts;
        lock (_preemptionLock)
        {
            if (_activePreCortexCts is not null)
            {
                _activePreCortexCts.Cancel();
                _activePreCortexCts.Dispose();
                _activePreCortexCts = null;
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activePreCortexCts = linkedCts;
        }

        await _preCortexLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            string trimmedSchema = prompt.JsonSchemaDefinition.TrimStart();
            bool isJsonSchema = trimmedSchema.StartsWith('{');

            ResponseFormatDto? responseFormat = isJsonSchema
                ? new ResponseFormatDto(
                    "json_schema",
                    new JsonSchemaSpecDto(
                        prompt.JsonSchemaName,
                        Strict: true,
                        StagePromptFormatter.ParseSchemaOrObject(prompt.JsonSchemaDefinition)))
                : null;

            string? grammar = !isJsonSchema && !string.IsNullOrWhiteSpace(prompt.JsonSchemaDefinition)
                ? prompt.JsonSchemaDefinition
                : null;

            float temp = Math.Clamp(prompt.Temperature, 0.0f, 1.5f);
            float topP = temp > 0.0f ? 0.95f : 1.0f;

            var requestDto = new ChatCompletionRequestDto(
                Model: _options.ModelName,
                Messages: StagePromptFormatter.BuildPreCortexMessages(prompt),
                MaxTokens: prompt.MaxTokens,
                Temperature: temp,
                TopP: topP,
                Stream: false,
                ResponseFormat: responseFormat,
                CachePrompt: false,
                IdSlot: _options.PreCortexSlotId,
                NCtx: Math.Clamp(_options.PreCortexMaxContext, 256, 4096),
                Lora: Array.Empty<LlamaLoraSpecDto>(),
                Grammar: grammar);

            using var content = new StringContent(
                ModelGatewayJsonContext.SerializeDeterministic(requestDto, ModelGatewayJsonContext.Deterministic.ChatCompletionRequestDto),
                Encoding.UTF8,
                "application/json");

            using var response = await _httpClient.PostAsync(
                "/v1/chat/completions",
                content,
                linkedCts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var dto = await response.Content.ReadFromJsonAsync(
                ModelGatewayJsonContext.Default.ChatCompletionResponseDto,
                linkedCts.Token).ConfigureAwait(false);

            return dto?.Choices is { Count: > 0 }
                ? dto.Choices[0].Message?.Content ?? dto.Choices[0].Delta?.Content ?? "{}"
                : "{}";
        }
        finally
        {
            lock (_preemptionLock)
            {
                if (ReferenceEquals(_activePreCortexCts, linkedCts))
                {
                    _activePreCortexCts = null;
                }
            }

            linkedCts.Dispose();
            _preCortexLock.Release();
        }
    }

    public async Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct)
    {
        string rawJson = await InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
        return StagePromptFormatter.DeserializePreCortexSchema<TSchema>(rawJson, _options.PreCortexJsonOptions);
    }

    public async Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shadowPrefix);

        (int slotId, SemaphoreSlim slotLock) = await AcquireActorSlotAsync(shadowPrefix.PinSlotKey, ct).ConfigureAwait(false);
        try
        {
            var messages = StagePromptFormatter.BuildCanonicalChatMessages(shadowPrefix, includeTier2: false);
            var lora = ResolveLoraSpecs(shadowPrefix.ActiveLoraAdapterId);

            var requestDto = new ChatCompletionRequestDto(
                Model: _options.ModelName,
                Messages: messages,
                MaxTokens: 0,
                Temperature: 0.0f,
                TopP: 1.0f,
                Stream: false,
                CachePrompt: true,
                IdSlot: slotId,
                Lora: lora);

            using var content = new StringContent(
                ModelGatewayJsonContext.SerializeDeterministic(requestDto, ModelGatewayJsonContext.Deterministic.ChatCompletionRequestDto),
                Encoding.UTF8,
                "application/json");

            using var response = await _httpClient.PostAsync("/v1/chat/completions", content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        finally
        {
            slotLock.Release();
        }
    }

    private void CancelActivePreCortex()
    {
        CancellationTokenSource? toCancel;
        lock (_preemptionLock)
        {
            toCancel = _activePreCortexCts;
            _activePreCortexCts = null;
        }

        if (toCancel is not null)
        {
            Interlocked.Increment(ref _preemptionCount);
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completing task
            }
        }
    }

    private async Task<(int SlotId, SemaphoreSlim SlotLock)> AcquireActorSlotAsync(string pinSlotKey, CancellationToken ct)
    {
        int selectedSlot;

        lock (_poolLock)
        {
            int? hitSlot = null;
            foreach (var kv in _slotKeyMap)
            {
                if (string.Equals(kv.Value, pinSlotKey, StringComparison.Ordinal))
                {
                    hitSlot = kv.Key;
                    break;
                }
            }

            if (hitSlot is { } hit)
            {
                selectedSlot = hit;
            }
            else
            {
                int? freeSlot = null;
                foreach (int candidate in _lruOrder)
                {
                    if (_slotKeyMap[candidate] is null)
                    {
                        freeSlot = candidate;
                        break;
                    }
                }

                selectedSlot = freeSlot ?? _lruOrder.Last!.Value;
            }

            // Touch MRU so concurrent misses spread across slots, but NEVER overwrite
            // _slotKeyMap[selectedSlot] until slotLock + any required EraseSlotAsync succeed.
            TouchMruLocked(selectedSlot);
        }

        var slotLock = _slotLocks[selectedSlot];
        await slotLock.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            bool needsErase;
            lock (_poolLock)
            {
                string? currentKey = _slotKeyMap[selectedSlot];
                if (string.Equals(currentKey, pinSlotKey, StringComparison.Ordinal))
                {
                    TouchMruLocked(selectedSlot);
                    return (selectedSlot, slotLock);
                }

                needsErase = currentKey is not null;
                if (!needsErase)
                {
                    _slotKeyMap[selectedSlot] = pinSlotKey;
                    TouchMruLocked(selectedSlot);
                    return (selectedSlot, slotLock);
                }
            }

            // Keep _slotKeyMap[selectedSlot] at its previous key until EraseSlotAsync succeeds
            // so cancellation or HTTP failure never poisons _slotKeyMap with pinSlotKey.
            await EraseSlotAsync(selectedSlot, ct).ConfigureAwait(false);

            lock (_poolLock)
            {
                _slotKeyMap[selectedSlot] = pinSlotKey;
                TouchMruLocked(selectedSlot);
            }

            return (selectedSlot, slotLock);
        }
        catch
        {
            slotLock.Release();
            throw;
        }
    }

    private void TouchMruLocked(int slotId)
    {
        var node = _lruNodes[slotId];
        if (!ReferenceEquals(_lruOrder.First, node))
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
    }

    private async Task EraseSlotAsync(int slotId, CancellationToken ct)
    {
        using var response = await _httpClient.PostAsync(
            $"/slots/{slotId}?action=erase",
            content: null,
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Interlocked.Increment(ref _eraseCount);
    }

    private IReadOnlyList<LlamaLoraSpecDto> ResolveLoraSpecs(string? activeLoraAdapterId)
    {
        if (string.IsNullOrWhiteSpace(activeLoraAdapterId))
        {
            return Array.Empty<LlamaLoraSpecDto>();
        }

        if (_options.LoraAdapterIdMap is not null && _options.LoraAdapterIdMap.TryGetValue(activeLoraAdapterId, out int mappedId))
        {
            return [new LlamaLoraSpecDto(mappedId, 1.0f)];
        }

        if (int.TryParse(activeLoraAdapterId, out int parsedId))
        {
            return [new LlamaLoraSpecDto(parsedId, 1.0f)];
        }

        return Array.Empty<LlamaLoraSpecDto>();
    }

    public void Dispose()
    {
        CancelActivePreCortex();
        foreach (var sem in _slotLocks.Values)
        {
            sem.Dispose();
        }

        _preCortexLock.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
