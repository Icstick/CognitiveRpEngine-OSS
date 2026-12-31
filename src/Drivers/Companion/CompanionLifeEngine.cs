using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

public sealed record LifeStepEvaluation(
    CompanionLifeStateSnapshot Snapshot,
    bool IsSleeping,
    bool IsQuiet,
    bool MealTriggered,
    double TeaCaffeineMg,
    bool StateChanged);

public sealed record LifeManualOverrideRequest(
    string? PlaceId = null,
    bool WalkViaRoute = false,
    string? ActivityKind = null,
    string? ActivityText = null,
    string? BookId = null,
    int? BookChapter = null,
    string? BookStatus = null,
    int? DurationMinutes = 90,
    bool ClearOverride = false);

/// <summary>
/// Built-in original sample life catalog for default character "chihiro"
/// (14 places across a cozy town + 2 disconnected outskirts nodes, 13 bidirectional routes, 5 public-domain classical books).
/// Custom characters override this seamlessly via `.cepack`'s `life/catalog.json` partition.
/// </summary>
public static class BuiltInLifeCatalog
{
    public static CepackLifeCatalog CreateDefaultCatalog() => new(
        Places:
        [
            new("home", "住处", false, "城边一处安静的旧屋，窗子朝南，晴天日光会铺满书桌。"),
            new("bedroom", "卧室", false, "屋里整洁的卧房，床头搁着台灯和没织完的围巾。"),
            new("kitchen", "厨房", false, "小小灶间，烧水泡茶，偶尔照着菜谱煮热汤面。"),
            new("library", "书房", false, "靠墙摆满旧木书架，诗集、笔记与旧地图摞到窗台。"),
            new("park", "屋后小院", true, "种着几盆茉莉、薄荷与蓝雪花的小院，清晨带露水。"),
            new("street", "青石街", true, "顺着石阶往下是街角市集，往东通向河岸步道。"),
            new("market", "街角市集", true, "白日里摆满新鲜果蔬、点心铺和干花摊的小市集。"),
            new("teahouse", "花茶铺", false, "老街转角的茶肆，炉子上常年温着桂花乌龙与洋甘菊茶。"),
            new("bookstore", "旧书店", false, "木门推开会响铜铃的二手书店，空气里满是纸页味。"),
            new("riverside", "河岸步道", true, "沿河修的石板长堤，傍晚起风时水面碎成一片金光。"),
            new("studio", "手作工坊", false, "社区里的布艺与陶艺共用工坊，长桌上排满线团与剪刀。"),
            new("greenhouse", "植物园温室", false, "玻璃穹顶下的暖房，雨天听雨点敲在玻璃上格外静。"),
            new("snowfield", "远郊雪原", true, "冬日人迹罕至的远郊雪原，风声干净而空旷。"),
            new("flowerbank", "河湾花甸", true, "远郊溪水边开满野花的缓坡，适合一个人发呆。")
        ],
        Routes:
        [
            new("home:bedroom", "home", "bedroom", 1, "步行"),
            new("home:kitchen", "home", "kitchen", 1, "步行"),
            new("home:library", "home", "library", 1, "步行"),
            new("home:park", "home", "park", 2, "步行"),
            new("home:street", "home", "street", 4, "步行"),
            new("street:market", "street", "market", 6, "步行"),
            new("market:teahouse", "market", "teahouse", 4, "步行"),
            new("street:bookstore", "street", "bookstore", 8, "步行"),
            new("street:riverside", "street", "riverside", 12, "步行"),
            new("market:studio", "market", "studio", 15, "步行"),
            new("market:greenhouse", "market", "greenhouse", 25, "乘电车"),
            new("riverside:greenhouse", "riverside", "greenhouse", 18, "步行"),
            new("snowfield:flowerbank", "snowfield", "flowerbank", 90, "步行")
        ],
        Books:
        [
            new("book_zhuangzi", "庄子（内篇）", "庄周", 7, 7, 16686, 16686, "已读完"),
            new("book_soushenji", "搜神记", "干宝", 21, 21, 71520, 71520, "已读完"),
            new("book_shanhaijing", "山海经", "佚名", 18, 4, 12000, 31745, "在读"),
            new("book_shijing", "诗经", "佚名", 20, 5, 10200, 41334, "在读"),
            new("book_chuci", "楚辞", "屈原等", 16, 0, 0, 34009, "未读")
        ]);
}

/// <summary>
/// Zero-LLM native C# Companion Daily Life Engine:
/// - Advances current place + activity every 30 minutes deterministically along real routes (no teleportation);
/// - Tracks cross-day book reading progress across the character's reading list;
/// - Persists snapshots to SQLite via ICompanionLifeStateStore so restarts preserve location & reading;
/// - Renders <= 35-char zero-digit Tier-2 tail cues (Private ON by default, Group ONLY when asked with 1h cooldown).
/// </summary>
public sealed partial class CompanionLifeEngine
{
    public const int MaxTailCueChars = 35;
    public const double StepIntervalSeconds = 1800.0; // 30 minutes
    public const double DefaultGroupCooldownSeconds = 3600.0;

