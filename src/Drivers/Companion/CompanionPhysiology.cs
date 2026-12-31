using System.Collections.Immutable;

namespace CognitiveRp.Drivers.Companion;

public sealed record BodyPhysiologySnapshot(
    bool Ok = true,
    double? Energy = null,
    double? Glucose = null,
    double? Stress = null,
    double? MoodValence = null,
    bool Sleeping = false,
    double? Adenosine = null,
    double? RAdenosine = null,
    double? Melatonin = null,
    double? Caffeine = null,
    double? CircShiftHours = null,
    double? CarBoost = null);

public sealed record LifestyleSnapshot(
    bool Sleeping = false,
    bool EffectiveSleeping = false,
    bool Quiet = false);

public sealed record PhysiologyFlags(
    bool BodyFresh,
    bool MaiWeaveFresh,
    bool LowGlucose,
    double? Glucose,
    bool BodySleeping,
    bool MaiWeaveSleeping,
    bool MaiWeaveQuiet,
    bool HighStress,
    bool DrowsyAdenosine,
    bool CaffeineAlert,
    bool MorningGroggy,
    double Adenosine,
    double EffectiveAdenosine,
    double Melatonin,
    double CaffeineMg,
    double CarBoost,
    double CircShiftHours)
{
    public ImmutableArray<string> ToActiveFlagNames()
    {
        var builder = ImmutableArray.CreateBuilder<string>(8);
        if (LowGlucose) builder.Add("low_glucose");
        if (BodySleeping) builder.Add("body_sleeping");
        if (MaiWeaveSleeping) builder.Add("maiweave_sleeping");
        if (MaiWeaveQuiet) builder.Add("maiweave_quiet");
        if (HighStress) builder.Add("high_stress");
        if (MorningGroggy) builder.Add("morning_groggy");
        if (DrowsyAdenosine) builder.Add("drowsy_adenosine");
        if (CaffeineAlert) builder.Add("caffeine_alert");
        return builder.ToImmutable();
    }
}

/// <summary>
/// Borbély Two-Process physiology model (Process S adenosine + Process C melatonin +
/// caffeine Hill antagonism + CAR morning grogginess), fused with optional external snapshots.
/// </summary>
public static class BorbelyPhysiologyModel
{
    public const double DefaultSnapshotTtlSeconds = 900.0;
    private const double AdenosineWakeStart = 0.14;
    private const double AdenosineSleepStart = 0.64;
    private const double AdenosineLowerAsymptote = 0.08;
    private const double WakeTauHours = 18.2;
    private const double SleepTauHours = 4.2;
    private const double CaffeineHalfLifeHours = 5.0;
    private const double CaffeineHillKcMg = 100.0;
    private const double CaffeineHillExponent = 1.5;

    public static (double Adenosine, double EffectiveAdenosine, double Melatonin, double CaffeineMg, double CarBoost, double CircShiftHours, bool InSleepWindow)
        EvaluateCircadianState(
            double wallTs,
            TimeZoneInfo tz,
            int sleepStartHour = 23,
            int sleepEndHour = 7,
            double caffeineIntakeMg = 0.0,
            double caffeineIntakeWallTs = 0.0,
            double circadianShiftHours = 0.0)
    {
        var localDto = ToLocalDateTimeOffset(wallTs, tz);
        double localHour = localDto.Hour + (localDto.Minute / 60.0) + (localDto.Second / 3600.0);

        bool inSleepWindow = IsInWindow(localHour, sleepStartHour, sleepEndHour);

        double hoursSinceWake;
        double hoursSinceSleep;
        if (!inSleepWindow)
        {
            hoursSinceWake = WrapHours(localHour - sleepEndHour);
            hoursSinceSleep = 0.0;
        }
        else
        {
            hoursSinceSleep = WrapHours(localHour - sleepStartHour);
            hoursSinceWake = 0.0;
        }

        // Process S: exponential build-up during wake, exponential clearance during sleep.
        double adenosine = inSleepWindow
            ? AdenosineLowerAsymptote + (AdenosineSleepStart - AdenosineLowerAsymptote) * Math.Exp(-hoursSinceSleep / SleepTauHours)
            : 1.0 - (1.0 - AdenosineWakeStart) * Math.Exp(-hoursSinceWake / WakeTauHours);
        adenosine = Math.Clamp(adenosine, 0.0, 1.0);

        // Process C: circadian melatonin wave peaking around 02:30 local time (shifted by circadianShiftHours).
        double effectiveHour = localHour - circadianShiftHours;
        double melatonin = Math.Clamp(0.5 + 0.5 * Math.Cos((effectiveHour - 2.5) * Math.PI / 12.0), 0.0, 1.0);

        // Caffeine decay + Hill receptor antagonism: r_adenosine = adenosine / (1 + (caf / Kc)^n).
        double caffeineMg = 0.0;
        if (caffeineIntakeMg > 0.0 && caffeineIntakeWallTs > 0.0 && wallTs >= caffeineIntakeWallTs)
        {
            double dtHours = (wallTs - caffeineIntakeWallTs) / 3600.0;
            caffeineMg = caffeineIntakeMg * Math.Pow(0.5, dtHours / CaffeineHalfLifeHours);
        }

        double hillDenominator = 1.0 + Math.Pow(Math.Max(0.0, caffeineMg) / CaffeineHillKcMg, CaffeineHillExponent);
        double effectiveAdenosine = Math.Clamp(adenosine / hillDenominator, 0.0, 1.0);

        // Cortisol Awakening Response (CAR): peaks ~30m after wake within [0, 1.5h].
        double carBoost = 0.0;
        if (!inSleepWindow && hoursSinceWake is >= 0.0 and <= 1.5)
        {
            carBoost = 0.6 * Math.Exp(-Math.Pow((hoursSinceWake - 0.5) / 0.6, 2.0));
        }

        return (adenosine, effectiveAdenosine, melatonin, caffeineMg, carBoost, circadianShiftHours, inSleepWindow);
    }

