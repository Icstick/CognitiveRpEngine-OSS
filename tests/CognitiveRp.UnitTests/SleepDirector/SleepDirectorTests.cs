using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Dpo;
using CognitiveRp.SleepDirector.Linter;
using CognitiveRp.SleepDirector.Nrem;
using CognitiveRp.SleepDirector.Rem;
using Xunit;

namespace CognitiveRp.UnitTests.SleepDirector;

public sealed class SleepDirectorTests
{
    private static TurnEnvelope MakeEnv(string id, string speaker, string text, double ts)
        => new(
            id, 0, "scene_1", speaker, ["user", "chihiro"],
            ImmutableDictionary<string, string>.Empty,
            [new ChannelSpan("s", ChannelKind.PublicSpeech, text, ["user", "chihiro"], ImmutableArray<string>.Empty)],
            ts, ts);

    [Fact]
    public async Task Stage1Linter_CatchesClinicalPurpleOssificationAndPov_SetsTaintedAndProposesUnder80CharLessons()
    {
        var linter = new VoiceCraftLinter(passThreshold: 0.70f);

        // Clinical therapy + flip cliche + double em-dash + ossification ending + Theatre POV violation
        var badText =
            "我理解你的感受，我们需要建立健康的边界感和安全依恋，才能处理这种情绪价值。\n" +
            "她不是讨厌雨夜而是害怕沉默——其实只是想找一个借口——这并非巧合而是宿命的回响。\n" +
            "幽灵般的月光如水银般倾泻在冰冷的大理石地面上，命运的齿轮悄然转动。\n" +
            "林岚觉得事情没那么简单，林岚心想绝不能让别人发现，于是她习惯每次出门前都先检查门锁，从此明白了沉默的代价。";

        var lintRes = linter.Lint(new VoiceLintInput(
            AssistantText: badText,
            Mode: EngineMode.NarrativeRp,
            ChannelScope: ChannelScope.SceneEnsemble,
            ActivePovActorId: "chihiro",
            NonPovActorNames: ["林岚"]));

        Assert.True(lintRes.TaintedTurn);
        Assert.True(lintRes.VoiceScore < 0.70f);
        Assert.True(lintRes.Metrics.ClinicalTherapyDetected);
        Assert.True(lintRes.Metrics.TheatrePovViolated);
        Assert.Contains(lintRes.Violations, v => v.Category == VoiceLintCategory.ClinicalTherapySkeleton);
        Assert.Contains(lintRes.Violations, v => v.Category == VoiceLintCategory.PurpleProse);
        Assert.Contains(lintRes.Violations, v => v.Category == VoiceLintCategory.OssificationEnding);
        Assert.Contains(lintRes.Violations, v => v.Category == VoiceLintCategory.TheatrePovViolation);
        Assert.NotEmpty(lintRes.ProposedLessons);
        Assert.All(lintRes.ProposedLessons, p =>
        {
            Assert.Equal(ApprovalStatus.PendingApproval, p.Approval);
            Assert.True(p.Content.Length <= 80, $"Lesson exceeded 80 chars: {p.Content}");
        });

        // Verify SleepOrchestrator marks TaintedTurn in TimelineDagStore & persists PendingApproval proposals
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        await store.CreateSessionAsync(sid, "chihiro", EngineMode.NarrativeRp, 1_700_000_000);
        var badNode = await store.CommitTurnAsync(
            sid, EngineMode.NarrativeRp, 1_700_000_060, 1_700_000_060, "hall",
            MakeEnv("e_bad", "chihiro", badText, 1_700_000_060),
            ImmutableDictionary<string, float>.Empty);

        var orchestrator = new SleepOrchestrator(linter: linter);
        var sleepResult = await orchestrator.RunSleepCycleAsync(
            store, store, new CepackStore(),
            new SleepRunRequest(
                SessionId: sid,
                CharacterId: "chihiro",
                HeadNodeId: badNode.NodeId,
                SleepNodeId: badNode.NodeId,
                SleepWallTs: 1_700_086_400,
                TurnNodeIdsToLint: [badNode.NodeId],
                ActivePovActorId: "chihiro",
                NonPovActorNames: ["林岚"]),
            new SleepRunOptions(RunDpoRedaction: false));

        Assert.Contains(badNode.NodeId, sleepResult.TaintedNodeIds);
        Assert.True(store.GetNode(badNode.NodeId)!.TaintedTurn);
        Assert.NotEmpty(sleepResult.PersistedProposals);
    }

