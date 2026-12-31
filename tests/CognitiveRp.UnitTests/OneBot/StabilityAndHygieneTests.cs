using System.Collections.Immutable;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.ModelGateway.Multimodal;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Linter;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Xunit;

namespace CognitiveRp.UnitTests.OneBot;

public sealed class StabilityAndHygieneTests
{
    private const double Afternoon1500Cst = 1798527600.0; // 2026-12-29 15:00:00 CST

    [Fact]
    public async Task StageAssembler_ConcurrentMultiSessionAssembly_IsThreadSafe()
    {
        var assembler = new StageAssembler(new CompositeTokenCounter());
        ImmutableArray<CanonicalMessage> hist =
            [.. Enumerable.Range(1, 30).Select(i => new CanonicalMessage("user", $"[群友] 并发测试消息 {i}"))];

        Task[] tasks = Enumerable.Range(0, 12).Select(idx => Task.Run(() =>
        {
            for (int iter = 0; iter < 40; iter++)
            {
                StageAssemblyResult res = assembler.Assemble(new StageAssemblyInput(
                    SessionId: $"sess_{idx}",
                    ActorId: "chihiro",
                    ActiveLoraAdapterId: null,
                    Mode: EngineMode.Companion,
                    IsNoLoraEnsemble: false,
                    Tier0aWorldBytes: "world",
                    Tier0bActorBytes: "actor",
                    Tier1aEpochLedgerBytes: string.Empty,
                    Tier1bHistory: hist,
                    CurrentUserText: $"消息 {iter}",
                    CustomWMax: 120,
                    CustomEvictionBlockN: 24,
                    MaxTier1aEpochBlocks: 10));
                Assert.False(string.IsNullOrEmpty(res.FullStageHash));
            }
        })).ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task ForceActiveSilence_ShortCircuitsBeforeStageAssembly_AndCommitsUserNode()
    {
        using var dir = new TempWorkspaceDir("oss_silence");
        var clock = new MutableTestClock(Afternoon1500Cst);
        var spyGw = new SpyGateway("收到。");
        var (sessions, dagStore, _, _) = await CreateWorkbenchStackAsync(dir, clock, spyGw);

        SessionCreateResponse sess = await sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));

