using CognitiveRp.Kernel.Abstractions.Drivers;

namespace CognitiveRp.Drivers.Companion;

public sealed record GroupAirDecision(
    bool ShouldSpeak,
    double Probability,
    double Logit,
    string BlockedBy);

/// <summary>
/// p5 Group Air-Reading Gate with calibrated logistic weights and 30s unmentioned cooldown.
/// </summary>
public sealed class GroupAirReadingGate
{
    public const double Intercept = -1.55;
    public const double WeightMentionBot = 1.75;
    public const double WeightRecentSelfRatio = 0.95;
    public const double WeightPendingCount = 0.065;
    public const double WeightMentionOther = -1.12;
    public const double WeightMediaOnly = -1.03;

    public const double DefaultCooldownSeconds = 30.0;
    public const double DefaultSpeakThreshold = 0.50;

    public double CooldownSeconds { get; private set; }
    public double SpeakThreshold { get; private set; }

    public GroupAirReadingGate(
        double cooldownSeconds = DefaultCooldownSeconds,
        double speakThreshold = DefaultSpeakThreshold)
    {
        CooldownSeconds = Math.Max(0.0, cooldownSeconds);
        SpeakThreshold = Math.Clamp(speakThreshold, 0.0, 1.0);
    }

    public void UpdateParameters(double? cooldownSeconds = null, double? speakThreshold = null)
    {
        if (cooldownSeconds.HasValue)
        {
            CooldownSeconds = Math.Max(0.0, cooldownSeconds.Value);
        }
        if (speakThreshold.HasValue)
        {
            SpeakThreshold = Math.Clamp(speakThreshold.Value, 0.0, 1.0);
        }
    }

    public GroupAirDecision Evaluate(in TurnSignals signals, double wallTs)
    {
        double logit = ComputeLogit(in signals);
        double prob = 1.0 / (1.0 + Math.Exp(-logit));

        if (!signals.MentionsBot
            && signals.LastBotSendTs > 0.0
            && (wallTs - signals.LastBotSendTs) < CooldownSeconds)
        {
            return new GroupAirDecision(
                ShouldSpeak: false,
                Probability: prob,
                Logit: logit,
                BlockedBy: "unmentioned_cooldown_30s");
        }

        if (prob < SpeakThreshold)
        {
            return new GroupAirDecision(
                ShouldSpeak: false,
                Probability: prob,
                Logit: logit,
                BlockedBy: "below_air_threshold");
        }

        return new GroupAirDecision(
            ShouldSpeak: true,
            Probability: prob,
            Logit: logit,
            BlockedBy: string.Empty);
    }

    public static double ComputeLogit(in TurnSignals signals) =>
        Intercept
        + (signals.MentionsBot ? WeightMentionBot : 0.0)
        + (WeightRecentSelfRatio * Math.Clamp(signals.RecentSelfMessageRatio, 0.0, 1.0))
        + (WeightPendingCount * Math.Max(0, signals.PendingGroupMessages))
        + (signals.MentionsOther ? WeightMentionOther : 0.0)
        + (signals.IsMediaOnly && !signals.MentionsBot ? WeightMediaOnly : 0.0);
}
