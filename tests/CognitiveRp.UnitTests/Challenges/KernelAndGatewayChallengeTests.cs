using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.ModelGateway.Tokenizers;
using Xunit;

namespace CognitiveRp.UnitTests.Challenges;

public sealed class KernelAndGatewayChallengeTests
{
    [Fact]
    public void TurnEnvelopeParser_RejectsInterleavedQuoteAndParen_PreventingThoughtLeakIntoPublicSpeech()
    {
        var result = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "alice",
            PresentCast: ["alice", "bob"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("alice", "bob"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "\"（内心：绝密情报\"）"));

        Assert.Equal(ParseStatus.RequiresUserConfirmation, result.Status);
    }

    [Theory]
    [InlineData("“内心：秘密”")]
    [InlineData("……内心：秘密")]
    [InlineData("——内心：秘密")]
    [InlineData("真的吗？内心：秘密")]
    [InlineData("别动！内心：秘密")]
    public void TurnEnvelopeParser_RejectsBareMentalPrefixAfterChineseQuotesAndPunctuation(string text)
    {
        var result = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "alice",
            PresentCast: ["alice", "bob"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("alice", "bob"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: text));

        Assert.Equal(ParseStatus.RequiresUserConfirmation, result.Status);
    }

    [Fact]
    public void TurnEnvelopeParser_DetectsUnknownWhisperAndParsesWhisperAfterChinesePunctuation()
    {
        var unknownResult = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "alice",
            PresentCast: ["alice", "bob", "carol"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("alice", "bob", "carol"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "她说，@UnknownActor：秘密"));

        Assert.Equal(ParseStatus.RequiresUserConfirmation, unknownResult.Status);

        var whisperResult = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "alice",
            PresentCast: ["alice", "bob", "carol"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("alice", "bob", "carol"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "她说，@bob：秘密"));

        Assert.Equal(ParseStatus.Ok, whisperResult.Status);
        Assert.NotNull(whisperResult.Envelope);
        Assert.Contains(whisperResult.Envelope!.Spans, s =>
            s.Channel == ChannelKind.Whisper &&
            s.AudienceScope.Contains("bob") &&
            !s.AudienceScope.Contains("carol"));
    }

    [Fact]
    public void PovFirewall_AdmitWithEmptyViewers_StillRequiresRowInVisibleRowBitmap()
    {
        var altBranchPublicRow = new LifecycleFactRow(
            RowId: 99,
            LogicalKey: "fact:h:alt_public",
            BornNodeId: 50,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: [50u],
            OwnerPov: "alice",
            AudienceScope: [PovFirewall.PublicWorldAudience],
            SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 1f),
            FactText: "Alt branch public event",
            Entities: ImmutableArray<string>.Empty,
            SupersedesKey: null,
            ContradictsKeys: ImmutableArray<string>.Empty,
            StateView: LifecycleStateView.Current,
            SupportCount: 1,
            Confidence: 1f,
            StaticSemVec256: ImmutableArray<Half>.Empty);

        bool admitted = PovFirewall.Admit(
            altBranchPublicRow,
            ImmutableArray<string>.Empty,
            ImmutableRowBitmap.Empty,
            ["alice"]);

