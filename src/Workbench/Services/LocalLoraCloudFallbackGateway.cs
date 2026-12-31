using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.Workbench.Services;

public sealed record LocalLoraFallbackStats(
    string LocalBaseUrl,
    int LocalLoraId,
    string CloudFallbackModel,
    long LocalAttemptCount,
    long LocalSuccessCount,
    long CloudFallbackCount,
    string? LastFallbackReason,
    int LocalPlannerLoraId = 1,
    long PlannerAttemptCount = 0,
    long PlannerWaitCount = 0,
    long PlannerReplyCount = 0);

public sealed record LocalLoraCloudFallbackOptions
{
    public Uri LocalBaseUrl { get; init; } = new("http://127.0.0.1:8089");
    public int LocalLoraId { get; init; } = 0;
    public int LocalPlannerLoraId { get; init; } = 1;
    public int LocalMaxContextChars { get; init; } = 2400;
    public int LocalMaxTokens { get; init; } = 128;
    public float RepeatPenalty { get; init; } = 1.15f;
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(18);
    public TimeSpan UpstreamTimeout { get; init; } = TimeSpan.FromSeconds(35);
    public string BotDisplayName { get; init; } = "千寻";
    public string? CustomReplyerSystemPrompt { get; init; }
    public string? CustomPlannerSystemPrompt { get; init; }
}

/// <summary>
/// Dual-tier inference gateway:
/// - Primary: local llama-server (127.0.0.1:8089) running a quantized small model + character Replyer LoRA (lora id=0),
///   strictly aligned to its fine-tuned system prompt and [群聊 G1 最近消息] sliding-window format,
///   with repeat_penalty=1.15, transcript stop tokens, and multi-line speaker unpacking.
/// - Cloud Fallback: DeepSeekPrefixAdapter (or OpenAI-compatible cloud endpoint)
///   automatically triggered on identity/memory-recall queries, repetition against recent turns,
///   transcript/echo leaks, context overflow, busy lock, timeout, or upstream errors.
/// </summary>
public sealed partial class LocalLoraCloudFallbackGateway : IModelGateway, IGroupAirPlanner, IDisposable
{
    private string BuildDefaultReplyerSystemPrompt() =>
        $"你是伴侣型对话角色「{_options.BotDisplayName}」，过着安静有生活感的日常，白天做些手作、看书或散步，晚上和熟人聊天。" +
        "你的底色安静温柔，说话短促自然。请严格遵守：" +
        "不用任何括号动作或心理描写，绝不使用 Emoji、颜文字或生硬的说教口吻；" +
        "像手机聊天一样简短自然，通常一两句短话即可，多条连续气泡请用换行分隔。";

    private string BuildDefaultPlannerSystemPrompt() =>
        $"你是群聊成员「{_options.BotDisplayName}」的发言决策器（Planner）。" +
        $"请根据最近的群聊上下文判断是否需要由{_options.BotDisplayName}发言，以及针对哪条消息回复。" +
        "严格只输出一行紧凑 JSON，不要任何解释、Markdown 或多余字符：\n" +
        "- 不发言时输出：{\"action\":\"wait\"}\n" +
        "- 需要回复时输出：{\"action\":\"reply\",\"msg_id\":\"mX\"}（mX 为窗口中要回应的消息编号；若针对整体话题则填 \"latest\"）";

    private string PlannerSystemPrompt =>
        string.IsNullOrWhiteSpace(_options.CustomPlannerSystemPrompt)
            ? BuildDefaultPlannerSystemPrompt()
            : _options.CustomPlannerSystemPrompt!;

    private string ReplyerSystemPrompt =>
        string.IsNullOrWhiteSpace(_options.CustomReplyerSystemPrompt)
            ? BuildDefaultReplyerSystemPrompt()
            : _options.CustomReplyerSystemPrompt!;

