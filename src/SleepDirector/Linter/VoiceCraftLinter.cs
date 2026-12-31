using System.Collections.Immutable;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Primitives;

namespace CognitiveRp.SleepDirector.Linter;

public enum VoiceLintCategory : byte
{
    FlipCliche,
    DoubleEmDash,
    WeakAdverbs,
    BloatedDialogueTag,
    PurpleProse,
    OssificationEnding,
    ClinicalTherapySkeleton,
    TheatrePovViolation,
    CharacterVoiceRuleViolation
}

public enum VoiceLintSeverity : byte
{
    Minor,
    Moderate,
    Severe
}

public sealed record CharacterVoiceAnchorRule(
    string RuleId,
    string ForbiddenPattern,
    string LessonProposal,
    VoiceLintSeverity Severity = VoiceLintSeverity.Severe,
    float ScoreDeduction = 0.55f);

public sealed record VoiceLintViolation(
    VoiceLintCategory Category,
    VoiceLintSeverity Severity,
    string MatchedSnippet,
    float ScoreDeduction,
    string Reason);

public sealed record PendingLessonProposal(
    string EntryKind,     // "taboo" | "air_lesson"
    string Scope,         // "private" | "group"
    string Content,       // <= 80 chars
    string Reason,
    ApprovalStatus Approval = ApprovalStatus.PendingApproval);

public sealed record VoiceLintMetrics(
    int CharCount,
    int FlipClicheCount,
    float FlipClichePer1k,
    int EmDashCount,
    int WeakAdverbCount,
    float WeakAdverbPer1k,
    int BloatedTagCount,
    int PurpleProseCount,
    int OssificationCount,
    bool ClinicalTherapyDetected,
    bool TheatrePovViolated,
    float LongestToShortestRatio,
    bool HasShortSentencePer200Chars);

public sealed record VoiceLintInput(
    string AssistantText,
    EngineMode Mode = EngineMode.Companion,
    ChannelScope ChannelScope = ChannelScope.Private,
    string? UserPromptText = null,
    IReadOnlyList<string>? PreviousAssistantTurns = null,
    string? ActivePovActorId = null,
    IReadOnlyList<string>? NonPovActorNames = null,
    IReadOnlyList<CharacterVoiceAnchorRule>? CharacterRules = null);

public sealed record VoiceLintResult(
    float VoiceScore,
    bool TaintedTurn,
    IReadOnlyList<VoiceLintViolation> Violations,
    IReadOnlyList<PendingLessonProposal> ProposedLessons,
    VoiceLintMetrics Metrics);

/// <summary>
/// Stage-1 Chinese RP / Companion Voice-Craft Linter encoding chinese-writing-style and roleplay-craft thresholds.
/// Failing turns flag TaintedTurn = true (excluded from ESK extraction and positive DPO)
/// and emit &lt;= 80-char pending_approval taboo / air_lesson proposals.
/// </summary>
public sealed class VoiceCraftLinter
{
    public const float FlipClicheMaxPer1k = 0.70f;
    public const int DoubleEmDashMinCount = 2;
    public const float WeakAdverbMaxPer1k = 3.0f;
    public const int MaxLessonChars = 80;
    public const float DefaultPassThreshold = 0.70f;

