using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.SleepDirector;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CognitiveRp.Channels.OneBot;

public sealed record DailyReviewSummary(
    string ReviewDate,
    int SessionsReviewed,
    int TotalTurnsLinted,
    int TotalTaintedTurns,
    int TotalPendingProposals,
    string? ReportFilePath,
    int TotalTokensConsumed = 0,
    int NightlyTokenBudget = 30_000,
    int SessionsTimedOut = 0);

/// <summary>
/// NapCat OneBot v11 WebSocket client, inbound debounce coalescer, group burst/cooldown guard,
/// outbound-suppressed shadow canary runner, and 04:00 Asia/Shanghai daily Sleep/Air-Review scheduler.
/// </summary>
public sealed partial class OneBotGatewayService : BackgroundService
{
    [GeneratedRegex(@"(?:^|[\s，。！？,.!?])(?:谢谢|感谢|多谢|谢啦|谢了|辛苦了|太感谢|感激|阿里嘎多|thx|thanks|3q)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ThankingOtherRegex();

    [GeneratedRegex(@"(?:图|照片|截图|表情|看看|画|拍|发了啥|发的是|这是啥|什么东西|好看|可爱|萌|上面|刚才那张|这张|那张|里面|上面写|看清)", RegexOptions.Compiled)]
    private static partial Regex ImageReferenceRegex();

    [GeneratedRegex(@"^(?:\[引用:\s*[^\]]*\]\s*)+", RegexOptions.Compiled)]
    private static partial Regex NestedQuotePrefixRegex();

    [GeneratedRegex(@"^\[(?<spk>[^\]\r\n]+)\]\s*(?<body>.*)$", RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex GroupSpeakerTagRegex();

    private readonly OneBotOptions _options;
    private readonly IOneBotTurnExecutor _turnExecutor;
    private readonly MaiBotCommandRouter _commandRouter;
    private readonly SqliteSingleWriterActor _db;
    private readonly ICowRecordStore _cowStore;
    private readonly ITimelineReadStore _timelineStore;
    private readonly ICepackAssetStore _cepackStore;
    private readonly IClockProvider _clock;
    private readonly SleepOrchestrator _sleepOrchestrator;
    private readonly ILogger<OneBotGatewayService>? _logger;
    private readonly CompanionDriver? _companionDriver;
    private readonly IGroupAirPlanner? _groupPlanner;
    private readonly IModelGateway? _modelGateway;

    private readonly ConcurrentDictionary<string, Guid> _channelSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _speakerDirectory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Channel<Func<CancellationToken, Task>>> _channelQueues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _replyRingBuffer = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _replyRingOrder = new();
    private readonly ConcurrentDictionary<string, string[]> _messageImageUrls = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _messageImageOrder = new();
    private readonly ConcurrentDictionary<string, RecentChannelImage> _recentChannelImages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _botSentMessageIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _botSentMessageOrder = new();
    private readonly ConcurrentDictionary<string, (string ChannelKey, string Excerpt, double WallTs)> _pendingOutboundEchoes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingGetMsgEchoes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<double>> _groupReplyTimestamps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<GroupPlannerWindowItem>> _groupWindows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _groupUnreadCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _lastBotGroupReplyWallTs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _groupFollowUpRepliesUsed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _groupFollowUpChecksUsed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DebounceBucket> _debounceBuckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _lastPokeByUser = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<double>> _groupPokeWindowTimestamps = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);

    private ClientWebSocket? _activeSocket;
    private volatile bool _wsConnected;
    private double _lastWsFrameWallTs;
    private string? _loginNickname;
    private double _lastLoginInfoTs;
    private long _inboundProcessed;
    private long _outboundSent;
    private long _shadowSuppressed;
    private long _activeSilence;
    private string? _lastDailyReviewDate;

    public OneBotGatewayService(
        OneBotOptions options,
        IOneBotTurnExecutor turnExecutor,
        MaiBotCommandRouter commandRouter,
        SqliteSingleWriterActor db,
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        ICepackAssetStore cepackStore,
        IClockProvider clock,
        SleepOrchestrator? sleepOrchestrator = null,
        ILogger<OneBotGatewayService>? logger = null,
        CompanionDriver? companionDriver = null,
        IGroupAirPlanner? groupPlanner = null,
        IModelGateway? modelGateway = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _turnExecutor = turnExecutor ?? throw new ArgumentNullException(nameof(turnExecutor));
        _commandRouter = commandRouter ?? throw new ArgumentNullException(nameof(commandRouter));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _timelineStore = timelineStore ?? throw new ArgumentNullException(nameof(timelineStore));
        _cepackStore = cepackStore ?? throw new ArgumentNullException(nameof(cepackStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _sleepOrchestrator = sleepOrchestrator ?? new SleepOrchestrator();
        _logger = logger;
        _companionDriver = companionDriver;
        _groupPlanner = groupPlanner is NullGroupAirPlanner ? null : groupPlanner;
        _modelGateway = modelGateway;
    }

    public Func<OneBotOutboundAction, CancellationToken, Task>? CustomOutboundSender { get; set; }
    public Func<string, CancellationToken, Task<JsonElement?>>? CustomGetMsgFetcher { get; set; }

    public OneBotStatusSnapshot GetStatusSnapshot() =>
        new(
            Enabled: !string.IsNullOrWhiteSpace(_options.WsUrl),
            ShadowReadOnlyMode: _options.ShadowReadOnlyMode,
            WsConnected: _wsConnected,
            WsUrl: _options.WsUrl,
            BotQqId: _options.BotQqId,
            OwnerQqId: _options.OwnerQqId,
            LoginNickname: _loginNickname,
            LastLoginInfoTs: _lastLoginInfoTs,
            MappedChannelsCount: _channelSessions.Count,
            InboundProcessedCount: Interlocked.Read(ref _inboundProcessed),
            OutboundSentCount: Interlocked.Read(ref _outboundSent),
            ShadowSuppressedCount: Interlocked.Read(ref _shadowSuppressed),
            ActiveSilenceCount: Interlocked.Read(ref _activeSilence),
            LastDailyReviewDate: _lastDailyReviewDate,
            DailyReviewHour: _options.DailySleepReviewHour);

    public IReadOnlyDictionary<string, Guid> GetMappedChannelSessions() => _channelSessions;

    public async Task BindChannelSessionAsync(string channelKey, Guid sessionId, bool isGroup)
    {
        if (string.IsNullOrWhiteSpace(channelKey))
        {
            throw new ArgumentException("Channel key cannot be empty.", nameof(channelKey));
        }

        _channelSessions[channelKey.Trim()] = sessionId;
        await PersistChannelMapSafeAsync(channelKey.Trim(), sessionId, isGroup).ConfigureAwait(false);
    }

    public async Task LoadChannelMapFromDbAsync(CancellationToken ct = default)
    {
        await _db.EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var conn = _db.OpenReadOnlyConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT channel_key, session_id FROM onebot_session_map;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string key = reader.GetString(0);
                string sidRaw = reader.GetString(1);
                if (Guid.TryParse(sidRaw, out Guid sid))
                {
                    _channelSessions[key] = sid;
                }
            }
        }

        using (var scmd = conn.CreateCommand())
        {
            scmd.CommandText = "SELECT qq_id, group_id, display_name FROM onebot_speaker_directory ORDER BY updated_ts ASC;";
            using var reader = scmd.ExecuteReader();
            while (reader.Read())
            {
                string qq = reader.GetString(0);
                string grp = reader.GetString(1);
                string name = reader.GetString(2);
                if (!string.IsNullOrWhiteSpace(qq) && !string.IsNullOrWhiteSpace(name))
                {
                    if (!string.IsNullOrWhiteSpace(grp))
                    {
                        _speakerDirectory[$"{grp}:{qq}"] = name;
                    }
                    _speakerDirectory[$":{qq}"] = name;
                }
            }
        }

        // Recover last completed daily sleep review date so restarts after 04:00 do not re-run the same day
        using (var rcmd = conn.CreateCommand())
        {
            rcmd.CommandText = "SELECT detail_json FROM onebot_audit_log WHERE event_kind = 'daily_sleep_review' ORDER BY audit_id DESC LIMIT 1;";
            object? rawDetail = rcmd.ExecuteScalar();
            if (rawDetail is string detailJson && !string.IsNullOrWhiteSpace(detailJson))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(detailJson);
                    if (doc.RootElement.TryGetProperty("reviewDate", out var rdProp) && rdProp.ValueKind == JsonValueKind.String)
                    {
                        _lastDailyReviewDate = rdProp.GetString();
                    }
                }
                catch
                {
                    // Ignore malformed historical audit entry
                }
            }
        }

        HydrateGroupWindowsFromTimeline();
    }

    private void HydrateGroupWindowsFromTimeline()
    {
        string botLabel = _options.BotAliases.FirstOrDefault() ?? "千寻";
        foreach (var (channelKey, sid) in _channelSessions)
        {
            if (!channelKey.StartsWith("group:", StringComparison.Ordinal))
            {
                continue;
            }
            if (_groupWindows.TryGetValue(channelKey, out var existing) && existing.Count > 0)
            {
                continue;
            }

            try
            {
                BranchRefSnapshot? branch = _timelineStore.GetActiveBranch(sid);
                if (branch is null || branch.HeadNodeId == 0)
                {
                    continue;
                }

                var recentNodes = new List<TimelineNode>(48);
                uint? cursor = branch.HeadNodeId;
                while (cursor is { } nid && nid != 0 && recentNodes.Count < 48)
                {
                    TimelineNode? node = _timelineStore.GetNode(nid);
                    if (node is null || node.SessionId != sid) break;
                    if (node.TurnSeq > 0 && !string.Equals(node.SceneLabel, "state_calibration", StringComparison.Ordinal))
                    {
                        recentNodes.Add(node);
                    }
                    cursor = node.ParentId;
                }
                recentNodes.Reverse();

                double latestBotTs = 0.0;
                foreach (TimelineNode node in recentNodes)
                {
                    TurnEnvelope? env = _timelineStore.GetEnvelope(node.EnvelopeId);
                    if (env is null || env.Spans.IsDefaultOrEmpty) continue;

                    string rawText = string.Join(
                        "\n",
                        env.Spans
                            .Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction or ChannelKind.Whisper)
                            .Select(s => s.Text)).Trim();
                    if (string.IsNullOrWhiteSpace(rawText)) continue;

                    bool isUser = string.Equals(env.SpeakerId, "user", StringComparison.OrdinalIgnoreCase);
                    bool isSystem = string.Equals(env.SpeakerId, "system", StringComparison.OrdinalIgnoreCase);
                    if (isSystem) continue;

                    if (isUser)
                    {
                        string spk = "群友";
                        string body = rawText;
                        Match m = GroupSpeakerTagRegex().Match(rawText);
                        if (m.Success)
                        {
                            spk = m.Groups["spk"].Value.Replace("（主人）", string.Empty, StringComparison.Ordinal).Trim();
                            body = m.Groups["body"].Value.Trim();
                        }
                        if (string.IsNullOrWhiteSpace(body)) body = rawText;
                        AppendGroupWindowItem(channelKey, new GroupPlannerWindowItem(
                            MessageId: string.Empty,
                            Speaker: string.IsNullOrWhiteSpace(spk) ? "群友" : spk,
                            Body: body,
                            ReplyToMessageId: null,
                            ExplicitAtBot: false,
                            IsSelf: false,
                            WallTs: node.WallTs));
                    }
                    else
                    {
                        if (node.WallTs > latestBotTs) latestBotTs = node.WallTs;
                        AppendGroupWindowItem(channelKey, new GroupPlannerWindowItem(
                            MessageId: string.Empty,
                            Speaker: botLabel,
                            Body: rawText,
                            ReplyToMessageId: null,
                            ExplicitAtBot: false,
                            IsSelf: true,
                            WallTs: node.WallTs));
                    }
                }

                if (latestBotTs > 0.0)
                {
                    _lastBotGroupReplyWallTs.TryAdd(channelKey, latestBotTs);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to hydrate group window for {ChannelKey}.", channelKey);
            }
        }
    }

    public string? LookupSpeakerName(string? groupId, string qqId)
    {
        if (string.IsNullOrWhiteSpace(qqId)) return null;
        string q = qqId.Trim();
        if (!string.IsNullOrWhiteSpace(groupId) &&
            _speakerDirectory.TryGetValue($"{groupId.Trim()}:{q}", out string? grpName) &&
            !string.IsNullOrWhiteSpace(grpName))
        {
            return grpName;
        }
        return _speakerDirectory.TryGetValue($":{q}", out string? globalName) && !string.IsNullOrWhiteSpace(globalName)
            ? globalName
            : null;
    }

    public async Task<int> ImportSpeakersJsonAsync(string speakersJsonPath, CancellationToken ct = default)
    {
        string raw = await File.ReadAllTextAsync(speakersJsonPath, Encoding.UTF8, ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var entries = new List<(string QqId, string GroupId, string DisplayName, double Ts)>();
        void CollectMap(string propName)
        {
            if (!doc.RootElement.TryGetProperty(propName, out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            foreach (JsonProperty prop in mapEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                string qq = GetStringProp(prop.Value, "user_id").Trim();
                string name = GetStringProp(prop.Value, "name").Trim();
                string grp = GetStringProp(prop.Value, "group").Trim();
                double ts = prop.Value.TryGetProperty("ts", out var tsEl) && tsEl.TryGetDouble(out double tv)
                    ? tv
                    : _clock.CurrentWallUnixSeconds;
                if (!string.IsNullOrWhiteSpace(qq) && !string.IsNullOrWhiteSpace(name) && !string.Equals(qq, name, StringComparison.Ordinal))
                {
                    entries.Add((qq, grp, name, ts));
                }
            }
        }

        CollectMap("recent");
        CollectMap("latest");
        if (entries.Count == 0)
        {
            return 0;
        }

        entries.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        var dedup = new Dictionary<(string Qq, string Grp), (string Name, double Ts)>();
        foreach (var (qq, grp, name, ts) in entries)
        {
            dedup[(qq, grp)] = (name, ts);
            dedup[(qq, string.Empty)] = (name, ts);
            if (!string.IsNullOrWhiteSpace(grp))
            {
                _speakerDirectory[$"{grp}:{qq}"] = name;
            }
            _speakerDirectory[$":{qq}"] = name;
        }

        await _db.ExecuteWriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO onebot_speaker_directory (qq_id, group_id, display_name, updated_ts)
                VALUES (@qq, @grp, @name, @ts)
                ON CONFLICT(qq_id, group_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    updated_ts = excluded.updated_ts;
                """;
            var pQq = cmd.Parameters.Add("@qq", Microsoft.Data.Sqlite.SqliteType.Text);
            var pGrp = cmd.Parameters.Add("@grp", Microsoft.Data.Sqlite.SqliteType.Text);
            var pName = cmd.Parameters.Add("@name", Microsoft.Data.Sqlite.SqliteType.Text);
            var pTs = cmd.Parameters.Add("@ts", Microsoft.Data.Sqlite.SqliteType.Real);

            foreach (var ((qq, grp), (name, ts)) in dedup)
            {
                pQq.Value = qq;
                pGrp.Value = grp;
                pName.Value = name;
                pTs.Value = ts;
                cmd.ExecuteNonQuery();
            }
        }, ct).ConfigureAwait(false);

        return dedup.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await LoadChannelMapFromDbAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load onebot_session_map on startup.");
        }

        Task schedulerTask = RunDailySchedulerLoopAsync(stoppingToken);

        if (string.IsNullOrWhiteSpace(_options.WsUrl))
        {
            await schedulerTask.ConfigureAwait(false);
            return;
        }

        Task wsTask = RunWebSocketLoopAsync(stoppingToken);
        await Task.WhenAll(wsTask, schedulerTask).ConfigureAwait(false);
    }

    /// <summary>
    /// Buffers rapid multi-bubble inbound messages from the SAME speaker for up to EffectiveDebounceWindowMs (&lt;=5s),
    /// flushing immediately on speaker switch so two different group members are never merged into one turn.
    /// </summary>
    public Task EnqueueInboundWithDebounceAsync(JsonElement payload, CancellationToken ct = default)
    {
        int delayMs = _options.EffectiveDebounceWindowMs;
        if (delayMs <= 0)
        {
            return ProcessInboundEventAsync(payload, ct);
        }

        if (!TryExtractMessageEnvelope(payload, out ParsedInboundEnvelope? env) || env is null)
        {
            return Task.CompletedTask;
        }

        // Slash commands and poke notices bypass text-coalescing debounce so they never merge into typed chatter
        if (env.IsPokeNotice || _commandRouter.IsCommandText(env.Normalized.PlainText))
        {
            EnqueueChannelWork(env.ChannelKey, workCt => ProcessCoalescedBatchAsync([env], workCt));
            return Task.CompletedTask;
        }

        List<ParsedInboundEnvelope>? immediatePreviousBatch = null;
        DebounceBucket bucket = _debounceBuckets.GetOrAdd(env.ChannelKey, _ => new DebounceBucket());
        lock (bucket.Sync)
        {
            if (bucket.Events.Count > 0 &&
                !string.Equals(bucket.Events[^1].SenderQqId, env.SenderQqId, StringComparison.Ordinal))
            {
                // Different speaker arrived: flush previous speaker's batch immediately onto FIFO queue
                immediatePreviousBatch = [.. bucket.Events];
                bucket.Events.Clear();
            }

            bucket.Events.Add(env);
            CancellationTokenSource? prevCts = bucket.TimerCts;
            var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bucket.TimerCts = localCts;
            if (prevCts is not null)
            {
                try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            CancellationToken localToken = localCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, localToken).ConfigureAwait(false);
                    List<ParsedInboundEnvelope> batch;
                    lock (bucket.Sync)
                    {
                        if (bucket.Events.Count == 0) return;
                        batch = [.. bucket.Events];
                        bucket.Events.Clear();
                    }
                    EnqueueChannelWork(env.ChannelKey, workCt => ProcessCoalescedBatchAsync(batch, workCt));
                }
                catch (OperationCanceledException)
                {
                    // Superseded by newer message within debounce window
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "OneBot debounce flush failed for {Channel}.", env.ChannelKey);
                }
                finally
                {
                    localCts.Dispose();
                }
            }, CancellationToken.None);
        }

        if (immediatePreviousBatch is { Count: > 0 })
        {
            List<ParsedInboundEnvelope> prevSnapshot = immediatePreviousBatch;
            EnqueueChannelWork(env.ChannelKey, workCt => ProcessCoalescedBatchAsync(prevSnapshot, workCt));
        }

        return Task.CompletedTask;
    }

    private void EnqueueChannelWork(string channelKey, Func<CancellationToken, Task> work)
    {
        Channel<Func<CancellationToken, Task>> queue = _channelQueues.GetOrAdd(channelKey, key =>
        {
            var ch = Channel.CreateUnbounded<Func<CancellationToken, Task>>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _ = Task.Run(async () =>
            {
                await foreach (Func<CancellationToken, Task> job in ch.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    try
                    {
                        await job(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "OneBot FIFO channel worker error on {Channel}.", key);
                    }
                }
            }, CancellationToken.None);
            return ch;
        });

        queue.Writer.TryWrite(work);
    }

    public async Task<OneBotProcessingResult> ProcessInboundEventAsync(JsonElement payload, CancellationToken ct = default)
    {
        // Check OneBot action echo responses (get_login_info and outbound send_* message_id tracking)
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("echo", out var echoProp) &&
            echoProp.ValueKind == JsonValueKind.String)
        {
            string? echoVal = echoProp.GetString();
            if (string.Equals(echoVal, "cognitive_maibot_login_info", StringComparison.Ordinal))
            {
                HandleLoginInfoResponse(payload);
                return new OneBotProcessingResult(false, false, false, false, false, "login_info_echo", string.Empty, null, Array.Empty<string>());
            }
            if (!string.IsNullOrEmpty(echoVal) && echoVal.StartsWith("send_", StringComparison.Ordinal))
            {
                HandleOutboundSendEcho(echoVal, payload);
                return new OneBotProcessingResult(false, false, false, false, false, "send_echo", string.Empty, null, Array.Empty<string>());
            }
            if (!string.IsNullOrEmpty(echoVal) && echoVal.StartsWith("getmsg_", StringComparison.Ordinal))
            {
                HandleGetMsgEcho(echoVal, payload);
                return new OneBotProcessingResult(false, false, false, false, false, "getmsg_echo", string.Empty, null, Array.Empty<string>());
            }
        }

        if (!TryExtractMessageEnvelope(payload, out ParsedInboundEnvelope? env) || env is null)
        {
            return new OneBotProcessingResult(false, false, false, false, false, "ignored_event", string.Empty, null, Array.Empty<string>());
        }

        return await ProcessCoalescedBatchAsync([env], ct).ConfigureAwait(false);
    }

    public async Task<DailyReviewSummary> RunDailySleepReviewAsync(CancellationToken ct = default)
    {
        double now = _clock.CurrentWallUnixSeconds;
        TimeZoneInfo tz = CompanionHomeostasisEngine.ResolveDefaultTimeZone();
        string dateStr = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)now), tz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        int sessionsReviewed = 0;
        int totalLinted = 0;
        int totalTainted = 0;
        int totalProposals = 0;
        int totalTokensConsumed = 0;
        int sessionsTimedOut = 0;
        int nightlyBudget = Math.Clamp(_options.NightlySleepTokenBudget, 1_000, 100_000);
        int remainingTokens = nightlyBudget;
        int perSessionTimeoutSec = Math.Clamp(_options.PerSessionSleepTimeoutSeconds, 5, 300);
        var sessionSummaries = new List<object>();

        foreach (var (channelKey, sessionId) in _channelSessions.ToArray())
        {
            if (remainingTokens < 256)
            {
                break;
            }

            uint headNodeId = _turnExecutor.GetSessionHeadNodeId(sessionId);
            if (headNodeId == 0) continue;

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sessionCts.CancelAfter(TimeSpan.FromSeconds(perSessionTimeoutSec));
            CancellationToken sct = sessionCts.Token;

            // Flush any buffered Companion turns into episodic/fact memory before Sleep review
            try
            {
                await _turnExecutor.FlushPendingMemoriesAsync(sessionId, sct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Pending memory flush failed for {Channel} prior to sleep review.", channelKey);
            }

            int sessionTokenCap = Math.Min(6_000, Math.Max(256, remainingTokens));
            try
            {
                SleepRunResult res = await _turnExecutor.ExecuteUnderSessionLockAsync(
                    sessionId,
                    lockCt => _sleepOrchestrator.RunSleepCycleAsync(
                        _cowStore,
                        _timelineStore,
                        _cepackStore,
                        new SleepRunRequest(
                            SessionId: sessionId,
                            CharacterId: _options.DefaultCharacterId,
                            HeadNodeId: headNodeId,
                            SleepNodeId: headNodeId,
                            SleepWallTs: now),
                        new SleepRunOptions(
                            MaxTokensPerRun: sessionTokenCap,
                            PersistProposals: true,
                            RunDpoRedaction: false),
                        _db,
                        gateway: remainingTokens >= 512 ? _modelGateway : null,
                        ct: lockCt),
                    sct).ConfigureAwait(false);

                sessionsReviewed++;
                totalLinted += res.LintedTurns.Count;
                totalTainted += res.TaintedNodeIds.Count;
                totalProposals += res.PersistedProposals.Count;
                totalTokensConsumed += res.TokensConsumed;
                remainingTokens = Math.Max(0, remainingTokens - res.TokensConsumed);

                sessionSummaries.Add(new
                {
                    channelKey,
                    sessionId,
                    tokensConsumed = res.TokensConsumed,
                    budgetExhausted = res.BudgetExhausted,
                    linted = res.LintedTurns.Count,
                    tainted = res.TaintedNodeIds.Count,
                    nremUpdatedFacts = res.NremResult?.UpdatedFacts.Count ?? 0,
                    remDrafts = res.RemResult?.Drafts.Count ?? 0,
                    proposals = res.PersistedProposals.Select(p => new { p.LogicalKey, p.EntryKind, p.Content }).ToArray()
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sessionsTimedOut++;
                _logger?.LogWarning("Sleep review timed out after {TimeoutSec}s for {Channel}; skipping without blocking live chat.", perSessionTimeoutSec, channelKey);
                sessionSummaries.Add(new { channelKey, sessionId, timedOut = true });
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Sleep review failed for {Channel}; skipping.", channelKey);
                sessionSummaries.Add(new { channelKey, sessionId, error = ex.Message });
            }
        }

        string? reportPath = null;
        if (!string.IsNullOrWhiteSpace(_options.SleepReviewOutputDir))
        {
            Directory.CreateDirectory(_options.SleepReviewOutputDir);
            reportPath = Path.Combine(_options.SleepReviewOutputDir, $"daily_review_{dateStr}.json");
            string json = JsonSerializer.Serialize(new
            {
                reviewDate = dateStr,
                wallTs = now,
                nightlyTokenBudget = nightlyBudget,
                totalTokensConsumed,
                sessionsReviewed,
                sessionsTimedOut,
                totalLinted,
                totalTainted,
                totalProposals,
                sessions = sessionSummaries
            }, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(reportPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
        }

        _lastDailyReviewDate = dateStr;
        await WriteAuditLogSafeAsync("system", "daily_sleep_review", new
        {
            reviewDate = dateStr,
            nightlyTokenBudget = nightlyBudget,
            totalTokensConsumed,
            sessionsReviewed,
            sessionsTimedOut,
            totalLinted,
            totalTainted,
            totalProposals,
            reportPath
        }).ConfigureAwait(false);

        return new DailyReviewSummary(
            dateStr,
            sessionsReviewed,
            totalLinted,
            totalTainted,
            totalProposals,
            reportPath,
            totalTokensConsumed,
            nightlyBudget,
            sessionsTimedOut);
    }

    private async Task<OneBotProcessingResult> ProcessCoalescedBatchAsync(
        IReadOnlyList<ParsedInboundEnvelope> batch,
        CancellationToken ct)
    {
        ParsedInboundEnvelope last = batch[^1];
        Interlocked.Add(ref _inboundProcessed, batch.Count);

        // Enforce group whitelist if configured (capture volatile snapshot atomically)
        IReadOnlyList<string> allowedGroups = _options.AllowedGroupIds;
        if (last.IsGroup &&
            allowedGroups.Count > 0 &&
            !allowedGroups.Contains(last.TargetId, StringComparer.Ordinal))
        {
            return new OneBotProcessingResult(false, false, false, false, false, "group_not_allowed", last.ChannelKey, null, Array.Empty<string>());
        }

        // Enforce private-chat user whitelist when configured
        IReadOnlyList<string> allowedPrivateUsers = _options.AllowedPrivateUserIds;
        if (!last.IsGroup &&
            allowedPrivateUsers.Count > 0 &&
            !allowedPrivateUsers.Contains(last.SenderQqId, StringComparer.Ordinal))
        {
            return new OneBotProcessingResult(false, false, false, false, false, "private_user_not_allowed", last.ChannelKey, null, Array.Empty<string>());
        }

        // Ignore self-echo messages
        if (string.Equals(last.SenderQqId, _options.BotQqId, StringComparison.Ordinal))
        {
            return new OneBotProcessingResult(false, false, false, false, false, "self_message", last.ChannelKey, null, Array.Empty<string>());
        }

        // Ignore configured other-bot / ignored user QQs so bots never loop or trigger air-reading
        IReadOnlyList<string> ignoredUsers = _options.IgnoredUserIds;
        if (ignoredUsers.Count > 0 &&
            ignoredUsers.Contains(last.SenderQqId, StringComparer.Ordinal))
        {
            return new OneBotProcessingResult(false, false, false, false, false, "ignored_user", last.ChannelKey, null, Array.Empty<string>());
        }

        bool isIgnoredGroupBot = last.IsGroup && IsIgnoredGroupBot(last.TargetId, last.SenderQqId);
        double nowPreCheck = _clock.CurrentWallUnixSeconds;
        if (last.IsPokeNotice)
        {
            if (isIgnoredGroupBot)
            {
                return new OneBotProcessingResult(false, false, true, false, false, "ignored_group_bot_poke", last.ChannelKey, null, Array.Empty<string>());
            }

            if ((last.IsGroup && IsGroupBurstLimited(last.ChannelKey, nowPreCheck)) ||
                !TryConsumePokeRateLimit(last.ChannelKey, last.IsGroup, last.SenderQqId, nowPreCheck))
            {
                Interlocked.Increment(ref _activeSilence);
                await WriteAuditLogSafeAsync(last.ChannelKey, "poke_rate_limited", new
                {
                    isGroup = last.IsGroup,
                    sender = last.SenderQqId
                }).ConfigureAwait(false);
                return new OneBotProcessingResult(
                    Handled: true,
                    IsCommand: false,
                    ActiveSilence: true,
                    ShadowSuppressed: false,
                    BlockedByRateLimit: true,
                    BlockReason: "poke_rate_limited",
                    ChannelKey: last.ChannelKey,
                    SessionId: null,
                    OutboundBubbles: Array.Empty<string>());
            }

            await WriteAuditLogSafeAsync(last.ChannelKey, "inbound_poke", new
            {
                isGroup = last.IsGroup,
                sender = last.SenderQqId,
                groupId = last.IsGroup ? last.TargetId : null
            }).ConfigureAwait(false);
        }

        Guid? existingSessionId = _channelSessions.TryGetValue(last.ChannelKey, out Guid mapped) ? mapped : null;
        Guid sessionId = await _turnExecutor.EnsureSessionAsync(
            existingSessionId,
            _options.DefaultCharacterId,
            last.IsGroup,
            ct).ConfigureAwait(false);

        if (existingSessionId != sessionId)
        {
            _channelSessions[last.ChannelKey] = sessionId;
            await PersistChannelMapSafeAsync(last.ChannelKey, sessionId, last.IsGroup).ConfigureAwait(false);
        }

        double ingestWallTs = _clock.CurrentWallUnixSeconds;

        // Recover missing quoted-message text via bounded get_msg fallback (e.g. quotes predating restart)
        var effectiveTexts = new string[batch.Count];
        for (int i = 0; i < batch.Count; i++)
        {
            ParsedInboundEnvelope env = batch[i];
            string plain = env.Normalized.PlainText;
            string? qId = env.Normalized.ReplyToMessageId;
            if (!string.IsNullOrWhiteSpace(qId) &&
                !plain.Contains("[引用:", StringComparison.Ordinal) &&
                !_replyRingBuffer.ContainsKey(qId))
            {
                string? recovered = await TryRecoverMissingQuoteExcerptAsync(qId, last.IsGroup ? last.TargetId : null, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(recovered))
                {
                    plain = string.IsNullOrWhiteSpace(plain) ? $"[引用: {recovered}]" : $"[引用: {recovered}] {plain}";
                }
            }
            effectiveTexts[i] = plain;
        }

        // Remember inbound messages in reply ring buffer, image ring buffer, and per-group rolling planner window
        for (int i = 0; i < batch.Count; i++)
        {
            ParsedInboundEnvelope env = batch[i];
            string effPlain = effectiveTexts[i];
            string displaySpeaker = isIgnoredGroupBot ? $"{env.SenderName}[Bot]" : env.SenderName;
            if (!string.IsNullOrWhiteSpace(env.MessageId) && !string.IsNullOrWhiteSpace(effPlain))
            {
                string cleanForQuote = StripNestedQuotePrefix(effPlain);
                if (string.IsNullOrWhiteSpace(cleanForQuote)) cleanForQuote = effPlain.Trim();
                string excerpt = cleanForQuote.Length <= 180
                    ? cleanForQuote
                    : cleanForQuote[..180] + "…";
                RecordReplyRing(env.MessageId, $"{displaySpeaker}: {excerpt}");
            }

            if (env.Normalized.ImageUrls is { Count: > 0 } imgUrls)
            {
                string[] arr = imgUrls.Take(2).ToArray();
                if (!string.IsNullOrWhiteSpace(env.MessageId))
                {
                    RecordMessageImages(env.MessageId, arr);
                }
                _recentChannelImages[last.ChannelKey] = new RecentChannelImage(arr, env.SenderQqId, ingestWallTs);
            }

            if (last.IsGroup && !env.IsCommandLike)
            {
                AppendGroupWindowItem(last.ChannelKey, new GroupPlannerWindowItem(
                    MessageId: env.MessageId,
                    Speaker: displaySpeaker,
                    Body: effPlain,
                    ReplyToMessageId: env.Normalized.ReplyToMessageId,
                    ExplicitAtBot: !isIgnoredGroupBot && env.Normalized.ExplicitAtBot,
                    IsSelf: false,
                    WallTs: ingestWallTs));
                if (!isIgnoredGroupBot)
                {
                    _groupUnreadCounts.AddOrUpdate(last.ChannelKey, 1, (_, cur) => Math.Min(cur + 1, 64));
                }
            }
        }

        string combinedText = batch.Count == 1
            ? (last.IsGroup && !last.IsCommandLike ? $"{FormatGroupSpeakerTag(last, isIgnoredGroupBot)} {effectiveTexts[0]}" : effectiveTexts[0])
            : string.Join("\n", batch.Select((b, idx) => last.IsGroup ? $"{FormatGroupSpeakerTag(b, isIgnoredGroupBot)} {effectiveTexts[idx]}" : effectiveTexts[idx]));

        // 1. Check /soul and /ledger commands (Owner-only guarded)
        if (!isIgnoredGroupBot && !last.IsPokeNotice && batch.Count == 1 && _commandRouter.IsCommandText(last.Normalized.PlainText))
        {
            uint headNodeId = _turnExecutor.GetSessionHeadNodeId(sessionId);
            CommandRouteResult cmdRes = await _commandRouter.TryExecuteAsync(
                last.Normalized.PlainText,
                last.SenderQqId,
                sessionId,
                headNodeId,
                _options.DefaultCharacterId,
                ct).ConfigureAwait(false);

            if (cmdRes.IsCommand)
            {
                IReadOnlyList<string> cmdBubbles = string.IsNullOrWhiteSpace(cmdRes.ReplyText)
                    ? Array.Empty<string>()
                    : [cmdRes.ReplyText];
                bool shadow = _options.ShadowReadOnlyMode;
                if (shadow)
                {
                    Interlocked.Increment(ref _shadowSuppressed);
                    await WriteAuditLogSafeAsync(last.ChannelKey, "shadow_command_reply", new
                    {
                        sender = last.SenderQqId,
                        authorized = cmdRes.Authorized,
                        bubbles = cmdBubbles
                    }).ConfigureAwait(false);
                }
                else
                {
                    await DispatchBubblesAsync(last.TargetId, last.IsGroup, cmdBubbles, ct).ConfigureAwait(false);
                }

                return new OneBotProcessingResult(
                    Handled: true,
                    IsCommand: true,
                    ActiveSilence: false,
                    ShadowSuppressed: shadow,
                    BlockedByRateLimit: false,
                    BlockReason: cmdRes.Authorized ? null : (cmdRes.DeniedReason ?? "owner_only"),
                    ChannelKey: last.ChannelKey,
                    SessionId: sessionId,
                    OutboundBubbles: cmdBubbles);
            }
        }

        // 2. Group 2-Stage Air-Reading + Burst reply guard (burst checked ONLY when turn would otherwise trigger reply/planner)
        bool isOwner = string.Equals(last.SenderQqId, _options.OwnerQqId, StringComparison.Ordinal);
        bool anyExplicitAtBot = !isIgnoredGroupBot && batch.Any(b => b.Normalized.ExplicitAtBot);
        bool anyMentionsBot = !isIgnoredGroupBot && batch.Any(b => b.Normalized.MentionsBot);
        bool anyMentionsOther = !anyMentionsBot && batch.Any(b => b.Normalized.MentionsOther);
        bool anyQuotesOther = !anyExplicitAtBot && batch.Any(b => !string.IsNullOrWhiteSpace(b.Normalized.ReplyToMessageId));
        bool allMediaOnly = batch.All(b => b.Normalized.IsMediaOnly);
        double now = _clock.CurrentWallUnixSeconds;
        bool burstLimited = false;

        int unreadCount = last.IsGroup ? _groupUnreadCounts.GetValueOrDefault(last.ChannelKey, 0) : 0;
        bool forceSilence = isIgnoredGroupBot;
        string? forceSilenceReason = isIgnoredGroupBot ? "ignored_group_bot" : null;
        bool effectiveMentionsBot = last.IsGroup ? anyMentionsBot : true;
        bool airGatePreApproved = last.IsGroup && !forceSilence && (anyExplicitAtBot || last.IsPokeNotice);
        bool triggeredViaFollowUpWindow = false;
        string? replyTargetMsgId = last.IsGroup
            ? (batch.LastOrDefault(b => b.Normalized.ExplicitAtBot)?.MessageId ?? last.MessageId)
            : null;
        bool plannerSelectedEarlierTarget = false;
        string? plannerReplyTargetHint = null;

        async Task<bool> CheckAndRecordGroupBurstAsync()
        {
            if (!last.IsGroup || (isOwner && anyExplicitAtBot) || !IsGroupBurstLimited(last.ChannelKey, now))
            {
                return false;
            }
            burstLimited = true;
            forceSilence = true;
            forceSilenceReason = "group_burst_lock_60s";
            airGatePreApproved = false;
            await WriteAuditLogSafeAsync(last.ChannelKey, "group_burst_suppressed", new
            {
                windowSec = _options.GroupBurstWindowSeconds,
                maxReplies = _options.GroupBurstMaxReplies
            }).ConfigureAwait(false);
            return true;
        }

        if (last.IsGroup && !forceSilence && last.IsPokeNotice)
        {
            effectiveMentionsBot = true;
            airGatePreApproved = true;
            _groupUnreadCounts[last.ChannelKey] = 0;
        }
        else if (last.IsGroup && !forceSilence && _groupPlanner is not null && _options.EnableCloudPlanner)
        {
            if (anyExplicitAtBot)
            {
                // Hard direct call (@bot or native quote-reply to bot): check burst, then bypass Planner
                if (!await CheckAndRecordGroupBurstAsync().ConfigureAwait(false))
                {
                    effectiveMentionsBot = true;
                    airGatePreApproved = true;
                    _groupUnreadCounts[last.ChannelKey] = 0;
                }
            }
            else if (anyMentionsBot)
            {
                // Soft alias substring mention (e.g. game/work discussion): check burst before consulting Planner
                if (!await CheckAndRecordGroupBurstAsync().ConfigureAwait(false))
                {
                    var windowSnap = GetGroupWindowSnapshot(last.ChannelKey);
                    string[] approvedLessons = GetApprovedGroupAirLessons(sessionId, now);
                    GroupPlannerDecision? decision = await _groupPlanner.DecideAsync(windowSnap, approvedLessons, ct).ConfigureAwait(false);
                    _groupUnreadCounts[last.ChannelKey] = 0;
                    if (decision is not null)
                    {
                        if (!decision.ShouldReply)
                        {
                            forceSilence = true;
                            forceSilenceReason = decision.Reason;
                        }
                        else
                        {
                            effectiveMentionsBot = true;
                            airGatePreApproved = true;
                            if (!string.IsNullOrWhiteSpace(decision.TargetMessageId))
                            {
                                replyTargetMsgId = decision.TargetMessageId;
                                plannerSelectedEarlierTarget = !string.Equals(decision.TargetMessageId, last.MessageId, StringComparison.Ordinal);
                            }
                            if (!string.IsNullOrWhiteSpace(decision.TargetBody))
                            {
                                plannerReplyTargetHint = BuildReplyTargetHint(decision.TargetSpeaker, decision.TargetBody);
                            }
                        }
                    }
                }
            }
            else
            {
                // Unmentioned group chatter: Stage-1 0-LLM hard rule pre-filter FIRST -> burst check -> Stage-2 Planner
                double lastBotTs = _lastBotGroupReplyWallTs.GetValueOrDefault(last.ChannelKey, 0.0);
                double sinceBot = lastBotTs > 0.0 ? (now - lastBotTs) : double.PositiveInfinity;
                int followUpReplies = _groupFollowUpRepliesUsed.GetValueOrDefault(last.ChannelKey, 0);
                int followUpChecks = _groupFollowUpChecksUsed.GetValueOrDefault(last.ChannelKey, 0);
                bool inFollowUpWindow = _options.GroupFollowUpWindowSeconds > 0.0 &&
                                        lastBotTs > 0.0 &&
                                        followUpReplies < 1 &&
                                        followUpChecks < 2 &&
                                        sinceBot <= _options.GroupFollowUpWindowSeconds;
                bool inCooldown = !inFollowUpWindow && sinceBot < _options.GroupUnmentionedCooldownSeconds;
                bool isThankingOther = IsThankingOtherMessage(last.Normalized.PlainText);
                int minUnread = Math.Max(1, _options.GroupUnmentionedMinUnread);

                string? stage1Block = null;
                if (inCooldown) stage1Block = "unmentioned_cooldown";
                else if (allMediaOnly) stage1Block = "stage1_media_only";
                else if (anyMentionsOther) stage1Block = "stage1_mention_other";
                else if (anyQuotesOther) stage1Block = "stage1_reply_to_other";
                else if (isThankingOther) stage1Block = "stage1_thanking_other";
                else if (!inFollowUpWindow && unreadCount < minUnread) stage1Block = "stage1_air_gate";

                if (stage1Block is not null)
                {
                    forceSilence = true;
                    forceSilenceReason = stage1Block;
                }
                else if (!await CheckAndRecordGroupBurstAsync().ConfigureAwait(false))
                {
                    if (inFollowUpWindow)
                    {
                        _groupFollowUpChecksUsed.AddOrUpdate(last.ChannelKey, 1, (_, c) => c + 1);
                        triggeredViaFollowUpWindow = true;
                    }
                    var windowSnap = GetGroupWindowSnapshot(last.ChannelKey);
                    string[] approvedLessons = GetApprovedGroupAirLessons(sessionId, now);
                    _groupUnreadCounts[last.ChannelKey] = 0;
                    GroupPlannerDecision? decision = await _groupPlanner.DecideAsync(windowSnap, approvedLessons, ct).ConfigureAwait(false);
                    if (decision is { ShouldReply: true })
                    {
                        effectiveMentionsBot = true;
                        airGatePreApproved = true;
                        if (!string.IsNullOrWhiteSpace(decision.TargetMessageId))
                        {
                            replyTargetMsgId = decision.TargetMessageId;
                            plannerSelectedEarlierTarget = !string.Equals(decision.TargetMessageId, last.MessageId, StringComparison.Ordinal);
                        }
                        if (!string.IsNullOrWhiteSpace(decision.TargetBody))
                        {
                            plannerReplyTargetHint = BuildReplyTargetHint(decision.TargetSpeaker, decision.TargetBody);
                        }
                    }
                    else
                    {
                        forceSilence = true;
                        forceSilenceReason = decision?.Reason ?? "planner_wait";
                    }
                }
            }
        }
        else if (last.IsGroup && !forceSilence)
        {
            await CheckAndRecordGroupBurstAsync().ConfigureAwait(false);
        }

        // 3. Execute cognitive turn (clean user text — NEVER concatenate [回应目标] into stored DAG history!)
        string textForTurn = combinedText;

        string[]? outboundImageUrls = null;
        if (!forceSilence && _options.EnableVision)
        {
            outboundImageUrls = await ResolveOutboundImageUrlsAsync(batch, last.ChannelKey, replyTargetMsgId, now, ct).ConfigureAwait(false);
        }

        OneBotTurnReply reply = await _turnExecutor.ExecuteTurnAsync(
            new OneBotTurnRequest(
                SessionId: sessionId,
                PrimaryText: textForTurn,
                Scope: last.IsGroup ? ChannelScope.SocialGroup : ChannelScope.Private,
                IsOwner: isOwner,
                ExternalSpeakerId: last.SenderQqId,
                BotAliases: _options.BotAliases,
                PendingGroupMessages: last.IsGroup ? Math.Max(0, unreadCount > 0 ? unreadCount - 1 : batch.Count - 1) : 0,
                IsMediaOnly: allMediaOnly,
                StripOutboundBrackets: _options.StripOutboundBrackets,
                MaxTokens: Math.Clamp(_options.DefaultMaxTokens, 64, 2048),
                Temperature: Math.Clamp(_options.DefaultTemperature, 0f, 1.5f),
                ForceActiveSilence: forceSilence,
                ForceSilenceReason: forceSilenceReason,
                ExplicitMentionsBot: last.IsGroup ? effectiveMentionsBot : true,
                ExplicitMentionsOther: last.IsGroup && !effectiveMentionsBot ? (anyMentionsOther || anyQuotesOther) : false,
                ImageUrls: outboundImageUrls,
                ReplyTargetHint: plannerReplyTargetHint,
                AirGatePreApproved: airGatePreApproved),
            ct).ConfigureAwait(false);

        if (reply.ActiveSilence || string.IsNullOrWhiteSpace(reply.SharedText))
        {
            Interlocked.Increment(ref _activeSilence);
            return new OneBotProcessingResult(
                Handled: true,
                IsCommand: false,
                ActiveSilence: true,
                ShadowSuppressed: false,
                BlockedByRateLimit: burstLimited,
                BlockReason: burstLimited ? "group_burst_lock_60s" : reply.FinishReason,
                ChannelKey: last.ChannelKey,
                SessionId: sessionId,
                OutboundBubbles: Array.Empty<string>(),
                PromptTokens: reply.PromptTokens,
                CachedPromptTokens: reply.CachedPromptTokens,
                CompletionTokens: reply.CompletionTokens);
        }

        IReadOnlyList<string> bubbles = CqMessageNormalizer.FormatOutboundBubbles(
            reply.SharedText,
            maxBubbles: _options.MaxOutboundBubbles,
            stripStageBrackets: _options.StripOutboundBrackets);

        if (bubbles.Count == 0)
        {
            Interlocked.Increment(ref _activeSilence);
            return new OneBotProcessingResult(
                Handled: true,
                IsCommand: false,
                ActiveSilence: true,
                ShadowSuppressed: false,
                BlockedByRateLimit: false,
                BlockReason: "empty_after_strip",
                ChannelKey: last.ChannelKey,
                SessionId: sessionId,
                OutboundBubbles: Array.Empty<string>(),
                PromptTokens: reply.PromptTokens,
                CachedPromptTokens: reply.CachedPromptTokens,
                CompletionTokens: reply.CompletionTokens);
        }

        if (_options.ShadowReadOnlyMode)
        {
            Interlocked.Increment(ref _shadowSuppressed);
            await WriteAuditLogSafeAsync(last.ChannelKey, "shadow_reply", new
            {
                sessionId,
                sender = last.SenderQqId,
                isGroup = last.IsGroup,
                bubbles,
                promptTokens = reply.PromptTokens,
                cachedPromptTokens = reply.CachedPromptTokens,
                completionTokens = reply.CompletionTokens
            }).ConfigureAwait(false);

            return new OneBotProcessingResult(
                Handled: true,
                IsCommand: false,
                ActiveSilence: false,
                ShadowSuppressed: true,
                BlockedByRateLimit: false,
                BlockReason: "shadow_read_only",
                ChannelKey: last.ChannelKey,
                SessionId: sessionId,
                OutboundBubbles: bubbles,
                PromptTokens: reply.PromptTokens,
                CachedPromptTokens: reply.CachedPromptTokens,
                CompletionTokens: reply.CompletionTokens);
        }

        string? outboundReplyId = null;
        if (last.IsGroup && !string.IsNullOrWhiteSpace(replyTargetMsgId))
        {
            string? latestWinId = GetLatestGroupWindowMessageId(last.ChannelKey);
            bool interveningArrived = !string.IsNullOrWhiteSpace(latestWinId) &&
                                      !string.Equals(latestWinId, replyTargetMsgId, StringComparison.Ordinal);
            if (plannerSelectedEarlierTarget || interveningArrived)
            {
                outboundReplyId = replyTargetMsgId;
            }
        }

        await DispatchBubblesAsync(last.TargetId, last.IsGroup, bubbles, ct, outboundReplyId).ConfigureAwait(false);
        if (last.IsGroup)
        {
            double sentTs = _clock.CurrentWallUnixSeconds;
            RecordGroupReply(last.ChannelKey, sentTs);
            _lastBotGroupReplyWallTs[last.ChannelKey] = sentTs;
            _groupUnreadCounts[last.ChannelKey] = 0;
            if (triggeredViaFollowUpWindow)
            {
                _groupFollowUpRepliesUsed[last.ChannelKey] = 1;
                _groupFollowUpChecksUsed[last.ChannelKey] = 2;
            }
            else
            {
                _groupFollowUpRepliesUsed[last.ChannelKey] = 0;
                _groupFollowUpChecksUsed[last.ChannelKey] = 0;
            }
            AppendGroupWindowItem(last.ChannelKey, new GroupPlannerWindowItem(
                MessageId: string.Empty,
                Speaker: _options.BotAliases.FirstOrDefault() ?? "千寻",
                Body: string.Join("\n", bubbles),
                ReplyToMessageId: outboundReplyId,
                ExplicitAtBot: false,
                IsSelf: true,
                WallTs: sentTs));
        }

        return new OneBotProcessingResult(
            Handled: true,
            IsCommand: false,
            ActiveSilence: false,
            ShadowSuppressed: false,
            BlockedByRateLimit: false,
            BlockReason: null,
            ChannelKey: last.ChannelKey,
            SessionId: sessionId,
            OutboundBubbles: bubbles,
            PromptTokens: reply.PromptTokens,
            CachedPromptTokens: reply.CachedPromptTokens,
            CompletionTokens: reply.CompletionTokens);
    }

    /// <summary>
    /// Evaluates the 7-gate CompanionProactiveScheduler on the Owner's private channel
    /// and dispatches a soft proactive outreach message when triggered.
    /// </summary>
    public async Task<OneBotProcessingResult?> TryRunProactiveTickAsync(CancellationToken ct = default)
    {
        if (_companionDriver is null || _options.ShadowReadOnlyMode)
        {
            return null;
        }
        if (!_wsConnected && CustomOutboundSender is null)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(_options.OwnerQqId))
        {
            return null;
        }

        string ownerQq = _options.OwnerQqId.Trim();
        string channelKey = $"private:{ownerQq}";
        if (!_channelSessions.TryGetValue(channelKey, out Guid sessionId))
        {
            return null;
        }

        uint headNodeId = _turnExecutor.GetSessionHeadNodeId(sessionId);
        if (headNodeId == 0)
        {
            return null;
        }

        double now = _clock.CurrentWallUnixSeconds;
        CompanionHomeostasisEngine engine = _companionDriver.GetOrCreateSessionEngine(sessionId, _options.DefaultCharacterId);
        ProactiveEvaluationResult eval = await _companionDriver.ProactiveScheduler.EvaluateHeartbeatAsync(
            sessionKey: sessionId.ToString("N"),
            headNodeId: headNodeId,
            characterId: _options.DefaultCharacterId,
            channelScope: ChannelScope.Private,
            engine: engine.CloneForReadOnlyProjection(),
            now: now,
            dispatchImmediately: true,
            ct: ct).ConfigureAwait(false);

        if (!eval.ShouldTrigger || string.IsNullOrWhiteSpace(eval.Tier2Cue))
        {
            return null;
        }

        OneBotTurnReply reply = await _turnExecutor.ExecuteProactiveTurnAsync(
            sessionId,
            eval.Tier2Cue,
            eval.SourceLogicalKey,
            eval.EntryKind,
            _options.StripOutboundBrackets,
            ct).ConfigureAwait(false);

        if (reply.ActiveSilence || string.IsNullOrWhiteSpace(reply.SharedText))
        {
            Interlocked.Increment(ref _activeSilence);
            return new OneBotProcessingResult(
                Handled: true,
                IsCommand: false,
                ActiveSilence: true,
                ShadowSuppressed: false,
                BlockedByRateLimit: false,
                BlockReason: reply.FinishReason,
                ChannelKey: channelKey,
                SessionId: sessionId,
                OutboundBubbles: Array.Empty<string>(),
                PromptTokens: reply.PromptTokens,
                CachedPromptTokens: reply.CachedPromptTokens,
                CompletionTokens: reply.CompletionTokens);
        }

        IReadOnlyList<string> bubbles = CqMessageNormalizer.FormatOutboundBubbles(
            reply.SharedText,
            maxBubbles: _options.MaxOutboundBubbles,
            stripStageBrackets: _options.StripOutboundBrackets);

        if (bubbles.Count == 0)
        {
            return null;
        }

        await DispatchBubblesAsync(ownerQq, isGroup: false, bubbles, ct).ConfigureAwait(false);
        await WriteAuditLogSafeAsync(channelKey, "proactive_outreach", new
        {
            sessionId,
            reason = eval.Reason,
            entryKind = eval.EntryKind,
            sourceLogicalKey = eval.SourceLogicalKey,
            utilityScore = Math.Round(eval.UtilityScore, 3),
            bubbles
        }).ConfigureAwait(false);

        return new OneBotProcessingResult(
            Handled: true,
            IsCommand: false,
            ActiveSilence: false,
            ShadowSuppressed: false,
            BlockedByRateLimit: false,
            BlockReason: null,
            ChannelKey: channelKey,
            SessionId: sessionId,
            OutboundBubbles: bubbles,
            PromptTokens: reply.PromptTokens,
            CachedPromptTokens: reply.CachedPromptTokens,
            CompletionTokens: reply.CompletionTokens);
    }

    private async Task DispatchBubblesAsync(
        string targetId,
        bool isGroup,
        IReadOnlyList<string> bubbles,
        CancellationToken ct,
        string? replyToMessageId = null)
    {
        string actionName = isGroup ? "send_group_msg" : "send_private_msg";
        string channelKey = isGroup ? $"group:{targetId}" : $"private:{targetId}";
        for (int i = 0; i < bubbles.Count; i++)
        {
            string bubble = bubbles[i];
            string? bubbleReplyId = (i == 0 && !string.IsNullOrWhiteSpace(replyToMessageId)) ? replyToMessageId : null;
            var action = new OneBotOutboundAction(actionName, targetId, isGroup, bubble, bubbleReplyId);
            if (CustomOutboundSender is not null)
            {
                await CustomOutboundSender(action, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _outboundSent);
                continue;
            }

            if (_activeSocket is { State: WebSocketState.Open } ws)
            {
                string echoId = $"send_{Guid.NewGuid():N}";
                string excerpt = bubble.Length <= 180 ? bubble : bubble[..180] + "…";
                TrackPendingOutboundEcho(echoId, channelKey, excerpt);

                // Always send structured message segments. Raw strings are parsed as CQ codes by
                // OneBot implementations, which would let untrusted model/ledger text inject
                // mentions, media, or other protocol actions.
                var textSegment = new { type = "text", data = new { text = bubble } };
                object messageBody = bubbleReplyId is not null
                    ? new object[]
                      {
                          new { type = "reply", data = new { id = bubbleReplyId } },
                          textSegment
                      }
                    : new object[] { textSegment };

                object payload = isGroup
                    ? new
                    {
                        action = "send_group_msg",
                        @params = new { group_id = ParseNumericOrString(targetId), message = messageBody },
                        echo = echoId
                    }
                    : new
                    {
                        action = "send_private_msg",
                        @params = new { user_id = ParseNumericOrString(targetId), message = messageBody },
                        echo = echoId
                    };
                await SendWsJsonAsync(ws, payload, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _outboundSent);
            }
        }
    }

    private async Task RunWebSocketLoopAsync(CancellationToken stoppingToken)
    {
        int backoffMs = 1500;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            if (!string.IsNullOrWhiteSpace(_options.AccessToken))
            {
                ws.Options.SetRequestHeader("Authorization", $"Bearer {_options.AccessToken.Trim()}");
            }

            try
            {
                await ws.ConnectAsync(new Uri(_options.WsUrl!), stoppingToken).ConfigureAwait(false);
                _activeSocket = ws;
                _wsConnected = true;
                backoffMs = 1500;

                // Probe get_login_info for health observability
                await SendWsJsonAsync(ws, new
                {
                    action = "get_login_info",
                    @params = new { },
                    echo = "cognitive_maibot_login_info"
                }, stoppingToken).ConfigureAwait(false);

                await ReceiveLoopAsync(ws, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "NapCat OneBot WS disconnected; reconnecting in {BackoffMs}ms.", backoffMs);
            }
            finally
            {
                _wsConnected = false;
                if (ReferenceEquals(_activeSocket, ws))
                {
                    _activeSocket = null;
                }
            }

            try
            {
                await Task.Delay(backoffMs, stoppingToken).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 30_000);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        _lastWsFrameWallTs = _clock.CurrentWallUnixSeconds;

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            watchdogCts.CancelAfter(TimeSpan.FromSeconds(95));
            try
            {
                do
                {
                    result = await ws.ReceiveAsync(buffer, watchdogCts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort close handshake
                        }
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("NapCat OneBot WebSocket receive watchdog timed out (>95s without frame or heartbeat).");
            }

            _lastWsFrameWallTs = _clock.CurrentWallUnixSeconds;
            if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
            {
                continue;
            }

            string jsonText = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(jsonText);
                JsonElement root = doc.RootElement.Clone();
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("echo", out var echoProp) &&
                    echoProp.ValueKind == JsonValueKind.String)
                {
                    string? echoVal = echoProp.GetString();
                    if (string.Equals(echoVal, "cognitive_maibot_login_info", StringComparison.Ordinal))
                    {
                        HandleLoginInfoResponse(root);
                        continue;
                    }
                    if (!string.IsNullOrEmpty(echoVal) && echoVal.StartsWith("send_", StringComparison.Ordinal))
                    {
                        HandleOutboundSendEcho(echoVal, root);
                        continue;
                    }
                    if (!string.IsNullOrEmpty(echoVal) && echoVal.StartsWith("getmsg_", StringComparison.Ordinal))
                    {
                        HandleGetMsgEcho(echoVal, root);
                        continue;
                    }
                }
                await EnqueueInboundWithDebounceAsync(root, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to parse OneBot inbound WebSocket frame.");
            }
        }
    }

    private async Task RunDailySchedulerLoopAsync(CancellationToken stoppingToken)
    {
        TimeZoneInfo tz = CompanionHomeostasisEngine.ResolveDefaultTimeZone();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                double now = _clock.CurrentWallUnixSeconds;
                DateTimeOffset local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)now), tz);
                string today = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (local.Hour >= _options.DailySleepReviewHour &&
                    !string.Equals(_lastDailyReviewDate, today, StringComparison.Ordinal) &&
                    !_channelSessions.IsEmpty)
                {
                    await RunDailySleepReviewAsync(stoppingToken).ConfigureAwait(false);
                }

                // 60s 0-LLM private proactive heartbeat check for Owner channel
                await TryRunProactiveTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Daily Sleep/Air-Review & proactive scheduler tick error.");
            }
        }
    }

    private async Task SendWsJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await _wsSendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _wsSendLock.Release();
        }
    }

    private void HandleLoginInfoResponse(JsonElement payload)
    {
        if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("nickname", out var nick) && nick.ValueKind == JsonValueKind.String)
            {
                _loginNickname = nick.GetString();
            }
            _lastLoginInfoTs = _clock.CurrentWallUnixSeconds;
        }
    }

    private void TrackPendingOutboundEcho(string echoId, string channelKey, string excerpt)
    {
        double now = _clock.CurrentWallUnixSeconds;
        _pendingOutboundEchoes[echoId] = (channelKey, excerpt, now);
        if (_pendingOutboundEchoes.Count > 128)
        {
            double staleCutoff = now - 300.0;
            foreach (var kv in _pendingOutboundEchoes)
            {
                if (kv.Value.WallTs < staleCutoff)
                {
                    _pendingOutboundEchoes.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    private void HandleOutboundSendEcho(string echoId, JsonElement payload)
    {
        _pendingOutboundEchoes.TryRemove(echoId, out var meta);
        if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string msgId = GetStringProp(data, "message_id").Trim();
        if (string.IsNullOrEmpty(msgId))
        {
            return;
        }

        RecordBotSentMessageId(msgId);
        string botLabel = _options.BotAliases.FirstOrDefault() ?? "千寻";
        if (!string.IsNullOrWhiteSpace(meta.Excerpt))
        {
            RecordReplyRing(msgId, $"{botLabel}: {meta.Excerpt}");
        }
    }

    public void RecordBotSentMessageId(string messageId, string? excerpt = null)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        string cleanId = messageId.Trim();
        _botSentMessageIds[cleanId] = 1;
        _botSentMessageOrder.Enqueue(cleanId);
        while (_botSentMessageOrder.Count > 512 && _botSentMessageOrder.TryDequeue(out string? oldId))
        {
            _botSentMessageIds.TryRemove(oldId, out _);
        }
        if (!string.IsNullOrWhiteSpace(excerpt))
        {
            string botLabel = _options.BotAliases.FirstOrDefault() ?? "千寻";
            RecordReplyRing(cleanId, $"{botLabel}: {excerpt.Trim()}");
        }
    }

    private bool TryExtractMessageEnvelope(JsonElement payload, out ParsedInboundEnvelope? env)
    {
        env = null;
        if (payload.ValueKind != JsonValueKind.Object) return false;

        string postType = GetStringProp(payload, "post_type");
        if (string.Equals(postType, "notice", StringComparison.OrdinalIgnoreCase))
        {
            return TryExtractPokeNoticeEnvelope(payload, out env);
        }
        if (!string.Equals(postType, "message", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string messageType = GetStringProp(payload, "message_type");
        bool isGroup = string.Equals(messageType, "group", StringComparison.OrdinalIgnoreCase);
        bool isPrivate = string.Equals(messageType, "private", StringComparison.OrdinalIgnoreCase);
        if (!isGroup && !isPrivate)
        {
            return false;
        }

        string senderQq = GetStringProp(payload, "user_id");
        string groupId = GetStringProp(payload, "group_id");
        string targetId = isGroup ? groupId : senderQq;
        if (string.IsNullOrWhiteSpace(senderQq) || string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        string senderName = senderQq;
        if (payload.TryGetProperty("sender", out var senderObj) && senderObj.ValueKind == JsonValueKind.Object)
        {
            string card = GetStringProp(senderObj, "card");
            string nick = GetStringProp(senderObj, "nickname");
            if (!string.IsNullOrWhiteSpace(card)) senderName = card;
            else if (!string.IsNullOrWhiteSpace(nick)) senderName = nick;
        }

        if (!string.IsNullOrWhiteSpace(senderName) && !string.Equals(senderName, senderQq, StringComparison.Ordinal))
        {
            string grpKey = isGroup ? groupId : string.Empty;
            bool changed = !_speakerDirectory.TryGetValue($":{senderQq}", out string? existingName) ||
                           !string.Equals(existingName, senderName, StringComparison.Ordinal) ||
                           (isGroup && (!_speakerDirectory.TryGetValue($"{grpKey}:{senderQq}", out string? existingGrpName) ||
                                        !string.Equals(existingGrpName, senderName, StringComparison.Ordinal)));
            if (!string.IsNullOrWhiteSpace(grpKey))
            {
                _speakerDirectory[$"{grpKey}:{senderQq}"] = senderName;
            }
            _speakerDirectory[$":{senderQq}"] = senderName;
            if (changed)
            {
                _ = UpsertSpeakerNameSafeAsync(senderQq, grpKey, senderName);
            }
        }

        string messageId = GetStringProp(payload, "message_id");
        string rawMessage = GetStringProp(payload, "raw_message");
        JsonElement msgEl = payload.TryGetProperty("message", out var mp) ? mp : default;

        NormalizedOneBotMessage normalized = CqMessageNormalizer.Normalize(
            msgEl,
            rawMessage,
            _options.BotQqId,
            _options.BotAliases,
            id => _replyRingBuffer.TryGetValue(id, out string? ex) ? ex : null,
            qq => LookupSpeakerName(isGroup ? groupId : null, qq),
            id => _botSentMessageIds.ContainsKey(id));

        string channelKey = isGroup ? $"group:{targetId}" : $"private:{targetId}";
        env = new ParsedInboundEnvelope(
            ChannelKey: channelKey,
            IsGroup: isGroup,
            TargetId: targetId,
            SenderQqId: senderQq,
            SenderName: senderName,
            MessageId: messageId,
            Normalized: normalized,
            IsCommandLike: _commandRouter.IsCommandText(normalized.PlainText));
        return true;
    }

    private bool TryExtractPokeNoticeEnvelope(JsonElement payload, out ParsedInboundEnvelope? env)
    {
        env = null;
        if (!_options.EnablePokeReaction)
        {
            return false;
        }

        string noticeType = GetStringProp(payload, "notice_type");
        string subType = GetStringProp(payload, "sub_type");
        if (!string.Equals(noticeType, "notify", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(subType, "poke", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string targetQq = GetStringProp(payload, "target_id").Trim();
        if (string.IsNullOrWhiteSpace(targetQq) ||
            !string.Equals(targetQq, _options.BotQqId, StringComparison.Ordinal))
        {
            return false;
        }

        string senderQq = GetStringProp(payload, "user_id").Trim();
        if (string.IsNullOrWhiteSpace(senderQq))
        {
            senderQq = GetStringProp(payload, "sender_id").Trim();
        }
        if (string.IsNullOrWhiteSpace(senderQq) ||
            string.Equals(senderQq, _options.BotQqId, StringComparison.Ordinal))
        {
            return false;
        }

        string groupId = GetStringProp(payload, "group_id").Trim();
        if (string.Equals(groupId, "0", StringComparison.Ordinal))
        {
            groupId = string.Empty;
        }

        bool isGroup = !string.IsNullOrWhiteSpace(groupId);
        string targetId = isGroup ? groupId : senderQq;
        string channelKey = isGroup ? $"group:{targetId}" : $"private:{targetId}";
        string senderName = LookupSpeakerName(isGroup ? groupId : null, senderQq) ?? senderQq;

        var normalized = new NormalizedOneBotMessage(
            PlainText: $"[动作: 轻轻戳了戳{_options.BotAliases.FirstOrDefault() ?? "你"}]",
            MentionsBot: true,
            MentionsOther: false,
            IsMediaOnly: false,
            ReplyToMessageId: null,
            MentionedQqIds: [_options.BotQqId],
            ExplicitAtBot: true,
            ImageUrls: Array.Empty<string>());

        env = new ParsedInboundEnvelope(
            ChannelKey: channelKey,
            IsGroup: isGroup,
            TargetId: targetId,
            SenderQqId: senderQq,
            SenderName: senderName,
            MessageId: string.Empty,
            Normalized: normalized,
            IsCommandLike: false,
            IsPokeNotice: true);
        return true;
    }

    public bool IsIgnoredGroupBot(string? groupId, string senderQqId)
    {
        if (string.IsNullOrWhiteSpace(senderQqId)) return false;
        IReadOnlyList<string> bots = _options.IgnoredBotQqIds;
        if (bots.Count == 0) return false;
        string qq = senderQqId.Trim();
        if (bots.Contains(qq, StringComparer.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            string scoped = $"{groupId.Trim()}:{qq}";
            if (bots.Contains(scoped, StringComparer.Ordinal)) return true;
        }
        return false;
    }

    private bool TryConsumePokeRateLimit(string channelKey, bool isGroup, string senderQq, double now)
    {
        string userKey = $"{channelKey}:{senderQq}";
        if (!isGroup)
        {
            if (_lastPokeByUser.TryGetValue(userKey, out double prevTs) && (now - prevTs) < 15.0)
            {
                return false;
            }
            _lastPokeByUser[userKey] = now;
            return true;
        }

        double userCooldown = Math.Max(1.0, _options.GroupPokeUserCooldownSeconds);
        double winSeconds = Math.Max(1.0, _options.GroupPokeWindowSeconds);
        int maxReplies = Math.Max(1, _options.GroupPokeWindowMaxReplies);

        Queue<double> q = _groupPokeWindowTimestamps.GetOrAdd(channelKey, _ => new Queue<double>());
        lock (q)
        {
            double cutoff = now - winSeconds;
            while (q.Count > 0 && q.Peek() < cutoff)
            {
                q.Dequeue();
            }

            if (_lastPokeByUser.TryGetValue(userKey, out double lastUserTs) && (now - lastUserTs) < userCooldown)
            {
                return false;
            }

            if (q.Count >= maxReplies)
            {
                return false;
            }

            _lastPokeByUser[userKey] = now;
            q.Enqueue(now);
            return true;
        }
    }

    private bool IsGroupBurstLimited(string channelKey, double now)
    {
        if (!_groupReplyTimestamps.TryGetValue(channelKey, out Queue<double>? q))
        {
            return false;
        }
        lock (q)
        {
            double cutoff = now - Math.Max(1.0, _options.GroupBurstWindowSeconds);
            while (q.Count > 0 && q.Peek() < cutoff)
            {
                q.Dequeue();
            }
            return q.Count >= Math.Max(1, _options.GroupBurstMaxReplies);
        }
    }

    private void RecordGroupReply(string channelKey, double now)
    {
        Queue<double> q = _groupReplyTimestamps.GetOrAdd(channelKey, _ => new Queue<double>());
        lock (q)
        {
            q.Enqueue(now);
            while (q.Count > 16)
            {
                q.Dequeue();
            }
        }
    }

    private void AppendGroupWindowItem(string channelKey, GroupPlannerWindowItem item)
    {
        Queue<GroupPlannerWindowItem> q = _groupWindows.GetOrAdd(channelKey, _ => new Queue<GroupPlannerWindowItem>(64));
        lock (q)
        {
            q.Enqueue(item);
            while (q.Count > 64)
            {
                q.Dequeue();
            }
        }
    }

    private GroupPlannerWindowItem[] GetGroupWindowSnapshot(string channelKey)
    {
        if (!_groupWindows.TryGetValue(channelKey, out Queue<GroupPlannerWindowItem>? q))
        {
            return Array.Empty<GroupPlannerWindowItem>();
        }
        lock (q)
        {
            return [.. q];
        }
    }

    private string? GetLatestGroupWindowMessageId(string channelKey)
    {
        if (!_groupWindows.TryGetValue(channelKey, out Queue<GroupPlannerWindowItem>? q))
        {
            return null;
        }
        lock (q)
        {
            GroupPlannerWindowItem? last = null;
            foreach (var item in q) last = item;
            return last?.MessageId;
        }
    }

    private void RecordReplyRing(string messageId, string excerpt)
    {
        _replyRingBuffer[messageId] = excerpt;
        _replyRingOrder.Enqueue(messageId);
        while (_replyRingOrder.Count > 2048 && _replyRingOrder.TryDequeue(out string? oldId))
        {
            _replyRingBuffer.TryRemove(oldId, out _);
        }
    }

    private void RecordMessageImages(string messageId, string[] imageUrls)
    {
        if (string.IsNullOrWhiteSpace(messageId) || imageUrls.Length == 0) return;
        _messageImageUrls[messageId] = imageUrls;
        _messageImageOrder.Enqueue(messageId);
        while (_messageImageOrder.Count > 2048 && _messageImageOrder.TryDequeue(out string? oldId))
        {
            _messageImageUrls.TryRemove(oldId, out _);
        }
    }

    private static string StripNestedQuotePrefix(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : NestedQuotePrefixRegex().Replace(text.Trim(), string.Empty).Trim();

    private async Task<JsonElement?> FetchGetMsgPayloadAsync(string cleanId, CancellationToken ct)
    {
        if (CustomGetMsgFetcher is not null)
        {
            try
            {
                return await CustomGetMsgFetcher(cleanId, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        if (_activeSocket is { State: WebSocketState.Open } ws)
        {
            string echoId = $"getmsg_{Guid.NewGuid():N}";
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingGetMsgEchoes[echoId] = tcs;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                await SendWsJsonAsync(ws, new
                {
                    action = "get_msg",
                    @params = new { message_id = ParseNumericOrString(cleanId) },
                    echo = echoId
                }, timeoutCts.Token).ConfigureAwait(false);

                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
            finally
            {
                _pendingGetMsgEchoes.TryRemove(echoId, out _);
            }
        }

        return null;
    }

    private async Task<string?> TryRecoverMissingQuoteExcerptAsync(string messageId, string? groupId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return null;
        string cleanId = messageId.Trim();
        if (_replyRingBuffer.TryGetValue(cleanId, out string? cached))
        {
            return cached;
        }

        JsonElement? responsePayload = await FetchGetMsgPayloadAsync(cleanId, ct).ConfigureAwait(false);
        if (responsePayload is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        JsonElement data = root.TryGetProperty("data", out var dProp) && dProp.ValueKind == JsonValueKind.Object
            ? dProp
            : root;
        string rawMessage = GetStringProp(data, "raw_message");
        JsonElement msgEl = data.TryGetProperty("message", out var mp) ? mp : default;
        NormalizedOneBotMessage norm = CqMessageNormalizer.Normalize(
            msgEl,
            rawMessage,
            _options.BotQqId,
            _options.BotAliases,
            lookupQqDisplayName: qq => LookupSpeakerName(groupId, qq));

        if (norm.ImageUrls is { Count: > 0 })
        {
            RecordMessageImages(cleanId, norm.ImageUrls.Take(2).ToArray());
        }

        string cleanText = StripNestedQuotePrefix(norm.PlainText);
        if (string.IsNullOrWhiteSpace(cleanText))
        {
            return null;
        }

        string sender = string.Empty;
        if (data.TryGetProperty("sender", out var senderObj) && senderObj.ValueKind == JsonValueKind.Object)
        {
            sender = GetStringProp(senderObj, "card");
            if (string.IsNullOrWhiteSpace(sender)) sender = GetStringProp(senderObj, "nickname");
        }
        if (string.IsNullOrWhiteSpace(sender))
        {
            string uid = GetStringProp(data, "user_id");
            sender = !string.IsNullOrWhiteSpace(uid)
                ? (LookupSpeakerName(groupId, uid) ?? uid)
                : "群友";
        }

        string bodyExcerpt = cleanText.Length <= 180 ? cleanText : cleanText[..180] + "…";
        string fullExcerpt = $"{sender}: {bodyExcerpt}";
        RecordReplyRing(cleanId, fullExcerpt);
        return fullExcerpt;
    }

    private void HandleGetMsgEcho(string echoId, JsonElement payload)
    {
        if (_pendingGetMsgEchoes.TryRemove(echoId, out var tcs))
        {
            tcs.TrySetResult(payload.Clone());
        }
    }

    private async Task<string[]?> TryFetchMessageImagesViaGetMsgAsync(string messageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return null;
        string cleanId = messageId.Trim();

        JsonElement? responsePayload = await FetchGetMsgPayloadAsync(cleanId, ct).ConfigureAwait(false);
        if (responsePayload is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        JsonElement data = root.TryGetProperty("data", out var dProp) && dProp.ValueKind == JsonValueKind.Object
            ? dProp
            : root;
        string rawMessage = GetStringProp(data, "raw_message");
        JsonElement msgEl = data.TryGetProperty("message", out var mp) ? mp : default;
        NormalizedOneBotMessage norm = CqMessageNormalizer.Normalize(msgEl, rawMessage, _options.BotQqId, _options.BotAliases);
        if (norm.ImageUrls is { Count: > 0 })
        {
            string[] arr = norm.ImageUrls.Take(2).ToArray();
            RecordMessageImages(cleanId, arr);
            return arr;
        }
        return null;
    }

    private async Task<string[]?> ResolveOutboundImageUrlsAsync(
        IReadOnlyList<ParsedInboundEnvelope> batch,
        string channelKey,
        string? replyTargetMsgId,
        double now,
        CancellationToken ct)
    {
        var collected = new List<string>(2);

        void TryAddRange(IEnumerable<string>? urls)
        {
            if (urls is null) return;
            foreach (string u in urls)
            {
                if (collected.Count >= 2) break;
                if (!string.IsNullOrWhiteSpace(u) && !collected.Contains(u, StringComparer.Ordinal))
                {
                    collected.Add(u);
                }
            }
        }

        // 1. Images attached directly to the current inbound batch
        foreach (ParsedInboundEnvelope env in batch)
        {
            TryAddRange(env.Normalized.ImageUrls);
        }

        // 2. Images attached to quoted messages (or planner-selected earlier target message),
        //    with fast bounded OneBot get_msg fallback if quoted message predates service restart.
        if (collected.Count < 2)
        {
            foreach (ParsedInboundEnvelope env in batch)
            {
                string? qId = env.Normalized.ReplyToMessageId;
                if (string.IsNullOrWhiteSpace(qId)) continue;
                if (_messageImageUrls.TryGetValue(qId, out string[]? quotedImgs))
                {
                    TryAddRange(quotedImgs);
                }
                else
                {
                    string[]? fetched = await TryFetchMessageImagesViaGetMsgAsync(qId, ct).ConfigureAwait(false);
                    TryAddRange(fetched);
                }
            }

            if (collected.Count < 2 && !string.IsNullOrWhiteSpace(replyTargetMsgId))
            {
                if (_messageImageUrls.TryGetValue(replyTargetMsgId, out string[]? targetImgs))
                {
                    TryAddRange(targetImgs);
                }
                else if (batch.All(b => !string.Equals(b.MessageId, replyTargetMsgId, StringComparison.Ordinal)))
                {
                    string[]? fetched = await TryFetchMessageImagesViaGetMsgAsync(replyTargetMsgId, ct).ConfigureAwait(false);
                    TryAddRange(fetched);
                }
            }
        }

        // 3. Immediately preceding image in the same channel when a follow-up asks about an image
        if (collected.Count == 0 &&
            _recentChannelImages.TryGetValue(channelKey, out RecentChannelImage? recent) &&
            recent is { ImageUrls.Length: > 0 })
        {
            double ageSec = now - recent.WallTs;
            double maxAgeSec = Math.Max(10.0, _options.RecentImageWindowSeconds);
            if (ageSec >= 0.0 && ageSec <= maxAgeSec &&
                batch.Any(b => ImageReferenceRegex().IsMatch(b.Normalized.PlainText)))
            {
                TryAddRange(recent.ImageUrls);
            }
        }

        return collected.Count > 0 ? collected.ToArray() : null;
    }

    private string[] GetApprovedGroupAirLessons(Guid sessionId, double now)
    {
        if (_companionDriver is null) return Array.Empty<string>();
        uint headNodeId = _turnExecutor.GetSessionHeadNodeId(sessionId);
        if (headNodeId == 0) return Array.Empty<string>();

        ActiveLedgerSelection selection = _companionDriver.LedgerService.SelectActiveForPrompt(
            headNodeId,
            ChannelScope.SocialGroup,
            now);
        if (selection.AirLessons.Count == 0) return Array.Empty<string>();

        return selection.AirLessons
            .Select(a => a.Content.Trim())
            .Where(s => s.Length > 0)
            .ToArray();
    }

    private static bool IsThankingOtherMessage(string? plainText) =>
        !string.IsNullOrWhiteSpace(plainText) && ThankingOtherRegex().IsMatch(plainText);

    private static string BuildReplyTargetHint(string? targetSpeaker, string targetBody)
    {
        string spk = string.IsNullOrWhiteSpace(targetSpeaker) ? "群友" : targetSpeaker.Trim();
        string body = targetBody.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (body.Length > 120) body = body[..120] + "…";
        return $"本次回应「{spk}」：「{body}」；「您」只指「{spk}」，勿串人。";
    }

    public IReadOnlyList<OneBotChannelRuntimeInfo> GetChannelRuntimeInfos()
    {
        var list = new List<OneBotChannelRuntimeInfo>(_channelSessions.Count);
        foreach (var (key, sid) in _channelSessions)
        {
            bool isGroup = key.StartsWith("group:", StringComparison.Ordinal);
            int unread = _groupUnreadCounts.GetValueOrDefault(key, 0);
            int winSize = _groupWindows.TryGetValue(key, out var q) ? q.Count : 0;
            double lastBot = _lastBotGroupReplyWallTs.GetValueOrDefault(key, 0.0);
            list.Add(new OneBotChannelRuntimeInfo(key, sid, isGroup, unread, winSize, lastBot));
        }
        return list
            .OrderBy(c => c.IsGroup ? 1 : 0)
            .ThenBy(c => c.ChannelKey, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<GroupAirDryRunResult> DryRunGroupAirCheckAsync(
        string? channelKey,
        string speakerName,
        string text,
        bool explicitAtBot,
        bool mentionsOther,
        bool quotesOther,
        CancellationToken ct = default)
    {
        double now = _clock.CurrentWallUnixSeconds;
        string cleanText = (text ?? string.Empty).Trim();
        bool mentionsBot = explicitAtBot || _options.BotAliases.Any(a =>
            !string.IsNullOrWhiteSpace(a) && cleanText.Contains(a, StringComparison.OrdinalIgnoreCase));

        string[] approvedLessons = Array.Empty<string>();
        var windowList = new List<GroupPlannerWindowItem>();

        if (!string.IsNullOrWhiteSpace(channelKey))
        {
            if (_channelSessions.TryGetValue(channelKey, out Guid sid))
            {
                approvedLessons = GetApprovedGroupAirLessons(sid, now);
            }
            windowList.AddRange(GetGroupWindowSnapshot(channelKey));
        }

        if (explicitAtBot)
        {
            return new GroupAirDryRunResult(true, "stage1", "explicit_at_or_reply_bot", null, speakerName, approvedLessons, 0.0);
        }

        if (!mentionsBot)
        {
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                return new GroupAirDryRunResult(false, "stage1", "stage1_media_only", null, null, approvedLessons, 0.0);
            }
            if (mentionsOther)
            {
                return new GroupAirDryRunResult(false, "stage1", "stage1_mention_other", null, null, approvedLessons, 0.0);
            }
            if (quotesOther)
            {
                return new GroupAirDryRunResult(false, "stage1", "stage1_reply_to_other", null, null, approvedLessons, 0.0);
            }
            if (IsThankingOtherMessage(cleanText))
            {
                return new GroupAirDryRunResult(false, "stage1", "stage1_thanking_other", null, null, approvedLessons, 0.0);
            }
        }

        if (_groupPlanner is null || !_options.EnableCloudPlanner)
        {
            return new GroupAirDryRunResult(mentionsBot, "stage1", mentionsBot ? "alias_mention_no_planner" : "planner_disabled", null, speakerName, approvedLessons, 0.0);
        }

        windowList.Add(new GroupPlannerWindowItem(
            MessageId: "dryrun_latest",
            Speaker: string.IsNullOrWhiteSpace(speakerName) ? "测试群友" : speakerName.Trim(),
            Body: cleanText,
            ReplyToMessageId: quotesOther ? "other_msg" : null,
            ExplicitAtBot: explicitAtBot,
            IsSelf: false));

        GroupPlannerDecision? dec = await _groupPlanner.DecideAsync(windowList, approvedLessons, ct).ConfigureAwait(false);
        if (dec is null)
        {
            return new GroupAirDryRunResult(false, "stage2", "planner_null_fallback_wait", null, null, approvedLessons, 0.0);
        }

        return new GroupAirDryRunResult(
            WouldReply: dec.ShouldReply,
            Stage: "stage2",
            Reason: dec.Reason,
            TargetMessageId: dec.TargetMessageId,
            TargetSpeaker: dec.TargetSpeaker,
            ApprovedAirLessonsUsed: approvedLessons,
            LatencyMs: Math.Round(dec.LatencyMs, 2));
    }

    public IReadOnlyList<OneBotAuditLogItem> GetRecentAuditLogs(int limit = 50)
    {
        int cap = Math.Clamp(limit, 1, 200);
        var list = new List<OneBotAuditLogItem>(cap);
        using var conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT audit_id, wall_ts, channel_key, event_kind, detail_json
            FROM onebot_audit_log
            ORDER BY audit_id DESC
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@lim", cap);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new OneBotAuditLogItem(
                reader.GetInt64(0),
                reader.GetDouble(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }
        return list;
    }

    public IReadOnlyList<OneBotSpeakerItem> QuerySpeakerDirectory(string? groupId = null, string? query = null, int limit = 100)
    {
        int cap = Math.Clamp(limit, 1, 500);
        var list = new List<OneBotSpeakerItem>(Math.Min(cap, 64));
        using var conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            clauses.Add("group_id = @grp");
            cmd.Parameters.AddWithValue("@grp", groupId.Trim());
        }
        else
        {
            clauses.Add("group_id != ''");
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            clauses.Add("(qq_id LIKE @q OR display_name LIKE @q)");
            cmd.Parameters.AddWithValue("@q", $"%{query.Trim()}%");
        }

        string where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        cmd.CommandText = $"""
            SELECT qq_id, group_id, display_name, updated_ts
            FROM onebot_speaker_directory
            {where}
            ORDER BY updated_ts DESC
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@lim", cap);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new OneBotSpeakerItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetDouble(3)));
        }
        return list;
    }

    public int GetSpeakerDirectoryCount()
    {
        using var conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT qq_id) FROM onebot_speaker_directory;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private string FormatGroupSpeakerTag(ParsedInboundEnvelope env, bool isIgnoredBot = false) =>
        isIgnoredBot
            ? $"[{env.SenderName}[Bot]]"
            : string.Equals(env.SenderQqId, _options.OwnerQqId, StringComparison.Ordinal)
                ? $"[{env.SenderName}（主人）]"
                : $"[{env.SenderName}]";

    private async Task UpsertSpeakerNameSafeAsync(string qqId, string groupId, string displayName)
    {
        double ts = _clock.CurrentWallUnixSeconds;
        try
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO onebot_speaker_directory (qq_id, group_id, display_name, updated_ts)
                    VALUES (@qq, @grp, @name, @ts)
                    ON CONFLICT(qq_id, group_id) DO UPDATE SET
                        display_name = excluded.display_name,
                        updated_ts = excluded.updated_ts;
                    """;
                cmd.Parameters.AddWithValue("@qq", qqId);
                cmd.Parameters.AddWithValue("@grp", groupId);
                cmd.Parameters.AddWithValue("@name", displayName);
                cmd.Parameters.AddWithValue("@ts", ts);
                cmd.ExecuteNonQuery();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Speaker cache persistence must never disrupt live message flow
        }
    }

    private async Task PersistChannelMapSafeAsync(string channelKey, Guid sessionId, bool isGroup)
    {
        double ts = _clock.CurrentWallUnixSeconds;
        try
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO onebot_session_map (channel_key, session_id, character_id, is_group, created_ts, updated_ts)
                    VALUES (@key, @sid, @cid, @grp, @ts, @ts)
                    ON CONFLICT(channel_key) DO UPDATE SET
                        session_id = excluded.session_id,
                        character_id = excluded.character_id,
                        is_group = excluded.is_group,
                        updated_ts = excluded.updated_ts;
                    """;
                cmd.Parameters.AddWithValue("@key", channelKey);
                cmd.Parameters.AddWithValue("@sid", sessionId.ToString("D"));
                cmd.Parameters.AddWithValue("@cid", _options.DefaultCharacterId);
                cmd.Parameters.AddWithValue("@grp", isGroup ? 1 : 0);
                cmd.Parameters.AddWithValue("@ts", ts);
                cmd.ExecuteNonQuery();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Never fail live chat on auxiliary mapping write error
        }
    }

    private async Task WriteAuditLogSafeAsync(string channelKey, string eventKind, object detail)
    {
        double ts = _clock.CurrentWallUnixSeconds;
        string json = JsonSerializer.Serialize(detail);
        try
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO onebot_audit_log (wall_ts, channel_key, event_kind, detail_json)
                    VALUES (@ts, @key, @kind, @json);
                    """;
                cmd.Parameters.AddWithValue("@ts", ts);
                cmd.Parameters.AddWithValue("@key", channelKey);
                cmd.Parameters.AddWithValue("@kind", eventKind);
                cmd.Parameters.AddWithValue("@json", json);
                cmd.ExecuteNonQuery();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Audit log must never disrupt message pipeline
        }
    }

    private static object ParseNumericOrString(string id) =>
        long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num) ? num : id;

    private static string GetStringProp(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
        {
            return string.Empty;
        }
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty
        };
    }

    private sealed record ParsedInboundEnvelope(
        string ChannelKey,
        bool IsGroup,
        string TargetId,
        string SenderQqId,
        string SenderName,
        string MessageId,
        NormalizedOneBotMessage Normalized,
        bool IsCommandLike,
        bool IsPokeNotice = false);

    private sealed record RecentChannelImage(
        string[] ImageUrls,
        string SenderQqId,
        double WallTs);

    private sealed class DebounceBucket
    {
        public object Sync { get; } = new();
        public List<ParsedInboundEnvelope> Events { get; } = [];
        public CancellationTokenSource? TimerCts { get; set; }
    }
}
