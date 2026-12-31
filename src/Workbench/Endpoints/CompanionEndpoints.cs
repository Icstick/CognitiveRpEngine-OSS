using System.Collections.Immutable;
using System.Text.Json;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed record CompanionHeartbeatRequest(
    bool DispatchImmediately = false,
    string? LifestyleDecision = null,
    ChannelScope? ChannelScope = null);

public sealed record CompanionAuraPeekDebug(
    IReadOnlyDictionary<string, float> State6D,
    double AlignedAnchorWallTs,
    double PendingUnalignedSeconds,
    double ActiveAbsenceHours,
    string LastEventName,
    ProactiveQueueSnapshot ProactiveQueue,
    string RenderedTier2Cue);

public sealed record CompanionAuraResponse(
    Guid SessionId,
    string CharacterId,
    string AuraTone,
    string AuraLabel,
    string AuraCssColor,
    string BreathingTempo,
    string ComfortBand,
    string CircadianMood,
    string SensoryHint,
    ImmutableArray<string> ActiveFlags,
    int ProactivePendingCount,
    bool PeekEnabled,
    CompanionAuraPeekDebug? PeekDebug = null);

public sealed record CompanionHeartbeatResponse(
    Guid SessionId,
    string Status,
    bool ShouldTrigger,
    string Reason,
    string EntryKind,
    string BlockedBy,
    string Tier2Cue,
    bool AllowActiveSilence,
    int WithdrawnCount,
    int PendingCount,
    int DailyUsed,
    int DailyLimit);

