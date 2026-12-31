using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace CognitiveRp.Drivers.Companion;

public sealed record CompanionEventSpec(
    string Name,
    string LabelZh,
    int Priority,
    Regex Pattern,
    ImmutableDictionary<string, double> Deltas,
    Regex? AntiPattern = null,
    bool GroupAllowed = true,
    ImmutableDictionary<string, double>? GroupScales = null);

public readonly record struct DetectedCompanionEvent(
    CompanionEventSpec Spec,
    string MatchedText);

public sealed record AppliedEventRecord(
    double Timestamp,
    string Name,
    string LabelZh,
    bool IsGroup,
    int RepeatIndex,
    double Factor,
    ImmutableDictionary<string, double> AppliedDeltas);

/// <summary>
/// 14 deterministic Chinese rule-based event detectors with anti-patterns, priority order,
/// and Private/SocialGroup scaling (0 LLM tokens).
/// </summary>
public static class CompanionEventDetector
{
    public static readonly ImmutableDictionary<string, double> GroupNoBondingScales =
        ImmutableDictionary<string, double>.Empty
            .Add(CompanionDimensions.Closeness, 0.0)
            .Add(CompanionDimensions.Barrier, 0.0)
            .Add(CompanionDimensions.Lingering, 0.0)
            .Add(CompanionDimensions.Warmth, 0.5)
            .Add(CompanionDimensions.Fluster, 0.6)
            .Add(CompanionDimensions.Energy, 1.0);

    public static readonly ImmutableHashSet<string> HostileEvents =
        ImmutableHashSet.Create(StringComparer.Ordinal, "profane_dead", "rude_urge", "cold_dismiss");

    public static readonly ImmutableArray<CompanionEventSpec> Specs = BuildSpecs();

