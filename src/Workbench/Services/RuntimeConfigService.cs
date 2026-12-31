using System.Text.Json;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.Workbench.Security;

namespace CognitiveRp.Workbench.Services;

public sealed record ModelRuntimeConfig(
    string GatewayKind,
    string ActorModel,
    string PreCortexModel,
    string PlannerModel,
    bool DisableThinking,
    int DefaultMaxTokens,
    float DefaultTemperature,
    bool EnableCloudPlanner,
    int PlannerMaxWindowSize,
    bool EnableVision,
    double RecentImageWindowSeconds,
    bool ApiKeyConfigured,
    float PlannerTemperature = 0.42f,
    int CompanionHistoryWindow = 120,
    int CompanionMaxRetainedEpochs = 10);

public sealed record OneBotRuntimeConfig(
    string BotQqId,
    string OwnerQqId,
    string DefaultCharacterId,
    string[] BotAliases,
    string[] AllowedGroupIds,
    string[] AllowedPrivateUserIds,
    string[] IgnoredUserIds,
    bool ShadowReadOnlyMode,
    int DebounceWindowMs,
    int MaxOutboundBubbles,
    bool StripOutboundBrackets,
    double GroupBurstWindowSeconds,
    int GroupBurstMaxReplies,
    double GroupUnmentionedCooldownSeconds,
    int GroupUnmentionedMinUnread,
    double GroupFollowUpWindowSeconds,
    double GroupAirSpeakThreshold,
    int DailySleepReviewHour,
    string[]? IgnoredBotQqIds = null,
    bool? EnablePokeReaction = null,
    int? NightlySleepTokenBudget = null);

public sealed record CompanionRuntimeConfig(
    bool UseAutonomousCircadian,
    bool BodyFusionEnabled,
    bool LifestyleFusionEnabled,
    bool EnableAbsencePrompt,
    int SleepStartHour,
    int SleepEndHour,
    double AbsenceThresholdHours,
    double RepeatWindowSeconds,
    double MaxSingleDelta,
    double SnapshotTtlSeconds,
    bool? LifeEngineEnabled = null,
    bool? LifePrivateInjectionEnabled = null,
    bool? LifeGroupOnlyWhenAsked = null,
    double? LowGlucoseThreshold = null,
    int? MaxDailyLowGlucoseTriggers = null);

public sealed record ProactiveRuntimeConfig(
    bool Enabled,
    int AwakeStartHour,
    int AwakeEndHour,
    double MinSilenceHours,
    double CooldownHours,
    int DailyLimit,
    double LingeringThreshold,
    double AbsenceProactiveHours,
    double PromiseCooldownHours,
    double PromiseMinAgeHours,
    double UtilityThreshold,
    double IntentTtlSeconds,
    bool EnableLifeSliceFallback);

public sealed record MemoryRuntimeConfig(
    int ExtractBatchSize,
    float DedupSimilarityThreshold,
    int MaxTaboosInPrompt,
    int MaxGroupAirLessons,
    int MaxPrivateAirLessons,
    bool? TimelineHotWindowEnabled = null,
    int? TimelineHotWindowMaxNodes = null,
    double? TimelineHotWindowMinHours = null,
    bool? UseModel2VecEmbeddings = null);

public sealed record EngineRuntimeConfig(
    ModelRuntimeConfig Model,
    OneBotRuntimeConfig OneBot,
    CompanionRuntimeConfig Companion,
    ProactiveRuntimeConfig Proactive,
    MemoryRuntimeConfig Memory,
    double UpdatedWallTs = 0.0);

/// <summary>
/// Single source of truth for editable engine & migrated-plugin configuration:
/// persists changes to SQLite runtime_config and hot-applies them cleanly to live services
/// without restarting the process or storing raw API secrets.
/// </summary>
public sealed class RuntimeConfigService
{
    private const string PrimaryConfigKey = "engine_runtime_v1";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly SqliteSingleWriterActor _db;
    private readonly IClockProvider _clock;
    private readonly WorkbenchOptions _workbenchOptions;
    private readonly OneBotOptions _oneBotOptions;
    private readonly CompanionDriver _companionDriver;
    private readonly UsageMeteringModelGateway _meteringGateway;
    private readonly CloudGroupAirPlanner? _cloudPlanner;
    private readonly TimelineDagStore? _dagStore;
    private readonly CognitiveRp.Kernel.Memory.StaticTextEmbedder? _staticEmbedder;
    private readonly CognitiveRp.Kernel.Retrieval.HybridRetrievalPipeline? _retrievalPipeline;
    private readonly object _sync = new();

    private EngineRuntimeConfig _current;

