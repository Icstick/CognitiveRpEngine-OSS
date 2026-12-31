using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

public sealed record ProactiveOptions(
    bool Enabled = true,
    int AwakeStartHour = 8,
    int AwakeEndHour = 22,
    double MinSilenceHours = 4.0,
    double CooldownHours = 8.0,
    int DailyLimit = 1,
    double LingeringThreshold = 42.0,
    double AbsenceProactiveHours = 24.0,
    double PromiseCooldownHours = 24.0,
    double PromiseMinAgeHours = 12.0,
    double UtilityThreshold = 0.50,
    double IntentTtlSeconds = 3600.0,
    bool EnableLifeSliceFallback = true);

public sealed record ProactiveEvaluationResult(
    bool ShouldTrigger,
    string Reason,
    string EntryKind,
    string BlockedBy,
    string Tier2Cue,
    bool AllowActiveSilence,
    double UtilityScore,
    int WithdrawnCount,
    string? IntentId = null,
    string? SourceLogicalKey = null);

/// <summary>
/// 7-Gate Replannable Proactive Queue on 60s 0-LLM heartbeat:
/// P1 nudge > P2 due promise > P3 lingering/absence > P4 life slice.
/// Uses read-only projection from 300s-aligned anchor and persists queue via IProactiveQueueStore.
/// </summary>
public sealed class CompanionProactiveScheduler
{
    private readonly IProactiveQueueStore _queueStore;
    private readonly ICowRecordStore _cowStore;
    private readonly ITimelineReadStore _timelineStore;
    private readonly CompanionLedgerService _ledgerService;
    private readonly CompanionContextRenderer _renderer;
    private readonly IClockProvider? _clock;
    private readonly ImmutableHashSet<string> _privateSessionWhitelist;
    private volatile ProactiveOptions _defaultOptions = new();

    public ProactiveOptions DefaultOptions
    {
        get => _defaultOptions;
        set => _defaultOptions = value ?? new ProactiveOptions();
    }

