using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;
using CognitiveRp.ModelGateway.Tokenizers;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record MockActorTurnBehavior(
    IReadOnlyList<string>? Chunks = null,
    string? FullText = null,
    TimeSpan ChunkDelay = default,
    string FinishReason = "stop",
    Exception? Fault = null,
    int FaultAfterChunkIndex = 0);

public sealed record MockPreCortexBehavior(
    string RawJson = "{}",
    TimeSpan Delay = default,
    Exception? Fault = null);

public sealed record MockStageRecord(
    int CallIndex,
    StagePayload Stage,
    ActorGenerationOptions Options,
    string PrefixText,
    string FullPromptText,
    int PromptTokens,
    int CachedPromptTokens,
    int CompletionTokens);

/// <summary>
/// Deterministic offline IModelGateway implementation for UnitTests and EvalSandbox:
/// - Records exact StagePayload snapshots and serialized prompt text
/// - Simulates per-PinSlotKey (or shared radix) KV prefix cache hits across turns & warmups
/// - Supports configurable response queues/delegates, chunk delays, Actor-first PreCortex preemption, and fault injection
/// </summary>
public sealed class MockModelGateway : IModelGateway
{
    private readonly ITokenCounter _tokenCounter;
    private readonly bool _sharePrefixAcrossSlots;
    private readonly JsonSerializerOptions? _preCortexJsonOptions;

    private readonly object _stateLock = new();
    private readonly List<MockStageRecord> _recordedStages = new();
    private readonly List<PreCortexPrompt> _recordedPreCortexPrompts = new();
    private readonly List<StagePayload> _recordedWarmups = new();

    private readonly Queue<MockActorTurnBehavior> _actorQueue = new();
    private readonly Queue<MockPreCortexBehavior> _preCortexQueue = new();
    private readonly Dictionary<string, string> _kvPrefixCache = new(StringComparer.Ordinal);

    private readonly object _preemptionLock = new();
    private CancellationTokenSource? _activePreCortexCts;
    private int _preCortexPreemptionCount;
    private int _actorCallCounter;

    public MockModelGateway(
        ITokenCounter? tokenCounter = null,
        bool sharePrefixAcrossSlots = false,
        JsonSerializerOptions? preCortexJsonOptions = null)
    {
        _tokenCounter = tokenCounter ?? FallbackTokenCounter.Instance;
        _sharePrefixAcrossSlots = sharePrefixAcrossSlots;
        _preCortexJsonOptions = preCortexJsonOptions;
    }

    public Func<StagePayload, ActorGenerationOptions, MockActorTurnBehavior>? ActorResponseFactory { get; set; }
    public Func<PreCortexPrompt, MockPreCortexBehavior>? PreCortexResponseFactory { get; set; }
    public string DefaultActorResponse { get; set; } = "……嗯，我知道了。";
    public string DefaultPreCortexJson { get; set; } = "{}";
    public int DefaultChunkCharSize { get; set; } = 6;
    public TimeSpan DefaultChunkDelay { get; set; } = TimeSpan.Zero;
    public TimeSpan DefaultPreCortexDelay { get; set; } = TimeSpan.Zero;
    public int PreemptionCount => Volatile.Read(ref _preCortexPreemptionCount);

    public IReadOnlyList<MockStageRecord> RecordedStages
    {
        get { lock (_stateLock) { return [.. _recordedStages]; } }
    }

    public IReadOnlyList<PreCortexPrompt> RecordedPreCortexPrompts
    {
        get { lock (_stateLock) { return [.. _recordedPreCortexPrompts]; } }
    }

    public IReadOnlyList<StagePayload> RecordedWarmups
    {
        get { lock (_stateLock) { return [.. _recordedWarmups]; } }
    }

    public void EnqueueActorResponse(string fullText, int? chunkSize = null, TimeSpan chunkDelay = default, string finishReason = "stop")
    {
        var chunks = SplitIntoChunks(fullText, chunkSize ?? DefaultChunkCharSize);
        lock (_stateLock)
        {
            _actorQueue.Enqueue(new MockActorTurnBehavior(chunks, fullText, chunkDelay, finishReason));
        }
    }

    public void EnqueueActorBehavior(MockActorTurnBehavior behavior)
    {
        ArgumentNullException.ThrowIfNull(behavior);
        lock (_stateLock)
        {
            _actorQueue.Enqueue(behavior);
        }
    }

    public void EnqueuePreCortexResponse(string rawJson, TimeSpan delay = default, Exception? fault = null)
    {
        lock (_stateLock)
        {
            _preCortexQueue.Enqueue(new MockPreCortexBehavior(rawJson, delay, fault));
        }
    }

    public void ClearRecorded()
    {
        lock (_stateLock)
        {
            _recordedStages.Clear();
            _recordedPreCortexPrompts.Clear();
            _recordedWarmups.Clear();
        }
    }