        Assert.False(admitted);
    }

    [Fact]
    public async Task SqliteSingleWriterActor_FlushAndCheckpoint_ReleasesReadOnlyPooledHandlesOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var tmp = new TempWorkspaceDir("challenge_sqlite_pool");
        var dbPath = tmp.FilePath("pool_release.db");

        await using var actor = new SqliteSingleWriterActor(dbPath);
        var store = new TimelineDagStore(actor);
        await store.InitializeAndLoadAsync(); // Opens and disposes a pooled ReadOnly connection

        await store.CreateSessionAsync(Guid.NewGuid(), "chihiro", EngineMode.Companion, 1_700_000_000);
        await actor.FlushAndCheckpointAsync();

        // Without disposing actor yet, file handles must be released after FlushAndCheckpointAsync
        using var exclusive = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.CanWrite);
    }

    [Fact]
    public async Task TimelineDagStore_ConcurrentCommitsOnSameSession_PersistLatestHeadInSqlite()
    {
        using var tmp = new TempWorkspaceDir("challenge_dag_race");
        var dbPath = tmp.FilePath("concurrent_branch.db");
        var sid = Guid.NewGuid();
        uint memHead;
        int memTurnCount;

        await using (var actor = new SqliteSingleWriterActor(dbPath))
        {
            var store = new TimelineDagStore(actor);
            await store.InitializeAndLoadAsync();
            await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, 1_700_000_000);

            var tasks = Enumerable.Range(1, 30).Select(i => Task.Run(async () =>
            {
                var env = new TurnEnvelope(
                    $"env_{i}", 0, "room", "user", ["user", "chihiro"],
                    ImmutableDictionary<string, string>.Empty,
                    [new ChannelSpan("s", ChannelKind.PublicSpeech, $"turn {i}", ["user", "chihiro"], ImmutableArray<string>.Empty)],
                    1_700_000_000 + i, 1_700_000_000 + i);
                await store.CommitTurnAsync(sid, EngineMode.Companion, 1_700_000_000 + i, null, "room", env, ImmutableDictionary<string, float>.Empty);
            })).ToArray();

            await Task.WhenAll(tasks);

            var branch = store.GetActiveBranch(sid)!;
            memHead = branch.HeadNodeId;
            memTurnCount = branch.TurnCount;
            await actor.FlushAndCheckpointAsync();
        }

        await using var reloadActor = new SqliteSingleWriterActor(dbPath);
        var reloaded = new TimelineDagStore(reloadActor);
        await reloaded.InitializeAndLoadAsync();
        var diskBranch = reloaded.GetActiveBranch(sid)!;

        Assert.Equal(memHead, diskBranch.HeadNodeId);
        Assert.Equal(memTurnCount, diskBranch.TurnCount);
    }

    [Fact]
    public async Task TimelineDagStore_CrossBranchRetire_IsolatesRetirementPerBranch()
    {
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.NarrativeRp, 1_700_000_000);

        await store.AppendAsync(TestDataFactory.MakeEsk(
            0, "esk:h:shared_ancestor", root.HeadNodeId, "chihiro", ["chihiro", "user"], "Ancestor teacup."));

        await store.ForkBranchAsync(sid, "b1", root.HeadNodeId, checkout: true);
        var b1Turn = await store.CommitTurnAsync(
            sid, EngineMode.NarrativeRp, 1_700_000_010, 1_700_000_010, "s",
            new TurnEnvelope("eb1", 0, "s", "user", ["user"], ImmutableDictionary<string, string>.Empty, ImmutableArray<ChannelSpan>.Empty, 1_700_000_010, 1_700_000_010),
            ImmutableDictionary<string, float>.Empty, branchName: "b1");

        await store.ForkBranchAsync(sid, "b2", root.HeadNodeId, checkout: true);
        var b2Turn = await store.CommitTurnAsync(
            sid, EngineMode.NarrativeRp, 1_700_000_020, 1_700_000_020, "s",
            new TurnEnvelope("eb2", 0, "s", "user", ["user"], ImmutableDictionary<string, string>.Empty, ImmutableArray<ChannelSpan>.Empty, 1_700_000_020, 1_700_000_020),
            ImmutableDictionary<string, float>.Empty, branchName: "b2");

        await store.RetireAsync("esk:h:shared_ancestor", b2Turn.NodeId);
        Assert.Empty(store.GetVisible<SensoryEskRow>(b2Turn.NodeId));
        Assert.Single(store.GetVisible<SensoryEskRow>(b1Turn.NodeId));

        // Branch b1 must still be able to independently retire the ancestor row on b1
        await store.RetireAsync("esk:h:shared_ancestor", b1Turn.NodeId);
        Assert.Empty(store.GetVisible<SensoryEskRow>(b1Turn.NodeId));
    }

    [Fact]
    public void StageAssembler_DoubleNewlineBpeMerge_DoesNotBreakBoundarySentinelVerification()
    {
        string qwenLikeTokenizerJson = JsonSerializer.Serialize(new
        {
            normalizer = new { type = "NFC" },
            pre_tokenizer = new { type = "ByteLevel", add_prefix_space = false },
            added_tokens = new[]
            {
                new { id = 100, content = "<|stage_context|>", special = true }
            },
            model = new
            {
                type = "BPE",
                vocab = new Dictionary<string, int>
                {
                    ["h"] = 0,
                    ["i"] = 1,
                    ["hi"] = 2,
                    ["-"] = 3,
                    ["---"] = 4,
                    ["Ċ"] = 5,
                    ["ĊĊ"] = 6,
                    ["ĊĊĊĊ"] = 7,
                    ["<|stage_context|>"] = 100
                },
                merges = new[] { "h i", "Ċ Ċ", "ĊĊ ĊĊ", "- -", "-- -" }
            }
        });

        var bpe = HfBpeTokenizer.FromJson(qwenLikeTokenizerJson);
        var assembler = new StageAssembler(bpe);
        var result = assembler.Assemble(new StageAssemblyInput(
            "s1", "chihiro", null, EngineMode.NarrativeRp, false,
            "world", "actor", "", ImmutableArray<CanonicalMessage>.Empty, "hi"));

        Assert.True(result.BoundarySentinelVerified);
    }

    [Fact]
    public void StageAssembler_ShadowWarmup_DoesNotDuplicateEpochInWarmupOrLeakIntoLiveTurn()
    {
        var assembler = new StageAssembler(new CompositeTokenCounter());
        var hist47 = Enumerable.Range(1, 47)
            .Select(i => new CanonicalMessage("user", $"turn {i}"))
            .ToImmutableArray();

        var res = assembler.Assemble(new StageAssemblyInput(
            "s1", "chihiro", null, EngineMode.NarrativeRp, false,
            "WORLD", "ACTOR", "EPOCH0", hist47, "turn 48"));

        Assert.True(res.ShadowWarmupTriggered);
        Assert.NotNull(res.ShadowWarmupPayload);

        // Warmup payload should contain the [Epoch#...] entry exactly once, not duplicated via Tier1a + EpochShadowSummaryBytes
        string warmupTier1a = string.IsNullOrEmpty(res.ShadowWarmupPayload!.EpochShadowSummaryBytes)
            ? res.ShadowWarmupPayload.Tier1aEpochLedgerBytes
            : string.Concat(res.ShadowWarmupPayload.Tier1aEpochLedgerBytes, "\n\n", res.ShadowWarmupPayload.EpochShadowSummaryBytes);
        int epochCount = CountOccurrences(warmupTier1a, "[Epoch#");
        Assert.Equal(1, epochCount);

        // Live turn 48 payload (pre-rollover) must NOT mutate Tier1a with shadow summary yet
        Assert.Null(res.Payload.EpochShadowSummaryBytes);
        Assert.Equal("EPOCH0", res.Payload.Tier1aEpochLedgerBytes);
    }

    [Fact]
    public void StageAssembler_TwoMessagePerTurnHistory_StillTriggersShadowWarmupBeforeRollover()
    {
        var assembler = new StageAssembler(new CompositeTokenCounter());
        // Standard 2-messages-per-turn history at turn 23 -> 46 messages right before rollover at 48
        var hist46 = Enumerable.Range(1, 23)
            .SelectMany(i => new[]
            {
                new CanonicalMessage("user", $"u{i}"),
                new CanonicalMessage("assistant", $"a{i}", "chihiro")
            })
            .ToImmutableArray();

        var res = assembler.Assemble(new StageAssemblyInput(
            "s1", "chihiro", null, EngineMode.NarrativeRp, false,
            "WORLD", "ACTOR", "EPOCH0", hist46, "u24"));

        Assert.True(res.ShadowWarmupTriggered);
        Assert.NotNull(res.ShadowWarmupPayload);
    }

    [Fact]
    public void CepackCompiler_CharxWithUtf8BomCardJson_CompilesCleanly()
    {
        byte[] charxBomBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var ce = zip.CreateEntry("card.json");
                // Default Encoding.UTF8 emits UTF-8 BOM (0xEF 0xBB 0xBF)
                using var w = new StreamWriter(ce.Open(), Encoding.UTF8);
                w.Write("{\"data\":{\"name\":\"BomTest\"}}");
            }
            charxBomBytes = ms.ToArray();
        }

        var compiled = CepackCompiler.CompileFromCharxBytes(charxBomBytes);
        Assert.Equal("BomTest", compiled.Name);
    }

    [Fact]
    public async Task LlamaCppSlotAdapter_CancelledWaiterOnBusySlot_DoesNotPoisonSlotKeyMapOrSkipErase()
    {
        var handler = new SlotIsolationStubHandler();
        using var httpClient = new HttpClient(handler);
        using var adapter = new LlamaCppSlotAdapter(new LlamaCppSlotOptions
        {
            BaseUrl = new Uri("http://127.0.0.1:18080"),
            ActorSlotIds = [0],
            PreCortexSlotId = 1,
            LoraAdapterIdMap = new Dictionary<string, int> { ["loraA"] = 1, ["loraB"] = 2 }
        }, httpClient);

        static StagePayload MakeStage(string pinKey, string loraId) => new(
            "world", "actor", "epoch", ImmutableArray<CanonicalMessage>.Empty,
            new CanonicalMessage("user", "hi\n\n"), "---", pinKey, ActiveLoraAdapterId: loraId);

        // Hold slot 0 busy while Actor A is streaming
        await using var enumA = adapter.StreamPureActorAsync(
            MakeStage("s1:A:loraA", "loraA"),
            new ActorGenerationOptions(),
            CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumA.MoveNextAsync());

        // Actor B attempts to acquire busy slot 0 and cancels while waiting for slotLock
        using var cancelCts = new CancellationTokenSource(40);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in adapter.StreamPureActorAsync(
                MakeStage("s1:B:loraB", "loraB"),
                new ActorGenerationOptions(),
                cancelCts.Token))
            {
            }
        });

        // Finish Actor A
        while (await enumA.MoveNextAsync()) { }

        // Retry Actor B -> slot 0 still holds Actor A's LoRA/KV state, so it MUST erase!
        int erasesBefore = adapter.EraseCount;
        await foreach (var _ in adapter.StreamPureActorAsync(
            MakeStage("s1:B:loraB", "loraB"),
            new ActorGenerationOptions(),
            CancellationToken.None))
        {
        }

        Assert.Equal(erasesBefore + 1, adapter.EraseCount);
    }

    private static int CountOccurrences(string text, string sub)
    {
        int count = 0;
        int idx = 0;
        while ((idx = text.IndexOf(sub, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += sub.Length;
        }
        return count;
    }

    private sealed class SlotIsolationStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            if (path.Contains("action=erase", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id_slot":0,"n_erased":64}""", Encoding.UTF8, "application/json")
                });
            }

            var sse =
                "data: {\"id\":\"1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"}}]}\n\n" +
                "data: {\"id\":\"1\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}\n\n" +
                "data: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        }
    }
}
