using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Channels.OneBot;

public sealed class OneBotOptions
{
    private volatile List<string> _botAliases = ["千寻"];
    private volatile List<string> _allowedGroupIds = [];
    private volatile List<string> _allowedPrivateUserIds = [];
    private volatile List<string> _ignoredUserIds = [];
    private volatile List<string> _ignoredBotQqIds = [];

    public string? WsUrl { get; set; }
    public string? AccessToken { get; set; }
    public string OwnerQqId { get; set; } = string.Empty;
    public string BotQqId { get; set; } = string.Empty;
    public string DefaultCharacterId { get; set; } = "chihiro";
    public List<string> BotAliases { get => _botAliases; set => _botAliases = value ?? []; }
    public List<string> AllowedGroupIds { get => _allowedGroupIds; set => _allowedGroupIds = value ?? []; }
    public List<string> AllowedPrivateUserIds { get => _allowedPrivateUserIds; set => _allowedPrivateUserIds = value ?? []; }
    public List<string> IgnoredUserIds { get => _ignoredUserIds; set => _ignoredUserIds = value ?? []; }
    public List<string> IgnoredBotQqIds { get => _ignoredBotQqIds; set => _ignoredBotQqIds = value ?? []; }
    public bool EnablePokeReaction { get; set; } = true;
    public double GroupPokeUserCooldownSeconds { get; set; } = 600.0;
    public double GroupPokeWindowSeconds { get; set; } = 1800.0;
    public int GroupPokeWindowMaxReplies { get; set; } = 3;
    public bool ShadowReadOnlyMode { get; set; }
    public int DebounceWindowMs { get; set; } = 2500;
    public int MaxOutboundBubbles { get; set; } = 2;
    public bool StripOutboundBrackets { get; set; }
    public double GroupBurstWindowSeconds { get; set; } = 60.0;
    public int GroupBurstMaxReplies { get; set; } = 2;
    public double GroupUnmentionedCooldownSeconds { get; set; } = 30.0;
    public int GroupUnmentionedMinUnread { get; set; } = 4;
    public double GroupFollowUpWindowSeconds { get; set; } = 0.0;
    public bool EnableCloudPlanner { get; set; } = true;
    public bool EnableVision { get; set; } = true;
    public double RecentImageWindowSeconds { get; set; } = 120.0;
    public int DefaultMaxTokens { get; set; } = 320;
    public float DefaultTemperature { get; set; } = 0.8f;
    public int DailySleepReviewHour { get; set; } = 4;
    public int NightlySleepTokenBudget { get; set; } = 30_000;
    public int PerSessionSleepTimeoutSeconds { get; set; } = 45;
    public string? SleepReviewOutputDir { get; set; }

    public int EffectiveDebounceWindowMs => Math.Clamp(DebounceWindowMs, 0, 5000);
}

public sealed record OneBotTurnRequest(
    Guid SessionId,
    string PrimaryText,
    ChannelScope Scope,
    bool IsOwner,
    string ExternalSpeakerId,
    IReadOnlyList<string> BotAliases,
    int PendingGroupMessages,
    bool IsMediaOnly,
    bool StripOutboundBrackets,
    int MaxTokens = 320,
    float Temperature = 0.8f,
    bool ForceActiveSilence = false,
    string? ForceSilenceReason = null,
    bool? ExplicitMentionsBot = null,
    bool? ExplicitMentionsOther = null,
    string[]? ImageUrls = null,
    string? ReplyTargetHint = null,
    bool AirGatePreApproved = false);

public sealed record OneBotTurnReply(
    uint UserNodeId,
    string SharedText,
    bool ActiveSilence,
    string FinishReason,
    int PromptTokens,
    int CachedPromptTokens,
    int CompletionTokens);

public interface IOneBotTurnExecutor
{
    Task<Guid> EnsureSessionAsync(Guid? existingSessionId, string characterId, bool isGroup, CancellationToken ct);
    Task<OneBotTurnReply> ExecuteTurnAsync(OneBotTurnRequest request, CancellationToken ct);
    uint GetSessionHeadNodeId(Guid sessionId);

    Task<OneBotTurnReply> ExecuteProactiveTurnAsync(
        Guid sessionId,
        string proactiveTier2Cue,
        string? sourceLogicalKey,
        string? entryKind,
        bool stripOutboundBrackets,
        CancellationToken ct) =>
        Task.FromResult(new OneBotTurnReply(0, string.Empty, true, "proactive_not_supported", 0, 0, 0));

    Task<T> ExecuteUnderSessionLockAsync<T>(
        Guid sessionId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) =>
        action(ct);

    Task FlushPendingMemoriesAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
}

public sealed record OneBotOutboundAction(
    string Action,
    string TargetId,
    bool IsGroup,
    string MessageText,
    string? ReplyToMessageId = null);

public sealed record GroupPlannerWindowItem(
    string MessageId,
    string Speaker,
    string Body,
    string? ReplyToMessageId,
    bool ExplicitAtBot,
    bool IsSelf,
    double WallTs = 0.0);

public sealed record GroupPlannerDecision(
    bool ShouldReply,
    string? TargetMessageId,
    string? TargetSpeaker,
    string? TargetBody,
    string Reason,
    int PromptTokens = 0,
    int CachedTokens = 0,
    int CompletionTokens = 0,
    double LatencyMs = 0.0);

public interface IGroupAirPlanner
{
    Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        CancellationToken ct = default);

    Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        IReadOnlyList<string>? approvedAirLessons,
        CancellationToken ct = default) =>
        DecideAsync(recentWindow, ct);
}

public sealed class NullGroupAirPlanner : IGroupAirPlanner
{
    public static readonly NullGroupAirPlanner Instance = new();
    private NullGroupAirPlanner() { }

    public Task<GroupPlannerDecision?> DecideAsync(
        IReadOnlyList<GroupPlannerWindowItem> recentWindow,
        CancellationToken ct = default) =>
        Task.FromResult<GroupPlannerDecision?>(null);
}

public sealed record OneBotAuditLogItem(
    long AuditId,
    double WallTs,
    string ChannelKey,
    string EventKind,
    string DetailJson);

public sealed record OneBotSpeakerItem(
    string QqId,
    string GroupId,
    string DisplayName,
    double UpdatedTs);

public sealed record OneBotChannelRuntimeInfo(
    string ChannelKey,
    Guid SessionId,
    bool IsGroup,
    int UnreadCount,
    int WindowSize,
    double LastBotReplyWallTs);

public sealed record GroupAirDryRunResult(
    bool WouldReply,
    string Stage,
    string Reason,
    string? TargetMessageId,
    string? TargetSpeaker,
    IReadOnlyList<string> ApprovedAirLessonsUsed,
    double LatencyMs);

public sealed record OneBotProcessingResult(
    bool Handled,
    bool IsCommand,
    bool ActiveSilence,
    bool ShadowSuppressed,
    bool BlockedByRateLimit,
    string? BlockReason,
    string ChannelKey,
    Guid? SessionId,
    IReadOnlyList<string> OutboundBubbles,
    int PromptTokens = 0,
    int CachedPromptTokens = 0,
    int CompletionTokens = 0);

public sealed record OneBotStatusSnapshot(
    bool Enabled,
    bool ShadowReadOnlyMode,
    bool WsConnected,
    string? WsUrl,
    string BotQqId,
    string OwnerQqId,
    string? LoginNickname,
    double LastLoginInfoTs,
    int MappedChannelsCount,
    long InboundProcessedCount,
    long OutboundSentCount,
    long ShadowSuppressedCount,
    long ActiveSilenceCount,
    string? LastDailyReviewDate,
    int DailyReviewHour);