    public void ResetKvCache()
    {
        lock (_stateLock)
        {
            _kvPrefixCache.Clear();
        }
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        CancelActivePreCortex();

        string prefixText = BuildCanonicalText(stage, includeTier2: false);
        string fullPromptText = BuildCanonicalText(stage, includeTier2: true);
        string cacheKey = _sharePrefixAcrossSlots ? "__global__" : stage.PinSlotKey;

        int promptTokens = _tokenCounter.CountTokens(fullPromptText.AsSpan());
        int cachedTokens;
        MockActorTurnBehavior behavior;
        int callIndex;

        lock (_stateLock)
        {
            callIndex = ++_actorCallCounter;
            cachedTokens = ComputeCachedPrefixTokensLocked(cacheKey, fullPromptText);
            _kvPrefixCache[cacheKey] = fullPromptText;

            if (_actorQueue.Count > 0)
            {
                behavior = _actorQueue.Dequeue();
            }
            else if (ActorResponseFactory is not null)
            {
                behavior = ActorResponseFactory(stage, options);
            }
            else
            {
                behavior = new MockActorTurnBehavior(
                    SplitIntoChunks(DefaultActorResponse, DefaultChunkCharSize),
                    DefaultActorResponse,
                    DefaultChunkDelay);
            }
        }

        IReadOnlyList<string> chunks = behavior.Chunks
            ?? SplitIntoChunks(behavior.FullText ?? DefaultActorResponse, DefaultChunkCharSize);
        if (chunks.Count == 0)
        {
            chunks = [string.Empty];
        }

        string fullResponse = string.Concat(chunks);
        int completionTokens = _tokenCounter.CountTokens(fullResponse.AsSpan());

        lock (_stateLock)
        {
            _recordedStages.Add(new MockStageRecord(
                callIndex,
                stage,
                options,
                prefixText,
                fullPromptText,
                promptTokens,
                cachedTokens,
                completionTokens));
        }

        if (behavior.Fault is not null && behavior.FaultAfterChunkIndex <= 0)
        {
            throw behavior.Fault;
        }

        int emittedTokens = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (behavior.ChunkDelay > TimeSpan.Zero)
            {
                await Task.Delay(behavior.ChunkDelay, ct).ConfigureAwait(false);
            }

            if (behavior.Fault is not null && i >= behavior.FaultAfterChunkIndex)
            {
                throw behavior.Fault;
            }

            string delta = chunks[i];
            emittedTokens += _tokenCounter.CountTokens(delta.AsSpan());
            bool isLast = i == chunks.Count - 1;

            yield return new ActorStreamChunk(
                delta,
                IsCompleted: isLast,
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: isLast ? completionTokens : emittedTokens,
                FinishReason: isLast ? behavior.FinishReason : null);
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

        try
        {
            MockPreCortexBehavior behavior;
            lock (_stateLock)
            {
                _recordedPreCortexPrompts.Add(prompt);
                if (_preCortexQueue.Count > 0)
                {
                    behavior = _preCortexQueue.Dequeue();
                }
                else if (PreCortexResponseFactory is not null)
                {
                    behavior = PreCortexResponseFactory(prompt);
                }
                else
                {
                    behavior = new MockPreCortexBehavior(DefaultPreCortexJson, DefaultPreCortexDelay);
                }
            }

            if (behavior.Delay > TimeSpan.Zero)
            {
                await Task.Delay(behavior.Delay, linkedCts.Token).ConfigureAwait(false);
            }

            linkedCts.Token.ThrowIfCancellationRequested();

            if (behavior.Fault is not null)
            {
                throw behavior.Fault;
            }

            return behavior.RawJson;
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
        }
    }

    public async Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct)
    {
        string rawJson = await InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
        return StagePromptFormatter.DeserializePreCortexSchema<TSchema>(rawJson, _preCortexJsonOptions);
    }

    public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shadowPrefix);
        ct.ThrowIfCancellationRequested();

        string prefixText = BuildCanonicalText(shadowPrefix, includeTier2: false);
        string cacheKey = _sharePrefixAcrossSlots ? "__global__" : shadowPrefix.PinSlotKey;

        lock (_stateLock)
        {
            _recordedWarmups.Add(shadowPrefix);
            _kvPrefixCache[cacheKey] = prefixText;
        }

        return Task.CompletedTask;
    }

    private int ComputeCachedPrefixTokensLocked(string cacheKey, string fullPromptText)
    {
        if (!_kvPrefixCache.TryGetValue(cacheKey, out string? cachedText) || cachedText.Length == 0)
        {
            return 0;
        }

        int maxLen = Math.Min(cachedText.Length, fullPromptText.Length);
        int commonChars = 0;
        while (commonChars < maxLen && cachedText[commonChars] == fullPromptText[commonChars])
        {
            commonChars++;
        }

        if (commonChars == 0)
        {
            return 0;
        }

        return _tokenCounter.CountTokens(fullPromptText.AsSpan(0, commonChars));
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
            Interlocked.Increment(ref _preCortexPreemptionCount);
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore
            }
        }
    }

    private static string BuildCanonicalText(StagePayload stage, bool includeTier2)
    {
        var messages = StagePromptFormatter.BuildCanonicalChatMessages(stage, includeTier2);
        var sb = new StringBuilder(1024);
        foreach (var msg in messages)
        {
            sb.Append("<|").Append(msg.Role);
            if (!string.IsNullOrEmpty(msg.Name))
            {
                sb.Append(':').Append(msg.Name);
            }

            sb.Append("|>\n").Append(msg.Content).Append('\n');
        }

        return sb.ToString();
    }

    private static List<string> SplitIntoChunks(string text, int chunkSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        int step = Math.Max(1, chunkSize);
        var list = new List<string>((text.Length + step - 1) / step);
        for (int i = 0; i < text.Length; i += step)
        {
            list.Add(text.Substring(i, Math.Min(step, text.Length - i)));
        }

        return list;
    }
}