    public CompanionProactiveScheduler(
        IProactiveQueueStore queueStore,
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        CompanionLedgerService ledgerService,
        CompanionContextRenderer renderer,
        IClockProvider? clock = null,
        IEnumerable<string>? privateSessionWhitelist = null)
    {
        _queueStore = queueStore ?? throw new ArgumentNullException(nameof(queueStore));
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _timelineStore = timelineStore ?? throw new ArgumentNullException(nameof(timelineStore));
        _ledgerService = ledgerService ?? throw new ArgumentNullException(nameof(ledgerService));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _clock = clock;
        _privateSessionWhitelist = privateSessionWhitelist is null
            ? ImmutableHashSet<string>.Empty
            : privateSessionWhitelist
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToImmutableHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// 60s 0-LLM heartbeat evaluation using read-only homeostasis projection (never mutates aligned anchor).
    /// </summary>
    public async ValueTask<ProactiveEvaluationResult> EvaluateHeartbeatAsync(
        string sessionKey,
        uint headNodeId,
        string characterId,
        ChannelScope channelScope,
        CompanionHomeostasisEngine engine,
        ProactiveOptions? options = null,
        string? lifestyleDecision = null,
        double? now = null,
        bool dispatchImmediately = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        options ??= _defaultOptions;

        double ts = ResolveNow(now);
        string cleanKey = (sessionKey ?? string.Empty).Trim();
        if (cleanKey.Length == 0)
        {
            return Blocked("missing_session_key", 0);
        }

        var snapshot = _queueStore.GetSnapshot(cleanKey);

        // Read-only projection from 300s-aligned anchor (never mutates engine on <300s heartbeat).
        var projectedState = engine.ProjectStateReadOnly(ts);
        var flags = engine.ExternalFlags(ts);

        // Gate 5 (Replannable Withdrawal) always runs first to cancel stale/resolved/active-user pending pings.
        var (cleanedSnapshot, withdrawnCount) = ReconcileAndWithdrawPending(
            snapshot,
            cleanKey,
            headNodeId,
            engine,
            flags,
            ts,
            options);

        if (withdrawnCount > 0)
        {
            cleanedSnapshot = SyncAnchorMetadata(cleanedSnapshot, engine);
            await _queueStore.SaveSnapshotAsync(cleanKey, cleanedSnapshot, ct).ConfigureAwait(false);
        }

        // Gate 1: Private Whitelist.
        if (!options.Enabled)
        {
            return Blocked("disabled", withdrawnCount);
        }
        if (channelScope != ChannelScope.Private)
        {
            return Blocked("non_private_channel", withdrawnCount);
        }
        if (_privateSessionWhitelist.Count > 0 && !_privateSessionWhitelist.Contains(cleanKey))
        {
            return Blocked("not_in_private_whitelist", withdrawnCount);
        }

        // Gate 2: Awake Physiological Window [08:00, 22:00) & not sleeping/drowsy/quiet.
        if (!IsInAwakeWindow(ts, options.AwakeStartHour, options.AwakeEndHour, engine.TimeZone))
        {
            return Blocked("outside_awake_window", withdrawnCount);
        }
        if (string.Equals(lifestyleDecision, "defer", StringComparison.OrdinalIgnoreCase)
            || flags.BodySleeping
            || flags.MaiWeaveSleeping
            || flags.MaiWeaveQuiet
            || flags.DrowsyAdenosine)
        {
            return Blocked("physiological_or_lifestyle_deferred", withdrawnCount);
        }

        // Gate 3: Daily Cap & Cooldown (>= 8h).
        int cap = Math.Max(0, options.DailyLimit);
        int todayCount = EffectiveDailyCount(cleanedSnapshot, ts, engine.TimeZone);
        if (cap == 0 || todayCount >= cap)
        {
            return Blocked("daily_limit_reached", withdrawnCount);
        }

        double cooldownSeconds = Math.Max(0.0, options.CooldownHours) * 3600.0;
        if (cleanedSnapshot.LastTriggerTs > 0.0 && (ts - cleanedSnapshot.LastTriggerTs) < cooldownSeconds)
        {
            return Blocked("cooldown_active", withdrawnCount);
        }

        // Gate 4: Bidirectional 4h Silence.
        double silenceSeconds = Math.Max(0.0, options.MinSilenceHours) * 3600.0;
        if (silenceSeconds > 0.0)
        {
            if ((engine.LastUserMsgTs > 0.0 && (ts - engine.LastUserMsgTs) < silenceSeconds)
                || (engine.LastBotSendTs > 0.0 && (ts - engine.LastBotSendTs) < silenceSeconds))
            {
                return Blocked("recent_activity_silence", withdrawnCount);
            }
        }

        // Check if a surviving replannable pending intent is already ready to fire.
        var readyPending = cleanedSnapshot.PendingIntents.IsDefaultOrEmpty
            ? null
            : cleanedSnapshot.PendingIntents.FirstOrDefault(p =>
                string.Equals(p.Status, "pending", StringComparison.OrdinalIgnoreCase)
                && p.ScheduledWallTs <= ts);

        // Select highest-priority candidate: P1 nudge > P2 due promise > P3 lingering/absence > P4 life slice.
        CandidateIntent? candidate = readyPending is not null
            ? new CandidateIntent(readyPending.EntryKind, readyPending.EntryKind, readyPending.Content, readyPending.IntentId, null, BaseUtilityFor(readyPending.EntryKind))
            : SelectCandidate(headNodeId, characterId, engine, projectedState, ts, options);

        if (candidate is null)
        {
            return Blocked("no_event", withdrawnCount);
        }

        // Gate 6: Utility vs Interruption Cost Threshold.
        double netUtility = ComputeNetUtility(candidate.BaseUtility, projectedState, flags);
        if (netUtility < options.UtilityThreshold)
        {
            return Blocked("below_utility_threshold", withdrawnCount, netUtility);
        }

        // Gate 7: Soft Tier-2 Delivery (AllowActiveSilence = true).
        string softCue = BuildSoftTier2Cue(candidate.EntryKind, candidate.Excerpt);
        if (softCue.Length == 0)
        {
            return Blocked("empty_sanitized_cue", withdrawnCount, netUtility);
        }

        string intentId = candidate.ExistingIntentId ?? MakeIntentId(candidate.EntryKind, ts);
        if (dispatchImmediately)
        {
            var updatedIntents = UpdateIntentStatus(cleanedSnapshot.PendingIntents, intentId, cleanKey, candidate, ts, "triggered");
            string today = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, engine.TimeZone).ToString("yyyy-MM-dd");
            int nextDaily = string.Equals(cleanedSnapshot.DailyDate, today, StringComparison.Ordinal)
                ? cleanedSnapshot.DailyCount + 1
                : 1;

            var saved = SyncAnchorMetadata(cleanedSnapshot with
            {
                LastTriggerTs = ts,
                LastReason = candidate.Reason,
                DailyDate = today,
                DailyCount = nextDaily,
                PendingIntents = updatedIntents
            }, engine);

            await _queueStore.SaveSnapshotAsync(cleanKey, saved, ct).ConfigureAwait(false);

            return new ProactiveEvaluationResult(
                ShouldTrigger: true,
                Reason: candidate.Reason,
                EntryKind: candidate.EntryKind,
                BlockedBy: string.Empty,
                Tier2Cue: softCue,
                AllowActiveSilence: true,
                UtilityScore: netUtility,
                WithdrawnCount: withdrawnCount,
                IntentId: intentId,
                SourceLogicalKey: candidate.SourceLogicalKey);
        }
        else
        {
            var staged = UpdateIntentStatus(cleanedSnapshot.PendingIntents, intentId, cleanKey, candidate, ts, "pending");
            var saved = SyncAnchorMetadata(cleanedSnapshot with { PendingIntents = staged }, engine);
            await _queueStore.SaveSnapshotAsync(cleanKey, saved, ct).ConfigureAwait(false);

            return new ProactiveEvaluationResult(
                ShouldTrigger: false,
                Reason: candidate.Reason,
                EntryKind: candidate.EntryKind,
                BlockedBy: "queued_pending",
                Tier2Cue: softCue,
                AllowActiveSilence: true,
                UtilityScore: netUtility,
                WithdrawnCount: withdrawnCount,
                IntentId: intentId,
                SourceLogicalKey: candidate.SourceLogicalKey);
        }
    }

