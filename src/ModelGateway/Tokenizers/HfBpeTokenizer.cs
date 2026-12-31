using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.ModelGateway;

namespace CognitiveRp.ModelGateway.Tokenizers;

/// <summary>
/// Self-contained Tier-1 HuggingFace tokenizer.json BPE implementation.
/// Supports both legacy string merges ("a b") and modern array merges (["a", "b"]),
/// added_tokens, NFC/NFKC normalizers, Split pre-tokenizers, and GPT-2/Qwen2.5 ByteLevel mapping.
/// </summary>
public sealed class HfBpeTokenizer : ITokenCounter
{
    private enum SplitBehavior { Isolated, Removed, MergedWithPrevious, MergedWithNext }

    private sealed record AddedTokenEntry(
        int Id,
        string Content,
        bool LStrip,
        bool RStrip,
        bool SingleWord,
        bool Normalized,
        bool Special);

    private sealed record SplitRule(Regex Pattern, SplitBehavior Behavior, bool Invert);

    private static readonly char[] ByteToUnicodeTable = BuildByteToUnicodeTable();
    private static readonly Regex DefaultGpt2Regex = new(
        @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<(string Left, string Right), int> _merges;
    private readonly ImmutableArray<AddedTokenEntry> _addedTokens;
    private readonly NormalizationForm? _normalizationForm;
    private readonly bool _lowercase;
    private readonly List<SplitRule> _splitRules;
    private readonly bool _useByteLevel;
    private readonly bool _byteLevelAddPrefixSpace;
    private readonly bool _byteLevelUseRegex;
    private readonly bool _useWhitespaceSplit;
    private readonly bool _useMetaspace;
    private readonly bool _byteFallback;
    private readonly int? _unkTokenId;
    private readonly string? _endOfWordSuffix;
    private readonly ConcurrentDictionary<string, int[]> _bpeCache = new(StringComparer.Ordinal);
    private const int MaxBpeCacheEntries = 32768;

    private HfBpeTokenizer(
        Dictionary<string, int> vocab,
        Dictionary<(string Left, string Right), int> merges,
        ImmutableArray<AddedTokenEntry> addedTokens,
        NormalizationForm? normalizationForm,
        bool lowercase,
        List<SplitRule> splitRules,
        bool useByteLevel,
        bool byteLevelAddPrefixSpace,
        bool byteLevelUseRegex,
        bool useWhitespaceSplit,
        bool useMetaspace,
        bool byteFallback,
        int? unkTokenId,
        string? endOfWordSuffix)
    {
        _vocab = vocab;
        _merges = merges;
        _addedTokens = addedTokens;
        _normalizationForm = normalizationForm;
        _lowercase = lowercase;
        _splitRules = splitRules;
        _useByteLevel = useByteLevel;
        _byteLevelAddPrefixSpace = byteLevelAddPrefixSpace;
        _byteLevelUseRegex = byteLevelUseRegex;
        _useWhitespaceSplit = useWhitespaceSplit;
        _useMetaspace = useMetaspace;
        _byteFallback = byteFallback;
        _unkTokenId = unkTokenId;
        _endOfWordSuffix = endOfWordSuffix;
    }

    public int VocabSize => _vocab.Count;
    public int MergeCount => _merges.Count;

    public static HfBpeTokenizer FromFile(string tokenizerJsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenizerJsonPath);
        using var stream = File.OpenRead(tokenizerJsonPath);
        return FromStream(stream);
    }

