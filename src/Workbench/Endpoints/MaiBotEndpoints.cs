using System.Text.Json;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed record BodyBridgePushRequest(
    Guid? SessionId = null,
    string? CharacterId = null,
    double? Energy = null,
    double? Glucose = null,
    double? Stress = null,
    double? MoodValence = null,
    bool? Sleeping = null,
    double? Adenosine = null,
    double? RAdenosine = null,
    double? Caffeine = null,
    double? CircShiftHours = null,
    double? CarBoost = null);

public sealed record MaiWeaveBridgePushRequest(
    Guid? SessionId = null,
    string? CharacterId = null,
    bool Sleeping = false,
    bool EffectiveSleeping = false,
    bool Quiet = false);

public sealed record OneBotCommandTestRequest(
    Guid SessionId,
    string SenderQqId,
    string CommandText);

public sealed record OneBotBindChannelRequest(
    string ChannelKey,
    Guid SessionId,
    bool IsGroup);

public sealed record OneBotImportSpeakersRequest(
    string SpeakersJsonPath);

/// <summary>
/// OneBot &amp; legacy MaiBot operational endpoints:
/// - Unauthenticated GET /health for container and reverse-proxy health probes
/// - Authenticated /api/maibot/* endpoints for OneBot status, LLM cache/token metering,
///   legacy migration, Body/MaiWeave bridge pushes, and owner command execution.
/// </summary>
public sealed class MaiBotEndpoints : IEndpointModule
{
    public string Name => "MaiBot";
    public string? ClientScriptPath => null;

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/health", GetHealth);