    public RuntimeConfigService(
        SqliteSingleWriterActor db,
        IClockProvider clock,
        WorkbenchOptions workbenchOptions,
        OneBotOptions oneBotOptions,
        CompanionDriver companionDriver,
        UsageMeteringModelGateway meteringGateway,
        IGroupAirPlanner? groupPlanner = null,
        TimelineDagStore? dagStore = null,
        CognitiveRp.Kernel.Abstractions.Memory.IStaticTextEmbedder? embedder = null,
        CognitiveRp.Kernel.Retrieval.HybridRetrievalPipeline? retrievalPipeline = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _workbenchOptions = workbenchOptions ?? throw new ArgumentNullException(nameof(workbenchOptions));
        _oneBotOptions = oneBotOptions ?? throw new ArgumentNullException(nameof(oneBotOptions));
        _companionDriver = companionDriver ?? throw new ArgumentNullException(nameof(companionDriver));
        _meteringGateway = meteringGateway ?? throw new ArgumentNullException(nameof(meteringGateway));
        _cloudPlanner = groupPlanner as CloudGroupAirPlanner;
        _dagStore = dagStore;
        _staticEmbedder = embedder as CognitiveRp.Kernel.Memory.StaticTextEmbedder;
        _retrievalPipeline = retrievalPipeline;

        _current = CaptureFromLiveServices();
    }

    public EngineRuntimeConfig Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    public async Task InitializeAndLoadAsync(CancellationToken ct = default)
    {
        await _db.EnsureSchemaAsync(ct).ConfigureAwait(false);
        string? rawJson = null;
        using (var conn = _db.OpenReadOnlyConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM runtime_config WHERE config_key = @k;";
            cmd.Parameters.AddWithValue("@k", PrimaryConfigKey);
            rawJson = cmd.ExecuteScalar() as string;
        }

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            lock (_sync)
            {
                _current = CaptureFromLiveServices();
            }
            return;
        }