    /// <summary>
    /// Lightweight post-prandial &amp; fasting glucose curve (mmol/L) fed by CompanionLifeEngine meal slots and chat feeding.
    /// Returns null if no meal baseline has been seeded yet (preserving legacy silent baseline).
    /// </summary>
    public static double? EvaluateAutonomousGlucose(
        double wallTs,
        TimeZoneInfo tz,
        double lastMealWallTs,
        int sleepStartHour = 23,
        int sleepEndHour = 7)
    {
        if (lastMealWallTs <= 0.0 || wallTs < lastMealWallTs)
        {
            return null;
        }

        var localDto = ToLocalDateTimeOffset(wallTs, tz);
        double localHour = localDto.Hour + (localDto.Minute / 60.0);
        if (IsInWindow(localHour, sleepStartHour, sleepEndHour))
        {
            // Overnight hepatic glycogen keeps fasting glucose stable during sleep
            return 4.65;
        }

        double dtHours = (wallTs - lastMealWallTs) / 3600.0;
        // Post-meal smooth bump peaking ~36m after eating (+1.30 mmol/L), decaying smoothly over ~2.5h
        double postMealBump = dtHours <= 4.0
            ? 1.30 * (dtHours / 0.6) * Math.Exp(1.0 - dtHours / 0.6)
            : 0.0;
        // Gentle fasting drift after 3.5h without eating -> dips below 3.85 around ~6.6h fasting
        double fastingDrop = dtHours > 3.5
            ? Math.Min(1.30, (dtHours - 3.5) * 0.36)
            : 0.0;

        return Math.Round(Math.Clamp(4.95 + postMealBump - fastingDrop, 3.60, 6.60), 2);
    }

