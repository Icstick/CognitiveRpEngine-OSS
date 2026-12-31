using System.Collections.Immutable;
using System.Diagnostics;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Retrieval;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed record AdminCalibrateCompanionRequest(
    double? Closeness = null,
    double? Barrier = null,
    double? Warmth = null,
    double? Energy = null,
    double? Lingering = null,
    double? Fluster = null,
    bool ResetToBaseline = false,
    double? AddCaffeineMg = null,
    double? CircadianShiftHours = null);

public sealed record AdminLoreUpsertRequest(
    string? EntryId,
    string[] Keys,
    string Content,
    bool Constant = false,
    bool UseRegex = false,
    int InsertionOrder = 50,
    string Scope = "both");

public sealed record AdminCepackPromptsRequest(
    string? Name,
    string? Tier0aWorldBytes,
    string? Tier0bActorBytes);

public sealed record AdminCepackDynamicsRequest(
    Dictionary<string, float>? Baselines,
    Dictionary<string, float>? HalfLivesSeconds,
    Dictionary<string, float>? Floors);

public sealed record AdminCepackRoutinesRequest(
    RoutineAffordanceSpec[]? RoutineAffordances);

public sealed record AdminLedgerCreateRequest(
    string EntryKind,
    string Content,
    string? Scope = "group",
    string? Person = "主人",
    string? DueHint = "",
    double? MinGapHours = 2.0,
    string? Reason = "",
    bool ApproveImmediately = false);

public sealed record AdminLedgerActionRequest(
    string Action,
    string? ContentOverride = null,
    string? ScopeOverride = null);

public sealed record AdminAirCheckRequest(
    string? ChannelKey,
    string SpeakerName,
    string Text,
    bool ExplicitAtBot = false,
    bool MentionsOther = false,
    bool QuotesOther = false);

public sealed record AdminBatchRetireMemoriesRequest(
    string[] LogicalKeys,
    string? Reason = null);

public sealed record AdminReembedMemoriesRequest(
    bool DeduplicateFacts = true,
    float? SimilarityThreshold = null);

public sealed record AdminScriptDecisionRequest(
    string Decision,
    string? Reason = null);

public sealed record AdminBatchScriptDecisionRequest(
    string Decision,
    bool OnlyPending = true,
    string[]? LogicalKeys = null,
    string? Reason = null);

public sealed record AdminGlobalRuleCreateRequest(
    string EntryKind,
    string Scope,
    string Content,
    bool ApproveImmediately = true,
    string? Reason = null);

public sealed record AdminWhitelistFactRequest(
    string LogicalKey,
    Guid SourceSessionId,
    string? CharacterId = null,
    string? FactText = null,
    string[]? Entities = null,
    bool Enabled = true);

public sealed record AdminLifeOverrideRequest(
    string? PlaceId = null,
    bool WalkViaRoute = false,
    string? ActivityKind = null,
    string? ActivityText = null,
    string? BookId = null,
    int? BookChapter = null,
    string? BookStatus = null,
    int? DurationMinutes = 90,
    bool ClearOverride = false,
    bool TriggerMeal = false,
    double? AddTeaCaffeineMg = null);

/// <summary>
/// Comprehensive MaiBot-style Web Configuration &amp; Inspection Console API (/api/admin/*).
/// All routes inherit LoopbackSecurityMiddleware (Bearer 256-bit auth + Host/Origin validation).
/// </summary>
public sealed class AdminConfigEndpoints : IEndpointModule
{
    private static readonly double ProcessStartWallTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public string Name => "AdminConfig";
    public string? ClientScriptPath => null;

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder admin = routes.MapGroup("/api/admin");

        // Overview & Health
        admin.MapGet("/overview", GetOverview);

        // Runtime Engine & Plugin Configuration (live apply + SQLite persistence)
        admin.MapGet("/config", GetConfig);
        admin.MapPut("/config", UpdateConfigAsync);
        admin.MapPost("/config/reset", ResetConfigAsync);

        // Companion 6D Homeostasis & Borbély Physiology Inspector + Live Calibration
        admin.MapGet("/companion/{sessionId:guid}", InspectCompanion);
        admin.MapPost("/companion/{sessionId:guid}/calibrate", CalibrateCompanionAsync);

        // Companion Life Engine ("此刻" Card + Manual Override + .cepack life import)
        admin.MapGet("/life/{characterId}", GetLifeStatus);
        admin.MapPost("/life/{characterId}/override", OverrideLifeStatusAsync);
        admin.MapPost("/cepack/{characterId}/life/import-defaults", ImportDefaultLifeToCepackAsync);

        // .cepack / Worldbook Lore Viewer & Editor (chihiro_worldbook equivalent)
        admin.MapGet("/cepack/{characterId}", GetCepackDetail);
        admin.MapPost("/cepack/{characterId}/lore", UpsertLoreEntryAsync);
        admin.MapDelete("/cepack/{characterId}/lore/{entryId}", DeleteLoreEntryAsync);
        admin.MapPut("/cepack/{characterId}/prompts", UpdateCepackPromptsAsync);
        admin.MapPut("/cepack/{characterId}/dynamics", UpdateCepackDynamicsAsync);
        admin.MapPut("/cepack/{characterId}/routines", UpdateCepackRoutinesAsync);
        admin.MapGet("/cepack/{characterId}/export", ExportCepackBytes);

        // Ledger (promises / nudges / taboos / air_lessons) Inspector & Manager
        admin.MapGet("/ledger/{sessionId:guid}", GetLedgerEntries);
        admin.MapPost("/ledger/{sessionId:guid}", CreateLedgerEntryAsync);
        admin.MapPost("/ledger/{sessionId:guid}/{logicalKey}/action", ActOnLedgerEntryAsync);

        // Memories (LifecycleFactRow / SensoryEskRow / SharedTotemRow / IfThenScriptRow)
        admin.MapGet("/memories/{sessionId:guid}", GetSessionMemories);
        admin.MapPost("/memories/{sessionId:guid}/flush", FlushMemoriesAsync);
        admin.MapPost("/memories/{sessionId:guid}/{logicalKey}/retire", RetireMemoryAsync);
        admin.MapPost("/memories/{sessionId:guid}/batch-retire", BatchRetireMemoriesAsync);
        admin.MapPost("/memories/reembed", ReembedMemoriesAsync);
        admin.MapPost("/memories/restore-vectors", RestoreBackedUpVectorsAsync);
        admin.MapPost("/memories/{sessionId:guid}/scripts/{logicalKey}/decide", DecideScriptAsync);
        admin.MapPost("/memories/{sessionId:guid}/scripts/batch-decide", BatchDecideScriptsAsync);
        admin.MapPost("/memories/scripts/batch-decide-all", BatchDecideAllScriptsAsync);

        // Cross-Session Global Shared Layer (global taboo/air_lesson + default-empty Owner public fact whitelist)
        admin.MapGet("/global-memory", GetGlobalSharedMemory);
        admin.MapPost("/global-memory/rules", UpsertGlobalRuleAsync);
        admin.MapDelete("/global-memory/rules/{ruleKey}", DeleteGlobalRuleAsync);
        admin.MapPost("/global-memory/consolidate-duplicate-ledgers", ConsolidateDuplicateLedgersAsync);
        admin.MapPost("/global-memory/shared-facts", UpsertWhitelistedFactAsync);
        admin.MapDelete("/global-memory/shared-facts/{logicalKey}", RemoveWhitelistedFactAsync);