public sealed class CompanionEndpoints : IEndpointModule
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string Name => "Companion";
    public string? ClientScriptPath => "/js/companion-aura.js";

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder group = routes.MapGroup("/api/companion");

        group.MapGet("/aura/{sessionId:guid}", GetAura);
        group.MapPost("/heartbeat/{sessionId:guid}", RunHeartbeat);
        group.MapGet("/{sessionId:guid}/proactive-queue", GetProactiveQueue);
        group.MapGet("/{sessionId:guid}/ledger", GetLedger);
    }

    private static IResult GetAura(
        Guid sessionId,
        bool? peek,
        WorkbenchSessionService sessions,
        CompanionDriver companion,
        IProactiveQueueStore queueStore,
        IClockProvider clock)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        double now = clock.CurrentWallUnixSeconds;
        var engine = companion.GetOrCreateSessionEngine(sessionId, sess.CharacterId);

        // Build read-only snapshot aligned with session state without exposing numeric scores unless peek=true.
        var projectionEngine = engine.CloneForReadOnlyProjection();
        if (projectionEngine.LastTickTs <= 0.0)
        {
            var vec = StateVector6D.FromDictionary(sess.State6D, projectionEngine.Profile);
            projectionEngine.RestoreAnchor(vec, now, 0.0);
        }

        var state = projectionEngine.ProjectStateReadOnly(now);
        var flags = projectionEngine.ExternalFlags(now);
        var activeFlags = flags.ToActiveFlagNames();

        string sensoryHint = companion.Renderer.RenderContext(
            projectionEngine,
            ChannelScope.Private,
            sess.HeadNodeId,
            sess.CharacterId,
            now: now);

        string sessionKey = sessionId.ToString("N");
        var queueSnapshot = queueStore.GetSnapshot(sessionKey);
        int pendingCount = queueSnapshot.PendingIntents.IsDefaultOrEmpty
            ? 0
            : queueSnapshot.PendingIntents.Count(i => string.Equals(i.Status, "pending", StringComparison.OrdinalIgnoreCase));

        var (auraTone, auraLabel, auraCssColor, breathingTempo, comfortBand, circadianMood) =
            MapQualitativeAura(state, flags);

        bool includePeek = peek == true;
        CompanionAuraPeekDebug? peekDebug = null;
        if (includePeek)
        {
            peekDebug = new CompanionAuraPeekDebug(
                State6D: state.ToImmutableFloatDictionary(),
                AlignedAnchorWallTs: projectionEngine.AlignedAnchorWallTs,
                PendingUnalignedSeconds: projectionEngine.PendingUnalignedSeconds,
                ActiveAbsenceHours: Math.Round(projectionEngine.ActiveAbsenceHours(now), 2),
                LastEventName: projectionEngine.LastEventName,
                ProactiveQueue: queueSnapshot,
                RenderedTier2Cue: sensoryHint);
        }

        return Results.Ok(new CompanionAuraResponse(
            SessionId: sessionId,
            CharacterId: sess.CharacterId,
            AuraTone: auraTone,
            AuraLabel: auraLabel,
            AuraCssColor: auraCssColor,
            BreathingTempo: breathingTempo,
            ComfortBand: comfortBand,
            CircadianMood: circadianMood,
            SensoryHint: sensoryHint,
            ActiveFlags: activeFlags,
            ProactivePendingCount: pendingCount,
            PeekEnabled: includePeek,
            PeekDebug: peekDebug));
    }

    private static async Task<IResult> RunHeartbeat(
        Guid sessionId,
        HttpContext context,
        WorkbenchSessionService sessions,
        CompanionDriver companion,
        IProactiveQueueStore queueStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        CompanionHeartbeatRequest? request = null;
        if (context.Request.ContentLength is > 0)
        {
            try
            {
                request = await JsonSerializer.DeserializeAsync<CompanionHeartbeatRequest>(
                    context.Request.Body,
                    JsonOptions,
                    ct).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = "invalid_json", message = ex.Message });
            }
        }

        double now = clock.CurrentWallUnixSeconds;
        string sessionKey = sessionId.ToString("N");
        var options = companion.ProactiveScheduler.DefaultOptions;
        var sessionEngine = companion.GetOrCreateSessionEngine(sessionId, sess.CharacterId);

        var result = await companion.ProactiveScheduler.EvaluateHeartbeatAsync(
            sessionKey: sessionKey,
            headNodeId: sess.HeadNodeId,
            characterId: sess.CharacterId,
            channelScope: request?.ChannelScope ?? ChannelScope.Private,
            engine: sessionEngine,
            options: options,
            lifestyleDecision: request?.LifestyleDecision,
            now: now,
            dispatchImmediately: request?.DispatchImmediately ?? false,
            ct: ct).ConfigureAwait(false);

        var updatedQueue = queueStore.GetSnapshot(sessionKey);
        int pendingCount = updatedQueue.PendingIntents.IsDefaultOrEmpty
            ? 0
            : updatedQueue.PendingIntents.Count(i => string.Equals(i.Status, "pending", StringComparison.OrdinalIgnoreCase));
        int dailyUsed = CompanionProactiveScheduler.EffectiveDailyCount(updatedQueue, now, sessionEngine.TimeZone);

        string status = result.ShouldTrigger
            ? "triggered"
            : string.Equals(result.BlockedBy, "queued_pending", StringComparison.Ordinal)
                ? "queued_pending"
                : result.WithdrawnCount > 0
                    ? "withdrawn"
                    : "blocked";

        return Results.Ok(new CompanionHeartbeatResponse(
            SessionId: sessionId,
            Status: status,
            ShouldTrigger: result.ShouldTrigger,
            Reason: result.Reason,
            EntryKind: result.EntryKind,
            BlockedBy: result.BlockedBy,
            Tier2Cue: result.Tier2Cue,
            AllowActiveSilence: result.AllowActiveSilence,
            WithdrawnCount: result.WithdrawnCount,
            PendingCount: pendingCount,
            DailyUsed: dailyUsed,
            DailyLimit: options.DailyLimit));
    }

    private static IResult GetProactiveQueue(
        Guid sessionId,
        WorkbenchSessionService sessions,
        IProactiveQueueStore queueStore)
    {
        try
        {
            _ = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        var snapshot = queueStore.GetSnapshot(sessionId.ToString("N"));
        return Results.Ok(snapshot);
    }

    private static IResult GetLedger(
        Guid sessionId,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        var rows = cowStore.GetVisible<ProspectiveLedgerRow>(sess.HeadNodeId);
        return Results.Ok(new
        {
            sessionId,
            headNodeId = sess.HeadNodeId,
            items = rows
        });
    }

    private static (
        string AuraTone,
        string AuraLabel,
        string AuraCssColor,
        string BreathingTempo,
        string ComfortBand,
        string CircadianMood) MapQualitativeAura(StateVector6D state, PhysiologyFlags flags)
    {
        string circadianMood =
            flags.BodySleeping || flags.MaiWeaveSleeping ? "night-resting"
            : flags.MaiWeaveQuiet ? "quiet-hours"
            : flags.MorningGroggy ? "morning-groggy"
            : flags.DrowsyAdenosine ? "drowsy-evening"
            : flags.CaffeineAlert ? "caffeine-alert"
            : "awake-steady";

        if (flags.BodySleeping || flags.MaiWeaveSleeping)
        {
            return (
                "moonlit-indigo",
                "Moonlit Indigo",
                "rgba(107, 114, 178, 0.28)",
                "slow-deep",
                "resting",
                circadianMood);
        }

        if (flags.LowGlucose || state.Energy <= 35.0 || flags.MorningGroggy)
        {
            return (
                "dusk-amber",
                "Dusk Amber",
                "rgba(204, 146, 78, 0.26)",
                "slow-deep",
                "fatigued",
                circadianMood);
        }

        if (state.Barrier >= 60.0 || state.Warmth <= 38.0 || flags.HighStress)
        {
            return (
                "cool-mist",
                "Cool Mist",
                "rgba(116, 148, 166, 0.26)",
                "still-guarded",
                "guarded-distant",
                circadianMood);
        }

        if (state.Fluster >= 28.0)
        {
            return (
                "blush-rose",
                "Blush Rose",
                "rgba(214, 126, 134, 0.30)",
                "brisk-flutter",
                "flustered",
                circadianMood);
        }

        if (flags.DrowsyAdenosine)
        {
            return (
                "moonlit-indigo",
                "Moonlit Indigo",
                "rgba(107, 114, 178, 0.28)",
                "slow-deep",
                "resting",
                circadianMood);
        }

        if (flags.CaffeineAlert)
        {
            return (
                "caffeine-crisp",
                "Caffeine Crisp",
                "rgba(182, 138, 86, 0.26)",
                "brisk-flutter",
                "warm-open",
                circadianMood);
        }

        if (state.Warmth >= 74.0 || (state.Closeness >= 80.0 && state.Barrier <= 28.0))
        {
            return (
                "ember-warm",
                "Ember Warm",
                "rgba(217, 124, 68, 0.30)",
                "gentle-steady",
                "warm-open",
                circadianMood);
        }

        return (
            "linen-calm",
            "Linen Calm",
            "rgba(196, 178, 148, 0.22)",
            "gentle-steady",
            "quiet-baseline",
            circadianMood);
    }
}