    public static HfBpeTokenizer FromJson(string tokenizerJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenizerJson);
        using var doc = JsonDocument.Parse(tokenizerJson);
        return FromJsonDocument(doc);
    }

    public static HfBpeTokenizer FromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var doc = JsonDocument.Parse(stream);
        return FromJsonDocument(doc);
    }

    private static HfBpeTokenizer FromJsonDocument(JsonDocument doc)
    {
        var root = doc.RootElement;
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        var merges = new Dictionary<(string Left, string Right), int>();
        var addedTokensList = new List<AddedTokenEntry>();

        if (root.TryGetProperty("added_tokens", out var addedElem) && addedElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in addedElem.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idElem) || !item.TryGetProperty("content", out var contentElem))
                {
                    continue;
                }

                var content = contentElem.GetString() ?? string.Empty;
                if (content.Length == 0)
                {
                    continue;
                }

                int id = idElem.GetInt32();
                bool lstrip = item.TryGetProperty("lstrip", out var ls) && ls.ValueKind == JsonValueKind.True;
                bool rstrip = item.TryGetProperty("rstrip", out var rs) && rs.ValueKind == JsonValueKind.True;
                bool singleWord = item.TryGetProperty("single_word", out var sw) && sw.ValueKind == JsonValueKind.True;
                bool normalized = item.TryGetProperty("normalized", out var nm) && nm.ValueKind == JsonValueKind.True;
                bool special = item.TryGetProperty("special", out var sp) && sp.ValueKind == JsonValueKind.True;

                addedTokensList.Add(new AddedTokenEntry(id, content, lstrip, rstrip, singleWord, normalized, special));
                vocab.TryAdd(content, id);
            }
        }

        // Longest-first matching ensures overlapping special tokens match deterministically
        addedTokensList.Sort((a, b) =>
        {
            int cmp = b.Content.Length.CompareTo(a.Content.Length);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Content, b.Content);
        });

        NormalizationForm? normForm = null;
        bool lowercase = false;
        if (root.TryGetProperty("normalizer", out var normElem) && normElem.ValueKind == JsonValueKind.Object)
        {
            ParseNormalizer(normElem, ref normForm, ref lowercase);
        }

        var splitRules = new List<SplitRule>();
        bool useByteLevel = false;
        bool byteLevelAddPrefixSpace = false;
        bool byteLevelUseRegex = false;
        bool useWhitespaceSplit = false;
        bool useMetaspace = false;

        if (root.TryGetProperty("pre_tokenizer", out var preElem) && preElem.ValueKind == JsonValueKind.Object)
        {
            ParsePreTokenizer(
                preElem,
                splitRules,
                ref useByteLevel,
                ref byteLevelAddPrefixSpace,
                ref byteLevelUseRegex,
                ref useWhitespaceSplit,
                ref useMetaspace);
        }

        bool byteFallback = false;
        int? unkTokenId = null;
        string? endOfWordSuffix = null;

        if (root.TryGetProperty("model", out var modelElem) && modelElem.ValueKind == JsonValueKind.Object)
        {
            if (modelElem.TryGetProperty("byte_fallback", out var bf) && bf.ValueKind == JsonValueKind.True)
            {
                byteFallback = true;
            }

            if (modelElem.TryGetProperty("end_of_word_suffix", out var eow) && eow.ValueKind == JsonValueKind.String)
            {
                endOfWordSuffix = eow.GetString();
            }

            if (modelElem.TryGetProperty("vocab", out var vocabElem) && vocabElem.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in vocabElem.EnumerateObject())
                {
                    vocab[prop.Name] = prop.Value.GetInt32();
                }
            }

            if (modelElem.TryGetProperty("unk_token", out var unkElem) && unkElem.ValueKind == JsonValueKind.String)
            {
                var unkStr = unkElem.GetString();
                if (unkStr is not null && vocab.TryGetValue(unkStr, out int uid))
                {
                    unkTokenId = uid;
                }
            }

            if (modelElem.TryGetProperty("merges", out var mergesElem) && mergesElem.ValueKind == JsonValueKind.Array)
            {
                int rank = 0;
                foreach (var mergeItem in mergesElem.EnumerateArray())
                {
                    if (mergeItem.ValueKind == JsonValueKind.String)
                    {
                        var line = mergeItem.GetString();
                        if (TrySplitLegacyMerge(line, out var left, out var right))
                        {
                            merges.TryAdd((left, right), rank++);
                        }
                    }
                    else if (mergeItem.ValueKind == JsonValueKind.Array)
                    {
                        int count = mergeItem.GetArrayLength();
                        if (count == 2)
                        {
                            var left = mergeItem[0].GetString();
                            var right = mergeItem[1].GetString();
                            if (left is not null && right is not null)
                            {
                                merges.TryAdd((left, right), rank++);
                            }
                        }
                    }
                }
            }
        }

        return new HfBpeTokenizer(
            vocab,
            merges,
            [.. addedTokensList],
            normForm,
            lowercase,
            splitRules,
            useByteLevel,
            byteLevelAddPrefixSpace,
            byteLevelUseRegex,
            useWhitespaceSplit,
            useMetaspace,
            byteFallback,
            unkTokenId,
            endOfWordSuffix);
    }

    public int[] Encode(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return [];
        }

        string input = text.ToString();
        var output = new List<int>(Math.Max(8, input.Length / 2));

        if (_addedTokens.IsEmpty)
        {
            EncodePlainSegment(input, output);
            return [.. output];
        }

        int pos = 0;
        while (pos < input.Length)
        {
            int bestIndex = int.MaxValue;
            AddedTokenEntry? bestToken = null;

            foreach (var tok in _addedTokens)
            {
                int found = input.IndexOf(tok.Content, pos, StringComparison.Ordinal);
                if (found < 0)
                {
                    continue;
                }

                if (tok.SingleWord && !IsWordBoundaryMatch(input, found, tok.Content.Length))
                {
                    continue;
                }

                if (found < bestIndex || (found == bestIndex && (bestToken is null || tok.Content.Length > bestToken.Content.Length)))
                {
                    bestIndex = found;
                    bestToken = tok;
                    if (bestIndex == pos)
                    {
                        break;
                    }
                }
            }

            if (bestToken is null)
            {
                EncodePlainSegment(input[pos..], output);
                break;
            }

            int matchStart = bestIndex;
            int matchEnd = bestIndex + bestToken.Content.Length;

            if (bestToken.LStrip)
            {
                while (matchStart > pos && char.IsWhiteSpace(input[matchStart - 1]))
                {
                    matchStart--;
                }
            }

            if (bestToken.RStrip)
            {
                while (matchEnd < input.Length && char.IsWhiteSpace(input[matchEnd]))
                {
                    matchEnd++;
                }
            }

            if (matchStart > pos)
            {
                EncodePlainSegment(input[pos..matchStart], output);
            }

            output.Add(bestToken.Id);
            pos = matchEnd;
        }

        return [.. output];
    }

    public int CountTokens(ReadOnlySpan<char> text) => Encode(text).Length;

    public bool AssertNoBoundaryMerge(string userPureTail, string tier2Head)
    {
        ArgumentNullException.ThrowIfNull(userPureTail);
        ArgumentNullException.ThrowIfNull(tier2Head);

        int[] uTokens = Encode(userPureTail.AsSpan());
        int[] t2Tokens = Encode(tier2Head.AsSpan());
        int[] combined = Encode(string.Concat(userPureTail, tier2Head).AsSpan());

        if (combined.Length != uTokens.Length + t2Tokens.Length)
        {
            return false;
        }

        return combined.AsSpan(0, uTokens.Length).SequenceEqual(uTokens)
            && combined.AsSpan(uTokens.Length).SequenceEqual(t2Tokens);
    }

    private void EncodePlainSegment(string segment, List<int> output)
    {
        if (segment.Length == 0)
        {
            return;
        }

        if (_normalizationForm is { } form)
        {
            segment = segment.Normalize(form);
        }

        if (_lowercase)
        {
            segment = segment.ToLowerInvariant();
        }

        var pieces = PreTokenize(segment);
        foreach (var rawPiece in pieces)
        {
            if (rawPiece.Length == 0)
            {
                continue;
            }

            string piece = rawPiece;
            if (_useMetaspace)
            {
                piece = piece.Replace(' ', '\u2581');
            }

            if (_useByteLevel)
            {
                piece = EncodeBytesToUnicode(piece);
            }

            if (_endOfWordSuffix is not null)
            {
                piece = string.Concat(piece, _endOfWordSuffix);
            }

            if (_bpeCache.TryGetValue(piece, out var cached))
            {
                output.AddRange(cached);
                continue;
            }

            int[] encoded = RunBpe(piece);
            if (_bpeCache.Count < MaxBpeCacheEntries)
            {
                _bpeCache.TryAdd(piece, encoded);
            }

            output.AddRange(encoded);
        }
    }

    private List<string> PreTokenize(string segment)
    {
        var pieces = new List<string> { segment };

        foreach (var rule in _splitRules)
        {
            var next = new List<string>(pieces.Count * 2);
            foreach (var piece in pieces)
            {
                ApplySplitRule(piece, rule, next);
            }

            pieces = next;
        }

        if (_useWhitespaceSplit)
        {
            var next = new List<string>(pieces.Count * 2);
            foreach (var piece in pieces)
            {
                int i = 0;
                while (i < piece.Length)
                {
                    while (i < piece.Length && char.IsWhiteSpace(piece[i]))
                    {
                        i++;
                    }

                    int start = i;
                    while (i < piece.Length && !char.IsWhiteSpace(piece[i]))
                    {
                        i++;
                    }

                    if (i > start)
                    {
                        next.Add(piece[start..i]);
                    }
                }
            }

            pieces = next;
        }

        if (_useByteLevel)
        {
            if (_byteLevelAddPrefixSpace)
            {
                for (int i = 0; i < pieces.Count; i++)
                {
                    if (pieces[i].Length > 0 && pieces[i][0] != ' ')
                    {
                        pieces[i] = string.Concat(" ", pieces[i]);
                    }
                }
            }

            if (_byteLevelUseRegex)
            {
                var next = new List<string>(pieces.Count * 2);
                foreach (var piece in pieces)
                {
                    foreach (Match m in DefaultGpt2Regex.Matches(piece))
                    {
                        if (m.Length > 0)
                        {
                            next.Add(m.Value);
                        }
                    }
                }

                pieces = next;
            }
        }

        return pieces;
    }

    private static void ApplySplitRule(string text, SplitRule rule, List<string> output)
    {
        var matches = rule.Pattern.Matches(text);
        if (matches.Count == 0)
        {
            if (text.Length > 0 && !rule.Invert)
            {
                output.Add(text);
            }

            return;
        }

        // Build raw segments: (Text, IsMatch)
        var raw = new List<(string Text, bool IsMatch)>(matches.Count * 2 + 1);
        int cursor = 0;
        foreach (Match m in matches)
        {
            if (m.Index > cursor)
            {
                raw.Add((text[cursor..m.Index], rule.Invert));
            }

            if (m.Length > 0)
            {
                raw.Add((m.Value, !rule.Invert));
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < text.Length)
        {
            raw.Add((text[cursor..], rule.Invert));
        }

        switch (rule.Behavior)
        {
            case SplitBehavior.Isolated:
                foreach (var (seg, _) in raw)
                {
                    output.Add(seg);
                }

                break;

            case SplitBehavior.Removed:
                foreach (var (seg, isMatch) in raw)
                {
                    if (!isMatch)
                    {
                        output.Add(seg);
                    }
                }

                break;

            case SplitBehavior.MergedWithPrevious:
                for (int i = 0; i < raw.Count; i++)
                {
                    var (seg, isMatch) = raw[i];
                    if (isMatch && output.Count > 0)
                    {
                        output[^1] = string.Concat(output[^1], seg);
                    }
                    else
                    {
                        output.Add(seg);
                    }
                }

                break;

            case SplitBehavior.MergedWithNext:
                string? pendingPrefix = null;
                for (int i = 0; i < raw.Count; i++)
                {
                    var (seg, isMatch) = raw[i];
                    if (isMatch)
                    {
                        pendingPrefix = pendingPrefix is null ? seg : string.Concat(pendingPrefix, seg);
                    }
                    else
                    {
                        output.Add(pendingPrefix is null ? seg : string.Concat(pendingPrefix, seg));
                        pendingPrefix = null;
                    }
                }

                if (pendingPrefix is not null)
                {
                    output.Add(pendingPrefix);
                }

                break;
        }
    }

    private int[] RunBpe(string piece)
    {
        if (piece.Length == 0)
        {
            return [];
        }

        if (_vocab.TryGetValue(piece, out int directId))
        {
            return [directId];
        }

        var symbols = new List<string>(piece.Length);
        for (int i = 0; i < piece.Length;)
        {
            if (char.IsHighSurrogate(piece[i]) && i + 1 < piece.Length && char.IsLowSurrogate(piece[i + 1]))
            {
                symbols.Add(piece.Substring(i, 2));
                i += 2;
            }
            else
            {
                symbols.Add(piece.Substring(i, 1));
                i += 1;
            }
        }

        while (symbols.Count > 1)
        {
            int bestRank = int.MaxValue;
            string? bestLeft = null;
            string? bestRight = null;

            for (int i = 0; i < symbols.Count - 1; i++)
            {
                var pair = (symbols[i], symbols[i + 1]);
                if (_merges.TryGetValue(pair, out int rank) && rank < bestRank)
                {
                    bestRank = rank;
                    bestLeft = pair.Item1;
                    bestRight = pair.Item2;
                }
            }

            if (bestLeft is null || bestRight is null)
            {
                break;
            }

            string merged = string.Concat(bestLeft, bestRight);
            var next = new List<string>(symbols.Count);
            for (int i = 0; i < symbols.Count;)
            {
                if (i < symbols.Count - 1
                    && string.Equals(symbols[i], bestLeft, StringComparison.Ordinal)
                    && string.Equals(symbols[i + 1], bestRight, StringComparison.Ordinal))
                {
                    next.Add(merged);
                    i += 2;
                }
                else
                {
                    next.Add(symbols[i]);
                    i += 1;
                }
            }

            symbols = next;
        }

        var ids = new List<int>(symbols.Count);
        foreach (var sym in symbols)
        {
            if (_vocab.TryGetValue(sym, out int id))
            {
                ids.Add(id);
            }
            else if (_byteFallback)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(sym);
                foreach (byte b in utf8)
                {
                    string hex = $"<0x{b:X2}>";
                    if (_vocab.TryGetValue(hex, out int byteId))
                    {
                        ids.Add(byteId);
                    }
                    else if (_unkTokenId is { } uid)
                    {
                        ids.Add(uid);
                    }
                }
            }
            else if (_unkTokenId is { } uid)
            {
                ids.Add(uid);
            }
        }

        return [.. ids];
    }

    private static string EncodeBytesToUnicode(string piece)
    {
        int byteCount = Encoding.UTF8.GetByteCount(piece);
        Span<byte> stackBuf = byteCount <= 512 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(piece.AsSpan(), stackBuf);

        return string.Create(byteCount, stackBuf.ToArray(), static (chars, bytes) =>
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i] = ByteToUnicodeTable[bytes[i]];
            }
        });
    }

    private static char[] BuildByteToUnicodeTable()
    {
        var table = new char[256];
        var mapped = new bool[256];

        for (int b = '!'; b <= '~'; b++)
        {
            table[b] = (char)b;
            mapped[b] = true;
        }

        for (int b = 0xA1; b <= 0xAC; b++)
        {
            table[b] = (char)b;
            mapped[b] = true;
        }

        for (int b = 0xAE; b <= 0xFF; b++)
        {
            table[b] = (char)b;
            mapped[b] = true;
        }

        int extra = 256;
        for (int b = 0; b < 256; b++)
        {
            if (!mapped[b])
            {
                table[b] = (char)extra++;
            }
        }

        return table;
    }

    private static bool TrySplitLegacyMerge(string? line, out string left, out string right)
    {
        left = string.Empty;
        right = string.Empty;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        int sep = line.IndexOf(' ');
        if (sep < 0)
        {
            return false;
        }

        // Edge case: literal space token as left operand ("  x")
        if (sep == 0 && line.Length > 2 && line[1] == ' ')
        {
            left = " ";
            right = line[2..];
            return right.Length > 0;
        }

        if (sep == 0 || sep >= line.Length - 1)
        {
            return false;
        }

        left = line[..sep];
        right = line[(sep + 1)..];
        return true;
    }

    private static bool IsWordBoundaryMatch(string input, int index, int length)
    {
        bool leftOk = index == 0 || !char.IsLetterOrDigit(input[index - 1]);
        int end = index + length;
        bool rightOk = end >= input.Length || !char.IsLetterOrDigit(input[end]);
        return leftOk && rightOk;
    }

    private static void ParseNormalizer(JsonElement normElem, ref NormalizationForm? normForm, ref bool lowercase)
    {
        if (!normElem.TryGetProperty("type", out var typeElem))
        {
            return;
        }

        switch (typeElem.GetString())
        {
            case "NFC":
                normForm ??= NormalizationForm.FormC;
                break;
            case "NFKC":
                normForm = NormalizationForm.FormKC;
                break;
            case "NFD":
                normForm ??= NormalizationForm.FormD;
                break;
            case "NFKD":
                normForm ??= NormalizationForm.FormKD;
                break;
            case "Lowercase":
                lowercase = true;
                break;
            case "Sequence":
                if (normElem.TryGetProperty("normalizers", out var seq) && seq.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in seq.EnumerateArray())
                    {
                        ParseNormalizer(child, ref normForm, ref lowercase);
                    }
                }

                break;
        }
    }

    private static void ParsePreTokenizer(
        JsonElement preElem,
        List<SplitRule> splitRules,
        ref bool useByteLevel,
        ref bool byteLevelAddPrefixSpace,
        ref bool byteLevelUseRegex,
        ref bool useWhitespaceSplit,
        ref bool useMetaspace)
    {
        if (!preElem.TryGetProperty("type", out var typeElem))
        {
            return;
        }

        switch (typeElem.GetString())
        {
            case "Sequence":
                if (preElem.TryGetProperty("pretokenizers", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in arr.EnumerateArray())
                    {
                        ParsePreTokenizer(
                            child,
                            splitRules,
                            ref useByteLevel,
                            ref byteLevelAddPrefixSpace,
                            ref byteLevelUseRegex,
                            ref useWhitespaceSplit,
                            ref useMetaspace);
                    }
                }

                break;

            case "ByteLevel":
                useByteLevel = true;
                if (preElem.TryGetProperty("add_prefix_space", out var aps) && aps.ValueKind == JsonValueKind.True)
                {
                    byteLevelAddPrefixSpace = true;
                }

                // HF default for ByteLevel.use_regex is true when omitted
                bool regexFlag = !preElem.TryGetProperty("use_regex", out var ur) || ur.ValueKind != JsonValueKind.False;
                if (regexFlag)
                {
                    byteLevelUseRegex = true;
                }

                break;

            case "Split":
                if (preElem.TryGetProperty("pattern", out var patElem) && patElem.ValueKind == JsonValueKind.Object)
                {
                    Regex? compiled = null;
                    if (patElem.TryGetProperty("Regex", out var rxElem) && rxElem.ValueKind == JsonValueKind.String)
                    {
                        compiled = TryCompileHfRegex(rxElem.GetString()!);
                    }
                    else if (patElem.TryGetProperty("String", out var strElem) && strElem.ValueKind == JsonValueKind.String)
                    {
                        compiled = new Regex(Regex.Escape(strElem.GetString()!), RegexOptions.Compiled | RegexOptions.CultureInvariant);
                    }

                    if (compiled is not null)
                    {
                        var behavior = SplitBehavior.Isolated;
                        if (preElem.TryGetProperty("behavior", out var behElem) && behElem.ValueKind == JsonValueKind.String)
                        {
                            behavior = behElem.GetString() switch
                            {
                                "Removed" => SplitBehavior.Removed,
                                "MergedWithPrevious" => SplitBehavior.MergedWithPrevious,
                                "MergedWithNext" => SplitBehavior.MergedWithNext,
                                _ => SplitBehavior.Isolated
                            };
                        }

                        bool invert = preElem.TryGetProperty("invert", out var invElem) && invElem.ValueKind == JsonValueKind.True;
                        splitRules.Add(new SplitRule(compiled, behavior, invert));
                    }
                }

                break;

            case "Whitespace":
            case "WhitespaceSplit":
                useWhitespaceSplit = true;
                break;

            case "Metaspace":
                useMetaspace = true;
                break;
        }
    }

    private static Regex TryCompileHfRegex(string pattern)
    {
        try
        {
            // Convert common PCRE possessive quantifiers if present
            string normalized = pattern.Replace("++", "+").Replace("*+", "*").Replace("?+", "?");
            return new Regex(normalized, RegexOptions.Compiled | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return DefaultGpt2Regex;
        }
    }
}
