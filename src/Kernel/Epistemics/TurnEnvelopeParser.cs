using System.Collections.Immutable;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Epistemics;

namespace CognitiveRp.Kernel.Epistemics;

public enum ParseStatus
{
    Ok,
    RequiresUserConfirmation
}

public sealed record AmbiguitySpan(
    int Start,
    int Length,
    string Reason,
    string OffendingText);

public sealed record TurnParseResult(
    ParseStatus Status,
    TurnEnvelope? Envelope,
    ImmutableArray<AmbiguitySpan> Ambiguities);

public sealed record TurnParseInput(
    string SceneId,
    string SpeakerId,
    ImmutableArray<string> PresentCast,
    ImmutableDictionary<string, string>? ImpairedCast,
    ImmutableHashSet<string>? KnownCast,
    double WallTs,
    double SceneTs,
    string PrimaryText,
    string? PrivateThoughtSlot = null,
    string? WhisperSlot = null,
    ImmutableArray<string> WhisperRecipients = default,
    string? NarratorOocSlot = null,
    bool AllowPublicMentions = false);

public static partial class TurnEnvelopeParser
{
    private static readonly string[] BareMentalVerbs = ["内心", "心想", "暗道", "盘算"];

    [GeneratedRegex(@"(?<![A-Za-z0-9._-])@(?<actor>[\p{L}\p{N}_\-]+)\s*[:：]\s*(?<body1>[^\r\n]+)", RegexOptions.Compiled)]
    private static partial Regex WhisperPattern();

    public static TurnParseResult Parse(TurnParseInput input)
    {
        var ambiguities = new List<AmbiguitySpan>();
        string primary = input.PrimaryText ?? string.Empty;

        // Validate brackets & quotes in primary text (Fail-Closed)
        DetectBracketAndQuoteAmbiguities(primary, ambiguities);

        // Validate bare mental-verb prefixes outside brackets
        DetectBareMentalPrefixes(primary, ambiguities);

        // Validate @ActorName references
        DetectWhisperAmbiguities(primary, input.KnownCast, input.PresentCast, input.AllowPublicMentions, ambiguities);

        if (ambiguities.Count > 0)
        {
            return new TurnParseResult(
                ParseStatus.RequiresUserConfirmation,
                null,
                [.. ambiguities]);
        }

        var spans = new List<ChannelSpan>();
        int spanIdx = 0;

        // 1. Parse single-box primary text into lossless channels
        ParsePrimarySpans(primary, input.SpeakerId, input.PresentCast, spans, ref spanIdx);

        // 2. Explicit dual-slot secondary channels (0ms lossless)
        if (!string.IsNullOrWhiteSpace(input.PrivateThoughtSlot))
        {
            spans.Add(new ChannelSpan(
                $"sp_{spanIdx++}",
                ChannelKind.PrivateThought,
                input.PrivateThoughtSlot.Trim(),
                [input.SpeakerId],
                ["internal"]));
        }

        if (!string.IsNullOrWhiteSpace(input.WhisperSlot))
        {
            var recipients = input.WhisperRecipients.IsDefaultOrEmpty
                ? ImmutableArray.Create(input.SpeakerId)
                : input.WhisperRecipients.Add(input.SpeakerId).Distinct(StringComparer.Ordinal).ToImmutableArray();

            spans.Add(new ChannelSpan(
                $"sp_{spanIdx++}",
                ChannelKind.Whisper,
                input.WhisperSlot.Trim(),
                recipients,
                ["auditory_quiet"]));
        }

        if (!string.IsNullOrWhiteSpace(input.NarratorOocSlot))
        {
            spans.Add(new ChannelSpan(
                $"sp_{spanIdx++}",
                ChannelKind.NarratorOoc,
                input.NarratorOocSlot.Trim(),
                ["*"],
                ["ooc"]));
        }

        var envelope = new TurnEnvelope(
            EnvelopeId: $"env_{Guid.NewGuid():N}",
            NodeId: 0,
            SceneId: input.SceneId,
            SpeakerId: input.SpeakerId,
            PresentCast: input.PresentCast.IsDefault ? ImmutableArray<string>.Empty : input.PresentCast,
            ImpairedCast: input.ImpairedCast ?? ImmutableDictionary<string, string>.Empty,
            Spans: [.. spans],
            WallTs: input.WallTs,
            SceneTs: input.SceneTs);

        return new TurnParseResult(ParseStatus.Ok, envelope, ImmutableArray<AmbiguitySpan>.Empty);
    }

