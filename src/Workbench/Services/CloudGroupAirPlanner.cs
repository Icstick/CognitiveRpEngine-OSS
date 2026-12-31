using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Workbench.Services;

public sealed record CloudPlannerStats(
    bool Enabled,
    string PlannerModel,
    int MaxWindowSize,
    float Temperature,
    long AttemptCount,
    long WaitCount,
    long ReplyCount,
    long ErrorCount,
    double AverageLatencyMs,
    string? LastReason,
    double LastDecisionWallTs);

/// <summary>
/// Stage-2 compact cloud JSON Group Air-Reading Planner backed by deepseek-v4-flash
/// (via IModelGateway.InvokePreCortexRawJsonAsync). Incorporates current Asia/Shanghai
/// wall-clock time and approved group air_lesson rules, defaulting strongly to "wait"
/// so unmentioned group participation stays low-frequency and natural.
/// </summary>
public sealed class CloudGroupAirPlanner : IGroupAirPlanner
{
    public const string PreCortexSchemaName = "group_air_planner";

    private static string BuildBaseSystemPrompt(string botName) => $$"""
        你是QQ群聊成员「{{botName}}」的发言决策器（Planner）。
        你的职责是判断此刻{{botName}}是否适合在群里自然接一句短话，以及针对哪条消息回应。
        定位：{{botName}}是住在群里的熟人，平时安静旁听（多数时候选 wait），但遇到大家聊日常话题、美食天气、手工宠物、节日作息、轻松吐槽，或者顺着她刚说过的话往下接时，会自然温和地搭一句腔，让群友感受到在场感。

        应当输出 wait 的情况：
        1. 明显的排他性 1 对 1 私密/点名对话（双方正互相 @对方 或连续互相引用回复谈私事/正事，旁人插嘴会打断）。
        2. 有人在向其他特定群友道谢、祝贺或回答别人的专属提问，并非公共话题。
        3. 纯粹在讨论外部作品/游戏的数值攻略、配队强度，只是偶然提到同名角色名，并非在和群里的{{botName}}说话。
        4. 纯表情包连刷、复读机接龙、广告刷屏、严肃争吵，或大家已道晚安收尾。
        5. 窗口最后一条消息就是「{{botName}}(自己)」刚发出的，还没有其他群友接话。
        6. 注意每条消息的时间标记（如 [m3 15:19] 与 [m18 15:26]）：如果较早的话题距最新消息已经隔了好几分钟、且后面已经切到全新话题，绝不要去翻旧账回早先冷掉的话题，只看眼下正在聊的话题。

        适合输出 reply 的情况：
        1. 有人在喊{{botName}}聊天、问候或抛梗互动（非纯外部攻略讨论）。
        2. {{botName}}刚刚发过言，随后有群友顺着同个话题自然接话、回应或追问（哪怕没带 @，也应自然接住一轮，别说了半句就消失）。
        3. 群友在公共闲聊日常话题（吃喝三餐、零食夜宵、天气冷暖、熬夜作息、猫狗小动物、手工写字、节日问候、生活小插曲或小倒霉事），哪怕有两三位群友正在聊，只要不是排他私事，温和插一句关心、附和或分享都很自然。

        严格只输出一行紧凑 JSON，不要任何 Markdown、代码块或多余文字：
        - 不发言：{"action":"wait","reason":"简短中文原因"}
        - 发言：{"action":"reply","msg_id":"mX","reason":"简短中文原因"}（mX 为要回应的那位发起人/说话人的消息编号，切勿错选成旁观者或无关的 latest，绝不可选{{botName}}自己的消息；仅在针对最后一条整体话题时填 "latest"）
        """;

    private readonly IModelGateway _gateway;
    private readonly IClockProvider _clock;
    private readonly string _botDisplayName;

    private volatile bool _enabled = true;
    private volatile int _maxWindowSize = 28;
    private volatile float _temperature = 0.42f;
    private volatile string _plannerModelLabel;
    private long _attemptCount;
    private long _waitCount;
    private long _replyCount;
    private long _errorCount;
    private long _totalLatencyMsX100;
    private volatile string? _lastReason;
    private double _lastDecisionWallTs;

