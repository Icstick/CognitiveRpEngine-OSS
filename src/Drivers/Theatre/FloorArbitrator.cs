using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Theatre;

public sealed record ActorFloorBid(
    string ActorId,
    double BidScore,
    bool IsImpaired,
    bool IsOccluded);

public sealed record FloorArbitrationResult(
    ImmutableArray<string> SelectedActors,
    bool UseStaggeredDualBurst,
    int? SecondaryMaxTokens,
    ImmutableArray<ActorFloorBid> Bids);

/// <summary>
/// Deterministic Ensemble Floor Arbitrator computing Bid_RP(i) for each present actor
/// and selecting either Top-1 fast path or Top-2 staggered shock burst.
/// </summary>
public sealed class FloorArbitrator
{
    private readonly TheatreDirectorOptions _options;

    public FloorArbitrator(TheatreDirectorOptions? options = null)
    {
        _options = options ?? new TheatreDirectorOptions();
    }

    public FloorArbitrationResult Arbitrate(
        in TurnContext ctx,
        in TurnSignals signals,
        StoryletSpec? selectedBeat,
        BeatAbortResult abortResult,
        float currentTension,
        IReadOnlyList<DyadicBeliefFrameRow> beliefRows,
        SceneSpatialFrameRow? spatialFrame,
        IReadOnlyDictionary<string, int>? consecutiveTurnsByActor = null,
        IReadOnlyDictionary<string, string>? impairedCast = null)
    {
        if (ctx.PresentCast.IsDefaultOrEmpty)
        {
            string fallbackActor = !string.IsNullOrWhiteSpace(ctx.CharacterId)
                ? ctx.CharacterId
                : ctx.ViewerActorId;

            ImmutableArray<string> single = string.IsNullOrWhiteSpace(fallbackActor)
                ? ImmutableArray<string>.Empty
                : [fallbackActor];

            return new FloorArbitrationResult(
                single,
                UseStaggeredDualBurst: false,
                SecondaryMaxTokens: null,
                Bids: ImmutableArray<ActorFloorBid>.Empty);
        }

        var bidList = new List<ActorFloorBid>(ctx.PresentCast.Length);

        for (int index = 0; index < ctx.PresentCast.Length; index++)
        {
            string actorId = ctx.PresentCast[index];
            if (string.IsNullOrWhiteSpace(actorId))
            {
                continue;
            }

            bool isImpaired = impairedCast is not null && impairedCast.ContainsKey(actorId);
            if (!isImpaired && spatialFrame is not null && !spatialFrame.CastBodies.IsDefaultOrEmpty)
            {
                foreach (ActorEmbodimentState body in spatialFrame.CastBodies)
                {
                    if (string.Equals(body.ActorId, actorId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(body.PhysicalConditionTag) &&
                        IsIncapacitatedTag(body.PhysicalConditionTag))
                    {
                        isImpaired = true;
                        break;
                    }
                }
            }

            bool isOccluded = false;
            double score = 0.25; // baseline floor presence

            // Primary character / viewer priority
            if (string.Equals(actorId, ctx.CharacterId, StringComparison.Ordinal))
            {
                score += 0.12;
            }

            // Direct address in user input or bot mention
            if (!string.IsNullOrWhiteSpace(ctx.UserInputText) &&
                ctx.UserInputText.Contains(actorId, StringComparison.OrdinalIgnoreCase))
            {
                score += 0.45;
            }
            else if (signals.MentionsBot && string.Equals(actorId, ctx.CharacterId, StringComparison.Ordinal))
            {
                score += 0.35;
            }

            // Beat spotlight relevance
            if (selectedBeat is not null)
            {
                if (selectedBeat.ActorWant.Contains(actorId, StringComparison.OrdinalIgnoreCase) ||
                    selectedBeat.ActiveFriction.Contains(actorId, StringComparison.OrdinalIgnoreCase) ||
                    selectedBeat.CommitmentAnchor.Contains(actorId, StringComparison.OrdinalIgnoreCase))
                {
                    score += 0.30;
                }
            }

            // 2nd-order epistemic stake (PretendUnaware / SuspectedConcealment / Shattered)
            foreach (DyadicBeliefFrameRow belief in beliefRows)
            {
                if ((string.Equals(belief.OwnerPov, actorId, StringComparison.Ordinal) ||
                     string.Equals(belief.CounterpartId, actorId, StringComparison.Ordinal)) &&
                    (belief.Stance is SecondOrderStance.PretendUnaware or SecondOrderStance.SuspectedConcealment ||
                     belief.ShatteredByNodeId == ctx.HeadNodeId))
                {
                    score += 0.18;
                    break;
                }
            }

            // Spatial proximity relative to ViewerActorId (or first speaker proxy)
            if (spatialFrame is not null && !string.IsNullOrWhiteSpace(ctx.ViewerActorId) &&
                !string.Equals(ctx.ViewerActorId, actorId, StringComparison.Ordinal))
            {
                ProximityBand? band = EpistemicAndSpatialEvaluator.GetProximity(spatialFrame, ctx.ViewerActorId, actorId);
                if (band == ProximityBand.OccludedSubZone)
                {
                    isOccluded = true;
                    score -= 0.30;
                }
                else if (band is ProximityBand.ContactOrEmbrace or ProximityBand.IntimateSubMeter)
                {
                    score += 0.15;
                }
                else if (band == ProximityBand.Conversational)
                {
                    score += 0.08;
                }
            }

            // Anti-monopoly consecutive turn penalty
            if (consecutiveTurnsByActor is not null &&
                consecutiveTurnsByActor.TryGetValue(actorId, out int streak) &&
                streak > 0)
            {
                score -= 0.22 * streak;
            }

            if (isImpaired)
            {
                score -= 0.85;
            }

            // Deterministic tie-breaker preserving cast stability
            score += (ctx.PresentCast.Length - index) * 0.001;

            bidList.Add(new ActorFloorBid(actorId, score, isImpaired, isOccluded));
        }

        bidList.Sort(static (a, b) =>
        {
            int cmp = b.BidScore.CompareTo(a.BidScore);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.ActorId, b.ActorId);
        });

        ImmutableArray<ActorFloorBid> orderedBids = bidList.ToImmutableArray();
        if (orderedBids.IsEmpty)
        {
            return new FloorArbitrationResult(
                ImmutableArray<string>.Empty,
                UseStaggeredDualBurst: false,
                SecondaryMaxTokens: null,
                orderedBids);
        }

        bool isEnsemble = ctx.ChannelScope == ChannelScope.SceneEnsemble && orderedBids.Length >= 2;
        bool secondActorEligible = isEnsemble && !orderedBids[1].IsImpaired && !orderedBids[1].IsOccluded;

        bool highShock = abortResult.BeatAborted && abortResult.ShockScore >= 0.70f;
        double top2Gap = orderedBids.Length >= 2 ? orderedBids[0].BidScore - orderedBids[1].BidScore : double.MaxValue;
        bool closeHighTensionContention = currentTension >= 6.5f && top2Gap <= 0.25;

        bool triggerDualBurst = secondActorEligible && (highShock || closeHighTensionContention);

        if (triggerDualBurst)
        {
            return new FloorArbitrationResult(
                [orderedBids[0].ActorId, orderedBids[1].ActorId],
                UseStaggeredDualBurst: true,
                SecondaryMaxTokens: Math.Min(90, _options.SecondaryMicroReactionMaxTokens),
                orderedBids);
        }

        return new FloorArbitrationResult(
            [orderedBids[0].ActorId],
            UseStaggeredDualBurst: false,
            SecondaryMaxTokens: null,
            orderedBids);
    }

    private static bool IsIncapacitatedTag(string tag) =>
        tag.Contains("unconscious", StringComparison.OrdinalIgnoreCase) ||
        tag.Contains("sleeping", StringComparison.OrdinalIgnoreCase) ||
        tag.Contains("昏迷", StringComparison.OrdinalIgnoreCase) ||
        tag.Contains("昏厥", StringComparison.OrdinalIgnoreCase) ||
        tag.Contains("沉睡", StringComparison.OrdinalIgnoreCase);
}
