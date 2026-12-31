using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Theatre;

public static class ForeshadowingTier
{
    public const string Strategic = "strategic";
    public const string Operational = "operational";
    public const string Tactical = "tactical";

    public static bool IsValid(string? scope) =>
        string.Equals(scope, Strategic, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scope, Operational, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scope, Tactical, StringComparison.OrdinalIgnoreCase);
}

public static class ForeshadowingStatus
{
    public const string Planted = "planted";
    public const string Hinted = "hinted";
    public const string PaidOff = "paid_off";
    public const string Overdue = "overdue";
    public const string Abandoned = "abandoned";

    public static string Normalize(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return Planted;
        }

        return status.Trim().ToLowerInvariant() switch
        {
            "planted" => Planted,
            "hinted" => Hinted,
            "paidoff" or "paid_off" or "paid-off" => PaidOff,
            "overdue" => Overdue,
            "abandoned" => Abandoned,
            var other => other
        };
    }
}

public sealed record ForeshadowingAuditResult(
    int ActiveCount,
    int OverdueCount,
    int PaidOffInChapterCount,
    bool NonUrgentPayoffBlocked,
    ImmutableArray<ProspectiveLedgerRow> UrgentItems,
    ImmutableArray<ProspectiveLedgerRow> OverdueItems);

/// <summary>
/// 3-tier Foreshadowing Ledger backed by ICowRecordStore (ProspectiveLedgerRow).
/// Tracks strategic / operational / tactical threads across planted -> hinted -> paid_off | overdue | abandoned
/// and blocks non-urgent payoffs once chapter_payoffs >= 3 to prevent cluttered finale overload.
/// </summary>
public sealed class ForeshadowingLedger
{
    public const string ForeshadowEntryKind = "foreshadow";

    private readonly int _maxNonUrgentChapterPayoffs;

    public ForeshadowingLedger(int maxNonUrgentChapterPayoffs = 3)
    {
        _maxNonUrgentChapterPayoffs = Math.Max(1, maxNonUrgentChapterPayoffs);
    }

