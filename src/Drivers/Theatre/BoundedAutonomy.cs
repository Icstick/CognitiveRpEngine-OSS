namespace CognitiveRp.Drivers.Theatre;

/// <summary>
/// Bounded Autonomy reply-chain decay:
/// P_continue(k_auto) = p0 * gamma^k_auto (0 when k_auto &gt;= K_max).
/// </summary>
public sealed class BoundedAutonomy
{
    private readonly AutonomyConfig _config;

    public BoundedAutonomy(AutonomyConfig? config = null)
    {
        _config = config ?? new AutonomyConfig();
    }

    public int GetEffectiveMaxChain(bool isIntenseEnsemble, float currentTension) =>
        isIntenseEnsemble && currentTension >= _config.IntenseEnsembleTensionThreshold
            ? _config.IntenseEnsembleMaxAutoChain
            : _config.StandardMaxAutoChain;

    public double EvaluateContinueProbability(int kAuto, bool isIntenseEnsemble, float currentTension = 0f)
    {
        if (kAuto < 0)
        {
            kAuto = 0;
        }

        int kMax = GetEffectiveMaxChain(isIntenseEnsemble, currentTension);
        if (kAuto >= kMax)
        {
            return 0.0;
        }

        double p = _config.BaseContinueProbability * Math.Pow(_config.DecayGamma, kAuto);
        return Math.Clamp(p, 0.0, 1.0);
    }

    public bool ShouldContinueAutoChain(int kAuto, bool isIntenseEnsemble, float currentTension, double deterministicSample01)
    {
        double prob = EvaluateContinueProbability(kAuto, isIntenseEnsemble, currentTension);
        if (prob <= 0.0)
        {
            return false;
        }

        double clampedSample = Math.Clamp(deterministicSample01, 0.0, 1.0 - 1e-12);
        return clampedSample < prob;
    }
}
