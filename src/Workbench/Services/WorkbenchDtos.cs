using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Concurrency;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Epistemics;

namespace CognitiveRp.Workbench.Services;

public sealed record CreateSessionRequest(
    string? CharacterId = null,
    EngineMode Mode = EngineMode.Companion,
    string? InitialSceneLabel = null,
    IReadOnlyList<string>? PresentCast = null,
    bool IsNoLoraEnsemble = false,
    string? ActiveLoraAdapterId = null);

public sealed record SessionCreateResponse(
    Guid SessionId,
    string CharacterId,
    string CharacterName,
    EngineMode Mode,
    string ActiveBranch,
    uint HeadNodeId,
    IReadOnlyDictionary<string, float> State6D);

public sealed record SessionSummaryDto(
    Guid SessionId,
    string CharacterId,
    string CharacterName,
    EngineMode Mode,
    uint HeadNodeId,
    int TurnCount,
    double LastActivityTs,
    string? ChannelKey);

public sealed record KvTelemetrySnapshot(
    int PromptTokens,
    int CachedPromptTokens,
    int CompletionTokens,
    double CacheHitRate,
    int Tier2Tokens,
    int Tier2BudgetLimit,
    bool Bp4CachePreserved,
    string FullStageHash,
    string? PinSlotKey);

public sealed record TurnViewItem(
    uint NodeId,
    uint? ParentId,
    int TurnSeq,
    string SpeakerId,
    string CommitState,
    string? DraftId,
    double WallTs,
    double? SceneTs,
    string SceneLabel,
    IReadOnlyList<ChannelSpan> Spans,
    IReadOnlyList<string> PrivateThoughts,
    bool TaintedTurn);

public sealed record BranchSummaryDto(
    string Name,
    uint HeadNodeId,
    int TurnCount,
    bool IsActive);

public sealed record SessionStateResponse(
    Guid SessionId,
    string CharacterId,
    string CharacterName,
    EngineMode Mode,
    string ActiveBranch,
    uint HeadNodeId,
    int TurnCount,
    IReadOnlyDictionary<string, float> State6D,
    IReadOnlyList<BranchSummaryDto> Branches,
    IReadOnlyList<TurnViewItem> RecentTurns,
    KvTelemetrySnapshot? KvTelemetry,
    TurnCommitWatermark? LastWatermark,
    IReadOnlyList<string> PresentCast,
    bool IsNoLoraEnsemble);

public sealed record TurnParseRequest(
    Guid? SessionId = null,
    string? SceneId = null,
    string? SpeakerId = null,
    IReadOnlyList<string>? PresentCast = null,
    IReadOnlyList<string>? KnownCast = null,
    string PrimaryText = "",
    string? PrivateThoughtSlot = null,
    string? WhisperSlot = null,
    IReadOnlyList<string>? WhisperRecipients = null,
    string? NarratorOocSlot = null,
    bool AllowPublicMentions = false);

public sealed record TurnParseResponse(
    string Status,
    bool RequiresUserConfirmation,
    TurnEnvelope? Envelope,
    IReadOnlyList<AmbiguitySpan> Ambiguities);

public sealed record UserOverridesDto(
    IReadOnlyList<string>? PinnedKeys = null,
    IReadOnlyList<string>? MutedKeys = null,
    string? SwappedBeatId = null,
    string? DirectorSlip = null,
    float? TensionOverride = null)
{
    public UserOverrides ToDomain() => new(
        PinnedKeys: PinnedKeys is null ? ImmutableArray<string>.Empty : [.. PinnedKeys],
        MutedKeys: MutedKeys is null ? ImmutableArray<string>.Empty : [.. MutedKeys],
        SwappedBeatId: SwappedBeatId,
        DirectorSlip: DirectorSlip,
        TensionOverride: TensionOverride);
}

public sealed record TurnPreviewRequest(
    Guid SessionId,
    string? QueryText = null,
    string? ViewerActorId = null,
    UserOverridesDto? Overrides = null,
    ChannelScope? ChannelScope = null);

public sealed record PreviewCandidateDto(
    string LogicalKey,
    string Kind,
    string SummaryText,
    float FinalScore,
    float LexicalScore,
    float SemanticScore,
    bool IsPinned,
    bool IsMuted,
    bool IsWorkingEcho,
    bool IsCollapseFlashback,
    string? StateView);