    public async ValueTask<int> WithdrawPendingAsync(
        string sessionKey,
        string? resolvedLogicalKey = null,
        double? now = null,
        CancellationToken ct = default)
    {
        var snapshot = _queueStore.GetSnapshot(sessionKey);
        if (snapshot.PendingIntents.IsDefaultOrEmpty)
        {
            return 0;
        }

        int withdrawn = 0;
        var builder = ImmutableArray.CreateBuilder<ProactiveIntentItem>(snapshot.PendingIntents.Length);
        foreach (var item in snapshot.PendingIntents)
        {
            if (string.Equals(item.Status, "pending", StringComparison.OrdinalIgnoreCase)
                && (resolvedLogicalKey is null
                    || string.Equals(item.IntentId, resolvedLogicalKey, StringComparison.Ordinal)
                    || item.Content.Contains(resolvedLogicalKey, StringComparison.Ordinal)))
            {
                builder.Add(item with { Status = "withdrawn" });
                withdrawn++;
            }
            else
            {
                builder.Add(item);
            }
        }

        if (withdrawn > 0)
        {
            await _queueStore.SaveSnapshotAsync(
                sessionKey,
                snapshot with { PendingIntents = builder.ToImmutable() },
                ct).ConfigureAwait(false);
        }

        return withdrawn;
    }

    public static int EffectiveDailyCount(ProactiveQueueSnapshot snapshot, double wallTs, TimeZoneInfo tz)
    {
        string today = BorbelyPhysiologyModel.ToLocalDateTimeOffset(wallTs, tz).ToString("yyyy-MM-dd");
        return string.Equals(snapshot.DailyDate, today, StringComparison.Ordinal)
            ? Math.Max(0, snapshot.DailyCount)
            : 0;
    }

