using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Abstractions.Evolution;

public enum ArcPolarity : byte { FlatAnchor, PositiveGrowth, NegativeFall }

public sealed record BoundedBaselineRange(float MinBase, float TargetBase, float MaxBase);

public sealed record ArcPhaseDefinition(
    string PhaseId,
    ArcPolarity Polarity,
    ImmutableDictionary<string, BoundedBaselineRange> BoundedBaselines,
    string WantVsNeedTension,
    int MinIndependentEvidenceScenes,
    float MinCumulativeCrucibleArousal,
    bool RequiresIrreversibleCrucibleBeat,
    string? RegressionTriggerRule,
    string Tier0bAddendum);

/// <summary>H3 Hook: Per-counterpart bounded character arc phase.</summary>
public sealed record CharacterArcStateRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string CharacterId,
    string CounterpartId,
    string CurrentPhaseId,
    ImmutableDictionary<string, float> ActiveBaselines,
    ImmutableArray<uint> QualifyingCrucibleNodes,
    bool IsRegressedWithScar,
    ApprovalStatus Approval)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

/// <summary>Off-screen progress clock (Blades in the Dark Progress Clocks).</summary>
public sealed record OffScreenClockRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string ClockId,
    string FactionOrNpcId,
    int CurrentSegments,
    int MaxSegments,
    double AdvanceEverySceneSeconds,
    double LastAdvancedSceneTs,
    string ConsequenceStoryletId,
    ImmutableArray<string> RumorTraceCues)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);
