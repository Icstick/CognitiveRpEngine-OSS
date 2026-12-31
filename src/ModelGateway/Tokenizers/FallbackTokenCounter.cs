using CognitiveRp.Kernel.Abstractions.ModelGateway;

namespace CognitiveRp.ModelGateway.Tokenizers;

/// <summary>
/// Tier-3 conservative CJK/Latin estimator: Ceiling((cjk * 1.15 + other * 0.45) * 1.15).
/// </summary>
public sealed class FallbackTokenCounter : ITokenCounter
{
    public static FallbackTokenCounter Instance { get; } = new();

    public int CountTokens(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        int cjkCount = 0;
        int otherCount = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsCjk(c))
            {
                cjkCount++;
            }
            else
            {
                otherCount++;
            }
        }

        return (int)Math.Ceiling((cjkCount * 1.15 + otherCount * 0.45) * 1.15);
    }

    public bool AssertNoBoundaryMerge(string userPureTail, string tier2Head)
    {
        ArgumentNullException.ThrowIfNull(userPureTail);
        ArgumentNullException.ThrowIfNull(tier2Head);

        if (userPureTail.Length == 0 || tier2Head.Length == 0)
        {
            return true;
        }

        char tail = userPureTail[^1];
        char head = tier2Head[0];

        // Require explicit newline or structural sentinel boundary separation
        if (userPureTail.EndsWith("\n\n", StringComparison.Ordinal) || tail == '\n' || head == '\n')
        {
            return true;
        }

        // Adjacent ASCII word chars or adjacent digits can merge under BPE
        if (IsAsciiWord(tail) && IsAsciiWord(head))
        {
            return false;
        }

        return char.IsWhiteSpace(tail) || char.IsWhiteSpace(head);
    }

    private static bool IsCjk(char c)
        => (c >= '\u4E00' && c <= '\u9FFF')
        || (c >= '\u3400' && c <= '\u4DBF')
        || (c >= '\uF900' && c <= '\uFAFF')
        || (c >= '\u3040' && c <= '\u30FF')
        || (c >= '\uAC00' && c <= '\uD7AF');

    private static bool IsAsciiWord(char c)
        => (c >= 'a' && c <= 'z')
        || (c >= 'A' && c <= 'Z')
        || (c >= '0' && c <= '9')
        || c == '_';
}