    private (ProactiveQueueSnapshot Snapshot, int WithdrawnCount) ReconcileAndWithdrawPending(
        ProactiveQueueSnapshot snapshot,
        string sessionKey,
        uint headNodeId,
        CompanionHomeostasisEngine engine,
        PhysiologyFlags flags,
        double ts,
        ProactiveOptions options)
    {
        if (snapshot.PendingIntents.IsDefaultOrEmpty)
        {
            return (snapshot, 0);
        }

        double silenceSeconds = Math.Max(0.0, options.MinSilenceHours) * 3600.0;
        bool userRecentlyActive = silenceSeconds > 0.0
            && engine.LastUserMsgTs > 0.0
            && (ts - engine.LastUserMsgTs) < silenceSeconds;
        bool botRecentlyActive = silenceSeconds > 0.0
            && engine.LastBotSendTs > 0.0
            && (ts - engine.LastBotSendTs) < silenceSeconds;

        // Also consult ITimelineReadStore head node in case timeline updated outside engine instance.
        bool timelineUpdatedSinceSchedule = false;
        double latestNodeWallTs = 0.0;
        if (headNodeId > 0)
        {
            var headNode = _timelineStore.GetNode(headNodeId);
            if (headNode is not null)
            {
                latestNodeWallTs = headNode.WallTs;
                timelineUpdatedSinceSchedule = silenceSeconds > 0.0 && (ts - latestNodeWallTs) < silenceSeconds;
            }
        }

        IReadOnlyList<ProspectiveLedgerRow>? visibleLedger = null;
        if (headNodeId > 0)
        {
            visibleLedger = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        }

        int withdrawn = 0;
        var builder = ImmutableArray.CreateBuilder<ProactiveIntentItem>(snapshot.PendingIntents.Length);

        foreach (var item in snapshot.PendingIntents)
        {
            if (!string.Equals(item.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                builder.Add(item);
                continue;
            }

            bool topicResolved = IsTopicResolved(item, visibleLedger);
            bool stale = (ts - item.ScheduledWallTs) > options.IntentTtlSeconds;
            bool physioSleep = flags.BodySleeping || flags.MaiWeaveSleeping || flags.MaiWeaveQuiet || flags.DrowsyAdenosine;
            bool nodeNewer = latestNodeWallTs > item.ScheduledWallTs && timelineUpdatedSinceSchedule;

            if (userRecentlyActive || botRecentlyActive || topicResolved || stale || physioSleep || nodeNewer)
            {
                builder.Add(item with { Status = "withdrawn" });
                withdrawn++;
            }
            else
            {
                builder.Add(item);
            }
        }

        return withdrawn > 0
            ? (snapshot with { PendingIntents = builder.ToImmutable() }, withdrawn)
            : (snapshot, 0);
    }

    private static bool IsTopicResolved(
        ProactiveIntentItem item,
        IReadOnlyList<ProspectiveLedgerRow>? visibleLedger)
    {
        if (visibleLedger is null)
        {
            return false;
        }

        if (item.EntryKind is CompanionLedgerService.KindNudge or CompanionLedgerService.KindPromise)
        {
            string expectedStatus = item.EntryKind == CompanionLedgerService.KindNudge ? "pending" : "open";
            bool hasOpenMatch = visibleLedger.Any(r =>
                string.Equals(r.EntryKind, item.EntryKind, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Status, expectedStatus, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(r.LogicalKey, item.IntentId, StringComparison.Ordinal)
                    || string.Equals(r.Content, item.Content, StringComparison.Ordinal)
                    || item.Content.Contains(r.Content, StringComparison.Ordinal)));

            bool explicitlyClosed = visibleLedger.Any(r =>
                string.Equals(r.EntryKind, item.EntryKind, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, expectedStatus, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(r.LogicalKey, item.IntentId, StringComparison.Ordinal)
                    || string.Equals(r.Content, item.Content, StringComparison.Ordinal)));

            if (explicitlyClosed)
            {
                return true;
            }

            if (item.IntentId.StartsWith("ledger:", StringComparison.Ordinal))
            {
                return !hasOpenMatch;
            }

            return false;
        }

        return false;
    }

    private CandidateIntent? SelectCandidate(
        uint headNodeId,
        string characterId,
        CompanionHomeostasisEngine engine,
        StateVector6D state,
        double ts,
        ProactiveOptions options)
    {
        // P1: Mature Nudge
        if (headNodeId > 0)
        {
            var picked = _ledgerService.SelectActiveForPrompt(
                headNodeId,
                ChannelScope.Private,
                ts,
                promiseCooldownSeconds: options.PromiseCooldownHours * 3600.0,
                maxTaboos: 0,
                maxGroupAirLessons: 0,
                maxPrivateAirLessons: 0);

            if (picked.Nudges.Count > 0)
            {
                var nudge = picked.Nudges[0];
                return new CandidateIntent(
                    EntryKind: CompanionLedgerService.KindNudge,
                    Reason: "nudge_ready",
                    Excerpt: CleanExcerpt(nudge.Content, 36),
                    ExistingIntentId: nudge.LogicalKey,
                    SourceLogicalKey: nudge.LogicalKey,
                    BaseUtility: 0.86);
            }

            // P2: Due Mature Promise
            var duePromise = _ledgerService.SelectMaturePromise(
                headNodeId,
                ts,
                cooldownSeconds: options.PromiseCooldownHours * 3600.0,
                minAgeSeconds: options.PromiseMinAgeHours * 3600.0);

            if (duePromise is not null)
            {
                return new CandidateIntent(
                    EntryKind: CompanionLedgerService.KindPromise,
                    Reason: "promise_due",
                    Excerpt: CleanExcerpt(duePromise.Content, 36),
                    ExistingIntentId: duePromise.LogicalKey,
                    SourceLogicalKey: duePromise.LogicalKey,
                    BaseUtility: 0.78);
            }
        }

        // P3: Lingering / Prolonged Active Absence
        double activeH = engine.LastUserMsgTs > 0.0 ? engine.ActiveAbsenceHours(ts) : 0.0;
        bool hasLingering = state.Lingering >= options.LingeringThreshold;
        bool hasAbsence = engine.LastUserMsgTs > 0.0 && activeH >= options.AbsenceProactiveHours;
        if (hasLingering || hasAbsence)
        {
            return new CandidateIntent(
                EntryKind: "lingering",
                Reason: "lingering_absence",
                Excerpt: string.Empty,
                ExistingIntentId: null,
                SourceLogicalKey: null,
                BaseUtility: 0.68);
        }

        // P4: Low-Drama Routine Life Slice
        if (options.EnableLifeSliceFallback
            && state.Energy > 45.0
            && state.Barrier < 50.0
            && state.Warmth >= 50.0)
        {
            var slice = _renderer.SampleRoutineAffordance(characterId, headNodeId, ts, engine.TimeZone);
            if (slice is not null)
            {
                return new CandidateIntent(
                    EntryKind: "life_slice",
                    Reason: "life_slice",
                    Excerpt: CleanExcerpt(slice.ResidueText, CompanionContextRenderer.MaxRoutineAffordanceChars),
                    ExistingIntentId: null,
                    SourceLogicalKey: slice.SliceId,
                    BaseUtility: 0.58);
            }
        }

        return null;
    }

    private static double ComputeNetUtility(double baseUtility, StateVector6D state, PhysiologyFlags flags)
    {
        double utility = baseUtility
            + 0.12 * Math.Clamp((state.Lingering - 15.0) / 50.0, 0.0, 1.0)
            + 0.08 * Math.Clamp((state.Warmth - 50.0) / 50.0, -0.5, 1.0);

        double cost = 0.0;
        if (state.Energy <= 35.0) cost += 0.22;
        else if (state.Energy <= 45.0) cost += 0.08;

        if (state.Barrier >= 60.0) cost += 0.30;
        else if (state.Barrier >= 50.0) cost += 0.12;

        if (flags.HighStress) cost += 0.25;
        if (flags.LowGlucose) cost += 0.20;

        return Math.Clamp(utility - cost, 0.0, 1.0);
    }

    private static string BuildSoftTier2Cue(string entryKind, string excerpt)
    {
        string clean = CompanionContextRenderer.SanitizeProse(excerpt).Trim().TrimEnd('。');
        string cue = entryKind switch
        {
            CompanionLedgerService.KindNudge when clean.Length > 0 =>
                $"私聊已静了一阵，她心里还挂着一件未开口的小念头：{clean}。顺着眼下日常轻声搭话，若觉得不合时宜也可保持沉默。",
            CompanionLedgerService.KindNudge =>
                "私聊已静了一阵，她想起先前留着还没问出口的小事。用几句轻柔日常自然搭个话头，不合时宜也可保持沉默。",
            CompanionLedgerService.KindPromise when clean.Length > 0 =>
                $"外头静了许久，她记挂着先前定下的约定：{clean}。若此刻相宜便轻声提一句近况，不合时宜也可保持沉默。",
            CompanionLedgerService.KindPromise =>
                "外头静了许久，她记挂着先前留下的约定。若此刻相宜便轻声照应一嘴，不合时宜也可保持沉默。",
            "life_slice" when clean.Length > 0 =>
                $"手边眼下正留着一点日常余绪：{clean}。若想顺手分享一两句近况就轻声开口，否则也可继续安静待着。",
            _ =>
                "隔了许久没见对方搭话，她心里悄悄挂念着，想顺着眼下的日常安静问候一两句近况，不合时宜也可保持沉默。"
        };

        cue = CompanionContextRenderer.SanitizeProse(cue);
        if (cue.Length > CompanionContextRenderer.DefaultMaxChars)
        {
            cue = cue[..(CompanionContextRenderer.DefaultMaxChars - 1)].TrimEnd('，', '、', '。') + "。";
        }
        return cue;
    }

    private static string CleanExcerpt(string? raw, int limit)
    {
        string clean = CompanionContextRenderer.SanitizeProse(raw);
        if (clean.Length > limit)
        {
            clean = clean[..limit].TrimEnd('，', '。', '；', '、', ' ') + "…";
        }
        return clean;
    }

    private static double BaseUtilityFor(string entryKind) => entryKind switch
    {
        CompanionLedgerService.KindNudge => 0.86,
        CompanionLedgerService.KindPromise => 0.78,
        "lingering" => 0.68,
        _ => 0.58
    };

    private static bool IsInAwakeWindow(double ts, int startHour, int endHour, TimeZoneInfo tz)
    {
        int hour = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, tz).Hour;
        int sh = ((startHour % 24) + 24) % 24;
        int eh = ((endHour % 24) + 24) % 24;
        if (sh == eh) return true;
        if (sh < eh) return hour >= sh && hour < eh;
        return hour >= sh || hour < eh;
    }

