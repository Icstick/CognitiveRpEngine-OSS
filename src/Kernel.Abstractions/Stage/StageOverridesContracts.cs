using System.Collections.Immutable;

namespace CognitiveRp.Kernel.Abstractions.Stage;

/// <summary>H6 Hook: Pre-send Glass-Box live overrides targeting Tier-2 only (0 cache invalidation).</summary>
public sealed record UserOverrides(
    ImmutableArray<string> PinnedKeys,
    ImmutableArray<string> MutedKeys,
    string? SwappedBeatId = null,
    string? DirectorSlip = null,
    float? TensionOverride = null);
