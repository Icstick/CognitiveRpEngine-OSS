using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CognitiveRp.Channels.OneBot;

public sealed record NormalizedOneBotMessage(
    string PlainText,
    bool MentionsBot,
    bool MentionsOther,
    bool IsMediaOnly,
    string? ReplyToMessageId,
    IReadOnlyList<string> MentionedQqIds,
    bool ExplicitAtBot = false,
    IReadOnlyList<string>? ImageUrls = null);

/// <summary>
/// Parses NapCat OneBot v11 inbound messages (both array-segment and CQ-code string formats)
/// and formats outbound replies with Unicode emoji stripping, optional stage-bracket stripping,
/// and natural &lt;= 2 short-bubble splitting.
/// </summary>
public static partial class CqMessageNormalizer
{
    [GeneratedRegex(@"\[CQ:(?<type>[a-zA-Z0-9_\-]+)(?:,(?<params>[^\]]*))?\]", RegexOptions.Compiled)]
    private static partial Regex CqCodeRegex();

    [GeneratedRegex(@"『[^』]*』", RegexOptions.Compiled)]
    private static partial Regex ResidualThoughtRegex();

    [GeneratedRegex(@"（[^）\r\n]{1,48}）|\([^)\r\n]{1,48}\)", RegexOptions.Compiled)]
    private static partial Regex StageBracketRegex();

    [GeneratedRegex(@"(?<=[。！？!?…]+)\s*", RegexOptions.Compiled)]
    private static partial Regex SentenceBoundaryRegex();

    [GeneratedRegex(@"^\[(?:m\d+|群聊|私聊|指令)", RegexOptions.Compiled)]
    private static partial Regex TranscriptLineLeakRegex();

    [GeneratedRegex(@"@[\p{L}\p{N}_\-（）()]+", RegexOptions.Compiled)]
    private static partial Regex LeadingMentionStripRegex();

    [GeneratedRegex(@"(?<=^|[，。！？、；：\s""'「『（(])大人(?=[，。！？、；：\s""'」』）)]|$)", RegexOptions.Compiled)]
    private static partial Regex StandaloneHonorificDarenRegex();

    [GeneratedRegex(@"(?<!本|老)大人(?!们|小孩|物|小事)", RegexOptions.Compiled)]
    private static partial Regex ForbiddenHonorificDarenRegex();

    public static NormalizedOneBotMessage Normalize(
        JsonElement messageElement,
        string? rawMessageFallback,
        string botQqId,
        IReadOnlyList<string>? botAliases = null,
        Func<string, string?>? lookupReplyExcerpt = null,
        Func<string, string?>? lookupQqDisplayName = null,
        Func<string, bool>? isBotMessageId = null)
    {
        var sb = new StringBuilder(128);
        var mentionedQqs = new List<string>();
        var imageUrls = new List<string>(2);
        bool mentionsBot = false;
        bool explicitAtBot = false;
        bool mentionsOther = false;
        bool hasNonMediaText = false;
        bool hasMedia = false;
        string? replyToId = null;

        if (messageElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement seg in messageElement.EnumerateArray())
            {
                if (seg.ValueKind != JsonValueKind.Object) continue;
                string segType = seg.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? tProp.GetString() ?? string.Empty
                    : string.Empty;
                JsonElement data = seg.TryGetProperty("data", out var dProp) && dProp.ValueKind == JsonValueKind.Object
                    ? dProp
                    : default;

                ProcessSegment(
                    segType,
                    key => TryGetStringProp(data, key),
                    botQqId,
                    lookupReplyExcerpt,
                    lookupQqDisplayName,
                    isBotMessageId,
                    sb,
                    mentionedQqs,
                    imageUrls,
                    ref mentionsBot,
                    ref explicitAtBot,
                    ref mentionsOther,
                    ref hasNonMediaText,
                    ref hasMedia,
                    ref replyToId);
            }
        }
        else
        {
            string raw = messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? string.Empty
                : rawMessageFallback ?? string.Empty;

            NormalizeCqString(
                raw,
                botQqId,
                lookupReplyExcerpt,
                lookupQqDisplayName,
                isBotMessageId,
                sb,
                mentionedQqs,
                imageUrls,
                ref mentionsBot,
                ref explicitAtBot,
                ref mentionsOther,
                ref hasNonMediaText,
                ref hasMedia,
                ref replyToId);
        }

        string plain = sb.ToString().Trim();
        if (!mentionsBot && !string.IsNullOrWhiteSpace(plain) && botAliases is { Count: > 0 })
        {
            foreach (string alias in botAliases)
            {
                if (!string.IsNullOrWhiteSpace(alias) &&
                    plain.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    mentionsBot = true;
                    break;
                }
            }
        }

