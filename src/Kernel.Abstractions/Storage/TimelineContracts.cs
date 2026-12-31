using System.Collections.Immutable;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Kernel.Abstractions.Storage;

public sealed record TimelineNode(
    uint NodeId,
    uint? ParentId,
    Guid SessionId,
    EngineMode Mode,
    int TurnSeq,
    double WallTs,
    double? SceneTs,
    string SceneLabel,
    string EnvelopeId,
    ImmutableDictionary<string, float> FastStateDelta,
    ImmutableDictionary<string, float>? StateCheckpoint,
    CommitState CommitState,
    bool TaintedTurn = false);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(Memory.SensoryEskRow), "esk")]
[JsonDerivedType(typeof(Memory.SharedTotemRow), "totem")]
[JsonDerivedType(typeof(Memory.IfThenScriptRow), "if_then")]
[JsonDerivedType(typeof(Memory.LifecycleFactRow), "fact")]
[JsonDerivedType(typeof(Memory.ProspectiveLedgerRow), "ledger")]
[JsonDerivedType(typeof(StoryletReadinessRow), "storylet_ready")]
[JsonDerivedType(typeof(Epistemics.DyadicBeliefFrameRow), "dyadic_belief")]
[JsonDerivedType(typeof(Spatial.SceneSpatialFrameRow), "scene_spatial")]
[JsonDerivedType(typeof(Evolution.CharacterArcStateRow), "arc_state")]
[JsonDerivedType(typeof(Evolution.OffScreenClockRow), "offscreen_clock")]
public abstract record CowRecordHeader(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds);

/// <summary>H3 Hook: Branch-projected Storylet readiness score.</summary>
public sealed record StoryletReadinessRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string StoryletId,
    float NlReadyScore,
    uint EvaluatedAtNodeId)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

public sealed record DpoPreferencePairRow(
    long PairId,
    string CharacterId,
    uint ParentNodeId,
    uint CommittedNodeId,
    string FullStageHash,
    string RejectedDraftHash,
    DpoRejectionSource RejectionSource,
    float LinterVoiceGain,
    float LengthRatio,
    string RawEncryptedPayloadRef,
    bool M3PlotFingerprintCleared,
    bool ExportedToJsonl);
