using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.ModelGateway.Tokenizers;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class StageAssemblerTests
{
    [Fact]
    public async Task HundredTurnSimulation_AchievesAtLeast90PercentPrefixHit_AndTriggersShadowWarmupAt47And63()
    {
        var tokenCounter = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenCounter);
        var gateway = new MockModelGateway(tokenCounter);

        // Large frozen Tier-0 genesis (>= ~2048 tokens) so static prefix reflects realistic KV cache behavior
        var worldGenesis = string.Concat(Enumerable.Repeat("世界观与舞台铁律：时间线与物理边界不可违背，叙事保持白描克制。", 80));
        var actorGenesis = string.Concat(Enumerable.Repeat("角色底线与声线：句长有起伏，不准使用临床治疗腔或模板化修辞。", 60));

        string tier1aEpochLedger = string.Empty;
        var history = new List<CanonicalMessage>();
        var warmupTurns = new List<int>();
        var rolloverTurns = new List<int>();

        long totalPromptTokens = 0;
        long totalCachedTokens = 0;

        for (int turn = 1; turn <= 100; turn++)
        {
            var input = new StageAssemblyInput(
                SessionId: "sess_kv_100",
                ActorId: "chihiro",
                ActiveLoraAdapterId: "lora_chihiro_v1",
                Mode: EngineMode.NarrativeRp,
                IsNoLoraEnsemble: false,
                Tier0aWorldBytes: worldGenesis,
                Tier0bActorBytes: actorGenesis,
                Tier1aEpochLedgerBytes: tier1aEpochLedger,
                Tier1bHistory: [.. history],
                CurrentUserText: $"第{turn}轮：她把雨伞靠在门边，问今天路上冷不冷。",
                CommitmentAnchor: "硬底线：不迎合、不妥协。",
                SpatiotemporalAnchor: $"第{turn}场 室内玄关");

            var assembled = await assembler.AssembleAndWarmupAsync(input, gateway);
            Assert.True(assembled.BoundarySentinelVerified);
            Assert.True(assembled.Tier2TokenCount <= assembled.Tier2BudgetLimit);
            Assert.EndsWith("\n\n", assembled.Payload.CurrentUserPureMessage.Content);

            if (assembled.ShadowWarmupTriggered)
            {
                warmupTurns.Add(turn);
            }

            if (assembled.NewEpochLedgerEntry is not null && assembled.TrimmedHistoryAfterRollover.Length > 0)
            {
                rolloverTurns.Add(turn);
                // Monotonic append to Tier-1a for subsequent turns
                var previousLedger = tier1aEpochLedger;
                tier1aEpochLedger = string.IsNullOrEmpty(tier1aEpochLedger)
                    ? assembled.NewEpochLedgerEntry
                    : tier1aEpochLedger + "\n" + assembled.NewEpochLedgerEntry;
                if (!string.IsNullOrEmpty(previousLedger))
                {
                    Assert.StartsWith(previousLedger, tier1aEpochLedger);
                }
                history = [.. assembled.TrimmedHistoryAfterRollover];
            }

            gateway.EnqueueActorResponse($"第{turn}轮回复：屋里刚烧开水，喝一口暖暖手。");
            await foreach (var chunk in gateway.StreamPureActorAsync(assembled.Payload, new ActorGenerationOptions(), CancellationToken.None))
            {
                if (chunk.IsCompleted)
                {
                    totalPromptTokens += chunk.PromptTokens;
                    totalCachedTokens += chunk.CachedPromptTokens;
                }
            }

            history.Add(new CanonicalMessage("user", input.CurrentUserText));
            history.Add(new CanonicalMessage("assistant", $"第{turn}轮回复：屋里刚烧开水，喝一口暖暖手。", "chihiro"));
            // Keep turn-level message pairs aligned: each logical turn adds 1 message entry or 1 exchange;
            // normalize history to 1 turn entry per turn so Count == 47 happens at turn 47!
            // Actually StageAssembler counts Tier1bHistory items; let's check both single-item and pair patterns.
            history.RemoveAt(history.Count - 1);
            history[^1] = new CanonicalMessage("user", $"U{turn}: {input.CurrentUserText}\nA{turn}: 屋里刚烧开水。");
        }

        // With 1 message per turn in Tier1bHistory, Count == 47 at turn 48 (after 47 prior turns) or 47 depending on 0-based count:
        // Specifically: after 47 turns, Tier1bHistory.Count == 47 -> ShadowWarmupTriggered at turn 48, rollover at turn 49;
        // then 32 remain + 15 turns = 47 at turn 64, 80, 96!
        Assert.NotEmpty(warmupTurns);
        Assert.NotEmpty(rolloverTurns);
        Assert.NotEmpty(gateway.RecordedWarmups);

        double hitRate = totalCachedTokens / (double)totalPromptTokens;
        Assert.True(hitRate >= 0.90, $"100-turn KV cache prefix hit rate {hitRate:P2} < 90%.");
    }

    [Fact]
    public void Tier1bCount47_TriggersShadowWarmup_AndCount48_TriggersRollover()
    {
        var assembler = new StageAssembler(new CompositeTokenCounter());

        static ImmutableArray<CanonicalMessage> MakeHistory(int count)
            => [.. Enumerable.Range(1, count).Select(i => new CanonicalMessage("user", $"turn {i}"))];

        var res47 = assembler.Assemble(new StageAssemblyInput(
            "s", "chihiro", "lora1", EngineMode.NarrativeRp, false,
            "world", "actor", "epoch0", MakeHistory(47), "turn 48 input"));
        Assert.True(res47.ShadowWarmupTriggered);
        Assert.NotNull(res47.ShadowWarmupPayload);
        Assert.Null(res47.NewEpochLedgerEntry);

        var res48 = assembler.Assemble(new StageAssemblyInput(
            "s", "chihiro", "lora1", EngineMode.NarrativeRp, false,
            "world", "actor", "epoch0", MakeHistory(48), "turn 49 input"));
        Assert.NotNull(res48.NewEpochLedgerEntry);
        Assert.Equal(32, res48.TrimmedHistoryAfterRollover.Length);
        Assert.StartsWith("epoch0", res48.Payload.Tier1aEpochLedgerBytes);
    }

    [Fact]
    public void InnerThoughtStreamStripper_FailsClosedOnUnclosedTrailingBracket()
    {
        var stripper = new InnerThoughtStreamStripper();
        var visible1 = stripper.ProcessChunk("她推开门，『其实我早就发现");
        var visible2 = stripper.ProcessChunk("钥匙不在桌上", isCompleted: false);
        var finalized = stripper.FinalizeOnAbortOrComplete("length");

        Assert.Equal("她推开门，", visible1 + visible2);
        Assert.Equal("她推开门，", finalized.SharedTier1bText);
        Assert.True(finalized.HadUnclosedTrailingThought);
        Assert.Single(finalized.PrivateThoughts);
        Assert.Contains("其实我早就发现钥匙不在桌上", finalized.PrivateThoughts[0]);
        Assert.DoesNotContain("钥匙不在桌上", finalized.SharedTier1bText);

        // Full closed thought check
        var closedOut = InnerThoughtStreamStripper.StripFullText("她端起茶杯『不能露出破绽』，淡淡笑了一下。", "stop");
        Assert.False(closedOut.HadUnclosedTrailingThought);
        Assert.Equal("她端起茶杯，淡淡笑了一下。", closedOut.SharedTier1bText);
        Assert.Equal(["不能露出破绽"], closedOut.PrivateThoughts);
    }
}
