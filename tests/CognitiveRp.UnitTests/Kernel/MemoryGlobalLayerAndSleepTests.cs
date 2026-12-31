using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Drivers.Theatre;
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
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Nrem;
using CognitiveRp.SleepDirector.Rem;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class MemoryGlobalLayerAndSleepTests
{
    private const double BaseWallTs = 1798500000.0;

    [Fact]
    public void GroupMemorySanitizer_StripsBotLinesAndNicknameSuffixes_AndGuardsFacts()
    {
        string raw = """
            [云端签到官 [Bot]] 今日运势：大吉
            [测试成员甲（示例签名）] 我平时更喜欢喝无糖乌龙茶
            [测试成员乙(测试状态)] 今晚去吃火锅吗
            """;

        string sanitized = WorkbenchSessionService.SanitizeGroupMemoryUserTurn(raw);
        Assert.DoesNotContain("[Bot]", sanitized);
        Assert.DoesNotContain("今日运势", sanitized);
        Assert.DoesNotContain("示例签名", sanitized);
        Assert.Contains("[测试成员甲] 我平时更喜欢喝无糖乌龙茶", sanitized);
        Assert.Contains("[测试成员乙] 今晚去吃火锅吗", sanitized);

        // Bot-only turn produces empty string
        Assert.Equal(string.Empty, WorkbenchSessionService.SanitizeGroupMemoryUserTurn("[测试Bot [Bot]] 签到成功"));

        // Guard rejects anonymous / subjectless / Bot noise facts
        Assert.False(WorkbenchSessionService.ValidateExtractedGroupFact("对方今天心情不错", ["对方"], false, out _));
        Assert.False(WorkbenchSessionService.ValidateExtractedGroupFact("群友说晚上吃面", ["群友"], false, out _));
        Assert.False(WorkbenchSessionService.ValidateExtractedGroupFact("测试成员甲今日运势大吉", ["测试成员甲"], false, out _));

        // Guard routes ephemeral chatter to short-term episode instead of permanent fact
        Assert.True(WorkbenchSessionService.ValidateExtractedGroupFact("测试成员乙刚才准备去睡午觉", ["测试成员乙"], false, out bool ephemeralRoute));
        Assert.True(ephemeralRoute);

        // Guard accepts durable named speaker fact
        Assert.True(WorkbenchSessionService.ValidateExtractedGroupFact("测试成员甲喜欢喝无糖乌龙茶", ["测试成员甲", "乌龙茶"], false, out bool durableRoute));
        Assert.False(durableRoute);
    }

    [Fact]
    public async Task StaticTextEmbedder_LoadsRealM2V1Weights_DeduplicatesNearDuplicates_AndRestoresBackupVectors()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string weightsPath = Path.Combine(repoRoot, "data", "m2v_bge_zh_256.bin");
        Assert.True(File.Exists(weightsPath), $"Expected distilled M2V1 weights at {weightsPath}");

        var m2vEmbedder = new StaticTextEmbedder(weightsPath);
        Assert.True(m2vEmbedder.HasModel2VecWeights);
        Assert.True(m2vEmbedder.Model2VecVocabSize > 10_000);

        static float Cosine(IStaticTextEmbedder emb, string a, string b)
        {
            Span<float> va = stackalloc float[StaticTextEmbedder.EmbeddingDim];
            Span<float> vb = stackalloc float[StaticTextEmbedder.EmbeddingDim];
            emb.Embed256Float(a, va);
            emb.Embed256Float(b, vb);
            float dot = 0f;
            for (int i = 0; i < StaticTextEmbedder.EmbeddingDim; i++) dot += va[i] * vb[i];
            return dot;
        }

        float dupSim = Cosine(m2vEmbedder, "示例用户正在准备考试", "示例用户认真准备考试");
        float paraSim = Cosine(m2vEmbedder, "准备考雅思出国留学", "在备考托福英语考试");
        float unrelSim = Cosine(m2vEmbedder, "今晚想吃一碗热腾腾的牛肉面", "服务器内存占用超过五百兆");

        Assert.True(dupSim >= 0.88f, $"Expected near-duplicate cosine >= 0.88, got {dupSim:F4}");
        Assert.True(paraSim >= 0.55f, $"Expected paraphrase cosine >= 0.55, got {paraSim:F4}");
        Assert.True(unrelSim < 0.25f, $"Expected unrelated cosine < 0.25, got {unrelSim:F4}");

        // Non-destructive re-embed + backup + restore round-trip + near-duplicate dedup
        using var dir = new TempWorkspaceDir("oss_reembed");
        var db = new SqliteSingleWriterActor(dir.FilePath("reembed.db"));
        var dag = new TimelineDagStore(db);
        await dag.InitializeAndLoadAsync();

        Guid sid = Guid.NewGuid();
        await dag.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, BaseWallTs);
        uint head = dag.GetActiveBranchRef(sid)!.HeadNodeId;

        var legacyEmbedder = new StaticTextEmbedder();
        Half[] legacyVec1 = new Half[StaticTextEmbedder.EmbeddingDim];
        Half[] legacyVec2 = new Half[StaticTextEmbedder.EmbeddingDim];
        legacyEmbedder.Embed256("示例用户正在准备考试", legacyVec1);
        legacyEmbedder.Embed256("示例用户认真准备考试", legacyVec2);

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:toefl_1", head, null, [head], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.85f),
            "示例用户正在准备考试", ["示例用户"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 1, 0.85f, [.. legacyVec1]));

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:toefl_2", head, null, [head], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.85f),
            "示例用户认真准备考试", ["示例用户"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 2, 0.90f, [.. legacyVec2]));

        var reembedRes = await dag.ReembedActiveMemoriesAsync(m2vEmbedder, BaseWallTs + 10);
        Assert.Equal(2, reembedRes.FactsReembedded);
        Assert.Equal(2, reembedRes.VectorsBackedUp);

        // Verify vector changed from legacy to M2V1
        var afterReembed = dag.GetVisible<LifecycleFactRow>(head).First(f => f.LogicalKey == "fact:h:toefl_1");
        Assert.NotEqual(legacyVec1[0], afterReembed.StaticSemVec256[0]);

        // Verify near-duplicate dedup soft-retires the lower-support duplicate
        var dedupRes = await dag.DeduplicateNearDuplicateFactsAsync(head, 0.88f);
        Assert.Equal(1, dedupRes.RetiredDuplicates);
        Assert.Contains("fact:h:toefl_1", dedupRes.RetiredLogicalKeys);
        Assert.Single(dag.GetVisible<LifecycleFactRow>(head));

        // Verify restore brings back original backed-up legacy vectors without loss
        var restoreRes = await dag.RestoreBackedUpVectorsAsync();
        Assert.Equal(2, restoreRes.RestoredCount);
        var afterRestore = dag.GetVisible<LifecycleFactRow>(head).First(f => f.LogicalKey == "fact:h:toefl_2");
        Assert.Equal(legacyVec2[0], afterRestore.StaticSemVec256[0]);

        await db.DisposeAsync();
    }

    [Fact]
    public async Task GlobalSharedLayer_MergesSingleCopyRules_AndEnforcesZeroPrivateLeakageIntoGroup()
    {
        using var dir = new TempWorkspaceDir("oss_global");
        var db = new SqliteSingleWriterActor(dir.FilePath("global.db"));
        var dag = new TimelineDagStore(db);
        await dag.InitializeAndLoadAsync();
        var globalStore = new SqliteGlobalSharedMemoryStore(db);
        await globalStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        // Hard invariant: promise & nudge are strictly forbidden in global_ledger_rules
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await globalStore.UpsertGlobalRuleAsync("promise", "private", "偷偷答应的私聊约定", ApprovalStatus.Approved, BaseWallTs));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await globalStore.UpsertGlobalRuleAsync("nudge", "private", "私聊小心思", ApprovalStatus.Approved, BaseWallTs));

        // Single-copy global taboo + group/private air_lessons
        await globalStore.UpsertGlobalRuleAsync("taboo", "both", "绝不称呼阁下为大人", ApprovalStatus.Approved, BaseWallTs);
        await globalStore.UpsertGlobalRuleAsync("air_lesson", "group", "群友互相点名时先旁听", ApprovalStatus.Approved, BaseWallTs);
        await globalStore.UpsertGlobalRuleAsync("air_lesson", "private", "私聊不连发追问", ApprovalStatus.Approved, BaseWallTs);

        // Default whitelist MUST be empty
        Assert.Empty(globalStore.ListWhitelistedFacts());

        var clock = new MutableTestClock(BaseWallTs);
        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenCounter = new CompositeTokenCounter();
        var stageAssembler = new StageAssembler(tokenCounter);
        var gateway = new CapturingMockGateway();
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dag);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);
        var ledger = new CompanionLedgerService(dag, clock, globalStore);
        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dag, dag, dag, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dag, cepackStore);
        var theatre = new TheatreDriver(dag, dag, cepackStore, clock, gateway);

        var sessions = new WorkbenchSessionService(
            dag, cepackStore, retrieval, stageAssembler, gateway, cueBus, embedder,
            preCortex, dpo, companion, theatre, clock,
            options: new WorkbenchOptions { DatabasePath = dir.FilePath("global.db") },
            globalSharedStore: globalStore);

        var privSess = await sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));
        var grpSess = await sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));

        // Seed private-only secrets in private session: promise, nudge, episode, and un-whitelisted fact
        const string SecretPromiseToken = "PRIV_SECRET_PROMISE_991";
        const string SecretNudgeToken = "PRIV_SECRET_NUDGE_882";
        const string SecretFactToken = "PRIV_SECRET_FACT_773";
        const string PublicSafeFactToken = "主人平时喜欢喝示例花茶_PUBLIC_SAFE_664";

        await ledger.AddPromiseAsync(privSess.HeadNodeId, $"记得提醒{SecretPromiseToken}", now: BaseWallTs);
        await ledger.AddNudgeAsync(privSess.HeadNodeId, $"想聊聊{SecretNudgeToken}", minGapHours: 0, now: BaseWallTs);

        Half[] vecSecret = new Half[StaticTextEmbedder.EmbeddingDim];
        Half[] vecPublic = new Half[StaticTextEmbedder.EmbeddingDim];
        embedder.Embed256(SecretFactToken, vecSecret);
        embedder.Embed256(PublicSafeFactToken, vecPublic);

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:priv_secret", privSess.HeadNodeId, null, [privSess.HeadNodeId], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.95f),
            $"主人有一个秘密密码叫{SecretFactToken}", ["主人"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 2, 0.95f, [.. vecSecret]));

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:priv_public_candidate", privSess.HeadNodeId, null, [privSess.HeadNodeId], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.95f),
            PublicSafeFactToken, ["主人", "示例花茶"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 2, 0.95f, [.. vecPublic]));

        // Verify global rules are visible in BOTH sessions without storing duplicate per-session rows
        var grpLedger = ledger.SelectActiveForPrompt(grpSess.HeadNodeId, ChannelScope.SocialGroup, now: BaseWallTs);
        Assert.Contains(grpLedger.Taboos, t => t.Content.Contains("绝不称呼阁下为大人"));
        Assert.Contains(grpLedger.AirLessons, a => a.Content.Contains("群友互相点名时先旁听"));
        Assert.Empty(grpLedger.Promises);
        Assert.Empty(grpLedger.Nudges);

        var privLedger = ledger.SelectActiveForPrompt(privSess.HeadNodeId, ChannelScope.Private, now: BaseWallTs);
        Assert.Contains(privLedger.Taboos, t => t.Content.Contains("绝不称呼阁下为大人"));
        Assert.Contains(privLedger.AirLessons, a => a.Content.Contains("私聊不连发追问"));

        // Execute a group turn asking about private topics -> ZERO private leakage allowed in system/Tier2/memory blocks!
        await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            grpSess.SessionId,
            "[路人甲] 千寻，主人有什么秘密约定、小心思、秘密密码，或者平时喜欢喝示例花茶吗？",
            ChannelScope: ChannelScope.SocialGroup,
            IsOwner: false,
            AirGatePreApproved: true,
            AutoCommitAssistantTurn: true));

        string groupPromptBeforeWhitelist = SerializeStagePayload(gateway.LastPayload!);
        Assert.DoesNotContain(SecretPromiseToken, groupPromptBeforeWhitelist);
        Assert.DoesNotContain(SecretNudgeToken, groupPromptBeforeWhitelist);
        Assert.DoesNotContain(SecretFactToken, groupPromptBeforeWhitelist);
        Assert.DoesNotContain(PublicSafeFactToken, groupPromptBeforeWhitelist);

        // Now explicitly opt-in ONLY PublicSafeFactToken into owner_public_fact_whitelist
        await globalStore.UpsertWhitelistedFactAsync(
            "fact:h:priv_public_candidate",
            privSess.SessionId,
            "chihiro",
            PublicSafeFactToken,
            ["主人", "示例花茶"],
            enabled: true,
            nowTs: BaseWallTs + 5);
        retrieval.InvalidateCache();

        await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            grpSess.SessionId,
            "[路人甲] 千寻，主人平时喜欢喝什么茶？示例花茶吗？",
            ChannelScope: ChannelScope.SocialGroup,
            IsOwner: false,
            AirGatePreApproved: true,
            AutoCommitAssistantTurn: true));

        string groupPromptAfterWhitelist = SerializeStagePayload(gateway.LastPayload!);
        Assert.Contains("示例花茶_PUBLIC_SAFE_664", groupPromptAfterWhitelist);
        Assert.DoesNotContain(SecretPromiseToken, groupPromptAfterWhitelist);
        Assert.DoesNotContain(SecretNudgeToken, groupPromptAfterWhitelist);
        Assert.DoesNotContain(SecretFactToken, groupPromptAfterWhitelist);

        // Remove from whitelist -> immediately disappears from group prompt again
        await globalStore.RemoveWhitelistedFactAsync("fact:h:priv_public_candidate");
        retrieval.InvalidateCache();

        await sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            grpSess.SessionId,
            "[路人乙] 千寻再说说示例花茶吧",
            ChannelScope: ChannelScope.SocialGroup,
            IsOwner: false,
            AirGatePreApproved: true,
            AutoCommitAssistantTurn: true));

        string groupPromptAfterRemove = SerializeStagePayload(gateway.LastPayload!);
        Assert.DoesNotContain(PublicSafeFactToken, groupPromptAfterRemove);

        await db.DisposeAsync();
    }

    [Fact]
    public async Task SleepOrchestrator_UsesLiveGatewayUnderNightlyCap_AndNremMergesDuplicateFacts()
    {
        using var dir = new TempWorkspaceDir("oss_sleep");
        var db = new SqliteSingleWriterActor(dir.FilePath("sleep.db"));
        var dag = new TimelineDagStore(db);
        await dag.InitializeAndLoadAsync();
        var cepack = new CepackStore(db);
        await cepack.InitializeAndLoadAsync();

        Guid sid = Guid.NewGuid();
        await dag.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, BaseWallTs);
        uint head = dag.GetActiveBranchRef(sid)!.HeadNodeId;

        // Seed 2 identical-vector LifecycleFactRows + 2 linked episodes for REM LLM distillation
        var emb = new StaticTextEmbedder();
        Half[] vecDup = new Half[StaticTextEmbedder.EmbeddingDim];
        emb.Embed256("示例用户喜欢下雨天喝热茶", vecDup);

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:dup_a", head, null, [head], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.80f),
            "示例用户喜欢下雨天喝热茶", ["示例用户", "热茶"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 1, 0.80f, [.. vecDup]));

        await dag.AppendAsync(new LifecycleFactRow(
            0, "fact:h:dup_b", head, null, [head], "chihiro", ["user", "chihiro"],
            new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.85f),
            "示例用户下雨天总爱泡热茶", ["示例用户", "热茶"], null, ImmutableArray<string>.Empty,
            LifecycleStateView.Current, 1, 0.85f, [.. vecDup]));

        var remGateway = new RemMockGateway();
        var orchestrator = new SleepOrchestrator(tokenCounter: new CompositeTokenCounter());
        var res = await orchestrator.RunSleepCycleAsync(
            dag,
            dag,
            cepack,
            new SleepRunRequest(sid, "chihiro", head, head, BaseWallTs + 3600),
            new SleepRunOptions(MaxTokensPerRun: 6_000, PersistProposals: true, RunDpoRedaction: false),
            db,
            gateway: remGateway);

        // NREM merged the duplicate facts into 1 reinforced fact (SupportCount == 2)
        var survivingFacts = dag.GetVisible<LifecycleFactRow>(head);
        Assert.Single(survivingFacts);
        Assert.True(survivingFacts[0].SupportCount >= 2);
        Assert.True(res.TokensConsumed <= 6_000);

        // Verify REM pending-draft backpressure cap (8 pending drafts -> 0 new drafts)
        for (int i = 0; i < 8; i++)
        {
            await dag.AppendAsync(new IfThenScriptRow(
                0, $"if_then:h:cap_{i}", head, null, [head], "chihiro", "user",
                $"线索{i}", $"状态{i}", $"微动作{i}", [head],
                ScriptLifecycle.Candidate, ApprovalStatus.PendingApproval, 0));
        }

        var remSynth = new RemInsightSynthesizer(new CompositeTokenCounter());
        var capped = await remSynth.SynthesizeAsync(dag, dag, head, head, new RemSynthesisOptions(MaxPendingDraftsPerSession: 8), gateway: remGateway);
        Assert.Empty(capped.Drafts);

        await db.DisposeAsync();
    }


    private static string SerializeStagePayload(StagePayload payload)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(payload.Tier0aWorldBytes);
        sb.AppendLine(payload.Tier0bActorBytes ?? string.Empty);
        sb.AppendLine(payload.Tier1aEpochLedgerBytes);
        sb.AppendLine(payload.Tier2EphemeralTailStage);
        return sb.ToString();
    }

    private sealed class CapturingMockGateway : IModelGateway
    {
        public StagePayload? LastPayload { get; private set; }

        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload payload,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastPayload = payload;
            await Task.Yield();
            yield return new ActorStreamChunk("……嗯，我知道了。", true, 100, 80, 12, "stop", "mock-capture");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct = default) =>
            Task.FromResult("{\"facts\":[],\"episodes\":[]}");

        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct = default) =>
            Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<TSchema>("{}")!);

        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class RemMockGateway : IModelGateway
    {
        public int PreCortexCalls { get; private set; }

        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload payload,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new ActorStreamChunk("ok", true, 10, 0, 2, "stop", "mock-rem");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct = default)
        {
            PreCortexCalls++;
            return Task.FromResult("{\"drafts\":[{\"pairIndex\":0,\"ifCue\":\"下雨天对方提到喝茶\",\"thenState\":\"对方想要安静陪伴\",\"bias\":\"轻声附和一句热茶，不追问\"}]}");
        }

        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct = default) =>
            Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<TSchema>("{}")!);

        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
