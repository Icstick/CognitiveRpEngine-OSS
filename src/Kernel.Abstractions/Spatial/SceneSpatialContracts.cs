using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Abstractions.Spatial;

public enum ProximityBand : byte { ContactOrEmbrace = 0, IntimateSubMeter = 1, Conversational = 2, AcrossSpace = 3, OccludedSubZone = 4 }
public enum PostureKind : byte { Unknown, Standing, Seated, Leaning, Lying, KneelingOrCrouched, ConfinedSeat }

public readonly record struct ActorEmbodimentState(
    string ActorId,
    string SubZoneId,
    PostureKind Posture,
    string? HeldLeft,
    string? HeldRight,
    string? PhysicalConditionTag);

public readonly record struct FocalPropState(
    string PropId,
    string Label,
    string HolderOrZone,
    string PhysicalState,
    double? DecayAfterSceneSeconds = null,
    string? DecayedPhysicalState = null);

/// <summary>H5 Hook: &lt;= 400B scene spatial frame + focal prop temporal decay.</summary>
public sealed record SceneSpatialFrameRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string SceneEnclosureConstraint,
    ImmutableArray<ActorEmbodimentState> CastBodies,
    ImmutableDictionary<string, ProximityBand> PairwiseProximity,
    ImmutableArray<FocalPropState> FocalProps)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);
