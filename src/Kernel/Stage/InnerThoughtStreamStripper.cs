using System.Text;

namespace CognitiveRp.Kernel.Stage;

public sealed record StrippedTurnOutput(
    string SharedTier1bText,
    IReadOnlyList<string> PrivateThoughts,
    bool HadUnclosedTrailingThought);

/// <summary>
/// &lt;0.1ms streaming FSM stripping 『……』 inner thoughts from shared Tier-1b into per-actor PrivateThought.
/// Fail-closed: if generation truncates or aborts with an unclosed trailing 『..., the entire unclosed tail
/// is redirected into PrivateThought and never leaked into Tier-1b.
/// </summary>
public sealed class InnerThoughtStreamStripper
{
    private readonly StringBuilder _sharedBuilder = new();
    private readonly StringBuilder _thoughtBuf = new();
    private readonly List<string> _completedThoughts = [];
    private int _thoughtDepth;

    public string ProcessChunk(string deltaText, bool isCompleted = false, string? finishReason = null)
    {
        if (string.IsNullOrEmpty(deltaText))
        {
            return isCompleted ? FinalizeAndFlushOnComplete(finishReason) : string.Empty;
        }

        var emittedShared = new StringBuilder(deltaText.Length);

        foreach (char c in deltaText)
        {
            if (c == '『')
            {
                if (_thoughtDepth == 0)
                {
                    _thoughtBuf.Clear();
                }
                else
                {
                    _thoughtBuf.Append(c);
                }
                _thoughtDepth++;
            }
            else if (c == '』' && _thoughtDepth > 0)
            {
                _thoughtDepth--;
                if (_thoughtDepth == 0)
                {
                    string thought = _thoughtBuf.ToString().Trim();
                    if (!string.IsNullOrEmpty(thought))
                    {
                        _completedThoughts.Add(thought);
                    }
                    _thoughtBuf.Clear();
                }
                else
                {
                    _thoughtBuf.Append(c);
                }
            }
            else if (_thoughtDepth > 0)
            {
                _thoughtBuf.Append(c);
            }
            else
            {
                emittedShared.Append(c);
                _sharedBuilder.Append(c);
            }
        }

        if (isCompleted)
        {
            FinalizeAndFlushOnComplete(finishReason);
        }

        return emittedShared.ToString();
    }

    public StrippedTurnOutput FinalizeOnAbortOrComplete(string? finishReason = null)
    {
        bool hadUnclosed = false;
        if (_thoughtDepth > 0 || _thoughtBuf.Length > 0)
        {
            hadUnclosed = true;
            string unclosed = _thoughtBuf.ToString().Trim();
            if (!string.IsNullOrEmpty(unclosed))
            {
                _completedThoughts.Add(unclosed);
            }
            _thoughtBuf.Clear();
            _thoughtDepth = 0;
        }

        return new StrippedTurnOutput(
            SharedTier1bText: _sharedBuilder.ToString().Trim(),
            PrivateThoughts: [.. _completedThoughts],
            HadUnclosedTrailingThought: hadUnclosed);
    }

    private string FinalizeAndFlushOnComplete(string? finishReason)
    {
        _ = FinalizeOnAbortOrComplete(finishReason);
        return string.Empty;
    }

    public static StrippedTurnOutput StripFullText(string fullText, string? finishReason = null)
    {
        var stripper = new InnerThoughtStreamStripper();
        stripper.ProcessChunk(fullText, isCompleted: true, finishReason: finishReason);
        return stripper.FinalizeOnAbortOrComplete(finishReason);
    }
}
