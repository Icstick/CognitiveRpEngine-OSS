using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.ModelGateway.Multimodal;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class TimelineHotWindowTests
{
    private const double BaseWallTs = 1798500000.0;

    [Fact]
    public void ImmutableRowBitmap_FromBulk_MatchesSequentialAddAcrossBitsetAndMultiBucket()
    {
        var ids = new List<uint>();
        // Bucket 0: > 4096 elements -> BitsetContainer
        for (uint i = 1; i <= 4500; i++) ids.Add(i);
        // Duplicate entries
        for (uint i = 100; i <= 150; i++) ids.Add(i);
        // Bucket 1: small ArrayContainer
        ids.Add(65536 + 7);
        ids.Add(65536 + 42);
        // Bucket 3: out of order
        ids.Add(3 * 65536 + 999);
        ids.Add(3 * 65536 + 1);

        ImmutableRowBitmap bulk = ImmutableRowBitmap.FromBulk(ids);
        Assert.Equal(4504, bulk.Count);
        Assert.True(bulk.Contains(1));
        Assert.True(bulk.Contains(4500));
        Assert.True(bulk.Contains(65536 + 42));
        Assert.True(bulk.Contains(3 * 65536 + 1));
        Assert.False(bulk.Contains(4501));

        uint[] arr = bulk.ToArray();
        Assert.Equal(4504, arr.Length);
        for (int i = 1; i < arr.Length; i++)
        {
            Assert.True(arr[i] > arr[i - 1], "ToArray must remain strictly sorted.");
        }
    }

    [Fact]
    public async Task TimelineDagStore_HotWindowPrunesInRam_AndTransparentlyLoadsColdNodesFromSqlite()
    {
        using var dir = new TempWorkspaceDir("oss_hotwin");
        string dbPath = dir.FilePath("hotwin.db");
        var db = new SqliteSingleWriterActor(dbPath);
        var hotOpts = new TimelineHotWindowOptions(
            Enabled: true,
            MaxHotNodesPerSession: 40,
            MinHotWindowHours: 1.0,
            ColdLruCapacity: 64,
            HistoricalBitmapLruCapacity: 32);

        var store = new TimelineDagStore(db, hotOpts);
        await store.InitializeAndLoadAsync();

        Guid sid = Guid.NewGuid();
        await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, BaseWallTs);

        uint turn5NodeId = 0;
        string turn5EnvId = string.Empty;
        uint turn10NodeId = 0;
        double ts = BaseWallTs;

        // Commit 180 turns spaced 2 minutes apart (6 hours total > 1h MinHotWindowHours and > 40 MaxHotNodesPerSession)
        for (int i = 1; i <= 180; i++)
        {
            ts += 120.0;
            string envId = $"env_t_{i}";
            var env = new TurnEnvelope(
                EnvelopeId: envId,
                NodeId: 0,
                SceneId: "social_group",
                SpeakerId: i % 2 == 1 ? "user" : "chihiro",
                PresentCast: ["user", "chihiro"],
                ImpairedCast: ImmutableDictionary<string, string>.Empty,
                Spans: [new ChannelSpan("s0", ChannelKind.PublicSpeech, $"第 {i} 条对话内容", ImmutableArray<string>.Empty, ImmutableArray<string>.Empty)],
                WallTs: ts,
                SceneTs: 0.0);

            TimelineNode node = await store.CommitTurnAsync(
                sid, EngineMode.Companion, ts, null, "social_group", env,
                i == 5 ? ImmutableDictionary<string, float>.Empty.Add("warmth", 5.0f) : ImmutableDictionary<string, float>.Empty);

            if (i == 5)
            {
                turn5NodeId = node.NodeId;
                turn5EnvId = envId;
                await store.AppendAsync(new SensoryEskRow(
                    RowId: 0,
                    LogicalKey: "esk:h:early_memory",
                    BornNodeId: node.NodeId,
                    RetiredAtNodeId: null,
                    ProvenanceNodeIds: [node.NodeId],
                    OwnerPov: "chihiro",
                    AudienceScope: ["chihiro"],
                    SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 1.0f),
                    TactileCues: ImmutableArray<string>.Empty,
                    OlfactoryCues: ["清晨花香"],
                    ThermalCues: ImmutableArray<string>.Empty,
                    AuditorySilenceCues: ImmutableArray<string>.Empty,
                    MicroSceneEvidence: "清晨花香的旧记忆片段",
                    VerbatimQuote: null,
                    LinkedTotemIds: ImmutableArray<string>.Empty,
                    EncStateVec: ImmutableArray<float>.Empty,
                    StaticSemVec256: ImmutableArray<Half>.Empty,
                    ArousalNorm: 0.4f,
                    Valence: 0.6f,
                    UnresolvedConflict: 0f,
                    BaseHalfLifeSeconds: 86400f,
                    StcRescueBoost: 0f));
            }
            if (i == 10)
            {
                turn10NodeId = node.NodeId;
            }
        }

        // Runtime pruning must have triggered at commit 128 -> RAM stays bounded
        TimelineMemoryDiagnostics liveDiag = store.GetMemoryDiagnostics();
        Assert.True(liveDiag.HotWindowEnabled);
        Assert.InRange(liveDiag.HotNodesInRam, 40, 125);
        Assert.True(liveDiag.CachedBitmapsInRam <= 8, $"Expected branch-only bitmaps, got {liveDiag.CachedBitmapsInRam}");

        // Fresh restart with hot window enabled -> loads ONLY hot window + Genesis + checkpoint tail (< 90 nodes)
        var reopened = new TimelineDagStore(new SqliteSingleWriterActor(dbPath), hotOpts);
        await reopened.InitializeAndLoadAsync();
        TimelineMemoryDiagnostics bootDiag = reopened.GetMemoryDiagnostics();
        Assert.InRange(bootDiag.HotNodesInRam, 40, 90);
        Assert.Equal(0, bootDiag.ColdSqlNodeLoads);

        // Transparent cold lookups on turn 5 & turn 10
        TimelineNode? coldNode = reopened.GetNode(turn5NodeId);
        Assert.NotNull(coldNode);
        Assert.Equal(5, coldNode!.TurnSeq);

        TurnEnvelope? coldEnv = reopened.GetEnvelope(turn5EnvId);
        Assert.NotNull(coldEnv);
        Assert.Contains("第 5 条对话内容", coldEnv!.Spans[0].Text);

        var stateAt5 = reopened.ReconstructStateAt(turn5NodeId);
        Assert.True(stateAt5.ContainsKey("warmth"));

        var visibleAtHead = reopened.GetVisible<SensoryEskRow>(reopened.GetActiveBranch(sid)!.HeadNodeId);
        Assert.Single(visibleAtHead, r => r.LogicalKey == "esk:h:early_memory");

        var visibleAt5 = reopened.GetVisible<SensoryEskRow>(turn5NodeId);
        Assert.Single(visibleAt5, r => r.LogicalKey == "esk:h:early_memory");

        // Forking from a cold historical node works seamlessly
        BranchRef forked = await reopened.ForkBranchAsync(sid, "alt_old", turn10NodeId, checkout: false);
        Assert.Equal(turn10NodeId, forked.HeadNodeId);
        Assert.Single(reopened.GetVisible<SensoryEskRow>(forked.HeadNodeId));

        // Marking a cold node tainted works without throwing KeyNotFoundException
        await reopened.MarkNodeTaintedAsync(turn5NodeId, tainted: true);
        Assert.True(reopened.GetNode(turn5NodeId)!.TaintedTurn);

        TimelineMemoryDiagnostics afterColdDiag = reopened.GetMemoryDiagnostics();
        Assert.True(afterColdDiag.ColdSqlNodeLoads > 0);
        Assert.True(afterColdDiag.ColdSqlEnvelopeLoads > 0);

        // Fallback mode (Enabled = false) loads all 181 nodes (Genesis + 180 turns) into RAM
        var fullStore = new TimelineDagStore(new SqliteSingleWriterActor(dbPath), new TimelineHotWindowOptions(Enabled: false));
        await fullStore.InitializeAndLoadAsync();
        Assert.Equal(181, fullStore.GetMemoryDiagnostics().HotNodesInRam);
    }

    [Fact]
    public async Task WorkbenchSessionService_BoundedHistoryWalk_IncursZeroColdSqlLoadsOnHotTurns()
    {
        using var dir = new TempWorkspaceDir("oss_zero_cold");
        string dbPath = dir.FilePath("wb_hot.db");
        var clock = new MutableTestClock(BaseWallTs);
        var spyGw = new SimpleSpyGateway("好，我记着。");

        // 1. Populate 210 turns in SQLite
        var db1 = new SqliteSingleWriterActor(dbPath);
        var dag1 = new TimelineDagStore(db1, new TimelineHotWindowOptions(Enabled: true, MaxHotNodesPerSession: 140, MinHotWindowHours: 1.0));
        await dag1.InitializeAndLoadAsync();
        Guid sid = Guid.NewGuid();
        await dag1.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, clock.CurrentWallUnixSeconds);
        for (int i = 1; i <= 210; i++)
        {
            clock.Advance(90.0); // 90s * 210 = 5.25h
            var env = new TurnEnvelope(
                $"env_w_{i}", 0, "social_group",
                i % 2 == 1 ? "user" : "chihiro",
                ["user", "chihiro"],
                ImmutableDictionary<string, string>.Empty,
                [new ChannelSpan("s0", ChannelKind.PublicSpeech, $"[群友] 消息序号 {i}", ImmutableArray<string>.Empty, ImmutableArray<string>.Empty)],
                clock.CurrentWallUnixSeconds, 0.0);
            await dag1.CommitTurnAsync(sid, EngineMode.Companion, clock.CurrentWallUnixSeconds, null, "social_group", env, ImmutableDictionary<string, float>.Empty);
        }

        // 2. Cold restart WorkbenchSessionService over hot-window TimelineDagStore (MaxHotNodes=140, HistoryWindow=48, MaxEpochs=2 -> horizon ~88 < 140)
        var db2 = new SqliteSingleWriterActor(dbPath);
        var dag2 = new TimelineDagStore(db2, new TimelineHotWindowOptions(Enabled: true, MaxHotNodesPerSession: 140, MinHotWindowHours: 1.0));
        await dag2.InitializeAndLoadAsync();
        Assert.True(dag2.GetMemoryDiagnostics().HotNodesInRam < 200);

        var cepackStore = new CepackStore(db2);
        await cepackStore.InitializeAndLoadAsync();
        var samplePkg = new CompiledCepack(
            "chihiro", "千寻", CepackCompiler.FormatVersion, "world", "actor",
            ImmutableArray<LorebookEntry>.Empty, ImmutableArray<RegexScriptEntry>.Empty,
            new CepackDriverCatalog(
                "chihiro",
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
                ImmutableArray<RoutineAffordanceSpec>.Empty,
                ImmutableArray<StoryletSpec>.Empty,
                ImmutableArray<CognitiveRp.Kernel.Abstractions.Evolution.ArcPhaseDefinition>.Empty),
            ImmutableDictionary<string, byte[]>.Empty,
            ImmutableDictionary<string, byte[]>.Empty,
            ImmutableArray<string>.Empty);
        await cepackStore.PersistPackageAsync(samplePkg, "chihiro.cepack", clock.CurrentWallUnixSeconds);

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var assembler = new StageAssembler(new CompositeTokenCounter());
        var metered = new UsageMeteringModelGateway(spyGw, db2, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dag2);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db2);
        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dag2, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dag2, dag2, dag2, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dag2, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dag2, dag2, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions
        {
            DatabasePath = dbPath,
            CompanionHistoryWindow = 48,
            CompanionMaxRetainedEpochs = 2
        };
        var sessions = new WorkbenchSessionService(
            dag2, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        Assert.True(sessions.TryRestoreSessionRuntime(sid, "chihiro", EngineMode.Companion, ["user", "chihiro"]));
        Assert.Equal(0, dag2.GetMemoryDiagnostics().ColdSqlNodeLoads);

        // Execute 2 speaking turns -> must trigger 0 cold SQLite reads!
        clock.Advance(30.0);
        TurnExecutionResult t1 = await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: sid, PrimaryText: "[群友] 千寻在吗", ChannelScope: ChannelScope.SocialGroup,
            BypassRpSyntaxParser: true, AutoCommitAssistantTurn: true, AirGatePreApproved: true));
        Assert.False(t1.ActiveSilence);

        clock.Advance(30.0);
        TurnExecutionResult t2 = await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: sid, PrimaryText: "[群友] 刚才说到哪了", ChannelScope: ChannelScope.SocialGroup,
            BypassRpSyntaxParser: true, AutoCommitAssistantTurn: true, AirGatePreApproved: true));
        Assert.False(t2.ActiveSilence);

        Assert.Equal(0, dag2.GetMemoryDiagnostics().ColdSqlNodeLoads);
        Assert.Equal(0, dag2.GetMemoryDiagnostics().ColdSqlEnvelopeLoads);
    }

    private sealed class SimpleSpyGateway(string replyText) : IModelGateway
    {
        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload stage,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new ActorStreamChunk(replyText, true, 120, 100, 8, "stop", "deepseek-v4-flash");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct) => Task.FromResult("{}");
        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.Deserialize<TSchema>("{}")!);
        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct) => Task.CompletedTask;
    }
}
