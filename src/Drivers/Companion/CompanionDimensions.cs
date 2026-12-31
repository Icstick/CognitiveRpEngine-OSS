using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Drivers.Companion;

public static class CompanionDimensions
{
    public const string Closeness = "closeness";
    public const string Barrier = "barrier";
    public const string Warmth = "warmth";
    public const string Energy = "energy";
    public const string Lingering = "lingering";
    public const string Fluster = "fluster";

    public static readonly ImmutableArray<string> All =
        [Closeness, Barrier, Warmth, Energy, Lingering, Fluster];

    public static readonly ImmutableDictionary<string, string> LabelsZh =
        ImmutableDictionary<string, string>.Empty
            .Add(Closeness, "亲近")
            .Add(Barrier, "结界")
            .Add(Warmth, "温度")
            .Add(Energy, "精力")
            .Add(Lingering, "惦记")
            .Add(Fluster, "羞赧");

    public static readonly ImmutableDictionary<string, double> DefaultBaselines =
        ImmutableDictionary<string, double>.Empty
            .Add(Closeness, 68.0)
            .Add(Barrier, 35.0)
            .Add(Warmth, 58.0)
            .Add(Energy, 72.0)
            .Add(Lingering, 15.0)
            .Add(Fluster, 10.0);

    public static readonly ImmutableDictionary<string, double> DefaultHalfLivesSeconds =
        ImmutableDictionary<string, double>.Empty
            .Add(Closeness, 72.0 * 3600.0)
            .Add(Barrier, 24.0 * 3600.0)
            .Add(Warmth, 6.0 * 3600.0)
            .Add(Energy, 4.0 * 3600.0)
            .Add(Lingering, 48.0 * 3600.0)
            .Add(Fluster, 15.0 * 60.0);

    public static readonly ImmutableDictionary<string, double> DefaultFloors =
        ImmutableDictionary<string, double>.Empty
            .Add(Closeness, 40.0)
            .Add(Barrier, 0.0)
            .Add(Warmth, 0.0)
            .Add(Energy, 0.0)
            .Add(Lingering, 0.0)
            .Add(Fluster, 0.0);
}

public readonly record struct StateVector6D(
    double Closeness,
    double Barrier,
    double Warmth,
    double Energy,
    double Lingering,
    double Fluster)
{
    public static StateVector6D FromProfile(CompanionHomeostasisProfile profile) =>
        new(
            profile.BaselineCloseness,
            profile.BaselineBarrier,
            profile.BaselineWarmth,
            profile.BaselineEnergy,
            profile.BaselineLingering,
            profile.BaselineFluster);

    public double Get(string dim) => dim switch
    {
        CompanionDimensions.Closeness => Closeness,
        CompanionDimensions.Barrier => Barrier,
        CompanionDimensions.Warmth => Warmth,
        CompanionDimensions.Energy => Energy,
        CompanionDimensions.Lingering => Lingering,
        CompanionDimensions.Fluster => Fluster,
        _ => throw new ArgumentOutOfRangeException(nameof(dim), dim, "Unknown companion dimension.")
    };

    public StateVector6D With(string dim, double value, CompanionHomeostasisProfile profile)
    {
        var clamped = Math.Clamp(value, profile.GetFloor(dim), 100.0);
        return dim switch
        {
            CompanionDimensions.Closeness => this with { Closeness = clamped },
            CompanionDimensions.Barrier => this with { Barrier = clamped },
            CompanionDimensions.Warmth => this with { Warmth = clamped },
            CompanionDimensions.Energy => this with { Energy = clamped },
            CompanionDimensions.Lingering => this with { Lingering = clamped },
            CompanionDimensions.Fluster => this with { Fluster = clamped },
            _ => throw new ArgumentOutOfRangeException(nameof(dim), dim, "Unknown companion dimension.")
        };
    }

    public ImmutableDictionary<string, float> ToImmutableFloatDictionary()
    {
        var builder = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        builder[CompanionDimensions.Closeness] = (float)Closeness;
        builder[CompanionDimensions.Barrier] = (float)Barrier;
        builder[CompanionDimensions.Warmth] = (float)Warmth;
        builder[CompanionDimensions.Energy] = (float)Energy;
        builder[CompanionDimensions.Lingering] = (float)Lingering;
        builder[CompanionDimensions.Fluster] = (float)Fluster;
        return builder.ToImmutable();
    }

    public static StateVector6D FromDictionary(
        IReadOnlyDictionary<string, float>? values,
        CompanionHomeostasisProfile profile)
    {
        if (values is null || values.Count == 0)
        {
            return FromProfile(profile);
        }

        return new StateVector6D(
            GetClamped(values, CompanionDimensions.Closeness, profile.BaselineCloseness, profile.FloorCloseness),
            GetClamped(values, CompanionDimensions.Barrier, profile.BaselineBarrier, profile.FloorBarrier),
            GetClamped(values, CompanionDimensions.Warmth, profile.BaselineWarmth, profile.FloorWarmth),
            GetClamped(values, CompanionDimensions.Energy, profile.BaselineEnergy, profile.FloorEnergy),
            GetClamped(values, CompanionDimensions.Lingering, profile.BaselineLingering, profile.FloorLingering),
            GetClamped(values, CompanionDimensions.Fluster, profile.BaselineFluster, profile.FloorFluster));
    }

    private static double GetClamped(
        IReadOnlyDictionary<string, float> values,
        string key,
        double fallback,
        double floor) =>
        values.TryGetValue(key, out var val) && !float.IsNaN(val) && !float.IsInfinity(val)
            ? Math.Clamp(val, floor, 100.0)
            : fallback;
}

