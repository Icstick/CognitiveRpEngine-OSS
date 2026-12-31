using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

public sealed record ActiveLedgerSelection(
    IReadOnlyList<ProspectiveLedgerRow> Promises,
    IReadOnlyList<ProspectiveLedgerRow> Nudges,
    IReadOnlyList<ProspectiveLedgerRow> Taboos,
    IReadOnlyList<ProspectiveLedgerRow> AirLessons)
{
    public static readonly ActiveLedgerSelection Empty = new(
        Array.Empty<ProspectiveLedgerRow>(),
        Array.Empty<ProspectiveLedgerRow>(),
        Array.Empty<ProspectiveLedgerRow>(),
        Array.Empty<ProspectiveLedgerRow>());

    public bool HasAny =>
        Promises.Count > 0 || Nudges.Count > 0 || Taboos.Count > 0 || AirLessons.Count > 0;
}

public sealed class CompanionLedgerService
{
    public const string KindPromise = "promise";
    public const string KindNudge = "nudge";
    public const string KindTaboo = "taboo";
    public const string KindAirLesson = "air_lesson";

    public const string ScopePrivate = "private";
    public const string ScopeGroup = "group";

    public const int DefaultMaxTaboos = 2;
    public const int DefaultMaxGroupAirLessons = 4;
    public const int DefaultMaxPrivateAirLessons = 2;
    public const double DefaultPromiseCooldownSeconds = 24.0 * 3600.0;

    private readonly ICowRecordStore _cowStore;
    private readonly IClockProvider? _clock;
    private readonly IGlobalSharedMemoryStore? _globalStore;
    private volatile int _maxTaboosInPrompt = DefaultMaxTaboos;
    private volatile int _maxGroupAirLessons = DefaultMaxGroupAirLessons;
    private volatile int _maxPrivateAirLessons = DefaultMaxPrivateAirLessons;

    public int MaxTaboosInPrompt => _maxTaboosInPrompt;
    public int MaxGroupAirLessons => _maxGroupAirLessons;
    public int MaxPrivateAirLessons => _maxPrivateAirLessons;

    public void UpdatePromptLimits(int? maxTaboos = null, int? maxGroupAirLessons = null, int? maxPrivateAirLessons = null)
    {
        if (maxTaboos.HasValue) _maxTaboosInPrompt = Math.Clamp(maxTaboos.Value, 0, 6);
        if (maxGroupAirLessons.HasValue) _maxGroupAirLessons = Math.Clamp(maxGroupAirLessons.Value, 0, 8);
        if (maxPrivateAirLessons.HasValue) _maxPrivateAirLessons = Math.Clamp(maxPrivateAirLessons.Value, 0, 6);
    }

    public CompanionLedgerService(
        ICowRecordStore cowStore,
        IClockProvider? clock = null,
        IGlobalSharedMemoryStore? globalStore = null)
    {
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _clock = clock;
        _globalStore = globalStore;
    }

    public async ValueTask<ProspectiveLedgerRow> AddPromiseAsync(
        uint headNodeId,
        string content,
        string person = "主人",
        string dueHint = "",
        double cooldownSeconds = DefaultPromiseCooldownSeconds,
        double? now = null,
        CancellationToken ct = default)
    {
        var cleaned = (content ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            throw new ArgumentException("Promise content cannot be empty.", nameof(content));
        }

        double ts = ResolveNow(now);
        var tags = ImmutableArray.CreateBuilder<string>();
        if (!string.IsNullOrWhiteSpace(person)) tags.Add($"person:{person.Trim()}");
        if (!string.IsNullOrWhiteSpace(dueHint)) tags.Add($"due:{dueHint.Trim()}");

        var row = ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: MakeLogicalKey(KindPromise, ScopePrivate, cleaned, ts),
            bornNodeId: headNodeId,
            retiredAtNodeId: null,
            provenanceNodeIds: [headNodeId],
            entryKind: KindPromise,
            scope: ScopePrivate,
            content: cleaned,
            status: "open",
            approval: ApprovalStatus.AutoLowRisk,
            createdAtTs: ts,
            lastRemindedAtTs: 0.0,
            cooldownSeconds: Math.Max(0.0, cooldownSeconds),
            minGapSeconds: 0.0,
            anchorTags: tags.ToImmutable());

