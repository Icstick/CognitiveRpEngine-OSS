using System.Collections.Immutable;
using System.Globalization;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Theatre;

public sealed record StoryletScoreBreakdown(
    string StoryletId,
    float TotalScore,
    float SalienceTerm,
    float TensionDeviationPenalty,
    float ForeshadowingUrgencyTerm,
    float CollapseRescueTerm,
    float RepetitionPenalty,
    float MotifPenalty,
    float? NlReadyScore);

public sealed record StoryletSelectionResult(
    StoryletSpec? SelectedBeat,
    bool AbstainedToNullBeat,
    float WinningScore,
    float NullThreshold,
    int NextFlatBeats,
    string PinnedCommitmentAnchor,
    ImmutableArray<StoryletScoreBreakdown> CandidateScores);

public sealed record StoryletDirectorContext(
    TurnContext Turn,
    TurnSignals Signals,
    SceneClockState Clock,
    float CurrentTension,
    float TargetTension,
    int FlatBeats,
    int ChapterPayoffs,
    string ActiveCommitmentAnchor,
    IReadOnlyDictionary<string, int> BeatViewCounts,
    IReadOnlyDictionary<string, int> BeatLastSelectedTurn,
    ImmutableArray<string> RecentMotifs,
    IReadOnlyList<StoryletReadinessRow> ReadinessRows,
    IReadOnlyList<ProspectiveLedgerRow> ForeshadowingRows,
    IReadOnlyList<DyadicBeliefFrameRow> BeliefRows,
    IReadOnlyList<CharacterArcStateRow> ArcRows,
    SceneSpatialFrameRow? SpatialFrame,
    ImmutableArray<string> UnlockedClockStorylets,
    string? SwappedBeatId = null);

/// <summary>
/// Normalized bounded Drama Director (&lt;10ms, zero LLM).
/// Evaluates deterministic predicates + branch-projected StoryletReadinessRow (NlReadyScore &gt;= 0.65)
/// + normalized S(b) with virtual null-beat theta_null abstention and FlatBeats &gt;= 3 collapse rescue.
/// </summary>
public sealed class StoryletDirector
{
    private readonly TheatreDirectorOptions _options;
    private readonly ForeshadowingLedger _foreshadowing;

    public StoryletDirector(TheatreDirectorOptions? options = null, ForeshadowingLedger? foreshadowing = null)
    {
        _options = options ?? new TheatreDirectorOptions();
        _foreshadowing = foreshadowing ?? new ForeshadowingLedger(_options.MaxNonUrgentChapterPayoffs);
    }