        // Diagnostics, Audit Logs, Speaker Directory & Dry-Run Air-Check
        admin.MapGet("/audit", GetAuditLogs);
        admin.MapGet("/speakers", GetSpeakers);
        admin.MapPost("/diagnostics/air-check", RunAirCheckDryRunAsync);
        admin.MapPost("/diagnostics/sleep-review", TriggerSleepReviewAsync);
    }

    private static IResult GetOverview(
        IClockProvider clock,
        RuntimeConfigService configService,
        OneBotGatewayService oneBot,
        UsageMeteringModelGateway meteringGateway,
        WorkbenchSessionService sessions,
        CepackStore cepackStore,
        IGroupAirPlanner? groupPlanner = null,
        TimelineDagStore? dagStore = null,
        IStaticTextEmbedder? embedder = null,
        IGlobalSharedMemoryStore? globalShared = null)
    {
        double now = clock.CurrentWallUnixSeconds;
        OneBotStatusSnapshot obStatus = oneBot.GetStatusSnapshot();
        IReadOnlyList<OneBotChannelRuntimeInfo> channelRuntime = oneBot.GetChannelRuntimeInfos();
        IReadOnlyList<SessionSummaryDto> sessionList = sessions.ListSessions(oneBot.GetMappedChannelSessions());
        LlmUsageSummary usage24h = meteringGateway.GetUsageSummary(24);
        LlmUsageSummary usage7d = meteringGateway.GetUsageSummary(24 * 7);
        CloudPlannerStats? cloudPlannerStats = groupPlanner is CloudGroupAirPlanner cp ? cp.GetStats() : null;
        LocalLoraFallbackStats? localLoraStats = meteringGateway.InnerGateway is LocalLoraCloudFallbackGateway lf ? lf.GetStats() : null;
        TimelineMemoryDiagnostics? timelineStats = dagStore?.GetMemoryDiagnostics();
        var staticEmbedder = embedder as StaticTextEmbedder;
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

        long workingSetBytes = 0;
        try
        {
            using Process proc = Process.GetCurrentProcess();
            workingSetBytes = proc.WorkingSet64;
        }
        catch
        {
            // Best-effort process telemetry
        }

        int speakerCount = 0;
        try
        {
            speakerCount = oneBot.GetSpeakerDirectoryCount();
        }
        catch
        {
            // Best-effort read
        }

        var characterCards = sessions.GetAvailableCharacters()
            .Select(cid =>
            {
                CompiledCepack? pkg = cepackStore.GetPackage(cid);
                return new
                {
                    characterId = cid,
                    name = pkg?.Name ?? cid,
                    loreCount = pkg?.Tier2LoreEntries.Length ?? 0,
                    regexCount = pkg?.RegexScripts.Length ?? 0,
                    routineCount = pkg?.DriverCatalog.RoutineAffordances.Length ?? 0,
                    storyletCount = pkg?.DriverCatalog.Storylets.Length ?? 0
                };
            })
            .ToArray();

        return Results.Ok(new
        {
            service = "CognitiveMaiBot",
            version = "1.3.0",
            wallTs = now,
            beijingClock = CloudGroupAirPlanner.FormatBeijingClock(now),
            uptimeSeconds = Math.Max(0, Math.Round(now - ProcessStartWallTs, 1)),
            workingSetMb = Math.Round(workingSetBytes / (1024.0 * 1024.0), 1),
            gatewayKind = meteringGateway.GatewayKind,
            actorModel = meteringGateway.ActorModel,
            preCortexModel = meteringGateway.PreCortexModel,
            onebot = obStatus,
            cloudPlanner = cloudPlannerStats,
            localLora = localLoraStats,
            timeline = timelineStats,
            embedder = embedderStats,
            globalShared = globalSharedStats,
            speakerCount,
            channels = channelRuntime,
            sessions = sessionList,
            characters = characterCards,
            usage24h,
            usage7d,
            configUpdatedWallTs = configService.Current.UpdatedWallTs
        });
    }

    private static IResult GetConfig(RuntimeConfigService configService) =>
        Results.Ok(configService.Current);

    private static async Task<IResult> UpdateConfigAsync(
        EngineRuntimeConfig request,
        RuntimeConfigService configService,
        CancellationToken ct)
    {
        EngineRuntimeConfig updated = await configService.UpdateAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(new { ok = true, config = updated });
    }

    private static async Task<IResult> ResetConfigAsync(
        RuntimeConfigService configService,
        CancellationToken ct)
    {
        EngineRuntimeConfig defaults = await configService.ResetToStartupDefaultsAsync(ct).ConfigureAwait(false);
        return Results.Ok(new { ok = true, config = defaults });
    }

    private static IResult InspectCompanion(
        Guid sessionId,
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
        CompanionHomeostasisEngine eng = companion.GetOrCreateSessionEngine(sessionId, sess.CharacterId);
        CompanionHomeostasisEngine proj = eng.CloneForReadOnlyProjection();
        if (proj.LastTickTs <= 0.0)
        {
            proj.RestoreAnchor(StateVector6D.FromDictionary(sess.State6D, proj.Profile), now, 0.0);
        }

        StateVector6D projected = proj.ProjectStateReadOnly(now);
        PhysiologyFlags flags = proj.ExternalFlags(now);
        var privateCue = companion.Renderer.RenderContext(proj, ChannelScope.Private, sess.HeadNodeId, sess.CharacterId, now);
        var groupCue = companion.Renderer.RenderContext(proj, ChannelScope.SocialGroup, sess.HeadNodeId, sess.CharacterId, now);
        var lifeEval = companion.LifeEngine?.EvaluateAt(sess.CharacterId, now);

        string sessionKey = sessionId.ToString("N");
        ProactiveQueueSnapshot queue = queueStore.GetSnapshot(sessionKey);
        int dailyUsed = CompanionProactiveScheduler.EffectiveDailyCount(queue, now, eng.TimeZone);

        return Results.Ok(new
        {
            sessionId,
            characterId = sess.CharacterId,
            characterName = sess.CharacterName,
            headNodeId = sess.HeadNodeId,
            turnCount = sess.TurnCount,
            beijingClock = CloudGroupAirPlanner.FormatBeijingClock(now),
            alignedState = eng.AlignedAnchorState.ToImmutableFloatDictionary(),
            projectedState = projected.ToImmutableFloatDictionary(),
            profile = new
            {
                baselines = new Dictionary<string, double>
                {
                    ["closeness"] = eng.Profile.BaselineCloseness,
                    ["barrier"] = eng.Profile.BaselineBarrier,
                    ["warmth"] = eng.Profile.BaselineWarmth,
                    ["energy"] = eng.Profile.BaselineEnergy,
                    ["lingering"] = eng.Profile.BaselineLingering,
                    ["fluster"] = eng.Profile.BaselineFluster
                },
                floors = new Dictionary<string, double>
                {
                    ["closeness"] = eng.Profile.FloorCloseness,
                    ["barrier"] = eng.Profile.FloorBarrier,
                    ["warmth"] = eng.Profile.FloorWarmth,
                    ["energy"] = eng.Profile.FloorEnergy,
                    ["lingering"] = eng.Profile.FloorLingering,
                    ["fluster"] = eng.Profile.FloorFluster
                },
                halfLivesHours = new Dictionary<string, double>
                {
                    ["closeness"] = Math.Round(eng.Profile.HalfLifeClosenessSeconds / 3600.0, 2),
                    ["barrier"] = Math.Round(eng.Profile.HalfLifeBarrierSeconds / 3600.0, 2),
                    ["warmth"] = Math.Round(eng.Profile.HalfLifeWarmthSeconds / 3600.0, 2),
                    ["energy"] = Math.Round(eng.Profile.HalfLifeEnergySeconds / 3600.0, 2),
                    ["lingering"] = Math.Round(eng.Profile.HalfLifeLingeringSeconds / 3600.0, 2),
                    ["fluster"] = Math.Round(eng.Profile.HalfLifeFlusterSeconds / 3600.0, 2)
                }
            },
            physiology = new
            {
                activeFlags = flags.ToActiveFlagNames(),
                bodyFresh = flags.BodyFresh,
                maiWeaveFresh = flags.MaiWeaveFresh,
                glucose = flags.Glucose,
                adenosine = Math.Round(flags.Adenosine, 3),
                effectiveAdenosine = Math.Round(flags.EffectiveAdenosine, 3),
                melatonin = Math.Round(flags.Melatonin, 3),
                caffeineMg = Math.Round(flags.CaffeineMg, 1),
                carBoost = Math.Round(flags.CarBoost, 3),
                circShiftHours = Math.Round(flags.CircShiftHours, 2),
                bodySleeping = flags.BodySleeping,
                drowsyAdenosine = flags.DrowsyAdenosine,
                caffeineAlert = flags.CaffeineAlert,
                morningGroggy = flags.MorningGroggy
            },
            timestamps = new
            {
                alignedAnchorWallTs = eng.AlignedAnchorWallTs,
                pendingUnalignedSeconds = Math.Round(eng.PendingUnalignedSeconds, 1),
                lastUserMsgTs = eng.LastUserMsgTs,
                lastBotSendTs = eng.LastBotSendTs,
                activeAbsenceHours = Math.Round(eng.ActiveAbsenceHours(now), 2),
                lastEventName = eng.LastEventName,
                lastEventTs = eng.LastEventTs,
                lastEventIsGroup = eng.LastEventIsGroup
            },
            recentEvents = eng.LastEventsSummary,
            renderedPrivateCue = privateCue,
            renderedGroupCue = groupCue,
            life = lifeEval is null ? null : new
            {
                currentPlaceId = lifeEval.Snapshot.CurrentPlaceId,
                currentPlaceName = lifeEval.Snapshot.CurrentPlaceName,
                activityKind = lifeEval.Snapshot.ActivityKind,
                activityText = lifeEval.Snapshot.ActivityText,
                activeTransit = lifeEval.Snapshot.ActiveTransit,
                isSleeping = lifeEval.IsSleeping,
                isQuiet = lifeEval.IsQuiet
            },
            proactive = new
            {
                dailyUsed,
                dailyLimit = companion.ProactiveScheduler.DefaultOptions.DailyLimit,
                queue
            }
        });
    }

    private static async Task<IResult> CalibrateCompanionAsync(
        Guid sessionId,
        AdminCalibrateCompanionRequest request,
        WorkbenchSessionService sessions,
        CompanionDriver companion,
        TimelineDagStore dagStore,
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

        double now = clock.CurrentWallUnixSeconds;
        bool hasStateEdit = request.ResetToBaseline ||
                            request.Closeness.HasValue ||
                            request.Barrier.HasValue ||
                            request.Warmth.HasValue ||
                            request.Energy.HasValue ||
                            request.Lingering.HasValue ||
                            request.Fluster.HasValue;

        var (projected, activeFlags) = await sessions.RunWithSessionGateAsync(sessionId, async lockCt =>
        {
            CompanionHomeostasisEngine eng = companion.GetOrCreateSessionEngine(sessionId, sess.CharacterId);

            if (request.ResetToBaseline)
            {
                eng.ResetToBaseline(now);
            }
            else if (hasStateEdit)
            {
                eng.Tick(now);
                StateVector6D cur = eng.AlignedAnchorState;
                var updated = new StateVector6D(
                    Closeness: request.Closeness ?? cur.Closeness,
                    Barrier: request.Barrier ?? cur.Barrier,
                    Warmth: request.Warmth ?? cur.Warmth,
                    Energy: request.Energy ?? cur.Energy,
                    Lingering: request.Lingering ?? cur.Lingering,
                    Fluster: request.Fluster ?? cur.Fluster);
                eng.RestoreAnchor(updated, now, 0.0);
            }

            if (request.AddCaffeineMg is > 0.0)
            {
                eng.RecordCaffeineIntake(request.AddCaffeineMg.Value, now);
            }
            if (request.CircadianShiftHours.HasValue)
            {
                eng.SetCircadianShiftHours(Math.Clamp(request.CircadianShiftHours.Value, -6.0, 6.0));
            }

            ImmutableDictionary<string, float> projMap = eng.ProjectStateReadOnly(now).ToImmutableFloatDictionary();
            if (hasStateEdit)
            {
                await dagStore.RecordStateCalibrationAsync(sessionId, sess.Mode, now, projMap, lockCt).ConfigureAwait(false);
            }
            return (projMap, eng.ExternalFlags(now).ToActiveFlagNames());
        }, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            ok = true,
            sessionId,
            persisted = hasStateEdit,
            projectedState = projected,
            activeFlags
        });
    }

    private static IResult GetCepackDetail(string characterId, CepackStore cepackStore)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found in CepackStore." });
        }

        return Results.Ok(new
        {
            characterId = pkg.CharacterId,
            name = pkg.Name,
            formatVersion = pkg.FormatVersion,
            tier0aWorldBytes = pkg.Tier0aWorldBytes,
            tier0bActorBytes = pkg.Tier0bActorBytes,
            loreEntries = pkg.Tier2LoreEntries,
            regexScripts = pkg.RegexScripts,
            dynamics = new
            {
                baselines = pkg.DriverCatalog.DefaultBaselines,
                halfLivesSeconds = pkg.DriverCatalog.HalfLivesSeconds,
                floors = pkg.DriverCatalog.Floors
            },
            routineAffordances = pkg.DriverCatalog.RoutineAffordances,
            storylets = pkg.DriverCatalog.Storylets,
            arcPhases = pkg.DriverCatalog.ArcPhases,
            warnings = pkg.Warnings
        });
    }

    private static async Task<IResult> UpsertLoreEntryAsync(
        string characterId,
        AdminLoreUpsertRequest request,
        CepackStore cepackStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            return Results.BadRequest(new { error = "empty_content", message = "Worldbook entry content is required." });
        }

        string entryId = string.IsNullOrWhiteSpace(request.EntryId)
            ? $"wb_{Guid.NewGuid():N}"[..14]
            : request.EntryId.Trim();
        ImmutableArray<string> keys = request.Keys is { Length: > 0 }
            ? [.. request.Keys.Select(k => (k ?? string.Empty).Trim()).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal)]
            : ImmutableArray<string>.Empty;
        string scope = NormalizeLoreScope(request.Scope);

        var nextEntry = new LorebookEntry(
            EntryId: entryId,
            Keys: keys,
            Content: request.Content.Trim(),
            Constant: request.Constant,
            UseRegex: request.UseRegex,
            InsertionOrder: Math.Clamp(request.InsertionOrder, 0, 9999),
            Scope: scope);

        var list = pkg.Tier2LoreEntries.ToList();
        int idx = list.FindIndex(l => string.Equals(l.EntryId, entryId, StringComparison.Ordinal));
        if (idx >= 0) list[idx] = nextEntry;
        else list.Add(nextEntry);

        CompiledCepack updated = pkg with { Tier2LoreEntries = [.. list] };
        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);

        return Results.Ok(new { ok = true, entry = nextEntry, totalLoreCount = updated.Tier2LoreEntries.Length });
    }

    private static async Task<IResult> DeleteLoreEntryAsync(
        string characterId,
        string entryId,
        CepackStore cepackStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        string cleanId = Uri.UnescapeDataString(entryId).Trim();
        var kept = pkg.Tier2LoreEntries.Where(l => !string.Equals(l.EntryId, cleanId, StringComparison.Ordinal)).ToImmutableArray();
        if (kept.Length == pkg.Tier2LoreEntries.Length)
        {
            return Results.NotFound(new { error = "lore_not_found", message = $"Lore entry '{cleanId}' not found." });
        }

        CompiledCepack updated = pkg with { Tier2LoreEntries = kept };
        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        return Results.Ok(new { ok = true, deletedEntryId = cleanId, totalLoreCount = updated.Tier2LoreEntries.Length });
    }

    private static async Task<IResult> UpdateCepackPromptsAsync(
        string characterId,
        AdminCepackPromptsRequest request,
        CepackStore cepackStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        CompiledCepack updated = pkg with
        {
            Name = !string.IsNullOrWhiteSpace(request.Name) ? request.Name.Trim() : pkg.Name,
            Tier0aWorldBytes = request.Tier0aWorldBytes ?? pkg.Tier0aWorldBytes,
            Tier0bActorBytes = request.Tier0bActorBytes ?? pkg.Tier0bActorBytes
        };
        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            ok = true,
            characterId = updated.CharacterId,
            name = updated.Name,
            tier0aLength = updated.Tier0aWorldBytes.Length,
            tier0bLength = updated.Tier0bActorBytes.Length
        });
    }

    private static async Task<IResult> UpdateCepackDynamicsAsync(
        string characterId,
        AdminCepackDynamicsRequest request,
        CepackStore cepackStore,
        CompanionDriver companion,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        static ImmutableDictionary<string, float> MergeFloatMap(
            ImmutableDictionary<string, float> existing,
            Dictionary<string, float>? incoming,
            float min,
            float max)
        {
            if (incoming is null || incoming.Count == 0) return existing;
            var b = existing.ToBuilder();
            foreach (var (k, v) in incoming)
            {
                if (!string.IsNullOrWhiteSpace(k) && !float.IsNaN(v) && !float.IsInfinity(v))
                {
                    b[k.Trim().ToLowerInvariant()] = Math.Clamp(v, min, max);
                }
            }
            return b.ToImmutable();
        }

        CepackDriverCatalog nextCat = pkg.DriverCatalog with
        {
            DefaultBaselines = MergeFloatMap(pkg.DriverCatalog.DefaultBaselines, request.Baselines, 0f, 100f),
            HalfLivesSeconds = MergeFloatMap(pkg.DriverCatalog.HalfLivesSeconds, request.HalfLivesSeconds, 60f, 86400f * 365f),
            Floors = MergeFloatMap(pkg.DriverCatalog.Floors, request.Floors, 0f, 100f)
        };

        CompiledCepack updated = pkg with { DriverCatalog = nextCat };
        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        companion.ReloadCatalogProfileForAll(characterId);

        return Results.Ok(new
        {
            ok = true,
            characterId,
            dynamics = new
            {
                baselines = nextCat.DefaultBaselines,
                halfLivesSeconds = nextCat.HalfLivesSeconds,
                floors = nextCat.Floors
            }
        });
    }

    private static async Task<IResult> UpdateCepackRoutinesAsync(
        string characterId,
        AdminCepackRoutinesRequest request,
        CepackStore cepackStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        var normalized = new List<RoutineAffordanceSpec>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        if (request.RoutineAffordances is { Length: > 0 } incoming)
        {
            for (int i = 0; i < incoming.Length; i++)
            {
                RoutineAffordanceSpec item = incoming[i];
                string residue = CompanionContextRenderer.FormatRoutineAffordance(item.ResidueText);
                if (string.IsNullOrWhiteSpace(residue))
                {
                    continue;
                }

                string dayKind = NormalizeRoutineDayKind(item.DayKind);
                string timeBucket = NormalizeRoutineTimeBucket(item.TimeBucket);
                string sliceId = string.IsNullOrWhiteSpace(item.SliceId)
                    ? $"rt_{timeBucket}_{i + 1}"
                    : item.SliceId.Trim();
                while (!usedIds.Add(sliceId))
                {
                    sliceId = $"{sliceId}_{i + 1}";
                }

                normalized.Add(new RoutineAffordanceSpec(sliceId, dayKind, timeBucket, residue));
            }
        }

        if (normalized.Count == 0)
        {
            return Results.BadRequest(new { error = "empty_routines", message = "At least one valid routine affordance is required." });
        }

        CepackDriverCatalog nextCat = pkg.DriverCatalog with
        {
            RoutineAffordances = [.. normalized]
        };
        CompiledCepack updated = pkg with { DriverCatalog = nextCat };
        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            ok = true,
            characterId,
            count = nextCat.RoutineAffordances.Length,
            routineAffordances = nextCat.RoutineAffordances
        });
    }

    private static IResult ExportCepackBytes(string characterId, CepackStore cepackStore)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        byte[] bytes = CepackStore.SerializeToCepackBytes(pkg);
        return Results.File(bytes, "application/octet-stream", $"{pkg.CharacterId}.cepack");
    }

    private static string NormalizeRoutineDayKind(string? raw)
    {
        string s = (raw ?? "any").Trim().ToLowerInvariant();
        return s is "any" or "weekday" or "weekend" ? s : "any";
    }

    private static string NormalizeRoutineTimeBucket(string? raw)
    {
        string s = (raw ?? "morning").Trim().ToLowerInvariant();
        return s is "morning" or "afternoon" or "evening" or "late_night" ? s : "morning";
    }

    private static IResult GetLedgerEntries(
        Guid sessionId,
        string? kind,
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

        var rows = cowStore.GetVisible<ProspectiveLedgerRow>(sess.HeadNodeId)
            .Where(r => string.IsNullOrWhiteSpace(kind) || string.Equals(r.EntryKind, kind.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.CreatedAtTs)
            .ThenByDescending(r => r.RowId)
            .ToArray();

        return Results.Ok(new
        {
            sessionId,
            headNodeId = sess.HeadNodeId,
            total = rows.Length,
            items = rows
        });
    }

    private static async Task<IResult> CreateLedgerEntryAsync(
        Guid sessionId,
        AdminLedgerCreateRequest request,
        WorkbenchSessionService sessions,
        CompanionDriver companion,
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

        if (string.IsNullOrWhiteSpace(request.Content))
        {
            return Results.BadRequest(new { error = "empty_content", message = "Ledger content cannot be empty." });
        }

        double now = clock.CurrentWallUnixSeconds;
        string kind = (request.EntryKind ?? string.Empty).Trim().ToLowerInvariant();
        ProspectiveLedgerRow created;

        switch (kind)
        {
            case CompanionLedgerService.KindPromise:
                created = await companion.LedgerService.AddPromiseAsync(
                    sess.HeadNodeId,
                    request.Content,
                    person: request.Person ?? "主人",
                    dueHint: request.DueHint ?? string.Empty,
                    now: now,
                    ct: ct).ConfigureAwait(false);
                break;

            case CompanionLedgerService.KindNudge:
                created = await companion.LedgerService.AddNudgeAsync(
                    sess.HeadNodeId,
                    request.Content,
                    minGapHours: request.MinGapHours ?? 2.0,
                    now: now,
                    ct: ct).ConfigureAwait(false);
                break;

            case CompanionLedgerService.KindTaboo:
                created = await companion.LedgerService.ProposeTabooAsync(
                    sess.HeadNodeId,
                    request.Content,
                    reason: request.Reason ?? "webui",
                    now: now,
                    ct: ct).ConfigureAwait(false);
                if (request.ApproveImmediately)
                {
                    created = await companion.LedgerService.ApproveTabooAsync(
                        sess.HeadNodeId,
                        created.LogicalKey,
                        now: now,
                        ct: ct).ConfigureAwait(false) ?? created;
                }
                break;

            case CompanionLedgerService.KindAirLesson:
                created = await companion.LedgerService.ProposeAirLessonAsync(
                    sess.HeadNodeId,
                    request.Content,
                    scope: request.Scope ?? CompanionLedgerService.ScopeGroup,
                    reason: request.Reason ?? "webui",
                    now: now,
                    ct: ct).ConfigureAwait(false);
                if (request.ApproveImmediately)
                {
                    created = await companion.LedgerService.ApproveAirLessonAsync(
                        sess.HeadNodeId,
                        created.LogicalKey,
                        now: now,
                        ct: ct).ConfigureAwait(false) ?? created;
                }
                break;

            default:
                return Results.BadRequest(new { error = "invalid_kind", message = $"Unsupported ledger entryKind '{request.EntryKind}'." });
        }

        return Results.Ok(new { ok = true, item = created });
    }

    private static async Task<IResult> ActOnLedgerEntryAsync(
        Guid sessionId,
        string logicalKey,
        AdminLedgerActionRequest request,
        WorkbenchSessionService sessions,
        CompanionDriver companion,
        ICowRecordStore cowStore,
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

        string cleanKey = Uri.UnescapeDataString(logicalKey).Trim();
        string action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        double now = clock.CurrentWallUnixSeconds;

        ProspectiveLedgerRow? existing = cowStore.GetVisible<ProspectiveLedgerRow>(sess.HeadNodeId)
            .FirstOrDefault(r => string.Equals(r.LogicalKey, cleanKey, StringComparison.Ordinal));
        if (existing is null)
        {
            return Results.NotFound(new { error = "ledger_not_found", message = $"Ledger '{cleanKey}' not found." });
        }

        ProspectiveLedgerRow? result = action switch
        {
            "approve" when existing.EntryKind == CompanionLedgerService.KindTaboo =>
                await companion.LedgerService.ApproveTabooAsync(sess.HeadNodeId, cleanKey, request.ContentOverride, now, ct).ConfigureAwait(false),
            "approve" when existing.EntryKind == CompanionLedgerService.KindAirLesson =>
                await companion.LedgerService.ApproveAirLessonAsync(sess.HeadNodeId, cleanKey, request.ContentOverride, request.ScopeOverride, now: now, ct: ct).ConfigureAwait(false),
            "reject" =>
                await companion.LedgerService.CompleteOrCancelAsync(sess.HeadNodeId, cleanKey, "rejected", ct).ConfigureAwait(false),
            "revoke" =>
                await companion.LedgerService.CompleteOrCancelAsync(sess.HeadNodeId, cleanKey, "revoked", ct).ConfigureAwait(false),
            "done" or "complete" =>
                await companion.LedgerService.CompleteOrCancelAsync(sess.HeadNodeId, cleanKey, "done", ct).ConfigureAwait(false),
            "cancel" =>
                await companion.LedgerService.CompleteOrCancelAsync(sess.HeadNodeId, cleanKey, "cancelled", ct).ConfigureAwait(false),
            _ => null
        };

        if (result is null)
        {
            return Results.BadRequest(new { error = "unsupported_action", message = $"Action '{action}' is not supported for kind '{existing.EntryKind}'." });
        }

        return Results.Ok(new { ok = true, item = result });
    }

    private static IResult GetSessionMemories(
        Guid sessionId,
        string? q,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        IGlobalSharedMemoryStore? globalShared = null)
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

        string needle = (q ?? string.Empty).Trim();
        bool Matches(string? s) => needle.Length == 0 || (s?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false);
        var whitelistedKeys = (globalShared?.ListWhitelistedFacts(onlyEnabled: true) ?? [])
            .Select(w => w.LogicalKey)
            .ToHashSet(StringComparer.Ordinal);

        var facts = cowStore.GetVisible<LifecycleFactRow>(sess.HeadNodeId)
            .Where(f => Matches(f.FactText) || f.Entities.Any(Matches))
            .OrderByDescending(f => f.BornNodeId)
            .ThenByDescending(f => f.RowId)
            .Select(f => new
            {
                rowId = f.RowId,
                logicalKey = f.LogicalKey,
                bornNodeId = f.BornNodeId,
                ownerPov = f.OwnerPov,
                factText = f.FactText,
                entities = f.Entities,
                stateView = f.StateView.ToString(),
                confidence = Math.Round(f.Confidence, 2),
                supportCount = f.SupportCount,
                isWhitelisted = whitelistedKeys.Contains(f.LogicalKey)
            })
            .ToArray();

        var episodes = cowStore.GetVisible<SensoryEskRow>(sess.HeadNodeId)
            .Where(e => Matches(e.MicroSceneEvidence) || Matches(e.VerbatimQuote))
            .OrderByDescending(e => e.BornNodeId)
            .ThenByDescending(e => e.RowId)
            .Select(e => new
            {
                rowId = e.RowId,
                logicalKey = e.LogicalKey,
                bornNodeId = e.BornNodeId,
                ownerPov = e.OwnerPov,
                evidence = e.MicroSceneEvidence,
                quote = e.VerbatimQuote,
                arousal = Math.Round(e.ArousalNorm, 2),
                valence = Math.Round(e.Valence, 2),
                decayTier = e.DecayTier.ToString()
            })
            .ToArray();

        var totems = cowStore.GetVisible<SharedTotemRow>(sess.HeadNodeId)
            .Where(t => Matches(t.Label) || Matches(t.UnspokenMeaning))
            .Select(t => new
            {
                rowId = t.RowId,
                logicalKey = t.LogicalKey,
                label = t.Label,
                unspokenMeaning = t.UnspokenMeaning,
                triggers = t.SurfaceTriggers,
                coOwners = t.CoOwners
            })
            .ToArray();

        var scripts = cowStore.GetVisible<IfThenScriptRow>(sess.HeadNodeId)
            .Where(s => Matches(s.IfObservableCue) || Matches(s.MicroResponseBias))
            .Select(s => new
            {
                rowId = s.RowId,
                logicalKey = s.LogicalKey,
                ifCue = s.IfObservableCue,
                thenState = s.ThenExpectedState,
                bias = s.MicroResponseBias,
                lifecycle = s.Lifecycle.ToString(),
                approval = s.Approval.ToString()
            })
            .ToArray();

        return Results.Ok(new
        {
            sessionId,
            headNodeId = sess.HeadNodeId,
            counts = new
            {
                facts = facts.Length,
                episodes = episodes.Length,
                totems = totems.Length,
                scripts = scripts.Length
            },
            facts,
            episodes,
            totems,
            scripts
        });
    }

    private static async Task<IResult> FlushMemoriesAsync(
        Guid sessionId,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        if (!sessions.HasSession(sessionId))
        {
            return Results.NotFound(new { error = "session_not_found", message = $"Session {sessionId} not found." });
        }
        int extracted = await sessions.FlushPendingCompanionMemoriesAsync(sessionId, ct).ConfigureAwait(false);
        return Results.Ok(new { ok = true, sessionId, extractedCount = extracted });
    }

    private static async Task<IResult> RetireMemoryAsync(
        Guid sessionId,
        string logicalKey,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        HybridRetrievalPipeline retrieval,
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

        string cleanKey = Uri.UnescapeDataString(logicalKey).Trim();
        await cowStore.RetireAsync(cleanKey, sess.HeadNodeId, ct).ConfigureAwait(false);
        retrieval.InvalidateCache();
        return Results.Ok(new { ok = true, sessionId, retiredLogicalKey = cleanKey });
    }

    private static async Task<IResult> BatchRetireMemoriesAsync(
        Guid sessionId,
        AdminBatchRetireMemoriesRequest request,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        HybridRetrievalPipeline retrieval,
        SqliteSingleWriterActor db,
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

        string[] keys = (request.LogicalKeys ?? [])
            .Select(k => (k ?? string.Empty).Trim())
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var visibleSet = cowStore.GetVisible<CowRecordHeader>(sess.HeadNodeId)
            .Select(r => r.LogicalKey)
            .ToHashSet(StringComparer.Ordinal);

        var retired = new List<string>();
        int skipped = 0;
        foreach (string key in keys)
        {
            if (!visibleSet.Contains(key))
            {
                skipped++;
                continue;
            }
            await cowStore.RetireAsync(key, sess.HeadNodeId, ct).ConfigureAwait(false);
            retired.Add(key);
        }

        if (retired.Count > 0)
        {
            retrieval.InvalidateCache();
            string detailJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                sessionId,
                headNodeId = sess.HeadNodeId,
                reason = request.Reason ?? "admin_batch_retire",
                retiredCount = retired.Count,
                retiredKeys = retired
            });
            double now = clock.CurrentWallUnixSeconds;
            await db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO onebot_audit_log(wall_ts, channel_key, event_kind, detail_json) VALUES (@ts, @ch, @ek, @dj);";
                cmd.Parameters.AddWithValue("@ts", now);
                cmd.Parameters.AddWithValue("@ch", $"session:{sessionId:N}");
                cmd.Parameters.AddWithValue("@ek", "memory_batch_retire");
                cmd.Parameters.AddWithValue("@dj", detailJson);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }

        return Results.Ok(new
        {
            ok = true,
            sessionId,
            headNodeId = sess.HeadNodeId,
            retiredCount = retired.Count,
            skippedCount = skipped,
            retiredKeys = retired
        });
    }

    private static async Task<IResult> ReembedMemoriesAsync(
        AdminReembedMemoriesRequest? request,
        TimelineDagStore dagStore,
        IStaticTextEmbedder embedder,
        HybridRetrievalPipeline retrieval,
        WorkbenchSessionService sessions,
        RuntimeConfigService configService,
        IClockProvider clock,
        CancellationToken ct)
    {
        double now = clock.CurrentWallUnixSeconds;
        var reembed = await dagStore.ReembedActiveMemoriesAsync(embedder, now, ct).ConfigureAwait(false);

        int totalDedupRetired = 0;
        var dedupBySession = new List<object>();
        if (request?.DeduplicateFacts ?? true)
        {
            float threshold = Math.Clamp(
                request?.SimilarityThreshold ?? configService.Current.Memory.DedupSimilarityThreshold,
                0.70f, 0.99f);
            foreach (SessionSummaryDto s in sessions.ListSessions())
            {
                if (s.HeadNodeId == 0) continue;
                var d = await dagStore.DeduplicateNearDuplicateFactsAsync(s.HeadNodeId, threshold, ct).ConfigureAwait(false);
                totalDedupRetired += d.RetiredDuplicates;
                if (d.RetiredDuplicates > 0)
                {
                    dedupBySession.Add(new { sessionId = s.SessionId, scanned = d.ScannedFacts, retired = d.RetiredDuplicates, keys = d.RetiredLogicalKeys });
                }
            }
        }

        retrieval.InvalidateCache();
        var staticEmb = embedder as StaticTextEmbedder;
        return Results.Ok(new
        {
            ok = true,
            hasModel2VecWeights = staticEmb?.HasModel2VecWeights ?? false,
            useModel2Vec = staticEmb?.UseModel2Vec ?? false,
            factsReembedded = reembed.FactsReembedded,
            episodesReembedded = reembed.EpisodesReembedded,
            vectorsBackedUp = reembed.VectorsBackedUp,
            skippedRetired = reembed.SkippedRetired,
            dedupRetiredCount = totalDedupRetired,
            dedupBySession
        });
    }

    private static async Task<IResult> RestoreBackedUpVectorsAsync(
        TimelineDagStore dagStore,
        HybridRetrievalPipeline retrieval,
        CancellationToken ct)
    {
        var restored = await dagStore.RestoreBackedUpVectorsAsync(ct).ConfigureAwait(false);
        retrieval.InvalidateCache();
        return Results.Ok(new
        {
            ok = true,
            restoredCount = restored.RestoredCount,
            missingBackupCount = restored.MissingBackupCount
        });
    }

    private static async Task<IResult> DecideScriptAsync(
        Guid sessionId,
        string logicalKey,
        AdminScriptDecisionRequest request,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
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

        string cleanKey = Uri.UnescapeDataString(logicalKey).Trim();
        ApprovalStatus? target = ParseScriptDecision(request.Decision);
        if (target is null)
        {
            return Results.BadRequest(new { error = "invalid_decision", message = "Expected 'approve', 'reject', or 'revoke'." });
        }

        IfThenScriptRow? match = cowStore.GetVisible<IfThenScriptRow>(sess.HeadNodeId)
            .FirstOrDefault(s => string.Equals(s.LogicalKey, cleanKey, StringComparison.Ordinal));
        if (match is null)
        {
            return Results.NotFound(new { error = "script_not_found", message = $"Script '{cleanKey}' not found." });
        }

        IfThenScriptRow updated = await ApplyScriptDecisionAsync(cowStore, sess.HeadNodeId, match, target.Value, ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            ok = true,
            sessionId,
            logicalKey = updated.LogicalKey,
            approval = updated.Approval.ToString(),
            lifecycle = updated.Lifecycle.ToString()
        });
    }

    private static async Task<IResult> BatchDecideScriptsAsync(
        Guid sessionId,
        AdminBatchScriptDecisionRequest request,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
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

        ApprovalStatus? target = ParseScriptDecision(request.Decision);
        if (target is null)
        {
            return Results.BadRequest(new { error = "invalid_decision", message = "Expected 'approve', 'reject', or 'revoke'." });
        }

        HashSet<string>? filterKeys = request.LogicalKeys is { Length: > 0 }
            ? request.LogicalKeys.Select(k => k.Trim()).ToHashSet(StringComparer.Ordinal)
            : null;

        var candidates = cowStore.GetVisible<IfThenScriptRow>(sess.HeadNodeId)
            .Where(s => (!request.OnlyPending || s.Approval == ApprovalStatus.PendingApproval)
                        && (filterKeys is null || filterKeys.Contains(s.LogicalKey)))
            .ToArray();

        int processed = 0;
        foreach (IfThenScriptRow row in candidates)
        {
            await ApplyScriptDecisionAsync(cowStore, sess.HeadNodeId, row, target.Value, ct).ConfigureAwait(false);
            processed++;
        }

        return Results.Ok(new { ok = true, sessionId, decision = target.Value.ToString(), processedCount = processed });
    }

    private static async Task<IResult> BatchDecideAllScriptsAsync(
        AdminBatchScriptDecisionRequest request,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        CancellationToken ct)
    {
        ApprovalStatus? target = ParseScriptDecision(request.Decision);
        if (target is null)
        {
            return Results.BadRequest(new { error = "invalid_decision", message = "Expected 'approve', 'reject', or 'revoke'." });
        }

        int totalProcessed = 0;
        var bySession = new List<object>();
        foreach (SessionSummaryDto s in sessions.ListSessions())
        {
            if (s.HeadNodeId == 0) continue;
            var candidates = cowStore.GetVisible<IfThenScriptRow>(s.HeadNodeId)
                .Where(row => !request.OnlyPending || row.Approval == ApprovalStatus.PendingApproval)
                .ToArray();
            if (candidates.Length == 0) continue;

            foreach (IfThenScriptRow row in candidates)
            {
                await ApplyScriptDecisionAsync(cowStore, s.HeadNodeId, row, target.Value, ct).ConfigureAwait(false);
            }
            totalProcessed += candidates.Length;
            bySession.Add(new { sessionId = s.SessionId, count = candidates.Length });
        }

        return Results.Ok(new { ok = true, decision = target.Value.ToString(), totalProcessed, bySession });
    }

    private static IResult GetGlobalSharedMemory(IGlobalSharedMemoryStore globalShared)
    {
        var rules = globalShared.ListGlobalRules();
        var facts = globalShared.ListWhitelistedFacts();
        return Results.Ok(new
        {
            rulesCount = rules.Count,
            whitelistedFactsCount = facts.Count,
            rules,
            whitelistedFacts = facts
        });
    }

    private static async Task<IResult> UpsertGlobalRuleAsync(
        AdminGlobalRuleCreateRequest request,
        IGlobalSharedMemoryStore globalShared,
        IClockProvider clock,
        CancellationToken ct)
    {
        try
        {
            var entry = await globalShared.UpsertGlobalRuleAsync(
                entryKind: request.EntryKind,
                scope: request.Scope,
                content: request.Content,
                approval: request.ApproveImmediately ? ApprovalStatus.Approved : ApprovalStatus.PendingApproval,
                nowTs: clock.CurrentWallUnixSeconds,
                reason: request.Reason ?? "admin_global",
                ct: ct).ConfigureAwait(false);
            return Results.Ok(new { ok = true, item = entry });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return Results.BadRequest(new { error = "invalid_global_rule", message = ex.Message });
        }
    }

    private static async Task<IResult> DeleteGlobalRuleAsync(
        string ruleKey,
        IGlobalSharedMemoryStore globalShared,
        CancellationToken ct)
    {
        string cleanKey = Uri.UnescapeDataString(ruleKey).Trim();
        bool removed = await globalShared.DeleteOrRevokeGlobalRuleAsync(cleanKey, ct).ConfigureAwait(false);
        return Results.Ok(new { ok = true, ruleKey = cleanKey, removed });
    }

    private static async Task<IResult> ConsolidateDuplicateLedgersAsync(
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        IGlobalSharedMemoryStore globalShared,
        IClockProvider clock,
        CancellationToken ct)
    {
        double now = clock.CurrentWallUnixSeconds;
        var allSessions = sessions.ListSessions();
        var byRuleSignature = new Dictionary<(string Kind, string Scope, string Content), List<(Guid SessionId, uint HeadNodeId, ProspectiveLedgerRow Row)>>();

        foreach (SessionSummaryDto s in allSessions)
        {
            if (s.HeadNodeId == 0) continue;
            var rows = cowStore.GetVisible<ProspectiveLedgerRow>(s.HeadNodeId)
                .Where(r => r.EntryKind is CompanionLedgerService.KindTaboo or CompanionLedgerService.KindAirLesson
                            && r.Approval == ApprovalStatus.Approved);
            foreach (ProspectiveLedgerRow r in rows)
            {
                string kind = r.EntryKind.Trim().ToLowerInvariant();
                string scope = kind == CompanionLedgerService.KindTaboo ? "both" : r.Scope.Trim().ToLowerInvariant();
                string content = r.Content.Trim();
                var sig = (kind, scope, content);
                if (!byRuleSignature.TryGetValue(sig, out var list))
                {
                    list = [];
                    byRuleSignature[sig] = list;
                }
                list.Add((s.SessionId, s.HeadNodeId, r));
            }
        }

        int promotedRules = 0;
        int retiredSessionCopies = 0;
        foreach (var (sig, copies) in byRuleSignature)
        {
            int distinctSessions = copies.Select(c => c.SessionId).Distinct().Count();
            if (distinctSessions < 2 && copies.Count < 2)
            {
                continue;
            }

            await globalShared.UpsertGlobalRuleAsync(
                entryKind: sig.Kind,
                scope: sig.Scope,
                content: sig.Content,
                approval: ApprovalStatus.Approved,
                nowTs: now,
                reason: $"consolidated_from_{distinctSessions}_sessions",
                ct: ct).ConfigureAwait(false);
            promotedRules++;

            foreach (var copy in copies)
            {
                await cowStore.RetireAsync(copy.Row.LogicalKey, copy.HeadNodeId, ct).ConfigureAwait(false);
                retiredSessionCopies++;
            }
        }

        return Results.Ok(new
        {
            ok = true,
            promotedGlobalRules = promotedRules,
            retiredSessionCopies,
            totalGlobalRulesNow = globalShared.ListGlobalRules(onlyApproved: true).Count
        });
    }

    private static async Task<IResult> UpsertWhitelistedFactAsync(
        AdminWhitelistFactRequest request,
        WorkbenchSessionService sessions,
        ICowRecordStore cowStore,
        IGlobalSharedMemoryStore globalShared,
        HybridRetrievalPipeline retrieval,
        IClockProvider clock,
        CancellationToken ct)
    {
        string cleanKey = (request.LogicalKey ?? string.Empty).Trim();
        if (cleanKey.Length == 0)
        {
            return Results.BadRequest(new { error = "missing_logical_key", message = "logicalKey is required." });
        }

        string factText = (request.FactText ?? string.Empty).Trim();
        string charId = (request.CharacterId ?? "chihiro").Trim();
        ImmutableArray<string> entities = request.Entities is { Length: > 0 }
            ? [.. request.Entities]
            : ImmutableArray<string>.Empty;

        if (factText.Length == 0 && request.SourceSessionId != Guid.Empty && sessions.HasSession(request.SourceSessionId))
        {
            SessionStateResponse sess = sessions.GetSessionState(request.SourceSessionId);
            LifecycleFactRow? fact = cowStore.GetVisible<LifecycleFactRow>(sess.HeadNodeId)
                .FirstOrDefault(f => string.Equals(f.LogicalKey, cleanKey, StringComparison.Ordinal));
            if (fact is not null)
            {
                factText = fact.FactText;
                charId = fact.OwnerPov;
                entities = fact.Entities;
            }
        }

        if (factText.Length == 0)
        {
            return Results.NotFound(new { error = "fact_not_found", message = $"Fact '{cleanKey}' not found." });
        }

        var entry = await globalShared.UpsertWhitelistedFactAsync(
            logicalKey: cleanKey,
            sourceSessionId: request.SourceSessionId,
            characterId: charId,
            factText: factText,
            entities: entities,
            enabled: request.Enabled,
            nowTs: clock.CurrentWallUnixSeconds,
            ct: ct).ConfigureAwait(false);

        retrieval.InvalidateCache();
        return Results.Ok(new { ok = true, item = entry });
    }

    private static async Task<IResult> RemoveWhitelistedFactAsync(
        string logicalKey,
        IGlobalSharedMemoryStore globalShared,
        HybridRetrievalPipeline retrieval,
        CancellationToken ct)
    {
        string cleanKey = Uri.UnescapeDataString(logicalKey).Trim();
        bool removed = await globalShared.RemoveWhitelistedFactAsync(cleanKey, ct).ConfigureAwait(false);
        retrieval.InvalidateCache();
        return Results.Ok(new { ok = true, logicalKey = cleanKey, removed });
    }

    private static ApprovalStatus? ParseScriptDecision(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "approve" or "approved" or "promote" => ApprovalStatus.Approved,
        "reject" or "rejected" => ApprovalStatus.Rejected,
        "revoke" or "revoked" => ApprovalStatus.Revoked,
        _ => null
    };

    private static async Task<IfThenScriptRow> ApplyScriptDecisionAsync(
        ICowRecordStore cowStore,
        uint headNodeId,
        IfThenScriptRow match,
        ApprovalStatus targetApproval,
        CancellationToken ct)
    {
        await cowStore.RetireAsync(match.LogicalKey, headNodeId, ct).ConfigureAwait(false);
        ScriptLifecycle nextLifecycle = targetApproval switch
        {
            ApprovalStatus.Approved => ScriptLifecycle.Promoted,
            ApprovalStatus.Rejected => ScriptLifecycle.Rejected,
            ApprovalStatus.Revoked => ScriptLifecycle.Decayed,
            _ => match.Lifecycle
        };

        var updated = match with
        {
            RowId = 0,
            BornNodeId = headNodeId,
            RetiredAtNodeId = targetApproval is ApprovalStatus.Rejected or ApprovalStatus.Revoked ? headNodeId : null,
            Lifecycle = nextLifecycle,
            Approval = targetApproval,
            ProvenanceNodeIds = match.ProvenanceNodeIds.Contains(headNodeId)
                ? match.ProvenanceNodeIds
                : match.ProvenanceNodeIds.Add(headNodeId)
        };
        uint id = await cowStore.AppendAsync(updated, ct).ConfigureAwait(false);
        return updated with { RowId = id };
    }

    private static IResult GetLifeStatus(
        string characterId,
        CompanionDriver companion,
        IClockProvider clock)
    {
        CompanionLifeEngine? life = companion.LifeEngine;
        if (life is null)
        {
            return Results.NotFound(new { error = "life_engine_disabled", message = "CompanionLifeEngine is not registered." });
        }

        string cid = string.IsNullOrWhiteSpace(characterId) ? "chihiro" : characterId.Trim();
        double now = clock.CurrentWallUnixSeconds;
        var eval = life.EvaluateAt(cid, now);
        var catalog = life.ResolveCatalog(cid);
        string privateCue = life.RenderTailCue(cid, ChannelScope.Private, null, now);
        string groupAskedCue = life.RenderTailCue(cid, ChannelScope.SocialGroup, "你在哪，在做什么呀", now);

        CompanionHomeostasisEngine eng = companion.HomeostasisEngine;
        PhysiologyFlags flags = eng.ExternalFlags(now);

        return Results.Ok(new
        {
            characterId = cid,
            enabled = life.Enabled,
            privateInjectionEnabled = life.PrivateInjectionEnabled,
            groupOnlyWhenAsked = life.GroupOnlyWhenAsked,
            beijingClock = CloudGroupAirPlanner.FormatBeijingClock(now),
            snapshot = eval.Snapshot,
            isSleeping = eval.IsSleeping,
            isQuiet = eval.IsQuiet,
            renderedPrivateTailCue = privateCue,
            renderedGroupAskedTailCue = groupAskedCue,
            catalogSummary = new
            {
                placesCount = catalog.Places.Length,
                routesCount = catalog.Routes.Length,
                booksCount = catalog.Books.Length
            },
            places = catalog.Places,
            routes = catalog.Routes,
            physiology = new
            {
                glucose = flags.Glucose,
                lowGlucose = flags.LowGlucose,
                lowGlucoseThreshold = eng.LowGlucoseThreshold,
                lowGlucoseTodayCount = eng.LowGlucoseTriggerCountToday,
                maxDailyLowGlucoseTriggers = eng.MaxDailyLowGlucoseTriggers,
                caffeineMg = Math.Round(flags.CaffeineMg, 1),
                circShiftHours = Math.Round(flags.CircShiftHours, 2),
                morningGroggy = flags.MorningGroggy,
                bodyFresh = flags.BodyFresh,
                maiWeaveFresh = flags.MaiWeaveFresh
            }
        });
    }

    private static async Task<IResult> OverrideLifeStatusAsync(
        string characterId,
        AdminLifeOverrideRequest request,
        CompanionDriver companion,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompanionLifeEngine? life = companion.LifeEngine;
        if (life is null)
        {
            return Results.NotFound(new { error = "life_engine_disabled", message = "CompanionLifeEngine is not registered." });
        }

        string cid = string.IsNullOrWhiteSpace(characterId) ? "chihiro" : characterId.Trim();
        double now = clock.CurrentWallUnixSeconds;

        var updated = await life.ApplyManualOverrideAsync(
            cid,
            new LifeManualOverrideRequest(
                PlaceId: request.PlaceId,
                WalkViaRoute: request.WalkViaRoute,
                ActivityKind: request.ActivityKind,
                ActivityText: request.ActivityText,
                BookId: request.BookId,
                BookChapter: request.BookChapter,
                BookStatus: request.BookStatus,
                DurationMinutes: request.DurationMinutes,
                ClearOverride: request.ClearOverride),
            now,
            ct).ConfigureAwait(false);

        if (request.TriggerMeal)
        {
            companion.ApplyHomeostasisSettings(e => e.RecordMealOrSnack(now));
        }
        if (request.AddTeaCaffeineMg is double caf && caf > 0.0)
        {
            companion.ApplyHomeostasisSettings(e => e.RecordCaffeineIntake(caf, now));
        }
        await companion.PersistPhysiologyAsync(companion.HomeostasisEngine, now, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            ok = true,
            characterId = cid,
            snapshot = updated,
            renderedPrivateTailCue = life.RenderTailCue(cid, ChannelScope.Private, null, now)
        });
    }

    private static async Task<IResult> ImportDefaultLifeToCepackAsync(
        string characterId,
        CepackStore cepackStore,
        IClockProvider clock,
        CancellationToken ct)
    {
        CompiledCepack? pkg = cepackStore.GetPackage(characterId);
        if (pkg is null)
        {
            return Results.NotFound(new { error = "character_not_found", message = $"Character '{characterId}' not found." });
        }

        CepackLifeCatalog lifeCatalog = BuiltInLifeCatalog.CreateDefaultCatalog();
        CompiledCepack updated = pkg with
        {
            DriverCatalog = pkg.DriverCatalog with { LifeCatalog = lifeCatalog }
        };

        await cepackStore.PersistPackageAsync(updated, $"{characterId}_edited.cepack", clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            ok = true,
            characterId,
            placesCount = lifeCatalog.Places.Length,
            routesCount = lifeCatalog.Routes.Length,
            booksCount = lifeCatalog.Books.Length
        });
    }

    private static IResult GetAuditLogs(int? limit, OneBotGatewayService oneBot) =>
        Results.Ok(new { items = oneBot.GetRecentAuditLogs(limit ?? 50) });

    private static IResult GetSpeakers(string? groupId, string? q, int? limit, OneBotGatewayService oneBot) =>
        Results.Ok(new
        {
            totalDistinctSpeakers = oneBot.GetSpeakerDirectoryCount(),
            items = oneBot.QuerySpeakerDirectory(groupId, q, limit ?? 100)
        });

    private static async Task<IResult> RunAirCheckDryRunAsync(
        AdminAirCheckRequest request,
        OneBotGatewayService oneBot,
        CancellationToken ct)
    {
        GroupAirDryRunResult res = await oneBot.DryRunGroupAirCheckAsync(
            request.ChannelKey,
            request.SpeakerName,
            request.Text,
            request.ExplicitAtBot,
            request.MentionsOther,
            request.QuotesOther,
            ct).ConfigureAwait(false);
        return Results.Ok(res);
    }

    private static async Task<IResult> TriggerSleepReviewAsync(
        OneBotGatewayService oneBot,
        CancellationToken ct)
    {
        DailyReviewSummary summary = await oneBot.RunDailySleepReviewAsync(ct).ConfigureAwait(false);
        return Results.Ok(summary);
    }

    private static string NormalizeLoreScope(string? raw)
    {
        string s = (raw ?? "both").Trim().ToLowerInvariant();
        return s is "private" or "group" or "both" ? s : "both";
    }
}