    private static void DetectBracketAndQuoteAmbiguities(string text, List<AmbiguitySpan> ambiguities)
    {
        var stack = new Stack<(char Open, int Index)>();

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '(':
                case '（':
                case '“':
                case '『':
                    stack.Push((c, i));
                    break;

                case ')':
                case '）':
                case '”':
                case '』':
                    if (stack.Count == 0)
                    {
                        ambiguities.Add(new AmbiguitySpan(i, 1, $"Unmatched closing delimiter '{c}'.", c.ToString()));
                    }
                    else
                    {
                        var (open, openIdx) = stack.Pop();
                        if (!DelimitersMatch(open, c))
                        {
                            ambiguities.Add(new AmbiguitySpan(
                                openIdx,
                                i - openIdx + 1,
                                $"Mismatched delimiters '{open}' and '{c}'.",
                                text.Substring(openIdx, i - openIdx + 1)));
                        }
                    }
                    break;

                case '"':
                    if (stack.Count > 0 && stack.Peek().Open == '"')
                    {
                        stack.Pop();
                    }
                    else if (stack.Any(static entry => entry.Open == '"'))
                    {
                        var (topOpen, topIdx) = stack.Peek();
                        ambiguities.Add(new AmbiguitySpan(
                            topIdx,
                            i - topIdx + 1,
                            $"Interleaved/mismatched ASCII quote '\"' inside unclosed '{topOpen}'.",
                            text.Substring(topIdx, i - topIdx + 1)));
                    }
                    else
                    {
                        stack.Push(('"', i));
                    }
                    break;
            }
        }

        while (stack.Count > 0)
        {
            var (open, openIdx) = stack.Pop();
            string msg = open == '"'
                ? "Unclosed ASCII double quote '\"'."
                : $"Unclosed opening delimiter '{open}'.";
            ambiguities.Add(new AmbiguitySpan(
                openIdx,
                text.Length - openIdx,
                msg,
                text[openIdx..]));
        }
    }

    private static bool DelimitersMatch(char open, char close) => (open, close) switch
    {
        ('(', ')') => true,
        ('（', '）') => true,
        ('“', '”') => true,
        ('『', '』') => true,
        ('"', '"') => true,
        _ => false
    };

    private static void DetectBareMentalPrefixes(string text, List<AmbiguitySpan> ambiguities)
    {
        // Build mask of characters inside enclosing parentheses/brackets
        var insideParen = new bool[text.Length];
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '(' or '（' or '『')
            {
                depth++;
                insideParen[i] = true;
            }
            else if (c is ')' or '）' or '』')
            {
                insideParen[i] = true;
                if (depth > 0) depth--;
            }
            else if (depth > 0)
            {
                insideParen[i] = true;
            }
        }

        foreach (string verb in BareMentalVerbs)
        {
            int searchFrom = 0;
            while (searchFrom < text.Length)
            {
                int idx = text.IndexOf(verb, searchFrom, StringComparison.Ordinal);
                if (idx < 0) break;
                searchFrom = idx + verb.Length;

                if (insideParen[idx])
                {
                    continue;
                }

                // Bare mental verb prefix at line start or after any whitespace/punctuation/quote/symbol boundary
                bool atBoundary = idx == 0 ||
                                  char.IsWhiteSpace(text[idx - 1]) ||
                                  char.IsPunctuation(text[idx - 1]) ||
                                  char.IsSymbol(text[idx - 1]);
                int after = idx + verb.Length;
                bool looksLikePrefix = after < text.Length && (text[after] is ':' or '：' or ' ' or '\t');
                if (atBoundary && looksLikePrefix)
                {
                    int lineEnd = text.IndexOfAny(['\r', '\n'], idx);
                    int len = (lineEnd < 0 ? text.Length : lineEnd) - idx;
                    ambiguities.Add(new AmbiguitySpan(
                        idx,
                        len,
                        $"Bare mental-verb prefix '{verb}' must be enclosed in parentheses (e.g. （{verb}：...）) to prevent leaking thoughts as observable actions.",
                        text.Substring(idx, len)));
                }
            }
        }
    }

    private static void DetectWhisperAmbiguities(
        string text,
        ImmutableHashSet<string>? knownCast,
        ImmutableArray<string> presentCast,
        bool allowPublicMentions,
        List<AmbiguitySpan> ambiguities)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '@') continue;
            if (i > 0 && IsEmailLocalPartChar(text[i - 1])) continue; // Ignore email-like tokens only

            int j = i + 1;
            while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] is '_' or '-'))
            {
                j++;
            }

            if (j == i + 1)
            {
                if (!allowPublicMentions)
                {
                    ambiguities.Add(new AmbiguitySpan(i, 1, "Dangling '@' without target actor name.", "@"));
                }
                continue;
            }

            if (allowPublicMentions)
            {
                // In Companion / group-chat mode, bare "@Name hello" is a normal public mention.
                // Only treat "@Actor: secret" (explicit colon syntax) as a whisper requiring cast validation.
                int k = j;
                while (k < text.Length && (text[k] == ' ' || text[k] == '\t'))
                {
                    k++;
                }

                if (k >= text.Length || text[k] is not (':' or '：'))
                {
                    continue;
                }
            }

            string actor = text[(i + 1)..j];
            bool known = knownCast is not null
                ? knownCast.Contains(actor)
                : (!presentCast.IsDefaultOrEmpty && presentCast.Contains(actor, StringComparer.Ordinal));

            if (knownCast is not null || !presentCast.IsDefaultOrEmpty)
            {
                if (!known)
                {
                    ambiguities.Add(new AmbiguitySpan(
                        i,
                        j - i,
                        $"Unresolved whisper target '@{actor}' not in scene cast.",
                        text[i..j]));
                }
            }
        }
    }

    private static void ParsePrimarySpans(
        string text,
        string speakerId,
        ImmutableArray<string> presentCast,
        List<ChannelSpan> spans,
        ref int spanIdx)
    {
        ImmutableArray<string> publicAudience = presentCast.IsDefaultOrEmpty
            ? ImmutableArray<string>.Empty
            : presentCast;

        int i = 0;
        int plainStart = 0;
        int localIdx = spanIdx;

        void FlushPlain(int end)
        {
            if (end <= plainStart) return;
            string slice = text[plainStart..end].Trim();
            if (!string.IsNullOrEmpty(slice))
            {
                spans.Add(new ChannelSpan(
                    $"sp_{localIdx++}",
                    ChannelKind.ObservableAction,
                    slice,
                    publicAudience,
                    ["visual"]));
            }
        }

        while (i < text.Length)
        {
            // 1. OOC ((...)) or （（...））
            if (i + 1 < text.Length && ((text[i] == '(' && text[i + 1] == '(') || (text[i] == '（' && text[i + 1] == '（')))
            {
                char closeChar = text[i] == '(' ? ')' : '）';
                int closeIdx = text.IndexOf(new string(closeChar, 2), i + 2, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    FlushPlain(i);
                    string inner = text[(i + 2)..closeIdx].Trim();
                    if (!string.IsNullOrEmpty(inner))
                    {
                        spans.Add(new ChannelSpan(
                            $"sp_{localIdx++}",
                            ChannelKind.NarratorOoc,
                            inner,
                            ["*"],
                            ["ooc"]));
                    }
                    i = closeIdx + 2;
                    plainStart = i;
                    continue;
                }
            }

            // 2. Whisper @Actor: ...
            if (text[i] == '@' && (i == 0 || !IsEmailLocalPartChar(text[i - 1])))
            {
                Match m = WhisperPattern().Match(text, i);
                if (m.Success && m.Index == i)
                {
                    FlushPlain(i);
                    string target = m.Groups["actor"].Value;
                    string body = m.Groups["body1"].Value.Trim();
                    if (!string.IsNullOrEmpty(body))
                    {
                        var aud = string.Equals(target, speakerId, StringComparison.Ordinal)
                            ? ImmutableArray.Create(speakerId)
                            : ImmutableArray.Create(speakerId, target);
                        spans.Add(new ChannelSpan(
                            $"sp_{localIdx++}",
                            ChannelKind.Whisper,
                            body,
                            aud,
                            ["auditory_quiet"]));
                    }
                    i = m.Index + m.Length;
                    plainStart = i;
                    continue;
                }
            }

            // 3. Parenthetical PrivateThought: （内心：...）, (心想: ...), 『...』
            if (text[i] is '(' or '（' or '『')
            {
                char close = text[i] switch
                {
                    '(' => ')',
                    '（' => '）',
                    '『' => '』',
                    _ => ')'
                };
                int closeIdx = FindMatchingClose(text, i, text[i], close);
                if (closeIdx > i)
                {
                    string inner = text[(i + 1)..closeIdx].Trim();
                    string thoughtBody = string.Empty;
                    if (text[i] == '『' || TryStripThoughtPrefix(inner, out thoughtBody))
                    {
                        FlushPlain(i);
                        string finalBody = text[i] == '『' ? inner : thoughtBody;
                        if (!string.IsNullOrEmpty(finalBody))
                        {
                            spans.Add(new ChannelSpan(
                                $"sp_{localIdx++}",
                                ChannelKind.PrivateThought,
                                finalBody,
                                [speakerId],
                                ["internal"]));
                        }
                        i = closeIdx + 1;
                        plainStart = i;
                        continue;
                    }
                }
            }

            // 4. Quoted PublicSpeech “...” or "..."
            if (text[i] is '“' or '"')
            {
                char close = text[i] == '“' ? '”' : '"';
                int closeIdx = text.IndexOf(close, i + 1);
                if (closeIdx > i)
                {
                    FlushPlain(i);
                    string speech = text[(i + 1)..closeIdx].Trim();
                    if (!string.IsNullOrEmpty(speech))
                    {
                        spans.Add(new ChannelSpan(
                            $"sp_{localIdx++}",
                            ChannelKind.PublicSpeech,
                            speech,
                            publicAudience,
                            ["auditory"]));
                    }
                    i = closeIdx + 1;
                    plainStart = i;
                    continue;
                }
            }

            i++;
        }

        FlushPlain(text.Length);
        spanIdx = localIdx;
    }

    private static bool IsEmailLocalPartChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';

    private static int FindMatchingClose(string text, int openIdx, char open, char close)
    {
        int depth = 1;
        for (int i = openIdx + 1; i < text.Length; i++)
        {
            if (text[i] == open) depth++;
            else if (text[i] == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static bool TryStripThoughtPrefix(string inner, out string body)
    {
        foreach (string verb in BareMentalVerbs)
        {
            if (inner.StartsWith(verb, StringComparison.Ordinal))
            {
                string rest = inner[verb.Length..].TrimStart();
                if (rest.StartsWith(':') || rest.StartsWith('：'))
                {
                    body = rest[1..].Trim();
                    return true;
                }
            }
        }
        body = string.Empty;
        return false;
    }
}