    private static ImmutableArray<ProactiveIntentItem> UpdateIntentStatus(
        ImmutableArray<ProactiveIntentItem> existing,
        string intentId,
        string sessionKey,
        CandidateIntent candidate,
        double ts,
        string newStatus)
    {
        var builder = ImmutableArray.CreateBuilder<ProactiveIntentItem>();
        bool found = false;
        if (!existing.IsDefaultOrEmpty)
        {
            foreach (var item in existing)
            {
                if (string.Equals(item.IntentId, intentId, StringComparison.Ordinal))
                {
                    builder.Add(item with { Status = newStatus });
                    found = true;
                }
                else
                {
                    builder.Add(item);
                }
            }
        }

        if (!found)
        {
            builder.Add(new ProactiveIntentItem(
                IntentId: intentId,
                SessionKey: sessionKey,
                EntryKind: candidate.EntryKind,
                Content: candidate.Excerpt,
                ScheduledWallTs: ts,
                Status: newStatus));
        }

        // Keep queue bounded so stale history never grows unboundedly.
        while (builder.Count > 16)
        {
            builder.RemoveAt(0);
        }

        return builder.ToImmutable();
    }

    private static ProactiveQueueSnapshot SyncAnchorMetadata(
        ProactiveQueueSnapshot snapshot,
        CompanionHomeostasisEngine engine) =>
        snapshot with
        {
            AlignedAnchorWallTs = engine.AlignedAnchorWallTs,
            PendingUnalignedSeconds = engine.PendingUnalignedSeconds
        };

    private static ProactiveEvaluationResult Blocked(string reason, int withdrawnCount, double utility = 0.0) =>
        new(
            ShouldTrigger: false,
            Reason: string.Empty,
            EntryKind: string.Empty,
            BlockedBy: reason,
            Tier2Cue: string.Empty,
            AllowActiveSilence: true,
            UtilityScore: utility,
            WithdrawnCount: withdrawnCount);

    private static string MakeIntentId(string kind, double ts) =>
        $"pi:{kind}:{(long)Math.Round(ts * 1000.0)}";

    private double ResolveNow(double? now) =>
        now ?? _clock?.CurrentWallUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private sealed record CandidateIntent(
        string EntryKind,
        string Reason,
        string Excerpt,
        string? ExistingIntentId,
        string? SourceLogicalKey,
        double BaseUtility);
}
