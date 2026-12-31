using System.Collections.Immutable;

namespace CognitiveRp.Kernel.Abstractions.Epistemics;

public enum ChannelKind : byte
{
    PublicSpeech,
    ObservableAction,
    ObservableTrace,
    Whisper,
    PrivateThought,
    NarratorOoc
}

public enum EpistemicMode : byte
{
    DirectWitnessed,
    OverheardPartial,
    ToldByOther,
    InferredHypothesis,
    FalseBeliefHeld
}

public enum SecondOrderStance : byte
{
    TransparentShared,
    UnilateralSecret,
    PretendUnaware,
    SuspectedConcealment,
    MisattributedBelief
}

public enum ScriptLifecycle : byte { Candidate, Promoted, Decayed, Rejected }
public enum ApprovalStatus : byte { AutoLowRisk, PendingApproval, Approved, Rejected, Revoked, Superseded }

public sealed record ChannelSpan(
    string SpanId,
    ChannelKind Channel,
    string Text,
    ImmutableArray<string> AudienceScope,
    ImmutableArray<string> SensoryModalities,
    string? RedactedTraceRef = null);

public sealed record TurnEnvelope(
    string EnvelopeId,
    uint NodeId,
    string SceneId,
    string SpeakerId,
    ImmutableArray<string> PresentCast,
    ImmutableDictionary<string, string> ImpairedCast,
    ImmutableArray<ChannelSpan> Spans,
    double WallTs,
    double SceneTs);

public sealed record SourceMonitoringTag(
    EpistemicMode EpistemicMode,
    string? InformantId,
    float BeliefConfidence,
    uint? FalsifiedAtNodeId = null);

public sealed record DisclosureRecord(
    string DisclosureId,
    string SourceLogicalKey,
    string ToldByActorId,
    string RecipientActorId,
    uint DisclosedAtNodeId,
    string AccuracyMode,
    string SpokenContent,
    string CreatedTargetRowKey);
