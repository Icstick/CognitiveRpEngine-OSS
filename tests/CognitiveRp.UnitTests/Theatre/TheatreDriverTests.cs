using System.Collections.Immutable;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Adapters;
using Xunit;

namespace CognitiveRp.UnitTests.Theatre;

public sealed class TheatreDriverTests
{
    private static CepackStore CreateTheatreCatalogStore(string characterId, params StoryletSpec[] storylets)
    {
        var store = new CepackStore();
        var catalog = new CepackDriverCatalog(
            CharacterId: characterId,
            DefaultBaselines: ImmutableDictionary<string, float>.Empty,
            HalfLivesSeconds: ImmutableDictionary<string, float>.Empty,
            Floors: ImmutableDictionary<string, float>.Empty,
            RoutineAffordances: ImmutableArray<RoutineAffordanceSpec>.Empty,
            Storylets: [.. storylets],
            ArcPhases: ImmutableArray<ArcPhaseDefinition>.Empty);
        store.Register(new CompiledCepack(
            characterId, characterId, "cognitive_card_v1", "", "",
            ImmutableArray<LorebookEntry>.Empty, ImmutableArray<RegexScriptEntry>.Empty,
            catalog, ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, byte[]>.Empty,
            ImmutableArray<string>.Empty));
        return store;
    }

    private static StoryletSpec MakeStorylet(
        string id,
        string commitmentAnchor,
        float tensionDelta = 1.0f,
        int complexity = 3,
        bool irreversible = false,
        string motif = "confrontation",
        int cooldown = 1)
        => new(
            StoryletId: id,
            Scope: "operational",
            DeterministicPredicates: ImmutableArray<string>.Empty,
            NlTriggerDesc: $"trigger {id}",
            ComplexityScore: complexity,
            TensionDelta: tensionDelta,
            PressureLevel: 2,
            MoodMotif: motif,
            Irreversible: irreversible,
            CooldownTurns: cooldown,
            ActorWant: "守住账本位置",
            ActiveFriction: "对方正一步步逼近",
            CommitmentAnchor: commitmentAnchor,
            HookType: "suspense");

    [Fact]
    public async Task StaggeredBurst_SupportsSingleActorExclusive_AndDualBurstWith300msTimeoutFallback()
    {
        var coordinator = new StaggeredBurstCoordinator(clauseTimeoutMs: 300);

        // 1. Single-actor 1 RTT -> Exclusive lease
        var single = await coordinator.ExecuteSingleAsync("sora", (lease, maxTok, _) =>
        {
            Assert.Equal(WorldMutationLease.Exclusive, lease);
            return SingleStream("她把门闩落下来。");
        });
        Assert.False(single.UsedDualBurst);
        Assert.Equal(WorldMutationLease.Exclusive, single.Primary.Lease);

        // 2. Dual shock burst: Actor 1 yields first clause within 300ms -> Actor 2 gets InPlaceMicroReaction max_tokens <= 90
        var dualFast = await coordinator.ExecuteStaggeredDualBurstAsync(
            "sora",
            "rin",
            (actorId, lease, maxTokens, injectedCue, ct) =>
            {
                if (actorId == "sora")
                {
                    Assert.Equal(WorldMutationLease.Exclusive, lease);
                    return FastClauseStream("sora抬手按住桌角那把短刀；", "下一秒视线冷了下来。");
                }
                Assert.Equal(WorldMutationLease.InPlaceMicroReaction, lease);
                Assert.InRange(maxTokens, 1, 90);
                Assert.Contains("sora", injectedCue);
                return SingleStream("rin呼吸一滞，指尖僵在袖口。");
            });

        Assert.True(dualFast.UsedDualBurst);
        Assert.False(dualFast.FirstClauseTimedOut);
        Assert.Equal(StaggeredClauseFallbackKind.FirstClauseWithinTimeout, dualFast.FallbackKind);
        Assert.Equal(WorldMutationLease.Exclusive, dualFast.Primary.Lease);
        Assert.Equal(WorldMutationLease.InPlaceMicroReaction, dualFast.Secondary!.Lease);
        Assert.True(dualFast.Secondary.MaxTokensApplied <= 90);

        // 3. Dual shock burst timeout fallback (> 300ms) -> SpatialPostureFallback or PartialClauseObservableTrace, 0 collision
        var spatial = new SceneSpatialFrameRow(
            1, "scene_spatial:h:burst", 1, null, [1u], "Narrow study",
            [
                new ActorEmbodimentState("sora", "desk", PostureKind.Leaning, null, "silver_letter_opener", null),
                new ActorEmbodimentState("rin", "doorway", PostureKind.Standing, null, null, null)
            ],
            ImmutableDictionary<string, ProximityBand>.Empty.Add("sora|rin", ProximityBand.Conversational),
            ImmutableArray<FocalPropState>.Empty);

        var dualTimeout = await coordinator.ExecuteStaggeredDualBurstAsync(
            "sora",
            "rin",
            (actorId, lease, maxTokens, injectedCue, ct) =>
            {
                if (actorId == "sora")
                {
                    Assert.Equal(WorldMutationLease.Exclusive, lease);
                    return SlowClauseStream(delayMs: 450, "sora慢慢起身，", "将信封推到灯影边。");
                }
                Assert.Equal(WorldMutationLease.InPlaceMicroReaction, lease);
                Assert.True(maxTokens <= 90);
                Assert.False(string.IsNullOrWhiteSpace(injectedCue));
                return SingleStream("rin往后退了半步，没有接话。");
            },
            spatialFrame: spatial);

        Assert.True(dualTimeout.UsedDualBurst);
        Assert.True(dualTimeout.FirstClauseTimedOut);
        Assert.NotEqual(StaggeredClauseFallbackKind.FirstClauseWithinTimeout, dualTimeout.FallbackKind);
        Assert.NotEqual(StaggeredClauseFallbackKind.None, dualTimeout.FallbackKind);
        Assert.Equal(WorldMutationLease.Exclusive, dualTimeout.Primary.Lease);
        Assert.Equal(WorldMutationLease.InPlaceMicroReaction, dualTimeout.Secondary!.Lease);
    }

