using System.Security.Cryptography;
using System.Text;

namespace CognitiveRp.Drivers.Theatre;

public sealed record StoryletScoringWeights(
    float SalienceWeight = 0.42f,
    float TensionDeviationWeight = 0.25f,
    float ForeshadowingUrgencyWeight = 0.30f,
    float CollapseRescueWeight = 0.65f,
    float RepetitionPenaltyWeight = 0.35f,
    float MotifMonotonyWeight = 0.25f);

public sealed record AutonomyConfig(
    double BaseContinueProbability = 0.72,
    double DecayGamma = 0.55,
    int StandardMaxAutoChain = 2,
    int IntenseEnsembleMaxAutoChain = 3,
    float IntenseEnsembleTensionThreshold = 7.0f);

public sealed record TheatreDirectorOptions
{
    public StoryletScoringWeights Weights { get; init; } = new();
    public AutonomyConfig Autonomy { get; init; } = new();

    /// <summary>Virtual null-beat abstention threshold theta_null.</summary>
    public float NullBeatThreshold { get; init; } = 0.28f;

    /// <summary>Minimum branch-projected NL readiness score required when NlTriggerDesc is present.</summary>
    public float MinNlReadyScore { get; init; } = 0.65f;

    /// <summary>Flat beat count threshold triggering mid-story collapse rescue boost.</summary>
    public int CollapseFlatBeatThreshold { get; init; } = 3;

    /// <summary>Maximum non-urgent foreshadowing payoffs allowed per chapter.</summary>
    public int MaxNonUrgentChapterPayoffs { get; init; } = 3;

    /// <summary>Default target tension when no arc/pacing phase overrides it.</summary>
    public float DefaultTargetTension { get; init; } = 5.5f;

    /// <summary>Default scene seconds advanced per normal turn when SceneTs delta is unspecified.</summary>
    public double DefaultSceneStepSeconds { get; init; } = 60.0;

    /// <summary>Maximum character length of the pinned Tier-2 P0 whisper coordinate block.</summary>
    public int MaxWhisperChars { get; init; } = 120;

    /// <summary>First-clause lookahead timeout for staggered parallel shock bursts (SPEC: 300ms).</summary>
    public int StaggeredClauseTimeoutMs { get; init; } = 300;

    /// <summary>Max completion tokens for Actor 2 InPlaceMicroReaction (SPEC: &lt;= 90).</summary>
    public int SecondaryMicroReactionMaxTokens { get; init; } = 90;

    /// <summary>Default anti-sycophancy commitment anchor when no storylet or override provides one.</summary>
    public string DefaultCommitmentAnchor { get; init; } = "守住角色立场与核心诉求，不因迎合而退让底线";
}

internal static class TheatreKeyHelper
{
    public static string MakeLogicalKey(string track, string identity)
    {
        Span<byte> hash = stackalloc byte[32];
        byte[] bytes = Encoding.UTF8.GetBytes($"{track}:{identity}");
        SHA256.HashData(bytes, hash);
        string hex16 = Convert.ToHexStringLower(hash[..8]);
        return $"{track}:h:{hex16}";
    }
}