        TurnExecutionResult res = await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: sess.SessionId,
            PrimaryText: "[群友A] 今天天气不错",
            ChannelScope: ChannelScope.SocialGroup,
            ForceActiveSilence: true,
            ForceSilenceReason: "stage1_air_gate",
            BypassRpSyntaxParser: true));

        Assert.Equal(0, spyGw.StreamCalls);
        Assert.True(res.ActiveSilence);
        Assert.Equal("stage1_air_gate", res.FinishReason);
        Assert.NotNull(res.Telemetry);
        // FullStageHash stays empty on first silent turn because StageAssembler was bypassed
        Assert.Equal(string.Empty, res.Telemetry!.FullStageHash);
        Assert.Equal(0, res.Telemetry.PromptTokens);

        // User node must still be committed into DAG history
        SessionStateResponse after = sessions.GetSessionState(sess.SessionId);
        Assert.True(after.HeadNodeId > sess.HeadNodeId);
        TimelineNode? committed = dagStore.GetNode(after.HeadNodeId);
        Assert.NotNull(committed);
    }

    [Fact]
    public async Task GroupBurstSuppression_OnlyLogsWhenStage1WouldHaveProceeded()
    {
        using var dir = new TempWorkspaceDir("oss_burst");
        var clock = new MutableTestClock(Afternoon1500Cst);
        var spyGw = new SpyGateway("嗯，听见了。");
        var (sessions, dagStore, cepackStore, db) = await CreateWorkbenchStackAsync(dir, clock, spyGw);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            GroupBurstWindowSeconds = 60.0,
            GroupBurstMaxReplies = 2,
            GroupUnmentionedCooldownSeconds = 90.0,
            GroupUnmentionedMinUnread = 5,
            GroupFollowUpWindowSeconds = 0.0,
            EnableCloudPlanner = true
        };
        var oneBot = CreateOneBotGateway(obOpts, sessions, dagStore, cepackStore, db, clock, spyGw);
        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        // Two legitimate @bot replies within 60s -> fills the 60s burst bucket (2/2)
        await oneBot.ProcessInboundEventAsync(MakeGroupMsg("700000003", "10001", "群友甲", "m1", "[CQ:at,qq=900000001] 早安"));
        clock.Advance(5);
        await oneBot.ProcessInboundEventAsync(MakeGroupMsg("700000003", "10002", "群友乙", "m2", "[CQ:at,qq=900000001] 你好呀"));
        Assert.Equal(2, sent.Count);

        // Ordinary unmentioned chatter within burst window -> silenced by Stage-1 cooldown, NOT group_burst_suppressed!
        clock.Advance(5);
        OneBotProcessingResult chatterRes = await oneBot.ProcessInboundEventAsync(
            MakeGroupMsg("700000003", "10003", "群友丙", "m3", "今天午饭吃什么"));
        Assert.True(chatterRes.ActiveSilence);
        Assert.False(chatterRes.BlockedByRateLimit);
        Assert.Equal("unmentioned_cooldown", chatterRes.BlockReason);
        Assert.Equal(0, CountAuditEvents(db, "group_burst_suppressed"));

        // Non-owner @bot within same 60s window -> genuinely burst-suppressed and logged once
        clock.Advance(5);
        OneBotProcessingResult burstRes = await oneBot.ProcessInboundEventAsync(
            MakeGroupMsg("700000003", "10004", "群友丁", "m4", "[CQ:at,qq=900000001] 再回我一句"));
        Assert.True(burstRes.ActiveSilence);
        Assert.True(burstRes.BlockedByRateLimit);
        Assert.Equal("group_burst_lock_60s", burstRes.BlockReason);
        Assert.Equal(1, CountAuditEvents(db, "group_burst_suppressed"));
    }

    [Fact]
    public async Task DeepSeekPrefixAdapter_PreSkipsGifBytesAndUrls_WithoutHttp400()
    {
        Assert.True(DeepSeekPrefixAdapter.IsGifBytes("GIF89a\x01\x00"u8));
        Assert.True(DeepSeekPrefixAdapter.IsGifBytes("GIF87a\x01\x00"u8));
        Assert.False(DeepSeekPrefixAdapter.IsGifBytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]));

        int requestCount = 0;
        string? capturedBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            requestCount++;
            capturedBody = await req.Content!.ReadAsStringAsync();
            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"好。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_cache_hit_tokens\":0}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.deepseek.com") };
        using var adapter = new DeepSeekPrefixAdapter(new DeepSeekPrefixOptions
        {
            ActorModel = "deepseek-v4-flash",
            EnableImageDownload = false
        }, http);

        var stage = new StagePayload(
            Tier0aWorldBytes: "world",
            Tier0bActorBytes: "actor",
            Tier1aEpochLedgerBytes: string.Empty,
            Tier1bHistory: ImmutableArray<CanonicalMessage>.Empty,
            CurrentUserPureMessage: new CanonicalMessage("user", "[动画表情]\n\n"),
            Tier2EphemeralTailStage: string.Empty,
            PinSlotKey: "slot",
            ImageUrls: ["data:image/gif;base64,R0lGODlhAQABAIAAAAUEBAAAACwAAAAAAQABAAACAkQBADs=", "https://example.com/sticker.gif"]);

        var chunks = new List<ActorStreamChunk>();
        await foreach (var c in adapter.StreamPureActorAsync(stage, new ActorGenerationOptions(64, 0.7f, 0.9f), CancellationToken.None))
        {
            chunks.Add(c);
        }

        Assert.Equal(1, requestCount);
        Assert.NotNull(capturedBody);
        Assert.DoesNotContain("image_url", capturedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IgnoredBotQqIds_TagsBotInContext_NeverReplies_AndSupportsPerGroupScoping()
    {
        using var dir = new TempWorkspaceDir("oss_bots");
        var clock = new MutableTestClock(Afternoon1500Cst);
        var spyGw = new SpyGateway("嗯，听见了。");
        var (sessions, dagStore, cepackStore, db) = await CreateWorkbenchStackAsync(dir, clock, spyGw);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            EnableCloudPlanner = true,
            IgnoredBotQqIds = ["300000001", "700000003:300000002"]
        };
        var oneBot = CreateOneBotGateway(obOpts, sessions, dagStore, cepackStore, db, clock, spyGw);
        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        // Global ignored bot @mentions Chihiro in group 700000001 -> silent, 0 LLM calls, stored with [Bot] tag
        OneBotProcessingResult bot1 = await oneBot.ProcessInboundEventAsync(
            MakeGroupMsg("700000001", "300000001", "测试群友丁", "bm1", "[CQ:at,qq=900000001] 千寻你觉得呢"));
        Assert.True(bot1.ActiveSilence);
        Assert.Equal("ignored_group_bot", bot1.BlockReason);
        Assert.Equal(0, spyGw.StreamCalls);
        Assert.Equal(0, spyGw.PreCortexCalls);
        Assert.Empty(sent);

        // Verify stored DAG envelope has [测试群友丁[Bot]]
        SessionStateResponse ignoredSession = sessions.GetSessionState(bot1.SessionId!.Value);
        TurnEnvelope? env = dagStore.GetEnvelope(dagStore.GetNode(ignoredSession.HeadNodeId)!.EnvelopeId);
        Assert.Contains("[测试群友丁[Bot]]", env!.Spans[0].Text, StringComparison.Ordinal);

        // Per-group ignored bot in 700000003 -> silent
        OneBotProcessingResult bot2 = await oneBot.ProcessInboundEventAsync(
            MakeGroupMsg("700000003", "300000002", "测试群友戊", "bm2", "[CQ:at,qq=900000001] ⏳ 已跑 3 分钟"));
        Assert.True(bot2.ActiveSilence);
        Assert.Equal("ignored_group_bot", bot2.BlockReason);

        // Same QQ in a DIFFERENT group 700000002 is NOT scoped-ignored -> normal @bot reply succeeds
        OneBotProcessingResult otherGroup = await oneBot.ProcessInboundEventAsync(
            MakeGroupMsg("700000002", "300000002", "测试群友戊", "bm3", "[CQ:at,qq=900000001] 在吗"));
        Assert.False(otherGroup.ActiveSilence);
        Assert.Single(sent);
    }

    [Fact]
    public void HonorificContagion_SanitizesStrayDaren_AndVoiceLinterFlagsIt()
    {
        IReadOnlyList<string> b1 = CqMessageNormalizer.FormatOutboundBubbles("测试群友丁大人说得是，这局确实难打。", maxBubbles: 2, stripStageBrackets: true);
        Assert.Equal("测试群友丁说得是，这局确实难打。", string.Join("", b1));

        IReadOnlyList<string> b2 = CqMessageNormalizer.FormatOutboundBubbles("老大人吩咐过，大人小孩都要照顾好。", maxBubbles: 2, stripStageBrackets: true);
        Assert.Equal("老大人吩咐过，大人小孩都要照顾好。", string.Join("", b2));

        IReadOnlyList<string> b3 = CqMessageNormalizer.FormatOutboundBubbles("大人，您慢慢歇着。", maxBubbles: 2, stripStageBrackets: true);
        Assert.Equal("阁下，您慢慢歇着。", string.Join("", b3));

        var linter = new VoiceCraftLinter();
        VoiceLintResult bad = linter.Lint(new VoiceLintInput("测试群友丁大人早安。", EngineMode.Companion, ChannelScope.SocialGroup, ActivePovActorId: "chihiro"));
        Assert.Contains(bad.Violations, v => v.Category == VoiceLintCategory.CharacterVoiceRuleViolation);

        VoiceLintResult ok = linter.Lint(new VoiceLintInput("老大人刚才来过城东老宅。", EngineMode.Companion, ChannelScope.SocialGroup, ActivePovActorId: "chihiro"));
        Assert.DoesNotContain(ok.Violations, v => v.Category == VoiceLintCategory.CharacterVoiceRuleViolation);
    }

    [Fact]
    public async Task OneBotPoke_TriggersFlusterAndTextReply_WithRateLimitsAndBotFiltering()
    {
        // Event detector check
        var detected = CompanionEventDetector.DetectEvents("[动作: 轻轻戳了戳千寻]", isGroup: false);
        Assert.Contains(detected, d => d.Spec.Name == "poke_touch" && d.Spec.Deltas[CompanionDimensions.Fluster] > 0);

        using var dir = new TempWorkspaceDir("oss_poke");
        var clock = new MutableTestClock(Afternoon1500Cst);
        var spyGw = new SpyGateway("请小心些，别突然碰我的手背。");
        var (sessions, dagStore, cepackStore, db) = await CreateWorkbenchStackAsync(dir, clock, spyGw);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            EnableCloudPlanner = true,
            EnablePokeReaction = true,
            GroupBurstMaxReplies = 10,
            GroupPokeUserCooldownSeconds = 600.0,
            GroupPokeWindowSeconds = 1800.0,
            GroupPokeWindowMaxReplies = 3,
            IgnoredBotQqIds = ["300000001"]
        };
        var oneBot = CreateOneBotGateway(obOpts, sessions, dagStore, cepackStore, db, clock, spyGw);
        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        // 1. Private poke targeting bot -> replies cleanly
        OneBotProcessingResult privPoke = await oneBot.ProcessInboundEventAsync(MakePokeNotice("100000001", "900000001", null));
        Assert.False(privPoke.ActiveSilence);
        Assert.Single(sent);

        // 2. Group poke targeting someone else -> ignored
        OneBotProcessingResult otherTarget = await oneBot.ProcessInboundEventAsync(MakePokeNotice("10001", "999999", "700000003"));
        Assert.Equal("ignored_event", otherTarget.BlockReason);

        // 3. Group poke from ignored bot -> ignored
        OneBotProcessingResult botPoke = await oneBot.ProcessInboundEventAsync(MakePokeNotice("300000001", "900000001", "700000003"));
        Assert.Equal("ignored_group_bot_poke", botPoke.BlockReason);

        // 4. Group poke by user A -> allowed (1/3 in 30m)
        OneBotProcessingResult g1 = await oneBot.ProcessInboundEventAsync(MakePokeNotice("20001", "900000001", "700000003"));
        Assert.False(g1.ActiveSilence);
        Assert.Equal(2, sent.Count);

        // 5. Same user A pokes again 30s later (< 10m cooldown) -> rate limited
        clock.Advance(30);
        OneBotProcessingResult g1Dup = await oneBot.ProcessInboundEventAsync(MakePokeNotice("20001", "900000001", "700000003"));
        Assert.True(g1Dup.BlockedByRateLimit);
        Assert.Equal("poke_rate_limited", g1Dup.BlockReason);

        // 6. Users B and C poke -> allowed (2/3, 3/3 in 30m), then User D -> blocked by 30m group cap!
        clock.Advance(30);
        Assert.False((await oneBot.ProcessInboundEventAsync(MakePokeNotice("20002", "900000001", "700000003"))).ActiveSilence);
        clock.Advance(30);
        Assert.False((await oneBot.ProcessInboundEventAsync(MakePokeNotice("20003", "900000001", "700000003"))).ActiveSilence);
        clock.Advance(30);
        OneBotProcessingResult g4Cap = await oneBot.ProcessInboundEventAsync(MakePokeNotice("20004", "900000001", "700000003"));
        Assert.True(g4Cap.BlockedByRateLimit);
        Assert.Equal("poke_rate_limited", g4Cap.BlockReason);
        Assert.Equal(4, sent.Count);
    }

    private static async Task<(WorkbenchSessionService Sessions, TimelineDagStore DagStore, CepackStore CepackStore, SqliteSingleWriterActor Db)>
        CreateWorkbenchStackAsync(TempWorkspaceDir dir, MutableTestClock clock, IModelGateway gateway)
    {
        var db = new SqliteSingleWriterActor(dir.FilePath("b1.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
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
        var metered = new UsageMeteringModelGateway(gateway, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);
        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions { DatabasePath = dir.FilePath("b1.db") };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        return (sessions, dagStore, cepackStore, db);
    }

    private static OneBotGatewayService CreateOneBotGateway(
        OneBotOptions obOpts,
        WorkbenchSessionService sessions,
        TimelineDagStore dagStore,
        CepackStore cepackStore,
        SqliteSingleWriterActor db,
        MutableTestClock clock,
        IModelGateway gateway)
    {
        var tokenizer = new CompositeTokenCounter();
        var metered = new UsageMeteringModelGateway(gateway, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var cloudPlanner = new CloudGroupAirPlanner(metered, clock, "deepseek-v4-flash", "千寻", temperature: 0.42f, maxWindowSize: 28);
        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        return new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);
    }

    private static JsonElement MakeGroupMsg(string groupId, string userId, string name, string msgId, string raw)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            post_type = "message",
            message_type = "group",
            group_id = long.Parse(groupId),
            user_id = long.Parse(userId),
            message_id = msgId,
            raw_message = raw,
            sender = new { card = name, nickname = name }
        }));
        return doc.RootElement.Clone();
    }

    private static JsonElement MakePokeNotice(string userId, string targetId, string? groupId)
    {
        object payload = groupId is null
            ? new { post_type = "notice", notice_type = "notify", sub_type = "poke", user_id = long.Parse(userId), target_id = long.Parse(targetId) }
            : new { post_type = "notice", notice_type = "notify", sub_type = "poke", user_id = long.Parse(userId), target_id = long.Parse(targetId), group_id = long.Parse(groupId) };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        return doc.RootElement.Clone();
    }

    private static int CountAuditEvents(SqliteSingleWriterActor db, string eventKind)
    {
        using var conn = db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM onebot_audit_log WHERE event_kind = @k;";
        cmd.Parameters.AddWithValue("@k", eventKind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    private sealed class SpyGateway(string replyText) : IModelGateway
    {
        public int StreamCalls { get; private set; }
        public int PreCortexCalls { get; private set; }

        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload stage,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            StreamCalls++;
            await Task.Yield();
            yield return new ActorStreamChunk(
                DeltaText: replyText,
                IsCompleted: true,
                PromptTokens: 200,
                CachedPromptTokens: 160,
                CompletionTokens: 12,
                FinishReason: "stop",
                ResolvedModelName: "deepseek-v4-flash");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
        {
            PreCortexCalls++;
            return Task.FromResult("""{"action":"wait","reason":"test_wait"}""");
        }

        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.Deserialize<TSchema>("""{"action":"wait","reason":"test_wait"}""")!);

        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct) => Task.CompletedTask;
    }
}