public sealed record CompanionHomeostasisProfile(
    double BaselineCloseness = 68.0,
    double BaselineBarrier = 35.0,
    double BaselineWarmth = 58.0,
    double BaselineEnergy = 72.0,
    double BaselineLingering = 15.0,
    double BaselineFluster = 10.0,
    double HalfLifeClosenessSeconds = 72.0 * 3600.0,
    double HalfLifeBarrierSeconds = 24.0 * 3600.0,
    double HalfLifeWarmthSeconds = 6.0 * 3600.0,
    double HalfLifeEnergySeconds = 4.0 * 3600.0,
    double HalfLifeLingeringSeconds = 48.0 * 3600.0,
    double HalfLifeFlusterSeconds = 15.0 * 60.0,
    double FloorCloseness = 40.0,
    double FloorBarrier = 0.0,
    double FloorWarmth = 0.0,
    double FloorEnergy = 0.0,
    double FloorLingering = 0.0,
    double FloorFluster = 0.0)
{
    public static CompanionHomeostasisProfile Default { get; } = new();

    public double GetBaseline(string dim) => dim switch
    {
        CompanionDimensions.Closeness => BaselineCloseness,
        CompanionDimensions.Barrier => BaselineBarrier,
        CompanionDimensions.Warmth => BaselineWarmth,
        CompanionDimensions.Energy => BaselineEnergy,
        CompanionDimensions.Lingering => BaselineLingering,
        CompanionDimensions.Fluster => BaselineFluster,
        _ => throw new ArgumentOutOfRangeException(nameof(dim), dim, "Unknown companion dimension.")
    };

    public double GetHalfLife(string dim) => dim switch
    {
        CompanionDimensions.Closeness => HalfLifeClosenessSeconds,
        CompanionDimensions.Barrier => HalfLifeBarrierSeconds,
        CompanionDimensions.Warmth => HalfLifeWarmthSeconds,
        CompanionDimensions.Energy => HalfLifeEnergySeconds,
        CompanionDimensions.Lingering => HalfLifeLingeringSeconds,
        CompanionDimensions.Fluster => HalfLifeFlusterSeconds,
        _ => throw new ArgumentOutOfRangeException(nameof(dim), dim, "Unknown companion dimension.")
    };

    public double GetFloor(string dim) => dim switch
    {
        CompanionDimensions.Closeness => FloorCloseness,
        CompanionDimensions.Barrier => FloorBarrier,
        CompanionDimensions.Warmth => FloorWarmth,
        CompanionDimensions.Energy => FloorEnergy,
        CompanionDimensions.Lingering => FloorLingering,
        CompanionDimensions.Fluster => FloorFluster,
        _ => throw new ArgumentOutOfRangeException(nameof(dim), dim, "Unknown companion dimension.")
    };

    public static CompanionHomeostasisProfile FromCatalog(CepackDriverCatalog? catalog)
    {
        if (catalog is null)
        {
            return Default;
        }

        return new CompanionHomeostasisProfile(
            BaselineCloseness: Pick(catalog.DefaultBaselines, CompanionDimensions.Closeness, Default.BaselineCloseness),
            BaselineBarrier: Pick(catalog.DefaultBaselines, CompanionDimensions.Barrier, Default.BaselineBarrier),
            BaselineWarmth: Pick(catalog.DefaultBaselines, CompanionDimensions.Warmth, Default.BaselineWarmth),
            BaselineEnergy: Pick(catalog.DefaultBaselines, CompanionDimensions.Energy, Default.BaselineEnergy),
            BaselineLingering: Pick(catalog.DefaultBaselines, CompanionDimensions.Lingering, Default.BaselineLingering),
            BaselineFluster: Pick(catalog.DefaultBaselines, CompanionDimensions.Fluster, Default.BaselineFluster),
            HalfLifeClosenessSeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Closeness, Default.HalfLifeClosenessSeconds)),
            HalfLifeBarrierSeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Barrier, Default.HalfLifeBarrierSeconds)),
            HalfLifeWarmthSeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Warmth, Default.HalfLifeWarmthSeconds)),
            HalfLifeEnergySeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Energy, Default.HalfLifeEnergySeconds)),
            HalfLifeLingeringSeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Lingering, Default.HalfLifeLingeringSeconds)),
            HalfLifeFlusterSeconds: Math.Max(60.0, Pick(catalog.HalfLivesSeconds, CompanionDimensions.Fluster, Default.HalfLifeFlusterSeconds)),
            FloorCloseness: Pick(catalog.Floors, CompanionDimensions.Closeness, Default.FloorCloseness),
            FloorBarrier: Pick(catalog.Floors, CompanionDimensions.Barrier, Default.FloorBarrier),
            FloorWarmth: Pick(catalog.Floors, CompanionDimensions.Warmth, Default.FloorWarmth),
            FloorEnergy: Pick(catalog.Floors, CompanionDimensions.Energy, Default.FloorEnergy),
            FloorLingering: Pick(catalog.Floors, CompanionDimensions.Lingering, Default.FloorLingering),
            FloorFluster: Pick(catalog.Floors, CompanionDimensions.Fluster, Default.FloorFluster));

        static double Pick(ImmutableDictionary<string, float> dict, string key, double fallback) =>
            dict is not null && dict.TryGetValue(key, out var val) && !float.IsNaN(val) && !float.IsInfinity(val)
                ? val
                : fallback;
    }
}