    public static readonly ImmutableDictionary<string, CompanionEventSpec> Index =
        Specs.ToImmutableDictionary(s => s.Name, StringComparer.Ordinal);

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static ImmutableDictionary<string, double> Map(params (string Key, double Value)[] pairs)
    {
        var b = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs)
        {
            b[k] = v;
        }
        return b.ToImmutable();
    }

    private static ImmutableArray<CompanionEventSpec> BuildSpecs() =>
    [
        // 1. 亵渎逝者 / 逆鳞（最高优先级）
        new CompanionEventSpec(
            Name: "profane_dead",
            LabelZh: "亵渎逝者",
            Priority: 100,
            Pattern: Rx(@"(?:坟头蹦迪|骨灰(?:扬了|拌|泡|冲)|拿死人(?:开)?玩笑|死得好笑|尸体(?:真)?好玩|葬礼(?:整活|搞笑|笑话|派对)|消费逝者|死人(?:真|好)蠢|随便埋了得了)"),
            Deltas: Map((CompanionDimensions.Warmth, -14.0), (CompanionDimensions.Barrier, 15.0), (CompanionDimensions.Closeness, -8.0), (CompanionDimensions.Lingering, 6.0)),
            GroupScales: Map((CompanionDimensions.Warmth, 0.8), (CompanionDimensions.Barrier, 1.0), (CompanionDimensions.Closeness, 0.3), (CompanionDimensions.Lingering, 0.0))),

        // 2. 追问自己死期（禁忌与不忍）
        new CompanionEventSpec(
            Name: "ask_death",
            LabelZh: "追问死期",
            Priority: 95,
            Pattern: Rx(@"(?:我(?:以后|将来|未来|到底)?(?:会|能)?怎么死|我什么时候死|我几岁(?:会)?(?:走|死)|能(?:看到|看见|预言|算)我(?:的)?(?:死|怎么死|什么时候走)|预言一下我的死|我的死期|看看我的死相)"),
            AntiPattern: Rx(@"(?:笑死了|累死了|饿死了|困死了|吓死了|烦死了|气死了)"),
            Deltas: Map((CompanionDimensions.Barrier, 7.0), (CompanionDimensions.Warmth, -5.0), (CompanionDimensions.Lingering, 8.0), (CompanionDimensions.Fluster, 3.0)),
            GroupScales: Map((CompanionDimensions.Barrier, 0.7), (CompanionDimensions.Warmth, 0.7), (CompanionDimensions.Lingering, 0.0), (CompanionDimensions.Fluster, 0.5))),

        // 3. 无理催促 / 使唤嫌慢
        new CompanionEventSpec(
            Name: "rude_urge",
            LabelZh: "无理催促",
            Priority: 90,
            Pattern: Rx(@"(?:快点回|别磨叽|真磨叽|怎么这么慢|半天不回|赶紧干活|闭嘴|滚开|你烦不烦|蠢死了|少废话|废话真多|快点啊催死了)"),
            AntiPattern: Rx(@"(?:不嫌(?:你)?慢|不用急|别急|慢慢来|没催你|慢点没关系)"),
            Deltas: Map((CompanionDimensions.Warmth, -10.0), (CompanionDimensions.Barrier, 9.0), (CompanionDimensions.Closeness, -3.0)),
            GroupScales: Map((CompanionDimensions.Warmth, 0.8), (CompanionDimensions.Barrier, 0.9), (CompanionDimensions.Closeness, 0.0))),

        // 4. 冷言推开 / 刻意疏离
        new CompanionEventSpec(
            Name: "cold_dismiss",
            LabelZh: "冷言疏离",
            Priority: 85,
            Pattern: Rx(@"(?:不用你管|少管我|关你(?:什么|屁)事|随便吧|无所谓了|别烦我|不需要你|去找别人|滚远点|不想理你)"),
            AntiPattern: Rx(@"(?:不用你操心啦|不用你累着|别累坏自己)"),
            Deltas: Map((CompanionDimensions.Warmth, -7.0), (CompanionDimensions.Barrier, 8.0), (CompanionDimensions.Lingering, 9.0), (CompanionDimensions.Closeness, -3.0)),
            GroupScales: Map((CompanionDimensions.Warmth, 0.7), (CompanionDimensions.Barrier, 0.8), (CompanionDimensions.Lingering, 0.0), (CompanionDimensions.Closeness, 0.0))),

        // 5. 既定亲近与体量贴近（私聊主导）
        new CompanionEventSpec(
            Name: "seek_intimacy",
            LabelZh: "既定亲近",
            Priority: 82,
            Pattern: Rx(@"(?:手套|掌心|手心|鞋边|外套口袋|兜里|挨着你|靠过来|靠在你|抱(?:一下|抱|紧)|牵手|拉(?:拉)?手|摸摸头|揉揉头|到你(?:肩|下巴)|身高差|贴紧)"),
            AntiPattern: Rx(@"(?:一次性手套|洗碗手套|橡胶手套|外卖手套)"),
            Deltas: Map((CompanionDimensions.Fluster, 15.0), (CompanionDimensions.Closeness, 4.0), (CompanionDimensions.Barrier, -4.0), (CompanionDimensions.Warmth, 5.0)),
            GroupAllowed: false,
            GroupScales: Map((CompanionDimensions.Fluster, 0.25), (CompanionDimensions.Closeness, 0.0), (CompanionDimensions.Barrier, 0.0), (CompanionDimensions.Warmth, 0.2))),

        // 6. 抓包看猫 / 逗猫
        new CompanionEventSpec(
            Name: "catch_cat",
            LabelZh: "抓包看猫",
            Priority: 78,
            Pattern: Rx(@"(?:(?:又|偷|在|去)?(?:看|瞄|盯|摸|撸|抱|逗|吸).{0,4}(?:小猫|猫猫|猫咪|猫)|看猫呢|看小猫|偷偷看猫|抓包.*猫)"),
            Deltas: Map((CompanionDimensions.Fluster, 14.0), (CompanionDimensions.Warmth, 5.0), (CompanionDimensions.Barrier, -3.0)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.75), (CompanionDimensions.Warmth, 0.6), (CompanionDimensions.Barrier, 0.0))),

        // 7. 逗呆毛 / 外观细节
        new CompanionEventSpec(
            Name: "tease_appearance",
            LabelZh: "逗外观呆毛",
            Priority: 75,
            Pattern: Rx(@"(?:呆毛|翘起来了|发饰|头(?:上|顶)的(?:发卡|花)|发丝乱|袖口|袖子沾|今天(?:穿得|长得好|真)?可爱|耳尖红|脸红了)"),
            AntiPattern: Rx(@"(?:不可爱|难看死了)"),
            Deltas: Map((CompanionDimensions.Fluster, 13.0), (CompanionDimensions.Warmth, 4.0), (CompanionDimensions.Closeness, 2.0)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.65), (CompanionDimensions.Warmth, 0.5), (CompanionDimensions.Closeness, 0.0))),

        // 8. 夸手工 / 写诗 / 手巧
        new CompanionEventSpec(
            Name: "praise_craft",
            LabelZh: "夸手工写诗",
            Priority: 72,
            Pattern: Rx(@"(?:手真巧|心灵手巧|你写得真好|写的诗真好|(?:诗|词|悼词|字|蝴蝶|手工|编织|绣|点心|折得|写得).{0,8}(?:真好|好好看|真好看|好听|精致|有灵气|真棒|真用心|厉害|喜欢))"),
            AntiPattern: Rx(@"(?:不好看|写得差|难看|难吃|太差|丑死了|真烂)"),
            Deltas: Map((CompanionDimensions.Warmth, 6.0), (CompanionDimensions.Fluster, 10.0), (CompanionDimensions.Closeness, 3.0), (CompanionDimensions.Barrier, -2.0)),
            GroupScales: GroupNoBondingScales),

        // 9. 起哄尊称头衔
        new CompanionEventSpec(
            Name: "tease_title",
            LabelZh: "起哄头衔",
            Priority: 68,
            Pattern: Rx(@"(?:大人物|殿下|阁下大人|前辈大人|老师大人|神明大人|陛下|教主)"),
            Deltas: Map((CompanionDimensions.Fluster, 11.0), (CompanionDimensions.Barrier, 4.0), (CompanionDimensions.Warmth, -1.0)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.85), (CompanionDimensions.Barrier, 0.6), (CompanionDimensions.Warmth, 1.0))),

        // 10. 久别问候 / 哄好回温
        new CompanionEventSpec(
            Name: "reconcile_warm",
            LabelZh: "久别回温",
            Priority: 65,
            Pattern: Rx(@"(?:我回来(?:了|啦)|好久不见|刚忙完来找你|忙完(?:了)?第一时间|对不起|是我错了|我错了|别生气|别不开心|消消气|想你了|刚才不是故意的)"),
            Deltas: Map((CompanionDimensions.Warmth, 8.0), (CompanionDimensions.Closeness, 5.0), (CompanionDimensions.Barrier, -4.0), (CompanionDimensions.Lingering, -12.0)),
            GroupScales: Map((CompanionDimensions.Warmth, 0.4), (CompanionDimensions.Closeness, 0.0), (CompanionDimensions.Barrier, 0.0), (CompanionDimensions.Lingering, 0.0))),

        // 11. 投喂带吃喝 / 关照叮嘱
        new CompanionEventSpec(
            Name: "care_gift",
            LabelZh: "关照投喂",
            Priority: 62,
            Pattern: Rx(@"(?:给你带了|留了(?:一半|些|点)?给你|喝点热水|吃了吗|记得(?:休息|吃饭|喝水|早点睡)|天冷(?:了)?(?:多)?加衣|别熬夜|早点休息|辛苦了|别累着)"),
            Deltas: Map((CompanionDimensions.Warmth, 7.0), (CompanionDimensions.Closeness, 4.0), (CompanionDimensions.Barrier, -3.0), (CompanionDimensions.Lingering, -6.0)),
            GroupScales: GroupNoBondingScales),

        // 12. 撒娇求通宵 / 求破例
        new CompanionEventSpec(
            Name: "beg_break_rule",
            LabelZh: "撒娇求破例",
            Priority: 60,
            Pattern: Rx(@"(?:通宵|再玩(?:一会|十分钟|会儿)|让我熬(?:一会|会儿|夜)|破例(?:一次|一回)|就晚睡(?:一会|一次)|不睡(?:行不行|好不好|嘛)|求你了.{0,8}(?:熬|晚睡|别睡|再玩))"),
            Deltas: Map((CompanionDimensions.Fluster, 8.0), (CompanionDimensions.Warmth, 3.0), (CompanionDimensions.Barrier, -2.0), (CompanionDimensions.Closeness, 2.0)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.5), (CompanionDimensions.Warmth, 0.4), (CompanionDimensions.Barrier, 0.0), (CompanionDimensions.Closeness, 0.0))),

        // 13. 倾诉累 / 头疼 / 难受
        new CompanionEventSpec(
            Name: "share_tired",
            LabelZh: "倾诉疲惫",
            Priority: 58,
            Pattern: Rx(@"(?:好累|累死了|快累垮|心累|头疼|头痛|没睡好|失眠|好困|困死了|好难受|撑不住|心情(?:不好|好差)|压力好大|想歇会)"),
            Deltas: Map((CompanionDimensions.Warmth, 4.0), (CompanionDimensions.Closeness, 3.0), (CompanionDimensions.Barrier, -3.0), (CompanionDimensions.Energy, -1.0)),
            GroupScales: Map((CompanionDimensions.Warmth, 0.6), (CompanionDimensions.Closeness, 0.0), (CompanionDimensions.Barrier, 0.0), (CompanionDimensions.Energy, 0.5))),

        // 14. 催诗 / 交稿
        new CompanionEventSpec(
            Name: "urge_poem",
            LabelZh: "催诗交稿",
            Priority: 54,
            Pattern: Rx(@"(?:诗写完|写完(?:了)?吗|写完没|交稿|催稿|下一篇(?:悼词|诗)|今天写了多少|新诗呢|稿子呢)"),
            Deltas: Map((CompanionDimensions.Fluster, 9.0), (CompanionDimensions.Energy, -2.0), (CompanionDimensions.Barrier, -1.0)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.7), (CompanionDimensions.Energy, 1.0), (CompanionDimensions.Barrier, 0.0))),

        // 15. QQ 戳一戳轻碰
        new CompanionEventSpec(
            Name: "poke_touch",
            LabelZh: "戳一戳轻碰",
            Priority: 42,
            Pattern: Rx(@"(?:\[动作:\s*轻轻戳了戳|(?:戳了戳|戳一戳)(?:你|她|他|千寻))"),
            Deltas: Map((CompanionDimensions.Fluster, 6.0), (CompanionDimensions.Closeness, 1.5)),
            GroupScales: Map((CompanionDimensions.Fluster, 0.75), (CompanionDimensions.Closeness, 0.0)))
    ];

    public static IReadOnlyList<DetectedCompanionEvent> DetectEvents(
        string? text,
        bool isGroup = false,
        int maxEvents = 3)
    {
        var cleaned = text?.Trim();
        if (string.IsNullOrEmpty(cleaned) || maxEvents <= 0)
        {
            return Array.Empty<DetectedCompanionEvent>();
        }

        var hits = new List<DetectedCompanionEvent>(Math.Min(maxEvents, Specs.Length));
        // Specs are already ordered by descending priority, but keep explicit order guard.
        foreach (var spec in Specs.OrderByDescending(static s => s.Priority))
        {
            if (isGroup && !spec.GroupAllowed)
            {
                continue;
            }
            if (spec.AntiPattern is not null && spec.AntiPattern.IsMatch(cleaned))
            {
                continue;
            }
            var match = spec.Pattern.Match(cleaned);
            if (match.Success)
            {
                hits.Add(new DetectedCompanionEvent(spec, match.Value));
                if (hits.Count >= maxEvents)
                {
                    break;
                }
            }
        }
        return hits;
    }

    public static Dictionary<string, double> ScaledDeltas(
        CompanionEventSpec spec,
        bool isGroup,
        bool isOwner)
    {
        if (!isGroup && isOwner)
        {
            return new Dictionary<string, double>(spec.Deltas, StringComparer.Ordinal);
        }

        var scales = (isGroup && spec.GroupScales is not null) ? spec.GroupScales : GroupNoBondingScales;
        var result = new Dictionary<string, double>(spec.Deltas.Count, StringComparer.Ordinal);
        foreach (var (dim, delta) in spec.Deltas)
        {
            double factor = scales.TryGetValue(dim, out var f) ? f : 1.0;
            if (!isOwner && (dim == CompanionDimensions.Closeness || dim == CompanionDimensions.Lingering))
            {
                factor = 0.0;
            }
            double scaled = delta * factor;
            if (Math.Abs(scaled) > 1e-6)
            {
                result[dim] = scaled;
            }
        }
        return result;
    }
}
