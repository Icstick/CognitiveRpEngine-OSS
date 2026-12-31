using System.Diagnostics;
using System.Runtime.CompilerServices;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;

namespace CognitiveRp.Workbench.Services;

public sealed record LlmUsageSummary(
    int WindowHours,
    long TotalCalls,
    long TotalPromptTokens,
    long TotalCachedTokens,
    long TotalCompletionTokens,
    double AverageCacheHitRate,
    double AverageLatencyMs,
    IReadOnlyList<LlmUsageByModelRow> ByModel);

public sealed record LlmUsageByModelRow(
    string GatewayKind,
    string ModelName,
    long Calls,
    long PromptTokens,
    long CachedTokens,
    long CompletionTokens,
    double CacheHitRate,
    double AverageLatencyMs);

/// <summary>
/// Decorator around any IModelGateway that records token counts, prompt-cache hit rates,
/// and latencies into SQLite llm_usage for token cost &amp; prefix-cache metering.
/// </summary>
public sealed class UsageMeteringModelGateway : IModelGateway
{
    private readonly IModelGateway _inner;
    private readonly SqliteSingleWriterActor _db;
    private readonly IClockProvider _clock;
    private readonly string _gatewayKind;
    private volatile string _actorModel;
    private volatile string _preCortexModel;

    public UsageMeteringModelGateway(
        IModelGateway inner,
        SqliteSingleWriterActor db,
        IClockProvider clock,
        string gatewayKind,
        string actorModel,
        string? preCortexModel = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _gatewayKind = string.IsNullOrWhiteSpace(gatewayKind) ? inner.GetType().Name : gatewayKind.Trim();
        _actorModel = string.IsNullOrWhiteSpace(actorModel) ? "default" : actorModel.Trim();
        _preCortexModel = string.IsNullOrWhiteSpace(preCortexModel) ? _actorModel : preCortexModel.Trim();
    }

    public IModelGateway InnerGateway => _inner;
    public string GatewayKind => _gatewayKind;
    public string ActorModel => _actorModel;
    public string PreCortexModel => _preCortexModel;