    private static readonly JsonSerializerOptions LocalJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] IdentityOrMemoryTriggers =
    [
        "我是谁", "我是哪个", "我是哪位", "认得我", "认识我吗",
        "记得我", "还记得", "忘了吗", "忘了我", "上次说",
        "答应过", "答应我", "约好", "你还记不记得"
    ];

    private static readonly string[] NonSpeakerBracketPrefixes =
    [
        "引用", "图片", "表情", "动画表情", "语音", "视频", "文件", "转发消息", "回复"
    ];

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"^[（(].*[）)]$", RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex PureParenRegex();

    [GeneratedRegex(@"^\[(?:m\d+|群聊|私聊|指令)", RegexOptions.Compiled)]
    private static partial Regex TranscriptLeakRegex();

    private readonly LocalLoraCloudFallbackOptions _options;
    private readonly HttpClient _localHttp;
    private readonly bool _ownsLocalHttp;
    private readonly IModelGateway _cloudFallback;
    private readonly string _cloudModelName;
    private readonly SemaphoreSlim _localLock = new(1, 1);

    private long _localAttempts;
    private long _localSuccesses;
    private long _cloudFallbacks;
    private long _plannerAttempts;
    private long _plannerWaits;
    private long _plannerReplies;
    private volatile string? _lastFallbackReason;

    public Func<string, string, int, int, int, double, Task>? OnAuxiliaryUsage { get; set; }

    public LocalLoraCloudFallbackGateway(
        LocalLoraCloudFallbackOptions options,
        IModelGateway cloudFallback,
        string cloudModelName = "deepseek-v4-flash",
        HttpClient? localHttpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cloudFallback = cloudFallback ?? throw new ArgumentNullException(nameof(cloudFallback));
        _cloudModelName = string.IsNullOrWhiteSpace(cloudModelName) ? "deepseek-v4-flash" : cloudModelName.Trim();

        if (localHttpClient is null)
        {
            _localHttp = new HttpClient
            {
                BaseAddress = _options.LocalBaseUrl,
                Timeout = _options.UpstreamTimeout
            };
            _ownsLocalHttp = true;
        }
        else
        {
            _localHttp = localHttpClient;
            if (_localHttp.BaseAddress is null)
            {
                _localHttp.BaseAddress = _options.LocalBaseUrl;
            }
        }
    }

    public LocalLoraFallbackStats GetStats() => new(
        LocalBaseUrl: _options.LocalBaseUrl.ToString(),
        LocalLoraId: _options.LocalLoraId,
        CloudFallbackModel: _cloudModelName,
        LocalAttemptCount: Interlocked.Read(ref _localAttempts),
        LocalSuccessCount: Interlocked.Read(ref _localSuccesses),
        CloudFallbackCount: Interlocked.Read(ref _cloudFallbacks),
        LastFallbackReason: _lastFallbackReason,
        LocalPlannerLoraId: _options.LocalPlannerLoraId,
        PlannerAttemptCount: Interlocked.Read(ref _plannerAttempts),
        PlannerWaitCount: Interlocked.Read(ref _plannerWaits),
        PlannerReplyCount: Interlocked.Read(ref _plannerReplies));

    /// <summary>
    /// Stage-2 Group Air-Reading via local llama-server lora_id=1 (character planner LoRA).
    /// Shares _localLock with Replyer (lora_id=0) to respect --parallel 1 cleanly with zero API cost.
    /// </summary>
    public async Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        CancellationToken ct = default)
    {
        if (recentWindow is null || recentWindow.Count == 0)
        {
            return null;
        }

        Interlocked.Increment(ref _plannerAttempts);
        var window = recentWindow.Count <= 12
            ? recentWindow
            : recentWindow.Skip(recentWindow.Count - 12).ToArray();

        var realToAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasInfo = new Dictionary<string, GroupPlannerWindowItem>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(512);
        sb.AppendLine("[群聊 G1 最近消息]");

        GroupPlannerWindowItem? lastNonSelf = null;
        for (int i = 0; i < window.Count; i++)
        {
            GroupPlannerWindowItem item = window[i];
            string alias = $"m{i + 1}";
            if (!string.IsNullOrWhiteSpace(item.MessageId))
            {
                realToAlias[item.MessageId] = alias;
            }
            if (!item.IsSelf)
            {
                lastNonSelf = item;
            }

            var tags = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(item.ReplyToMessageId) &&
                realToAlias.TryGetValue(item.ReplyToMessageId, out string? quotedAlias))
            {
                tags.Add($"[回复 {quotedAlias}]");
            }
            if (!item.IsSelf && item.ExplicitAtBot)
            {
                tags.Add($"[@{_options.BotDisplayName}]");
            }

            string tagStr = tags.Count > 0 ? " " + string.Join(' ', tags) : string.Empty;
            string speaker = item.IsSelf ? _options.BotDisplayName : item.Speaker;
            sb.Append('[').Append(alias).Append("] ")
              .Append(speaker).Append(tagStr).Append(": ")
              .AppendLine(TruncateLine(item.Body, 160));
            aliasInfo[alias] = item;
        }
        sb.AppendLine();
        sb.Append("请判断是否回复并输出JSON：");

        bool acquired = false;
        try
        {
            acquired = await _localLock.WaitAsync(_options.LockTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        if (!acquired)
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var payload = new
            {
                model = "qwen3-4b",
                messages = new[]
                {
                    new { role = "system", content = PlannerSystemPrompt },
                    new { role = "user", content = sb.ToString() }
                },
                max_tokens = 48,
                temperature = 0.0f,
                top_p = 1.0f,
                stop = new[] { "<|im_end|>", "<|endoftext|>", "\n" },
                cache_prompt = true,
                lora = new[] { new { id = _options.LocalPlannerLoraId, scale = 1.0f } }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, LocalJsonOptions), Encoding.UTF8, "application/json")
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            using HttpResponseMessage resp = await _localHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            ChatCompletionResponseDto? dto = await resp.Content.ReadFromJsonAsync(
                ModelGatewayJsonContext.Default.ChatCompletionResponseDto,
                timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            int promptTokens = dto?.Usage?.PromptTokens ?? 0;
            int cachedTokens = dto?.Usage?.PromptCacheHitTokens
                ?? dto?.Usage?.PromptTokensDetails?.CachedTokens
                ?? 0;
            int completionTokens = dto?.Usage?.CompletionTokens ?? 0;

            if (OnAuxiliaryUsage is not null)
            {
                await OnAuxiliaryUsage(
                    $"qwen3-4b-lora-{_options.LocalPlannerLoraId}",
                    "group_planner",
                    promptTokens,
                    cachedTokens,
                    completionTokens,
                    sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
            }

            string raw = dto?.Choices is { Count: > 0 }
                ? dto.Choices[0].Message?.Content ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string cleaned = ThinkBlockRegex().Replace(raw, string.Empty);
            int imEnd = cleaned.IndexOf("<|im_end|>", StringComparison.Ordinal);
            if (imEnd >= 0) cleaned = cleaned[..imEnd];
            int eot = cleaned.IndexOf("<|endoftext|>", StringComparison.Ordinal);
            if (eot >= 0) cleaned = cleaned[..eot];
            cleaned = cleaned.Trim();

            using JsonDocument jsonDoc = JsonDocument.Parse(cleaned);
            if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string action = jsonDoc.RootElement.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
                ? (actEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;

            if (action == "wait")
            {
                Interlocked.Increment(ref _plannerWaits);
                return new GroupPlannerDecision(
                    ShouldReply: false,
                    TargetMessageId: null,
                    TargetSpeaker: null,
                    TargetBody: null,
                    Reason: "planner_wait",
                    PromptTokens: promptTokens,
                    CachedTokens: cachedTokens,
                    CompletionTokens: completionTokens,
                    LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            if (action == "reply")
            {
                Interlocked.Increment(ref _plannerReplies);
                string rawMid = jsonDoc.RootElement.TryGetProperty("msg_id", out var midEl) && midEl.ValueKind == JsonValueKind.String
                    ? (midEl.GetString() ?? string.Empty).Trim()
                    : "latest";

                GroupPlannerWindowItem? chosen = null;
                if (!string.Equals(rawMid, "latest", StringComparison.OrdinalIgnoreCase) &&
                    aliasInfo.TryGetValue(rawMid, out var matched) &&
                    !matched.IsSelf)
                {
                    chosen = matched;
                }
                chosen ??= lastNonSelf ?? window[^1];

                return new GroupPlannerDecision(
                    ShouldReply: true,
                    TargetMessageId: string.IsNullOrWhiteSpace(chosen.MessageId) ? null : chosen.MessageId,
                    TargetSpeaker: chosen.Speaker,
                    TargetBody: chosen.Body,
                    Reason: $"planner_reply:{rawMid}",
                    PromptTokens: promptTokens,
                    CachedTokens: cachedTokens,
                    CompletionTokens: completionTokens,
                    LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _localLock.Release();
        }
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        Interlocked.Increment(ref _localAttempts);
        (ActorStreamChunk? localChunk, string? fallbackReason) = await TryInvokeLocalLoraAsync(stage, options, ct).ConfigureAwait(false);

        if (localChunk is not null)
        {
            Interlocked.Increment(ref _localSuccesses);
            yield return localChunk;
            yield break;
        }

        Interlocked.Increment(ref _cloudFallbacks);
        _lastFallbackReason = fallbackReason ?? "unknown";

        await foreach (ActorStreamChunk chunk in _cloudFallback.StreamPureActorAsync(stage, options, ct).ConfigureAwait(false))
        {
            yield return chunk.ResolvedModelName is null
                ? chunk with { ResolvedModelName = _cloudModelName }
                : chunk;
        }
    }

    public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct) =>
        _cloudFallback.InvokePreCortexRawJsonAsync(prompt, ct);

    public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct) =>
        _cloudFallback.InvokePreCortexStructuredAsync<TSchema>(prompt, ct);

    public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct) =>
        _cloudFallback.WarmUpStagePrefixAsync(shadowPrefix, ct);

    private async Task<(ActorStreamChunk? Chunk, string? FallbackReason)> TryInvokeLocalLoraAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        CancellationToken ct)
    {
        if (stage.ImageUrls is { Length: > 0 })
        {
            return (null, "multimodal_image");
        }

        string currentUserRaw = stage.CurrentUserPureMessage.Content ?? string.Empty;
        if (ShouldEscalateToCloudForMemoryOrIdentity(currentUserRaw, stage.Tier2EphemeralTailStage))
        {
            return (null, "identity_or_memory_query");
        }

        (string systemPrompt, string userPrompt, string lastUserBody, List<string> recentAssistantReplies) = BuildLocalLoraMessages(stage);
        if ((systemPrompt.Length + userPrompt.Length) > _options.LocalMaxContextChars)
        {
            return (null, "context_exceeds_2048_budget");
        }

        bool acquired = false;
        try
        {
            acquired = await _localLock.WaitAsync(_options.LockTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "busy_lock_timeout");
        }

        if (!acquired)
        {
            return (null, "busy_lock");
        }

        try
        {
            var payload = new
            {
                model = "qwen3-4b",
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                },
                max_tokens = Math.Clamp(Math.Min(options.MaxTokens, _options.LocalMaxTokens), 32, 200),
                temperature = Math.Clamp(options.Temperature, 0.2f, 0.75f),
                top_p = 0.9f,
                repeat_penalty = _options.RepeatPenalty,
                stop = new[] { "<|im_end|>", "<|endoftext|>", "\n@", "\n[m", "\n[指令]" },
                cache_prompt = true,
                lora = new[] { new { id = _options.LocalLoraId, scale = 1.0f } }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, LocalJsonOptions), Encoding.UTF8, "application/json")
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.UpstreamTimeout);

            using HttpResponseMessage resp = await _localHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, $"local_http_{(int)resp.StatusCode}");
            }

            ChatCompletionResponseDto? dto = await resp.Content.ReadFromJsonAsync(
                ModelGatewayJsonContext.Default.ChatCompletionResponseDto,
                timeoutCts.Token).ConfigureAwait(false);

            string raw = dto?.Choices is { Count: > 0 }
                ? dto.Choices[0].Message?.Content ?? string.Empty
                : string.Empty;

            (string? cleaned, string? rejectReason) = CleanAndValidateLocalOutput(raw, lastUserBody, recentAssistantReplies);
            if (cleaned is null)
            {
                return (null, rejectReason ?? "local_bad_output");
            }

            int promptTokens = dto?.Usage?.PromptTokens ?? 0;
            int cachedTokens = dto?.Usage?.PromptCacheHitTokens
                ?? dto?.Usage?.PromptTokensDetails?.CachedTokens
                ?? 0;
            int completionTokens = dto?.Usage?.CompletionTokens ?? 0;
            string finishReason = dto?.Choices?[0].FinishReason ?? "stop";

            return (new ActorStreamChunk(
                DeltaText: cleaned,
                IsCompleted: true,
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: completionTokens,
                FinishReason: finishReason,
                ResolvedModelName: $"qwen3-4b-lora-{_options.LocalLoraId}"), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "local_timeout");
        }
        catch (HttpRequestException ex)
        {
            return (null, $"local_network_error:{ex.StatusCode?.ToString() ?? "io"}");
        }
        catch (Exception ex)
        {
            return (null, $"local_exception:{ex.GetType().Name}");
        }
        finally
        {
            _localLock.Release();
        }
    }

    private static bool ShouldEscalateToCloudForMemoryOrIdentity(string currentUserRaw, string? tier2Tail)
    {
        if (!string.IsNullOrWhiteSpace(currentUserRaw))
        {
            if (currentUserRaw.Contains("[系统静默心跳", StringComparison.Ordinal))
            {
                return true;
            }
            foreach (string trigger in IdentityOrMemoryTriggers)
            {
                if (currentUserRaw.Contains(trigger, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(tier2Tail) &&
            (tier2Tail.Contains("留下的小约定：", StringComparison.Ordinal) ||
             tier2Tail.Contains("没开口的小念头：", StringComparison.Ordinal) ||
             tier2Tail.Contains("踩到了她的底线", StringComparison.Ordinal) ||
             tier2Tail.Contains("[约定]", StringComparison.Ordinal) ||
             tier2Tail.Contains("[小心思]", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private (string SystemPrompt, string UserPrompt, string LastUserBody, List<string> RecentAssistantReplies) BuildLocalLoraMessages(StagePayload stage)
    {
        // Keep system prompt 100% pure to preserve fine-tuned Replyer LoRA SFT distribution
        string systemPrompt = ReplyerSystemPrompt;

        var allEntries = new List<(string Speaker, string Body, bool IsAssistant)>(16);
        var recentAssistantReplies = new List<string>(4);
        bool isGroupWindow = false;

        int start = Math.Max(0, stage.Tier1bHistory.Length - 12);
        for (int i = start; i < stage.Tier1bHistory.Length; i++)
        {
            CanonicalMessage msg = stage.Tier1bHistory[i];
            string content = (msg.Content ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(content)) continue;

            if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                recentAssistantReplies.Add(content);
                allEntries.Add((_options.BotDisplayName, TruncateLine(content, 180), true));
            }
            else
            {
                foreach (var (spk, body, hadTag) in UnpackUserTurnLines(content))
                {
                    if (hadTag) isGroupWindow = true;
                    allEntries.Add((spk, TruncateLine(body, 180), false));
                }
            }
        }

        string currentRaw = (stage.CurrentUserPureMessage.Content ?? string.Empty).Trim();
        var currentLines = UnpackUserTurnLines(currentRaw);
        foreach (var (spk, body, hadTag) in currentLines)
        {
            if (hadTag) isGroupWindow = true;
            allEntries.Add((spk, TruncateLine(body, 220), false));
        }

        if (recentAssistantReplies.Count > 3)
        {
            recentAssistantReplies = recentAssistantReplies.Skip(recentAssistantReplies.Count - 3).ToList();
        }

        int winStart = Math.Max(0, allEntries.Count - 10);
        var window = allEntries.Skip(winStart).ToList();
        if (window.Count == 0)
        {
            window.Add(("阁下", currentRaw, false));
        }

        var lastEntry = window[^1];
        string lastSpeaker = lastEntry.Speaker;
        string lastUserBody = lastEntry.Body;

        var userSb = new StringBuilder(512);
        userSb.AppendLine(isGroupWindow ? "[群聊 G1 最近消息]" : "[私聊 最近消息]");
        for (int i = 0; i < window.Count; i++)
        {
            userSb.Append("[m").Append(i + 1).Append("] ")
                  .Append(window[i].Speaker).Append(": ")
                  .AppendLine(window[i].Body);
        }
        userSb.AppendLine();

        bool isOwnerSpeaker = stage.IsOwner ||
                              lastSpeaker.Contains("（主人）", StringComparison.Ordinal) ||
                              lastSpeaker.Contains("(主人)", StringComparison.Ordinal);
        if (isOwnerSpeaker)
        {
            string baseName = lastSpeaker
                .Replace("（主人）", string.Empty, StringComparison.Ordinal)
                .Replace("(主人)", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (!isGroupWindow && (string.IsNullOrEmpty(baseName) || string.Equals(baseName, "阁下", StringComparison.Ordinal)))
            {
                userSb.Append("[指令] 请针对 m").Append(window.Count)
                      .Append("（正在对你说话的是你最亲近的主人）以").Append(_options.BotDisplayName).Append("的口吻回复。");
            }
            else
            {
                userSb.Append("[指令] 请针对 m").Append(window.Count)
                      .Append("（正在对你说话的是你最亲近的主人「").Append(baseName)
                      .Append("」，不是其他群友）以").Append(_options.BotDisplayName).Append("的口吻回复。");
            }
        }
        else if (isGroupWindow && !string.Equals(lastSpeaker, "阁下", StringComparison.Ordinal))
        {
            userSb.Append("[指令] 请针对 m").Append(window.Count)
                  .Append("（正在对你说话的是群友「").Append(lastSpeaker)
                  .Append("」）以").Append(_options.BotDisplayName).Append("的口吻回复。");
        }
        else
        {
            userSb.Append("[指令] 请针对 m").Append(window.Count)
                  .Append(" 以").Append(_options.BotDisplayName).Append("的口吻回复。");
        }

        return (systemPrompt, userSb.ToString(), lastUserBody, recentAssistantReplies);
    }

    private static List<(string Speaker, string Body, bool HadExplicitTag)> UnpackUserTurnLines(string rawContent)
    {
        var result = new List<(string Speaker, string Body, bool HadExplicitTag)>();
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return result;
        }

        string[] lines = rawContent.Replace("\r\n", "\n").Split('\n');
        string currentSpeaker = "阁下";
        bool currentHadTag = false;
        var currentBody = new StringBuilder();

        void Flush()
        {
            string b = currentBody.ToString().Trim();
            if (!string.IsNullOrEmpty(b))
            {
                result.Add((currentSpeaker, b, currentHadTag));
            }
            currentBody.Clear();
        }

        foreach (string rawLn in lines)
        {
            string ln = rawLn.Trim();
            if (string.IsNullOrEmpty(ln)) continue;

            if (TrySplitLeadingSpeakerTag(ln, out string tag, out string rest))
            {
                Flush();
                currentSpeaker = tag;
                currentHadTag = true;
                currentBody.Append(rest);
            }
            else
            {
                if (currentBody.Length > 0) currentBody.Append(' ');
                currentBody.Append(ln);
            }
        }
        Flush();

        return result;
    }

    private static bool TrySplitLeadingSpeakerTag(string line, out string speaker, out string rest)
    {
        speaker = string.Empty;
        rest = line;
        if (!line.StartsWith('[')) return false;
        int closeIdx = line.IndexOf(']');
        if (closeIdx <= 1 || closeIdx > 40) return false;

        string tag = line[1..closeIdx].Trim();
        if (string.IsNullOrWhiteSpace(tag)) return false;
        foreach (string nonSpk in NonSpeakerBracketPrefixes)
        {
            if (tag.StartsWith(nonSpk, StringComparison.Ordinal))
            {
                return false;
            }
        }

        speaker = tag;
        rest = line[(closeIdx + 1)..].Trim();
        return true;
    }

    private static (string? Cleaned, string? RejectReason) CleanAndValidateLocalOutput(
        string raw,
        string lastUserBody,
        IReadOnlyList<string> recentAssistantReplies)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, "local_empty_output");
        }

        string cleaned = ThinkBlockRegex().Replace(raw, string.Empty);
        if (cleaned.Contains("<think>", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("</think>", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "local_think_leak");
        }

        int imEnd = cleaned.IndexOf("<|im_end|>", StringComparison.Ordinal);
        if (imEnd >= 0) cleaned = cleaned[..imEnd];
        int eot = cleaned.IndexOf("<|endoftext|>", StringComparison.Ordinal);
        if (eot >= 0) cleaned = cleaned[..eot];

        cleaned = cleaned.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return (null, "local_empty_after_strip");
        }

        if (cleaned.StartsWith('@') ||
            TranscriptLeakRegex().IsMatch(cleaned) ||
            cleaned.Contains("\n@", StringComparison.Ordinal) ||
            cleaned.Contains("\n[m", StringComparison.Ordinal))
        {
            return (null, "local_transcript_leak");
        }

        if (cleaned.StartsWith("[回复", StringComparison.Ordinal) ||
            PureParenRegex().IsMatch(cleaned) ||
            cleaned.Contains("Violeta", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("镜头从", StringComparison.Ordinal) ||
            cleaned.Contains("Role:", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("角色：", StringComparison.Ordinal))
        {
            return (null, "local_bad_output");
        }

        // Intra-reply duplicate line detection
        string[] replyLines = cleaned
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (replyLines.Length >= 2)
        {
            var seenNorm = new List<string>(replyLines.Length);
            foreach (string rl in replyLines)
            {
                string n = NormalizeCompact(rl);
                if (n.Length >= 4 && seenNorm.Any(p => string.Equals(p, n, StringComparison.Ordinal) || BigramDice(p, n) >= 0.72))
                {
                    return (null, "local_self_repeat");
                }
                if (n.Length > 0) seenNorm.Add(n);
            }
        }

        // Verbatim user echo detection
        string normOut = NormalizeCompact(cleaned);
        string normUser = NormalizeCompact(lastUserBody);
        if (normUser.Length >= 6 && normOut.Length >= 6 && BigramDice(normOut, normUser) >= 0.72)
        {
            return (null, "local_user_echo");
        }

        // Recent assistant repetition detection (prevents multi-turn parrot loop)
        foreach (string prev in recentAssistantReplies)
        {
            string normPrev = NormalizeCompact(prev);
            if (normPrev.Length >= 4 && normOut.Length >= 4 &&
                (string.Equals(normOut, normPrev, StringComparison.Ordinal) || BigramDice(normOut, normPrev) >= 0.58))
            {
                return (null, "local_repetition_with_history");
            }
        }

        return (cleaned, null);
    }

    private static string NormalizeCompact(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private static double BigramDice(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2)
        {
            return string.Equals(a, b, StringComparison.Ordinal) ? 1.0 : 0.0;
        }

        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < a.Length - 1; i++) setA.Add(a.Substring(i, 2));

        var setB = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < b.Length - 1; i++) setB.Add(b.Substring(i, 2));

        int overlap = 0;
        foreach (string bg in setA)
        {
            if (setB.Contains(bg)) overlap++;
        }

        return (2.0 * overlap) / (setA.Count + setB.Count);
    }

    private static string TruncateLine(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "…";

    public void Dispose()
    {
        if (_ownsLocalHttp)
        {
            _localHttp.Dispose();
        }
        _localLock.Dispose();
        if (_cloudFallback is IDisposable d)
        {
            d.Dispose();
        }
    }
}
