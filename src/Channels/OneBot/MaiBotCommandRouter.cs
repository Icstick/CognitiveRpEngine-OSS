using System.Globalization;
using System.Text;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.SleepDirector;

namespace CognitiveRp.Channels.OneBot;

public sealed record CommandRouteResult(
    bool IsCommand,
    bool Authorized,
    string ReplyText,
    string? DeniedReason = null);

/// <summary>
/// Owner-only /soul and /ledger command router matching chihiro.soul v1.1.1 operational parity.
/// </summary>
public sealed class MaiBotCommandRouter
{
    private static readonly Dictionary<string, string> DimAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["closeness"] = CompanionDimensions.Closeness,
        ["亲近"] = CompanionDimensions.Closeness,
        ["亲密度"] = CompanionDimensions.Closeness,
        ["barrier"] = CompanionDimensions.Barrier,
        ["疏离"] = CompanionDimensions.Barrier,
        ["防备"] = CompanionDimensions.Barrier,
        ["warmth"] = CompanionDimensions.Warmth,
        ["温度"] = CompanionDimensions.Warmth,
        ["柔和"] = CompanionDimensions.Warmth,
        ["energy"] = CompanionDimensions.Energy,
        ["精力"] = CompanionDimensions.Energy,
        ["体力"] = CompanionDimensions.Energy,
        ["lingering"] = CompanionDimensions.Lingering,
        ["余温"] = CompanionDimensions.Lingering,
        ["惦记"] = CompanionDimensions.Lingering,
        ["fluster"] = CompanionDimensions.Fluster,
        ["慌乱"] = CompanionDimensions.Fluster,
        ["羞赧"] = CompanionDimensions.Fluster
    };

    private static readonly Dictionary<string, string> DimLabelsZh = new(StringComparer.Ordinal)
    {
        [CompanionDimensions.Closeness] = "亲近",
        [CompanionDimensions.Barrier] = "防备",
        [CompanionDimensions.Warmth] = "温度",
        [CompanionDimensions.Energy] = "精力",
        [CompanionDimensions.Lingering] = "余温",
        [CompanionDimensions.Fluster] = "慌乱"
    };

    private readonly OneBotOptions _options;
    private readonly CompanionDriver _companionDriver;
    private readonly ICowRecordStore _cowStore;
    private readonly ITimelineReadStore _timelineStore;
    private readonly ICepackAssetStore _cepackStore;
    private readonly IProactiveQueueStore _proactiveQueueStore;
    private readonly IClockProvider _clock;
    private readonly SleepOrchestrator _sleepOrchestrator;
    private readonly SqliteSingleWriterActor? _db;
    private readonly IModelGateway? _modelGateway;

    public MaiBotCommandRouter(
        OneBotOptions options,
        CompanionDriver companionDriver,
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        ICepackAssetStore cepackStore,
        IProactiveQueueStore proactiveQueueStore,
        IClockProvider clock,
        SleepOrchestrator? sleepOrchestrator = null,
        SqliteSingleWriterActor? db = null,
        IModelGateway? modelGateway = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _companionDriver = companionDriver ?? throw new ArgumentNullException(nameof(companionDriver));
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _timelineStore = timelineStore ?? throw new ArgumentNullException(nameof(timelineStore));
        _cepackStore = cepackStore ?? throw new ArgumentNullException(nameof(cepackStore));
        _proactiveQueueStore = proactiveQueueStore ?? throw new ArgumentNullException(nameof(proactiveQueueStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _sleepOrchestrator = sleepOrchestrator ?? new SleepOrchestrator();
        _db = db;
        _modelGateway = modelGateway;
    }

    public bool IsCommandText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.TrimStart();
        return trimmed.StartsWith("/soul", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("/ledger", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<CommandRouteResult> TryExecuteAsync(
        string rawText,
        string senderQqId,
        Guid sessionId,
        uint headNodeId,
        string characterId,
        CancellationToken ct = default)
    {
        if (!IsCommandText(rawText))
        {
            return new CommandRouteResult(false, false, string.Empty);
        }

        string trimmed = rawText.Trim();
        bool isSoul = trimmed.StartsWith("/soul", StringComparison.OrdinalIgnoreCase);
        bool isLedger = trimmed.StartsWith("/ledger", StringComparison.OrdinalIgnoreCase);
        if (!isSoul && !isLedger)
        {
            return new CommandRouteResult(false, false, string.Empty);
        }

        // Strict fail-closed OwnerQqId authorization guard: an unconfigured owner denies every command.
        string ownerQqId = _options.OwnerQqId?.Trim() ?? string.Empty;
        string senderId = senderQqId?.Trim() ?? string.Empty;
        if (ownerQqId.Length == 0 || !string.Equals(senderId, ownerQqId, StringComparison.Ordinal))
        {
            string denied = isSoul
                ? "只有主人可以查看或调整角色的状态机。"
                : "只有主人可以查看或批改角色的轻账本。";
            return new CommandRouteResult(true, false, denied, "owner_only");
        }

        // Shadow mode only suppresses outbound messages; it must never execute state-changing commands.
        if (_options.ShadowReadOnlyMode)
        {
            return new CommandRouteResult(true, false, "影子模式下不会执行 /soul 或 /ledger 命令。", "shadow_read_only");
        }

        string rest = isSoul ? trimmed[5..].Trim() : trimmed[7..].Trim();
        (string action, string arg) = SplitActionAndArg(rest);

        if (isSoul)
        {
            string reply = await HandleSoulAsync(action, arg, sessionId, headNodeId, characterId, ct).ConfigureAwait(false);
            return new CommandRouteResult(true, true, reply);
        }
        else
        {
            string reply = await HandleLedgerAsync(action, arg, headNodeId, ct).ConfigureAwait(false);
            return new CommandRouteResult(true, true, reply);
        }
    }

    private async Task<string> HandleSoulAsync(
        string action,
        string arg,
        Guid sessionId,
        uint headNodeId,
        string characterId,
        CancellationToken ct)
    {
        double now = _clock.CurrentWallUnixSeconds;
        CompanionHomeostasisEngine engine = _companionDriver.GetOrCreateSessionEngine(sessionId, characterId);
        engine.Tick(now);

        switch (action)
        {
            case "":
            case "status":
                {
                    StateVector6D st = engine.ProjectStateReadOnly(now);
                    PhysiologyFlags flags = engine.ExternalFlags(now);
                    var queue = _proactiveQueueStore.GetSnapshot(sessionId.ToString("N"));
                    int pendingCount = queue.PendingIntents.IsDefaultOrEmpty
                        ? 0
                        : queue.PendingIntents.Count(i => string.Equals(i.Status, "pending", StringComparison.OrdinalIgnoreCase));
                    int dailyUsed = CompanionProactiveScheduler.EffectiveDailyCount(queue, now, engine.TimeZone);
                    var activeFlags = flags.ToActiveFlagNames();

                    var sb = new StringBuilder();
                    sb.AppendLine($"[伴侣状态机 · {characterId}]");
                    sb.AppendLine($"亲近 {st.Closeness:F1} | 防备 {st.Barrier:F1} | 温度 {st.Warmth:F1}");
                    sb.AppendLine($"精力 {st.Energy:F1} | 余温 {st.Lingering:F1} | 慌乱 {st.Fluster:F1}");
                    sb.AppendLine($"活跃缺席: {engine.ActiveAbsenceHours(now):F2}h | 生理标记: {(activeFlags.IsDefaultOrEmpty ? "无" : string.Join(", ", activeFlags))}");
                    sb.Append($"主动队列: pending={pendingCount}, 今日已触发={dailyUsed}");
                    return sb.ToString();
                }

            case "preview":
                {
                    bool isGroup = arg.Equals("group", StringComparison.OrdinalIgnoreCase) ||
                                   arg.Equals("g", StringComparison.OrdinalIgnoreCase) ||
                                   arg.Equals("群聊", StringComparison.Ordinal);
                    ChannelScope scope = isGroup ? ChannelScope.SocialGroup : ChannelScope.Private;
                    string rendered = _companionDriver.Renderer.RenderContext(
                        engine.CloneForReadOnlyProjection(),
                        scope,
                        headNodeId,
                        characterId,
                        now: now);
                    string label = isGroup ? "群聊" : "私聊";
                    return $"[{label}注入预览]\n{(string.IsNullOrWhiteSpace(rendered) ? "（当前处于平稳基线，本轮静默不注入）" : rendered)}";
                }

            case "proactive":
                {
                    var options = new ProactiveOptions();
                    var res = await _companionDriver.ProactiveScheduler.EvaluateHeartbeatAsync(
                        sessionKey: sessionId.ToString("N"),
                        headNodeId: headNodeId,
                        characterId: characterId,
                        channelScope: ChannelScope.Private,
                        engine: engine.CloneForReadOnlyProjection(),
                        options: options,
                        lifestyleDecision: null,
                        now: now,
                        dispatchImmediately: false,
                        ct: ct).ConfigureAwait(false);
                    var queue = _proactiveQueueStore.GetSnapshot(sessionId.ToString("N"));
                    int dailyUsed = CompanionProactiveScheduler.EffectiveDailyCount(queue, now, engine.TimeZone);
                    return $"[主动开口预览]\nshouldTrigger={res.ShouldTrigger} | reason={res.Reason} | blockedBy={(string.IsNullOrEmpty(res.BlockedBy) ? "none" : res.BlockedBy)} | 今日={dailyUsed}/{options.DailyLimit}";
                }

            case "set":
                {
                    string[] parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length != 2)
                    {
                        return "用法：/soul set <closeness|barrier|warmth|energy|lingering|fluster> <0-100>";
                    }
                    if (!DimAliases.TryGetValue(parts[0], out string? dimKey))
                    {
                        return $"未知维度：{parts[0]}；可选：closeness, barrier, warmth, energy, lingering, fluster";
                    }
                    if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        return $"数值无效：{parts[1]}";
                    }

                    StateVector6D cur = engine.AlignedAnchorState;
                    double oldVal = cur.Get(dimKey);
                    StateVector6D updated = cur.With(dimKey, Math.Clamp(val, engine.Profile.GetFloor(dimKey), 100.0), engine.Profile);
                    engine.RestoreAnchor(updated, now, 0.0);
                    if (_timelineStore is TimelineDagStore setDag)
                    {
                        await setDag.RecordStateCalibrationAsync(
                            sessionId,
                            EngineMode.Companion,
                            now,
                            updated.ToImmutableFloatDictionary(),
                            ct).ConfigureAwait(false);
                    }
                    return $"已调整 {DimLabelsZh[dimKey]}({dimKey}): {oldVal:F1} -> {updated.Get(dimKey):F1}";
                }

            case "reset":
                {
                    engine.ResetToBaseline(now);
                    if (_timelineStore is TimelineDagStore resetDag)
                    {
                        await resetDag.RecordStateCalibrationAsync(
                            sessionId,
                            EngineMode.Companion,
                            now,
                            engine.AlignedAnchorState.ToImmutableFloatDictionary(),
                            ct).ConfigureAwait(false);
                    }
                    return "已将 6 维状态重置为角色基线。";
                }

            case "sleep":
            case "review":
                {
                    SleepRunResult result = await _sleepOrchestrator.RunSleepCycleAsync(
                        _cowStore,
                        _timelineStore,
                        _cepackStore,
                        new SleepRunRequest(
                            SessionId: sessionId,
                            CharacterId: characterId,
                            HeadNodeId: headNodeId,
                            SleepNodeId: headNodeId,
                            SleepWallTs: now),
                        new SleepRunOptions(MaxTokensPerRun: 6_000, PersistProposals: true, RunDpoRedaction: false),
                        _db,
                        gateway: _modelGateway,
                        ct: ct).ConfigureAwait(false);
                    return $"[Sleep/读空气复盘完成]\n审校回合: {result.LintedTurns.Count} | 标记污染: {result.TaintedNodeIds.Count} | 待审批提案: {result.PersistedProposals.Count} | 消耗Token: {result.TokensConsumed} | 预算耗尽: {result.BudgetExhausted}";
                }

            default:
                return """
                    伴侣状态机指令（/soul）：
                    /soul status —— 查看 6 维状态与队列
                    /soul preview [private|group] —— 预览尾部注入
                    /soul proactive —— 预览主动开口门控
                    /soul set <维度> <数值> —— 调试校准单维数值
                    /soul reset —— 恢复默认基线
                    /soul sleep —— 手动触发一轮离线 Sleep/读空气复盘
                    """;
        }
    }

    private async Task<string> HandleLedgerAsync(
        string action,
        string arg,
        uint headNodeId,
        CancellationToken ct)
    {
        double now = _clock.CurrentWallUnixSeconds;
        CompanionLedgerService ledger = _companionDriver.LedgerService;

        switch (action)
        {
            case "":
            case "status":
            case "list":
                {
                    var rows = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
                    var promises = rows.Where(r => r.EntryKind == CompanionLedgerService.KindPromise && r.Status == "open").ToArray();
                    var nudges = rows.Where(r => r.EntryKind == CompanionLedgerService.KindNudge && r.Status == "pending").ToArray();
                    var pendingRules = rows.Where(r =>
                        r.EntryKind is CompanionLedgerService.KindTaboo or CompanionLedgerService.KindAirLesson &&
                        r.Approval == ApprovalStatus.PendingApproval).ToArray();
                    var approvedRules = rows.Where(r =>
                        r.EntryKind is CompanionLedgerService.KindTaboo or CompanionLedgerService.KindAirLesson &&
                        r.Approval == ApprovalStatus.Approved).ToArray();

                    var sb = new StringBuilder();
                    sb.AppendLine($"[轻账本] 约定={promises.Length} | 小心思={nudges.Length} | 待批规则={pendingRules.Length} | 生效规则={approvedRules.Length}");
                    foreach (var p in promises.Take(4))
                    {
                        sb.AppendLine($"- [约定 {ShortKey(p.LogicalKey)}] {p.Content}");
                    }
                    foreach (var n in nudges.Take(4))
                    {
                        sb.AppendLine($"- [小心思 {ShortKey(n.LogicalKey)}] {n.Content}");
                    }
                    foreach (var r in pendingRules.Take(4))
                    {
                        sb.AppendLine($"- [待批:{r.EntryKind} {ShortKey(r.LogicalKey)}] {r.Content}");
                    }
                    foreach (var r in approvedRules.Take(4))
                    {
                        sb.AppendLine($"- [生效:{r.EntryKind} {ShortKey(r.LogicalKey)}] {r.Content}");
                    }
                    return sb.ToString().TrimEnd();
                }

            case "promise":
                {
                    (string content, string hint) = SplitPipe(arg);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return "用法：/ledger promise <约定内容> [| 时效提示]";
                    }
                    var row = await ledger.AddPromiseAsync(headNodeId, content, dueHint: hint, now: now, ct: ct).ConfigureAwait(false);
                    return $"已记下约定 [{ShortKey(row.LogicalKey)}]：{row.Content}";
                }

            case "nudge":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        return "用法：/ledger nudge <小心思内容>";
                    }
                    var row = await ledger.AddNudgeAsync(headNodeId, arg, now: now, ct: ct).ConfigureAwait(false);
                    return $"已挂入一次性小心思 [{ShortKey(row.LogicalKey)}]：{row.Content}";
                }

            case "propose":
                {
                    (string content, string reason) = SplitPipe(arg);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return "用法：/ledger propose <避雷规则> [| 原因]";
                    }
                    var row = await ledger.ProposeTabooAsync(headNodeId, content, reason: reason, now: now, ct: ct).ConfigureAwait(false);
                    return $"已收入待审批列表 [{ShortKey(row.LogicalKey)}]（pending_approval，未批准前不生效）：{row.Content}";
                }

            case "done":
            case "cancel":
                {
                    ProspectiveLedgerRow? target = ResolveLedgerRow(headNodeId, arg);
                    if (target is null)
                    {
                        return $"未找到账本条目：{arg}";
                    }
                    string status = action == "done" ? "done" : "cancelled";
                    await ledger.CompleteOrCancelAsync(headNodeId, target.LogicalKey, status, ct).ConfigureAwait(false);
                    return $"条目 [{ShortKey(target.LogicalKey)}] 已标记为 {status}。";
                }

            case "approve":
                {
                    ProspectiveLedgerRow? target = ResolveLedgerRow(headNodeId, arg);
                    if (target is null || target.EntryKind is not (CompanionLedgerService.KindTaboo or CompanionLedgerService.KindAirLesson))
                    {
                        return $"未找到可审批的避雷或读空气规则：{arg}";
                    }
                    ProspectiveLedgerRow? approved = target.EntryKind == CompanionLedgerService.KindAirLesson
                        ? await ledger.ApproveAirLessonAsync(headNodeId, target.LogicalKey, now: now, ct: ct).ConfigureAwait(false)
                        : await ledger.ApproveTabooAsync(headNodeId, target.LogicalKey, now: now, ct: ct).ConfigureAwait(false);
                    return approved is null
                        ? $"审批失败：{arg}"
                        : $"规则 [{ShortKey(approved.LogicalKey)}] 已批准生效：{approved.Content}";
                }

            case "reject":
                {
                    ProspectiveLedgerRow? target = ResolveLedgerRow(headNodeId, arg);
                    if (target is null || target.EntryKind is not (CompanionLedgerService.KindTaboo or CompanionLedgerService.KindAirLesson))
                    {
                        return $"未找到可驳回的避雷或读空气规则：{arg}";
                    }
                    await ledger.CompleteOrCancelAsync(headNodeId, target.LogicalKey, "rejected", ct).ConfigureAwait(false);
                    return $"规则 [{ShortKey(target.LogicalKey)}] 已驳回停用：{target.Content}";
                }

            default:
                return """
                    轻账本指令（/ledger）：
                    /ledger status —— 查看约定、小心思与待批/生效规则
                    /ledger promise <内容> [| 提示] —— 记下约定
                    /ledger nudge <内容> —— 挂入一次性小心思
                    /ledger done <key> / cancel <key> —— 完结或取消
                    /ledger propose <规则> [| 原因] —— 提交待批避雷规则
                    /ledger approve <key> / reject <key> —— 批准或驳回规则
                    """;
        }
    }

    private ProspectiveLedgerRow? ResolveLedgerRow(uint headNodeId, string keyOrSuffix)
    {
        if (string.IsNullOrWhiteSpace(keyOrSuffix))
        {
            return null;
        }
        string needle = keyOrSuffix.Trim();
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        return visible.FirstOrDefault(r =>
            string.Equals(r.LogicalKey, needle, StringComparison.OrdinalIgnoreCase) ||
            r.LogicalKey.EndsWith(needle, StringComparison.OrdinalIgnoreCase) ||
            r.RowId.ToString(CultureInfo.InvariantCulture) == needle);
    }

    private static string ShortKey(string logicalKey)
    {
        int idx = logicalKey.LastIndexOf(':');
        return idx >= 0 && idx + 1 < logicalKey.Length ? logicalKey[(idx + 1)..] : logicalKey;
    }

    private static (string Action, string Arg) SplitActionAndArg(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return (string.Empty, string.Empty);
        int sp = input.IndexOfAny([' ', '\t', '\r', '\n']);
        if (sp < 0) return (input.ToLowerInvariant(), string.Empty);
        return (input[..sp].Trim().ToLowerInvariant(), input[(sp + 1)..].Trim());
    }

    private static (string Left, string Right) SplitPipe(string input)
    {
        int idx = input.IndexOf('|');
        if (idx < 0) return (input.Trim(), string.Empty);
        return (input[..idx].Trim(), input[(idx + 1)..].Trim());
    }
}