    public void UpdateModelLabels(string? actorModel, string? preCortexModel = null)
    {
        if (!string.IsNullOrWhiteSpace(actorModel))
        {
            _actorModel = actorModel.Trim();
        }
        if (!string.IsNullOrWhiteSpace(preCortexModel))
        {
            _preCortexModel = preCortexModel.Trim();
        }
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int promptTokens = 0;
        int cachedTokens = 0;
        int completionTokens = 0;
        string resolvedModel = _actorModel;

        try
        {
            await foreach (ActorStreamChunk chunk in _inner.StreamPureActorAsync(stage, options, ct).ConfigureAwait(false))
            {
                if (chunk.PromptTokens > 0) promptTokens = chunk.PromptTokens;
                if (chunk.CachedPromptTokens > 0) cachedTokens = chunk.CachedPromptTokens;
                if (chunk.CompletionTokens > 0) completionTokens = chunk.CompletionTokens;
                if (!string.IsNullOrWhiteSpace(chunk.ResolvedModelName)) resolvedModel = chunk.ResolvedModelName;
                yield return chunk;
            }
        }
        finally
        {
            sw.Stop();
            await RecordUsageSafeAsync(
                resolvedModel,
                "actor_stream",
                promptTokens,
                cachedTokens,
                completionTokens,
                sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
        }
    }

    public async Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string raw = await _inner.InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
        sw.Stop();

        int estPrompt = Math.Max(1, (prompt.SystemInstruction.Length + prompt.UserPayload.Length) / 2);
        int estComp = Math.Max(1, raw.Length / 2);
        string callKind = string.Equals(prompt.JsonSchemaName, CloudGroupAirPlanner.PreCortexSchemaName, StringComparison.Ordinal)
            ? "group_planner"
            : "precortex_raw";
        string effectiveModel = !string.IsNullOrWhiteSpace(prompt.ModelOverride)
            ? prompt.ModelOverride.Trim()
            : _preCortexModel;
        await RecordUsageSafeAsync(effectiveModel, callKind, estPrompt, 0, estComp, sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
        return raw;
    }

    public async Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        TSchema result = await _inner.InvokePreCortexStructuredAsync<TSchema>(prompt, ct).ConfigureAwait(false);
        sw.Stop();

        int estPrompt = Math.Max(1, (prompt.SystemInstruction.Length + prompt.UserPayload.Length) / 2);
        string effectiveModel = !string.IsNullOrWhiteSpace(prompt.ModelOverride)
            ? prompt.ModelOverride.Trim()
            : _preCortexModel;
        await RecordUsageSafeAsync(effectiveModel, "precortex_structured", estPrompt, 0, 0, sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
        return result;
    }

    public async Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await _inner.WarmUpStagePrefixAsync(shadowPrefix, ct).ConfigureAwait(false);
        sw.Stop();

        await RecordUsageSafeAsync(_actorModel, "prefix_warmup", 0, 0, 1, sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
    }

    public Task RecordAuxiliaryUsageAsync(
        string modelName,
        string callKind,
        int promptTokens,
        int cachedTokens,
        int completionTokens,
        double latencyMs) =>
        RecordUsageSafeAsync(modelName, callKind, promptTokens, cachedTokens, completionTokens, latencyMs);

    public LlmUsageSummary GetUsageSummary(int windowHours = 24)
    {
        int clampedHours = Math.Clamp(windowHours, 1, 24 * 90);
        double cutoffTs = _clock.CurrentWallUnixSeconds - (clampedHours * 3600.0);

        using var conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT gateway_kind,
                   model_name,
                   COUNT(*) AS calls,
                   COALESCE(SUM(prompt_tokens), 0) AS prompt_tokens,
                   COALESCE(SUM(cached_tokens), 0) AS cached_tokens,
                   COALESCE(SUM(completion_tokens), 0) AS completion_tokens,
                   COALESCE(AVG(latency_ms), 0.0) AS avg_latency_ms
            FROM llm_usage
            WHERE wall_ts >= @cutoff
            GROUP BY gateway_kind, model_name
            ORDER BY calls DESC, model_name ASC;
            """;
        cmd.Parameters.AddWithValue("@cutoff", cutoffTs);

        var rows = new List<LlmUsageByModelRow>();
        long totalCalls = 0;
        long totalPrompt = 0;
        long totalCached = 0;
        long totalComp = 0;
        double weightedLatency = 0.0;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string gw = reader.GetString(0);
            string model = reader.GetString(1);
            long calls = reader.GetInt64(2);
            long prompt = reader.GetInt64(3);
            long cached = reader.GetInt64(4);
            long comp = reader.GetInt64(5);
            double avgLat = reader.GetDouble(6);
            double hitRate = prompt > 0 ? Math.Round(cached / (double)prompt, 4) : 0.0;

            rows.Add(new LlmUsageByModelRow(
                gw,
                model,
                calls,
                prompt,
                cached,
                comp,
                hitRate,
                Math.Round(avgLat, 2)));

            totalCalls += calls;
            totalPrompt += prompt;
            totalCached += cached;
            totalComp += comp;
            weightedLatency += avgLat * calls;
        }

        double overallHit = totalPrompt > 0 ? Math.Round(totalCached / (double)totalPrompt, 4) : 0.0;
        double overallLat = totalCalls > 0 ? Math.Round(weightedLatency / totalCalls, 2) : 0.0;

        return new LlmUsageSummary(
            WindowHours: clampedHours,
            TotalCalls: totalCalls,
            TotalPromptTokens: totalPrompt,
            TotalCachedTokens: totalCached,
            TotalCompletionTokens: totalComp,
            AverageCacheHitRate: overallHit,
            AverageLatencyMs: overallLat,
            ByModel: rows);
    }

    private async Task RecordUsageSafeAsync(
        string modelName,
        string callKind,
        int promptTokens,
        int cachedTokens,
        int completionTokens,
        double latencyMs)
    {
        double ts = _clock.CurrentWallUnixSeconds;
        double hitRate = promptTokens > 0 ? Math.Clamp(cachedTokens / (double)promptTokens, 0.0, 1.0) : 0.0;
        try
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO llm_usage (
                        wall_ts, gateway_kind, model_name, call_kind,
                        prompt_tokens, cached_tokens, completion_tokens,
                        cache_hit_rate, latency_ms
                    ) VALUES (
                        @ts, @gw, @model, @kind,
                        @prompt, @cached, @comp,
                        @hit, @lat
                    );
                    """;
                cmd.Parameters.AddWithValue("@ts", ts);
                cmd.Parameters.AddWithValue("@gw", _gatewayKind);
                cmd.Parameters.AddWithValue("@model", modelName);
                cmd.Parameters.AddWithValue("@kind", callKind);
                cmd.Parameters.AddWithValue("@prompt", promptTokens);
                cmd.Parameters.AddWithValue("@cached", cachedTokens);
                cmd.Parameters.AddWithValue("@comp", completionTokens);
                cmd.Parameters.AddWithValue("@hit", hitRate);
                cmd.Parameters.AddWithValue("@lat", Math.Round(latencyMs, 2));
                cmd.ExecuteNonQuery();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Usage metering must never break live inference turns.
        }
    }
}
