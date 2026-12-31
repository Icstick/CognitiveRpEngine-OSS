using System.Collections.Immutable;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Abstractions.Memory;

public enum MemoryDecayTier : byte { ChitChat, Episodic, Milestone, CoreFact }
public enum LifecycleStateView : byte { Current, Historical, Transition }
public enum SparseEdgeKind : byte { Supersedes, Contradicts, Causal, TemporalNext, Mentions, Supports }

public interface IStaticTextEmbedder
{
    void Embed256(ReadOnlySpan<char> text, Span<Half> destination);
    void Embed256Float(ReadOnlySpan<char> text, Span<float> destination);
}

public sealed record SensoryEskRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string OwnerPov,
    ImmutableArray<string> AudienceScope,
    SourceMonitoringTag SourceTag,
    ImmutableArray<string> TactileCues,
    ImmutableArray<string> OlfactoryCues,
    ImmutableArray<string> ThermalCues,
    ImmutableArray<string> AuditorySilenceCues,
    string MicroSceneEvidence,
    string? VerbatimQuote,
    ImmutableArray<string> LinkedTotemIds,
    ImmutableArray<float> EncStateVec,
    ImmutableArray<Half> StaticSemVec256,
    float ArousalNorm,
    float Valence,
    float UnresolvedConflict,
    float BaseHalfLifeSeconds,
    float StcRescueBoost,
    MemoryDecayTier DecayTier = MemoryDecayTier.Episodic,
    bool IsArchived = false)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

public sealed record SharedTotemRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string TotemId,
    string Label,
    ImmutableArray<string> SurfaceTriggers,
    ImmutableArray<string> CoOwners,
    string UnspokenMeaning,
    int CooldownTurns,
    uint? LastEvokedNodeId)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

public sealed record IfThenScriptRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string OwnerPov,
    string TargetId,
    string IfObservableCue,
    string ThenExpectedState,
    string MicroResponseBias,
    ImmutableArray<uint> EvidenceNodeIds,
    ScriptLifecycle Lifecycle,
    ApprovalStatus Approval,
    int ContradictionCount)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

public sealed record LifecycleFactRow(
    uint RowId,
    string LogicalKey,
    uint BornNodeId,
    uint? RetiredAtNodeId,
    ImmutableArray<uint> ProvenanceNodeIds,
    string OwnerPov,
    ImmutableArray<string> AudienceScope,
    SourceMonitoringTag SourceTag,
    string FactText,
    ImmutableArray<string> Entities,
    string? SupersedesKey,
    ImmutableArray<string> ContradictsKeys,
    LifecycleStateView StateView,
    int SupportCount,
    float Confidence,
    ImmutableArray<Half> StaticSemVec256)
    : CowRecordHeader(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds);

/// <summary>AnchorTags must never be IsDefault; Create() normalizes null/default to ImmutableArray&lt;string&gt;.Empty.</summary>
public sealed record ProspectiveLedgerRow : CowRecordHeader
{
    public string EntryKind { get; init; }
    public string Scope { get; init; }
    public string Content { get; init; }
    public string Status { get; init; }
    public ApprovalStatus Approval { get; init; }
    public double CreatedAtTs { get; init; }
    public double LastRemindedAtTs { get; init; }
    public double CooldownSeconds { get; init; }
    public double MinGapSeconds { get; init; }
    public int ExpectedPayoffBeat { get; init; }
    public int LastHintedBeat { get; init; }
    public ImmutableArray<string> AnchorTags { get; init; }

    [JsonConstructor]
    public ProspectiveLedgerRow(
        uint RowId,
        string LogicalKey,
        uint BornNodeId,
        uint? RetiredAtNodeId,
        ImmutableArray<uint> ProvenanceNodeIds,
        string EntryKind,
        string Scope,
        string Content,
        string Status,
        ApprovalStatus Approval,
        double CreatedAtTs,
        double LastRemindedAtTs,
        double CooldownSeconds,
        double MinGapSeconds,
        int ExpectedPayoffBeat = 0,
        int LastHintedBeat = 0,
        ImmutableArray<string> AnchorTags = default)
        : base(RowId, LogicalKey, BornNodeId, RetiredAtNodeId, ProvenanceNodeIds)
    {
        this.EntryKind = EntryKind;
        this.Scope = Scope;
        this.Content = Content;
        this.Status = Status;
        this.Approval = Approval;
        this.CreatedAtTs = CreatedAtTs;
        this.LastRemindedAtTs = LastRemindedAtTs;
        this.CooldownSeconds = CooldownSeconds;
        this.MinGapSeconds = MinGapSeconds;
        this.ExpectedPayoffBeat = ExpectedPayoffBeat;
        this.LastHintedBeat = LastHintedBeat;
        this.AnchorTags = AnchorTags.IsDefault ? ImmutableArray<string>.Empty : AnchorTags;
    }

    public static ProspectiveLedgerRow Create(
        uint rowId,
        string logicalKey,
        uint bornNodeId,
        uint? retiredAtNodeId,
        ImmutableArray<uint> provenanceNodeIds,
        string entryKind,
        string scope,
        string content,
        string status,
        ApprovalStatus approval,
        double createdAtTs,
        double lastRemindedAtTs,
        double cooldownSeconds,
        double minGapSeconds,
        int expectedPayoffBeat = 0,
        int lastHintedBeat = 0,
        ImmutableArray<string>? anchorTags = null) =>
        new(
            rowId,
            logicalKey,
            bornNodeId,
            retiredAtNodeId,
            provenanceNodeIds.IsDefault ? ImmutableArray<uint>.Empty : provenanceNodeIds,
            entryKind,
            scope,
            content,
            status,
            approval,
            createdAtTs,
            lastRemindedAtTs,
            cooldownSeconds,
            minGapSeconds,
            expectedPayoffBeat,
            lastHintedBeat,
            anchorTags is { IsDefault: false } tags ? tags : ImmutableArray<string>.Empty);
}
