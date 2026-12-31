using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

public sealed record CompanionRenderResult(
    string Text,
    ImmutableArray<string> UsedPromiseLogicalKeys,
    ImmutableArray<string> UsedNudgeLogicalKeys,
    string? SampledRoutineSliceId = null);

/// <summary>
/// Quiet-baseline & 0-LLM sensory prose renderer.
/// Enforces:
/// - "" (0 tokens) when at quiet baseline with no acute event, physiological flag, or due ledger item;
/// - <= 160 chars pure third-person sensory prose when non-baseline;
/// - zero Arabic digits, zero dimension names, zero imperative commands;
/// - deterministic <= 35-char routine affordance sampling on return after absence;
/// - strict Private vs SocialGroup isolation.
/// </summary>
public sealed partial class CompanionContextRenderer
{
    public const int DefaultMaxChars = 160;
    public const int MaxRoutineAffordanceChars = 35;

    private static readonly string[] ForbiddenDimensionTerms =
    [
        "closeness", "barrier", "warmth", "energy", "lingering", "fluster",
        "亲近", "结界", "温度", "精力", "惦记", "羞赧"
    ];

    private static readonly string[] ForbiddenImperativeTerms =
    [
        "你要", "请保持", "必须", "务必", "切记", "请务必", "你应该", "你必须"
    ];

