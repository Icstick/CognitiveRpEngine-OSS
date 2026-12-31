using System.Collections.Immutable;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Tokenizers;
using Xunit;

namespace CognitiveRp.UnitTests.Companion;

public sealed class CompanionLifeAndPhysiologyTests
{
    private static readonly TimeZoneInfo BeijingTz = CompanionHomeostasisEngine.ResolveDefaultTimeZone();

    private static double BeijingUnix(int year, int month, int day, int hour, int minute = 0)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, BeijingTz.GetUtcOffset(local)).ToUnixTimeSeconds();
    }

    [Fact]
    public void CepackLifePartition_RoundTripsAll14Places13Routes5Books()
    {
        var life = BuiltInLifeCatalog.CreateDefaultCatalog();
        Assert.Equal(14, life.Places.Length);
        Assert.Equal(13, life.Routes.Length);
        Assert.Equal(5, life.Books.Length);

        var baseCatalog = new CepackDriverCatalog(
            "chihiro",
            ImmutableDictionary<string, float>.Empty.Add("closeness", 70f),
            ImmutableDictionary<string, float>.Empty.Add("closeness", 86400f),
            ImmutableDictionary<string, float>.Empty.Add("closeness", 40f),
            ImmutableArray<RoutineAffordanceSpec>.Empty,
            ImmutableArray<StoryletSpec>.Empty,
            ImmutableArray<CognitiveRp.Kernel.Abstractions.Evolution.ArcPhaseDefinition>.Empty,
            life);

        var compiled = new CompiledCepack(
            CharacterId: "chihiro",
            Name: "千寻",
            FormatVersion: CepackCompiler.FormatVersion,
            Tier0aWorldBytes: "安静有生活感的日常小镇舞台",
            Tier0bActorBytes: "你是千寻，说话短促而有生活感。",
            Tier2LoreEntries: ImmutableArray<LorebookEntry>.Empty,
            RegexScripts: ImmutableArray<RegexScriptEntry>.Empty,
            DriverCatalog: baseCatalog,
            Assets: ImmutableDictionary<string, byte[]>.Empty,
            LegacyPreservedFiles: ImmutableDictionary<string, byte[]>.Empty,
            Warnings: ImmutableArray<string>.Empty);

        byte[] zipBytes = CepackStore.SerializeToCepackBytes(compiled);
        var store = new CepackStore();
        CompiledCepack loaded = store.LoadCepackBytes(zipBytes, register: true);

        Assert.NotNull(loaded.DriverCatalog.LifeCatalog);
        Assert.Equal(14, loaded.DriverCatalog.LifeCatalog!.Places.Length);
        Assert.Equal(13, loaded.DriverCatalog.LifeCatalog!.Routes.Length);
        Assert.Equal(5, loaded.DriverCatalog.LifeCatalog!.Books.Length);
        Assert.Contains(loaded.DriverCatalog.LifeCatalog!.Books, b => b.Title == "山海经" && b.InitialChapter == 4 && b.InitialStatus == "在读");
    }

    [Fact]
    public async Task CompanionLifeEngine_RespectsRealRouteMinutes_NoTeleport_CrossDayReading_GroupIsolation_AndSqliteRestart()
    {
        using var dir = new TempWorkspaceDir("crp_b3_life");
        var db = new SqliteSingleWriterActor(dir.FilePath("life.db"));
        var lifeStore = new SqliteCompanionLifeStateStore(db);
        await lifeStore.InitializeAndLoadAsync();

        var life = new CompanionLifeEngine(stateStore: lifeStore, timeZone: BeijingTz);
        var catalog = life.ResolveCatalog("chihiro");

        // Verify Dijkstra shortest path: home -> street (4m) -> riverside (12m) -> greenhouse (18m) = 34m
        var route = CompanionLifeEngine.FindShortestPath(catalog, "home", "greenhouse");
        Assert.Equal(34, route.TotalMinutes);
        Assert.Equal(["home", "street", "riverside", "greenhouse"], route.Path.ToArray());

        // Verify tram mode on market -> greenhouse (25m 乘电车)
        var tramRoute = CompanionLifeEngine.FindShortestPath(catalog, "market", "greenhouse");
        Assert.Equal(25, tramRoute.TotalMinutes);
        Assert.Equal("乘电车", tramRoute.PrimaryMode);

        // Verify disconnected outskirts (home -> snowfield) returns empty path -> never teleports
        var unreachable = CompanionLifeEngine.FindShortestPath(catalog, "home", "snowfield");
        Assert.True(unreachable.Path.IsDefaultOrEmpty);

        // Same-hour consistency: 09:40 vs 09:50 returns identical place and activity
        double t0940 = BeijingUnix(2026, 12, 29, 9, 40);
        double t0950 = BeijingUnix(2026, 12, 29, 9, 50);
        var s1 = await life.EvaluateAndPersistAsync("chihiro", t0940);
        var s2 = await life.EvaluateAndPersistAsync("chihiro", t0950);
        Assert.Equal(s1.Snapshot.CurrentPlaceId, s2.Snapshot.CurrentPlaceId);
        Assert.Equal(s1.Snapshot.ActivityText, s2.Snapshot.ActivityText);

        // Manual walk home -> market (10 min): mid-transit at +5 min must STILL be in transit (not teleported!)
        await life.ApplyManualOverrideAsync("chihiro", new LifeManualOverrideRequest(PlaceId: "home", WalkViaRoute: false, ActivityKind: "craft", ActivityText: "整理针线", DurationMinutes: 15), t0950);
        await life.ApplyManualOverrideAsync("chihiro", new LifeManualOverrideRequest(PlaceId: "market", WalkViaRoute: true, ActivityKind: "tea", ActivityText: "去市集挑果点", DurationMinutes: 60), t0950);

        var midWalk = life.EvaluateAt("chihiro", t0950 + 300.0); // +5 min < 10 min
        Assert.NotNull(midWalk.Snapshot.ActiveTransit);
        Assert.Equal("home", midWalk.Snapshot.CurrentPlaceId);
        string midCue = life.RenderTailCue("chihiro", ChannelScope.Private, null, t0950 + 300.0);
        Assert.InRange(midCue.Length, 4, CompanionLifeEngine.MaxTailCueChars);
        Assert.DoesNotMatch(@"[0-9]", midCue);
        Assert.Contains("街角市集", midCue);

        // Arrives at +11 min -> CurrentPlaceId updates cleanly to market
        var arrived = await life.EvaluateAndPersistAsync("chihiro", t0950 + 660.0);
        Assert.Null(arrived.Snapshot.ActiveTransit);
        Assert.Equal("market", arrived.Snapshot.CurrentPlaceId);

        // Group chat default OFF unless asked about whereabouts + 1h per-group cooldown
        Assert.Equal(string.Empty, life.RenderTailCue("chihiro", ChannelScope.SocialGroup, "今天天气不错", t0950 + 660.0, "grp1", recordGroupEmission: true));
        string askedCue = life.RenderTailCue("chihiro", ChannelScope.SocialGroup, "千寻你现在在哪，在做什么呀", t0950 + 660.0, "grp1", recordGroupEmission: true);
        Assert.NotEmpty(askedCue);
        Assert.True(askedCue.Length <= CompanionLifeEngine.MaxTailCueChars);
        // Second question 10 min later inside same group -> suppressed by 1h cooldown
        Assert.Equal(string.Empty, life.RenderTailCue("chihiro", ChannelScope.SocialGroup, "你在哪儿呢", t0950 + 1260.0, "grp1", recordGroupEmission: true));

        // Cross-day reading progress advances chapter when reading block completes & survives SQLite restart
        double t1900 = BeijingUnix(2026, 12, 29, 19, 0);
        await life.ApplyManualOverrideAsync("chihiro", new LifeManualOverrideRequest(ClearOverride: true), t1900);
        var beforeRead = await life.EvaluateAndPersistAsync("chihiro", t1900);
        int shanBefore = beforeRead.Snapshot.Books.First(b => b.Title == "山海经").CurrentChapter;
        var afterRead = await life.EvaluateAndPersistAsync("chihiro", t1900 + 2400.0); // +40 min reading
        int shanAfter = afterRead.Snapshot.Books.First(b => b.Title == "山海经").CurrentChapter;
        Assert.True(shanAfter > shanBefore, $"Expected reading chapter to advance from {shanBefore}, got {shanAfter}");

        // Restart simulation: reload from SQLite -> place & reading progress intact
        var lifeStore2 = new SqliteCompanionLifeStateStore(db);
        await lifeStore2.InitializeAndLoadAsync();
        var life2 = new CompanionLifeEngine(stateStore: lifeStore2, timeZone: BeijingTz);
        var reloaded = life2.EvaluateAt("chihiro", t1900 + 2460.0);
        Assert.Equal(shanAfter, reloaded.Snapshot.Books.First(b => b.Title == "山海经").CurrentChapter);

        // Owner goodnight unifies bedtime sleep window
        double t2230 = BeijingUnix(2026, 12, 29, 22, 30);
        var gn = await life2.OnOwnerGoodnightAsync("chihiro", t2230);
        Assert.Equal("sleep", gn.ActivityKind);
        Assert.NotNull(gn.ForcedSleepUntilWallTs);

        await db.DisposeAsync();
    }

    [Fact]
    public async Task PhysiologyGlucoseCurve_Caffeine_LateNightMorningGroggy_AndExternalBridgePriority()
    {
        using var dir = new TempWorkspaceDir("crp_b3_phys");
        var db = new SqliteSingleWriterActor(dir.FilePath("phys.db"));
        var lifeStore = new SqliteCompanionLifeStateStore(db);
        await lifeStore.InitializeAndLoadAsync();

        var eng = new CompanionHomeostasisEngine(
            timeZone: BeijingTz,
            characterId: "chihiro",
            useAutonomousCircadianFallback: true);

        // 1. Meal glucose curve + chat feeding recovery + daily low_glucose cap (<= 2/day)
        double t0800 = BeijingUnix(2026, 12, 29, 8, 0);
        eng.RecordMealOrSnack(t0800);
        var postMeal = eng.ExternalFlags(t0800 + 2400.0); // +40m peak
        Assert.NotNull(postMeal.Glucose);
        Assert.True(postMeal.Glucose!.Value >= 5.8, $"Expected post-meal glucose >= 5.8, got {postMeal.Glucose}");
        Assert.False(postMeal.LowGlucose);

        // 7 hours fasting (15:00) -> glucose dips below 3.85 -> low_glucose triggers
        double t1500 = BeijingUnix(2026, 12, 29, 15, 0);
        var fasting = eng.ExternalFlags(t1500);
        Assert.True(fasting.Glucose!.Value < 3.85, $"Expected fasting dip < 3.85, got {fasting.Glucose}");
        Assert.True(fasting.LowGlucose);
        eng.RecordLowGlucoseEmissionIfTriggered(t1500);
        eng.RecordLowGlucoseEmissionIfTriggered(t1500 + 7500.0); // 2nd episode >2h later -> reaches daily cap 2
        Assert.Equal(2, eng.LowGlucoseTriggerCountToday);
        var capped = eng.ExternalFlags(t1500 + 10000.0);
        Assert.False(capped.LowGlucose);

        // Chat feeding + tea caffeine hooks
        eng.OnUserMessage("给你带了小蛋糕，还泡了壶热红茶", now: t1500 + 120.0, isGroup: false, isOwner: true);
        var afterFeed = eng.ExternalFlags(t1500 + 1800.0);
        Assert.True(afterFeed.Glucose!.Value >= 5.5);
        Assert.True(afterFeed.CaffeineMg >= 20.0);

        // 2. Late-night private chat (02:00) shifts circShiftHours -> next morning (07:30) triggers morning_groggy
        double t0200 = BeijingUnix(2026, 12, 30, 2, 0);
        eng.OnUserMessage("还没睡，陪我聊一会儿", now: t0200, isGroup: false, isOwner: true);
        double t0730 = BeijingUnix(2026, 12, 30, 7, 30);
        var morningFlags = eng.ExternalFlags(t0730);
        Assert.True(morningFlags.CircShiftHours >= 0.8, $"Expected circShiftHours >= 0.8, got {morningFlags.CircShiftHours}");
        Assert.True(morningFlags.MorningGroggy, "Expected morning_groggy at 07:30 after 02:00 late-night private chat");

        // Persist physiology to SQLite and verify restart recovery
        await lifeStore.SavePhysiologyStateAsync(eng.ExportPhysiologyState(t0730));
        var lifeStore2 = new SqliteCompanionLifeStateStore(db);
        await lifeStore2.InitializeAndLoadAsync();
        var eng2 = new CompanionHomeostasisEngine(timeZone: BeijingTz, characterId: "chihiro", useAutonomousCircadianFallback: true);
        eng2.RestorePhysiologyState(lifeStore2.GetPhysiologyState("chihiro")!);
        Assert.True(eng2.ExternalFlags(t0730).MorningGroggy);

        // 3. External bridge priority (3.4): fresh /bridge/body overrides autonomous glucose & flags
        eng2.UpdateBodySnapshot(new BodyPhysiologySnapshot(Ok: true, Glucose: 5.4, Sleeping: false, CircShiftHours: 0.0, CarBoost: 0.0), now: t0730);
        var bridgeFlags = eng2.ExternalFlags(t0730 + 60.0);
        Assert.True(bridgeFlags.BodyFresh);
        Assert.Equal(5.4, bridgeFlags.Glucose);
        Assert.False(bridgeFlags.MorningGroggy);

        // Once external snapshot TTL expires -> seamless fallback back to built-in model
        var expiredFlags = eng2.ExternalFlags(t0730 + 1200.0);
        Assert.False(expiredFlags.BodyFresh);
        Assert.True(expiredFlags.MorningGroggy);

        await db.DisposeAsync();
    }

    [Fact]
    public void PrefixCacheInvariance_LifeCueInjectedOnlyInTier2TailWithSmallTokenDelta()
    {
        var tokenCounter = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenCounter);
        var life = new CompanionLifeEngine(timeZone: BeijingTz);
        var renderer = new CompanionContextRenderer(lifeEngine: life);
        var eng = new CompanionHomeostasisEngine(timeZone: BeijingTz, characterId: "chihiro", useAutonomousCircadianFallback: true);

        double t1000 = BeijingUnix(2026, 12, 29, 10, 0);
        double t1600 = BeijingUnix(2026, 12, 29, 16, 0);
        string cueMorning = renderer.RenderContext(eng, ChannelScope.Private, characterId: "chihiro", now: t1000);
        string cueAfternoon = renderer.RenderContext(eng, ChannelScope.Private, characterId: "chihiro", now: t1600);

        Assert.NotEmpty(cueMorning);
        Assert.NotEmpty(cueAfternoon);
        Assert.NotEqual(cueMorning, cueAfternoon);

        var history = ImmutableArray.Create(new CanonicalMessage("user", "早安呀"), new CanonicalMessage("assistant", "早安。"));

        StageAssemblyResult resBase = assembler.Assemble(new StageAssemblyInput(
            SessionId: "s1", ActorId: "chihiro", ActiveLoraAdapterId: null, Mode: EngineMode.Companion,
            IsNoLoraEnsemble: false, Tier0aWorldBytes: "日常小镇世界规则", Tier0bActorBytes: "千寻人设",
            Tier1aEpochLedgerBytes: "", Tier1bHistory: history, CurrentUserText: "今天在做什么",
            CommitmentAnchor: null, SpatiotemporalAnchor: "2026-12-29 10:00", WhisperOrCompanionStateCue: null,
            DyadicBeliefs: [], HeadNodeId: 1, RetrievedMemories: [], HitTotems: [], ActiveIfThenScripts: [], ReroutedLoreEntries: []));

        StageAssemblyResult resMorning = assembler.Assemble(new StageAssemblyInput(
            SessionId: "s1", ActorId: "chihiro", ActiveLoraAdapterId: null, Mode: EngineMode.Companion,
            IsNoLoraEnsemble: false, Tier0aWorldBytes: "日常小镇世界规则", Tier0bActorBytes: "千寻人设",
            Tier1aEpochLedgerBytes: "", Tier1bHistory: history, CurrentUserText: "今天在做什么",
            CommitmentAnchor: null, SpatiotemporalAnchor: "2026-12-29 10:00", WhisperOrCompanionStateCue: cueMorning,
            DyadicBeliefs: [], HeadNodeId: 1, RetrievedMemories: [], HitTotems: [], ActiveIfThenScripts: [], ReroutedLoreEntries: []));

        StageAssemblyResult resAfternoon = assembler.Assemble(new StageAssemblyInput(
            SessionId: "s1", ActorId: "chihiro", ActiveLoraAdapterId: null, Mode: EngineMode.Companion,
            IsNoLoraEnsemble: false, Tier0aWorldBytes: "日常小镇世界规则", Tier0bActorBytes: "千寻人设",
            Tier1aEpochLedgerBytes: "", Tier1bHistory: history, CurrentUserText: "今天在做什么",
            CommitmentAnchor: null, SpatiotemporalAnchor: "2026-12-29 16:00", WhisperOrCompanionStateCue: cueAfternoon,
            DyadicBeliefs: [], HeadNodeId: 1, RetrievedMemories: [], HitTotems: [], ActiveIfThenScripts: [], ReroutedLoreEntries: []));

        // Tier-0 & Tier-1 prefix bytes MUST remain 100% identical (preserving >=95% prefix KV cache!)
        Assert.Equal(resBase.Payload.Tier0aWorldBytes, resMorning.Payload.Tier0aWorldBytes);
        Assert.Equal(resBase.Payload.Tier0bActorBytes, resMorning.Payload.Tier0bActorBytes);
        Assert.Equal(resBase.Payload.Tier1aEpochLedgerBytes, resMorning.Payload.Tier1aEpochLedgerBytes);
        Assert.Equal(resBase.Payload.PinSlotKey, resMorning.Payload.PinSlotKey);
        Assert.Equal(resMorning.Payload.Tier0aWorldBytes, resAfternoon.Payload.Tier0aWorldBytes);
        Assert.Equal(resMorning.Payload.Tier0bActorBytes, resAfternoon.Payload.Tier0bActorBytes);
        Assert.Equal(resMorning.Payload.PinSlotKey, resAfternoon.Payload.PinSlotKey);
        Assert.Contains(cueMorning, resMorning.Payload.Tier2EphemeralTailStage);
        Assert.Contains(cueAfternoon, resAfternoon.Payload.Tier2EphemeralTailStage);

        int tokenDelta = resMorning.Tier2TokenCount - resBase.Tier2TokenCount;
        Assert.True(tokenDelta <= 60, $"Expected Tier-2 life cue token delta <= 60, got {tokenDelta}");
    }
}
