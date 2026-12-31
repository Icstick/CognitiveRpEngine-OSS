using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;

namespace CognitiveRp.Kernel.Abstractions.Storage;

public sealed record BranchRefSnapshot(
    Guid SessionId,
    string BranchName,
    uint HeadNodeId,
    int TurnCount);

public interface ITimelineReadStore
{
    TimelineNode? GetNode(uint nodeId);
    BranchRefSnapshot? GetActiveBranch(Guid sessionId);
    TurnEnvelope? GetEnvelope(string envelopeId);
    ImmutableDictionary<string, float> ReconstructStateAt(uint nodeId);
}

public interface ICowRecordStore
{
    IReadOnlyList<TRow> GetVisible<TRow>(uint headNodeId, string? ownerPov = null) where TRow : CowRecordHeader;
    ValueTask<uint> AppendAsync(CowRecordHeader record, CancellationToken ct = default);
    ValueTask RetireAsync(string logicalKey, uint retiredAtNodeId, CancellationToken ct = default);
}

public sealed record ProactiveIntentItem(
    string IntentId,
    string SessionKey,
    string EntryKind,
    string Content,
    double ScheduledWallTs,
    string Status);

public sealed record ProactiveQueueSnapshot(
    double LastTriggerTs,
    string LastReason,
    string DailyDate,
    int DailyCount,
    double AlignedAnchorWallTs,
    double PendingUnalignedSeconds,
    ImmutableArray<ProactiveIntentItem> PendingIntents);

public interface IProactiveQueueStore
{
    ProactiveQueueSnapshot GetSnapshot(string sessionKey);
    ValueTask SaveSnapshotAsync(string sessionKey, ProactiveQueueSnapshot snapshot, CancellationToken ct = default);
}

public sealed record RoutineAffordanceSpec(
    string SliceId,
    string DayKind,
    string TimeBucket,
    string ResidueText);

public sealed record StoryletSpec(
    string StoryletId,
    string Scope,
    ImmutableArray<string> DeterministicPredicates,
    string NlTriggerDesc,
    int ComplexityScore,
    float TensionDelta,
    int PressureLevel,
    string MoodMotif,
    bool Irreversible,
    int CooldownTurns,
    string ActorWant,
    string ActiveFriction,
    string CommitmentAnchor,
    string HookType);

public sealed record CepackDriverCatalog(
    string CharacterId,
    ImmutableDictionary<string, float> DefaultBaselines,
    ImmutableDictionary<string, float> HalfLivesSeconds,
    ImmutableDictionary<string, float> Floors,
    ImmutableArray<RoutineAffordanceSpec> RoutineAffordances,
    ImmutableArray<StoryletSpec> Storylets,
    ImmutableArray<ArcPhaseDefinition> ArcPhases,
    CepackLifeCatalog? LifeCatalog = null);

public interface ICepackAssetStore
{
    CepackDriverCatalog? GetCatalog(string characterId);
}
