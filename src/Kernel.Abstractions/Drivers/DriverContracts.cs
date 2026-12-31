using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Kernel.Abstractions.Drivers;

public readonly record struct TurnContext(
    uint HeadNodeId,
    EngineMode Mode,
    ChannelScope ChannelScope,
    ImmutableArray<string> PresentCast,
    double WallTs,
    double? SceneTs,
    int SceneTurn,
    string ViewerActorId = "",
    string UserInputText = "",
    string CharacterId = "");

public readonly record struct TurnSignals(
    bool IsOwner,
    bool MentionsBot,
    bool MentionsOther,
    bool IsMediaOnly,
    int PendingGroupMessages,
    double RecentSelfMessageRatio,
    bool HasSevereDeviation,
    double LastBotSendTs,
    double LastUserMsgTs,
    ImmutableDictionary<string, float> CurrentState6D,
    ImmutableArray<string> ActiveCircadianFlags,
    bool AirGatePreApproved = false);

public sealed record StageDirective(
    string EphemeralP0Cue,
    ImmutableArray<string> SelectedActors,
    bool AllowActiveSilence = false,
    string? ActiveCommitmentAnchor = null,
    string? SelectedBeatId = null,
    bool BeatAborted = false,
    bool UseStaggeredDualBurst = false,
    int? SecondaryMaxTokens = null);

public interface IModeDriver
{
    StageDirective HotPathDirect(in TurnContext ctx, in TurnSignals signals);
    ValueTask OnPostCommitAsync(uint committedNodeId, CancellationToken ct);
}