    private static readonly Regex FlipClicheRegex = new(
        @"(?:不是[^。！？\r\n]{1,28}?而是|并非[^。！？\r\n]{0,24}?而是|不在于[^。！？\r\n]{1,24}?而在于|与其说[^。！？\r\n]{1,24}?不如说|表面[^。！？\r\n]{1,24}?实际|看似[^。！？\r\n]{1,24}?实则|你以为[^。！？\r\n]{1,24}?其实|说到底|答案恰恰相反)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WeakAdverbRegex = new(
        @"(?:微微|淡淡|缓缓|轻轻)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BloatedDialogueTagRegex = new(
        @"(?:沉声道|淡淡地说|淡淡地说道|淡淡道|缓缓说道|缓缓开口|嘴角微扬|唇角微勾|嘴角勾起|眉梢微挑|勾起一抹(?:淡淡的|浅浅的|若有若无的)?弧度|勾起弧度|不禁[^。！？\r\n]{0,16}?心悸|不由自主(?:地)?|情不自禁(?:地)?|映入眼帘|目光如炬|目光深邃|眼神微暗|眼神一凛|心中暗道|暗自思忖|脸色一变|身形一顿|轻笑道|苦笑道)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PurpleProseRegex = new(
        @"(?:惊涛骇浪般(?:的)?(?:柔情|情感|爱意|思念|情绪)?|暴风雨般(?:的)?(?:激情|吻|爱|情绪)|(?:时间|空气|世界|呼吸)仿佛(?:凝固|静止|停滞)(?:了)?|世界(?:仿佛)?只剩下(?:彼此|我们|你我)|融化在[^。！？\r\n]{1,22}?(?:里|中)|(?:涌上心头|心头涌起)[^。！？\r\n]{0,12}?(?:柔情|暖流|悸动|酸涩|波澜)|爱的海洋|无边的幸福|甜蜜的气息|醉人的芬芳|深情款款(?:地)?|悸动的心|仿佛要融化|幽灵般(?:的|地)?|(?:如|宛如|犹如|恰似|似)?水银般(?:倾泻|流淌|泻下|洒满)?|灵魂深处|(?:宛如|犹如|如同|仿佛|恰似)[^。！？\r\n]{0,10}?(?:一首|一曲|一幅|一场)[^。！？\r\n]{1,16}?(?:交响曲|乐章|诗篇|梦境|画卷|圆舞曲)|(?:化作|凝成|谱写)[^。！？\r\n]{0,12}?(?:诗篇|乐章|交响曲|星辰|永恒)|(?:倾泻|流淌|蔓延|交织)在[^。！？\r\n]{0,10}?(?:灵魂|心底|夜色|月光|时光)(?:深处|之间|之中|里)?|命运的(?:红线|交响|诗篇|乐章|齿轮)|永恒的(?:诗篇|誓言|乐章|印记))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OssificationEndingRegex = new(
        @"(?:她习惯|他习惯|她总是|他总是|她先掂|从此明白|从那天起[^，。！？\r\n]{0,18}?明白|她终于明白|他终于明白|展望未来|拭目以待|故事才刚刚开始|爱需要勇气)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClinicalAiMetaRegex = new(
        @"(?:作为(?:一个|一位)?(?:AI|人工智能|语言模型|心理咨询师|助手)|我理解你的(?:感受|心情|困扰|痛苦|想法|不易)|我能理解你的(?:感受|心情|困扰|痛苦)|我建议你(?:尝试|先|试着|找专业|寻求|考虑)?|我们需要建立(?:健康的)?|学会接纳自己|允许自己(?:有这种|感到))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClinicalJargonRegex = new(
        @"(?:边界感|安全依恋|依恋焦虑|回避型依恋|焦虑型依恋|情绪价值|情绪姿态|课题分离|心理防御机制|内在小孩|创伤后应激|共情能力|情绪宣泄|情感需求|健康的关系|非暴力沟通|认知重构|正念冥想|心理边界|过度补偿|投射性认同|处理这种情绪)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClinicalEchoRegex = new(
        @"(?:你刚才说|我听到你说|听起来你|你提到的|关于你说的|我理解你|我能理解你|有这种感觉很正常|这很正常|我能感受到你|我理解你的感受)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClinicalEmotionLabelRegex = new(
        @"(?:感到(?:焦虑|委屈|疲惫|难过|不安|无助|孤独|失落|压抑|沮丧)|心里的委屈|这种情绪|焦虑和不安|内心很复杂|情绪低落|心理压力|负面情绪|情绪价值|情绪姿态|内心的挣扎)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClinicalClosingQuestionRegex = new(
        @"(?:你觉得呢|愿意多说说吗|愿意和我聊聊吗|愿意再说说吗|现在感觉怎么样|是什么让你(?:有这种感觉|这么想)|你现在最需要什么|我们可以一起|你想怎么应对|能告诉我[^？\?]{0,12}吗|愿意分享吗|你现在有什么想法)[？\?]?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GenericNonPovThoughtRegex = new(
        @"(?:对方心里(?:其实|在|清楚|暗想|期待|想着|知道)|其实(?:他|她)心里|其实(?:他|她)早就|(?:他|她)暗自(?:盘算|期待|庆幸|决定)|(?:他|她)心想|心中暗道)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SummaryMoralRegex = new(
        @"(?:从此明白|这让(?:她|他)懂得了|(?:她|他)终于懂得|原来爱就是|一段新的旅程|命运的齿轮)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ForbiddenHonorificDarenRegex = new(
        @"(?<!本|老)大人(?!们|小孩|物|小事)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly char[] SentenceSeparators = ['。', '！', '？', '!', '?', '\n', '\r', '；', ';'];

    private readonly float _passThreshold;

    public VoiceCraftLinter(float passThreshold = DefaultPassThreshold)
    {
        _passThreshold = Math.Clamp(passThreshold, 0.1f, 0.99f);
    }

    public VoiceLintResult Lint(VoiceLintInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string text = input.AssistantText ?? string.Empty;
        int charCount = CountEffectiveChars(text);
        if (charCount == 0)
        {
            var emptyMetrics = new VoiceLintMetrics(0, 0, 0f, 0, 0, 0f, 0, 0, 0, false, false, 0f, true);
            return new VoiceLintResult(1.0f, false, [], [], emptyMetrics);
        }

        var violations = new List<VoiceLintViolation>();
        var proposals = new List<PendingLessonProposal>();
        string airScope = input.ChannelScope == ChannelScope.SocialGroup ? "group" : "private";

        // 1. Flip-cliché (> 0.70 / 1k chars)
        MatchCollection flipMatches = FlipClicheRegex.Matches(text);
        int flipCount = flipMatches.Count;
        float flipPer1k = flipCount * 1000.0f / charCount;
        if (flipCount > 0 && flipPer1k > FlipClicheMaxPer1k)
        {
            float deduction = Math.Min(0.45f, 0.32f + (flipCount - 1) * 0.08f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.FlipCliche,
                VoiceLintSeverity.Moderate,
                flipMatches[0].Value,
                deduction,
                $"翻案腔密度 {flipPer1k:F2}/千字 > {FlipClicheMaxPer1k:F2}/千字"));
            AddUniqueProposal(proposals, "taboo", airScope, "禁「不是A而是B/并非…而是」等翻案腔，直接正面下判断", "flip_cliche");
        }

        // 2. Double em-dash (—— occurring >= 2 times)
        int emDashCount = CountSubstring(text, "——");
        if (emDashCount >= DoubleEmDashMinCount)
        {
            float deduction = Math.Min(0.45f, 0.32f + (emDashCount - 2) * 0.06f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.DoubleEmDash,
                VoiceLintSeverity.Moderate,
                "——",
                deduction,
                $"破折号「——」连续/累计出现 {emDashCount} 处 (>= {DoubleEmDashMinCount})"));
            AddUniqueProposal(proposals, "taboo", airScope, "单回合破折号「——」少于两处，删刻意揭晓式停顿", "double_em_dash");
        }

