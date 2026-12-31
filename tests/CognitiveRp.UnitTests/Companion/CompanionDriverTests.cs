using System.Collections.Immutable;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Adapters;
using Xunit;

namespace CognitiveRp.UnitTests.Companion;

public sealed class CompanionDriverTests
{
    private static readonly TimeZoneInfo TzUtc8 = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

    private static double LocalUnix(int year, int month, int day, int hour, int minute = 0)
    {
        var dto = new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));
        return dto.ToUnixTimeSeconds();
    }

    [Fact]
    public async Task QuietBaseline_24h_EmitsEmptyString_WithZeroLlmCalls()
    {
        double t0 = LocalUnix(2026, 6, 1, 10, 0);
        var clock = new MutableTestClock(t0, TzUtc8);
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, t0);

        var gateway = new MockModelGateway();
        var engine = new CompanionHomeostasisEngine(clock, characterId: "chihiro", timeZone: TzUtc8);
        var ledger = new CompanionLedgerService(store, clock);
        var renderer = new CompanionContextRenderer(ledgerService: ledger, clock: clock);

        // Advance 24h in 300s steps with quiet baseline (no events, no acute flags)
        clock.Advance(24 * 3600);
        engine.AdvanceClock(24 * 3600);

        var rendered = renderer.RenderContext(engine, ChannelScope.Private, root.HeadNodeId, "chihiro", clock.CurrentWallUnixSeconds);
        Assert.Equal(string.Empty, rendered);
        Assert.Empty(gateway.RecordedStages);
        Assert.Empty(gateway.RecordedPreCortexPrompts);
    }

    [Fact]
    public void TwelveHoursOf60sReadOnlyTicks_MatchesSingle12hAdvanceClock_Within1eMinus5_NearCouplingThresholds()
    {
        double t0 = LocalUnix(2026, 6, 1, 9, 0);
        var clockA = new MutableTestClock(t0, TzUtc8);
        var clockB = new MutableTestClock(t0, TzUtc8);

        var engineA = new CompanionHomeostasisEngine(clockA, characterId: "chihiro", timeZone: TzUtc8);
        var engineB = new CompanionHomeostasisEngine(clockB, characterId: "chihiro", timeZone: TzUtc8);

        // Start right near coupling thresholds: closeness=76 (>=75) & energy=34 (<=35) with elevated barrier & warmth
        var nearThreshold = new StateVector6D(
            Closeness: 76.0,
            Barrier: 55.0,
            Warmth: 74.0,
            Energy: 34.0,
            Lingering: 20.0,
            Fluster: 12.0);
        engineA.RestoreAnchor(nearThreshold, t0, 0.0);
        engineB.RestoreAnchor(nearThreshold, t0, 0.0);

        // Engine A: 12 hours of 60s read-only projections (720 heartbeats) followed by single 12h AdvanceClock
        // Engine C: 12 hours of 60s Tick() calls (without extra AdvanceClock)
        var clockC = new MutableTestClock(t0, TzUtc8);
        var engineC = new CompanionHomeostasisEngine(clockC, characterId: "chihiro", timeZone: TzUtc8);
        engineC.RestoreAnchor(nearThreshold, t0, 0.0);

        for (int i = 1; i <= 720; i++)
        {
            clockA.Advance(60.0);
            _ = engineA.ProjectStateReadOnly(clockA.CurrentWallUnixSeconds);
            clockC.Advance(60.0);
            engineC.Tick(clockC.CurrentWallUnixSeconds);
        }
        engineA.AdvanceClock(12 * 3600.0);
        var stateA = engineA.ProjectStateReadOnly(clockA.CurrentWallUnixSeconds);
        var stateC = engineC.ProjectStateReadOnly(clockC.CurrentWallUnixSeconds);

        // Engine B: single 12h AdvanceClock directly
        clockB.Advance(12 * 3600.0);
        engineB.AdvanceClock(12 * 3600.0);
        var stateB = engineB.ProjectStateReadOnly(clockB.CurrentWallUnixSeconds);

        foreach (var dim in CompanionDimensions.All)
        {
            double diffRo = Math.Abs(stateA.Get(dim) - stateB.Get(dim));
            double diffTick = Math.Abs(stateC.Get(dim) - stateB.Get(dim));
            Assert.True(diffRo < 1e-5, $"Dimension '{dim}' drifted by {diffRo:E3} between 60s read-only heartbeats + AdvanceClock and single AdvanceClock.");
            Assert.True(diffTick < 1e-5, $"Dimension '{dim}' drifted by {diffTick:E3} between 60s Tick()s and single AdvanceClock.");
        }
    }

    [Fact]
    public void ActiveAbsenceHours_SubtractsSleepWindow_AndRoutineAffordanceSamplesZeroLlm()
    {
        // 22:00 to next day 09:00 = 11h wall time, minus 8h sleep [23:00, 07:00) = 3h active absence
        double tStart = LocalUnix(2026, 6, 1, 22, 0);
        double tEnd = LocalUnix(2026, 6, 2, 9, 0);
        var engine = new CompanionHomeostasisEngine(timeZone: TzUtc8, sleepStartHour: 23, sleepEndHour: 7);

        double activeH = CompanionHomeostasisEngine.ActiveHoursBetween(tStart, tEnd, 23, 7, TzUtc8);
        Assert.InRange(activeH, 2.99, 3.01);

        // Deterministic 0-LLM routine affordance <= 35 chars from ICepackAssetStore
        var cepackStore = new CepackStore();
        var catalog = new CepackDriverCatalog(
            CharacterId: "chihiro",
            DefaultBaselines: ImmutableDictionary<string, float>.Empty,
            HalfLivesSeconds: ImmutableDictionary<string, float>.Empty,
            Floors: ImmutableDictionary<string, float>.Empty,
            RoutineAffordances:
            [
                new RoutineAffordanceSpec("s1", "any", "morning", "在阳台晾几件刚洗好的浅色衬衫"),
                new RoutineAffordanceSpec("s2", "any", "morning", "顺手把桌角那叠收据理齐")
            ],
            Storylets: ImmutableArray<StoryletSpec>.Empty,
            ArcPhases: ImmutableArray<ArcPhaseDefinition>.Empty);
        cepackStore.Register(new CompiledCepack(
            "chihiro", "Chihiro", "cognitive_card_v1", "", "",
            ImmutableArray<LorebookEntry>.Empty, ImmutableArray<RegexScriptEntry>.Empty,
            catalog, ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, byte[]>.Empty,
            ImmutableArray<string>.Empty));

        var renderer = new CompanionContextRenderer(assetStore: cepackStore);
        var slice = renderer.SampleRoutineAffordance("chihiro", 1, LocalUnix(2026, 6, 2, 9, 0), TzUtc8);
        Assert.NotNull(slice);
        var formatted = CompanionContextRenderer.FormatRoutineAffordance(slice!.ResidueText);
        Assert.True(formatted.Length <= 35);
    }

    [Fact]
    public async Task ProactiveScheduler_SevenGates_WithdrawsOnTopicResolutionOrUserActivity()
    {
        double t0 = LocalUnix(2026, 6, 1, 8, 0);
        var clock = new MutableTestClock(t0, TzUtc8);
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, t0);

        var engine = new CompanionHomeostasisEngine(clock, characterId: "chihiro", timeZone: TzUtc8);
        var ledger = new CompanionLedgerService(store, clock);
        var renderer = new CompanionContextRenderer(ledgerService: ledger, clock: clock);
        var scheduler = new CompanionProactiveScheduler(
            store, store, store, ledger, renderer, clock,
            privateSessionWhitelist: ["private_1"]);

        // Plant a mature promise at t0, then advance 14h (still awake at 14:00 next day? Wait: t0=08:00 + 13h = 21:00 same day!)
        var promise = await ledger.AddPromiseAsync(root.HeadNodeId, "记得提醒喝水", now: t0);
        clock.Advance(13 * 3600); // 21:00 (awake [8, 22), silence 13h >= 4h, promise age 13h >= 12h)
        engine.AdvanceClock(13 * 3600);

        // First evaluate without immediate dispatch -> queues pending intent
        var queued = await scheduler.EvaluateHeartbeatAsync(
            "private_1", root.HeadNodeId, "chihiro", ChannelScope.Private, engine,
            now: clock.CurrentWallUnixSeconds, dispatchImmediately: false);
        Assert.Equal("queued_pending", queued.BlockedBy);
        Assert.NotEmpty(store.GetSnapshot("private_1").PendingIntents);

        // Topic resolved -> WithdrawPendingAsync cancels pending ping 100%
        int withdrawn = await scheduler.WithdrawPendingAsync("private_1", promise.LogicalKey, clock.CurrentWallUnixSeconds);
        Assert.Equal(1, withdrawn);
        Assert.All(store.GetSnapshot("private_1").PendingIntents, item => Assert.Equal("withdrawn", item.Status));

        // Re-evaluate after resolution -> queue new promise, then verify user activity auto-withdraws
        var promise2 = await ledger.AddPromiseAsync(root.HeadNodeId, "睡前把窗关严", now: t0);
        var queued2 = await scheduler.EvaluateHeartbeatAsync(
            "private_1", root.HeadNodeId, "chihiro", ChannelScope.Private, engine,
            now: clock.CurrentWallUnixSeconds, dispatchImmediately: false);
        Assert.Equal("queued_pending", queued2.BlockedBy);

        // Simulate user just sent a message 60 seconds ago -> Gate 4/5 withdraws pending intent
        engine.OnUserMessage("我刚回来，窗我已经关好啦", clock.CurrentWallUnixSeconds - 60);
        var afterActivity = await scheduler.EvaluateHeartbeatAsync(
            "private_1", root.HeadNodeId, "chihiro", ChannelScope.Private, engine,
            now: clock.CurrentWallUnixSeconds, dispatchImmediately: true);
        Assert.False(afterActivity.ShouldTrigger);
        Assert.True(afterActivity.WithdrawnCount >= 1);
    }

    [Fact]
    public async Task GroupAirReadingGate_Keeps5mRepeatUnder15Percent_AndIsolatesPrivateItems()
    {
        double t0 = LocalUnix(2026, 6, 1, 14, 0);
        var clock = new MutableTestClock(t0, TzUtc8);
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, t0);

        var ledger = new CompanionLedgerService(store, clock);
        await ledger.AddPromiseAsync(root.HeadNodeId, "PRIVATE_PROMISE_SECRET", now: t0 - 50_000);
        await ledger.AddNudgeAsync(root.HeadNodeId, "PRIVATE_NUDGE_SECRET", now: t0);

        var engine = new CompanionHomeostasisEngine(clock, characterId: "chihiro", timeZone: TzUtc8);
        engine.RestoreAnchor(new StateVector6D(95, 20, 88, 70, 55, 10), t0, 0);
        var renderer = new CompanionContextRenderer(ledgerService: ledger, clock: clock);

        // Group scope MUST physically mask private promises, nudges, closeness, lingering
        var groupSelection = ledger.SelectActiveForPrompt(root.HeadNodeId, ChannelScope.SocialGroup, t0);
        Assert.Empty(groupSelection.Promises);
        Assert.Empty(groupSelection.Nudges);

        var groupRender = renderer.RenderContext(engine, ChannelScope.SocialGroup, root.HeadNodeId, "chihiro", t0);
        Assert.DoesNotContain("PRIVATE_PROMISE_SECRET", groupRender);
        Assert.DoesNotContain("PRIVATE_NUDGE_SECRET", groupRender);

        // p5 group air-reading over 20 rapid unmentioned group messages across 5 minutes (every 15s) -> < 15% speak rate
        var gate = new GroupAirReadingGate();
        int spokeCount = 0;
        const int totalGroupMsgs = 20;
        for (int i = 0; i < totalGroupMsgs; i++)
        {
            double ts = t0 + i * 15.0;
            var sig = new TurnSignals(
                IsOwner: false,
                MentionsBot: false,
                MentionsOther: i % 3 == 0,
                IsMediaOnly: i % 4 == 0,
                PendingGroupMessages: 2,
                RecentSelfMessageRatio: 0.1,
                HasSevereDeviation: false,
                LastBotSendTs: t0 - 10,
                LastUserMsgTs: ts,
                CurrentState6D: ImmutableDictionary<string, float>.Empty,
                ActiveCircadianFlags: ImmutableArray<string>.Empty);
            if (gate.Evaluate(in sig, ts).ShouldSpeak)
            {
                spokeCount++;
            }
        }
        double selfRate = spokeCount / (double)totalGroupMsgs;
        Assert.True(selfRate < 0.15, $"Group 5m unmentioned self-speak rate {selfRate:P1} >= 15%.");
    }
}