    [GeneratedRegex(@"(?:你在哪|在哪儿|在哪里|在干嘛|在干啥|在做什么|在做啥|在忙什么|在忙啥|去哪了|去哪儿了|去哪里了|睡了吗|睡着了吗|醒了吗|起床了吗|吃了吗|吃饭了吗|看什么书|在看书吗|最近在读|今日日程|今天安排)", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex WhereaboutsQuestionRegex();

    [GeneratedRegex(@"(?:晚安|先睡了|去睡了|去睡啦|睡啦|早点睡|睡觉去|我先歇了|晚安啦)", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex GoodnightRegex();

    private readonly ICepackAssetStore? _assetStore;
    private readonly ICompanionLifeStateStore? _stateStore;
    private readonly IClockProvider? _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, CompanionLifeStateSnapshot> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _lastGroupCueEmitTs = new(StringComparer.Ordinal);

    public bool Enabled { get; set; } = true;
    public bool PrivateInjectionEnabled { get; set; } = true;
    public bool GroupOnlyWhenAsked { get; set; } = true;
    public double GroupMentionCooldownSeconds { get; set; } = DefaultGroupCooldownSeconds;
    public int SleepStartHour { get; set; } = 23;
    public int SleepEndHour { get; set; } = 7;
    public TimeZoneInfo TimeZone { get; set; }

    public CompanionLifeEngine(
        ICepackAssetStore? assetStore = null,
        ICompanionLifeStateStore? stateStore = null,
        IClockProvider? clock = null,
        TimeZoneInfo? timeZone = null)
    {
        _assetStore = assetStore;
        _stateStore = stateStore;
        _clock = clock;
        TimeZone = timeZone ?? clock?.LocalTimeZone ?? CompanionHomeostasisEngine.ResolveDefaultTimeZone();
    }

    public static bool IsAskingWhereabouts(string? text) =>
        !string.IsNullOrWhiteSpace(text) && WhereaboutsQuestionRegex().IsMatch(text);

    public static bool IsGoodnightMessage(string? text) =>
        !string.IsNullOrWhiteSpace(text) && GoodnightRegex().IsMatch(text);

    public CepackLifeCatalog ResolveCatalog(string characterId)
    {
        CepackLifeCatalog? fromCepack = !string.IsNullOrWhiteSpace(characterId)
            ? _assetStore?.GetCatalog(characterId)?.LifeCatalog
            : null;
        if (fromCepack is not null && !fromCepack.Places.IsDefaultOrEmpty && !fromCepack.Routes.IsDefaultOrEmpty)
        {
            return fromCepack;
        }
        return BuiltInLifeCatalog.CreateDefaultCatalog();
    }

    public LifeStepEvaluation EvaluateAt(string characterId, double? now = null, bool persistIfChanged = false)
    {
        string cid = NormalizeCharId(characterId);
        double ts = ResolveNow(now);
        CepackLifeCatalog catalog = ResolveCatalog(cid);

        LifeStepEvaluation eval;
        lock (_sync)
        {
            eval = EvaluateLocked(cid, ts, catalog);
        }

        if (persistIfChanged && eval.StateChanged && _stateStore is not null)
        {
            _ = _stateStore.SaveLifeStateAsync(eval.Snapshot, CancellationToken.None);
        }
        return eval;
    }

    public async ValueTask<LifeStepEvaluation> EvaluateAndPersistAsync(string characterId, double? now = null, CancellationToken ct = default)
    {
        string cid = NormalizeCharId(characterId);
        double ts = ResolveNow(now);
        CepackLifeCatalog catalog = ResolveCatalog(cid);

        LifeStepEvaluation eval;
        lock (_sync)
        {
            eval = EvaluateLocked(cid, ts, catalog);
        }

        if (_stateStore is not null)
        {
            await _stateStore.SaveLifeStateAsync(eval.Snapshot, ct).ConfigureAwait(false);
        }
        return eval;
    }

    /// <summary>
    /// Unifies Owner's goodnight with the built-in circadian sleep window:
    /// transitions to bedroom ("夜里浅眠") until next SleepEndHour so life engine &amp; Borbély sleep never conflict.
    /// </summary>
    public async ValueTask<CompanionLifeStateSnapshot> OnOwnerGoodnightAsync(string characterId, double? now = null, CancellationToken ct = default)
    {
        string cid = NormalizeCharId(characterId);
        double ts = ResolveNow(now);
        CepackLifeCatalog catalog = ResolveCatalog(cid);
        DateTimeOffset local = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, TimeZone);

        double localHour = local.Hour + local.Minute / 60.0;
        if (localHour < 20.5 && localHour >= 5.0)
        {
            return EvaluateAt(cid, ts).Snapshot;
        }

        DateTime nextWakeDate = local.Hour >= 20 ? local.Date.AddDays(1) : local.Date;
        var wakeLocal = new DateTime(nextWakeDate.Year, nextWakeDate.Month, nextWakeDate.Day, SleepEndHour, 0, 0, DateTimeKind.Unspecified);
        double wakeTs = new DateTimeOffset(wakeLocal, TimeZone.GetUtcOffset(wakeLocal)).ToUnixTimeSeconds();

        CompanionLifeStateSnapshot updated;
        lock (_sync)
        {
            var cur = EvaluateLocked(cid, ts, catalog).Snapshot;
            string bedroomId = ResolvePlace(catalog, catalog.BedroomPlaceId)?.Id ?? cur.CurrentPlaceId;
            string bedroomName = ResolvePlace(catalog, bedroomId)?.Name ?? "卧室";

            LifeTransitState? transit = null;
            string placeId = bedroomId;
            string placeName = bedroomName;
            string activityText = "熄灯躺下，进入夜里浅眠";

            if (!string.Equals(cur.CurrentPlaceId, bedroomId, StringComparison.Ordinal))
            {
                var route = FindShortestPath(catalog, cur.CurrentPlaceId, bedroomId);
                if (route.TotalMinutes > 0 && !route.Path.IsDefaultOrEmpty)
                {
                    transit = new LifeTransitState(
                        cur.CurrentPlaceId, bedroomId, route.Path, route.PrimaryMode,
                        ts, ts + route.TotalMinutes * 60.0, route.TotalMinutes);
                    placeId = cur.CurrentPlaceId;
                    placeName = cur.CurrentPlaceName;
                    activityText = $"正回{bedroomName}准备歇息";
                }
            }

            updated = cur with
            {
                CurrentPlaceId = placeId,
                CurrentPlaceName = placeName,
                ActivityKind = "sleep",
                ActivityText = activityText,
                ActiveTransit = transit,
                ForcedSleepUntilWallTs = wakeTs,
                ManualOverrideUntilWallTs = null,
                LastEvaluatedWallTs = ts
            };
            _states[cid] = updated;
        }

        if (_stateStore is not null)
        {
            await _stateStore.SaveLifeStateAsync(updated, ct).ConfigureAwait(false);
        }
        return updated;
    }

    public async ValueTask<CompanionLifeStateSnapshot> ApplyManualOverrideAsync(
        string characterId,
        LifeManualOverrideRequest req,
        double? now = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(req);
        string cid = NormalizeCharId(characterId);
        double ts = ResolveNow(now);
        CepackLifeCatalog catalog = ResolveCatalog(cid);

        CompanionLifeStateSnapshot updated;
        lock (_sync)
        {
            var cur = EvaluateLocked(cid, ts, catalog).Snapshot;
            if (req.ClearOverride)
            {
                updated = cur with
                {
                    ManualOverrideUntilWallTs = null,
                    ForcedSleepUntilWallTs = null,
                    LastEvaluatedWallTs = ts
                };
                _states[cid] = updated;
                updated = EvaluateLocked(cid, ts, catalog).Snapshot;
            }
            else
            {
                string nextPlaceId = cur.CurrentPlaceId;
                string nextPlaceName = cur.CurrentPlaceName;
                LifeTransitState? nextTransit = cur.ActiveTransit;

                if (!string.IsNullOrWhiteSpace(req.PlaceId))
                {
                    LifePlaceSpec? targetPlace = ResolvePlace(catalog, req.PlaceId.Trim());
                    if (targetPlace is not null)
                    {
                        if (req.WalkViaRoute && !string.Equals(targetPlace.Id, cur.CurrentPlaceId, StringComparison.Ordinal))
                        {
                            var path = FindShortestPath(catalog, cur.CurrentPlaceId, targetPlace.Id);
                            if (path.TotalMinutes > 0 && !path.Path.IsDefaultOrEmpty)
                            {
                                nextTransit = new LifeTransitState(
                                    cur.CurrentPlaceId, targetPlace.Id, path.Path, path.PrimaryMode,
                                    ts, ts + path.TotalMinutes * 60.0, path.TotalMinutes);
                            }
                            else
                            {
                                nextPlaceId = targetPlace.Id;
                                nextPlaceName = targetPlace.Name;
                                nextTransit = null;
                            }
                        }
                        else
                        {
                            nextPlaceId = targetPlace.Id;
                            nextPlaceName = targetPlace.Name;
                            nextTransit = null;
                        }
                    }
                }

                ImmutableArray<LifeBookProgress> nextBooks = cur.Books;
                string? nextActiveBookId = cur.ActiveBookId;
                if (!string.IsNullOrWhiteSpace(req.BookId))
                {
                    string bid = req.BookId.Trim();
                    var bList = cur.Books.ToBuilder();
                    for (int i = 0; i < bList.Count; i++)
                    {
                        if (string.Equals(bList[i].BookId, bid, StringComparison.Ordinal))
                        {
                            int chap = req.BookChapter.HasValue
                                ? Math.Clamp(req.BookChapter.Value, 0, bList[i].ChapterCount)
                                : bList[i].CurrentChapter;
                            string status = !string.IsNullOrWhiteSpace(req.BookStatus)
                                ? req.BookStatus.Trim()
                                : (chap >= bList[i].ChapterCount ? "已读完" : (chap > 0 ? "在读" : "未读"));
                            bList[i] = bList[i] with { CurrentChapter = chap, Status = status, UpdatedWallTs = ts };
                            nextActiveBookId = bid;
                            break;
                        }
                    }
                    nextBooks = bList.ToImmutable();
                }

                string nextKind = string.IsNullOrWhiteSpace(req.ActivityKind) ? cur.ActivityKind : req.ActivityKind.Trim();
                string nextText = string.IsNullOrWhiteSpace(req.ActivityText) ? cur.ActivityText : req.ActivityText.Trim();
                int durationMin = Math.Clamp(req.DurationMinutes ?? 90, 15, 720);

                updated = cur with
                {
                    CurrentPlaceId = nextPlaceId,
                    CurrentPlaceName = nextPlaceName,
                    ActivityKind = nextKind,
                    ActivityText = nextText,
                    ActiveTransit = nextTransit,
                    ActiveBookId = nextActiveBookId,
                    Books = nextBooks,
                    ManualOverrideUntilWallTs = ts + durationMin * 60.0,
                    ForcedSleepUntilWallTs = nextKind == "sleep" ? ts + durationMin * 60.0 : null,
                    LastEvaluatedWallTs = ts
                };
                _states[cid] = updated;
            }
        }

        if (_stateStore is not null)
        {
            await _stateStore.SaveLifeStateAsync(updated, ct).ConfigureAwait(false);
        }
        return updated;
    }

    public string RenderTailCue(
        string characterId,
        ChannelScope scope,
        string? userText,
        double? now = null,
        string? groupCooldownKey = null,
        bool recordGroupEmission = false)
    {
        if (!Enabled)
        {
            return string.Empty;
        }

        double ts = ResolveNow(now);
        if (scope == ChannelScope.Private)
        {
            if (!PrivateInjectionEnabled)
            {
                return string.Empty;
            }
        }
        else
        {
            if (GroupOnlyWhenAsked && !IsAskingWhereabouts(userText))
            {
                return string.Empty;
            }

            string gKey = string.IsNullOrWhiteSpace(groupCooldownKey) ? "group_default" : groupCooldownKey;
            if (GroupMentionCooldownSeconds > 0.0 &&
                _lastGroupCueEmitTs.TryGetValue(gKey, out double lastEmit) &&
                (ts - lastEmit) < GroupMentionCooldownSeconds)
            {
                return string.Empty;
            }

            if (recordGroupEmission)
            {
                _lastGroupCueEmitTs[gKey] = ts;
            }
        }

        var eval = EvaluateAt(characterId, ts);
        string raw = BuildSensoryCueText(eval.Snapshot, ResolveCatalog(NormalizeCharId(characterId)));
        return ClampToSafeCue(raw);
    }

    public static (ImmutableArray<string> Path, int TotalMinutes, string PrimaryMode) FindShortestPath(
        CepackLifeCatalog catalog,
        string fromPlaceId,
        string toPlaceId)
    {
        if (string.Equals(fromPlaceId, toPlaceId, StringComparison.Ordinal))
        {
            return ([fromPlaceId], 0, "步行");
        }

        var adj = new Dictionary<string, List<(string Next, int Minutes, string Mode)>>(StringComparer.Ordinal);
        foreach (LifeRouteSpec r in catalog.Routes)
        {
            if (!adj.TryGetValue(r.Origin, out var la)) { la = []; adj[r.Origin] = la; }
            la.Add((r.Destination, Math.Max(1, r.Minutes), string.IsNullOrWhiteSpace(r.Mode) ? "步行" : r.Mode));
            if (!adj.TryGetValue(r.Destination, out var lb)) { lb = []; adj[r.Destination] = lb; }
            lb.Add((r.Origin, Math.Max(1, r.Minutes), string.IsNullOrWhiteSpace(r.Mode) ? "步行" : r.Mode));
        }

        var dist = new Dictionary<string, int>(StringComparer.Ordinal) { [fromPlaceId] = 0 };
        var prev = new Dictionary<string, (string Parent, string Mode)>(StringComparer.Ordinal);
        var pq = new PriorityQueue<string, int>();
        pq.Enqueue(fromPlaceId, 0);

        while (pq.Count > 0)
        {
            string u = pq.Dequeue();
            if (string.Equals(u, toPlaceId, StringComparison.Ordinal))
            {
                break;
            }
            if (!adj.TryGetValue(u, out var neighbors)) continue;
            int du = dist[u];
            foreach (var (v, w, mode) in neighbors)
            {
                int nd = du + w;
                if (!dist.TryGetValue(v, out int old) || nd < old)
                {
                    dist[v] = nd;
                    prev[v] = (u, mode);
                    pq.Enqueue(v, nd);
                }
            }
        }

        if (!dist.TryGetValue(toPlaceId, out int totalMin))
        {
            return (ImmutableArray<string>.Empty, 0, "步行");
        }

        var path = new List<string>();
        string cur = toPlaceId;
        string primaryMode = "步行";
        while (true)
        {
            path.Add(cur);
            if (string.Equals(cur, fromPlaceId, StringComparison.Ordinal)) break;
            if (!prev.TryGetValue(cur, out var p)) break;
            if (!string.Equals(p.Mode, "步行", StringComparison.Ordinal))
            {
                primaryMode = p.Mode;
            }
            cur = p.Parent;
        }
        path.Reverse();
        return ([.. path], totalMin, primaryMode);
    }

    private LifeStepEvaluation EvaluateLocked(string cid, double ts, CepackLifeCatalog catalog)
    {
        DateTimeOffset local = BorbelyPhysiologyModel.ToLocalDateTimeOffset(ts, TimeZone);
        string dateStr = local.ToString("yyyy-MM-dd");
        int halfHourSlot = local.Hour * 2 + (local.Minute >= 30 ? 1 : 0);

        if (!_states.TryGetValue(cid, out CompanionLifeStateSnapshot? cur))
        {
            cur = _stateStore?.GetLifeState(cid);
            if (cur is null)
            {
                var initBooks = BuildInitialBooks(catalog, ts);
                var initSchedule = BuildDailySchedule(dateStr, cid, catalog, initBooks);
                var slot = PickSlotForHalfHour(initSchedule, halfHourSlot);
                cur = new CompanionLifeStateSnapshot(
                    CharacterId: cid,
                    CurrentPlaceId: slot.PlaceId,
                    CurrentPlaceName: slot.PlaceName,
                    ActivityKind: slot.ActivityKind,
                    ActivityText: slot.ActivityText,
                    ActiveTransit: null,
                    ActiveBookId: slot.BookId,
                    Books: initBooks,
                    TodaySchedule: initSchedule,
                    ScheduleDate: dateStr,
                    LastEvaluatedWallTs: ts);
                _states[cid] = cur;
                return new LifeStepEvaluation(
                    cur,
                    IsSleeping: slot.ActivityKind == "sleep",
                    IsQuiet: slot.ActivityKind is "sleep" or "nap" or "read",
                    MealTriggered: slot.ActivityKind == "meal",
                    TeaCaffeineMg: slot.ActivityKind == "tea" ? 25.0 : 0.0,
                    StateChanged: true);
            }
            _states[cid] = cur;
        }

        bool changed = false;
        bool mealTriggered = false;
        double teaCaffeineMg = 0.0;

        if (cur.ActiveTransit is { } tr && ts >= tr.ArriveWallTs)
        {
            string destName = ResolvePlace(catalog, tr.DestinationPlaceId)?.Name ?? cur.CurrentPlaceName;
            cur = cur with
            {
                CurrentPlaceId = tr.DestinationPlaceId,
                CurrentPlaceName = destName,
                ActiveTransit = null,
                LastEvaluatedWallTs = ts
            };
            changed = true;
        }

        if (!string.Equals(cur.ScheduleDate, dateStr, StringComparison.Ordinal) || cur.TodaySchedule.IsDefaultOrEmpty)
        {
            var nextBooks = EnsureBooksPresent(cur.Books, catalog, ts);
            var nextSched = BuildDailySchedule(dateStr, cid, catalog, nextBooks);
            cur = cur with
            {
                Books = nextBooks,
                TodaySchedule = nextSched,
                ScheduleDate = dateStr
            };
            changed = true;
        }

        if (cur.ForcedSleepUntilWallTs is { } sleepUntil && ts < sleepUntil)
        {
            if (cur.ActiveTransit is null && cur.ActivityKind != "sleep")
            {
                cur = cur with { ActivityKind = "sleep", ActivityText = "夜里浅眠", LastEvaluatedWallTs = ts };
                changed = true;
            }
            _states[cid] = cur;
            return new LifeStepEvaluation(cur, IsSleeping: true, IsQuiet: true, MealTriggered: false, TeaCaffeineMg: 0.0, StateChanged: changed);
        }
        else if (cur.ForcedSleepUntilWallTs.HasValue && ts >= cur.ForcedSleepUntilWallTs.Value)
        {
            cur = cur with { ForcedSleepUntilWallTs = null };
            changed = true;
        }

        if (cur.ManualOverrideUntilWallTs is { } overrideUntil && ts < overrideUntil)
        {
            _states[cid] = cur;
            return new LifeStepEvaluation(
                cur,
                IsSleeping: cur.ActivityKind == "sleep",
                IsQuiet: cur.ActivityKind is "sleep" or "nap" or "read",
                MealTriggered: false,
                TeaCaffeineMg: 0.0,
                StateChanged: changed);
        }
        else if (cur.ManualOverrideUntilWallTs.HasValue && ts >= cur.ManualOverrideUntilWallTs.Value)
        {
            cur = cur with { ManualOverrideUntilWallTs = null };
            changed = true;
        }

        LifeScheduleSlot target = PickSlotForHalfHour(cur.TodaySchedule, halfHourSlot);
        bool slotMoved = !string.Equals(cur.ActivityText, target.ActivityText, StringComparison.Ordinal) ||
                         !string.Equals(cur.ActivityKind, target.ActivityKind, StringComparison.Ordinal) ||
                         (!string.Equals(cur.CurrentPlaceId, target.PlaceId, StringComparison.Ordinal) && cur.ActiveTransit is null);

        if (cur.ActivityKind == "read" &&
            !string.IsNullOrWhiteSpace(cur.ActiveBookId) &&
            (ts - cur.LastEvaluatedWallTs) >= 1500.0)
        {
            int completedReadBlocks = Math.Clamp((int)Math.Floor((ts - cur.LastEvaluatedWallTs) / StepIntervalSeconds), 1, 3);
            cur = AdvanceBookProgress(cur, cur.ActiveBookId, completedReadBlocks, ts);
            changed = true;
        }

        if (slotMoved && cur.ActiveTransit is null)
        {
            if (!string.Equals(cur.CurrentPlaceId, target.PlaceId, StringComparison.Ordinal))
            {
                var route = FindShortestPath(catalog, cur.CurrentPlaceId, target.PlaceId);
                if (route.TotalMinutes > 0 && !route.Path.IsDefaultOrEmpty)
                {
                    if (cur.LastEvaluatedWallTs > 0.0 && (ts - cur.LastEvaluatedWallTs) >= route.TotalMinutes * 60.0)
                    {
                        cur = cur with
                        {
                            CurrentPlaceId = target.PlaceId,
                            CurrentPlaceName = target.PlaceName,
                            ActivityKind = target.ActivityKind,
                            ActivityText = target.ActivityText,
                            ActiveBookId = target.BookId,
                            ActiveTransit = null,
                            LastEvaluatedWallTs = ts
                        };
                    }
                    else
                    {
                        var transit = new LifeTransitState(
                            OriginPlaceId: cur.CurrentPlaceId,
                            DestinationPlaceId: target.PlaceId,
                            RoutePlaceIds: route.Path,
                            Mode: route.PrimaryMode,
                            DepartedWallTs: ts,
                            ArriveWallTs: ts + route.TotalMinutes * 60.0,
                            TotalMinutes: route.TotalMinutes);
                        cur = cur with
                        {
                            ActivityKind = target.ActivityKind,
                            ActivityText = target.ActivityText,
                            ActiveBookId = target.BookId,
                            ActiveTransit = transit,
                            LastEvaluatedWallTs = ts
                        };
                    }
                    changed = true;
                }
                else
                {
                    cur = cur with
                    {
                        ActivityKind = target.ActivityKind,
                        ActivityText = target.ActivityText,
                        ActiveBookId = target.BookId,
                        LastEvaluatedWallTs = ts
                    };
                    changed = true;
                }
            }
            else
            {
                cur = cur with
                {
                    ActivityKind = target.ActivityKind,
                    ActivityText = target.ActivityText,
                    ActiveBookId = target.BookId,
                    LastEvaluatedWallTs = ts
                };
                changed = true;
            }
        }
        else if ((ts - cur.LastEvaluatedWallTs) >= StepIntervalSeconds)
        {
            cur = cur with { LastEvaluatedWallTs = ts };
            changed = true;
        }

        if (cur.ActiveTransit is null &&
            (target.ActivityKind is "meal" or "tea") &&
            (!string.Equals(cur.LastMealDate, dateStr, StringComparison.Ordinal) || cur.LastMealSlotIndex != halfHourSlot))
        {
            if (target.ActivityKind == "meal")
            {
                mealTriggered = true;
            }
            else if (target.ActivityKind == "tea")
            {
                mealTriggered = true;
                teaCaffeineMg = 25.0;
            }
            cur = cur with { LastMealDate = dateStr, LastMealSlotIndex = halfHourSlot };
            changed = true;
        }

        _states[cid] = cur;
        return new LifeStepEvaluation(
            Snapshot: cur,
            IsSleeping: cur.ActivityKind == "sleep" && cur.ActiveTransit is null,
            IsQuiet: cur.ActivityKind is "sleep" or "nap" or "read",
            MealTriggered: mealTriggered,
            TeaCaffeineMg: teaCaffeineMg,
            StateChanged: changed);
    }

    private static string BuildSensoryCueText(CompanionLifeStateSnapshot snap, CepackLifeCatalog catalog)
    {
        if (snap.ActiveTransit is { } tr)
        {
            string destName = ResolvePlace(catalog, tr.DestinationPlaceId)?.Name ?? snap.CurrentPlaceName;
            string verb = !string.Equals(tr.Mode, "步行", StringComparison.Ordinal) ? $"{tr.Mode}往" : "慢慢走去";
            return $"这会儿正离开{snap.CurrentPlaceName}，{verb}{destName}。";
        }

        if (snap.ActivityKind == "read" && !string.IsNullOrWhiteSpace(snap.ActiveBookId))
        {
            LifeBookProgress? book = snap.Books.FirstOrDefault(b => string.Equals(b.BookId, snap.ActiveBookId, StringComparison.Ordinal));
            if (book is not null)
            {
                string chapZh = book.CurrentChapter > 0 ? $"第{ToChineseNumeral(book.CurrentChapter)}篇" : "开头几页";
                return $"此刻在{snap.CurrentPlaceName}翻《{book.Title}》{chapZh}。";
            }
        }

        if (snap.ActivityKind == "sleep")
        {
            return $"夜色已深，这会儿在{snap.CurrentPlaceName}轻手轻脚浅眠。";
        }

        return $"此刻在{snap.CurrentPlaceName}，{snap.ActivityText}。";
    }

    private static string ClampToSafeCue(string raw)
    {
        string clean = CompanionContextRenderer.FormatRoutineAffordance(raw);
        if (clean.Length > MaxTailCueChars)
        {
            clean = clean[..(MaxTailCueChars - 1)].TrimEnd('，', '、', '；', '。') + "。";
        }
        return clean;
    }

    private static ImmutableArray<LifeScheduleSlot> BuildDailySchedule(
        string dateStr,
        string characterId,
        CepackLifeCatalog catalog,
        ImmutableArray<LifeBookProgress> books)
    {
        uint seed = HashSeed($"{dateStr}|{characterId}");
        string? readingBookId = PickActiveReadingBookId(books);
        string bookTitle = books.FirstOrDefault(b => b.BookId == readingBookId)?.Title ?? "诗经";

        string homeName = ResolvePlace(catalog, catalog.HomePlaceId)?.Name ?? "住处";
        string bedName = ResolvePlace(catalog, catalog.BedroomPlaceId)?.Name ?? "卧室";
        string kitName = ResolvePlace(catalog, catalog.KitchenPlaceId)?.Name ?? "厨房";
        string libName = ResolvePlace(catalog, catalog.LibraryPlaceId)?.Name ?? "书房";
        string parkId = ResolvePlace(catalog, "park")?.Id ?? catalog.HomePlaceId;
        string parkName = ResolvePlace(catalog, parkId)?.Name ?? "屋后小院";

        (string OutPlaceId, string OutKind, string OutText)[] outings =
        [
            ("market", "tea", "挑些新鲜果点、顺带泡壶安神花茶"),
            ("riverside", "walk", "沿河岸步道晒着日光慢慢散步"),
            ("teahouse", "tea", "在花茶铺温一壶桂花乌龙歇脚"),
            ("bookstore", "read", "去旧书店角落翻找旧诗集"),
            ("studio", "craft", "在手作工坊整理线团与针脚"),
            ("greenhouse", "walk", "去植物园温室听水雾声散心")
        ];
        var outing = outings[seed % (uint)outings.Length];
        LifePlaceSpec? outPlace = ResolvePlace(catalog, outing.OutPlaceId) ?? ResolvePlace(catalog, catalog.HomePlaceId);
        string outingPlaceId = outPlace?.Id ?? catalog.HomePlaceId;
        string outingPlaceName = outPlace?.Name ?? homeName;

        bool morningReadFirst = (seed & 1) == 0;
        bool afternoonNap = ((seed >> 1) & 1) == 0;

        return
        [
            new("00:00-07:00", catalog.BedroomPlaceId, bedName, "sleep", "夜里浅眠"),
            new("07:00-08:00", catalog.KitchenPlaceId, kitName, "meal", "晨起理好发丝，烧水备早饭"),
            new("08:00-09:30", parkId, parkName, "garden", "给小院里的盆栽修枝浇水"),
            morningReadFirst
                ? new("09:30-11:00", catalog.LibraryPlaceId, libName, "read", $"窗边静静翻看《{bookTitle}》", readingBookId)
                : new("09:30-11:00", catalog.HomePlaceId, homeName, "craft", "窗边一针针缝布艺小挂件"),
            morningReadFirst
                ? new("11:00-12:00", catalog.HomePlaceId, homeName, "craft", "顺着日光给手作收针线")
                : new("11:00-12:00", catalog.LibraryPlaceId, libName, "read", $"整理诗册、翻几页《{bookTitle}》", readingBookId),
            new("12:00-13:00", catalog.KitchenPlaceId, kitName, "meal", "灶间煮点热乎的午饭慢吃"),
            afternoonNap
                ? new("13:00-14:30", catalog.BedroomPlaceId, bedName, "nap", "午后窝着小憩片刻")
                : new("13:00-14:30", catalog.HomePlaceId, homeName, "craft", "整理桌角线团与旧笔记"),
            new("14:30-16:30", outingPlaceId, outingPlaceName, outing.OutKind, outing.OutText),
            new("16:30-17:30", catalog.HomePlaceId, homeName, "tea", "回到窗边沏壶温热花茶"),
            new("17:30-19:00", catalog.KitchenPlaceId, kitName, "meal", "灶间煮碗热汤面吃晚饭"),
            new("19:00-21:00", catalog.LibraryPlaceId, libName, "read", $"灯下续读《{bookTitle}》做点摘记", readingBookId),
            new("21:00-22:30", catalog.HomePlaceId, homeName, "craft", "灯下把白天的手作慢慢收尾"),
            new("22:30-23:00", catalog.BedroomPlaceId, bedName, "quiet", "睡前理好书桌准备歇息"),
            new("23:00-24:00", catalog.BedroomPlaceId, bedName, "sleep", "夜里浅眠")
        ];
    }

    private static LifeScheduleSlot PickSlotForHalfHour(ImmutableArray<LifeScheduleSlot> schedule, int halfHourSlot)
    {
        int minutes = Math.Clamp(halfHourSlot * 30, 0, 1439);
        foreach (LifeScheduleSlot slot in schedule)
        {
            if (TryParseRangeMinutes(slot.TimeRange, out int startM, out int endM) &&
                minutes >= startM && minutes < endM)
            {
                return slot;
            }
        }
        return schedule[^1];
    }

    private static bool TryParseRangeMinutes(string range, out int startMin, out int endMin)
    {
        startMin = 0;
        endMin = 1440;
        string[] parts = range.Split('-');
        if (parts.Length != 2) return false;
        return TryParseHm(parts[0], out startMin) && TryParseHm(parts[1], out endMin);
    }

    private static bool TryParseHm(string hm, out int minutes)
    {
        minutes = 0;
        string[] p = hm.Trim().Split(':');
        if (p.Length != 2) return false;
        if (!int.TryParse(p[0], out int h) || !int.TryParse(p[1], out int m)) return false;
        minutes = h * 60 + m;
        return true;
    }

    private static CompanionLifeStateSnapshot AdvanceBookProgress(
        CompanionLifeStateSnapshot cur,
        string bookId,
        int deltaChapters,
        double ts)
    {
        var list = cur.Books.ToBuilder();
        bool changed = false;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].BookId, bookId, StringComparison.Ordinal))
            {
                LifeBookProgress b = list[i];
                if (b.CurrentChapter < b.ChapterCount)
                {
                    int nextChap = Math.Min(b.ChapterCount, b.CurrentChapter + Math.Max(1, deltaChapters));
                    string status = nextChap >= b.ChapterCount ? "已读完" : "在读";
                    list[i] = b with { CurrentChapter = nextChap, Status = status, UpdatedWallTs = ts };
                    changed = true;
                }
                break;
            }
        }
        return changed ? cur with { Books = list.ToImmutable() } : cur;
    }

    private static ImmutableArray<LifeBookProgress> BuildInitialBooks(CepackLifeCatalog catalog, double ts) =>
        [.. catalog.Books.Select(b => new LifeBookProgress(
            b.Id, b.Title, b.Author, b.InitialChapter, Math.Max(1, b.ChapterCount), b.InitialStatus, ts))];

    private static ImmutableArray<LifeBookProgress> EnsureBooksPresent(
        ImmutableArray<LifeBookProgress> existing,
        CepackLifeCatalog catalog,
        double ts)
    {
        if (existing.IsDefaultOrEmpty)
        {
            return BuildInitialBooks(catalog, ts);
        }
        var map = existing.ToDictionary(b => b.BookId, StringComparer.Ordinal);
        var builder = existing.ToBuilder();
        foreach (LifeBookSpec spec in catalog.Books)
        {
            if (!map.ContainsKey(spec.Id))
            {
                builder.Add(new LifeBookProgress(spec.Id, spec.Title, spec.Author, spec.InitialChapter, Math.Max(1, spec.ChapterCount), spec.InitialStatus, ts));
            }
        }
        return builder.ToImmutable();
    }

    private static string? PickActiveReadingBookId(ImmutableArray<LifeBookProgress> books)
    {
        if (books.IsDefaultOrEmpty) return null;
        LifeBookProgress? reading = books.FirstOrDefault(b => b.Status == "在读" && b.CurrentChapter < b.ChapterCount);
        if (reading is not null) return reading.BookId;
        LifeBookProgress? unread = books.FirstOrDefault(b => b.Status == "未读" && b.CurrentChapter < b.ChapterCount);
        if (unread is not null) return unread.BookId;
        return books[0].BookId;
    }

    private static LifePlaceSpec? ResolvePlace(CepackLifeCatalog catalog, string placeId) =>
        catalog.Places.FirstOrDefault(p => string.Equals(p.Id, placeId, StringComparison.Ordinal))
        ?? catalog.Places.FirstOrDefault(p => string.Equals(p.Name, placeId, StringComparison.Ordinal));

    private static string NormalizeCharId(string? characterId) =>
        string.IsNullOrWhiteSpace(characterId) ? "chihiro" : characterId.Trim();

    private double ResolveNow(double? now) =>
        now ?? _clock?.CurrentWallUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static uint HashSeed(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return BitConverter.ToUInt32(hash, 0);
    }

    public static string ToChineseNumeral(int n)
    {
        if (n <= 0) return "一";
        string[] digits = ["零", "一", "二", "三", "四", "五", "六", "七", "八", "九"];
        if (n < 10) return digits[n];
        int tens = n / 10;
        int ones = n % 10;
        if (n < 20) return ones == 0 ? "十" : $"十{digits[ones]}";
        if (n < 100) return ones == 0 ? $"{digits[tens]}十" : $"{digits[tens]}十{digits[ones]}";
        return "多";
    }
}
