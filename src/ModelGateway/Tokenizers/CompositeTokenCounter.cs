using CognitiveRp.Kernel.Abstractions.ModelGateway;

namespace CognitiveRp.ModelGateway.Tokenizers;

/// <summary>
/// 3-Tier composite ITokenCounter:
/// Tier 1 (HfBpeTokenizer) -> Tier 2 (GgufTokenizer) -> Tier 3 (FallbackTokenCounter).
/// </summary>
public sealed class CompositeTokenCounter : ITokenCounter
{
    private readonly ITokenCounter _active;

    public CompositeTokenCounter(
        HfBpeTokenizer? hfBpe = null,
        GgufTokenizer? gguf = null,
        FallbackTokenCounter? fallback = null)
    {
        HfBpe = hfBpe;
        Gguf = gguf;
        Fallback = fallback ?? FallbackTokenCounter.Instance;
        _active = (ITokenCounter?)hfBpe ?? (ITokenCounter?)gguf ?? Fallback;
    }

    public HfBpeTokenizer? HfBpe { get; }
    public GgufTokenizer? Gguf { get; }
    public FallbackTokenCounter Fallback { get; }

    public int ActiveTier => _active switch
    {
        HfBpeTokenizer => 1,
        GgufTokenizer => 2,
        _ => 3
    };

    public int CountTokens(ReadOnlySpan<char> text) => _active.CountTokens(text);

    public bool AssertNoBoundaryMerge(string userPureTail, string tier2Head)
        => _active.AssertNoBoundaryMerge(userPureTail, tier2Head);
}