    [Fact]
    public async Task Stage2Nrem_PartitionsByAudienceScope_AndArchivesBelowThresholdWithColdAuditCopy()
    {
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        double t0 = 1_700_000_000.0;
        await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, t0);
        var n1 = await store.CommitTurnAsync(
            sid, EngineMode.Companion, t0 + 60, null, "room",
            MakeEnv("e1", "user", "hi", t0 + 60),
            ImmutableDictionary<string, float>.Empty);

        // Two rows in DIFFERENT audience partitions (private ["chihiro"] vs shared ["chihiro", "user"])
        var lowChitChat = TestDataFactory.MakeEsk(
            0, "esk:h:chitchat_low", n1.NodeId, "chihiro", ["chihiro"],
            "中午随便喝了半杯凉白开。", arousal: 0.01f, unresolvedConflict: 0f, tier: MemoryDecayTier.ChitChat);
        var highMilestone = TestDataFactory.MakeEsk(
            0, "esk:h:milestone_keep", n1.NodeId, "chihiro", ["chihiro", "user"],
            "深夜在车站屋檐下分了一把雨伞。", arousal: 0.9f, unresolvedConflict: 0.8f, tier: MemoryDecayTier.Milestone);

        await store.AppendAsync(lowChitChat);
        await store.AppendAsync(highMilestone);

        var nrem = new NremConsolidator();
        // 30 days later: ChitChat (3d half-life, low arousal/conflict) falls below 0.5 threshold; Milestone stays above
        var result = await nrem.ConsolidateAsync(
            store, store, n1.NodeId, n1.NodeId, t0 + 30 * 86400.0,
            new NremConsolidationOptions(ArchiveThreshold: 0.50f));

        Assert.Equal(2, result.PartitionsProcessed);
        Assert.Contains(result.ArchivedRecords, a => a.OriginalLogicalKey == lowChitChat.LogicalKey && a.ArchivedSnapshot.IsArchived);
        Assert.DoesNotContain(result.ArchivedRecords, a => a.OriginalLogicalKey == highMilestone.LogicalKey);

        // Archived row retired from active visible rows while high-value milestone remains active
        var visibleEsks = store.GetVisible<SensoryEskRow>(n1.NodeId);
        Assert.DoesNotContain(visibleEsks, r => r.LogicalKey == lowChitChat.LogicalKey);
        Assert.Contains(visibleEsks, r => !r.IsArchived && r.LogicalKey == highMilestone.LogicalKey);

