using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Primitives;

namespace CognitiveRp.Kernel.Memory;

public sealed record StateClockAnchor(
    ImmutableDictionary<string, double> AlignedState,
    double AlignedWallTs,
    double PendingUnalignedSeconds);

public static class StateModulationMath
{
    public const double MicroStepSeconds = 300.0;
    public const double MaxSingleStepDelta = 20.0;
    public const float BlaThreshold = 0.45f;
    public const float SoftSaturationTauR = 0.30f;

    public const double GammaArousal = 1.5;
    public const double GammaStc = 2.0;
    public const double Sigma0 = 0.6;
    public const double StcFloorCeilingSeconds = 60.0 * 86400.0; // 60 days

    public static readonly ImmutableArray<string> CompanionDimensions =
        ["closeness", "barrier", "warmth", "energy", "lingering", "fluster"];

    public static readonly ImmutableDictionary<string, double> DefaultBaselines =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["closeness"] = 68.0,
            ["barrier"] = 35.0,
            ["warmth"] = 58.0,
            ["energy"] = 72.0,
            ["lingering"] = 15.0,
            ["fluster"] = 10.0
        }.ToImmutableDictionary();

    public static readonly ImmutableDictionary<string, double> DefaultFloors =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["closeness"] = 40.0,
            ["barrier"] = 0.0,
            ["warmth"] = 0.0,
            ["energy"] = 0.0,
            ["lingering"] = 0.0,
            ["fluster"] = 0.0
        }.ToImmutableDictionary();

    public static readonly ImmutableDictionary<string, double> DefaultHalfLivesSeconds =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["closeness"] = 72.0 * 3600.0,
            ["barrier"] = 24.0 * 3600.0,
            ["warmth"] = 6.0 * 3600.0,
            ["energy"] = 4.0 * 3600.0,
            ["lingering"] = 48.0 * 3600.0,
            ["fluster"] = 15.0 * 60.0
        }.ToImmutableDictionary();

    public static StateClockAnchor CreateAnchor(
        IReadOnlyDictionary<string, float> state,
        double wallTs,
        double pendingUnalignedSeconds = 0.0)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
        foreach (string dim in CompanionDimensions)
        {
            builder[dim] = state.TryGetValue(dim, out float v) ? v : DefaultBaselines[dim];
        }
        foreach (var kv in state)
        {
            if (!builder.ContainsKey(kv.Key))
            {
                builder[kv.Key] = kv.Value;
            }
        }
        return new StateClockAnchor(builder.ToImmutable(), wallTs, Math.Clamp(pendingUnalignedSeconds, 0.0, MicroStepSeconds - 1e-9));
    }

    public static StateClockAnchor AdvanceClock(
        StateClockAnchor anchor,
        double dtEffectiveSeconds,
        IReadOnlyDictionary<string, double>? baselines = null,
        IReadOnlyDictionary<string, double>? halfLivesSeconds = null,
        IReadOnlyDictionary<string, double>? floors = null)
    {
        if (dtEffectiveSeconds <= 0.0)
        {
            return anchor;
        }

        var baseMap = baselines ?? DefaultBaselines;
        var halfMap = halfLivesSeconds ?? DefaultHalfLivesSeconds;
        var floorMap = floors ?? DefaultFloors;

        double total = anchor.PendingUnalignedSeconds + dtEffectiveSeconds;
        int steps = (int)Math.Floor(total / MicroStepSeconds);
        double remainder = total - steps * MicroStepSeconds;
        if (remainder < 0.0)
        {
            remainder = 0.0;
        }

        if (steps == 0)
        {
            return anchor with { PendingUnalignedSeconds = remainder };
        }

        var s = new Dictionary<string, double>(anchor.AlignedState, StringComparer.Ordinal);
        for (int step = 0; step < steps; step++)
        {
            StepMicro300(s, MicroStepSeconds, baseMap, halfMap, floorMap, applyCoupling: true);
        }

        return new StateClockAnchor(
            s.ToImmutableDictionary(StringComparer.Ordinal),
            anchor.AlignedWallTs + steps * MicroStepSeconds,
            remainder);
    }

    /// <summary>
    /// Pure read-only 60s heartbeat / instant state projection without mutating the 300s-aligned anchor
    /// and without committing coupling steps on the unaligned remainder.
    /// </summary>
    public static ImmutableDictionary<string, float> ProjectStateReadOnly(
        StateClockAnchor anchor,
        double extraSeconds = 0.0,
        IReadOnlyDictionary<string, double>? baselines = null,
        IReadOnlyDictionary<string, double>? halfLivesSeconds = null,
        IReadOnlyDictionary<string, double>? floors = null)
    {
        var baseMap = baselines ?? DefaultBaselines;
        var halfMap = halfLivesSeconds ?? DefaultHalfLivesSeconds;
        var floorMap = floors ?? DefaultFloors;

        StateClockAnchor effective = extraSeconds > 0.0
            ? AdvanceClock(anchor, extraSeconds, baseMap, halfMap, floorMap)
            : anchor;

        var projected = new Dictionary<string, double>(effective.AlignedState, StringComparer.Ordinal);
        if (effective.PendingUnalignedSeconds > 0.0)
        {
            StepMicro300(projected, effective.PendingUnalignedSeconds, baseMap, halfMap, floorMap, applyCoupling: false);
        }

        var result = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        foreach (var kv in projected)
        {
            result[kv.Key] = (float)kv.Value;
        }
        return result.ToImmutable();
    }

    public static ImmutableDictionary<string, float> ToFloatDictionary(IReadOnlyDictionary<string, double> state)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        foreach (var kv in state)
        {
            builder[kv.Key] = (float)kv.Value;
        }
        return builder.ToImmutable();
    }

    private static void StepMicro300(
        Dictionary<string, double> state,
        double dt,
        IReadOnlyDictionary<string, double> baselines,
        IReadOnlyDictionary<string, double> halfLives,
        IReadOnlyDictionary<string, double> floors,
        bool applyCoupling)
    {
        // Snapshot pre-step values for coupling predicates.
        double prevCloseness = state.GetValueOrDefault("closeness", baselines.GetValueOrDefault("closeness", 68.0));
        double prevBarrier = state.GetValueOrDefault("barrier", baselines.GetValueOrDefault("barrier", 35.0));
        double prevEnergy = state.GetValueOrDefault("energy", baselines.GetValueOrDefault("energy", 72.0));
        double prevWarmth = state.GetValueOrDefault("warmth", baselines.GetValueOrDefault("warmth", 58.0));

        foreach (string dim in state.Keys.ToArray())
        {
            double b = baselines.GetValueOrDefault(dim, 50.0);
            double h = halfLives.GetValueOrDefault(dim, 21600.0);
            double f = floors.GetValueOrDefault(dim, 0.0);
            double cur = state[dim];

            double next = h > 0.0
                ? b + (cur - b) * Math.Pow(2.0, -dt / h)
                : cur;

            state[dim] = Math.Clamp(next, f, 100.0);
        }

        if (applyCoupling)
        {
            // Coupling 1: High closeness pulls elevated barrier down toward 45 with 1800s half-life.
            if (prevCloseness >= 75.0 && prevBarrier > 45.0 && state.TryGetValue("barrier", out double barrierVal))
            {
                double coupledBarrier = 45.0 + (barrierVal - 45.0) * Math.Pow(2.0, -dt / 1800.0);
                double floor = floors.GetValueOrDefault("barrier", 0.0);
                state["barrier"] = Math.Clamp(coupledBarrier, floor, 100.0);
            }

            // Coupling 2: Low energy dampens high warmth toward 62 with 1800s half-life; hard cap <= 65 when energy <= 20.
            if (prevEnergy <= 35.0 && state.TryGetValue("warmth", out double warmthVal))
            {
                double floor = floors.GetValueOrDefault("warmth", 0.0);
                if (prevWarmth > 62.0)
                {
                    warmthVal = 62.0 + (warmthVal - 62.0) * Math.Pow(2.0, -dt / 1800.0);
                }
                if (prevEnergy <= 20.0)
                {
                    warmthVal = Math.Min(warmthVal, 65.0);
                }
                state["warmth"] = Math.Clamp(warmthVal, floor, 100.0);
            }
        }
    }

    public static float ComputeStepJumpNorm(
        IReadOnlyDictionary<string, float> delta,
        IReadOnlyDictionary<string, float>? weights = null)
    {
        double sumSq = 0.0;
        foreach (var kv in delta)
        {
            float w = weights is not null && weights.TryGetValue(kv.Key, out float customW) ? customW : 1.0f;
            double scaled = kv.Value / MaxSingleStepDelta;
            sumSq += w * scaled * scaled;
        }
        return (float)Math.Sqrt(sumSq);
    }

    public static double GetTierBaseHalfLifeSeconds(MemoryDecayTier tier) => tier switch
    {
        MemoryDecayTier.ChitChat => 3.0 * 86400.0,
        MemoryDecayTier.Episodic => 21.0 * 86400.0,
        MemoryDecayTier.Milestone => 180.0 * 86400.0,
        MemoryDecayTier.CoreFact => double.PositiveInfinity,
        _ => 21.0 * 86400.0
    };

    public static double ComputeStcBoost(int distanceInTurns, float triggerJumpNorm)
    {
        if (Math.Abs(distanceInTurns) > 2 || triggerJumpNorm < BlaThreshold)
        {
            return 0.0;
        }
        return Math.Exp(-Math.Abs(distanceInTurns) / 2.0) * triggerJumpNorm;
    }

    public static double ComputeEffectiveHalfLifeSeconds(
        MemoryDecayTier tier,
        float arousalNorm,
        float stcRescueBoost)
    {
        double tierBase = GetTierBaseHalfLifeSeconds(tier);
        if (double.IsPositiveInfinity(tierBase))
        {
            return double.PositiveInfinity;
        }

        double promotedBase = Math.Max(tierBase, StcFloorCeilingSeconds * Math.Tanh(stcRescueBoost));
        double mult = 1.0
            + GammaArousal * Math.Tanh(arousalNorm / Sigma0)
            + GammaStc * Math.Tanh(stcRescueBoost);
        return promotedBase * mult;
    }

    public static double ComputeRecencyRetention(
        double elapsedSeconds,
        MemoryDecayTier tier,
        float arousalNorm,
        float stcRescueBoost)
    {
        if (elapsedSeconds <= 0.0)
        {
            return 1.0;
        }

        double tauEff = ComputeEffectiveHalfLifeSeconds(tier, arousalNorm, stcRescueBoost);
        if (double.IsPositiveInfinity(tauEff))
        {
            return 1.0;
        }
        if (tauEff <= 1e-6)
        {
            return 0.0;
        }

        return Math.Pow(2.0, -elapsedSeconds / tauEff);
    }

    /// <summary>
    /// Computes the 6-dimensional soft-saturated radial vector (tau_r = 0.30).
    /// </summary>
    public static float[] ComputeSoftSaturatedRadialVector(
        IReadOnlyDictionary<string, float> state,
        IReadOnlyDictionary<string, double>? baselines = null,
        IReadOnlyDictionary<string, double>? floors = null)
    {
        var baseMap = baselines ?? DefaultBaselines;
        var floorMap = floors ?? DefaultFloors;

        var sTilde = new float[CompanionDimensions.Length];
        double normSq = 0.0;

        for (int i = 0; i < CompanionDimensions.Length; i++)
        {
            string dim = CompanionDimensions[i];
            double b = baseMap.GetValueOrDefault(dim, 50.0);
            double f = floorMap.GetValueOrDefault(dim, 0.0);
            double s = state.TryGetValue(dim, out float val) ? val : b;

            double scaled;
            if (s >= b)
            {
                double denom = Math.Max(100.0 - b, 20.0);
                scaled = Math.Clamp((s - b) / denom, 0.0, 1.0);
            }
            else
            {
                double denom = Math.Max(b - f, 20.0);
                scaled = Math.Clamp((s - b) / denom, -1.0, 0.0);
            }

            sTilde[i] = (float)scaled;
            normSq += scaled * scaled;
        }

        double invDenom = 1.0 / Math.Sqrt(normSq + SoftSaturationTauR * SoftSaturationTauR);
        for (int i = 0; i < sTilde.Length; i++)
        {
            sTilde[i] = (float)(sTilde[i] * invDenom);
        }
        return sTilde;
    }

    public static float ComputeRadialDot(ReadOnlySpan<float> nowRadial, ReadOnlySpan<float> encRadial)
    {
        if (nowRadial.IsEmpty || encRadial.IsEmpty)
        {
            return 0f;
        }

        int len = Math.Min(nowRadial.Length, encRadial.Length);
        return SimdVectorMath.Dot(nowRadial[..len], encRadial[..len]);
    }

    public static int ComputeEasterbrookKEff(
        IReadOnlyDictionary<string, float> state,
        float currentTension,
        bool isTheatreMode,
        IReadOnlyDictionary<string, double>? baselines = null)
    {
        var baseMap = baselines ?? DefaultBaselines;
        double fluster = state.GetValueOrDefault("fluster", (float)baseMap["fluster"]);
        double barrier = state.GetValueOrDefault("barrier", (float)baseMap["barrier"]);
        double energy = state.GetValueOrDefault("energy", (float)baseMap["energy"]);

        double arousalLoad = Math.Clamp(
            Math.Max(
                Math.Abs(fluster - baseMap["fluster"]) / 50.0,
                Math.Max(Math.Abs(barrier - baseMap["barrier"]) / 50.0, currentTension / 10.0)),
            0.0,
            1.0);

        int kMin = 2;
        int kMax = isTheatreMode ? 5 : 4;
        double energyFactor = Math.Pow(Math.Clamp(energy / 100.0, 0.0, 1.0), 0.7);
        double raw = kMin + (kMax - kMin) * energyFactor * (1.0 - 0.45 * arousalLoad);
        return Math.Clamp((int)Math.Floor(raw), kMin, kMax);
    }
}
