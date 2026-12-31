using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Theatre;

public sealed record TimeSkipDirective(
    double AdvanceSceneSeconds,
    string TargetSceneLabel,
    bool IsMajorMapTransition = false,
    ImmutableArray<string> CarriedRelationalTethers = default,
    string? TargetEnclosureConstraint = null,
    bool AdvanceChapter = false);

public sealed record TimeSkipResult(
    bool Success,
    string? FailureReason,
    SceneClockState UpdatedClock,
    SceneSpatialFrameRow? UpdatedSpatialFrame,
    ImmutableArray<FocalPropState> DecayedProps,
    OffScreenClockStepResult ClockStepResult);

/// <summary>
/// 4-step atomic convergence for TimeSkipDirective:
/// 1) Advance SceneClock (never WallTs).
/// 2) Decay FocalPropState when DecayAfterSceneSeconds elapsed (e.g., hot tea -> cold tea).
/// 3) Step OffScreenClocks (leaking 50% rumors, unlocking 100% consequence Storylets).
/// 4) Verify CarriedRelationalTethers is non-empty on IsMajorMapTransition.
/// </summary>
public sealed class TimeSkipCoordinator
{
    private readonly OffScreenClockEngine _clockEngine;

    public TimeSkipCoordinator(OffScreenClockEngine? clockEngine = null)
    {
        _clockEngine = clockEngine ?? new OffScreenClockEngine();
    }

    public TimeSkipResult Converge(
        SceneClock clock,
        TimeSkipDirective directive,
        SceneSpatialFrameRow? currentSpatialFrame,
        double spatialFrameBornSceneTs,
        IReadOnlyList<OffScreenClockRow> offScreenClocks)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(directive);
        ArgumentNullException.ThrowIfNull(offScreenClocks);

        // Step 4 pre-check (atomic validation before mutating SceneClock):
        // Major map transitions MUST carry relational tethers so we never abandon cast relationships.
        if (directive.IsMajorMapTransition && directive.CarriedRelationalTethers.IsDefaultOrEmpty)
        {
            return new TimeSkipResult(
                Success: false,
                FailureReason: "IsMajorMapTransition requires non-empty CarriedRelationalTethers (人际关系先行).",
                UpdatedClock: clock.Current,
                UpdatedSpatialFrame: currentSpatialFrame,
                DecayedProps: ImmutableArray<FocalPropState>.Empty,
                ClockStepResult: new OffScreenClockStepResult(
                    ImmutableArray<OffScreenClockRow>.Empty,
                    ImmutableArray<string>.Empty,
                    ImmutableArray<string>.Empty));
        }

        // Step 1: Advance SceneClock
        SceneClockState updatedClock = clock.ApplyTimeSkip(directive, directive.AdvanceChapter);

        // Step 2: Decay FocalPropState
        double elapsedSinceFrameBorn = Math.Max(0.0, updatedClock.SceneTs - spatialFrameBornSceneTs);
        (ImmutableArray<FocalPropState> effectiveProps, bool anyDecayed) =
            EpistemicAndSpatialEvaluator.EvaluatePropDecay(currentSpatialFrame, elapsedSinceFrameBorn);

        var decayedList = ImmutableArray.CreateBuilder<FocalPropState>();
        if (anyDecayed && currentSpatialFrame is not null)
        {
            for (int i = 0; i < effectiveProps.Length; i++)
            {
                if (!string.Equals(effectiveProps[i].PhysicalState, currentSpatialFrame.FocalProps[i].PhysicalState, StringComparison.Ordinal))
                {
                    decayedList.Add(effectiveProps[i]);
                }
            }
        }

        SceneSpatialFrameRow? updatedSpatial = currentSpatialFrame;
        if (currentSpatialFrame is not null && (anyDecayed || !string.IsNullOrWhiteSpace(directive.TargetEnclosureConstraint)))
        {
            string enclosure = !string.IsNullOrWhiteSpace(directive.TargetEnclosureConstraint)
                ? directive.TargetEnclosureConstraint
                : currentSpatialFrame.SceneEnclosureConstraint;

            updatedSpatial = currentSpatialFrame with
            {
                SceneEnclosureConstraint = enclosure,
                FocalProps = effectiveProps
            };
        }

        // Step 3: Step OffScreenClocks
        OffScreenClockStepResult clockStep = OffScreenClockEngine.EvaluateStep(offScreenClocks, updatedClock.SceneTs);

        return new TimeSkipResult(
            Success: true,
            FailureReason: null,
            UpdatedClock: updatedClock,
            UpdatedSpatialFrame: updatedSpatial,
            DecayedProps: decayedList.ToImmutable(),
            ClockStepResult: clockStep);
    }

    public async ValueTask<TimeSkipResult> ExecuteAsync(
        SceneClock clock,
        TimeSkipDirective directive,
        ICowRecordStore store,
        ITimelineReadStore timelineStore,
        uint headNodeId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timelineStore);

        IReadOnlyList<SceneSpatialFrameRow> spatialRows = store.GetVisible<SceneSpatialFrameRow>(headNodeId);
        SceneSpatialFrameRow? currentSpatial = spatialRows.Count > 0 ? spatialRows[^1] : null;
        double frameBornSceneTs = currentSpatial is not null
            ? timelineStore.GetNode(currentSpatial.BornNodeId)?.SceneTs ?? clock.Current.SceneTs
            : clock.Current.SceneTs;

        IReadOnlyList<OffScreenClockRow> visibleClocks = store.GetVisible<OffScreenClockRow>(headNodeId);

        TimeSkipResult result = Converge(clock, directive, currentSpatial, frameBornSceneTs, visibleClocks);
        if (!result.Success)
        {
            return result;
        }

        // Persist decayed/updated spatial frame if changed
        SceneSpatialFrameRow? persistedSpatial = result.UpdatedSpatialFrame;
        if (currentSpatial is not null &&
            result.UpdatedSpatialFrame is not null &&
            !ReferenceEquals(currentSpatial, result.UpdatedSpatialFrame))
        {
            await store.RetireAsync(currentSpatial.LogicalKey, headNodeId, ct).ConfigureAwait(false);
            ImmutableArray<uint> provenance = currentSpatial.ProvenanceNodeIds.IsDefault
                ? [headNodeId]
                : currentSpatial.ProvenanceNodeIds.Contains(headNodeId)
                    ? currentSpatial.ProvenanceNodeIds
                    : currentSpatial.ProvenanceNodeIds.Add(headNodeId);

            SceneSpatialFrameRow nextSpatial = result.UpdatedSpatialFrame with
            {
                RowId = 0,
                BornNodeId = headNodeId,
                RetiredAtNodeId = null,
                ProvenanceNodeIds = provenance
            };
            uint rowId = await store.AppendAsync(nextSpatial, ct).ConfigureAwait(false);
            persistedSpatial = nextSpatial with { RowId = rowId };
        }

        // Persist stepped off-screen clocks
        OffScreenClockStepResult persistedClockStep = await _clockEngine
            .AdvanceAndPersistAsync(store, headNodeId, result.UpdatedClock.SceneTs, ct)
            .ConfigureAwait(false);

        return result with
        {
            UpdatedSpatialFrame = persistedSpatial,
            ClockStepResult = persistedClockStep
        };
    }
}