    public static bool IsForeshadowRow(ProspectiveLedgerRow row) =>
        string.Equals(row.EntryKind, ForeshadowEntryKind, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(row.EntryKind, "foreshadowing", StringComparison.OrdinalIgnoreCase);

    public bool IsNonUrgentPayoffBlocked(int chapterPayoffs) => chapterPayoffs >= _maxNonUrgentChapterPayoffs;

    public bool CanPayOff(ProspectiveLedgerRow item, int currentBeat, int chapterPayoffs)
    {
        if (!IsForeshadowRow(item))
        {
            return false;
        }

        if (string.Equals(item.Status, ForeshadowingStatus.PaidOff, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Status, ForeshadowingStatus.Abandoned, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool isUrgent = IsUrgent(item, currentBeat);
        if (!isUrgent && IsNonUrgentPayoffBlocked(chapterPayoffs))
        {
            return false;
        }

        return true;
    }

    public static bool IsUrgent(ProspectiveLedgerRow item, int currentBeat)
    {
        if (string.Equals(item.Status, ForeshadowingStatus.Overdue, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (item.ExpectedPayoffBeat > 0 && currentBeat >= item.ExpectedPayoffBeat)
        {
            return true;
        }

        if (string.Equals(item.Scope, ForeshadowingTier.Strategic, StringComparison.OrdinalIgnoreCase) &&
            item.ExpectedPayoffBeat > 0 &&
            currentBeat + 2 >= item.ExpectedPayoffBeat)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes normalized urgency [0, 1] for a candidate Storylet relative to active foreshadowing threads.
    /// Blocks non-urgent payoff urgency when chapterPayoffs >= 3.
    /// </summary>
    public float ComputeUrgencyForBeat(
        StoryletSpec beat,
        IReadOnlyList<ProspectiveLedgerRow> visibleLedger,
        int currentBeat,
        int chapterPayoffs)
    {
        ArgumentNullException.ThrowIfNull(beat);
        ArgumentNullException.ThrowIfNull(visibleLedger);

        float maxUrgency = 0f;
        bool blockNonUrgent = IsNonUrgentPayoffBlocked(chapterPayoffs);

        foreach (ProspectiveLedgerRow row in visibleLedger)
        {
            if (!IsForeshadowRow(row))
            {
                continue;
            }

            if (string.Equals(row.Status, ForeshadowingStatus.PaidOff, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.Status, ForeshadowingStatus.Abandoned, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!MatchesBeat(row, beat))
            {
                continue;
            }

            bool isUrgent = IsUrgent(row, currentBeat);
            if (blockNonUrgent && !isUrgent)
            {
                continue;
            }

            float tierWeight = row.Scope.ToLowerInvariant() switch
            {
                ForeshadowingTier.Strategic => 1.0f,
                ForeshadowingTier.Operational => 0.85f,
                _ => 0.70f
            };

            float timingUrgency;
            if (string.Equals(row.Status, ForeshadowingStatus.Overdue, StringComparison.OrdinalIgnoreCase) ||
                (row.ExpectedPayoffBeat > 0 && currentBeat > row.ExpectedPayoffBeat + 5))
            {
                timingUrgency = 1.0f;
            }
            else if (row.ExpectedPayoffBeat > 0)
            {
                int delta = row.ExpectedPayoffBeat - currentBeat;
                if (delta <= 0)
                {
                    timingUrgency = 0.92f;
                }
                else if (delta <= 3)
                {
                    timingUrgency = 0.65f + (3 - delta) * 0.08f;
                }
                else
                {
                    int sinceLastHint = Math.Max(0, currentBeat - row.LastHintedBeat);
                    timingUrgency = sinceLastHint >= 5 ? 0.45f : 0.20f;
                }
            }
            else
            {
                int sinceLastHint = Math.Max(0, currentBeat - row.LastHintedBeat);
                timingUrgency = sinceLastHint >= 5 ? 0.50f : 0.25f;
            }

            float combined = Math.Clamp(tierWeight * timingUrgency, 0f, 1f);
            if (combined > maxUrgency)
            {
                maxUrgency = combined;
            }
        }

        return maxUrgency;
    }

    public ForeshadowingAuditResult Audit(
        IReadOnlyList<ProspectiveLedgerRow> visibleLedger,
        int currentBeat,
        int chapterPayoffs)
    {
        ArgumentNullException.ThrowIfNull(visibleLedger);

        int active = 0;
        var urgent = ImmutableArray.CreateBuilder<ProspectiveLedgerRow>();
        var overdue = ImmutableArray.CreateBuilder<ProspectiveLedgerRow>();

        foreach (ProspectiveLedgerRow row in visibleLedger)
        {
            if (!IsForeshadowRow(row))
            {
                continue;
            }

            if (string.Equals(row.Status, ForeshadowingStatus.PaidOff, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.Status, ForeshadowingStatus.Abandoned, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            active++;

            bool isOverdue = string.Equals(row.Status, ForeshadowingStatus.Overdue, StringComparison.OrdinalIgnoreCase) ||
                             (row.ExpectedPayoffBeat > 0 && currentBeat > row.ExpectedPayoffBeat + 5);

            if (isOverdue)
            {
                overdue.Add(row);
            }

            if (isOverdue || IsUrgent(row, currentBeat))
            {
                urgent.Add(row);
            }
        }

        return new ForeshadowingAuditResult(
            active,
            overdue.Count,
            chapterPayoffs,
            IsNonUrgentPayoffBlocked(chapterPayoffs),
            urgent.ToImmutable(),
            overdue.ToImmutable());
    }

    public async ValueTask<ProspectiveLedgerRow> PlantAsync(
        ICowRecordStore store,
        uint headNodeId,
        string foreshadowId,
        string tier,
        string content,
        double sceneTs,
        int expectedPayoffBeat,
        ImmutableArray<string> anchorTags,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        string normalizedTier = ForeshadowingTier.IsValid(tier) ? tier.ToLowerInvariant() : ForeshadowingTier.Tactical;
        string logicalKey = TheatreKeyHelper.MakeLogicalKey("foreshadow", foreshadowId);

        var row = ProspectiveLedgerRow.Create(
            rowId: 0,
            logicalKey: logicalKey,
            bornNodeId: headNodeId,
            retiredAtNodeId: null,
            provenanceNodeIds: [headNodeId],
            entryKind: ForeshadowEntryKind,
            scope: normalizedTier,
            content: content,
            status: ForeshadowingStatus.Planted,
            approval: ApprovalStatus.AutoLowRisk,
            createdAtTs: sceneTs,
            lastRemindedAtTs: sceneTs,
            cooldownSeconds: 0.0,
            minGapSeconds: 0.0,
            expectedPayoffBeat: expectedPayoffBeat,
            lastHintedBeat: 0,
            anchorTags: anchorTags);

        uint assignedId = await store.AppendAsync(row, ct).ConfigureAwait(false);
        return row with { RowId = assignedId };
    }

    public async ValueTask<ProspectiveLedgerRow?> TransitionStatusAsync(
        ICowRecordStore store,
        ProspectiveLedgerRow existing,
        uint headNodeId,
        string targetStatus,
        int currentBeat,
        double currentSceneTs,
        int chapterPayoffs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(existing);

        if (string.Equals(targetStatus, ForeshadowingStatus.PaidOff, StringComparison.OrdinalIgnoreCase) &&
            !CanPayOff(existing, currentBeat, chapterPayoffs))
        {
            return null;
        }

        if (string.Equals(existing.Status, ForeshadowingStatus.PaidOff, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(existing.Status, ForeshadowingStatus.Abandoned, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        await store.RetireAsync(existing.LogicalKey, headNodeId, ct).ConfigureAwait(false);

        int nextLastHintedBeat = string.Equals(targetStatus, ForeshadowingStatus.Hinted, StringComparison.OrdinalIgnoreCase)
            ? currentBeat
            : existing.LastHintedBeat;

        ImmutableArray<uint> nextProvenance = existing.ProvenanceNodeIds.IsDefault
            ? [headNodeId]
            : existing.ProvenanceNodeIds.Contains(headNodeId)
                ? existing.ProvenanceNodeIds
                : existing.ProvenanceNodeIds.Add(headNodeId);

        ProspectiveLedgerRow updated = existing with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = null,
            ProvenanceNodeIds = nextProvenance,
            Status = targetStatus,
            LastRemindedAtTs = currentSceneTs,
            LastHintedBeat = nextLastHintedBeat
        };

        uint assignedId = await store.AppendAsync(updated, ct).ConfigureAwait(false);
        return updated with { RowId = assignedId };
    }

    public async ValueTask<int> MarkOverdueRowsAsync(
        ICowRecordStore store,
        uint headNodeId,
        int currentBeat,
        double currentSceneTs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        IReadOnlyList<ProspectiveLedgerRow> visible = store.GetVisible<ProspectiveLedgerRow>(headNodeId);
        int transitioned = 0;

        foreach (ProspectiveLedgerRow row in visible)
        {
            if (!IsForeshadowRow(row))
            {
                continue;
            }

            if ((string.Equals(row.Status, ForeshadowingStatus.Planted, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(row.Status, ForeshadowingStatus.Hinted, StringComparison.OrdinalIgnoreCase)) &&
                row.ExpectedPayoffBeat > 0 &&
                currentBeat > row.ExpectedPayoffBeat + 5)
            {
                ProspectiveLedgerRow? updated = await TransitionStatusAsync(
                    store,
                    row,
                    headNodeId,
                    ForeshadowingStatus.Overdue,
                    currentBeat,
                    currentSceneTs,
                    chapterPayoffs: 0,
                    ct).ConfigureAwait(false);

                if (updated is not null)
                {
                    transitioned++;
                }
            }
        }

        return transitioned;
    }

    private static bool MatchesBeat(ProspectiveLedgerRow row, StoryletSpec beat)
    {
        if (!row.AnchorTags.IsDefaultOrEmpty)
        {
            foreach (string tag in row.AnchorTags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                {
                    continue;
                }

                if (string.Equals(tag, beat.StoryletId, StringComparison.OrdinalIgnoreCase) ||
                    beat.StoryletId.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    beat.NlTriggerDesc.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    beat.ActorWant.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    beat.ActiveFriction.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    beat.MoodMotif.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    beat.HookType.Contains(tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(row.Content) &&
            (beat.NlTriggerDesc.Contains(row.Content, StringComparison.OrdinalIgnoreCase) ||
             row.Content.Contains(beat.StoryletId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }
}