    public static PhysiologyFlags ComputeFlags(
        double wallTs,
        TimeZoneInfo tz,
        BodyPhysiologySnapshot? bodySnapshot,
        double bodyTs,
        LifestyleSnapshot? lifestyleSnapshot,
        double lifestyleTs,
        double snapshotTtlSeconds = DefaultSnapshotTtlSeconds,
        bool bodyFusionEnabled = true,
        bool lifestyleFusionEnabled = true,
        bool useAutonomousCircadianFallback = false,
        int sleepStartHour = 23,
        int sleepEndHour = 7,
        double caffeineIntakeMg = 0.0,
        double caffeineIntakeWallTs = 0.0,
        double circadianShiftHours = 0.0,
        double? autonomousGlucose = null,
        double lowGlucoseThreshold = 3.85,
        bool allowAutonomousLowGlucose = false,
        bool builtInLifeSleeping = false,
        bool builtInLifeQuiet = false)
    {
        bool bodyFresh = bodyFusionEnabled
            && bodySnapshot is not null
            && bodySnapshot.Ok
            && bodyTs > 0.0
            && (wallTs - bodyTs) <= snapshotTtlSeconds;

        bool mwFresh = lifestyleFusionEnabled
            && lifestyleSnapshot is not null
            && lifestyleTs > 0.0
            && (wallTs - lifestyleTs) <= snapshotTtlSeconds;

        var body = bodyFresh ? bodySnapshot! : null;
        var mw = mwFresh ? lifestyleSnapshot! : null;

        var auto = EvaluateCircadianState(
            wallTs,
            tz,
            sleepStartHour,
            sleepEndHour,
            caffeineIntakeMg,
            caffeineIntakeWallTs,
            circadianShiftHours);

        // External /bridge/body & /bridge/maiweave strictly take precedence when fresh (3.4)
        double? glucose = bodyFresh ? body!.Glucose : autonomousGlucose;
        bool lowGlucose = bodyFresh
            ? (body!.Glucose is < 3.9)
            : (allowAutonomousLowGlucose && autonomousGlucose is double ag && ag < lowGlucoseThreshold);
        bool bodySleeping = (bodyFresh && body!.Sleeping)
            || (!bodyFresh && useAutonomousCircadianFallback && auto.InSleepWindow);
        bool mwSleeping = mwFresh
            ? (mw!.EffectiveSleeping || mw.Sleeping)
            : (lifestyleFusionEnabled && builtInLifeSleeping);
        bool mwQuiet = mwFresh
            ? mw!.Quiet
            : (lifestyleFusionEnabled && builtInLifeQuiet);
        bool highStress = bodyFresh && (body!.Stress ?? 0.0) >= 70.0;

        double ad = body?.Adenosine ?? auto.Adenosine;
        double mel = body?.Melatonin ?? auto.Melatonin;
        double caf = body?.Caffeine ?? auto.CaffeineMg;
        double cShift = body?.CircShiftHours ?? auto.CircShiftHours;
        double carB = body?.CarBoost ?? auto.CarBoost;

        double rAd;
        if (body?.RAdenosine is double explicitRAd)
        {
            rAd = explicitRAd;
        }
        else if (body is not null)
        {
            // When external snapshot supplies adenosine & caffeine without explicit r_adenosine, apply Hill antagonism.
            double denom = 1.0 + Math.Pow(Math.Max(0.0, caf) / CaffeineHillKcMg, CaffeineHillExponent);
            rAd = Math.Clamp(ad / denom, 0.0, 1.0);
        }
        else
        {
            rAd = auto.EffectiveAdenosine;
        }

        bool hasNeuralFields = bodyFresh
            ? (body!.RAdenosine.HasValue || body.Adenosine.HasValue || body.Melatonin.HasValue || body.Caffeine.HasValue || body.CircShiftHours.HasValue || body.CarBoost.HasValue)
            : useAutonomousCircadianFallback;

        bool awakeNow = (bodyFresh && !body!.Sleeping) || (!bodyFresh && useAutonomousCircadianFallback && !auto.InSleepWindow);

        bool drowsyAdenosine = hasNeuralFields && awakeNow && (
            rAd >= 0.68 || (mel >= 0.65 && rAd >= 0.48));

        bool caffeineAlert = hasNeuralFields && awakeNow && (
            caf >= 80.0 && ad >= 0.55 && rAd < 0.42);

        bool morningGroggy = hasNeuralFields && awakeNow && (
            cShift >= 0.8 && carB >= 0.25);

        return new PhysiologyFlags(
            BodyFresh: bodyFresh,
            MaiWeaveFresh: mwFresh,
            LowGlucose: lowGlucose,
            Glucose: glucose,
            BodySleeping: bodySleeping,
            MaiWeaveSleeping: mwSleeping,
            MaiWeaveQuiet: mwQuiet,
            HighStress: highStress,
            DrowsyAdenosine: drowsyAdenosine,
            CaffeineAlert: caffeineAlert,
            MorningGroggy: morningGroggy,
            Adenosine: ad,
            EffectiveAdenosine: rAd,
            Melatonin: mel,
            CaffeineMg: caf,
            CarBoost: carB,
            CircShiftHours: cShift);
    }

    public static DateTimeOffset ToLocalDateTimeOffset(double unixSeconds, TimeZoneInfo tz)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unixSeconds * 1000.0));
        return TimeZoneInfo.ConvertTime(utc, tz);
    }

    private static bool IsInWindow(double localHour, int startHour, int endHour)
    {
        int sh = ((startHour % 24) + 24) % 24;
        int eh = ((endHour % 24) + 24) % 24;
        if (sh == eh) return false;
        if (sh > eh) return localHour >= sh || localHour < eh;
        return localHour >= sh && localHour < eh;
    }

    private static double WrapHours(double delta) => ((delta % 24.0) + 24.0) % 24.0;
}
