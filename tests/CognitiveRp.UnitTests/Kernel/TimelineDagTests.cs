using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Storage;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class TimelineDagTests
{
    private static TurnEnvelope MakeEnvelope(string id, uint nodeId, string text, double wallTs)
        => new(
            EnvelopeId: id,
            NodeId: nodeId,
            SceneId: "scene_1",
            SpeakerId: "user",
            PresentCast: ["user", "chihiro"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            Spans: [new ChannelSpan("s1", ChannelKind.PublicSpeech, text, ["user", "chihiro"], ImmutableArray<string>.Empty)],
            WallTs: wallTs,
            SceneTs: wallTs);

    [Fact]
    public async Task BranchSwitchAndSwipeIsolation_ProduceZeroGhostRows_AndPersistPolymorphicCowRecords()
    {
        using var tmp = new TempWorkspaceDir("dag_cow");
        var dbPath = tmp.FilePath("engine.db");
        await using var actor = new SqliteSingleWriterActor(dbPath);
        var store = new TimelineDagStore(actor);
        await store.InitializeAndLoadAsync();

        var sessionId = Guid.NewGuid();
        var t0 = 1_700_000_000.0;
        var root = await store.CreateSessionAsync(sessionId, "chihiro", EngineMode.NarrativeRp, t0);

        // Turn 1 on main branch
        var n1 = await store.CommitTurnAsync(
            sessionId, EngineMode.NarrativeRp, t0 + 60, t0 + 60, "hall",
            MakeEnvelope("env1", 0, "hello", t0 + 60),
            ImmutableDictionary<string, float>.Empty.Add("warmth", 4f));

        // Hold EphemeralSwipe draft -> MUST NOT appear in visible rows or branch head
        var swipeDraft = store.HoldEphemeralSwipe(sessionId, n1.NodeId, "ephemeral draft");
        Assert.Single(store.GetEphemeralSwipes(sessionId, n1.NodeId));
        Assert.Equal(n1.NodeId, store.GetActiveBranch(sessionId)!.HeadNodeId);

        // Append ESK on main after Turn 1
        var eskMain = TestDataFactory.MakeEsk(0, "esk:h:main0000000001", n1.NodeId, "chihiro", ["chihiro", "user"], "Main branch teacup.");
        await store.AppendAsync(eskMain);

        // Fork alt branch from root (before n1) -> zero ghost rows from n1
        var altBranch = await store.ForkBranchAsync(sessionId, "alt", root.HeadNodeId, checkout: true);
        Assert.Empty(store.GetVisible<SensoryEskRow>(altBranch.HeadNodeId));

        var nAlt = await store.CommitTurnAsync(
            sessionId, EngineMode.NarrativeRp, t0 + 120, t0 + 120, "garden",
            MakeEnvelope("env_alt", 0, "garden walk", t0 + 120),
            ImmutableDictionary<string, float>.Empty);

        // Write polymorphic CoW rows on alt branch: Spatial + DyadicBelief + Arc + OffScreenClock + StoryletReadiness + Ledger
        await store.AppendAsync(new SceneSpatialFrameRow(
            0, "scene_spatial:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "Closed tea room",
            [new ActorEmbodimentState("chihiro", "window", PostureKind.Seated, null, "teacup", null)],
            ImmutableDictionary<string, ProximityBand>.Empty.Add("chihiro|user", ProximityBand.Conversational),
            [new FocalPropState("cup1", "White Cup", "chihiro", "hot")]));

        await store.AppendAsync(new DyadicBeliefFrameRow(
            0, "dyadic_belief:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "chihiro", "user", "user hid the key", SecondOrderStance.PretendUnaware, 0.9f, "keep peace", ["esk:h:main00000001"]));

        await store.AppendAsync(new CharacterArcStateRow(
            0, "arc_state:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "chihiro", "user", "phase_1", ImmutableDictionary<string, float>.Empty.Add("warmth", 58f),
            [nAlt.NodeId], false, ApprovalStatus.Approved));

        await store.AppendAsync(new OffScreenClockRow(
            0, "offscreen_clock:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "clock_rain", "city", 2, 4, 300, t0 + 120, "storylet_flood", ["wet shoes"]));

        await store.AppendAsync(new StoryletReadinessRow(
            0, "storylet_ready:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "beat_1", 0.85f, nAlt.NodeId));

        await store.AppendAsync(ProspectiveLedgerRow.Create(
            0, "ledger:h:001", nAlt.NodeId, null, [nAlt.NodeId],
            "promise", "private", "bring tea tomorrow", "pending", ApprovalStatus.AutoLowRisk, t0 + 120, 0, 86400, 7200));

        // Promote swipe on main branch without touching alt branch
        await store.CheckoutBranchAsync(sessionId, "main");
        Assert.Empty(store.GetVisible<SceneSpatialFrameRow>(n1.NodeId));
        Assert.Single(store.GetVisible<SensoryEskRow>(n1.NodeId));

        var promotedNode = await store.PromoteSwipeAsync(sessionId, n1.NodeId, swipeDraft.DraftId, EngineMode.NarrativeRp, t0 + 180, t0 + 180, "hall");
        Assert.Equal(CommitState.Committed, promotedNode.CommitState);

        // Reload from SQLite in a fresh store to prove polymorphic CoW persistence round-trip
        await using var actor2 = new SqliteSingleWriterActor(dbPath);
        var reloaded = new TimelineDagStore(actor2);
        await reloaded.InitializeAndLoadAsync();

        var altChecked = await reloaded.CheckoutBranchAsync(sessionId, "alt");
        Assert.Empty(reloaded.GetVisible<SensoryEskRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<SceneSpatialFrameRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<DyadicBeliefFrameRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<CharacterArcStateRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<OffScreenClockRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<StoryletReadinessRow>(altChecked.HeadNodeId));
        Assert.Single(reloaded.GetVisible<ProspectiveLedgerRow>(altChecked.HeadNodeId));
    }

    [Fact]
    public async Task CheckpointReplay_Across35Turns_ReconstructsConsistentState()
    {
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sessionId = Guid.NewGuid();
        double t0 = 1_700_000_000.0;
        await store.CreateSessionAsync(sessionId, "chihiro", EngineMode.Companion, t0);

        uint lastNode = 0;
        for (int i = 1; i <= 35; i++)
        {
            var delta = i == 10
                ? ImmutableDictionary<string, float>.Empty.Add("warmth", 10f)
                : ImmutableDictionary<string, float>.Empty;
            var node = await store.CommitTurnAsync(
                sessionId,
                EngineMode.Companion,
                t0 + i * 300.0,
                null,
                "room",
                MakeEnvelope($"e_{i}", 0, $"msg {i}", t0 + i * 300.0),
                delta);
            lastNode = node.NodeId;
        }

        var state = store.ReconstructStateAt(lastNode);
        Assert.True(state.ContainsKey("warmth"));
        Assert.InRange(state["warmth"], 57.5f, 70.0f);
    }
}
