using CognitiveRp.Channels.OneBot;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Workbench.Services;

public sealed class WorkbenchOneBotTurnExecutor(WorkbenchSessionService sessions) : IOneBotTurnExecutor
{
    public async Task<Guid> EnsureSessionAsync(Guid? existingSessionId, string characterId, bool isGroup, CancellationToken ct)
    {
        if (existingSessionId is { } sid)
        {
            if (sessions.HasSession(sid) ||
                sessions.TryRestoreSessionRuntime(sid, characterId, EngineMode.Companion, ["user", characterId]))
            {
                return sid;
            }
        }

        SessionCreateResponse created = await sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: characterId,
            Mode: EngineMode.Companion,
            InitialSceneLabel: isGroup ? "social_group" : "private",
            PresentCast: ["user", characterId]), ct).ConfigureAwait(false);
        return created.SessionId;
    }

    public async Task<OneBotTurnReply> ExecuteTurnAsync(OneBotTurnRequest request, CancellationToken ct)
    {
        TurnExecutionResult res = await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: request.SessionId,
            PrimaryText: request.PrimaryText,
            ChannelScope: request.Scope,
            MaxTokens: request.MaxTokens,
            Temperature: request.Temperature,
            AllowEmptyUserTurn: request.IsMediaOnly,
            IsOwner: request.IsOwner,
            ExternalSpeakerId: request.ExternalSpeakerId,
            BotAliases: request.BotAliases,
            PendingGroupMessages: request.PendingGroupMessages,
            IsMediaOnly: request.IsMediaOnly,
            StripOutboundBrackets: request.StripOutboundBrackets,
            ForceActiveSilence: request.ForceActiveSilence,
            ForceSilenceReason: request.ForceSilenceReason,
            BypassRpSyntaxParser: true,
            AutoCommitAssistantTurn: true,
            ExplicitMentionsBot: request.ExplicitMentionsBot,
            ExplicitMentionsOther: request.ExplicitMentionsOther,
            ImageUrls: request.ImageUrls,
            ReplyTargetHint: request.ReplyTargetHint,
            AirGatePreApproved: request.AirGatePreApproved), ct).ConfigureAwait(false);

        return new OneBotTurnReply(
            UserNodeId: res.UserNodeId,
            SharedText: res.SharedText,
            ActiveSilence: res.ActiveSilence,
            FinishReason: res.FinishReason,
            PromptTokens: res.Telemetry?.PromptTokens ?? 0,
            CachedPromptTokens: res.Telemetry?.CachedPromptTokens ?? 0,
            CompletionTokens: res.Telemetry?.CompletionTokens ?? 0);
    }

    public async Task<OneBotTurnReply> ExecuteProactiveTurnAsync(
        Guid sessionId,
        string proactiveTier2Cue,
        string? sourceLogicalKey,
        string? entryKind,
        bool stripOutboundBrackets,
        CancellationToken ct)
    {
        TurnExecutionResult res = await sessions.ExecuteProactiveOutreachAsync(
            sessionId,
            proactiveTier2Cue,
            sourceLogicalKey: sourceLogicalKey,
            entryKind: entryKind,
            stripOutboundBrackets: stripOutboundBrackets,
            ct: ct).ConfigureAwait(false);

        return new OneBotTurnReply(
            UserNodeId: res.UserNodeId,
            SharedText: res.SharedText,
            ActiveSilence: res.ActiveSilence,
            FinishReason: res.FinishReason,
            PromptTokens: res.Telemetry?.PromptTokens ?? 0,
            CachedPromptTokens: res.Telemetry?.CachedPromptTokens ?? 0,
            CompletionTokens: res.Telemetry?.CompletionTokens ?? 0);
    }

    public Task<T> ExecuteUnderSessionLockAsync<T>(
        Guid sessionId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) =>
        sessions.RunWithSessionGateAsync(sessionId, action, ct);

    public Task FlushPendingMemoriesAsync(Guid sessionId, CancellationToken ct) =>
        sessions.FlushPendingCompanionMemoriesAsync(sessionId, ct);

    public uint GetSessionHeadNodeId(Guid sessionId)
    {
        try
        {
            return sessions.GetSessionState(sessionId).HeadNodeId;
        }
        catch (KeyNotFoundException)
        {
            return 0;
        }
    }
}