    public CloudGroupAirPlanner(
        IModelGateway gateway,
        IClockProvider clock,
        string plannerModelLabel = "deepseek-v4-flash",
        string botDisplayName = "千寻",
        float temperature = 0.42f,
        int maxWindowSize = 28)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _plannerModelLabel = string.IsNullOrWhiteSpace(plannerModelLabel) ? "deepseek-v4-flash" : plannerModelLabel.Trim();
        _botDisplayName = string.IsNullOrWhiteSpace(botDisplayName) ? "千寻" : botDisplayName.Trim();
        _temperature = Math.Clamp(temperature, 0.0f, 1.2f);
        _maxWindowSize = Math.Clamp(maxWindowSize, 4, 48);
    }

    public void UpdateRuntimeSettings(
        bool? enabled = null,
        int? maxWindowSize = null,
        string? plannerModelLabel = null,
        float? temperature = null)
    {
        if (enabled.HasValue) _enabled = enabled.Value;
        if (maxWindowSize.HasValue) _maxWindowSize = Math.Clamp(maxWindowSize.Value, 4, 48);
        if (!string.IsNullOrWhiteSpace(plannerModelLabel)) _plannerModelLabel = plannerModelLabel.Trim();
        if (temperature.HasValue && !float.IsNaN(temperature.Value) && !float.IsInfinity(temperature.Value))
        {
            _temperature = Math.Clamp(temperature.Value, 0.0f, 1.2f);
        }
    }

    public CloudPlannerStats GetStats()
    {
        long attempts = Interlocked.Read(ref _attemptCount);
        double avgMs = attempts > 0
            ? Math.Round(Interlocked.Read(ref _totalLatencyMsX100) / 100.0 / attempts, 2)
            : 0.0;
        return new CloudPlannerStats(
            Enabled: _enabled,
            PlannerModel: _plannerModelLabel,
            MaxWindowSize: _maxWindowSize,
            Temperature: _temperature,
            AttemptCount: attempts,
            WaitCount: Interlocked.Read(ref _waitCount),
            ReplyCount: Interlocked.Read(ref _replyCount),
            ErrorCount: Interlocked.Read(ref _errorCount),
            AverageLatencyMs: avgMs,
            LastReason: _lastReason,
            LastDecisionWallTs: Volatile.Read(ref _lastDecisionWallTs));
    }

    public Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        CancellationToken ct = default) =>
        DecideAsync(recentWindow, null, ct);

    public async Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        IReadOnlyList<string>? approvedAirLessons,
        CancellationToken ct = default)
    {
        if (!_enabled || recentWindow is null || recentWindow.Count == 0)
        {
            return null;
        }

        Interlocked.Increment(ref _attemptCount);
        int cap = Math.Clamp(_maxWindowSize, 4, 48);
        var window = recentWindow.Count <= cap
            ? recentWindow
            : recentWindow.Skip(recentWindow.Count - cap).ToArray();

        string systemPrompt = BuildSystemPrompt(approvedAirLessons);
        var realToAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasInfo = new Dictionary<string, GroupPlannerWindowItem>(StringComparer.OrdinalIgnoreCase);

        TimeZoneInfo tz = CompanionHomeostasisEngine.ResolveDefaultTimeZone();
        var sb = new StringBuilder(1024);
        sb.Append("[当前时间] ").AppendLine(FormatBeijingClock(_clock.CurrentWallUnixSeconds));
        sb.AppendLine("[群聊最近消息]");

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
            if (!string.IsNullOrWhiteSpace(item.ReplyToMessageId))
            {
                if (realToAlias.TryGetValue(item.ReplyToMessageId, out string? quotedAlias))
                {
                    tags.Add($"[引用 {quotedAlias}]");
                }
                else
                {
                    tags.Add("[引用更早消息]");
                }
            }
            if (!item.IsSelf && item.ExplicitAtBot)
            {
                tags.Add($"[@{_botDisplayName}]");
            }

            string tagStr = tags.Count > 0 ? " " + string.Join(' ', tags) : string.Empty;
            string speaker = item.IsSelf ? $"{_botDisplayName}(自己)" : item.Speaker;
            sb.Append('[').Append(alias);
            if (item.WallTs > 0.0)
            {
                DateTimeOffset localMsg = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)item.WallTs), tz);
                sb.Append(' ').Append(localMsg.ToString("HH:mm", CultureInfo.InvariantCulture));
            }
            sb.Append("] ")
              .Append(speaker).Append(tagStr).Append(": ")
              .AppendLine(TruncateLine(item.Body, 240));
            aliasInfo[alias] = item;
        }

        sb.AppendLine();
        sb.Append("请判断是否发言，并只输出一行JSON：");

        var sw = Stopwatch.StartNew();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            var prompt = new PreCortexPrompt(
                SystemInstruction: systemPrompt,
                UserPayload: sb.ToString(),
                JsonSchemaName: PreCortexSchemaName,
                JsonSchemaDefinition: "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\",\"enum\":[\"wait\",\"reply\"]},\"msg_id\":{\"type\":\"string\"},\"reason\":{\"type\":\"string\"}},\"required\":[\"action\"]}",
                MaxTokens: 128,
                ModelOverride: _plannerModelLabel,
                Temperature: _temperature);

            string raw = await _gateway.InvokePreCortexRawJsonAsync(prompt, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            RecordLatency(sw.Elapsed.TotalMilliseconds);

            if (string.IsNullOrWhiteSpace(raw))
            {
                Interlocked.Increment(ref _errorCount);
                _lastReason = "cloud_planner_empty_wait";
                Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
                return new GroupPlannerDecision(false, null, null, null, "cloud_planner_empty_wait", LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            string cleaned = StripJsonFence(raw);
            using JsonDocument doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Interlocked.Increment(ref _errorCount);
                _lastReason = "cloud_planner_parse_wait";
                Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
                return new GroupPlannerDecision(false, null, null, null, "cloud_planner_parse_wait", LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            string action = doc.RootElement.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
                ? (actEl.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;
            string reasonDetail = doc.RootElement.TryGetProperty("reason", out var rsEl) && rsEl.ValueKind == JsonValueKind.String
                ? (rsEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (action == "wait")
            {
                Interlocked.Increment(ref _waitCount);
                string finalReason = string.IsNullOrEmpty(reasonDetail) ? "cloud_planner_wait" : $"cloud_planner_wait:{TruncateLine(reasonDetail, 40)}";
                _lastReason = finalReason;
                Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
                return new GroupPlannerDecision(
                    ShouldReply: false,
                    TargetMessageId: null,
                    TargetSpeaker: null,
                    TargetBody: null,
                    Reason: finalReason,
                    LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            if (action == "reply")
            {
                string rawMid = doc.RootElement.TryGetProperty("msg_id", out var midEl) && midEl.ValueKind == JsonValueKind.String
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
                if (chosen.IsSelf)
                {
                    Interlocked.Increment(ref _waitCount);
                    _lastReason = "cloud_planner_self_guard";
                    Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
                    return new GroupPlannerDecision(false, null, null, null, "cloud_planner_self_guard", LatencyMs: sw.Elapsed.TotalMilliseconds);
                }

                Interlocked.Increment(ref _replyCount);
                string finalReason = string.IsNullOrEmpty(reasonDetail)
                    ? $"cloud_planner_reply:{rawMid}"
                    : $"cloud_planner_reply:{rawMid}:{TruncateLine(reasonDetail, 32)}";
                _lastReason = finalReason;
                Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
                return new GroupPlannerDecision(
                    ShouldReply: true,
                    TargetMessageId: string.IsNullOrWhiteSpace(chosen.MessageId) ? null : chosen.MessageId,
                    TargetSpeaker: chosen.Speaker,
                    TargetBody: chosen.Body,
                    Reason: finalReason,
                    LatencyMs: sw.Elapsed.TotalMilliseconds);
            }

            Interlocked.Increment(ref _errorCount);
            _lastReason = "cloud_planner_unknown_action_wait";
            Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
            return new GroupPlannerDecision(false, null, null, null, "cloud_planner_unknown_action_wait", LatencyMs: sw.Elapsed.TotalMilliseconds);
        }
        catch
        {
            sw.Stop();
            RecordLatency(sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _errorCount);
            _lastReason = "cloud_planner_error_wait";
            Volatile.Write(ref _lastDecisionWallTs, _clock.CurrentWallUnixSeconds);
            return new GroupPlannerDecision(false, null, null, null, "cloud_planner_error_wait", LatencyMs: sw.Elapsed.TotalMilliseconds);
        }
    }

    public static string FormatBeijingClock(double wallTs)
    {
        TimeZoneInfo tz = CompanionHomeostasisEngine.ResolveDefaultTimeZone();
        DateTimeOffset local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)wallTs), tz);
        string weekday = local.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };
        string period = local.Hour switch
        {
            < 5 => "凌晨",
            < 8 => "清晨",
            < 11 => "上午",
            < 13 => "中午",
            < 17 => "下午",
            < 19 => "傍晚",
            < 23 => "晚上",
            _ => "深夜"
        };
        return string.Create(
            CultureInfo.InvariantCulture,
            $"北京时间 {local:yyyy-MM-dd} {weekday} {local:HH:mm}（{period}）");
    }

    private string BuildSystemPrompt(IReadOnlyList<string>? approvedAirLessons)
    {
        string basePrompt = BuildBaseSystemPrompt(_botDisplayName);
        if (approvedAirLessons is null || approvedAirLessons.Count == 0)
        {
            return basePrompt;
        }

        var sb = new StringBuilder(basePrompt.Length + 256);
        sb.AppendLine(basePrompt);
        sb.AppendLine();
        sb.AppendLine("【补充群聊分寸参考（注：其中“应一泡便收/问一句便停”指回复时点到为止、不要连发追问，并非禁止首次自然接话；仅在明确要求旁听的场景下保持 wait）】");
        int count = 0;
        foreach (string lesson in approvedAirLessons)
        {
            string clean = (lesson ?? string.Empty).Trim();
            if (clean.Length == 0) continue;
            count++;
            sb.Append(count).Append(". ").AppendLine(clean);
            if (count >= 8) break;
        }
        return sb.ToString();
    }

    private void RecordLatency(double ms)
    {
        long scaled = (long)Math.Round(Math.Max(0.0, ms) * 100.0);
        Interlocked.Add(ref _totalLatencyMsX100, scaled);
    }

    private static string StripJsonFence(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = s.IndexOf('\n');
            if (nl > 0) s = s[(nl + 1)..];
            int endFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) s = s[..endFence];
            s = s.Trim();
        }
        int firstBrace = s.IndexOf('{');
        int lastBrace = s.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            s = s[firstBrace..(lastBrace + 1)];
        }
        return s;
    }

    private static string TruncateLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxChars ? single : single[..maxChars] + "…";
    }
}
