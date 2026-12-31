using System.Text;

namespace CognitiveRp.Drivers.Theatre;

/// <summary>
/// Tier-2 P0 Whisper formatter pinning anti-sycophancy 硬底线(Commitment) FIRST (&lt;= 120 chars):
/// 【本拍坐标】硬底线(Commitment)：...；诉求(Want)：...；摩擦(Friction)：...；收尾留钩：...。
/// Never truncates 硬底线(Commitment) in favor of lower-priority fields.
/// </summary>
public sealed class Tier2WhisperFormatter
{
    public const int DefaultMaxLength = 120;

    private const string PrefixCommitment = "【本拍坐标】硬底线(Commitment)：";
    private const string SepWant = "；诉求(Want)：";
    private const string SepFriction = "；摩擦(Friction)：";
    private const string SepHook = "；收尾留钩：";
    private const string SuffixPeriod = "。";

    public static string FormatBeatWhisper(
        string commitmentAnchor,
        string? actorWant,
        string? activeFriction,
        string? hookType,
        int maxLength = DefaultMaxLength)
    {
        int cap = Math.Max(40, maxLength);
        string commitment = SanitizeField(commitmentAnchor, "守住立场");
        string want = SanitizeField(actorWant, "稳住当前局面");
        string friction = SanitizeField(activeFriction, "不迎合退让");
        string hook = SanitizeField(hookType, "悬而未决");

        string full = $"{PrefixCommitment}{commitment}{SepWant}{want}{SepFriction}{friction}{SepHook}{hook}{SuffixPeriod}";
        if (full.Length <= cap)
        {
            return full;
        }

        // Preserve 硬底线(Commitment) FIRST. Progressively trim hook -> friction -> want.
        int fixedBaseWithoutFields = PrefixCommitment.Length + SepWant.Length + SepFriction.Length + SepHook.Length + SuffixPeriod.Length;
        int remaining = cap - fixedBaseWithoutFields;

        if (remaining <= 0)
        {
            // Extreme cap edge-case: keep commitment first cleanly within cap.
            string minimal = $"{PrefixCommitment}{commitment}{SuffixPeriod}";
            return minimal.Length <= cap ? minimal : minimal[..cap];
        }

        // Reserve commitment intact (unless commitment alone exceeds cap - Prefix - Period).
        int maxCommitmentBudget = Math.Max(8, cap - PrefixCommitment.Length - SuffixPeriod.Length);
        if (commitment.Length > maxCommitmentBudget)
        {
            commitment = commitment[..maxCommitmentBudget];
        }

        int budgetForRest = remaining - commitment.Length;
        if (budgetForRest <= 0)
        {
            // Drop hook/friction/want gracefully rather than clipping Commitment!
            string cOnly = $"{PrefixCommitment}{commitment}{SuffixPeriod}";
            return cOnly.Length <= cap ? cOnly : cOnly[..cap];
        }

        // Allocate remaining budget across want, friction, hook (minimum 2 chars each if included)
        if (budgetForRest < 6)
        {
            string wantOnly = $"{PrefixCommitment}{commitment}{SepWant}{want[..Math.Min(want.Length, Math.Max(1, cap - PrefixCommitment.Length - commitment.Length - SepWant.Length - SuffixPeriod.Length))]}{SuffixPeriod}";
            if (wantOnly.Length <= cap)
            {
                return wantOnly;
            }

            return $"{PrefixCommitment}{commitment}{SuffixPeriod}";
        }

        // Distribute: keep want & friction crisp, trim hook first, then friction, then want
        int wantLen = Math.Min(want.Length, Math.Max(2, budgetForRest / 2));
        int remAfterWant = budgetForRest - wantLen;
        int frictionLen = Math.Min(friction.Length, Math.Max(2, (remAfterWant * 2) / 3));
        int hookLen = Math.Min(hook.Length, Math.Max(1, remAfterWant - frictionLen));

        // Rebalance any unused space
        int unused = budgetForRest - (wantLen + frictionLen + hookLen);
        if (unused > 0 && wantLen < want.Length)
        {
            int add = Math.Min(unused, want.Length - wantLen);
            wantLen += add;
            unused -= add;
        }
        if (unused > 0 && frictionLen < friction.Length)
        {
            int add = Math.Min(unused, friction.Length - frictionLen);
            frictionLen += add;
            unused -= add;
        }
        if (unused > 0 && hookLen < hook.Length)
        {
            int add = Math.Min(unused, hook.Length - hookLen);
            hookLen += add;
        }

        string formatted =
            $"{PrefixCommitment}{commitment}" +
            $"{SepWant}{want[..wantLen]}" +
            $"{SepFriction}{friction[..frictionLen]}" +
            $"{SepHook}{hook[..hookLen]}{SuffixPeriod}";

        return formatted.Length <= cap ? formatted : formatted[..cap];
    }

    public static string ComposeTier2P0Cue(
        string whisperCoordinateLine,
        string? spatialMicroAnchor = null,
        IReadOnlyList<string>? pretendUnawareLocks = null,
        IReadOnlyList<string>? rumorTraceCues = null,
        string? directorSlip = null,
        bool beatAborted = false,
        string? abortCue = null)
    {
        var sb = new StringBuilder(256);
        sb.Append(whisperCoordinateLine);

        if (beatAborted)
        {
            sb.Append('\n').Append("【节拍中断】").Append(string.IsNullOrWhiteSpace(abortCue)
                ? "对方突发越界行动，中止原定节拍并按硬底线即刻反应。"
                : abortCue);
        }

        if (!string.IsNullOrWhiteSpace(spatialMicroAnchor))
        {
            sb.Append('\n').Append(spatialMicroAnchor);
        }

        if (pretendUnawareLocks is not null)
        {
            foreach (string lockText in pretendUnawareLocks)
            {
                if (!string.IsNullOrWhiteSpace(lockText))
                {
                    sb.Append('\n').Append(lockText);
                }
            }
        }

        if (rumorTraceCues is not null && rumorTraceCues.Count > 0)
        {
            sb.Append('\n').Append("【风声余波】").Append(rumorTraceCues[0]);
        }

        if (!string.IsNullOrWhiteSpace(directorSlip))
        {
            sb.Append('\n').Append("【导演手卡】").Append(directorSlip.Trim());
        }

        return sb.ToString();
    }

    private static string SanitizeField(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value.Trim().Replace('\n', ' ').Replace('\r', ' ');
    }
}