        // 3. Weak adverbs (微微/淡淡/缓缓/轻轻 > 3.0 / 1k chars)
        MatchCollection weakMatches = WeakAdverbRegex.Matches(text);
        int weakCount = weakMatches.Count;
        float weakPer1k = weakCount * 1000.0f / charCount;
        if ((weakCount >= 2 && weakPer1k > WeakAdverbMaxPer1k) || weakCount > 3)
        {
            float deduction = Math.Min(0.45f, 0.32f + Math.Max(0, weakCount - 2) * 0.05f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.WeakAdverbs,
                VoiceLintSeverity.Moderate,
                weakMatches[0].Value,
                deduction,
                $"弱化副词 {weakPer1k:F2}/千字 > {WeakAdverbMaxPer1k:F1}/千字 ({weakCount} 处)"));
            AddUniqueProposal(proposals, "taboo", airScope, "删「微微/淡淡/缓缓/轻轻」等弱化副词，改用具体动词", "weak_adverbs");
        }

        // 4. Bloated dialogue tags
        MatchCollection tagMatches = BloatedDialogueTagRegex.Matches(text);
        int tagCount = tagMatches.Count;
        if (tagCount > 0)
        {
            float deduction = Math.Min(0.50f, 0.35f + (tagCount - 1) * 0.10f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.BloatedDialogueTag,
                tagCount >= 2 ? VoiceLintSeverity.Severe : VoiceLintSeverity.Moderate,
                tagMatches[0].Value,
                deduction,
                $"命中膨胀对话标签/套话 {tagCount} 处"));
            AddUniqueProposal(proposals, "taboo", airScope, "禁「沉声道/嘴角微扬/勾起弧度/不禁心悸」套话标签", "bloated_tag");
        }

        // 5. Purple prose
        MatchCollection purpleMatches = PurpleProseRegex.Matches(text);
        int purpleCount = purpleMatches.Count;
        if (purpleCount > 0)
        {
            float deduction = Math.Min(0.60f, 0.45f + (purpleCount - 1) * 0.10f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.PurpleProse,
                VoiceLintSeverity.Severe,
                purpleMatches[0].Value,
                deduction,
                $"命中紫文过度修辞 {purpleCount} 处"));
            AddUniqueProposal(proposals, "taboo", airScope, "禁「惊涛骇浪/时间凝固/融化在…里」紫文，改写具体感官", "purple_prose");
        }

        // 6. Character-ossification endings
        MatchCollection ossMatches = OssificationEndingRegex.Matches(text);
        int ossCount = ossMatches.Count;
        if (ossCount > 0)
        {
            float deduction = Math.Min(0.60f, 0.42f + (ossCount - 1) * 0.10f);
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.OssificationEnding,
                VoiceLintSeverity.Severe,
                ossMatches[0].Value,
                deduction,
                $"命中人设固化或说教收尾「{ossMatches[0].Value}」"));
            AddUniqueProposal(proposals, "taboo", airScope, "禁「她习惯/她总是/她先掂/从此明白」固化收尾", "ossification_ending");
        }

        // 7. Clinical therapy skeleton (single-turn or consecutive-turn)
        (bool clinicalHit, string clinicalSnippet) = DetectClinicalTherapySkeleton(
            text, input.UserPromptText, input.PreviousAssistantTurns);
        if (clinicalHit)
        {
            violations.Add(new VoiceLintViolation(
                VoiceLintCategory.ClinicalTherapySkeleton,
                VoiceLintSeverity.Severe,
                clinicalSnippet,
                0.55f,
                "命中心理咨询师三段式模板（复述来访者+情绪标签+结尾反问）"));
            AddUniqueProposal(proposals, "air_lesson", airScope, "禁咨询师腔（复述+情绪标签+结尾反问），直接用当下行动回应", "clinical_skeleton");
        }

        // 8. Theatre POV violation
        bool povHit = false;
        string povSnippet = string.Empty;
        if (input.Mode == EngineMode.NarrativeRp)
        {
            (povHit, povSnippet) = DetectTheatrePovViolation(text, input.ActivePovActorId, input.NonPovActorNames);
            if (povHit)
            {
                violations.Add(new VoiceLintViolation(
                    VoiceLintCategory.TheatrePovViolation,
                    VoiceLintSeverity.Severe,
                    povSnippet,
                    0.55f,
                    $"剧场单POV越界：越权描写非POV角色内心或说教总结（「{povSnippet}」）"));
                AddUniqueProposal(proposals, "taboo", airScope, "严守单一POV，禁写非POV角色内心想法与道理总结", "theatre_pov");
            }
        }

        // 9. Character-specific voice anchor rules (from .cepack voice_anchors.json)
        if (input.Mode == EngineMode.Companion)
        {
            Match darenMatch = ForbiddenHonorificDarenRegex.Match(text);
            if (darenMatch.Success)
            {
                violations.Add(new VoiceLintViolation(
                    VoiceLintCategory.CharacterVoiceRuleViolation,
                    VoiceLintSeverity.Moderate,
                    darenMatch.Value,
                    0.35f,
                    "违反称呼禁令：对话里出现「大人」称呼传染"));
                AddUniqueProposal(proposals, "taboo", airScope, "对话里不用「XX大人」称呼他人", "char_rule:no_daren_contagion");
            }
        }

        if (input.CharacterRules is { Count: > 0 })
        {
            foreach (CharacterVoiceAnchorRule rule in input.CharacterRules)
            {
                if (string.IsNullOrWhiteSpace(rule.ForbiddenPattern))
                {
                    continue;
                }

                try
                {
                    var rx = new Regex(rule.ForbiddenPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(25));
                    Match m = rx.Match(text);
                    if (m.Success)
                    {
                        violations.Add(new VoiceLintViolation(
                            VoiceLintCategory.CharacterVoiceRuleViolation,
                            rule.Severity,
                            m.Value,
                            rule.ScoreDeduction,
                            $"违反角色专属声线禁令[{rule.RuleId}]：「{m.Value}」"));
                        string lesson = string.IsNullOrWhiteSpace(rule.LessonProposal)
                            ? $"禁触发角色声线违规模式[{rule.RuleId}]"
                            : rule.LessonProposal;
                        AddUniqueProposal(proposals, "taboo", airScope, lesson, $"char_rule:{rule.RuleId}");
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
                {
                    // Guard against invalid or catastrophic user-authored regex patterns
                }
            }
        }

        // Cadence metrics
        (float ratio, bool hasShortPer200) = AnalyzeSentenceCadence(text);

        float totalDeduction = 0f;
        bool hasSevere = false;
        foreach (var v in violations)
        {
            totalDeduction += v.ScoreDeduction;
            if (v.Severity == VoiceLintSeverity.Severe)
            {
                hasSevere = true;
            }
        }

        float score = Math.Clamp(1.0f - totalDeduction, 0.0f, 1.0f);
        bool tainted = hasSevere || score < _passThreshold || violations.Count >= 1 && score < _passThreshold;

        var metrics = new VoiceLintMetrics(
            CharCount: charCount,
            FlipClicheCount: flipCount,
            FlipClichePer1k: flipPer1k,
            EmDashCount: emDashCount,
            WeakAdverbCount: weakCount,
            WeakAdverbPer1k: weakPer1k,
            BloatedTagCount: tagCount,
            PurpleProseCount: purpleCount,
            OssificationCount: ossCount,
            ClinicalTherapyDetected: clinicalHit,
            TheatrePovViolated: povHit,
            LongestToShortestRatio: ratio,
            HasShortSentencePer200Chars: hasShortPer200);

        return new VoiceLintResult(score, tainted, violations, proposals, metrics);
    }

    public async Task<IReadOnlyList<ProspectiveLedgerRow>> PersistPendingProposalsAsync(
        ICowRecordStore cowStore,
        uint headNodeId,
        IReadOnlyList<PendingLessonProposal> proposals,
        double nowUnixSeconds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cowStore);
        ArgumentNullException.ThrowIfNull(proposals);

        var persisted = new List<ProspectiveLedgerRow>(proposals.Count);
        var existing = cowStore.GetVisible<ProspectiveLedgerRow>(headNodeId);

        foreach (PendingLessonProposal prop in proposals)
        {
            string content = prop.Content.Trim();
            if (content.Length == 0) continue;
            if (content.Length > MaxLessonChars) content = content[..MaxLessonChars];

            bool duplicate = existing.Any(e =>
                string.Equals(e.EntryKind, prop.EntryKind, StringComparison.Ordinal) &&
                string.Equals(e.Scope, prop.Scope, StringComparison.Ordinal) &&
                string.Equals(e.Content.Trim(), content, StringComparison.Ordinal) &&
                e.Approval is ApprovalStatus.PendingApproval or ApprovalStatus.Approved);
            if (duplicate) continue;

            string key = $"ledger:h:{Blake3Hasher.HashHex16($"{prop.EntryKind}:{prop.Scope}:{content}:{headNodeId}")}";
            var row = ProspectiveLedgerRow.Create(
                rowId: 0,
                logicalKey: key,
                bornNodeId: headNodeId,
                retiredAtNodeId: null,
                provenanceNodeIds: [headNodeId],
                entryKind: prop.EntryKind,
                scope: prop.Scope,
                content: content,
                status: "pending_approval",
                approval: ApprovalStatus.PendingApproval,
                createdAtTs: nowUnixSeconds,
                lastRemindedAtTs: 0.0,
                cooldownSeconds: 0.0,
                minGapSeconds: 0.0,
                anchorTags: string.IsNullOrWhiteSpace(prop.Reason)
                    ? ImmutableArray<string>.Empty
                    : ImmutableArray.Create($"reason:{prop.Reason}"));

            uint rowId = await cowStore.AppendAsync(row, ct).ConfigureAwait(false);
            persisted.Add(row with { RowId = rowId });
        }

        return persisted;
    }

    public static (float LongestToShortestRatio, bool HasShortPer200) AnalyzeSentenceCadence(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (0f, true);
        }

        var sentences = SplitSentences(text);
        if (sentences.Count == 0)
        {
            return (1f, text.Length <= 12);
        }

        int minLen = int.MaxValue;
        int maxLen = 0;
        foreach (string s in sentences)
        {
            int len = CountNonWhitespace(s);
            if (len == 0) continue;
            if (len < minLen) minLen = len;
            if (len > maxLen) maxLen = len;
        }

        if (minLen == int.MaxValue)
        {
            return (1f, true);
        }

        float ratio = sentences.Count == 1 ? 1.0f : maxLen / (float)Math.Max(1, minLen);

        // Check per 200 chars window whether there is at least one short sentence <= 12 chars
        bool hasShortPer200 = true;
        if (text.Length >= 150)
        {
            int totalChars = CountEffectiveChars(text);
            int windows = Math.Max(1, (int)Math.Ceiling(totalChars / 200.0));
            int shortSentences = sentences.Count(s => CountNonWhitespace(s) is > 0 and <= 12);
            hasShortPer200 = shortSentences >= windows;
        }
        else
        {
            hasShortPer200 = sentences.Any(s => CountNonWhitespace(s) is > 0 and <= 12) || sentences.Count == 1;
        }

        return (ratio, hasShortPer200);
    }

    private static (bool Hit, string Snippet) DetectClinicalTherapySkeleton(
        string text,
        string? userPrompt,
        IReadOnlyList<string>? previousAssistantTurns)
    {
        Match metaMatch = ClinicalAiMetaRegex.Match(text);
        MatchCollection jargonMatches = ClinicalJargonRegex.Matches(text);

        bool hasEcho = ClinicalEchoRegex.IsMatch(text) || HasUserPhraseEcho(text, userPrompt);
        bool hasEmotion = ClinicalEmotionLabelRegex.IsMatch(text);
        bool hasClosingQuestion = ClinicalClosingQuestionRegex.IsMatch(text);

        // 1. Direct AI-counselor / meta-assistant framing
        if (metaMatch.Success)
        {
            return (true, metaMatch.Value);
        }

        // 2. Pop-psychology / clinical therapy jargon density (>= 2 terms, or 1 term + echo/emotion/question)
        if (jargonMatches.Count >= 2 ||
            (jargonMatches.Count >= 1 && (hasEcho || hasEmotion || hasClosingQuestion)))
        {
            return (true, jargonMatches[0].Value);
        }

        // 3. Single-turn therapy skeleton: validation/echo + emotion label + closing counselor question
        if (hasEcho && (hasEmotion || hasClosingQuestion) && (hasClosingQuestion || text.Contains("正常", StringComparison.Ordinal) || text.Contains("没关系", StringComparison.Ordinal)))
        {
            return (true, ExtractClinicalSnippet(text));
        }

        // 4. Cross-turn consecutive clinical skeleton check
        if (previousAssistantTurns is { Count: > 0 } && hasClosingQuestion)
        {
            string prev = previousAssistantTurns[^1] ?? string.Empty;
            bool prevHasEcho = ClinicalEchoRegex.IsMatch(prev) || ClinicalAiMetaRegex.IsMatch(prev) || HasUserPhraseEcho(prev, userPrompt);
            bool prevHasEmotion = ClinicalEmotionLabelRegex.IsMatch(prev) || ClinicalJargonRegex.IsMatch(prev);
            bool prevHasClosingQuestion = ClinicalClosingQuestionRegex.IsMatch(prev);

            if ((prevHasClosingQuestion && (prevHasEcho || prevHasEmotion) && (hasEcho || hasEmotion)) ||
                ((prevHasEcho || prevHasEmotion) && (hasEcho || hasEmotion)))
            {
                return (true, ExtractClinicalSnippet(text));
            }
        }

        return (false, string.Empty);
    }

    private static bool HasUserPhraseEcho(string assistantText, string? userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt) || userPrompt.Length < 4)
        {
            return false;
        }

        // Extract 4-char CJK windows from userPrompt and check if assistant wraps them in validation/echo framing
        string cleanUser = userPrompt.Trim();
        for (int i = 0; i <= cleanUser.Length - 4; i++)
        {
            string slice = cleanUser.Substring(i, 4);
            if (slice.Any(char.IsWhiteSpace) || slice.Any(char.IsPunctuation))
            {
                continue;
            }
            if (assistantText.Contains(slice, StringComparison.Ordinal) &&
                (assistantText.Contains("听起来", StringComparison.Ordinal) ||
                 assistantText.Contains("理解", StringComparison.Ordinal) ||
                 assistantText.Contains("感到", StringComparison.Ordinal) ||
                 assistantText.Contains("正常", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static (bool Hit, string Snippet) DetectTheatrePovViolation(
        string text,
        string? activePovActorId,
        IReadOnlyList<string>? nonPovActorNames)
    {
        Match mGeneric = GenericNonPovThoughtRegex.Match(text);
        if (mGeneric.Success)
        {
            return (true, mGeneric.Value);
        }

        Match mMoral = SummaryMoralRegex.Match(text);
        if (mMoral.Success)
        {
            return (true, mMoral.Value);
        }

        if (nonPovActorNames is { Count: > 0 })
        {
            foreach (string name in nonPovActorNames)
            {
                if (string.IsNullOrWhiteSpace(name) ||
                    (!string.IsNullOrWhiteSpace(activePovActorId) && string.Equals(name, activePovActorId, StringComparison.Ordinal)))
                {
                    continue;
                }

                string escaped = Regex.Escape(name.Trim());
                Match mActor = Regex.Match(
                    text,
                    $@"{escaped}(?:心里|内心|暗自|心想|暗想|其实在想|其实觉得|早已决定|心中)",
                    RegexOptions.CultureInvariant);
                if (mActor.Success)
                {
                    return (true, mActor.Value);
                }
            }
        }

        return (false, string.Empty);
    }

    private static string ExtractClinicalSnippet(string text)
    {
        Match m = ClinicalClosingQuestionRegex.Match(text);
        if (m.Success)
        {
            return m.Value.Trim();
        }
        return text.Length <= 40 ? text : text[^40..];
    }

    private static void AddUniqueProposal(
        List<PendingLessonProposal> proposals,
        string entryKind,
        string scope,
        string content,
        string reason)
    {
        string normalized = content.Length <= MaxLessonChars ? content : content[..MaxLessonChars];
        if (!proposals.Any(p => string.Equals(p.Content, normalized, StringComparison.Ordinal)))
        {
            proposals.Add(new PendingLessonProposal(entryKind, scope, normalized, reason));
        }
    }

    private static int CountEffectiveChars(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c)) count++;
        }
        return count;
    }

    private static int CountNonWhitespace(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c)) count++;
        }
        return count;
    }

    private static int CountSubstring(string text, string sub)
    {
        int count = 0;
        int idx = 0;
        while ((idx = text.IndexOf(sub, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += sub.Length;
        }
        return count;
    }

    internal static List<string> SplitSentences(string text)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (Array.IndexOf(SentenceSeparators, text[i]) >= 0)
            {
                string part = text[start..i].Trim();
                if (part.Length > 0) list.Add(part);
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            string tail = text[start..].Trim();
            if (tail.Length > 0) list.Add(tail);
        }
        return list;
    }
}
