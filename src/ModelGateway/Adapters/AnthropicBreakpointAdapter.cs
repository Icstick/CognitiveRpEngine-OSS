using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record AnthropicBreakpointOptions
{
    public Uri BaseUrl { get; init; } = new("https://api.anthropic.com");
    public string ActorModel { get; init; } = "claude-sonnet-4-20250514";
    public string PreCortexModel { get; init; } = "claude-haiku-4-20250514";
    public string? ApiKey { get; init; }
    public string AnthropicVersion { get; init; } = "2023-06-01";
    public JsonSerializerOptions? PreCortexJsonOptions { get; init; }
}

/// <summary>
/// Anthropic Messages API adapter (/v1/messages) with explicit BP#1..BP#4 cache_control breakpoints:
/// - BP#1: End of Tier-0 (system[0])
/// - BP#2: End of Tier-1a (system[1], when present)
/// - BP#3: T-4 boundary in Tier-1b history
/// - BP#4: End of CurrentUserPureMessage
/// - Tier-2 is placed after BP#4 with cache_control = null (never invalidates prefix cache)
/// - TTL: "1h" for Companion, "5m" for NarrativeRp (Theatre)
/// </summary>
public sealed class AnthropicBreakpointAdapter : IModelGateway, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly AnthropicBreakpointOptions _options;

    public AnthropicBreakpointAdapter(AnthropicBreakpointOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new AnthropicBreakpointOptions();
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
    }

    public static string ResolveTtl(EngineMode mode)
        => mode == EngineMode.Companion ? "1h" : "5m";

    public static AnthropicMessagesRequestDto BuildRequestDto(
        StagePayload stage,
        ActorGenerationOptions options,
        string model,
        bool stream = true,
        bool includeTier2 = true)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        string ttl = ResolveTtl(stage.Mode);
        var bp = new AnthropicCacheControlDto("ephemeral", ttl);

        var systemBlocks = new List<AnthropicContentBlockDto>(2);
        string tier0 = StagePromptFormatter.BuildTier0Text(stage);

        if (!string.IsNullOrEmpty(tier0))
        {
            systemBlocks.Add(new AnthropicContentBlockDto("text", tier0, bp)); // BP#1
        }

        string tier1a = StagePromptFormatter.BuildTier1aText(stage);

        if (!string.IsNullOrEmpty(tier1a))
        {
            systemBlocks.Add(new AnthropicContentBlockDto("text", tier1a, bp)); // BP#2
        }

        var messages = new List<AnthropicMessageDto>(stage.Tier1bHistory.Length + 1);
        int historyLen = stage.Tier1bHistory.Length;
        int bp3Index = historyLen >= 4 ? historyLen - 4 : historyLen - 1;

        for (int i = 0; i < historyLen; i++)
        {
            var msg = stage.Tier1bHistory[i];
            string role = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
            AnthropicCacheControlDto? blockBp = i == bp3Index ? bp : null; // BP#3 at T-4 boundary
            messages.Add(new AnthropicMessageDto(
                role,
                [new AnthropicContentBlockDto("text", msg.Content, blockBp)]));
        }

        // BP#4 on CurrentUserPureMessage; Tier-2 placed AFTER BP#4 with CacheControl = null
        var userBlocks = new List<AnthropicContentBlockDto>(2)
        {
            new("text", stage.CurrentUserPureMessage.Content, bp) // BP#4
        };

        if (includeTier2 && !string.IsNullOrEmpty(stage.Tier2EphemeralTailStage))
        {
            userBlocks.Add(new AnthropicContentBlockDto("text", stage.Tier2EphemeralTailStage, CacheControl: null));
        }

        messages.Add(new AnthropicMessageDto("user", userBlocks));

        return new AnthropicMessagesRequestDto(
            Model: model,
            MaxTokens: options.MaxTokens,
            Temperature: options.Temperature,
            TopP: options.TopP,
            Stream: stream,
            System: systemBlocks,
            Messages: messages);
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        var dto = BuildRequestDto(stage, options, _options.ActorModel, stream: true, includeTier2: true);
        using var request = CreateRequest(dto, useExtendedTtlHeader: stage.Mode == EngineMode.Companion);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        int inputTokens = 0;
        int cachedTokens = 0;
        int outputTokens = 0;
        string? stopReason = null;
        bool completedSent = false;

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> payloadSpan = line.AsSpan(5).Trim();
            if (payloadSpan.IsEmpty || payloadSpan.SequenceEqual("[DONE]"))
            {
                continue;
            }

            var ev = JsonSerializer.Deserialize(payloadSpan, ModelGatewayJsonContext.Default.AnthropicSseEventDto);
            if (ev is null)
            {
                continue;
            }

            if (ev.Message?.Usage is { } startUsage)
            {
                inputTokens = startUsage.InputTokens + startUsage.CacheCreationInputTokens + startUsage.CacheReadInputTokens;
                cachedTokens = startUsage.CacheReadInputTokens;
            }

            if (ev.Usage is { } deltaUsage)
            {
                outputTokens = deltaUsage.OutputTokens;
                if (deltaUsage.CacheReadInputTokens > 0)
                {
                    cachedTokens = deltaUsage.CacheReadInputTokens;
                }
            }

            if (string.Equals(ev.Type, "content_block_delta", StringComparison.Ordinal)
                && ev.Delta?.Text is { Length: > 0 } deltaText)
            {
                yield return new ActorStreamChunk(
                    deltaText,
                    IsCompleted: false,
                    PromptTokens: inputTokens,
                    CachedPromptTokens: cachedTokens,
                    CompletionTokens: outputTokens);
            }
            else if (string.Equals(ev.Type, "message_delta", StringComparison.Ordinal)
                && ev.Delta?.StopReason is { } sr)
            {
                stopReason = sr;
            }
            else if (string.Equals(ev.Type, "message_stop", StringComparison.Ordinal))
            {
                completedSent = true;
                yield return new ActorStreamChunk(
                    string.Empty,
                    IsCompleted: true,
                    PromptTokens: inputTokens,
                    CachedPromptTokens: cachedTokens,
                    CompletionTokens: outputTokens,
                    FinishReason: stopReason ?? "end_turn");
                yield break;
            }
        }

        if (!completedSent && !ct.IsCancellationRequested)
        {
            yield return new ActorStreamChunk(
                string.Empty,
                IsCompleted: true,
                PromptTokens: inputTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: outputTokens,
                FinishReason: stopReason ?? "end_turn");
        }
    }

    public async Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        string systemWithSchema = string.IsNullOrWhiteSpace(prompt.JsonSchemaDefinition)
            ? prompt.SystemInstruction
            : $"{prompt.SystemInstruction}\n\nRespond strictly with valid JSON matching schema '{prompt.JsonSchemaName}':\n{prompt.JsonSchemaDefinition}";

        float temp = Math.Clamp(prompt.Temperature, 0.0f, 1.5f);
        float topP = temp > 0.0f ? 0.95f : 1.0f;

        var dto = new AnthropicMessagesRequestDto(
            Model: _options.PreCortexModel,
            MaxTokens: prompt.MaxTokens,
            Temperature: temp,
            TopP: topP,
            Stream: false,
            System: [new AnthropicContentBlockDto("text", systemWithSchema)],
            Messages: [new AnthropicMessageDto("user", [new AnthropicContentBlockDto("text", prompt.UserPayload)])]);

        using var request = CreateRequest(dto, useExtendedTtlHeader: false);
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var respDto = await response.Content.ReadFromJsonAsync(
            ModelGatewayJsonContext.Default.AnthropicMessageResponseDto,
            ct).ConfigureAwait(false);

        return respDto?.Content is { Count: > 0 } ? respDto.Content[0].Text : "{}";
    }

    public async Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct)
    {
        string rawJson = await InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
        return StagePromptFormatter.DeserializePreCortexSchema<TSchema>(rawJson, _options.PreCortexJsonOptions);
    }

    public async Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shadowPrefix);

        var dto = BuildRequestDto(
            shadowPrefix,
            new ActorGenerationOptions(MaxTokens: 1, Temperature: 0.0f, TopP: 1.0f),
            _options.ActorModel,
            stream: false,
            includeTier2: false);

        using var request = CreateRequest(dto, useExtendedTtlHeader: shadowPrefix.Mode == EngineMode.Companion);
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateRequest(AnthropicMessagesRequestDto dto, bool useExtendedTtlHeader)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent(
                ModelGatewayJsonContext.SerializeDeterministic(dto, ModelGatewayJsonContext.Deterministic.AnthropicMessagesRequestDto),
                Encoding.UTF8,
                "application/json")
        };

        req.Headers.TryAddWithoutValidation("anthropic-version", _options.AnthropicVersion);
        if (useExtendedTtlHeader)
        {
            req.Headers.TryAddWithoutValidation("anthropic-beta", "extended-cache-ttl-2025-04-11");
        }

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            req.Headers.TryAddWithoutValidation("x-api-key", _options.ApiKey);
        }

        return req;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