    public StoryletSelectionResult SelectNextBeat(
        IReadOnlyList<StoryletSpec> catalog,
        StoryletDirectorContext context)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.SwappedBeatId))
        {
            StoryletSpec? swapped = catalog.FirstOrDefault(s =>
                string.Equals(s.StoryletId, context.SwappedBeatId, StringComparison.Ordinal));
            if (swapped is not null)
            {
                string swappedAnchor = ChooseCommitmentAnchor(swapped, context.ActiveCommitmentAnchor);
                return new StoryletSelectionResult(
                    swapped,
                    AbstainedToNullBeat: false,
                    WinningScore: 1.0f,
                    NullThreshold: _options.NullBeatThreshold,
                    NextFlatBeats: 0,
                    PinnedCommitmentAnchor: swappedAnchor,
                    CandidateScores: ImmutableArray<StoryletScoreBreakdown>.Empty);
            }
        }

        Dictionary<string, StoryletReadinessRow> readinessById = BuildReadinessLookup(context.ReadinessRows);
        var scores = ImmutableArray.CreateBuilder<StoryletScoreBreakdown>();

        StoryletSpec? bestBeat = null;
        float bestScore = float.NegativeInfinity;

        foreach (StoryletSpec beat in catalog)
        {
            if (beat.CooldownTurns > 0 &&
                context.BeatLastSelectedTurn.TryGetValue(beat.StoryletId, out int lastTurn) &&
                (context.Clock.SceneTurn - lastTurn) <= beat.CooldownTurns)
            {
                continue;
            }

            if (!EvaluatePredicates(beat, context))
            {
                continue;
            }

            bool unlockedByClock = !context.UnlockedClockStorylets.IsDefaultOrEmpty &&
                                   context.UnlockedClockStorylets.Contains(beat.StoryletId, StringComparer.Ordinal);

            float? nlReadyScore = null;
            if (readinessById.TryGetValue(beat.StoryletId, out StoryletReadinessRow? readinessRow))
            {
                nlReadyScore = readinessRow.NlReadyScore;
                if (readinessRow.NlReadyScore < _options.MinNlReadyScore && !unlockedByClock)
                {
                    continue;
                }
            }
            else if (!string.IsNullOrWhiteSpace(beat.NlTriggerDesc) && !unlockedByClock)
            {
                // Cold-start <0.5ms zero-LLM lexical readiness fallback before StoryletReadinessRow exists
                float coldLexical = ComputeLexicalNlReadiness(beat, context.Turn.UserInputText);
                if (coldLexical < _options.MinNlReadyScore)
                {
                    continue;
                }
                nlReadyScore = coldLexical;
            }

            StoryletScoreBreakdown breakdown = ScoreBeat(beat, context, nlReadyScore, unlockedByClock);
            scores.Add(breakdown);

            if (breakdown.TotalScore > bestScore)
            {
                bestScore = breakdown.TotalScore;
                bestBeat = beat;
            }
        }

        if (bestBeat is null || bestScore < _options.NullBeatThreshold)
        {
            string keptAnchor = !string.IsNullOrWhiteSpace(context.ActiveCommitmentAnchor)
                ? context.ActiveCommitmentAnchor
                : _options.DefaultCommitmentAnchor;

            return new StoryletSelectionResult(
                SelectedBeat: null,
                AbstainedToNullBeat: true,
                WinningScore: bestBeat is null ? 0f : bestScore,
                NullThreshold: _options.NullBeatThreshold,
                NextFlatBeats: context.FlatBeats + 1,
                PinnedCommitmentAnchor: keptAnchor,
                CandidateScores: scores.ToImmutable());
        }

        string nextAnchor = ChooseCommitmentAnchor(bestBeat, context.ActiveCommitmentAnchor);
        return new StoryletSelectionResult(
            SelectedBeat: bestBeat,
            AbstainedToNullBeat: false,
            WinningScore: bestScore,
            NullThreshold: _options.NullBeatThreshold,
            NextFlatBeats: 0,
            PinnedCommitmentAnchor: nextAnchor,
            CandidateScores: scores.ToImmutable());
    }

    public StoryletScoreBreakdown ScoreBeat(
        StoryletSpec beat,
        StoryletDirectorContext context,
        float? nlReadyScore,
        bool unlockedByClock = false)
    {
        ArgumentNullException.ThrowIfNull(beat);
        ArgumentNullException.ThrowIfNull(context);

        StoryletScoringWeights w = _options.Weights;

        // 1. Bounded salience: 1 - exp(-Comp(b) / 3) in [0, 1)
        double comp = Math.Max(0, beat.ComplexityScore);
        float salienceNorm = (float)(1.0 - Math.Exp(-comp / 3.0));
        float salienceTerm = w.SalienceWeight * salienceNorm;

        // 2. Normalized tension deviation: |(T_curr + DeltaT) - T_target(p)| / 10.0 in [0, 1]
        float projectedTension = Math.Clamp(context.CurrentTension + beat.TensionDelta, 0f, 10f);
        float tensionDeviationNorm = Math.Clamp(Math.Abs(projectedTension - context.TargetTension) / 10.0f, 0f, 1f);
        float tensionPenalty = w.TensionDeviationWeight * tensionDeviationNorm;

        // 3. Foreshadowing urgency in [0, 1] (plus clock consequence boost if unlocked)
        float urgencyNorm = _foreshadowing.ComputeUrgencyForBeat(
            beat,
            context.ForeshadowingRows,
            context.Clock.SceneTurn,
            context.ChapterPayoffs);

        if (unlockedByClock)
        {
            urgencyNorm = Math.Max(urgencyNorm, 0.90f);
        }

        float foreshadowTerm = w.ForeshadowingUrgencyWeight * urgencyNorm;

        // 4. Mid-story collapse rescue: I[FlatBeats >= 3 && b.Irreversible]
        bool collapseRescueActive = context.FlatBeats >= _options.CollapseFlatBeatThreshold && beat.Irreversible;
        float collapseTerm = collapseRescueActive ? w.CollapseRescueWeight : 0f;

        // 5. Repetition penalty ~View(b) in [0, 1]
        int viewCount = context.BeatViewCounts.TryGetValue(beat.StoryletId, out int vc) ? vc : 0;
        float viewNorm = viewCount <= 0 ? 0f : Math.Clamp((float)(1.0 - Math.Exp(-viewCount / 2.0)), 0f, 1f);
        float repetitionPenalty = w.RepetitionPenaltyWeight * viewNorm;

        // 6. Motif monotony penalty in [0, 1]
        float motifNorm = ComputeMotifPenalty(beat.MoodMotif, context.RecentMotifs);
        float motifPenalty = w.MotifMonotonyWeight * motifNorm;

        float total = salienceTerm - tensionPenalty + foreshadowTerm + collapseTerm - repetitionPenalty - motifPenalty;

        return new StoryletScoreBreakdown(
            beat.StoryletId,
            total,
            salienceTerm,
            tensionPenalty,
            foreshadowTerm,
            collapseTerm,
            repetitionPenalty,
            motifPenalty,
            nlReadyScore);
    }

    public static float ComputeLexicalNlReadiness(StoryletSpec storylet, string? turnText)
    {
        ArgumentNullException.ThrowIfNull(storylet);
        string desc = (storylet.NlTriggerDesc ?? string.Empty).Trim();
        string text = (turnText ?? string.Empty).Trim();
        if (desc.Length < 2 || text.Length < 2)
        {
            return 0f;
        }

        // 1. Keyword token coverage (space/punctuation separated trigger terms in NlTriggerDesc)
        string[] rawTokens = desc.Split([' ', '\t', '\r', '\n', ',', '，', '、', ';', '；', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var distinctTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string tok in rawTokens)
        {
            if (tok.Length >= 2)
            {
                distinctTokens.Add(tok);
            }
        }

        float tokenScore = 0f;
        if (distinctTokens.Count > 0)
        {
            int tokenHits = 0;
            foreach (string tok in distinctTokens)
            {
                if (text.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    tokenHits++;
                }
            }
            tokenScore = tokenHits / (float)Math.Min(distinctTokens.Count, 2);
        }

        // 2. Non-whitespace CJK/char bigram overlap fallback for phrase descriptions
        var descBigrams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < desc.Length - 1; i++)
        {
            if (!char.IsWhiteSpace(desc[i]) && !char.IsWhiteSpace(desc[i + 1]))
            {
                descBigrams.Add(desc.Substring(i, 2));
            }
        }

        float bigramScore = 0f;
        if (descBigrams.Count > 0)
        {
            int hits = 0;
            foreach (string bg in descBigrams)
            {
                if (text.Contains(bg, StringComparison.OrdinalIgnoreCase))
                {
                    hits++;
                }
            }
            bigramScore = hits / (float)Math.Min(descBigrams.Count, 6);
        }

        return Math.Clamp(Math.Max(tokenScore, bigramScore), 0f, 1f);
    }

    public static bool EvaluatePredicates(StoryletSpec beat, StoryletDirectorContext context)
    {
        if (beat.DeterministicPredicates.IsDefaultOrEmpty)
        {
            return true;
        }

        foreach (string rawPred in beat.DeterministicPredicates)
        {
            if (string.IsNullOrWhiteSpace(rawPred))
            {
                continue;
            }

            if (!EvaluateSinglePredicate(rawPred.Trim(), beat, context))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateSinglePredicate(string pred, StoryletSpec beat, StoryletDirectorContext context)
    {
        bool negated = pred.StartsWith('!');
        string expr = negated ? pred[1..].Trim() : pred;
        bool result = EvaluatePositivePredicate(expr, beat, context);
        return negated ? !result : result;
    }

    private static bool EvaluatePositivePredicate(string expr, StoryletSpec beat, StoryletDirectorContext context)
    {
        if (string.Equals(expr, "always", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(expr, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(expr, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(expr, "irreversible", StringComparison.OrdinalIgnoreCase))
        {
            return beat.Irreversible;
        }

        if (string.Equals(expr, "has_pretend_unaware", StringComparison.OrdinalIgnoreCase))
        {
            return context.BeliefRows.Any(b =>
                b.Stance == SecondOrderStance.PretendUnaware && b.ShatteredByNodeId is null);
        }

        if (string.Equals(expr, "clock_unlocked", StringComparison.OrdinalIgnoreCase))
        {
            return !context.UnlockedClockStorylets.IsDefaultOrEmpty &&
                   context.UnlockedClockStorylets.Contains(beat.StoryletId, StringComparer.Ordinal);
        }

        if (TrySplitComparison(expr, out string lhs, out string op, out string rhs))
        {
            if (string.Equals(lhs, "turn", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double turnVal))
            {
                return CompareNumeric(context.Clock.SceneTurn, op, turnVal);
            }

            if (string.Equals(lhs, "scene_ts", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double tsVal))
            {
                return CompareNumeric(context.Clock.SceneTs, op, tsVal);
            }

            if (string.Equals(lhs, "tension", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double tenVal))
            {
                return CompareNumeric(context.CurrentTension, op, tenVal);
            }

            if (string.Equals(lhs, "flat_beats", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double flatVal))
            {
                return CompareNumeric(context.FlatBeats, op, flatVal);
            }

            if (string.Equals(lhs, "cast_count", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double castCountVal))
            {
                int count = context.Turn.PresentCast.IsDefault ? 0 : context.Turn.PresentCast.Length;
                return CompareNumeric(count, op, castCountVal);
            }

            if (lhs.StartsWith("state.", StringComparison.OrdinalIgnoreCase) &&
                TryParseDouble(rhs, out double stateVal))
            {
                string dim = lhs[6..];
                float actual = context.Signals.CurrentState6D is not null &&
                               context.Signals.CurrentState6D.TryGetValue(dim, out float v)
                    ? v
                    : 0f;
                return CompareNumeric(actual, op, stateVal);
            }

            if (lhs.StartsWith("proximity:", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<ProximityBand>(rhs, ignoreCase: true, out ProximityBand targetBand))
            {
                string pair = lhs[10..];
                string[] parts = pair.Split('|', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    ProximityBand? actualBand = EpistemicAndSpatialEvaluator.GetProximity(context.SpatialFrame, parts[0], parts[1]);
                    return actualBand.HasValue && CompareNumeric((int)actualBand.Value, op, (int)targetBand);
                }

                return false;
            }

            if (lhs.StartsWith("prop_state:", StringComparison.OrdinalIgnoreCase) &&
                op == "==")
            {
                string propId = lhs[11..];
                return context.SpatialFrame is not null &&
                       !context.SpatialFrame.FocalProps.IsDefaultOrEmpty &&
                       context.SpatialFrame.FocalProps.Any(p =>
                           string.Equals(p.PropId, propId, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(p.PhysicalState, rhs, StringComparison.OrdinalIgnoreCase));
            }
        }

        int colonIdx = expr.IndexOf(':');
        if (colonIdx > 0)
        {
            string key = expr[..colonIdx].Trim();
            string val = expr[(colonIdx + 1)..].Trim();

            if (string.Equals(key, "clock_unlocked", StringComparison.OrdinalIgnoreCase))
            {
                return !context.UnlockedClockStorylets.IsDefaultOrEmpty &&
                       context.UnlockedClockStorylets.Contains(val, StringComparer.Ordinal);
            }

            if (string.Equals(key, "cast_contains", StringComparison.OrdinalIgnoreCase))
            {
                return !context.Turn.PresentCast.IsDefaultOrEmpty &&
                       context.Turn.PresentCast.Contains(val, StringComparer.Ordinal);
            }

            if (string.Equals(key, "scope", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(context.Turn.ChannelScope.ToString(), val, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(key, "has_prop", StringComparison.OrdinalIgnoreCase))
            {
                return context.SpatialFrame is not null &&
                       !context.SpatialFrame.FocalProps.IsDefaultOrEmpty &&
                       context.SpatialFrame.FocalProps.Any(p => string.Equals(p.PropId, val, StringComparison.OrdinalIgnoreCase));
            }

            if (string.Equals(key, "arc_phase", StringComparison.OrdinalIgnoreCase))
            {
                return context.ArcRows.Any(a => string.Equals(a.CurrentPhaseId, val, StringComparison.OrdinalIgnoreCase));
            }

            if (string.Equals(key, "belief_stance", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<SecondOrderStance>(val, ignoreCase: true, out SecondOrderStance stance))
            {
                return context.BeliefRows.Any(b => b.Stance == stance && b.ShatteredByNodeId is null);
            }

            if (string.Equals(key, "user_contains", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrEmpty(context.Turn.UserInputText) &&
                       context.Turn.UserInputText.Contains(val, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static Dictionary<string, StoryletReadinessRow> BuildReadinessLookup(IReadOnlyList<StoryletReadinessRow> rows)
    {
        var map = new Dictionary<string, StoryletReadinessRow>(StringComparer.Ordinal);
        foreach (StoryletReadinessRow row in rows)
        {
            if (!map.TryGetValue(row.StoryletId, out StoryletReadinessRow? existing) ||
                row.EvaluatedAtNodeId >= existing.EvaluatedAtNodeId)
            {
                map[row.StoryletId] = row;
            }
        }

        return map;
    }

    private static float ComputeMotifPenalty(string? motif, ImmutableArray<string> recentMotifs)
    {
        if (string.IsNullOrWhiteSpace(motif) || recentMotifs.IsDefaultOrEmpty)
        {
            return 0f;
        }

        int consecutiveMatches = 0;
        for (int i = recentMotifs.Length - 1; i >= 0; i--)
        {
            if (string.Equals(recentMotifs[i], motif, StringComparison.OrdinalIgnoreCase))
            {
                consecutiveMatches++;
            }
            else
            {
                break;
            }
        }

        return consecutiveMatches switch
        {
            0 => 0f,
            1 => 0.40f,
            _ => 1.0f
        };
    }

    private string ChooseCommitmentAnchor(StoryletSpec beat, string currentAnchor)
    {
        if (!string.IsNullOrWhiteSpace(beat.CommitmentAnchor))
        {
            return beat.CommitmentAnchor;
        }

        if (!string.IsNullOrWhiteSpace(currentAnchor))
        {
            return currentAnchor;
        }

        return _options.DefaultCommitmentAnchor;
    }

    private static bool TrySplitComparison(string expr, out string lhs, out string op, out string rhs)
    {
        ReadOnlySpan<string> ops = [">=", "<=", "==", "!=", ">", "<"];
        foreach (string candidate in ops)
        {
            int idx = expr.IndexOf(candidate, StringComparison.Ordinal);
            if (idx > 0)
            {
                lhs = expr[..idx].Trim();
                op = candidate;
                rhs = expr[(idx + candidate.Length)..].Trim();
                return true;
            }
        }

        lhs = string.Empty;
        op = string.Empty;
        rhs = string.Empty;
        return false;
    }

    private static bool CompareNumeric(double actual, string op, double target) => op switch
    {
        ">=" => actual >= target,
        "<=" => actual <= target,
        "==" => Math.Abs(actual - target) < 1e-6,
        "!=" => Math.Abs(actual - target) >= 1e-6,
        ">" => actual > target,
        "<" => actual < target,
        _ => false
    };

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