        RouteGroupBuilder group = routes.MapGroup("/api/maibot");
        group.MapGet("/status", GetStatus);
        group.MapGet("/sessions", GetMaiBotSessions);
        group.MapGet("/usage", GetUsage);
        group.MapPost("/migrate", RunMigration);
        group.MapPost("/bridge/body", PushBodyBridge);
        group.MapPost("/bridge/maiweave", PushMaiWeaveBridge);
        group.MapPost("/command", ExecuteOwnerCommand);
        group.MapPost("/sleep-review", TriggerDailySleepReview);
        group.MapPost("/onebot/event", InjectOneBotEvent);
        group.MapPost("/onebot/bind", BindOneBotChannel);
        group.MapPost("/onebot/import-speakers", ImportOneBotSpeakers);
    }

    // Unauthenticated liveness/readiness probe: intentionally returns only a constant status.
    // Account identifiers, nicknames and channel state belong to authenticated status APIs.
    private static IResult GetHealth() => Results.Ok(new { status = "ok" });

    private static IResult GetStatus(
        OneBotGatewayService oneBot,
        UsageMeteringModelGateway? meteringGateway,
        WorkbenchSessionService sessions,
        TimelineDagStore? dagStore = null,
        IGroupAirPlanner? groupPlanner = null,
        CognitiveRp.Kernel.Abstractions.Memory.IStaticTextEmbedder? embedder = null,
        CognitiveRp.Kernel.Abstractions.Storage.IGlobalSharedMemoryStore? globalShared = null)
    {
        OneBotStatusSnapshot ob = oneBot.GetStatusSnapshot();
        LlmUsageSummary? usage24h = meteringGateway?.GetUsageSummary(24);
        LocalLoraFallbackStats? localLoraStats = meteringGateway?.InnerGateway is LocalLoraCloudFallbackGateway lf
            ? lf.GetStats()
            : null;
        CloudPlannerStats? cloudPlannerStats = groupPlanner is CloudGroupAirPlanner cp
            ? cp.GetStats()
            : null;
        TimelineMemoryDiagnostics? timelineStats = dagStore?.GetMemoryDiagnostics();
        var staticEmbedder = embedder as CognitiveRp.Kernel.Memory.StaticTextEmbedder;
        var embedderStats = staticEmbedder is null
            ? null
            : new
            {
                hasModel2VecWeights = staticEmbedder.HasModel2VecWeights,
                vocabSize = staticEmbedder.Model2VecVocabSize,
                useModel2Vec = staticEmbedder.UseModel2Vec,
                weightsFile = staticEmbedder.Model2VecWeightsPath is null ? null : Path.GetFileName(staticEmbedder.Model2VecWeightsPath)
            };
        var globalSharedStats = globalShared is null
            ? null
            : new
            {
                globalRulesCount = globalShared.ListGlobalRules(onlyApproved: true).Count,
                whitelistedPublicFactsCount = globalShared.ListWhitelistedFacts(onlyEnabled: true).Count
            };
        return Results.Ok(new
        {
            service = "CognitiveMaiBot",
            gatewayKind = meteringGateway?.GatewayKind ?? "direct",
            actorModel = meteringGateway?.ActorModel ?? "unknown",
            preCortexModel = meteringGateway?.PreCortexModel ?? "unknown",
            availableCharacters = sessions.GetAvailableCharacters(),
            onebot = ob,
            localLora = localLoraStats,
            cloudPlanner = cloudPlannerStats,
            timeline = timelineStats,
            embedder = embedderStats,
            globalShared = globalSharedStats,
            usage24h
        });
    }

    private static IResult GetMaiBotSessions(
        WorkbenchSessionService sessions,
        OneBotGatewayService oneBot) =>
        Results.Ok(sessions.ListSessions(oneBot.GetMappedChannelSessions()));

    private static IResult GetUsage(int? hours, UsageMeteringModelGateway? meteringGateway)
    {
        if (meteringGateway is null)
        {
            return Results.Ok(new LlmUsageSummary(hours ?? 24, 0, 0, 0, 0, 0.0, 0.0, Array.Empty<LlmUsageByModelRow>()));
        }
        return Results.Ok(meteringGateway.GetUsageSummary(hours ?? 24));
    }

    private static async Task<IResult> RunMigration(
        MaiBotMigrationRequest request,
        MaiBotLegacyMigrator migrator,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(request.SessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        MaiBotMigrationResult res = await migrator.MigrateAsync(request, sess.HeadNodeId, ct).ConfigureAwait(false);
        return Results.Ok(res);
    }

    private static IResult PushBodyBridge(
        BodyBridgePushRequest request,
        CompanionDriver companion,
        IClockProvider clock)
    {
        double now = clock.CurrentWallUnixSeconds;
        var snapshot = new BodyPhysiologySnapshot(
            Ok: true,
            Energy: request.Energy,
            Glucose: request.Glucose,
            Stress: request.Stress,
            MoodValence: request.MoodValence,
            Sleeping: request.Sleeping ?? false,
            Adenosine: request.Adenosine,
            RAdenosine: request.RAdenosine,
            Caffeine: request.Caffeine,
            CircShiftHours: request.CircShiftHours,
            CarBoost: request.CarBoost);

        CompanionHomeostasisEngine engine;
        if (request.SessionId is { } sid && sid != Guid.Empty)
        {
            engine = companion.GetOrCreateSessionEngine(sid, request.CharacterId);
            engine.UpdateBodySnapshot(snapshot, now);
        }
        else
        {
            companion.BroadcastBodySnapshot(snapshot, now);
            engine = companion.HomeostasisEngine;
        }

        var flags = engine.ExternalFlags(now);
        return Results.Ok(new
        {
            ok = true,
            broadcast = request.SessionId is null || request.SessionId == Guid.Empty,
            activeFlags = flags.ToActiveFlagNames(),
            projectedState = engine.ProjectStateReadOnly(now).ToImmutableFloatDictionary()
        });
    }

    private static IResult PushMaiWeaveBridge(
        MaiWeaveBridgePushRequest request,
        CompanionDriver companion,
        IClockProvider clock)
    {
        double now = clock.CurrentWallUnixSeconds;
        var snapshot = new LifestyleSnapshot(
            Sleeping: request.Sleeping,
            EffectiveSleeping: request.EffectiveSleeping || request.Sleeping,
            Quiet: request.Quiet);

        CompanionHomeostasisEngine engine;
        if (request.SessionId is { } sid && sid != Guid.Empty)
        {
            engine = companion.GetOrCreateSessionEngine(sid, request.CharacterId);
            engine.UpdateLifestyleSnapshot(snapshot, now);
        }
        else
        {
            companion.BroadcastLifestyleSnapshot(snapshot, now);
            engine = companion.HomeostasisEngine;
        }

        var flags = engine.ExternalFlags(now);
        return Results.Ok(new
        {
            ok = true,
            broadcast = request.SessionId is null || request.SessionId == Guid.Empty,
            activeFlags = flags.ToActiveFlagNames()
        });
    }

    private static async Task<IResult> ExecuteOwnerCommand(
        OneBotCommandTestRequest request,
        MaiBotCommandRouter router,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        SessionStateResponse sess;
        try
        {
            sess = sessions.GetSessionState(request.SessionId);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }

        CommandRouteResult res = await router.TryExecuteAsync(
            request.CommandText,
            request.SenderQqId,
            request.SessionId,
            sess.HeadNodeId,
            sess.CharacterId,
            ct).ConfigureAwait(false);
        return Results.Ok(res);
    }

    private static async Task<IResult> TriggerDailySleepReview(
        OneBotGatewayService oneBot,
        CancellationToken ct)
    {
        DailyReviewSummary summary = await oneBot.RunDailySleepReviewAsync(ct).ConfigureAwait(false);
        return Results.Ok(summary);
    }

    private static async Task<IResult> InjectOneBotEvent(
        JsonElement payload,
        OneBotGatewayService oneBot,
        CancellationToken ct)
    {
        OneBotProcessingResult res = await oneBot.ProcessInboundEventAsync(payload, ct).ConfigureAwait(false);
        return Results.Ok(res);
    }

    private static async Task<IResult> BindOneBotChannel(
        OneBotBindChannelRequest request,
        OneBotGatewayService oneBot)
    {
        await oneBot.BindChannelSessionAsync(request.ChannelKey, request.SessionId, request.IsGroup).ConfigureAwait(false);
        return Results.Ok(new
        {
            ok = true,
            channelKey = request.ChannelKey,
            sessionId = request.SessionId,
            isGroup = request.IsGroup
        });
    }

    private static async Task<IResult> ImportOneBotSpeakers(
        OneBotImportSpeakersRequest request,
        OneBotGatewayService oneBot,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SpeakersJsonPath) || !File.Exists(request.SpeakersJsonPath))
        {
            return Results.BadRequest(new { error = "file_not_found", message = $"speakers.json not found: {request.SpeakersJsonPath}" });
        }

        int imported = await oneBot.ImportSpeakersJsonAsync(request.SpeakersJsonPath, ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            ok = true,
            speakersImported = imported
        });
    }
}