    [GeneratedRegex(@"[0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex ArabicDigitRegex();

    [GeneratedRegex(@"\b(?:closeness|barrier|warmth|energy|lingering|fluster)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishDimRegex();

    private readonly ICepackAssetStore? _assetStore;
    private readonly CompanionLedgerService? _ledgerService;
    private readonly IClockProvider? _clock;
    private readonly CompanionLifeEngine? _lifeEngine;

    public CompanionContextRenderer(
        ICepackAssetStore? assetStore = null,
        CompanionLedgerService? ledgerService = null,
        IClockProvider? clock = null,
        CompanionLifeEngine? lifeEngine = null)
    {
        _assetStore = assetStore;
        _ledgerService = ledgerService;
        _clock = clock;
        _lifeEngine = lifeEngine;
    }

    public string RenderContext(
        CompanionHomeostasisEngine engine,
        ChannelScope channelScope,
        uint headNodeId = 0,
        string? characterId = null,
        double? now = null,
        int maxChars = DefaultMaxChars,
        bool enableAbsencePrompt = true,
        string? userInputText = null,
        string? groupCooldownKey = null,
        bool recordLifeGroupEmission = false)
    {
        return RenderContextWithMeta(
            engine,
            channelScope,
            headNodeId,
            characterId,
            now,
            maxChars,
            enableAbsencePrompt,
            userInputText,
            groupCooldownKey,
            recordLifeGroupEmission).Text;
    }

    public CompanionRenderResult RenderContextWithMeta(
        CompanionHomeostasisEngine engine,
        ChannelScope channelScope,
        uint headNodeId = 0,
        string? characterId = null,
        double? now = null,
        int maxChars = DefaultMaxChars,
        bool enableAbsencePrompt = true,
        string? userInputText = null,
        string? groupCooldownKey = null,
        bool recordLifeGroupEmission = false)
    {
        ArgumentNullException.ThrowIfNull(engine);

        double ts = now ?? _clock?.CurrentWallUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        bool isGroup = channelScope == ChannelScope.SocialGroup;
        int effectiveMaxChars = Math.Clamp(maxChars, 32, DefaultMaxChars);

        var state = engine.ProjectStateReadOnly(ts);
        var flags = engine.ExternalFlags(ts);

        string acuteEvent = string.Empty;
        if (!string.IsNullOrEmpty(engine.LastEventName)
            && engine.LastEventTs > 0.0
            && (ts - engine.LastEventTs) <= CompanionHomeostasisEngine.AcuteWindowSeconds)
        {
            if (!isGroup || engine.LastEventIsGroup)
            {
                acuteEvent = engine.LastEventName;
            }
        }

        var pickedLedger = (_ledgerService is not null && headNodeId > 0)
            ? _ledgerService.SelectActiveForPrompt(headNodeId, channelScope, ts)
            : ActiveLedgerSelection.Empty;

        double absenceHours = Math.Max(engine.PendingAbsenceHours, engine.ActiveAbsenceHours(ts));
        bool isReturnAfterAbsence = !isGroup
            && enableAbsencePrompt
            && (engine.PendingAbsenceHours > engine.AbsenceThresholdHours
                || (engine.LastUserMsgTs > 0.0 && absenceHours > engine.AbsenceThresholdHours));

        RoutineAffordanceSpec? sampledRoutine = null;
        string resolvedCharId = string.IsNullOrWhiteSpace(characterId) ? engine.CharacterId : characterId;
        if (isReturnAfterAbsence)
        {
            sampledRoutine = SampleRoutineAffordance(resolvedCharId, headNodeId, ts, engine.TimeZone);
        }

        // Built-in zero-LLM Companion Life Engine tail cue (<= 35 chars; Private ON by default, Group ONLY when asked + 1h cooldown)
        string lifeCue = _lifeEngine is not null
            ? _lifeEngine.RenderTailCue(resolvedCharId, channelScope, userInputText, ts, groupCooldownKey, recordLifeGroupEmission)
            : string.Empty;

        if (!pickedLedger.HasAny
            && sampledRoutine is null
            && string.IsNullOrWhiteSpace(lifeCue)
            && IsQuietBaseline(engine, state, isGroup, flags, acuteEvent, enableAbsencePrompt, ts))
        {
            return new CompanionRenderResult(
                string.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty);
        }

        var entries = new List<(string Text, string Kind, string LogicalKey)>();

        void AddState(string clause) => entries.Add((clause, "state", string.Empty));

        // 1. Acute boundaries & bottom lines.
        if (acuteEvent == "profane_dead")
        {
            AddState("刚才那句对逝者的轻慢踩到了她的底线，眉眼冷下来，不想顺着话头接。");
        }
        else if (acuteEvent == "ask_death")
        {
            AddState("被问到自己怎么死时眼神轻轻黯了一下，有些不忍，下意识不想说得太白。");
        }
        else if (state.Barrier >= 60.0 || (state.Warmth <= 38.0 && !isGroup))
        {
            AddState("心里悄悄退开了一段冷淡的距离，回话更克制、更短。");
        }
        else if (state.Warmth <= 38.0 && isGroup)
        {
            AddState("兴致有些冷下来，在人群里不太想多搭腔。");
        }

        // 2. Approved taboos & scoped air-reading lessons.
        foreach (var taboo in pickedLedger.Taboos)
        {
            string clean = SanitizeProse(taboo.Content).Trim().TrimEnd('。', '！', '？', '；', ';', '.');
            if (clean.Length > 0)
            {
                entries.Add(($"近期暗自留了份分寸备忘：{clean}。", "taboo", taboo.LogicalKey));
            }
        }

        string lessonPrefix = isGroup ? "群里待人接物的分寸：" : "与眼前人相处的分寸：";
        foreach (var lesson in pickedLedger.AirLessons)
        {
            string clean = SanitizeProse(lesson.Content).Trim().TrimEnd('。', '！', '？', '；', ';', '.');
            if (clean.Length > 0)
            {
                entries.Add(($"{lessonPrefix}{clean}。", "air_lesson", lesson.LogicalKey));
            }
        }

        // 3. Objective physiology & circadian state.
        if (flags.LowGlucose)
        {
            AddState("眼下有些低血糖发虚，指尖偏凉，说话和动作都放慢了半拍。");
        }
        else if (state.Energy <= 35.0)
        {
            AddState("身子有些乏，眼底挂着困倦，整个人提不起太高亢的兴致。");
        }

        if (flags.MorningGroggy)
        {
            AddState("刚醒不久还带着一点晚睡后的晨倦，神思比平时慢了半拍。");
        }
        else if (flags.DrowsyAdenosine)
        {
            AddState("困意悄悄漫上眼尾，精神有些犯懒，说话声也放轻下来。");
        }
        else if (flags.CaffeineAlert)
        {
            AddState("身上还留着一点茶或咖啡提神的余劲，明明到了犯困的钟点却还清醒着。");
        }

        if (flags.BodySleeping || flags.MaiWeaveSleeping || flags.MaiWeaveQuiet)
        {
            AddState("外头已经偏晚或正值她歇息的时段，声音和动静都放得很轻。");
        }

        if (!string.IsNullOrWhiteSpace(lifeCue))
        {
            AddState(lifeCue);
        }

        // 4. Fluster & reactive contrast (group-filtered).
        if (state.Fluster >= 28.0)
        {
            if (acuteEvent == "catch_cat")
            {
                AddState("刚才看猫被当场抓包，耳尖还带着一点微热，手正假装去整理袖口。");
            }
            else if (acuteEvent == "tease_appearance")
            {
                AddState("头上的小蝴蝶和呆毛刚被人提起，她有点手足无措地垂下眼睫。");
            }
            else if (acuteEvent == "tease_title")
            {
                AddState("被那样隆重地端着称呼喊，反倒让她觉得怪不好意思的，说话有点拘谨。");
            }
            else if (acuteEvent == "beg_break_rule" && !isGroup)
            {
                AddState("被撒娇求着通宵破例，嘴上还想端着规矩，心其实已经有点软了。");
            }
            else if (acuteEvent == "praise_craft")
            {
                AddState("手艺或写的东西刚被认真夸过，耳根悄悄发热，小声想接话又有点害羞。");
            }
            else if (acuteEvent == "seek_intimacy" && !isGroup)
            {
                AddState("被这样坦然地靠过来牵扯到手边细节，呼吸轻了半拍，耳尖微烫。");
            }
            else if (state.Fluster >= 45.0 && !isGroup)
            {
                AddState("心口还留着一点微慌的局促，耳尖微热，尾音放得更软。");
            }
            else if (state.Fluster >= 45.0 && isGroup && engine.LastEventIsGroup)
            {
                AddState("刚才在群里被人打趣得有点耳尖微热，尽量端着平静的表情。");
            }
        }

        // 5. Private-only closeness, absence longing, routine affordance, and private ledger items.
        string? sampledSliceId = null;
        if (!isGroup)
        {
            if (sampledRoutine is not null)
            {
                string residue = FormatRoutineAffordance(sampledRoutine.ResidueText);
                if (residue.Length > 0)
                {
                    AddState(residue);
                    sampledSliceId = sampledRoutine.SliceId;
                }
            }

            if (enableAbsencePrompt && (engine.PendingAbsenceHours > engine.AbsenceThresholdHours || state.Lingering >= 42.0))
            {
                AddState("前阵子隔了许久没见对方搭话，心里其实悄悄挂念着，嘴上又有点不好直说的小别扭。");
            }

            if (state.Closeness >= 80.0 && state.Barrier <= 28.0 && state.Warmth >= 55.0)
            {
                AddState("面对熟稔到骨子里的人时早放下了平日那道隔阂，很自然地愿意靠得更近些。");
            }

            if (state.Warmth >= 74.0 && state.Energy > 35.0)
            {
                AddState("心情被哄得暖融融的，语调比平常松快了些，话尾也多出一点轻快。");
            }

            foreach (var prom in pickedLedger.Promises)
            {
                string pText = SanitizeProse(prom.Content);
                string hint = SanitizeProse(CompanionLedgerService.ExtractDueHint(prom));
                string hintPart = hint.Length > 0 ? $"（{hint}）" : string.Empty;
                if (pText.Length > 0)
                {
                    entries.Add(($"还记着先前留下的小约定：{pText}{hintPart}，若话头凑巧就自然带过。", "promise", prom.LogicalKey));
                }
            }

            foreach (var nudge in pickedLedger.Nudges)
            {
                string nText = SanitizeProse(nudge.Content);
                if (nText.Length > 0)
                {
                    entries.Add(($"心里顺带挂着一个还没开口的小念头：{nText}，气氛合适时轻提一嘴即可。", "nudge", nudge.LogicalKey));
                }
            }
        }
        else
        {
            if (state.Warmth >= 76.0 && state.Energy > 35.0 && entries.Count == 0)
            {
                AddState("这会儿心情还不错，和大家说话时神色比平时更柔和一点。");
            }
        }

        if (entries.Count == 0)
        {
            return new CompanionRenderResult(
                string.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty);
        }

        const string header = "【此刻状态】";
        var sb = new StringBuilder(effectiveMaxChars);
        sb.Append(header);

        var usedPromises = ImmutableArray.CreateBuilder<string>();
        var usedNudges = ImmutableArray.CreateBuilder<string>();
        int addedClauses = 0;

        foreach (var (rawClause, kind, key) in entries)
        {
            string cleanClause = SanitizeProse(rawClause).Trim();
            if (cleanClause.Length == 0)
            {
                continue;
            }

            if (sb.Length + cleanClause.Length <= effectiveMaxChars)
            {
                sb.Append(cleanClause);
                addedClauses++;
                if (kind == "promise" && key.Length > 0) usedPromises.Add(key);
                else if (kind == "nudge" && key.Length > 0) usedNudges.Add(key);
            }
            else
            {
                break;
            }
        }

        if (addedClauses == 0)
        {
            var (firstRaw, firstKind, firstKey) = entries[0];
            string first = SanitizeProse(firstRaw).Trim();
            if (first.Length == 0)
            {
                return new CompanionRenderResult(
                    string.Empty,
                    ImmutableArray<string>.Empty,
                    ImmutableArray<string>.Empty);
            }

            int budget = Math.Max(8, effectiveMaxChars - header.Length - 1);
            string clipped = first.Length > budget ? first[..budget] : first;
            if (firstKind == "promise" && firstKey.Length > 0) usedPromises.Add(firstKey);
            else if (firstKind == "nudge" && firstKey.Length > 0) usedNudges.Add(firstKey);
            return new CompanionRenderResult(
                $"{header}{clipped.TrimEnd('。')}。",
                usedPromises.ToImmutable(),
                usedNudges.ToImmutable(),
                sampledSliceId);
        }

        string result = sb.ToString();
        if (result.Length > effectiveMaxChars)
        {
            result = result[..Math.Max(1, effectiveMaxChars - 1)] + "。";
        }

        return new CompanionRenderResult(
            result,
            usedPromises.ToImmutable(),
            usedNudges.ToImmutable(),
            sampledSliceId);
    }

    /// <summary>
    /// Deterministically samples <= 35 chars of ongoing low-drama RoutineAffordanceSpec
    /// via Hash(Date, CharacterId, HeadNodeId) with 0 LLM calls.
    /// </summary>
    public RoutineAffordanceSpec? SampleRoutineAffordance(
        string characterId,
        uint headNodeId,
        double wallTs,
        TimeZoneInfo tz)
    {
        if (_assetStore is null || string.IsNullOrWhiteSpace(characterId))
        {
            return null;
        }

        var catalog = _assetStore.GetCatalog(characterId);
        if (catalog is null || catalog.RoutineAffordances.IsDefaultOrEmpty)
        {
            return null;
        }

        var local = BorbelyPhysiologyModel.ToLocalDateTimeOffset(wallTs, tz);
        string dateStr = local.ToString("yyyy-MM-dd");
        string dayKind = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "weekend" : "weekday";
        string timeBucket = local.Hour switch
        {
            >= 5 and < 12 => "morning",
            >= 12 and < 18 => "afternoon",
            >= 18 and < 22 => "evening",
            _ => "late_night"
        };

        var candidates = catalog.RoutineAffordances
            .Where(r => !string.IsNullOrWhiteSpace(r.ResidueText)
                && (string.Equals(r.DayKind, dayKind, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.DayKind, "any", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(r.DayKind))
                && (string.Equals(r.TimeBucket, timeBucket, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(r.TimeBucket)))
            .ToList();

        if (candidates.Count == 0)
        {
            candidates = catalog.RoutineAffordances
                .Where(r => !string.IsNullOrWhiteSpace(r.ResidueText))
                .ToList();
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        ulong hash = ComputeFnv1a64($"{dateStr}|{characterId}|{headNodeId}");
        int idx = (int)(hash % (ulong)candidates.Count);
        var chosen = candidates[idx];

        string sanitized = FormatRoutineAffordance(chosen.ResidueText);
        if (sanitized.Length == 0)
        {
            return null;
        }

        return chosen with { ResidueText = sanitized };
    }

    public static string FormatRoutineAffordance(string? rawResidue)
    {
        string clean = SanitizeProse(rawResidue).Trim();
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        if (clean.Length > MaxRoutineAffordanceChars)
        {
            clean = clean[..(MaxRoutineAffordanceChars - 1)].TrimEnd('，', '、', ' ', '。') + "。";
        }
        else if (!clean.EndsWith('。') && !clean.EndsWith('…') && clean.Length < MaxRoutineAffordanceChars)
        {
            clean += "。";
        }

        return clean;
    }

    public static string SanitizeProse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string s = ArabicDigitRegex().Replace(text, string.Empty);
        s = EnglishDimRegex().Replace(s, string.Empty);
        foreach (var term in ForbiddenDimensionTerms)
        {
            if (term.Length > 0 && !char.IsAsciiLetter(term[0]))
            {
                s = s.Replace(term, string.Empty, StringComparison.Ordinal);
            }
        }
        foreach (var imp in ForbiddenImperativeTerms)
        {
            s = s.Replace(imp, string.Empty, StringComparison.Ordinal);
        }
        return s.Trim();
    }

    public static bool PassesStyleAssertions(string rendered)
    {
        if (string.IsNullOrEmpty(rendered))
        {
            return true;
        }

        if (rendered.Length > DefaultMaxChars)
        {
            return false;
        }

        if (ArabicDigitRegex().IsMatch(rendered) || EnglishDimRegex().IsMatch(rendered))
        {
            return false;
        }

        foreach (var term in ForbiddenDimensionTerms)
        {
            if (rendered.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var imp in ForbiddenImperativeTerms)
        {
            if (rendered.Contains(imp, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsQuietBaseline(
        CompanionHomeostasisEngine engine,
        StateVector6D state,
        bool isGroup,
        PhysiologyFlags flags,
        string acuteEvent,
        bool enableAbsencePrompt,
        double ts)
    {
        if (acuteEvent is "profane_dead" or "ask_death" or "catch_cat" or "tease_appearance" or "tease_title" or "praise_craft" or "beg_break_rule" or "seek_intimacy")
        {
            if (!(isGroup && acuteEvent is "beg_break_rule" or "seek_intimacy"))
            {
                return false;
            }
        }

        if (flags.LowGlucose
            || flags.BodySleeping
            || flags.MaiWeaveSleeping
            || flags.MaiWeaveQuiet
            || flags.MorningGroggy
            || flags.DrowsyAdenosine
            || flags.CaffeineAlert)
        {
            return false;
        }

        if (state.Energy <= 35.0 || state.Barrier >= 60.0 || state.Warmth <= 38.0)
        {
            return false;
        }

        if (state.Fluster >= 28.0 && (!isGroup || engine.LastEventIsGroup))
        {
            return false;
        }

        if (isGroup)
        {
            return state.Warmth < 76.0;
        }

        if (enableAbsencePrompt
            && (engine.PendingAbsenceHours > engine.AbsenceThresholdHours
                || state.Lingering >= 42.0
                || (engine.LastUserMsgTs > 0.0 && engine.ActiveAbsenceHours(ts) > engine.AbsenceThresholdHours)))
        {
            return false;
        }

        if (state.Closeness >= 80.0 && state.Barrier <= 28.0)
        {
            return false;
        }

        if (state.Warmth >= 74.0 && state.Energy > 35.0)
        {
            return false;
        }

        return true;
    }

    private static ulong ComputeFnv1a64(string input)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (byte b in Encoding.UTF8.GetBytes(input))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }
}