        uint assignedId = await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
        return row with { RowId = assignedId };
    }

    public async ValueTask<ProspectiveLedgerRow> AddNudgeAsync(
        uint headNodeId,
        string content,
        double minGapHours = 2.0,
        double? now = null,
        CancellationToken ct = default)
    {
        var cleaned = (content ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            throw new ArgumentException("Nudge content cannot be empty.", nameof(content));
        }

        double ts = ResolveNow(now);
        var row = ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: MakeLogicalKey(KindNudge, ScopePrivate, cleaned, ts),
            bornNodeId: headNodeId,
            retiredAtNodeId: null,
            provenanceNodeIds: [headNodeId],
            entryKind: KindNudge,
            scope: ScopePrivate,
            content: cleaned,
            status: "pending",
            approval: ApprovalStatus.AutoLowRisk,
            createdAtTs: ts,
            lastRemindedAtTs: 0.0,
            cooldownSeconds: 0.0,
            minGapSeconds: Math.Max(0.0, minGapHours) * 3600.0);

        uint assignedId = await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
        return row with { RowId = assignedId };
    }

    public async ValueTask<ProspectiveLedgerRow> ProposeTabooAsync(
        uint headNodeId,
        string content,
        string reason = "",
        double? now = null,
        CancellationToken ct = default)
    {
        var cleaned = (content ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            throw new ArgumentException("Taboo content cannot be empty.", nameof(content));
        }
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80];
        }

        double ts = ResolveNow(now);
        var tags = string.IsNullOrWhiteSpace(reason)
            ? ImmutableArray<string>.Empty
            : ImmutableArray.Create($"reason:{reason.Trim()}");

        var row = ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: MakeLogicalKey(KindTaboo, ScopePrivate, cleaned, ts),
            bornNodeId: headNodeId,
            retiredAtNodeId: null,
            provenanceNodeIds: [headNodeId],
            entryKind: KindTaboo,
            scope: ScopePrivate,
            content: cleaned,
            status: "pending_approval",
            approval: ApprovalStatus.PendingApproval,
            createdAtTs: ts,
            lastRemindedAtTs: 0.0,
            cooldownSeconds: 0.0,
            minGapSeconds: 0.0,
            anchorTags: tags);

        uint assignedId = await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
        return row with { RowId = assignedId };
    }

    public async ValueTask<ProspectiveLedgerRow?> ApproveTabooAsync(
        uint headNodeId,
        string logicalKey,
        string? contentOverride = null,
        double? now = null,
        CancellationToken ct = default)
    {
        var existing = FindVisibleByKey(headNodeId, logicalKey, KindTaboo);
        if (existing is null)
        {
            return null;
        }

        double ts = ResolveNow(now);
        string finalContent = string.IsNullOrWhiteSpace(contentOverride)
            ? existing.Content
            : contentOverride.Trim();
        if (finalContent.Length > 80)
        {
            finalContent = finalContent[..80];
        }

        await _cowStore.RetireAsync(existing.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        var updated = existing with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = null,
            Content = finalContent,
            Status = "approved",
            Approval = ApprovalStatus.Approved,
            LastRemindedAtTs = ts,
            ProvenanceNodeIds = existing.ProvenanceNodeIds.Contains(headNodeId)
                ? existing.ProvenanceNodeIds
                : existing.ProvenanceNodeIds.Add(headNodeId)
        };
        uint assignedId = await _cowStore.AppendAsync(updated, ct).ConfigureAwait(false);
        return updated with { RowId = assignedId };
    }

    public async ValueTask<ProspectiveLedgerRow> ProposeAirLessonAsync(
        uint headNodeId,
        string content,
        string scope = ScopeGroup,
        string reason = "",
        double? now = null,
        CancellationToken ct = default)
    {
        var cleaned = (content ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            throw new ArgumentException("Air lesson content cannot be empty.", nameof(content));
        }
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80];
        }

        string normScope = NormalizeAirScope(scope);
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        foreach (var item in visible)
        {
            if (string.Equals(item.EntryKind, KindAirLesson, StringComparison.Ordinal)
                && string.Equals(NormalizeAirScope(item.Scope), normScope, StringComparison.Ordinal)
                && string.Equals(item.Content.Trim(), cleaned, StringComparison.Ordinal)
                && item.Approval is ApprovalStatus.PendingApproval or ApprovalStatus.Approved)
            {
                return item;
            }
        }

        double ts = ResolveNow(now);
        var tags = string.IsNullOrWhiteSpace(reason)
            ? ImmutableArray<string>.Empty
            : ImmutableArray.Create($"reason:{reason.Trim()}");

        var row = ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: MakeLogicalKey(KindAirLesson, normScope, cleaned, ts),
            bornNodeId: headNodeId,
            retiredAtNodeId: null,
            provenanceNodeIds: [headNodeId],
            entryKind: KindAirLesson,
            scope: normScope,
            content: cleaned,
            status: "pending_approval",
            approval: ApprovalStatus.PendingApproval,
            createdAtTs: ts,
            lastRemindedAtTs: 0.0,
            cooldownSeconds: 0.0,
            minGapSeconds: 0.0,
            anchorTags: tags);

        uint assignedId = await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
        return row with { RowId = assignedId };
    }

    /// <summary>
    /// Approves an air-reading lesson and enforces strict FIFO cap (group=4, private=2) by superseding oldest approved entries.
    /// </summary>
    public async ValueTask<ProspectiveLedgerRow?> ApproveAirLessonAsync(
        uint headNodeId,
        string logicalKey,
        string? contentOverride = null,
        string? scopeOverride = null,
        int? maxGroup = null,
        int? maxPrivate = null,
        double? now = null,
        CancellationToken ct = default)
    {
        var existing = FindVisibleByKey(headNodeId, logicalKey, KindAirLesson);
        if (existing is null)
        {
            return null;
        }

        double ts = ResolveNow(now);
        string targetScope = string.IsNullOrWhiteSpace(scopeOverride)
            ? NormalizeAirScope(existing.Scope)
            : NormalizeAirScope(scopeOverride);

        string finalContent = string.IsNullOrWhiteSpace(contentOverride)
            ? existing.Content
            : contentOverride.Trim();
        if (finalContent.Length > 80)
        {
            finalContent = finalContent[..80];
        }

        await _cowStore.RetireAsync(existing.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        var approved = existing with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = null,
            Scope = targetScope,
            Content = finalContent,
            Status = "approved",
            Approval = ApprovalStatus.Approved,
            LastRemindedAtTs = ts,
            ProvenanceNodeIds = existing.ProvenanceNodeIds.Contains(headNodeId)
                ? existing.ProvenanceNodeIds
                : existing.ProvenanceNodeIds.Add(headNodeId)
        };
        uint assignedId = await _cowStore.AppendAsync(approved, ct).ConfigureAwait(false);
        approved = approved with { RowId = assignedId };

        int effectiveMaxGroup = maxGroup ?? _maxGroupAirLessons;
        int effectiveMaxPrivate = maxPrivate ?? _maxPrivateAirLessons;
        int cap = Math.Max(1, targetScope == ScopePrivate ? effectiveMaxPrivate : effectiveMaxGroup);
        var activeInScope = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId)
            .Where(x => string.Equals(x.EntryKind, KindAirLesson, StringComparison.Ordinal)
                && NormalizeAirScope(x.Scope) == targetScope
                && x.Approval == ApprovalStatus.Approved)
            .ToList();

        if (!activeInScope.Any(x => string.Equals(x.LogicalKey, approved.LogicalKey, StringComparison.Ordinal)))
        {
            activeInScope.Add(approved);
        }

        if (activeInScope.Count > cap)
        {
            activeInScope.Sort((a, b) =>
            {
                int cmp = a.LastRemindedAtTs.CompareTo(b.LastRemindedAtTs);
                if (cmp != 0) return cmp;
                int aSelf = string.Equals(a.LogicalKey, approved.LogicalKey, StringComparison.Ordinal) ? 1 : 0;
                int bSelf = string.Equals(b.LogicalKey, approved.LogicalKey, StringComparison.Ordinal) ? 1 : 0;
                cmp = aSelf.CompareTo(bSelf);
                if (cmp != 0) return cmp;
                return a.RowId.CompareTo(b.RowId);
            });

            int evictCount = activeInScope.Count - cap;
            for (int i = 0; i < evictCount; i++)
            {
                var oldest = activeInScope[i];
                await _cowStore.RetireAsync(oldest.LogicalKey, headNodeId, ct).ConfigureAwait(false);
                var superseded = oldest with
                {
                    RowId = 0,
                    BornNodeId = headNodeId,
                    RetiredAtNodeId = headNodeId,
                    Status = "superseded",
                    Approval = ApprovalStatus.Superseded
                };
                await _cowStore.AppendAsync(superseded, ct).ConfigureAwait(false);
            }
        }

        return approved;
    }

    public async ValueTask<ProspectiveLedgerRow?> CompleteOrCancelAsync(
        uint headNodeId,
        string logicalKey,
        string newStatus,
        CancellationToken ct = default)
    {
        var existing = FindVisibleByKey(headNodeId, logicalKey, expectedKind: null);
        if (existing is null)
        {
            return null;
        }

        await _cowStore.RetireAsync(existing.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        var updated = existing with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = headNodeId,
            Status = newStatus,
            Approval = newStatus switch
            {
                "rejected" => ApprovalStatus.Rejected,
                "revoked" => ApprovalStatus.Revoked,
                "superseded" => ApprovalStatus.Superseded,
                _ => existing.Approval
            }
        };
        uint id = await _cowStore.AppendAsync(updated, ct).ConfigureAwait(false);
        return updated with { RowId = id };
    }

    public ActiveLedgerSelection SelectActiveForPrompt(
        uint headNodeId,
        ChannelScope channelScope,
        double? now = null,
        double promiseCooldownSeconds = DefaultPromiseCooldownSeconds,
        int? maxTaboos = null,
        int? maxGroupAirLessons = null,
        int? maxPrivateAirLessons = null)
    {
        double ts = ResolveNow(now);
        bool isGroup = channelScope == ChannelScope.SocialGroup;
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        IReadOnlyList<GlobalLedgerRuleEntry> globalApproved = _globalStore?.ListGlobalRules(onlyApproved: true) ?? [];
        if (visible.Count == 0 && globalApproved.Count == 0)
        {
            return ActiveLedgerSelection.Empty;
        }

        string targetAirScope = isGroup ? ScopeGroup : ScopePrivate;

        var globalTaboos = globalApproved
            .Where(g => string.Equals(g.EntryKind, KindTaboo, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(g.Scope, "both", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(g.Scope, targetAirScope, StringComparison.OrdinalIgnoreCase)))
            .Select(ToSyntheticGlobalRow);

        var globalAirLessons = globalApproved
            .Where(g => string.Equals(g.EntryKind, KindAirLesson, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(g.Scope, "both", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeAirScope(g.Scope), targetAirScope, StringComparison.OrdinalIgnoreCase)))
            .Select(ToSyntheticGlobalRow);

        int effectiveMaxTaboos = Math.Max(0, maxTaboos ?? _maxTaboosInPrompt);
        var taboos = visible
            .Where(t => string.Equals(t.EntryKind, KindTaboo, StringComparison.Ordinal)
                && t.Approval == ApprovalStatus.Approved)
            .Concat(globalTaboos)
            .OrderByDescending(t => t.LastRemindedAtTs)
            .ThenByDescending(t => t.RowId)
            .GroupBy(t => t.Content.Trim(), StringComparer.Ordinal)
            .Select(g => g.First())
            .Take(effectiveMaxTaboos)
            .ToArray();

        int airCap = Math.Max(0, isGroup ? (maxGroupAirLessons ?? _maxGroupAirLessons) : (maxPrivateAirLessons ?? _maxPrivateAirLessons));
        var airLessons = visible
            .Where(a => string.Equals(a.EntryKind, KindAirLesson, StringComparison.Ordinal)
                && NormalizeAirScope(a.Scope) == targetAirScope
                && a.Approval == ApprovalStatus.Approved)
            .Concat(globalAirLessons)
            .OrderByDescending(a => a.LastRemindedAtTs)
            .ThenByDescending(a => a.RowId)
            .GroupBy(a => a.Content.Trim(), StringComparer.Ordinal)
            .Select(g => g.First())
            .Take(airCap)
            .ToArray();

        if (isGroup)
        {
            // Strict SocialGroup isolation: mask all private promises, nudges, and private air lessons.
            return new ActiveLedgerSelection(
                Promises: Array.Empty<ProspectiveLedgerRow>(),
                Nudges: Array.Empty<ProspectiveLedgerRow>(),
                Taboos: taboos,
                AirLessons: airLessons);
        }

        double cooldown = Math.Max(0.0, promiseCooldownSeconds);
        var duePromises = visible
            .Where(p => string.Equals(p.EntryKind, KindPromise, StringComparison.Ordinal)
                && string.Equals(p.Status, "open", StringComparison.OrdinalIgnoreCase)
                && p.Approval is ApprovalStatus.AutoLowRisk or ApprovalStatus.Approved
                && (p.LastRemindedAtTs <= 0.0 || (ts - p.LastRemindedAtTs) >= (p.CooldownSeconds > 0 ? p.CooldownSeconds : cooldown)))
            .OrderBy(p => p.LastRemindedAtTs)
            .ThenBy(p => p.CreatedAtTs)
            .ThenBy(p => p.RowId)
            .Take(1)
            .ToArray();

        var dueNudges = visible
            .Where(n => string.Equals(n.EntryKind, KindNudge, StringComparison.OrdinalIgnoreCase)
                && string.Equals(n.Status, "pending", StringComparison.OrdinalIgnoreCase)
                && n.Approval is ApprovalStatus.AutoLowRisk or ApprovalStatus.Approved
                && (ts - n.CreatedAtTs) >= Math.Max(0.0, n.MinGapSeconds))
            .OrderBy(n => n.CreatedAtTs)
            .ThenBy(n => n.RowId)
            .Take(1)
            .ToArray();

        return new ActiveLedgerSelection(
            Promises: duePromises,
            Nudges: dueNudges,
            Taboos: taboos,
            AirLessons: airLessons);
    }

    public ProspectiveLedgerRow? SelectMaturePromise(
        uint headNodeId,
        double now,
        double cooldownSeconds = DefaultPromiseCooldownSeconds,
        double minAgeSeconds = 12.0 * 3600.0)
    {
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        return visible
            .Where(p => string.Equals(p.EntryKind, KindPromise, StringComparison.Ordinal)
                && string.Equals(p.Status, "open", StringComparison.OrdinalIgnoreCase)
                && p.Approval is ApprovalStatus.AutoLowRisk or ApprovalStatus.Approved
                && (now - p.CreatedAtTs) >= Math.Max(0.0, minAgeSeconds)
                && (p.LastRemindedAtTs <= 0.0 || (now - p.LastRemindedAtTs) >= Math.Max(0.0, cooldownSeconds)))
            .OrderBy(p => p.LastRemindedAtTs)
            .ThenBy(p => p.CreatedAtTs)
            .ThenBy(p => p.RowId)
            .FirstOrDefault();
    }

    public async ValueTask<bool> MarkInjectedConsumedAsync(
        uint headNodeId,
        IReadOnlyCollection<string> promiseLogicalKeys,
        IReadOnlyCollection<string> nudgeLogicalKeys,
        double? now = null,
        CancellationToken ct = default)
    {
        if ((promiseLogicalKeys is null || promiseLogicalKeys.Count == 0)
            && (nudgeLogicalKeys is null || nudgeLogicalKeys.Count == 0))
        {
            return false;
        }

        double ts = ResolveNow(now);
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        bool changed = false;

        if (promiseLogicalKeys is { Count: > 0 })
        {
            var pSet = new HashSet<string>(promiseLogicalKeys, StringComparer.Ordinal);
            foreach (var item in visible)
            {
                if (pSet.Contains(item.LogicalKey)
                    && string.Equals(item.EntryKind, KindPromise, StringComparison.Ordinal)
                    && string.Equals(item.Status, "open", StringComparison.OrdinalIgnoreCase))
                {
                    await _cowStore.RetireAsync(item.LogicalKey, headNodeId, ct).ConfigureAwait(false);
                    var updated = item with
                    {
                        RowId = 0,
                        BornNodeId = headNodeId,
                        LastRemindedAtTs = ts,
                        LastHintedBeat = item.LastHintedBeat + 1
                    };
                    await _cowStore.AppendAsync(updated, ct).ConfigureAwait(false);
                    changed = true;
                }
            }
        }

        if (nudgeLogicalKeys is { Count: > 0 })
        {
            var nSet = new HashSet<string>(nudgeLogicalKeys, StringComparer.Ordinal);
            foreach (var item in visible)
            {
                if (nSet.Contains(item.LogicalKey)
                    && string.Equals(item.EntryKind, KindNudge, StringComparison.Ordinal)
                    && string.Equals(item.Status, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    await _cowStore.RetireAsync(item.LogicalKey, headNodeId, ct).ConfigureAwait(false);
                    var used = item with
                    {
                        RowId = 0,
                        BornNodeId = headNodeId,
                        RetiredAtNodeId = headNodeId,
                        Status = "used",
                        LastRemindedAtTs = ts
                    };
                    await _cowStore.AppendAsync(used, ct).ConfigureAwait(false);
                    changed = true;
                }
            }
        }

        return changed;
    }

    public static string ExtractDueHint(ProspectiveLedgerRow row)
    {
        if (row.AnchorTags.IsDefaultOrEmpty) return string.Empty;
        foreach (var tag in row.AnchorTags)
        {
            if (tag.StartsWith("due:", StringComparison.Ordinal))
            {
                return tag[4..].Trim();
            }
        }
        return string.Empty;
    }

    private ProspectiveLedgerRow? FindVisibleByKey(uint headNodeId, string logicalKey, string? expectedKind)
    {
        var visible = _cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);
        foreach (var item in visible)
        {
            if (string.Equals(item.LogicalKey, logicalKey, StringComparison.Ordinal)
                && (expectedKind is null || string.Equals(item.EntryKind, expectedKind, StringComparison.Ordinal)))
            {
                return item;
            }
        }
        return null;
    }

    private static ProspectiveLedgerRow ToSyntheticGlobalRow(GlobalLedgerRuleEntry g) =>
        ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: g.RuleKey,
            bornNodeId: 0,
            retiredAtNodeId: null,
            provenanceNodeIds: ImmutableArray<uint>.Empty,
            entryKind: g.EntryKind,
            scope: g.Scope,
            content: g.Content,
            status: g.Status,
            approval: g.Approval,
            createdAtTs: g.CreatedAtTs,
            lastRemindedAtTs: g.UpdatedAtTs,
            cooldownSeconds: 0.0,
            minGapSeconds: 0.0,
            anchorTags: ImmutableArray.Create("global_shared"));

    private static string NormalizeAirScope(string? scope) =>
        string.Equals(scope?.Trim(), ScopePrivate, StringComparison.OrdinalIgnoreCase)
            ? ScopePrivate
            : ScopeGroup;

    private static string MakeLogicalKey(string kind, string scope, string content, double ts)
    {
        var raw = $"{kind}|{scope}|{content}|{ts:R}|{Guid.NewGuid():N}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return $"ledger:h:{Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant()}";
    }

    private double ResolveNow(double? now) =>
        now ?? _clock?.CurrentWallUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