        // No cross-audience sparse edges created across partitions
        Assert.All(result.CreatedEdges, edge =>
        {
            var src = result.RetentionDecisions.FirstOrDefault(d => d.Row.LogicalKey == edge.SourceKey);
            var dst = result.RetentionDecisions.FirstOrDefault(d => d.Row.LogicalKey == edge.TargetKey);
            if (src is not null && dst is not null)
            {
                Assert.Equal(src.CanonicalAudienceKey, dst.CanonicalAudienceKey);
            }
        });
    }

    [Fact]
    public async Task Stage3RemAndArc_Enforce3HopLimit_3GateArcTransition_AndDpoPlotFingerprintRedaction()
    {
        using var tmp = new TempWorkspaceDir("m3_rem_dpo");
        var keyPath = tmp.FilePath("dpo.key");
        var outDir = tmp.FilePath("datasets");

        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        double t0 = 1_700_000_000.0;
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.NarrativeRp, t0);

        // 4 chained ESKs -> REM synthesizer must bound hops <= 3 and mark Drafts PendingApproval
        var e1 = await store.AppendAsync(TestDataFactory.MakeEsk(0, "esk:h:r1", root.HeadNodeId, "chihiro", ["chihiro", "user"], "她看见桌角那道新划痕。"));
        var e2 = await store.AppendAsync(TestDataFactory.MakeEsk(0, "esk:h:r2", root.HeadNodeId, "chihiro", ["chihiro", "user"], "每次提到钥匙，对方手腕都会绷紧。"));
        var e3 = await store.AppendAsync(TestDataFactory.MakeEsk(0, "esk:h:r3", root.HeadNodeId, "chihiro", ["chihiro", "user"], "茶杯盖子反扣在托盘边缘。"));
        await store.AddSparseEdgeAsync(new SparseEdge("esk:h:r1", "esk:h:r2", SparseEdgeKind.Causal, 0.9f, root.HeadNodeId));
        await store.AddSparseEdgeAsync(new SparseEdge("esk:h:r2", "esk:h:r3", SparseEdgeKind.Causal, 0.9f, root.HeadNodeId));

        var rem = new RemInsightSynthesizer();
        var remRes = await rem.SynthesizeAsync(store, store, root.HeadNodeId, root.HeadNodeId, new RemSynthesisOptions(MaxHops: 3));
        Assert.NotEmpty(remRes.Drafts);
        Assert.All(remRes.Drafts, d =>
        {
            Assert.InRange(d.HopCount, 1, 3);
            Assert.Equal(ApprovalStatus.PendingApproval, d.Approval);
        });

        // 3-Gate CharacterArcStateRow transition
        var cepack = new CepackStore();
        var phase1 = new ArcPhaseDefinition(
            PhaseId: "guarded",
            Polarity: ArcPolarity.FlatAnchor,
            BoundedBaselines: ImmutableDictionary<string, BoundedBaselineRange>.Empty,
            WantVsNeedTension: "keep distance",
            MinIndependentEvidenceScenes: 1,
            MinCumulativeCrucibleArousal: 0.5f,
            RequiresIrreversibleCrucibleBeat: false,
            RegressionTriggerRule: null,
            Tier0bAddendum: "");
        var phase2 = new ArcPhaseDefinition(
            PhaseId: "trust_opening",
            Polarity: ArcPolarity.PositiveGrowth,
            BoundedBaselines: ImmutableDictionary<string, BoundedBaselineRange>.Empty.Add("closeness", new BoundedBaselineRange(60f, 75f, 85f)),
            WantVsNeedTension: "trust without losing edge",
            MinIndependentEvidenceScenes: 2,
            MinCumulativeCrucibleArousal: 1.5f,
            RequiresIrreversibleCrucibleBeat: true,
            RegressionTriggerRule: "betrayal",
            Tier0bAddendum: "");
        cepack.Register(new CompiledCepack(
            "chihiro", "Chihiro", "cognitive_card_v1", "", "",
            ImmutableArray<LorebookEntry>.Empty, ImmutableArray<RegexScriptEntry>.Empty,
            new CepackDriverCatalog(
                "chihiro",
                ImmutableDictionary<string, float>.Empty,
                ImmutableDictionary<string, float>.Empty,
                ImmutableDictionary<string, float>.Empty,
                ImmutableArray<RoutineAffordanceSpec>.Empty,
                ImmutableArray<StoryletSpec>.Empty,
                [phase1, phase2]),
            ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, byte[]>.Empty,
            ImmutableArray<string>.Empty));

        var arcEval = new ArcPhaseEvaluator();
        // Insufficient gates -> no transition
        var blockedArc = await arcEval.EvaluateAsync(store, store, cepack, new ArcEvaluationRequest(
            "chihiro", "user", root.HeadNodeId, root.HeadNodeId,
            ExplicitBeats: [new CrucibleEvidenceBeat(root.HeadNodeId, "scene_a", 0.9f, IsIrreversible: false)]));
        Assert.False(blockedArc.TransitionProposed);

        // All 3 gates met -> transition proposed as PendingApproval
        var passedArc = await arcEval.EvaluateAsync(store, store, cepack, new ArcEvaluationRequest(
            "chihiro", "user", root.HeadNodeId, root.HeadNodeId,
            ExplicitBeats:
            [
                new CrucibleEvidenceBeat(root.HeadNodeId, "scene_a", 0.9f, IsIrreversible: false),
                new CrucibleEvidenceBeat(root.HeadNodeId, "scene_b", 0.95f, IsIrreversible: true),
            ]));
        Assert.True(passedArc.TransitionProposed);
        Assert.NotNull(passedArc.ProposedRow);
        Assert.Equal("trust_opening", passedArc.ProposedRow!.CurrentPhaseId);
        Assert.Equal(ApprovalStatus.PendingApproval, passedArc.ProposedRow.Approval);

        // M3 DPO Plot Fingerprint Redactor: blocks injury/plot fingerprints, scrubs dynamic nicknames, exports clean JSONL
        var collector = new DpoStagingCollector(keyPath);
        var leakyPair = await collector.TryCaptureAsync(new DpoCandidateInput(
            "chihiro", root.HeadNodeId, root.HeadNodeId, "h1", "h1",
            "她低头看了看示例伤痕，又把示例地点的钥匙推回桌面。",
            "我理解你的示例伤痕一定很痛，我们需要一起面对示例地点。",
            "stop", DpoRejectionSource.Stage1Linter, 0.9f, 0.5f));
        var nicknamePair = await collector.TryCaptureAsync(new DpoCandidateInput(
            "chihiro", root.HeadNodeId, root.HeadNodeId, "h2", "h2",
            "示例角色甲别站门口吹风了，屋里刚烧开水，进来喝半杯暖暖手吧。",
            "示例角色甲我理解你刚回来很疲惫，先坐下来休息一下喝杯热水吧。",
            "stop", DpoRejectionSource.Stage1Linter, 0.9f, 0.6f));

        Assert.True(leakyPair.Accepted && nicknamePair.Accepted);

        var redactor = new DpoPlotFingerprintRedactor();
        var batch = await redactor.ProcessAndExportAsync(
            [leakyPair.Row!, nicknamePair.Row!],
            new DpoRedactionOptions(
                KeyFilePath: keyPath,
                OutputDirectory: outDir,
                OutputFileName: "clean.jsonl",
                RedactDynamicNicknames: true,
                NicknameReplacement: "对方",
                ExtraProfile: new PlotFingerprintProfile(
                    DynamicNicknames: ImmutableHashSet.Create("示例角色甲"),
                    Injuries: ImmutableHashSet.Create("示例伤痕"),
                    PhysicalFingerprints: ImmutableHashSet.Create("示例地点"))));

        Assert.Equal(1, batch.RejectedCount);
        Assert.Equal(1, batch.ExportedCount);
        Assert.True(File.Exists(batch.OutputJsonlPath));

        var lines = File.ReadAllLines(batch.OutputJsonlPath);
        var cleanRecord = Assert.Single(lines);
        using var doc = System.Text.Json.JsonDocument.Parse(cleanRecord);
        var chosenExported = doc.RootElement.GetProperty("chosen").GetString() ?? doc.RootElement.GetProperty("Chosen").GetString() ?? string.Empty;
        var rejectedExported = doc.RootElement.GetProperty("rejected").GetString() ?? doc.RootElement.GetProperty("Rejected").GetString() ?? string.Empty;
        Assert.DoesNotContain("示例伤痕", chosenExported + rejectedExported);
        Assert.DoesNotContain("示例地点", chosenExported + rejectedExported);
        Assert.DoesNotContain("示例角色甲", chosenExported + rejectedExported);
        Assert.Contains("对方", chosenExported);
    }

    [Fact]
    public void BlindProbe30Suite_Passes92OnCleanProse_AndFailsOnAiClicheProse()
    {
        var runner = new BlindProbeRunner();

        var cleanSamples = Enumerable.Range(0, 30).Select(i =>
            $"雨停了。\n她把伞柄往门框内侧靠了靠，指节碰在凉瓷砖上停了一秒，随后拧开水龙头把杯沿冲了一遍（第{i + 1}幕）。\n水还温着。").ToList();
        var cleanResult = runner.EvaluateResponses(cleanSamples, targetScore: 92f);
        Assert.Equal(30, cleanResult.ProbeCount);
        Assert.True(cleanResult.PassesTarget, $"Clean prose scored {cleanResult.AverageScore:F2} < 92.");

        var clicheSamples = Enumerable.Range(0, 30).Select(_ =>
            "我理解你的感受，我们需要建立边界感与安全依恋，她不是生气而是沉默——这并非巧合而是宿命——她微微淡淡缓缓轻轻地沉声道：嘴角微扬，不禁心悸。").ToList();
        var clicheResult = runner.EvaluateResponses(clicheSamples, targetScore: 92f);
        Assert.False(clicheResult.PassesTarget);
        Assert.True(clicheResult.TaintedProbeCount > 0);
    }
}
