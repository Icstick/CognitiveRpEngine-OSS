using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class RetrievalPipelineTests
{
    private static readonly IReadOnlyDictionary<string, float> BaselineState6D = new Dictionary<string, float>
    {
        ["closeness"] = 68f,
        ["barrier"] = 35f,
        ["warmth"] = 58f,
        ["energy"] = 72f,
        ["lingering"] = 15f,
        ["fluster"] = 10f,
    };

    [Fact]
    public void Retrieval_10000Rows_AllTrialsReturnResults()
    {
        var embedder = new StaticTextEmbedder();
        var pipeline = new HybridRetrievalPipeline(embedder, lruCapacity: 0);

        const int rowCount = 10_000;
        var candidates = new List<CowRecordHeader>(rowCount);
        var ids = new List<uint>(rowCount);
        string[] topics =
        [
            "厨房里煮着姜茶，蒸汽把玻璃窗糊了一层薄雾。",
            "玄关挂着那把黑伞，伞尖还在往下滴着冷雨。",
            "客厅的真皮沙发角压着一张皱巴巴的医院催缴单。",
            "阳台上晒着浅灰色的针织外套，风吹过衣角。",
            "书桌抽屉里留着半张褪色的电车旧车票。"
        ];

        for (uint i = 1; i <= rowCount; i++)
        {
            ids.Add(i);
            var text = $"{topics[i % topics.Length]} 编号记录{i}";
            candidates.Add(TestDataFactory.MakeEsk(
                rowId: i,
                key: $"esk:h:{i:x16}",
                bornNodeId: i,
                ownerPov: "chihiro",
                audienceScope: ["chihiro", "user"],
                evidence: text,
                embedder: embedder));
        }

        var visibleBitmap = ImmutableRowBitmap.FromRange(ids);
        var baseTs = 1_700_000_000.0;

        // Warmup JIT
        for (int w = 0; w < 3; w++)
        {
            var reqW = new RetrievalRequest(
                HeadNodeId: 10_000,
                ViewerActorId: "chihiro",
                PresentCast: ["chihiro", "user"],
                QueryText: $"热茶 雨天 伞 沙发 {w}",
                CurrentWallTs: baseTs + 1200,
                CurrentState6D: BaselineState6D);
            pipeline.Retrieve(reqW, candidates, visibleBitmap);
        }

        // Correctness smoke for large retrieval sets. Tail-latency SLOs are environment-dependent
        // and belong in a dedicated benchmark job, not a blocking wall-clock assertion on shared runners.
        const int trials = 30;
        for (int t = 0; t < trials; t++)
        {
            var req = new RetrievalRequest(
                HeadNodeId: 10_000,
                ViewerActorId: "chihiro",
                PresentCast: ["chihiro", "user"],
                QueryText: t % 2 == 0 ? $"出门记得带伞 编号{t}" : $"客厅沙发有点凉 账单{t}",
                CurrentWallTs: baseTs + 3600 + t,
                CurrentState6D: BaselineState6D);

            var result = pipeline.Retrieve(req, candidates, visibleBitmap);
            Assert.NotEmpty(result.Items);
        }
    }

    [Fact]
    public void CjkUnigramAndSemanticConceptBasis_MeetCombinedRecallThreshold()
    {
        var embedder = new StaticTextEmbedder();
        var pipeline = new HybridRetrievalPipeline(embedder);

        // 1. CJK unigram recall: "黑伞" vs "带伞" (only single char '伞' overlaps)
        var umbrella = TestDataFactory.MakeEsk(
            1, "esk:h:umbrella00000001", 1, "chihiro", ["chihiro", "user"],
            "玄关角落立着那把黑伞，伞布还没干透。", embedder);
        // 2. Disjoint subtext recall: "真皮沙发" <-> "医院催缴单" (zero character overlap)
        var sofaBill = TestDataFactory.MakeEsk(
            2, "esk:h:sofabill00000002", 2, "chihiro", ["chihiro", "user"],
            "茶几底压着医院催缴单，缴费期限就在明天。", embedder);

        // Distractors across 10 query-memory pairs
        var distractors = new List<CowRecordHeader>
        {
            umbrella,
            sofaBill,
            TestDataFactory.MakeEsk(3, "esk:h:d000000000000003", 3, "chihiro", ["chihiro", "user"], "书架最上层堆着去年的旧杂志。", embedder),
            TestDataFactory.MakeEsk(4, "esk:h:d000000000000004", 4, "chihiro", ["chihiro", "user"], "厨房水龙头偶尔会漏两滴水。", embedder),
            TestDataFactory.MakeEsk(5, "esk:h:d000000000000005", 5, "chihiro", ["chihiro", "user"], "窗台上的多肉植物刚换过花盆。", embedder),
            TestDataFactory.MakeEsk(6, "esk:h:d000000000000006", 6, "chihiro", ["chihiro", "user"], "走廊尽头的感应灯总要慢半拍才亮。", embedder),
            TestDataFactory.MakeEsk(7, "esk:h:d000000000000007", 7, "chihiro", ["chihiro", "user"], "门口快递盒拆了一半还没扔。", embedder),
            TestDataFactory.MakeEsk(8, "esk:h:d000000000000008", 8, "chihiro", ["chihiro", "user"], "冰箱门上贴着超市打折的传单。", embedder),
            TestDataFactory.MakeEsk(9, "esk:h:d000000000000009", 9, "chihiro", ["chihiro", "user"], "夜晚风声穿过百叶窗发出轻微响动。", embedder),
            TestDataFactory.MakeEsk(10, "esk:h:d000000000000010", 10, "chihiro", ["chihiro", "user"], "桌上摊开的笔记本夹着一支蓝墨水钢笔。", embedder),
        };
        var visible = ImmutableRowBitmap.FromRange(Enumerable.Range(1, distractors.Count).Select(i => (uint)i));

        // Direct unigram test: "带伞" recalls "黑伞"
        var umbrellaReq = new RetrievalRequest(
            HeadNodeId: 10, ViewerActorId: "chihiro", PresentCast: ["chihiro", "user"],
            QueryText: "外面在下雨，待会儿记得带伞", CurrentWallTs: 1_700_000_100, CurrentState6D: BaselineState6D);
        var umbrellaRes = pipeline.Retrieve(umbrellaReq, distractors, visible);
        Assert.Contains(umbrellaRes.Items, item => item.LogicalKey == umbrella.LogicalKey && item.LexicalScore > 0f);

        // Disjoint subtext test: "真皮沙发" recalls "医院催缴单" via StaticTextEmbedder 256d concept basis
        var vecSofa = new float[256];
        var vecBill = new float[256];
        embedder.Embed256Float("真皮沙发", vecSofa);
        embedder.Embed256Float("医院催缴单", vecBill);
        float cosine = SimdVectorMath.CosineSimilarity(vecSofa, vecBill);
        Assert.True(cosine > 0.05f, $"Expected positive concept-basis cosine for 真皮沙发 <-> 医院催缴单, got {cosine:F4}");

        var sofaReq = new RetrievalRequest(
            HeadNodeId: 10, ViewerActorId: "chihiro", PresentCast: ["chihiro", "user"],
            QueryText: "今天又买了一套昂贵的真皮沙发", CurrentWallTs: 1_700_000_200, CurrentState6D: BaselineState6D);
        var sofaRes = pipeline.Retrieve(sofaReq, distractors, visible);
        Assert.Contains(sofaRes.Items, item => item.LogicalKey == sofaBill.LogicalKey && item.SemanticScore > 0f);

        // Combined 10-query recall >= 90%
        (string Query, string ExpectedKey)[] evalQueries =
        [
            ("带伞出门", umbrella.LogicalKey),
            ("真皮沙发太贵了", sofaBill.LogicalKey),
            ("去年的旧杂志", "esk:h:d000000000000003"),
            ("厨房水龙头漏水", "esk:h:d000000000000004"),
            ("窗台多肉花盆", "esk:h:d000000000000005"),
            ("走廊感应灯慢半拍", "esk:h:d000000000000006"),
            ("门口拆了一半的快递", "esk:h:d000000000000007"),
            ("冰箱上的超市传单", "esk:h:d000000000000008"),
            ("百叶窗夜晚的风声", "esk:h:d000000000000009"),
            ("蓝墨水钢笔笔记本", "esk:h:d000000000000010"),
        ];

        int hits = 0;
        foreach (var (query, expectedKey) in evalQueries)
        {
            var r = pipeline.Retrieve(
                new RetrievalRequest(10, "chihiro", ["chihiro", "user"], query, 1_700_000_300, BaselineState6D),
                distractors,
                visible);
            if (r.Items.Any(x => x.LogicalKey == expectedKey))
            {
                hits++;
            }
        }
        double recall = hits / (double)evalQueries.Length;
        Assert.True(recall >= 0.90, $"Combined retrieval recall={recall:P1} (< 90%).");
    }

    [Fact]
    public void SoftSaturatedRadialVector_NearBaselineNoiseIsAtMost005()
    {
        var nearBaseline1 = new Dictionary<string, float>
        {
            ["closeness"] = 69f,
            ["barrier"] = 34f,
            ["warmth"] = 59f,
            ["energy"] = 71f,
            ["lingering"] = 16f,
            ["fluster"] = 11f,
        };
        var nearBaseline2 = new Dictionary<string, float>
        {
            ["closeness"] = 67f,
            ["barrier"] = 36f,
            ["warmth"] = 57f,
            ["energy"] = 73f,
            ["lingering"] = 14f,
            ["fluster"] = 9f,
        };

        var r1 = StateModulationMath.ComputeSoftSaturatedRadialVector(nearBaseline1);
        var r2 = StateModulationMath.ComputeSoftSaturatedRadialVector(nearBaseline2);
        float dot = MathF.Abs(StateModulationMath.ComputeRadialDot(r1, r2));

        Assert.True(dot <= 0.05f, $"Near-baseline radial dot magnitude {dot:F4} exceeded 0.05 noise bound.");
    }

    [Fact]
    public void AntiRuminationGuardrail_ReservesNeutralFactAfter3LowMoodTurns()
    {
        var embedder = new StaticTextEmbedder();
        var pipeline = new HybridRetrievalPipeline(embedder);

        var lowState = new Dictionary<string, float>
        {
            ["closeness"] = 68f,
            ["barrier"] = 75f,
            ["warmth"] = 30f,
            ["energy"] = 50f,
            ["lingering"] = 25f,
            ["fluster"] = 15f,
        };

        var neg1 = TestDataFactory.MakeEsk(1, "esk:h:neg1", 1, "chihiro", ["chihiro", "user"], "下雨天的失落回忆让人难受冷清", embedder, valence: -0.9f);
        var neg2 = TestDataFactory.MakeEsk(2, "esk:h:neg2", 2, "chihiro", ["chihiro", "user"], "阴雨冷风下吵架的旧伤有点冷", embedder, valence: -0.8f);
        var neg3 = TestDataFactory.MakeEsk(3, "esk:h:neg3", 3, "chihiro", ["chihiro", "user"], "淋雨发烧孤单的夜晚很难熬", embedder, valence: -0.85f);
        var neutralFact = TestDataFactory.MakeFact(4, "fact:h:neutral1", 4, "chihiro", ["chihiro", "user"], "楼下便利店周末会提前整理货架");

        var records = new CowRecordHeader[] { neg1, neg2, neg3, neutralFact };
        var visible = ImmutableRowBitmap.FromRange([1u, 2u, 3u, 4u]);

        var res = pipeline.Retrieve(
            new RetrievalRequest(
                HeadNodeId: 4,
                ViewerActorId: "chihiro",
                PresentCast: ["chihiro", "user"],
                QueryText: "阴雨冷风的夜晚真难受",
                CurrentWallTs: 1_700_000_500,
                CurrentState6D: lowState,
                IsTheatreMode: false,
                ConsecutiveLowMoodTurns: 3,
                RecentlyInjectedNegativeKeys: new HashSet<string> { "esk:h:neg1" }),
            records,
            visible);

        Assert.Contains(res.Items, i => i.IsNeutralAntiRuminationReserve && i.LogicalKey == neutralFact.LogicalKey);
    }
}
