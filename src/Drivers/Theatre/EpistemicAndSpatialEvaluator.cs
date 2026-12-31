using System.Collections.Immutable;
using System.Text;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Theatre;

public sealed record PropActionValidation(
    bool IsAllowed,
    string Reason,
    string? HeldLeft,
    string? HeldRight);

public sealed record EpistemicSpatialEvaluation(
    ImmutableArray<string> PretendUnawareLocks,
    ImmutableArray<string> PromotedFlashbackEskKeys,
    ImmutableArray<string> FlashbackReappraisals,
    ImmutableArray<string> ShatteredBeliefKeys,
    string SpatialMicroAnchor,
    ImmutableArray<FocalPropState> EffectiveProps,
    bool HasPropDecayOccurred,
    bool IsViewerOccludedFromSpeaker);

/// <summary>
/// Evaluates 2nd-order DyadicBeliefFrameRow (PretendUnaware Stanislavski locks &amp;
/// ShatteredByNodeId collapse flashback) and SceneSpatialFrameRow (posture, dual-hand
/// occupation constraint, enclosure constraint, pairwise occlusion, and focal prop decay).
/// </summary>
public sealed class EpistemicAndSpatialEvaluator
{
    public EpistemicSpatialEvaluation Evaluate(
        uint headNodeId,
        string viewerActorId,
        string primarySpeakerId,
        double currentSceneTs,
        double frameBornSceneTs,
        IReadOnlyList<DyadicBeliefFrameRow> beliefFrames,
        SceneSpatialFrameRow? spatialFrame)
    {
        ArgumentNullException.ThrowIfNull(beliefFrames);

        var pretendLocks = ImmutableArray.CreateBuilder<string>();
        var flashbackKeys = ImmutableArray.CreateBuilder<string>();
        var reappraisals = ImmutableArray.CreateBuilder<string>();
        var shatteredKeys = ImmutableArray.CreateBuilder<string>();

        if (!string.IsNullOrWhiteSpace(viewerActorId))
        {
            foreach (DyadicBeliefFrameRow frame in beliefFrames)
            {
                if (!string.Equals(frame.OwnerPov, viewerActorId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (frame.ShatteredByNodeId is uint shatteredNodeId)
                {
                    shatteredKeys.Add(frame.LogicalKey);
                    if (shatteredNodeId == headNodeId)
                    {
                        if (!frame.AnchoredEskLogicalKeys.IsDefaultOrEmpty)
                        {
                            foreach (string key in frame.AnchoredEskLogicalKeys)
                            {
                                if (flashbackKeys.Count >= 4)
                                {
                                    break;
                                }

                                if (!string.IsNullOrWhiteSpace(key) && !flashbackKeys.Contains(key))
                                {
                                    flashbackKeys.Add(key);
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(frame.ReappraisedMeaning))
                        {
                            reappraisals.Add(frame.ReappraisedMeaning);
                        }
                    }

                    continue;
                }

                if (frame.Stance == SecondOrderStance.PretendUnaware)
                {
                    string motive = string.IsNullOrWhiteSpace(frame.ConcealmentMotive)
                        ? "暂未到摊牌时机"
                        : frame.ConcealmentMotive;

                    string lockText =
                        $"【心照不宣】你私下已察觉「{frame.PropositionSummary}」，但{frame.CounterpartId}还以为你毫不知情；因「{motive}」，此刻绝不点破原词，只在动作分寸上留一点余地。";
                    pretendLocks.Add(lockText);
                }
            }
        }

        double elapsedSceneSeconds = Math.Max(0.0, currentSceneTs - frameBornSceneTs);
        (ImmutableArray<FocalPropState> effectiveProps, bool decayed) = EvaluatePropDecay(spatialFrame, elapsedSceneSeconds);

        bool occluded = false;
        if (spatialFrame is not null &&
            !string.IsNullOrWhiteSpace(viewerActorId) &&
            !string.IsNullOrWhiteSpace(primarySpeakerId) &&
            !string.Equals(viewerActorId, primarySpeakerId, StringComparison.Ordinal))
        {
            ProximityBand? band = GetProximity(spatialFrame, primarySpeakerId, viewerActorId);
            occluded = band == ProximityBand.OccludedSubZone;
        }

        string microAnchor = FormatSpatialMicroAnchor(spatialFrame, effectiveProps, viewerActorId);

        return new EpistemicSpatialEvaluation(
            pretendLocks.ToImmutable(),
            flashbackKeys.ToImmutable(),
            reappraisals.ToImmutable(),
            shatteredKeys.ToImmutable(),
            microAnchor,
            effectiveProps,
            decayed,
            occluded);
    }

    public static (ImmutableArray<FocalPropState> Props, bool AnyDecayed) EvaluatePropDecay(
        SceneSpatialFrameRow? spatialFrame,
        double elapsedSceneSeconds)
    {
        if (spatialFrame is null || spatialFrame.FocalProps.IsDefaultOrEmpty)
        {
            return (ImmutableArray<FocalPropState>.Empty, false);
        }

        var builder = ImmutableArray.CreateBuilder<FocalPropState>(spatialFrame.FocalProps.Length);
        bool anyDecayed = false;

        foreach (FocalPropState prop in spatialFrame.FocalProps)
        {
            if (prop.DecayAfterSceneSeconds.HasValue &&
                elapsedSceneSeconds >= prop.DecayAfterSceneSeconds.Value &&
                !string.IsNullOrWhiteSpace(prop.DecayedPhysicalState) &&
                !string.Equals(prop.PhysicalState, prop.DecayedPhysicalState, StringComparison.Ordinal))
            {
                anyDecayed = true;
                builder.Add(prop with
                {
                    PhysicalState = prop.DecayedPhysicalState,
                    DecayAfterSceneSeconds = null
                });
            }
            else
            {
                builder.Add(prop);
            }
        }

        return (builder.ToImmutable(), anyDecayed);
    }

    public static ProximityBand? GetProximity(SceneSpatialFrameRow? frame, string actorA, string actorB)
    {
        if (frame is null || frame.PairwiseProximity is null)
        {
            return null;
        }

        if (frame.PairwiseProximity.TryGetValue($"{actorA}|{actorB}", out ProximityBand direct))
        {
            return direct;
        }

        if (frame.PairwiseProximity.TryGetValue($"{actorB}|{actorA}", out ProximityBand reverse))
        {
            return reverse;
        }

        return null;
    }

    public static bool CanHearUnamplifiedWhisper(SceneSpatialFrameRow? frame, string speakerId, string listenerId)
    {
        ProximityBand? band = GetProximity(frame, speakerId, listenerId);
        return band is null || band.Value < ProximityBand.AcrossSpace;
    }

    public static bool CanObserveVisualAction(SceneSpatialFrameRow? frame, string actorId, string observerId)
    {
        ProximityBand? band = GetProximity(frame, actorId, observerId);
        return band != ProximityBand.OccludedSubZone;
    }

    public static PropActionValidation ValidateDualHandOccupation(
        SceneSpatialFrameRow? frame,
        string actorId,
        string targetPropId)
    {
        if (frame is null || frame.CastBodies.IsDefaultOrEmpty)
        {
            return new PropActionValidation(true, "No spatial body state registered.", null, null);
        }

        foreach (ActorEmbodimentState body in frame.CastBodies)
        {
            if (!string.Equals(body.ActorId, actorId, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(body.HeldLeft, targetPropId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(body.HeldRight, targetPropId, StringComparison.OrdinalIgnoreCase))
            {
                return new PropActionValidation(true, "Prop already held.", body.HeldLeft, body.HeldRight);
            }

            if (!string.IsNullOrWhiteSpace(body.HeldLeft) && !string.IsNullOrWhiteSpace(body.HeldRight))
            {
                return new PropActionValidation(
                    false,
                    $"Actor '{actorId}' has both hands occupied (left='{body.HeldLeft}', right='{body.HeldRight}') and cannot hold '{targetPropId}' without releasing one.",
                    body.HeldLeft,
                    body.HeldRight);
            }

            return new PropActionValidation(true, "At least one hand is free.", body.HeldLeft, body.HeldRight);
        }

        return new PropActionValidation(true, "Actor not found in CastBodies.", null, null);
    }

    private static string FormatSpatialMicroAnchor(
        SceneSpatialFrameRow? frame,
        ImmutableArray<FocalPropState> effectiveProps,
        string viewerActorId)
    {
        if (frame is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(96);
        sb.Append("【空间】");
        if (!string.IsNullOrWhiteSpace(frame.SceneEnclosureConstraint))
        {
            sb.Append(Truncate(frame.SceneEnclosureConstraint, 22));
        }

        if (!frame.CastBodies.IsDefaultOrEmpty)
        {
            ActorEmbodimentState? focusBody = null;
            foreach (ActorEmbodimentState body in frame.CastBodies)
            {
                if (string.Equals(body.ActorId, viewerActorId, StringComparison.Ordinal))
                {
                    focusBody = body;
                    break;
                }

                focusBody ??= body;
            }

            if (focusBody is { } b)
            {
                string hands = FormatHands(b.HeldLeft, b.HeldRight);
                sb.Append($"｜{b.ActorId}:{FormatPosture(b.Posture)}");
                if (!string.IsNullOrEmpty(hands))
                {
                    sb.Append($"({hands})");
                }
            }
        }

        if (!effectiveProps.IsDefaultOrEmpty)
        {
            FocalPropState prop = effectiveProps[0];
            sb.Append($"｜物:{Truncate(prop.Label, 10)}[{Truncate(prop.PhysicalState, 10)}]");
        }

        string result = sb.ToString();
        return result.Length <= 72 ? result : result[..72];
    }

    private static string FormatHands(string? left, string? right)
    {
        bool hasLeft = !string.IsNullOrWhiteSpace(left);
        bool hasRight = !string.IsNullOrWhiteSpace(right);
        return (hasLeft, hasRight) switch
        {
            (true, true) => $"双手占:{left}/{right}",
            (true, false) => $"左:{left}",
            (false, true) => $"右:{right}",
            _ => string.Empty
        };
    }

    private static string FormatPosture(PostureKind posture) => posture switch
    {
        PostureKind.Standing => "站立",
        PostureKind.Seated => "就坐",
        PostureKind.Leaning => "倚靠",
        PostureKind.Lying => "躺卧",
        PostureKind.KneelingOrCrouched => "蹲跪",
        PostureKind.ConfinedSeat => "局促就坐",
        _ => "在场"
    };

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen];
}