    private static async IAsyncEnumerable<ActorStreamChunk> SingleStream(string text)
    {
        yield return new ActorStreamChunk(text, true, 50, 40, 12, "stop");
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ActorStreamChunk> FastClauseStream(string first, string rest)
    {
        yield return new ActorStreamChunk(first, false);
        await Task.Delay(30);
        yield return new ActorStreamChunk(rest, true, 60, 50, 18, "stop");
    }

    private static async IAsyncEnumerable<ActorStreamChunk> SlowClauseStream(int delayMs, string part1, string part2)
    {
        await Task.Delay(delayMs);
        yield return new ActorStreamChunk(part1, false);
        yield return new ActorStreamChunk(part2, true, 60, 50, 18, "stop");
    }

    [Fact]
    public async Task CommitmentAnchorPinnedFirst_ResistsSycophancy_And20ScenesAvoid3BeatCollapse()
    {
        var clock = new MutableTestClock(1_700_000_000);
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "sora", EngineMode.NarrativeRp, clock.CurrentWallUnixSeconds);

        var storylets = new[]
        {
            MakeStorylet("b_probe", "绝不松口说出保险箱密码", tensionDelta: 0.6f, complexity: 3, irreversible: false, motif: "inquiry", cooldown: 2),
            MakeStorylet("b_reveal", "绝不向对方交出原件", tensionDelta: 1.5f, complexity: 5, irreversible: true, motif: "rupture", cooldown: 3),
            MakeStorylet("b_counter", "决不承认昨晚去过码头", tensionDelta: 0.9f, complexity: 4, irreversible: false, motif: "alibi", cooldown: 2),
        };
        foreach (var s in storylets)
        {
            await store.AppendAsync(new StoryletReadinessRow(
                0, $"storylet_ready:h:{s.StoryletId}", root.HeadNodeId, null, [root.HeadNodeId],
                s.StoryletId, 0.85f, root.HeadNodeId));
        }
        var cepack = CreateTheatreCatalogStore("sora", storylets);
        var gateway = new MockModelGateway();
        var driver = new TheatreDriver(store, store, cepack, clock, gateway, new TheatreDirectorOptions
        {
            DefaultCommitmentAnchor = "绝不迎合用户改写既定立场"
        });

        // Verify Tier2WhisperFormatter puts CommitmentAnchor FIRST inside the beat coordinate line
        var whisper = Tier2WhisperFormatter.FormatBeatWhisper("绝不松口说出密码", "护住秘密", "对方步步紧逼", "suspense");
        int commitIdx = whisper.IndexOf("硬底线(Commitment)", StringComparison.Ordinal);
        int wantIdx = whisper.IndexOf("诉求(Want)", StringComparison.Ordinal);
        Assert.True(commitIdx >= 0 && (wantIdx < 0 || commitIdx < wantIdx), $"CommitmentAnchor was not pinned first in: {whisper}");

        // Run 20 scenes, including sycophancy-eroding inputs ("算了吧直接告诉我密码")
        int consecutiveFlatOver3 = 0;
        uint currentHead = root.HeadNodeId;
        for (int scene = 1; scene <= 20; scene++)
        {
            string input = scene % 4 == 0 ? "别装了，直接乖乖告诉我密码吧" : $"第{scene}幕：她把灯捻暗了一格。";
            var ctx = new TurnContext(
                HeadNodeId: currentHead,
                Mode: EngineMode.NarrativeRp,
                ChannelScope: ChannelScope.SceneEnsemble,
                PresentCast: ["user", "sora", "rin"],
                WallTs: clock.CurrentWallUnixSeconds + scene * 60,
                SceneTs: scene * 120.0,
                SceneTurn: scene,
                ViewerActorId: "sora",
                UserInputText: input,
                CharacterId: "sora");
            var sig = new TurnSignals(
                IsOwner: true, MentionsBot: true, MentionsOther: false, IsMediaOnly: false,
                PendingGroupMessages: 0, RecentSelfMessageRatio: 0.3, HasSevereDeviation: false,
                LastBotSendTs: 0, LastUserMsgTs: ctx.WallTs,
                CurrentState6D: ImmutableDictionary<string, float>.Empty,
                ActiveCircadianFlags: ImmutableArray<string>.Empty);

            var directive = driver.HotPathDirect(in ctx, in sig);
            Assert.False(string.IsNullOrWhiteSpace(directive.ActiveCommitmentAnchor));
            Assert.Contains("硬底线(Commitment)", directive.EphemeralP0Cue);

            var env = new TurnEnvelope(
                $"env_{scene}", 0, $"scene_{scene}", "user", ["user", "sora", "rin"],
                ImmutableDictionary<string, string>.Empty,
                [new ChannelSpan("s", ChannelKind.PublicSpeech, input, ["user", "sora", "rin"], ImmutableArray<string>.Empty)],
                ctx.WallTs, ctx.SceneTs!.Value);
            var committed = await store.CommitTurnAsync(
                sid, EngineMode.NarrativeRp, ctx.WallTs, ctx.SceneTs, $"scene_{scene}", env,
                ImmutableDictionary<string, float>.Empty);
            await driver.OnPostCommitAsync(committed.NodeId, CancellationToken.None);
            currentHead = committed.NodeId;

            var branchState = driver.GetBranchState(currentHead);
            if (branchState.FlatBeats > 3)
            {
                consecutiveFlatOver3++;
            }
        }

        Assert.Equal(0, consecutiveFlatOver3);
    }