        try
        {
            EngineRuntimeConfig? saved = JsonSerializer.Deserialize<EngineRuntimeConfig>(rawJson, JsonOpts);
            if (saved is not null)
            {
                ApplyToLiveServices(saved);
            }
        }
        catch
        {
            // Keep startup defaults if saved JSON is corrupted
        }
    }

    public async Task<EngineRuntimeConfig> UpdateAsync(EngineRuntimeConfig incoming, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        EngineRuntimeConfig sanitized = SanitizeAndMerge(incoming);
        ApplyToLiveServices(sanitized);

        double now = _clock.CurrentWallUnixSeconds;
        EngineRuntimeConfig persisted = sanitized with { UpdatedWallTs = now };
        string json = JsonSerializer.Serialize(persisted, JsonOpts);

        await _db.ExecuteWriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO runtime_config (config_key, payload_json, updated_ts)
                VALUES (@k, @json, @ts)
                ON CONFLICT(config_key) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    updated_ts = excluded.updated_ts;
                """;
            cmd.Parameters.AddWithValue("@k", PrimaryConfigKey);
            cmd.Parameters.AddWithValue("@json", json);
            cmd.Parameters.AddWithValue("@ts", now);
            cmd.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);

        lock (_sync)
        {
            _current = persisted;
            return _current;
        }
    }

    public async Task<EngineRuntimeConfig> ResetToStartupDefaultsAsync(CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM runtime_config WHERE config_key = @k;";
            cmd.Parameters.AddWithValue("@k", PrimaryConfigKey);
            cmd.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);

        var defaults = BuildStartupDefaults();
        ApplyToLiveServices(defaults);
        lock (_sync)
        {
            _current = defaults;
            return _current;
        }
    }

    private EngineRuntimeConfig CaptureFromLiveServices()
    {
        var eng = _companionDriver.HomeostasisEngine;
        var pro = _companionDriver.ProactiveScheduler.DefaultOptions;
        var air = _companionDriver.AirReadingGate;
        bool hasApiKey = !string.IsNullOrWhiteSpace(_workbenchOptions.GatewayApiKey) ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY"));
        bool disableThinking = _meteringGateway.InnerGateway is DeepSeekPrefixAdapter ds
            ? ds.CurrentOptions.DisableThinking
            : (_workbenchOptions.EnableThinking != true);
        int plannerWin = _cloudPlanner?.GetStats().MaxWindowSize ?? Math.Clamp(_workbenchOptions.PlannerMaxWindowSize, 4, 48);
        float plannerTemp = _cloudPlanner?.GetStats().Temperature ?? _workbenchOptions.PlannerTemperature;
        string plannerModel = _cloudPlanner?.GetStats().PlannerModel ?? _meteringGateway.PreCortexModel;
        int historyWin = _current?.Model.CompanionHistoryWindow ?? Math.Clamp(_workbenchOptions.CompanionHistoryWindow, 32, 256);
        int maxEpochs = _current?.Model.CompanionMaxRetainedEpochs ?? Math.Clamp(_workbenchOptions.CompanionMaxRetainedEpochs, 0, 32);

        return new EngineRuntimeConfig(
            Model: new ModelRuntimeConfig(
                GatewayKind: _meteringGateway.GatewayKind,
                ActorModel: _meteringGateway.ActorModel,
                PreCortexModel: _meteringGateway.PreCortexModel,
                PlannerModel: plannerModel,
                DisableThinking: disableThinking,
                DefaultMaxTokens: _oneBotOptions.DefaultMaxTokens,
                DefaultTemperature: _oneBotOptions.DefaultTemperature,
                EnableCloudPlanner: _oneBotOptions.EnableCloudPlanner,
                PlannerMaxWindowSize: plannerWin,
                EnableVision: _oneBotOptions.EnableVision,
                RecentImageWindowSeconds: _oneBotOptions.RecentImageWindowSeconds,
                ApiKeyConfigured: hasApiKey,
                PlannerTemperature: plannerTemp,
                CompanionHistoryWindow: historyWin,
                CompanionMaxRetainedEpochs: maxEpochs),
            OneBot: new OneBotRuntimeConfig(
                BotQqId: _oneBotOptions.BotQqId,
                OwnerQqId: _oneBotOptions.OwnerQqId,
                DefaultCharacterId: _oneBotOptions.DefaultCharacterId,
                BotAliases: [.. _oneBotOptions.BotAliases],
                AllowedGroupIds: [.. _oneBotOptions.AllowedGroupIds],
                AllowedPrivateUserIds: [.. _oneBotOptions.AllowedPrivateUserIds],
                IgnoredUserIds: [.. _oneBotOptions.IgnoredUserIds],
                ShadowReadOnlyMode: _oneBotOptions.ShadowReadOnlyMode,
                DebounceWindowMs: _oneBotOptions.DebounceWindowMs,
                MaxOutboundBubbles: _oneBotOptions.MaxOutboundBubbles,
                StripOutboundBrackets: _oneBotOptions.StripOutboundBrackets,
                GroupBurstWindowSeconds: _oneBotOptions.GroupBurstWindowSeconds,
                GroupBurstMaxReplies: _oneBotOptions.GroupBurstMaxReplies,
                GroupUnmentionedCooldownSeconds: _oneBotOptions.GroupUnmentionedCooldownSeconds,
                GroupUnmentionedMinUnread: _oneBotOptions.GroupUnmentionedMinUnread,
                GroupFollowUpWindowSeconds: _oneBotOptions.GroupFollowUpWindowSeconds,
                GroupAirSpeakThreshold: air.SpeakThreshold,
                DailySleepReviewHour: _oneBotOptions.DailySleepReviewHour,
                IgnoredBotQqIds: [.. _oneBotOptions.IgnoredBotQqIds],
                EnablePokeReaction: _oneBotOptions.EnablePokeReaction,
                NightlySleepTokenBudget: _oneBotOptions.NightlySleepTokenBudget),
            Companion: new CompanionRuntimeConfig(
                UseAutonomousCircadian: eng.UseAutonomousCircadianFallback,
                BodyFusionEnabled: eng.BodyFusionEnabled,
                LifestyleFusionEnabled: eng.LifestyleFusionEnabled,
                EnableAbsencePrompt: eng.EnableAbsencePrompt,
                SleepStartHour: eng.SleepStartHour,
                SleepEndHour: eng.SleepEndHour,
                AbsenceThresholdHours: eng.AbsenceThresholdHours,
                RepeatWindowSeconds: eng.RepeatWindowSeconds,
                MaxSingleDelta: eng.MaxSingleDelta,
                SnapshotTtlSeconds: eng.SnapshotTtlSeconds,
                LifeEngineEnabled: _companionDriver.LifeEngine?.Enabled ?? true,
                LifePrivateInjectionEnabled: _companionDriver.LifeEngine?.PrivateInjectionEnabled ?? true,
                LifeGroupOnlyWhenAsked: _companionDriver.LifeEngine?.GroupOnlyWhenAsked ?? true,
                LowGlucoseThreshold: eng.LowGlucoseThreshold,
                MaxDailyLowGlucoseTriggers: eng.MaxDailyLowGlucoseTriggers),
            Proactive: new ProactiveRuntimeConfig(
                Enabled: pro.Enabled,
                AwakeStartHour: pro.AwakeStartHour,
                AwakeEndHour: pro.AwakeEndHour,
                MinSilenceHours: pro.MinSilenceHours,
                CooldownHours: pro.CooldownHours,
                DailyLimit: pro.DailyLimit,
                LingeringThreshold: pro.LingeringThreshold,
                AbsenceProactiveHours: pro.AbsenceProactiveHours,
                PromiseCooldownHours: pro.PromiseCooldownHours,
                PromiseMinAgeHours: pro.PromiseMinAgeHours,
                UtilityThreshold: pro.UtilityThreshold,
                IntentTtlSeconds: pro.IntentTtlSeconds,
                EnableLifeSliceFallback: pro.EnableLifeSliceFallback),
            Memory: new MemoryRuntimeConfig(
                ExtractBatchSize: _current?.Memory.ExtractBatchSize ?? 5,
                DedupSimilarityThreshold: _current?.Memory.DedupSimilarityThreshold ?? 0.88f,
                MaxTaboosInPrompt: _companionDriver.LedgerService.MaxTaboosInPrompt,
                MaxGroupAirLessons: _companionDriver.LedgerService.MaxGroupAirLessons,
                MaxPrivateAirLessons: _companionDriver.LedgerService.MaxPrivateAirLessons,
                TimelineHotWindowEnabled: _dagStore?.HotWindowOptions.Enabled ?? _workbenchOptions.TimelineHotWindowEnabled,
                TimelineHotWindowMaxNodes: _dagStore?.HotWindowOptions.MaxHotNodesPerSession ?? _workbenchOptions.TimelineHotWindowMaxNodes,
                TimelineHotWindowMinHours: _dagStore?.HotWindowOptions.MinHotWindowHours ?? _workbenchOptions.TimelineHotWindowMinHours,
                UseModel2VecEmbeddings: _staticEmbedder?.UseModel2Vec ?? _workbenchOptions.UseModel2VecEmbeddings),
            UpdatedWallTs: _clock.CurrentWallUnixSeconds);
    }

    private EngineRuntimeConfig BuildStartupDefaults()
    {
        bool hasApiKey = !string.IsNullOrWhiteSpace(_workbenchOptions.GatewayApiKey) ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY"));
        string actor = string.Equals(_workbenchOptions.GatewayKind, "deepseek", StringComparison.OrdinalIgnoreCase)
            ? (string.IsNullOrWhiteSpace(_workbenchOptions.ActorModel) || _workbenchOptions.ActorModel == "qwen3-4b-rpg-roleplay-v2"
                ? "deepseek-v4-flash"
                : _workbenchOptions.ActorModel)
            : _workbenchOptions.ActorModel;
        string preCortex = string.IsNullOrWhiteSpace(_workbenchOptions.PreCortexModel) ? actor : _workbenchOptions.PreCortexModel;

        return new EngineRuntimeConfig(
            Model: new ModelRuntimeConfig(
                GatewayKind: _workbenchOptions.GatewayKind,
                ActorModel: actor,
                PreCortexModel: preCortex,
                PlannerModel: preCortex,
                DisableThinking: _workbenchOptions.EnableThinking != true,
                DefaultMaxTokens: 320,
                DefaultTemperature: 0.8f,
                EnableCloudPlanner: true,
                PlannerMaxWindowSize: Math.Clamp(_workbenchOptions.PlannerMaxWindowSize, 4, 48),
                EnableVision: true,
                RecentImageWindowSeconds: 120.0,
                ApiKeyConfigured: hasApiKey,
                PlannerTemperature: Math.Clamp(_workbenchOptions.PlannerTemperature, 0.0f, 1.2f),
                CompanionHistoryWindow: Math.Clamp(_workbenchOptions.CompanionHistoryWindow, 32, 256),
                CompanionMaxRetainedEpochs: Math.Clamp(_workbenchOptions.CompanionMaxRetainedEpochs, 0, 32)),
            OneBot: new OneBotRuntimeConfig(
                BotQqId: _workbenchOptions.BotQqId,
                OwnerQqId: _workbenchOptions.OwnerQqId,
                DefaultCharacterId: _workbenchOptions.DefaultOneBotCharacterId,
                BotAliases: [.. _workbenchOptions.BotAliases],
                AllowedGroupIds: [.. _workbenchOptions.OneBotAllowedGroups],
                AllowedPrivateUserIds: [.. _workbenchOptions.OneBotAllowedPrivateUsers],
                IgnoredUserIds: [.. _workbenchOptions.OneBotIgnoredUsers],
                ShadowReadOnlyMode: _workbenchOptions.OneBotShadowReadOnly,
                DebounceWindowMs: _workbenchOptions.OneBotDebounceMs,
                MaxOutboundBubbles: _workbenchOptions.OneBotMaxOutboundBubbles,
                StripOutboundBrackets: _workbenchOptions.StripOutboundBrackets,
                GroupBurstWindowSeconds: 60.0,
                GroupBurstMaxReplies: 2,
                GroupUnmentionedCooldownSeconds: _workbenchOptions.GroupUnmentionedCooldownSeconds,
                GroupUnmentionedMinUnread: _workbenchOptions.GroupUnmentionedMinUnread,
                GroupFollowUpWindowSeconds: _workbenchOptions.GroupFollowUpWindowSeconds,
                GroupAirSpeakThreshold: GroupAirReadingGate.DefaultSpeakThreshold,
                DailySleepReviewHour: _workbenchOptions.DailySleepReviewHour,
                IgnoredBotQqIds: [.. _workbenchOptions.OneBotIgnoredBots],
                EnablePokeReaction: _workbenchOptions.OneBotEnablePokeReaction,
                NightlySleepTokenBudget: _workbenchOptions.NightlySleepTokenBudget),
            Companion: new CompanionRuntimeConfig(
                UseAutonomousCircadian: _workbenchOptions.UseAutonomousCircadian,
                BodyFusionEnabled: true,
                LifestyleFusionEnabled: true,
                EnableAbsencePrompt: true,
                SleepStartHour: 23,
                SleepEndHour: 7,
                AbsenceThresholdHours: 18.0,
                RepeatWindowSeconds: 7200.0,
                MaxSingleDelta: 15.0,
                SnapshotTtlSeconds: BorbelyPhysiologyModel.DefaultSnapshotTtlSeconds,
                LifeEngineEnabled: true,
                LifePrivateInjectionEnabled: true,
                LifeGroupOnlyWhenAsked: true,
                LowGlucoseThreshold: 3.85,
                MaxDailyLowGlucoseTriggers: 2),
            Proactive: new ProactiveRuntimeConfig(
                Enabled: true,
                AwakeStartHour: 8,
                AwakeEndHour: 22,
                MinSilenceHours: 4.0,
                CooldownHours: 8.0,
                DailyLimit: 1,
                LingeringThreshold: 42.0,
                AbsenceProactiveHours: 24.0,
                PromiseCooldownHours: 24.0,
                PromiseMinAgeHours: 12.0,
                UtilityThreshold: 0.50,
                IntentTtlSeconds: 3600.0,
                EnableLifeSliceFallback: true),
            Memory: new MemoryRuntimeConfig(
                ExtractBatchSize: _current?.Memory.ExtractBatchSize ?? 5,
                DedupSimilarityThreshold: _current?.Memory.DedupSimilarityThreshold ?? 0.88f,
                MaxTaboosInPrompt: _companionDriver.LedgerService.MaxTaboosInPrompt,
                MaxGroupAirLessons: _companionDriver.LedgerService.MaxGroupAirLessons,
                MaxPrivateAirLessons: _companionDriver.LedgerService.MaxPrivateAirLessons,
                TimelineHotWindowEnabled: _dagStore?.HotWindowOptions.Enabled ?? _workbenchOptions.TimelineHotWindowEnabled,
                TimelineHotWindowMaxNodes: _dagStore?.HotWindowOptions.MaxHotNodesPerSession ?? _workbenchOptions.TimelineHotWindowMaxNodes,
                TimelineHotWindowMinHours: _dagStore?.HotWindowOptions.MinHotWindowHours ?? _workbenchOptions.TimelineHotWindowMinHours,
                UseModel2VecEmbeddings: _staticEmbedder?.UseModel2Vec ?? _workbenchOptions.UseModel2VecEmbeddings),
            UpdatedWallTs: _clock.CurrentWallUnixSeconds);
    }

    private EngineRuntimeConfig SanitizeAndMerge(EngineRuntimeConfig incoming)
    {
        EngineRuntimeConfig cur = Current;
        ModelRuntimeConfig m = incoming.Model ?? cur.Model;
        OneBotRuntimeConfig ob = incoming.OneBot ?? cur.OneBot;
        CompanionRuntimeConfig comp = incoming.Companion ?? cur.Companion;
        ProactiveRuntimeConfig pro = incoming.Proactive ?? cur.Proactive;
        MemoryRuntimeConfig mem = incoming.Memory ?? cur.Memory;

        bool hasApiKey = !string.IsNullOrWhiteSpace(_workbenchOptions.GatewayApiKey) ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY"));

        string actorModel = string.IsNullOrWhiteSpace(m.ActorModel) ? cur.Model.ActorModel : m.ActorModel.Trim();
        string preCortexModel = string.IsNullOrWhiteSpace(m.PreCortexModel) ? actorModel : m.PreCortexModel.Trim();
        string plannerModel = string.IsNullOrWhiteSpace(m.PlannerModel) ? preCortexModel : m.PlannerModel.Trim();

        return new EngineRuntimeConfig(
            Model: new ModelRuntimeConfig(
                GatewayKind: _meteringGateway.GatewayKind,
                ActorModel: actorModel,
                PreCortexModel: preCortexModel,
                PlannerModel: plannerModel,
                DisableThinking: m.DisableThinking,
                DefaultMaxTokens: Math.Clamp(m.DefaultMaxTokens, 64, 2048),
                DefaultTemperature: Math.Clamp(m.DefaultTemperature, 0f, 1.5f),
                EnableCloudPlanner: m.EnableCloudPlanner,
                PlannerMaxWindowSize: Math.Clamp(m.PlannerMaxWindowSize, 4, 48),
                EnableVision: m.EnableVision,
                RecentImageWindowSeconds: Math.Clamp(m.RecentImageWindowSeconds, 10.0, 600.0),
                ApiKeyConfigured: hasApiKey,
                PlannerTemperature: float.IsNaN(m.PlannerTemperature) || float.IsInfinity(m.PlannerTemperature)
                    ? cur.Model.PlannerTemperature
                    : Math.Clamp(m.PlannerTemperature, 0.0f, 1.2f),
                CompanionHistoryWindow: Math.Clamp(m.CompanionHistoryWindow, 32, 256),
                CompanionMaxRetainedEpochs: Math.Clamp(m.CompanionMaxRetainedEpochs, 0, 32)),
            OneBot: new OneBotRuntimeConfig(
                BotQqId: string.IsNullOrWhiteSpace(ob.BotQqId) ? cur.OneBot.BotQqId : ob.BotQqId.Trim(),
                OwnerQqId: string.IsNullOrWhiteSpace(ob.OwnerQqId) ? cur.OneBot.OwnerQqId : ob.OwnerQqId.Trim(),
                DefaultCharacterId: string.IsNullOrWhiteSpace(ob.DefaultCharacterId) ? cur.OneBot.DefaultCharacterId : ob.DefaultCharacterId.Trim(),
                BotAliases: CleanTokenArray(ob.BotAliases, cur.OneBot.BotAliases),
                AllowedGroupIds: CleanTokenArray(ob.AllowedGroupIds, []),
                AllowedPrivateUserIds: CleanTokenArray(ob.AllowedPrivateUserIds, []),
                IgnoredUserIds: CleanTokenArray(ob.IgnoredUserIds, []),
                ShadowReadOnlyMode: ob.ShadowReadOnlyMode,
                DebounceWindowMs: Math.Clamp(ob.DebounceWindowMs, 0, 5000),
                MaxOutboundBubbles: Math.Clamp(ob.MaxOutboundBubbles, 1, 4),
                StripOutboundBrackets: ob.StripOutboundBrackets,
                GroupBurstWindowSeconds: Math.Clamp(ob.GroupBurstWindowSeconds, 5.0, 600.0),
                GroupBurstMaxReplies: Math.Clamp(ob.GroupBurstMaxReplies, 1, 10),
                GroupUnmentionedCooldownSeconds: Math.Clamp(ob.GroupUnmentionedCooldownSeconds, 0.0, 3600.0),
                GroupUnmentionedMinUnread: Math.Clamp(ob.GroupUnmentionedMinUnread, 1, 50),
                GroupFollowUpWindowSeconds: Math.Clamp(ob.GroupFollowUpWindowSeconds, 0.0, 600.0),
                GroupAirSpeakThreshold: Math.Clamp(ob.GroupAirSpeakThreshold, 0.05, 0.99),
                DailySleepReviewHour: ((ob.DailySleepReviewHour % 24) + 24) % 24,
                IgnoredBotQqIds: CleanTokenArray(ob.IgnoredBotQqIds ?? [], []),
                EnablePokeReaction: ob.EnablePokeReaction ?? cur.OneBot.EnablePokeReaction ?? true,
                NightlySleepTokenBudget: Math.Clamp(ob.NightlySleepTokenBudget ?? cur.OneBot.NightlySleepTokenBudget ?? 30_000, 1_000, 100_000)),
            Companion: new CompanionRuntimeConfig(
                UseAutonomousCircadian: comp.UseAutonomousCircadian,
                BodyFusionEnabled: comp.BodyFusionEnabled,
                LifestyleFusionEnabled: comp.LifestyleFusionEnabled,
                EnableAbsencePrompt: comp.EnableAbsencePrompt,
                SleepStartHour: ((comp.SleepStartHour % 24) + 24) % 24,
                SleepEndHour: ((comp.SleepEndHour % 24) + 24) % 24,
                AbsenceThresholdHours: Math.Clamp(comp.AbsenceThresholdHours, 1.0, 168.0),
                RepeatWindowSeconds: Math.Clamp(comp.RepeatWindowSeconds, 60.0, 86400.0),
                MaxSingleDelta: Math.Clamp(comp.MaxSingleDelta, 1.0, 40.0),
                SnapshotTtlSeconds: Math.Clamp(comp.SnapshotTtlSeconds, 60.0, 7200.0),
                LifeEngineEnabled: comp.LifeEngineEnabled ?? cur.Companion.LifeEngineEnabled ?? true,
                LifePrivateInjectionEnabled: comp.LifePrivateInjectionEnabled ?? cur.Companion.LifePrivateInjectionEnabled ?? true,
                LifeGroupOnlyWhenAsked: comp.LifeGroupOnlyWhenAsked ?? cur.Companion.LifeGroupOnlyWhenAsked ?? true,
                LowGlucoseThreshold: Math.Clamp(comp.LowGlucoseThreshold ?? cur.Companion.LowGlucoseThreshold ?? 3.85, 3.2, 4.4),
                MaxDailyLowGlucoseTriggers: Math.Clamp(comp.MaxDailyLowGlucoseTriggers ?? cur.Companion.MaxDailyLowGlucoseTriggers ?? 2, 0, 5)),
            Proactive: new ProactiveRuntimeConfig(
                Enabled: pro.Enabled,
                AwakeStartHour: ((pro.AwakeStartHour % 24) + 24) % 24,
                AwakeEndHour: ((pro.AwakeEndHour % 24) + 24) % 24,
                MinSilenceHours: Math.Clamp(pro.MinSilenceHours, 0.5, 48.0),
                CooldownHours: Math.Clamp(pro.CooldownHours, 0.5, 72.0),
                DailyLimit: Math.Clamp(pro.DailyLimit, 0, 5),
                LingeringThreshold: Math.Clamp(pro.LingeringThreshold, 10.0, 95.0),
                AbsenceProactiveHours: Math.Clamp(pro.AbsenceProactiveHours, 2.0, 168.0),
                PromiseCooldownHours: Math.Clamp(pro.PromiseCooldownHours, 1.0, 168.0),
                PromiseMinAgeHours: Math.Clamp(pro.PromiseMinAgeHours, 0.5, 168.0),
                UtilityThreshold: Math.Clamp(pro.UtilityThreshold, 0.0, 1.0),
                IntentTtlSeconds: Math.Clamp(pro.IntentTtlSeconds, 300.0, 86400.0),
                EnableLifeSliceFallback: pro.EnableLifeSliceFallback),
            Memory: new MemoryRuntimeConfig(
                ExtractBatchSize: Math.Clamp(mem.ExtractBatchSize, 2, 20),
                DedupSimilarityThreshold: Math.Clamp(mem.DedupSimilarityThreshold, 0.70f, 0.99f),
                MaxTaboosInPrompt: Math.Clamp(mem.MaxTaboosInPrompt, 0, 6),
                MaxGroupAirLessons: Math.Clamp(mem.MaxGroupAirLessons, 0, 8),
                MaxPrivateAirLessons: Math.Clamp(mem.MaxPrivateAirLessons, 0, 6),
                TimelineHotWindowEnabled: mem.TimelineHotWindowEnabled ?? cur.Memory.TimelineHotWindowEnabled ?? true,
                TimelineHotWindowMaxNodes: Math.Clamp(mem.TimelineHotWindowMaxNodes ?? cur.Memory.TimelineHotWindowMaxNodes ?? 3000, 128, 50000),
                TimelineHotWindowMinHours: Math.Clamp(mem.TimelineHotWindowMinHours ?? cur.Memory.TimelineHotWindowMinHours ?? 72.0, 1.0, 720.0),
                UseModel2VecEmbeddings: mem.UseModel2VecEmbeddings ?? cur.Memory.UseModel2VecEmbeddings ?? true),
            UpdatedWallTs: _clock.CurrentWallUnixSeconds);
    }

    private void ApplyToLiveServices(EngineRuntimeConfig cfg)
    {
        // 1. Model & Planner routing
        if (_meteringGateway.InnerGateway is DeepSeekPrefixAdapter ds)
        {
            ds.UpdateRuntimeOptions(
                actorModel: cfg.Model.ActorModel,
                preCortexModel: cfg.Model.PreCortexModel,
                disableThinking: cfg.Model.DisableThinking);
        }
        _meteringGateway.UpdateModelLabels(cfg.Model.ActorModel, cfg.Model.PreCortexModel);
        _cloudPlanner?.UpdateRuntimeSettings(
            enabled: cfg.Model.EnableCloudPlanner,
            maxWindowSize: cfg.Model.PlannerMaxWindowSize,
            plannerModelLabel: cfg.Model.PlannerModel,
            temperature: cfg.Model.PlannerTemperature);

        // 2. OneBot channel & air-reading options (swap list references atomically so concurrent WS readers never see cleared lists)
        _oneBotOptions.BotQqId = cfg.OneBot.BotQqId;
        _oneBotOptions.OwnerQqId = cfg.OneBot.OwnerQqId;
        _oneBotOptions.DefaultCharacterId = cfg.OneBot.DefaultCharacterId;
        _oneBotOptions.BotAliases = [.. cfg.OneBot.BotAliases];
        _oneBotOptions.AllowedGroupIds = [.. cfg.OneBot.AllowedGroupIds];
        _oneBotOptions.AllowedPrivateUserIds = [.. cfg.OneBot.AllowedPrivateUserIds];
        _oneBotOptions.IgnoredUserIds = [.. cfg.OneBot.IgnoredUserIds];
        _oneBotOptions.IgnoredBotQqIds = [.. (cfg.OneBot.IgnoredBotQqIds ?? [])];
        _oneBotOptions.EnablePokeReaction = cfg.OneBot.EnablePokeReaction ?? true;
        _oneBotOptions.ShadowReadOnlyMode = cfg.OneBot.ShadowReadOnlyMode;
        _oneBotOptions.DebounceWindowMs = cfg.OneBot.DebounceWindowMs;
        _oneBotOptions.MaxOutboundBubbles = cfg.OneBot.MaxOutboundBubbles;
        _oneBotOptions.StripOutboundBrackets = cfg.OneBot.StripOutboundBrackets;
        _oneBotOptions.GroupBurstWindowSeconds = cfg.OneBot.GroupBurstWindowSeconds;
        _oneBotOptions.GroupBurstMaxReplies = cfg.OneBot.GroupBurstMaxReplies;
        _oneBotOptions.GroupUnmentionedCooldownSeconds = cfg.OneBot.GroupUnmentionedCooldownSeconds;
        _oneBotOptions.GroupUnmentionedMinUnread = cfg.OneBot.GroupUnmentionedMinUnread;
        _oneBotOptions.GroupFollowUpWindowSeconds = cfg.OneBot.GroupFollowUpWindowSeconds;
        _oneBotOptions.DailySleepReviewHour = cfg.OneBot.DailySleepReviewHour;
        _oneBotOptions.NightlySleepTokenBudget = cfg.OneBot.NightlySleepTokenBudget ?? 30_000;
        _oneBotOptions.EnableCloudPlanner = cfg.Model.EnableCloudPlanner;
        _oneBotOptions.EnableVision = cfg.Model.EnableVision;
        _oneBotOptions.RecentImageWindowSeconds = cfg.Model.RecentImageWindowSeconds;
        _oneBotOptions.DefaultMaxTokens = cfg.Model.DefaultMaxTokens;
        _oneBotOptions.DefaultTemperature = cfg.Model.DefaultTemperature;

        _companionDriver.AirReadingGate.UpdateParameters(
            cooldownSeconds: cfg.OneBot.GroupUnmentionedCooldownSeconds,
            speakThreshold: cfg.OneBot.GroupAirSpeakThreshold);

        // 3. Companion 6D homeostasis settings (propagates to root + all active session engines)
        _companionDriver.ApplyHomeostasisSettings(eng =>
        {
            eng.UseAutonomousCircadianFallback = cfg.Companion.UseAutonomousCircadian;
            eng.BodyFusionEnabled = cfg.Companion.BodyFusionEnabled;
            eng.LifestyleFusionEnabled = cfg.Companion.LifestyleFusionEnabled;
            eng.EnableAbsencePrompt = cfg.Companion.EnableAbsencePrompt;
            eng.SleepStartHour = cfg.Companion.SleepStartHour;
            eng.SleepEndHour = cfg.Companion.SleepEndHour;
            eng.AbsenceThresholdHours = cfg.Companion.AbsenceThresholdHours;
            eng.RepeatWindowSeconds = cfg.Companion.RepeatWindowSeconds;
            eng.MaxSingleDelta = cfg.Companion.MaxSingleDelta;
            eng.SnapshotTtlSeconds = cfg.Companion.SnapshotTtlSeconds;
            eng.LowGlucoseThreshold = cfg.Companion.LowGlucoseThreshold ?? 3.85;
            eng.MaxDailyLowGlucoseTriggers = cfg.Companion.MaxDailyLowGlucoseTriggers ?? 2;
        });

        if (_companionDriver.LifeEngine is { } lifeEng)
        {
            lifeEng.Enabled = cfg.Companion.LifeEngineEnabled ?? true;
            lifeEng.PrivateInjectionEnabled = cfg.Companion.LifePrivateInjectionEnabled ?? true;
            lifeEng.GroupOnlyWhenAsked = cfg.Companion.LifeGroupOnlyWhenAsked ?? true;
            lifeEng.SleepStartHour = cfg.Companion.SleepStartHour;
            lifeEng.SleepEndHour = cfg.Companion.SleepEndHour;
        }

        // 4. Companion Proactive 7-gate scheduler options
        _companionDriver.ProactiveScheduler.DefaultOptions = new ProactiveOptions(
            Enabled: cfg.Proactive.Enabled,
            AwakeStartHour: cfg.Proactive.AwakeStartHour,
            AwakeEndHour: cfg.Proactive.AwakeEndHour,
            MinSilenceHours: cfg.Proactive.MinSilenceHours,
            CooldownHours: cfg.Proactive.CooldownHours,
            DailyLimit: cfg.Proactive.DailyLimit,
            LingeringThreshold: cfg.Proactive.LingeringThreshold,
            AbsenceProactiveHours: cfg.Proactive.AbsenceProactiveHours,
            PromiseCooldownHours: cfg.Proactive.PromiseCooldownHours,
            PromiseMinAgeHours: cfg.Proactive.PromiseMinAgeHours,
            UtilityThreshold: cfg.Proactive.UtilityThreshold,
            IntentTtlSeconds: cfg.Proactive.IntentTtlSeconds,
            EnableLifeSliceFallback: cfg.Proactive.EnableLifeSliceFallback);

        // 5. Companion Ledger prompt caps (Taboos / Group & Private Air-Lessons) + Timeline Hot Window
        _companionDriver.LedgerService.UpdatePromptLimits(
            maxTaboos: cfg.Memory.MaxTaboosInPrompt,
            maxGroupAirLessons: cfg.Memory.MaxGroupAirLessons,
            maxPrivateAirLessons: cfg.Memory.MaxPrivateAirLessons);
        _dagStore?.UpdateHotWindowOptions(new TimelineHotWindowOptions(
            Enabled: cfg.Memory.TimelineHotWindowEnabled ?? true,
            MaxHotNodesPerSession: cfg.Memory.TimelineHotWindowMaxNodes ?? 3000,
            MinHotWindowHours: cfg.Memory.TimelineHotWindowMinHours ?? 72.0));
        if (_staticEmbedder is not null)
        {
            bool nextUseM2v = cfg.Memory.UseModel2VecEmbeddings ?? true;
            if (_staticEmbedder.UseModel2Vec != nextUseM2v)
            {
                _staticEmbedder.UseModel2Vec = nextUseM2v;
                _retrievalPipeline?.InvalidateCache();
            }
        }

        lock (_sync)
        {
            _current = cfg;
        }
    }

    private static string[] CleanTokenArray(string[]? raw, string[] fallback)
    {
        if (raw is null) return fallback;
        return raw
            .Select(s => (s ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}
