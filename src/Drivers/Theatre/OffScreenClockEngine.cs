using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Theatre;

public sealed record OffScreenClockStepResult(
    ImmutableArray<OffScreenClockRow> UpdatedClocks,
    ImmutableArray<string> LeakedRumorCues,
    ImmutableArray<string> UnlockedStoryletIds);

/// <summary>
/// Blades-in-the-Dark style 4/6/8-segment off-screen progress clocks.
/// Advances strictly on SceneTs increments; at >= 50% leaks RumorTraceCues,
/// and at 100% unlocks the ConsequenceStoryletId.
/// </summary>
public sealed class OffScreenClockEngine
{
    public static OffScreenClockStepResult EvaluateStep(
        IReadOnlyList<OffScreenClockRow> clocks,
        double currentSceneTs)
    {
        ArgumentNullException.ThrowIfNull(clocks);

        var updated = ImmutableArray.CreateBuilder<OffScreenClockRow>();
        var rumors = ImmutableArray.CreateBuilder<string>();
        var unlocked = ImmutableArray.CreateBuilder<string>();

        foreach (OffScreenClockRow clock in clocks)
        {
            int maxSegments = NormalizeMaxSegments(clock.MaxSegments);
            int currentSegments = Math.Clamp(clock.CurrentSegments, 0, maxSegments);
            double interval = clock.AdvanceEverySceneSeconds;
            double lastAdvancedTs = clock.LastAdvancedSceneTs;

            int newSegments = currentSegments;
            double newLastTs = lastAdvancedTs;

            if (interval > 0.0 && currentSegments < maxSegments && currentSceneTs - lastAdvancedTs >= interval)
            {
                int steps = (int)Math.Floor((currentSceneTs - lastAdvancedTs) / interval);
                if (steps > 0)
                {
                    newSegments = Math.Min(maxSegments, currentSegments + steps);
                    newLastTs = lastAdvancedTs + steps * interval;
                }
            }

            bool isHalfOrMore = newSegments * 2 >= maxSegments;
            bool isComplete = newSegments >= maxSegments;

            if (isHalfOrMore && !isComplete && !clock.RumorTraceCues.IsDefaultOrEmpty)
            {
                // Leak progressive rumor cues based on progress beyond 50%
                int halfIdx = Math.Max(0, newSegments - (maxSegments + 1) / 2);
                int cueIndex = Math.Min(clock.RumorTraceCues.Length - 1, halfIdx);
                rumors.Add(clock.RumorTraceCues[cueIndex]);
            }

            if (isComplete && !string.IsNullOrWhiteSpace(clock.ConsequenceStoryletId))
            {
                unlocked.Add(clock.ConsequenceStoryletId);
            }

            if (newSegments != clock.CurrentSegments ||
                Math.Abs(newLastTs - clock.LastAdvancedSceneTs) > 1e-6 ||
                maxSegments != clock.MaxSegments)
            {
                updated.Add(clock with
                {
                    CurrentSegments = newSegments,
                    MaxSegments = maxSegments,
                    LastAdvancedSceneTs = newLastTs
                });
            }
        }

        return new OffScreenClockStepResult(
            updated.ToImmutable(),
            rumors.Distinct(StringComparer.Ordinal).ToImmutableArray(),
            unlocked.Distinct(StringComparer.Ordinal).ToImmutableArray());
    }

    public async ValueTask<OffScreenClockStepResult> AdvanceAndPersistAsync(
        ICowRecordStore store,
        uint headNodeId,
        double currentSceneTs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        IReadOnlyList<OffScreenClockRow> visible = store.GetVisible<OffScreenClockRow>(headNodeId);
        OffScreenClockStepResult result = EvaluateStep(visible, currentSceneTs);

        if (result.UpdatedClocks.IsEmpty)
        {
            return result;
        }

        var persisted = ImmutableArray.CreateBuilder<OffScreenClockRow>(result.UpdatedClocks.Length);
        foreach (OffScreenClockRow updatedClock in result.UpdatedClocks)
        {
            await store.RetireAsync(updatedClock.LogicalKey, headNodeId, ct).ConfigureAwait(false);
            ImmutableArray<uint> provenance = updatedClock.ProvenanceNodeIds.IsDefault
                ? [headNodeId]
                : updatedClock.ProvenanceNodeIds.Contains(headNodeId)
                    ? updatedClock.ProvenanceNodeIds
                    : updatedClock.ProvenanceNodeIds.Add(headNodeId);

            OffScreenClockRow nextRow = updatedClock with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = null,
                ProvenanceNodeIds = provenance
            };

            uint rowId = await store.AppendAsync(nextRow, ct).ConfigureAwait(false);
            persisted.Add(nextRow with { RowId = rowId });
        }

        return result with { UpdatedClocks = persisted.ToImmutable() };
    }

    public static int NormalizeMaxSegments(int maxSegments) => maxSegments switch
    {
        <= 4 => 4,
        <= 6 => 6,
        _ => 8
    };
}