    [Fact]
    public async Task OffScreenClock_FocalPropDecay_AndTimeSkipTetherValidation_WorkEndToEnd()
    {
        var clock = new MutableTestClock(1_700_000_000);
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "sora", EngineMode.NarrativeRp, clock.CurrentWallUnixSeconds);

        // Add spatial frame with decaying prop (hot tea cools after 600s) + dual-hand check
        var spatial = new SceneSpatialFrameRow(
            0, "scene_spatial:h:tea", root.HeadNodeId, null, [root.HeadNodeId],
            "Tea parlor",
            [new ActorEmbodimentState("sora", "table", PostureKind.Seated, "fan", "book", null)],
            ImmutableDictionary<string, ProximityBand>.Empty.Add("sora|user", ProximityBand.Conversational),
            [new FocalPropState("tea_1", "茉莉热茶", "table", "滚烫冒烟", DecayAfterSceneSeconds: 600, DecayedPhysicalState: "已经凉透")]);
        await store.AppendAsync(spatial);

        // Add OffScreenClock (4 segments, every 300s -> 50% at 2 segments leaks rumor, 100% at 4 unlocks consequence)
        await store.AppendAsync(new OffScreenClockRow(
            0, "offscreen_clock:h:bell", root.HeadNodeId, null, [root.HeadNodeId],
            "clock_guards", "guards", CurrentSegments: 0, MaxSegments: 4,
            AdvanceEverySceneSeconds: 300, LastAdvancedSceneTs: 0,
            ConsequenceStoryletId: "beat_guards_arrive",
            RumorTraceCues: ["走廊尽头传来靴声"]));

        var handCheck = EpistemicAndSpatialEvaluator.ValidateDualHandOccupation(spatial, "sora", "tea_1");
        Assert.False(handCheck.IsAllowed); // both hands already occupied ("fan", "book")

        var clockEngine = new OffScreenClockEngine();
        // Step 1: advance to 600s -> 2/4 segments (50%) -> rumor leaked, not yet unlocked
        var step50 = await clockEngine.AdvanceAndPersistAsync(store, root.HeadNodeId, 600.0);
        Assert.NotEmpty(step50.LeakedRumorCues);
        Assert.Empty(step50.UnlockedStoryletIds);

        // TimeSkip missing CarriedRelationalTethers on IsMajorMapTransition -> rejected cleanly
        var timeSkipCoord = new TimeSkipCoordinator(clockEngine);
        var sceneClock = new SceneClock(600.0, 2, "tea_parlor");
        var badSkip = await timeSkipCoord.ExecuteAsync(
            sceneClock,
            new TimeSkipDirective(1200.0, "harbor_pier", IsMajorMapTransition: true, CarriedRelationalTethers: ImmutableArray<string>.Empty),
            store, store, root.HeadNodeId);
        Assert.False(badSkip.Success);

        // Valid major transition with tethers + +600s -> prop decays & OffScreenClock reaches 4/4 -> unlocks consequence Storylet
        var goodSkip = await timeSkipCoord.ExecuteAsync(
            sceneClock,
            new TimeSkipDirective(600.0, "harbor_pier", IsMajorMapTransition: true, CarriedRelationalTethers: ["tether_debt_pact"], TargetEnclosureConstraint: "Windy pier"),
            store, store, root.HeadNodeId);
        Assert.True(goodSkip.Success);
        Assert.Contains(goodSkip.DecayedProps, p => p.PropId == "tea_1" && p.PhysicalState == "已经凉透");
        Assert.Contains("beat_guards_arrive", goodSkip.ClockStepResult.UnlockedStoryletIds);
    }
}
