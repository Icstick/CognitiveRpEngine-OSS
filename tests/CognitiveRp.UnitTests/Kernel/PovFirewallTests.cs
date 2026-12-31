using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class PovFirewallTests
{
    [Fact]
    public void FiveAxioms_EnforceZeroLeakage_CopyOnTell_AndNoPinkElephant()
    {
        var eskAliceSecret = TestDataFactory.MakeEsk(
            1, "esk:h:secret_r0", 1, "alice", ["alice"],
            "Alice hid the brass key inside the clock.");
        var eskShared = TestDataFactory.MakeEsk(
            2, "esk:h:shared_01", 1, "alice", ["alice", "bob"],
            "Rain tapped against the window.");

        var visibleBitmap = ImmutableRowBitmap.FromRange([1u, 2u]);

        // Axiom 1 & 2: Fail-closed when viewers or presentCast empty; Bob cannot see Alice's private ESK
        Assert.False(PovFirewall.Admit(eskAliceSecret, ["bob"], visibleBitmap, ["alice", "bob"]));
        Assert.False(PovFirewall.Admit(eskShared, ImmutableArray<string>.Empty, visibleBitmap, ["alice", "bob"]));
        Assert.False(PovFirewall.Admit(eskShared, ["bob"], visibleBitmap, ImmutableArray<string>.Empty));
        Assert.True(PovFirewall.Admit(eskShared, ["bob"], visibleBitmap, ["alice", "bob"]));

        // Axiom 3: Audience intersection inheritance & partitioning
        var intersection = PovFirewall.IntersectAudiences([eskAliceSecret, eskShared]);
        Assert.Equal<string>(["alice"], intersection);
        var partitions = PovFirewall.PartitionByAudienceEquivalence([eskAliceSecret, eskShared]);
        Assert.Equal(2, partitions.Count);

        // Axiom 4: Disclosure copy-on-tell does NOT expand r_0's AudienceScope
        var unauthorizedOutcome = PovFirewall.DiscloseCopyOnTell(
            eskAliceSecret, toldByActorId: "eve", recipientActorId: "bob",
            disclosedAtNodeId: 2, accuracyMode: "partial", spokenContent: "I guess Alice hid something.");
        Assert.False(unauthorizedOutcome.WasAuthorizedSource);
        var unauthFact = Assert.IsType<LifecycleFactRow>(unauthorizedOutcome.CreatedTargetRow);
        Assert.Equal(EpistemicMode.InferredHypothesis, unauthFact.SourceTag.EpistemicMode);
        Assert.DoesNotContain("clock", unauthFact.FactText, StringComparison.OrdinalIgnoreCase);

        var outcome = PovFirewall.DiscloseCopyOnTell(
            eskAliceSecret, toldByActorId: "alice", recipientActorId: "bob",
            disclosedAtNodeId: 3, accuracyMode: "partial", spokenContent: "I put the spare key near the study.");
        Assert.True(outcome.WasAuthorizedSource);
        Assert.Equal<string>(["alice"], eskAliceSecret.AudienceScope); // r_0 untouched!
        Assert.DoesNotContain("bob", eskAliceSecret.AudienceScope);
        var bobRow = Assert.IsType<SensoryEskRow>(outcome.CreatedTargetRow);
        Assert.Equal("bob", bobRow.OwnerPov);
        Assert.Contains("bob", bobRow.AudienceScope);
        Assert.Equal(EpistemicMode.ToldByOther, bobRow.SourceTag.EpistemicMode);
        Assert.Equal("alice", bobRow.SourceTag.InformantId);
        Assert.DoesNotContain("clock", bobRow.MicroSceneEvidence, StringComparison.OrdinalIgnoreCase);

        // Axiom 5: PretendUnaware Stanislavski framing without "Does not know:"
        var unshattered = new DyadicBeliefFrameRow(
            10, "dyadic_belief:h:10", 2, null, [2u],
            OwnerPov: "alice", CounterpartId: "bob",
            PropositionSummary: "Bob forged the receipt",
            Stance: SecondOrderStance.PretendUnaware,
            Conviction: 0.95f,
            ConcealmentMotive: "wait until the banquet",
            AnchoredEskLogicalKeys: ["esk:h:flash1", "esk:h:flash2"],
            ShatteredByNodeId: null);
        var shattered = unshattered with { RowId = 12, LogicalKey = "dyadic_belief:h:12", ShatteredByNodeId = 5 };
        var misattributed = new DyadicBeliefFrameRow(
            11, "dyadic_belief:h:11", 2, null, [2u],
            OwnerPov: "alice", CounterpartId: "bob",
            PropositionSummary: "Unknown rumour",
            Stance: SecondOrderStance.MisattributedBelief,
            Conviction: 0.6f,
            ConcealmentMotive: null,
            AnchoredEskLogicalKeys: ImmutableArray<string>.Empty);

        var locks = PovFirewall.RenderPretendUnawareLocks([unshattered, misattributed], "alice");
        Assert.Single(locks);
        Assert.Contains("【心照不宣】", locks[0]);
        Assert.DoesNotContain("Does not know:", locks[0]);
        Assert.DoesNotContain("Believes (but is false):", locks[0]);

        // Collapse flashback promotion when ShatteredByNodeId == headNodeId
        var promoted = PovFirewall.GetCollapseFlashbackPromotedKeys([shattered, misattributed], headNodeId: 5, viewerActorId: "alice");
        Assert.Equal<string>(["esk:h:flash1", "esk:h:flash2"], promoted);
    }

    [Fact]
    public void SpatialOcclusion_BlocksVisualActions_AndDowngradesDistantWhispers()
    {
        var envelope = new TurnEnvelope(
            EnvelopeId: "env_spatial",
            NodeId: 4,
            SceneId: "manor",
            SpeakerId: "alice",
            PresentCast: ["alice", "bob", "carol"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            Spans:
            [
                new ChannelSpan("sp1", ChannelKind.ObservableAction, "Alice slips a ring into her pocket.", ["alice", "bob", "carol"], ["visual"]),
                new ChannelSpan("sp2", ChannelKind.Whisper, "Meet at midnight.", ["alice", "bob", "carol"], ["auditory"]),
                new ChannelSpan("sp3", ChannelKind.PrivateThought, "『Nobody saw me.』", ["alice"], ["internal"]),
            ],
            WallTs: 1000,
            SceneTs: 1000);

        var spatial = new SceneSpatialFrameRow(
            RowId: 1, LogicalKey: "scene_spatial:h:1", BornNodeId: 4, RetiredAtNodeId: null, ProvenanceNodeIds: [4u],
            SceneEnclosureConstraint: "Study & Balcony",
            CastBodies:
            [
                new ActorEmbodimentState("alice", "study", PostureKind.Standing, null, null, null),
                new ActorEmbodimentState("bob", "study", PostureKind.Seated, null, null, null),
                new ActorEmbodimentState("carol", "balcony_screened", PostureKind.Standing, null, null, null),
            ],
            PairwiseProximity: ImmutableDictionary<string, ProximityBand>.Empty
                .Add("alice|bob", ProximityBand.AcrossSpace)
                .Add("alice|carol", ProximityBand.OccludedSubZone),
            FocalProps: ImmutableArray<FocalPropState>.Empty);

        // Carol is OccludedSubZone -> visual action blocked, private thought blocked
        var carolSpans = PovFirewall.FilterEnvelopeSpansForViewer(envelope, "carol", spatial);
        Assert.DoesNotContain(carolSpans, s => s.Channel == ChannelKind.PrivateThought);
        Assert.DoesNotContain(carolSpans, s => s.Text.Contains("ring", StringComparison.OrdinalIgnoreCase));

        // Bob is AcrossSpace -> whisper downgraded to ObservableTrace without secret text
        var bobSpans = PovFirewall.FilterEnvelopeSpansForViewer(envelope, "bob", spatial);
        Assert.DoesNotContain(bobSpans, s => s.Channel == ChannelKind.PrivateThought);
        Assert.DoesNotContain(bobSpans, s => s.Text.Contains("midnight", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(bobSpans, s => s.Channel == ChannelKind.ObservableTrace);
    }

    [Fact]
    public void TurnEnvelopeParser_FailsClosedOnDanglingBrackets_AndSupportsDualSlot()
    {
        var ambiguous = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "user",
            PresentCast: ["user", "chihiro"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("user", "chihiro"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "我看了她一眼（内心：她今天似乎有点累"));

        Assert.Equal(ParseStatus.RequiresUserConfirmation, ambiguous.Status);
        Assert.NotEmpty(ambiguous.Ambiguities);

        var bareMental = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "user",
            PresentCast: ["user", "chihiro"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("user", "chihiro"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "内心：其实我早就猜到了"));
        Assert.Equal(ParseStatus.RequiresUserConfirmation, bareMental.Status);

        var dualSlot = TurnEnvelopeParser.Parse(new TurnParseInput(
            SceneId: "s1",
            SpeakerId: "user",
            PresentCast: ["user", "chihiro"],
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            KnownCast: ImmutableHashSet.Create("user", "chihiro"),
            WallTs: 100,
            SceneTs: 100,
            PrimaryText: "“喝点热茶吧。”",
            PrivateThoughtSlot: "她手指有点凉。",
            WhisperSlot: "待会儿单独聊。",
            WhisperRecipients: ["chihiro"]));

        Assert.Equal(ParseStatus.Ok, dualSlot.Status);
        Assert.NotNull(dualSlot.Envelope);
        Assert.Contains(dualSlot.Envelope!.Spans, s => s.Channel == ChannelKind.PrivateThought && s.AudienceScope.SequenceEqual(["user"]));
        Assert.Contains(dualSlot.Envelope.Spans, s => s.Channel == ChannelKind.Whisper && s.AudienceScope.Contains("chihiro"));
    }
}