        bool isMediaOnly = !hasNonMediaText && (hasMedia || string.IsNullOrWhiteSpace(plain));
        return new NormalizedOneBotMessage(
            PlainText: plain,
            MentionsBot: mentionsBot,
            MentionsOther: mentionsOther && !mentionsBot,
            IsMediaOnly: isMediaOnly,
            ReplyToMessageId: replyToId,
            MentionedQqIds: mentionedQqs,
            ExplicitAtBot: explicitAtBot,
            ImageUrls: imageUrls);
    }

    public static NormalizedOneBotMessage NormalizeCqString(
        string rawMessage,
        string botQqId,
        IReadOnlyList<string>? botAliases = null,
        Func<string, string?>? lookupReplyExcerpt = null,
        Func<string, string?>? lookupQqDisplayName = null,
        Func<string, bool>? isBotMessageId = null)
    {
        var sb = new StringBuilder(128);
        var mentionedQqs = new List<string>();
        var imageUrls = new List<string>(2);
        bool mentionsBot = false;
        bool explicitAtBot = false;
        bool mentionsOther = false;
        bool hasNonMediaText = false;
        bool hasMedia = false;
        string? replyToId = null;

        NormalizeCqString(
            rawMessage ?? string.Empty,
            botQqId,
            lookupReplyExcerpt,
            lookupQqDisplayName,
            isBotMessageId,
            sb,
            mentionedQqs,
            imageUrls,
            ref mentionsBot,
            ref explicitAtBot,
            ref mentionsOther,
            ref hasNonMediaText,
            ref hasMedia,
            ref replyToId);

        string plain = sb.ToString().Trim();
        if (!mentionsBot && !string.IsNullOrWhiteSpace(plain) && botAliases is { Count: > 0 })
        {
            foreach (string alias in botAliases)
            {
                if (!string.IsNullOrWhiteSpace(alias) &&
                    plain.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    mentionsBot = true;
                    break;
                }
            }
        }

        bool isMediaOnly = !hasNonMediaText && (hasMedia || string.IsNullOrWhiteSpace(plain));
        return new NormalizedOneBotMessage(
            PlainText: plain,
            MentionsBot: mentionsBot,
            MentionsOther: mentionsOther && !mentionsBot,
            IsMediaOnly: isMediaOnly,
            ReplyToMessageId: replyToId,
            MentionedQqIds: mentionedQqs,
            ExplicitAtBot: explicitAtBot,
            ImageUrls: imageUrls);
    }

    public static string StripUnicodeEmoji(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            int v = rune.Value;
            // Skip ZWJ, variation selectors, keycap combiner, skin tone modifiers
            if (v is 0x200D or 0xFE0E or 0xFE0F or 0x20E3 || (v >= 0x1F3FB && v <= 0x1F3FF))
            {
                continue;
            }
            // Skip supplementary pictographs / emojis / flags / symbols
            if ((v >= 0x1F000 && v <= 0x1FAFF) ||
                (v >= 0x2600 && v <= 0x27BF) ||
                (v >= 0x2300 && v <= 0x23FF && v != 0x2329 && v != 0x232A) ||
                (v >= 0x2B00 && v <= 0x2BFF))
            {
                continue;
            }
            // Skip Unicode OtherSymbol that are emoji-like in BMP
            UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
            if (cat == UnicodeCategory.OtherSymbol && v >= 0x25A0)
            {
                continue;
            }

            sb.Append(rune.ToString());
        }

        return sb.ToString();
    }

    public static string SanitizeHonorificContagion(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("大人", StringComparison.Ordinal))
        {
            return text;
        }

        string result = StandaloneHonorificDarenRegex().Replace(text, "阁下");
        result = ForbiddenHonorificDarenRegex().Replace(result, string.Empty);
        return result;
    }

    public static IReadOnlyList<string> FormatOutboundBubbles(
        string rawText,
        int maxBubbles = 2,
        bool stripStageBrackets = false,
        bool sanitizeHonorifics = true)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return Array.Empty<string>();
        }

        string cleaned = ResidualThoughtRegex().Replace(rawText, string.Empty);
        cleaned = StripUnicodeEmoji(cleaned);
        if (stripStageBrackets)
        {
            cleaned = StageBracketRegex().Replace(cleaned, string.Empty);
        }
        if (sanitizeHonorifics)
        {
            cleaned = SanitizeHonorificContagion(cleaned);
        }

        cleaned = Regex.Replace(cleaned, @"[ \t]{2,}", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return Array.Empty<string>();
        }

        int cap = Math.Clamp(maxBubbles, 1, 4);
        if (cap == 1)
        {
            return [cleaned];
        }

        // Prefer natural paragraph/newline breaks first, filtering hallucinated transcript/echo lines
        string[] rawLines = cleaned
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

        var cleanLines = new List<string>(rawLines.Length);
        foreach (string ln in rawLines)
        {
            if (TranscriptLineLeakRegex().IsMatch(ln))
            {
                continue;
            }
            if (cleanLines.Count > 0 && ln.StartsWith('@'))
            {
                // Drop trailing hallucinated "@Speaker ..." continuation lines once a clean reply exists
                continue;
            }
            cleanLines.Add(ln);
        }

        string[] lines = cleanLines.Count > 0 ? [.. cleanLines] : rawLines;
        if (lines.Length == 0)
        {
            return Array.Empty<string>();
        }

        IReadOnlyList<string> candidates;
        if (lines.Length >= 2)
        {
            if (lines.Length <= cap)
            {
                candidates = lines;
            }
            else
            {
                var merged = new List<string>(cap);
                for (int i = 0; i < cap - 1; i++)
                {
                    merged.Add(lines[i]);
                }
                merged.Add(string.Join("\n", lines.Skip(cap - 1)));
                candidates = merged;
            }
        }
        else
        {
            // Single line: split into 2 short bubbles only when clearly multi-sentence and long enough
            string single = lines[0];
            if (single.Length <= 36)
            {
                candidates = [single];
            }
            else
            {
                string[] sentences = SentenceBoundaryRegex()
                    .Split(single)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToArray();

                if (sentences.Length <= 1)
                {
                    candidates = [single];
                }
                else
                {
                    int splitIdx = Math.Max(1, sentences.Length / 2);
                    string first = string.Concat(sentences.Take(splitIdx)).Trim();
                    string second = string.Concat(sentences.Skip(splitIdx)).Trim();

                    if (string.IsNullOrWhiteSpace(first)) candidates = [second];
                    else if (string.IsNullOrWhiteSpace(second)) candidates = [first];
                    else candidates = [first, second];
                }
            }
        }

        return DeduplicateBubbles(candidates);
    }

    private static IReadOnlyList<string> DeduplicateBubbles(IReadOnlyList<string> bubbles)
    {
        if (bubbles.Count <= 1)
        {
            return bubbles;
        }

        var kept = new List<string>(bubbles.Count);
        var seenNorms = new List<string>(bubbles.Count);
        foreach (string b in bubbles)
        {
            string norm = NormalizeForDedup(b);
            if (norm.Length > 0 && seenNorms.Any(prev =>
                string.Equals(prev, norm, StringComparison.OrdinalIgnoreCase) ||
                (prev.Length >= 4 && norm.Contains(prev, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }
            kept.Add(b);
            if (norm.Length > 0) seenNorms.Add(norm);
        }
        return kept.Count > 0 ? kept : [bubbles[0]];
    }

    private static string NormalizeForDedup(string s)
    {
        string noAt = LeadingMentionStripRegex().Replace(s, string.Empty);
        var sb = new StringBuilder(noAt.Length);
        foreach (char c in noAt)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private static void NormalizeCqString(
        string raw,
        string botQqId,
        Func<string, string?>? lookupReplyExcerpt,
        Func<string, string?>? lookupQqDisplayName,
        Func<string, bool>? isBotMessageId,
        StringBuilder sb,
        List<string> mentionedQqs,
        List<string> imageUrls,
        ref bool mentionsBot,
        ref bool explicitAtBot,
        ref bool mentionsOther,
        ref bool hasNonMediaText,
        ref bool hasMedia,
        ref string? replyToId)
    {
        int pos = 0;
        foreach (Match match in CqCodeRegex().Matches(raw))
        {
            if (match.Index > pos)
            {
                string literal = UnescapeCqText(raw[pos..match.Index]);
                AppendText(literal, sb, ref hasNonMediaText);
            }

            string cqType = match.Groups["type"].Value;
            Dictionary<string, string> kv = ParseCqParams(match.Groups["params"].Value);

            ProcessSegment(
                cqType,
                key => kv.TryGetValue(key, out string? v) ? v : null,
                botQqId,
                lookupReplyExcerpt,
                lookupQqDisplayName,
                isBotMessageId,
                sb,
                mentionedQqs,
                imageUrls,
                ref mentionsBot,
                ref explicitAtBot,
                ref mentionsOther,
                ref hasNonMediaText,
                ref hasMedia,
                ref replyToId);

            pos = match.Index + match.Length;
        }

        if (pos < raw.Length)
        {
            string tail = UnescapeCqText(raw[pos..]);
            AppendText(tail, sb, ref hasNonMediaText);
        }
    }

    private static void ProcessSegment(
        string segType,
        Func<string, string?> getParam,
        string botQqId,
        Func<string, string?>? lookupReplyExcerpt,
        Func<string, string?>? lookupQqDisplayName,
        Func<string, bool>? isBotMessageId,
        StringBuilder sb,
        List<string> mentionedQqs,
        List<string> imageUrls,
        ref bool mentionsBot,
        ref bool explicitAtBot,
        ref bool mentionsOther,
        ref bool hasNonMediaText,
        ref bool hasMedia,
        ref string? replyToId)
    {
        switch (segType.Trim().ToLowerInvariant())
        {
            case "text":
                AppendText(getParam("text") ?? string.Empty, sb, ref hasNonMediaText);
                break;

            case "at":
                {
                    string qq = (getParam("qq") ?? string.Empty).Trim();
                    string name = (getParam("name") ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(qq))
                    {
                        mentionedQqs.Add(qq);
                        if (string.Equals(qq, botQqId, StringComparison.OrdinalIgnoreCase))
                        {
                            mentionsBot = true;
                            explicitAtBot = true;
                            sb.Append('@').Append(string.IsNullOrEmpty(name) ? "机器人" : name).Append(' ');
                        }
                        else if (string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            // @全体成员 is a group broadcast, never a direct personal mention of the bot
                            sb.Append("@全体成员 ");
                        }
                        else
                        {
                            mentionsOther = true;
                            string displayName = !string.IsNullOrEmpty(name)
                                ? name
                                : (lookupQqDisplayName?.Invoke(qq) ?? qq);
                            sb.Append('@').Append(displayName).Append(' ');
                        }
                    }
                    break;
                }

            case "reply":
                {
                    string id = (getParam("id") ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(id))
                    {
                        replyToId = id;
                        if (isBotMessageId?.Invoke(id) == true)
                        {
                            mentionsBot = true;
                            explicitAtBot = true;
                        }
                        string? excerpt = lookupReplyExcerpt?.Invoke(id);
                        if (!string.IsNullOrWhiteSpace(excerpt))
                        {
                            sb.Append("[引用: ").Append(excerpt.Trim()).Append("] ");
                        }
                    }
                    break;
                }

            case "image":
                {
                    hasMedia = true;
                    string summary = CleanMediaSummary(getParam("summary"));
                    if (!string.IsNullOrEmpty(summary) &&
                        !string.Equals(summary, "图片", StringComparison.Ordinal) &&
                        !string.Equals(summary, "动画表情", StringComparison.Ordinal))
                    {
                        sb.Append("[图片:").Append(summary).Append(']');
                    }
                    else
                    {
                        sb.Append("[图片]");
                    }
                    TryAddImageUrl(getParam("url"), imageUrls);
                    break;
                }

            case "face":
            case "mface":
                {
                    hasMedia = true;
                    string summary = CleanMediaSummary(getParam("summary") ?? getParam("text"));
                    if (!string.IsNullOrEmpty(summary))
                    {
                        sb.Append("[表情:").Append(summary).Append(']');
                    }
                    else
                    {
                        sb.Append("[表情]");
                    }
                    if (segType.Equals("mface", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAddImageUrl(getParam("url"), imageUrls);
                    }
                    break;
                }

            case "record":
                hasMedia = true;
                sb.Append("[语音]");
                break;

            case "video":
                hasMedia = true;
                sb.Append("[视频]");
                break;

            case "file":
                hasMedia = true;
                sb.Append("[文件]");
                break;

            default:
                break;
        }
    }

    private static string CleanMediaSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim().Trim('[', ']', '【', '】').Trim();
        return s.Length <= 24 ? s : s[..24];
    }

    private static void TryAddImageUrl(string? rawUrl, List<string> target)
    {
        if (target.Count >= 2 || string.IsNullOrWhiteSpace(rawUrl)) return;
        string u = rawUrl.Trim();
        if ((u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            !target.Contains(u, StringComparer.Ordinal))
        {
            target.Add(u);
        }
    }

    private static void AppendText(string text, StringBuilder sb, ref bool hasNonMediaText)
    {
        if (string.IsNullOrEmpty(text)) return;
        sb.Append(text);
        if (!string.IsNullOrWhiteSpace(text))
        {
            hasNonMediaText = true;
        }
    }

    private static Dictionary<string, string> ParseCqParams(string rawParams)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawParams)) return dict;

        foreach (string part in rawParams.Split(','))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string key = part[..eq].Trim();
            string val = UnescapeCqText(part[(eq + 1)..]);
            dict[key] = val;
        }
        return dict;
    }

    private static string UnescapeCqText(string s) =>
        s.Replace("&#44;", ",", StringComparison.Ordinal)
         .Replace("&#91;", "[", StringComparison.Ordinal)
         .Replace("&#93;", "]", StringComparison.Ordinal)
         .Replace("&amp;", "&", StringComparison.Ordinal);

    private static string? TryGetStringProp(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
        {
            return null;
        }
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }
}