public sealed record TurnPreviewResponse(
    uint HeadNodeId,
    string Tier0Hash,
    string Tier1Hash,
    string FullStageHash,
    int Tier2Tokens,
    int Tier2BudgetLimit,
    bool Bp4CachePreserved,
    bool BoundarySentinelVerified,
    string Intent,
    int EffectiveKEff,
    string EphemeralP0Cue,
    string? SelectedBeatId,
    string? ActiveCommitmentAnchor,
    bool BeatAborted,
    string Tier2Preview,
    IReadOnlyList<PreviewCandidateDto> Candidates);

public sealed record TurnSendRequest(
    Guid SessionId,
    string PrimaryText = "",
    string? PrivateThoughtSlot = null,
    string? WhisperSlot = null,
    IReadOnlyList<string>? WhisperRecipients = null,
    string? NarratorOocSlot = null,
    UserOverridesDto? Overrides = null,
    ChannelScope? ChannelScope = null,
    int MaxTokens = 512,
    float Temperature = 0.85f,
    bool AllowEmptyUserTurn = false,
    bool IsOwner = true,
    string? ExternalSpeakerId = null,
    IReadOnlyList<string>? BotAliases = null,
    int PendingGroupMessages = 0,
    bool IsMediaOnly = false,
    bool? StripOutboundBrackets = null,
    bool ForceActiveSilence = false,
    string? ForceSilenceReason = null,
    bool BypassRpSyntaxParser = false,
    bool AutoCommitAssistantTurn = false,
    bool? ExplicitMentionsBot = null,
    bool? ExplicitMentionsOther = null,
    string[]? ImageUrls = null,
    string? ReplyTargetHint = null,
    bool AirGatePreApproved = false);

public sealed record TurnExecutionResult(
    Guid SessionId,
    uint UserNodeId,
    string? DraftId,
    string SharedText,
    IReadOnlyList<string> PrivateThoughts,
    bool ActiveSilence,
    string FinishReason,
    KvTelemetrySnapshot? Telemetry);

public sealed record TurnSwipeRequest(
    Guid SessionId,
    uint? ParentNodeId = null,
    string Action = "generate",
    string? DraftId = null,
    DpoRejectionSource? RejectionSource = null,
    float? ChosenVoiceScore = null,
    float? RejectedVoiceScore = null,
    UserOverridesDto? Overrides = null);

public sealed record TurnSwipeResponse(
    Guid SessionId,
    uint ParentNodeId,
    string DraftId,
    string DraftHash,
    string Text,
    IReadOnlyList<string> PrivateThoughts,
    bool HadUnclosedTrailingThought,
    int SwipesCount,
    int SelectedIndex,
    bool Promoted,
    uint? CommittedNodeId,
    string FullStageHash,
    KvTelemetrySnapshot? KvTelemetry,
    bool DpoCaptured,
    string? DpoMessage);

public sealed record DagCheckoutRequest(
    Guid SessionId,
    string BranchName);

public sealed record DagForkRequest(
    Guid SessionId,
    string NewBranchName,
    uint FromNodeId,
    bool Checkout = true);

public sealed record DagBranchActionResponse(
    Guid SessionId,
    string BranchName,
    uint HeadNodeId,
    int TurnCount,
    IReadOnlyDictionary<string, float> State6D);

public sealed record DagNodeDto(
    uint NodeId,
    uint? ParentId,
    int TurnSeq,
    EngineMode Mode,
    double WallTs,
    double? SceneTs,
    string SceneLabel,
    string SpeakerId,
    string PreviewText,
    string CommitState,
    bool TaintedTurn);

public sealed record EphemeralSwipeDto(
    string DraftId,
    uint ParentNodeId,
    string DraftHash,
    string PreviewText,
    double WallTs,
    bool IsSelected);

public sealed record DagTreeResponse(
    Guid SessionId,
    string ActiveBranch,
    uint HeadNodeId,
    IReadOnlyList<DagNodeDto> Nodes,
    IReadOnlyList<BranchSummaryDto> Branches,
    IReadOnlyList<EphemeralSwipeDto> EphemeralSwipes);

public sealed record CepackImportJsonRequest(
    string FileName,
    string Base64Content);

public sealed record CepackImportResponse(
    string CharacterId,
    string Name,
    string FormatVersion,
    int Tier0aLength,
    int Tier0bLength,
    int LoreCount,
    int RegexScriptCount,
    IReadOnlyList<string> Warnings);

public sealed record EndpointModuleDescriptor(
    string Name,
    string? ClientScriptPath);

public sealed record WorkbenchCapabilitiesResponse(
    string Version,
    string GatewayKind,
    IReadOnlyList<EndpointModuleDescriptor> Modules,
    IReadOnlyList<string> ClientScripts,
    IReadOnlyList<string> AvailableCharacters);
