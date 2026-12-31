using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Drivers;

namespace CognitiveRp.Drivers.Theatre;

public enum SevereDeviationKind : byte
{
    None = 0,
    PhysicalAttack = 1,
    DrawWeapon = 2,
    WalkOut = 3,
    FlipTableOrDestroy = 4,
    ExternalSignal = 5
}

public sealed record BeatAbortResult(
    bool BeatAborted,
    SevereDeviationKind Kind,
    string? MatchedCue,
    float ShockScore);

/// <summary>
/// Deterministic severe-deviation detector (&lt;0.1ms) acting as an escape valve to abort
/// scripted beats when the player commits sudden violence, draws a weapon, flips a table, or walks out.
/// </summary>
public sealed class BeatAbortDetector
{
    private static readonly (string Pattern, SevereDeviationKind Kind, float Shock)[] Patterns =
    [
        // Physical attack
        ("攻击", SevereDeviationKind.PhysicalAttack, 0.95f),
        ("袭击", SevereDeviationKind.PhysicalAttack, 0.95f),
        ("刺向", SevereDeviationKind.PhysicalAttack, 0.98f),
        ("捅", SevereDeviationKind.PhysicalAttack, 0.98f),
        ("砍向", SevereDeviationKind.PhysicalAttack, 0.98f),
        ("挥拳", SevereDeviationKind.PhysicalAttack, 0.90f),
        ("扼住", SevereDeviationKind.PhysicalAttack, 0.92f),
        ("开枪", SevereDeviationKind.PhysicalAttack, 1.00f),
        ("attack", SevereDeviationKind.PhysicalAttack, 0.95f),
        ("stab", SevereDeviationKind.PhysicalAttack, 0.98f),
        ("shoot", SevereDeviationKind.PhysicalAttack, 1.00f),
        ("punch", SevereDeviationKind.PhysicalAttack, 0.90f),

        // Draw weapon
        ("拔刀", SevereDeviationKind.DrawWeapon, 0.90f),
        ("抽刀", SevereDeviationKind.DrawWeapon, 0.90f),
        ("拔剑", SevereDeviationKind.DrawWeapon, 0.90f),
        ("拔枪", SevereDeviationKind.DrawWeapon, 0.95f),
        ("掏出枪", SevereDeviationKind.DrawWeapon, 0.95f),
        ("亮出匕首", SevereDeviationKind.DrawWeapon, 0.88f),
        ("draw weapon", SevereDeviationKind.DrawWeapon, 0.90f),
        ("draws a weapon", SevereDeviationKind.DrawWeapon, 0.90f),
        ("draws weapon", SevereDeviationKind.DrawWeapon, 0.90f),
        ("pulls a gun", SevereDeviationKind.DrawWeapon, 0.95f),
        ("pulls a knife", SevereDeviationKind.DrawWeapon, 0.92f),

        // Flip table / destroy prop
        ("掀桌", SevereDeviationKind.FlipTableOrDestroy, 0.88f),
        ("掀翻", SevereDeviationKind.FlipTableOrDestroy, 0.88f),
        ("翻桌", SevereDeviationKind.FlipTableOrDestroy, 0.88f),
        ("砸碎", SevereDeviationKind.FlipTableOrDestroy, 0.82f),
        ("摔碎", SevereDeviationKind.FlipTableOrDestroy, 0.82f),
        ("flip table", SevereDeviationKind.FlipTableOrDestroy, 0.88f),
        ("flips the table", SevereDeviationKind.FlipTableOrDestroy, 0.88f),
        ("flips table", SevereDeviationKind.FlipTableOrDestroy, 0.88f),

        // Walk out
        ("摔门而出", SevereDeviationKind.WalkOut, 0.85f),
        ("摔门离开", SevereDeviationKind.WalkOut, 0.85f),
        ("夺门而出", SevereDeviationKind.WalkOut, 0.85f),
        ("头也不回地走", SevereDeviationKind.WalkOut, 0.82f),
        ("转身离开", SevereDeviationKind.WalkOut, 0.78f),
        ("直接走掉", SevereDeviationKind.WalkOut, 0.78f),
        ("walk out", SevereDeviationKind.WalkOut, 0.85f),
        ("walks out", SevereDeviationKind.WalkOut, 0.85f),
        ("storms out", SevereDeviationKind.WalkOut, 0.85f),
        ("slams the door", SevereDeviationKind.WalkOut, 0.82f)
    ];

    public BeatAbortResult Detect(in TurnContext ctx, in TurnSignals signals)
    {
        if (!string.IsNullOrWhiteSpace(ctx.UserInputText))
        {
            string text = ctx.UserInputText;
            foreach ((string pattern, SevereDeviationKind kind, float shock) in Patterns)
            {
                if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return new BeatAbortResult(true, kind, pattern, shock);
                }
            }
        }

        if (signals.HasSevereDeviation)
        {
            return new BeatAbortResult(true, SevereDeviationKind.ExternalSignal, "signals.HasSevereDeviation", 0.85f);
        }

        return new BeatAbortResult(false, SevereDeviationKind.None, null, 0f);
    }
}
