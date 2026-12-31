using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Retrieval;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.ModelGateway.Multimodal;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector;
using CognitiveRp.Workbench;
using CognitiveRp.Workbench.Endpoints;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CognitiveRp.UnitTests.OneBot;

public sealed class GroupFixesAndAdminConsoleTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // 2026-12-25 16:48:00 Asia/Shanghai (UTC+8)
    private static readonly double Afternoon1648Cst =
        new DateTimeOffset(2026, 12, 25, 16, 48, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();

    [Fact]
    public async Task Fix1_Fix2_Fix3_CloudPlanner_ZeroTargetPollution_LowFreqStage1_BeijingClock_AndImageCarryover()
    {
        using var dir = new TempWorkspaceDir("maibot_group_fixes");
        var clock = new MutableTestClock(Afternoon1648Cst);
        var spyGw = new CapturingGateway("这会儿都下午快五点了呢，阁下才刚醒吗。");

        var db = new SqliteSingleWriterActor(dir.FilePath("fixes.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenizer = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenizer);
        var metered = new UsageMeteringModelGateway(spyGw, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);

        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions { DatabasePath = dir.FilePath("fixes.db") };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            IgnoredUserIds = ["200000001"],
            GroupUnmentionedCooldownSeconds = 30.0,
            GroupUnmentionedMinUnread = 5,
            GroupFollowUpWindowSeconds = 0.0,
            EnableCloudPlanner = true,
            EnableVision = true,
            RecentImageWindowSeconds = 120.0
        };

        var cloudPlanner = new CloudGroupAirPlanner(metered, clock, "deepseek-v4-flash", "千寻");
        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        var oneBot = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);

        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        try
        {
            // 1. Ignored bot QQ (200000001) is dropped completely before Planner / Replyer
            using var otherBotMsg = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000003,
                  "user_id": 200000001,
                  "message_id": 10001,
                  "sender": { "card": "测试群友乙" },
                  "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"千寻我们来拼桌"}}]
                }
                """);
            OneBotProcessingResult ignoredRes = await oneBot.ProcessInboundEventAsync(otherBotMsg.RootElement);
            Assert.False(ignoredRes.Handled);
            Assert.Equal("ignored_user", ignoredRes.BlockReason);
            Assert.Equal(0, spyGw.StreamCalls);
            Assert.Equal(0, spyGw.PreCortexCalls);

            // 2. Direct @bot at 16:48 CST -> Replyer StagePayload Tier-2 contains Beijing date/time!
            using var directAt = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 10002,
                  "sender": { "card": "示例用户" },
                  "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"早"}}]
                }
                """);
            OneBotProcessingResult atRes = await oneBot.ProcessInboundEventAsync(directAt.RootElement);
            Assert.False(atRes.ActiveSilence);
            Assert.Equal(1, spyGw.StreamCalls);
            Assert.NotNull(spyGw.LastStagePayload);
            Assert.Contains("北京时间 2026-12-25 周五 16:48（下午）", spyGw.LastStagePayload!.Tier2EphemeralTailStage);

            // Add an approved group air_lesson so Stage-2 Cloud Planner includes it
            Guid groupSid = atRes.SessionId!.Value;
            uint head = sessions.GetSessionState(groupSid).HeadNodeId;
            var proposed = await ledger.ProposeAirLessonAsync(head, "群友互相斗嘴或刷游戏数值时不要插话", "group", "test", clock.CurrentWallUnixSeconds);
            await ledger.ApproveAirLessonAsync(head, proposed.LogicalKey, now: clock.CurrentWallUnixSeconds);

            // 3. No 180s snowball: advance 60s (past 30s cooldown), send 1 unmentioned message -> MUST stay silent (unread=1 < 5)
            clock.Advance(60);
            using var singleUnmentioned = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 777001,
                  "message_id": 10003,
                  "sender": { "card": "群友甲" },
                  "message": [{"type":"text","data":{"text":"晚饭想吃红豆年糕"}}]
                }
                """);
            OneBotProcessingResult noSnowball = await oneBot.ProcessInboundEventAsync(singleUnmentioned.RootElement);
            Assert.True(noSnowball.ActiveSilence);
            Assert.Equal("stage1_air_gate", noSnowball.BlockReason);
            Assert.Equal(0, spyGw.PreCortexCalls);

            // 4. Quote-reply to another member -> Stage-1 blocks (stage1_reply_to_other) with 0 LLM calls
            using var quoteOther = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 777002,
                  "message_id": 10004,
                  "sender": { "card": "群友乙" },
                  "message": [{"type":"reply","data":{"id":"10003"}},{"type":"text","data":{"text":"我也想吃红豆年糕"}}]
                }
                """);
            OneBotProcessingResult quoteRes = await oneBot.ProcessInboundEventAsync(quoteOther.RootElement);
            Assert.True(quoteRes.ActiveSilence);
            Assert.Equal("stage1_reply_to_other", quoteRes.BlockReason);
            Assert.Equal(0, spyGw.PreCortexCalls);

            // 5. Thanking another member -> Stage-1 blocks (stage1_thanking_other) with 0 LLM calls
            using var thankOther = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 777003,
                  "message_id": 10005,
                  "sender": { "card": "群友丙" },
                  "message": [{"type":"text","data":{"text":"谢谢大佬帮忙过深渊！"}}]
                }
                """);
            OneBotProcessingResult thankRes = await oneBot.ProcessInboundEventAsync(thankOther.RootElement);
            Assert.True(thankRes.ActiveSilence);
            Assert.Equal("stage1_thanking_other", thankRes.BlockReason);
            Assert.Equal(0, spyGw.PreCortexCalls);

            // 6. Send 2 more unmentioned messages (total unread reaches 5) -> wakes CloudGroupAirPlanner
            //    Planner returns {"action":"reply","msg_id":"m3","reason":"日常美食"} (selecting earlier message 10003!)
            //    Verify:
            //    (a) Planner system prompt contained the approved air_lesson and Beijing clock
            //    (b) Committed TurnEnvelope in DAG does NOT contain "[回应目标]"!
            //    (c) StagePayload Tier-2 DOES contain "[本次回应焦点]" referencing 红豆年糕!
            //    (d) Outbound quote-reply targets message 10003!
            spyGw.NextPreCortexJson = """{"action":"reply","msg_id":"m3","reason":"轻松日常话题"}""";
            using var u4 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 777004,
                  "message_id": 10006,
                  "sender": { "card": "群友丁" },
                  "message": [{"type":"text","data":{"text":"外面好像起风了"}}]
                }
                """);
            using var u5 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 777005,
                  "message_id": 10007,
                  "sender": { "card": "群友戊" },
                  "message": [{"type":"text","data":{"text":"确实冷飕飕的"}}]
                }
                """);
            Assert.True((await oneBot.ProcessInboundEventAsync(u4.RootElement)).ActiveSilence);
            sent.Clear();
            OneBotProcessingResult u5Res = await oneBot.ProcessInboundEventAsync(u5.RootElement);
            Assert.False(u5Res.ActiveSilence);
            Assert.Equal(1, spyGw.PreCortexCalls);
            Assert.NotNull(spyGw.LastPreCortexPrompt);
            Assert.Contains("群友互相斗嘴或刷游戏数值时不要插话", spyGw.LastPreCortexPrompt!.SystemInstruction);
            Assert.Contains("北京时间 2026-12-25", spyGw.LastPreCortexPrompt.UserPayload);

            // Verify Fix #1: ZERO [回应目标] in ANY persisted DAG TurnEnvelope!
            foreach (TimelineNode node in dagStore.GetSessionNodes(groupSid))
            {
                TurnEnvelope? env = dagStore.GetEnvelope(node.EnvelopeId);
                if (env is null) continue;
                foreach (ChannelSpan sp in env.Spans)
                {
                    Assert.DoesNotContain("[回应目标]", sp.Text);
                }
            }
            Assert.Contains("[本次回应焦点]", spyGw.LastStagePayload!.Tier2EphemeralTailStage);
            Assert.Contains("晚饭想吃红豆年糕", spyGw.LastStagePayload.Tier2EphemeralTailStage);
            Assert.Single(sent);
            Assert.Equal("10003", sent[0].ReplyToMessageId);

            // Verify usage metering recorded group_planner
            Assert.Equal(1, cloudPlanner.GetStats().ReplyCount);

            // 7. Fix #3 Image URL resolution from quoted message AND immediately preceding image
            clock.Advance(40);
            using var silentImg = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 10020,
                  "sender": { "card": "示例用户" },
                  "message": [{"type":"image","data":{"summary":"[雪地小猫]","url":"https://multimedia.nt.qq.com.cn/cat_snow.png"}}]
                }
                """);
            OneBotProcessingResult imgSilent = await oneBot.ProcessInboundEventAsync(silentImg.RootElement);
            Assert.True(imgSilent.ActiveSilence);

            // 7a. Follow-up quoting msg 10020 -> resolves cat_snow.png!
            using var quoteImg = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 10021,
                  "sender": { "card": "示例用户" },
                  "message": [
                    {"type":"reply","data":{"id":"10020"}},
                    {"type":"at","data":{"qq":"900000001"}},
                    {"type":"text","data":{"text":"你看这只"}}
                  ]
                }
                """);
            OneBotProcessingResult qImgRes = await oneBot.ProcessInboundEventAsync(quoteImg.RootElement);
            Assert.False(qImgRes.ActiveSilence);
            Assert.NotNull(spyGw.LastStagePayload!.ImageUrls);
            Assert.Contains("https://multimedia.nt.qq.com.cn/cat_snow.png", spyGw.LastStagePayload.ImageUrls!);

            // 7b. Follow-up WITHOUT quote 15s later asking "上面那张图可爱吗" -> resolves cat_snow.png!
            clock.Advance(15);
            using var recentImgAsk = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 10022,
                  "sender": { "card": "示例用户" },
                  "message": [
                    {"type":"at","data":{"qq":"900000001"}},
                    {"type":"text","data":{"text":"上面那张图可爱吗"}}
                  ]
                }
                """);
            OneBotProcessingResult rImgRes = await oneBot.ProcessInboundEventAsync(recentImgAsk.RootElement);
            Assert.False(rImgRes.ActiveSilence);
            Assert.NotNull(spyGw.LastStagePayload!.ImageUrls);
            Assert.Contains("https://multimedia.nt.qq.com.cn/cat_snow.png", spyGw.LastStagePayload.ImageUrls!);

            // 7c. Unrelated question without image keywords -> does NOT attach stale image URL
            clock.Advance(10);
            using var unrelatedAsk = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 10023,
                  "sender": { "card": "示例用户" },
                  "message": [
                    {"type":"at","data":{"qq":"900000001"}},
                    {"type":"text","data":{"text":"晚上喝热茶吗"}}
                  ]
                }
                """);
            OneBotProcessingResult unrelRes = await oneBot.ProcessInboundEventAsync(unrelatedAsk.RootElement);
            Assert.False(unrelRes.ActiveSilence);
            Assert.Null(spyGw.LastStagePayload!.ImageUrls);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdminConsole_ServesBootstrappedHtml_PersistsConfigAndWorldbookAcrossRestart_AndManagesLedgerAndMemories()
    {
        using var dir = new TempWorkspaceDir("maibot_admin_console");
        string dbPath = dir.FilePath("admin.db");
        string keyPath = dir.FilePath("dpo.key");
        string contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");

        Guid sessionId;

        // Boot 1: verify /admin security, update runtime config, edit Worldbook lore, manage ledger & memories
        WebApplication app1 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}",
                "--allowed-hosts=bot.example.com"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app1.StartAsync();
        try
        {
            string baseUrl = app1.Urls.First();
            string token = app1.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var unauth = new HttpClient { BaseAddress = new Uri(baseUrl) };
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. /admin returns 200 HTML with loopback bootstrap token; X-Forwarded-For omits token
            using var directAdmin = await unauth.GetAsync("/admin");
            Assert.Equal(HttpStatusCode.OK, directAdmin.StatusCode);
            Assert.True(directAdmin.Headers.CacheControl?.NoStore ?? false);
            string adminHtml = await directAdmin.Content.ReadAsStringAsync();
            Assert.Contains("CognitiveMaiBot 配置与检查控制台", adminHtml);
            Assert.Contains("window.__BOOTSTRAP_TOKEN__", adminHtml);

            using var proxiedAdminReq = new HttpRequestMessage(HttpMethod.Get, "/admin");
            proxiedAdminReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.42");
            using var proxiedAdmin = await unauth.SendAsync(proxiedAdminReq);
            Assert.Equal(HttpStatusCode.OK, proxiedAdmin.StatusCode);
            Assert.DoesNotContain("window.__BOOTSTRAP_TOKEN__", await proxiedAdmin.Content.ReadAsStringAsync());

            // 2. /api/admin/* requires Bearer 401
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync("/api/admin/overview")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync("/api/admin/config")).StatusCode);

            // 3. Create a Companion session & check overview
            var created = (await (await client.PostAsJsonAsync("/api/session/create", new CreateSessionRequest("chihiro", EngineMode.Companion), JsonOpts))
                .Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;
            sessionId = created.SessionId;

            using var ovDoc = JsonDocument.Parse(await client.GetStringAsync("/api/admin/overview"));
            Assert.Equal("CognitiveMaiBot", ovDoc.RootElement.GetProperty("service").GetString());
            Assert.Contains("北京时间 2026-12-25", ovDoc.RootElement.GetProperty("beijingClock").GetString());

            // 4. GET & PUT /api/admin/config -> updates live services + persists to SQLite
            var cfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            var updatedCfg = cfg with
            {
                Model = cfg.Model with
                {
                    PreCortexModel = "deepseek-chat",
                    PlannerModel = "deepseek-v4-flash-planner"
                },
                OneBot = cfg.OneBot with
                {
                    IgnoredUserIds = ["200000001", "200000002"],
                    GroupUnmentionedMinUnread = 8,
                    GroupUnmentionedCooldownSeconds = 150.0,
                    GroupFollowUpWindowSeconds = 0.0
                },
                Proactive = cfg.Proactive with
                {
                    DailyLimit = 2,
                    MinSilenceHours = 6.0
                },
                Memory = cfg.Memory with
                {
                    MaxTaboosInPrompt = 1,
                    MaxGroupAirLessons = 5,
                    MaxPrivateAirLessons = 3
                }
            };
            var liveOb = app1.Services.GetRequiredService<OneBotOptions>();
            List<string> oldAllowedSnapshot = liveOb.AllowedGroupIds;
            using var putResp = await client.PutAsJsonAsync("/api/admin/config", updatedCfg, JsonOpts);
            putResp.EnsureSuccessStatusCode();

            // Verify atomic reference swap (old list reference was not mutated in place)
            Assert.NotSame(oldAllowedSnapshot, liveOb.AllowedGroupIds);
            Assert.Equal(["200000001", "200000002"], liveOb.IgnoredUserIds);
            Assert.Equal(8, liveOb.GroupUnmentionedMinUnread);
            Assert.Equal(150.0, liveOb.GroupUnmentionedCooldownSeconds);
            Assert.Equal(2, app1.Services.GetRequiredService<CompanionDriver>().ProactiveScheduler.DefaultOptions.DailyLimit);
            var liveLedger = app1.Services.GetRequiredService<CompanionDriver>().LedgerService;
            Assert.Equal(1, liveLedger.MaxTaboosInPrompt);
            Assert.Equal(5, liveLedger.MaxGroupAirLessons);
            Assert.Equal(3, liveLedger.MaxPrivateAirLessons);

            // 5. Companion 6D inspect & calibrate (must persist across restart!)
            using var calResp = await client.PostAsJsonAsync($"/api/admin/companion/{sessionId}/calibrate", new AdminCalibrateCompanionRequest(
                Warmth: 84.5, Energy: 62.0), JsonOpts);
            calResp.EnsureSuccessStatusCode();
            using var compDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/admin/companion/{sessionId}"));
            Assert.InRange(compDoc.RootElement.GetProperty("projectedState").GetProperty("warmth").GetDouble(), 84.0, 85.0);

            // 6. Worldbook Lore CRUD -> persists to .cepack in SQLite
            using var loreResp = await client.PostAsJsonAsync("/api/admin/cepack/chihiro/lore", new AdminLoreUpsertRequest(
                EntryId: "wb_test_admin",
                Keys: ["测试饮品", "半糖"],
                Content: "示例饮品要半糖。",
                Constant: false,
                UseRegex: false,
                InsertionOrder: 30,
                Scope: "private"), JsonOpts);
            loreResp.EnsureSuccessStatusCode();

            // 7. Ledger create (approved air_lesson) + revoke + Memory inspect/retire
            using var addLedgerResp = await client.PostAsJsonAsync($"/api/admin/ledger/{sessionId}", new AdminLedgerCreateRequest(
                EntryKind: "air_lesson",
                Content: "群友互道谢谢时不插嘴",
                Scope: "group",
                ApproveImmediately: true), JsonOpts);
            addLedgerResp.EnsureSuccessStatusCode();
            using var addLedgerDoc = JsonDocument.Parse(await addLedgerResp.Content.ReadAsStringAsync());
            string lk = addLedgerDoc.RootElement.GetProperty("item").GetProperty("logicalKey").GetString()!;

            using var ledgerListDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/admin/ledger/{sessionId}?kind=air_lesson"));
            Assert.True(ledgerListDoc.RootElement.GetProperty("total").GetInt32() >= 1);

            using var revokeResp = await client.PostAsJsonAsync(
                $"/api/admin/ledger/{sessionId}/{Uri.EscapeDataString(lk)}/action",
                new AdminLedgerActionRequest("revoke"), JsonOpts);
            revokeResp.EnsureSuccessStatusCode();

            // Dry-run air-check endpoint
            using var dryResp = await client.PostAsJsonAsync("/api/admin/diagnostics/air-check", new AdminAirCheckRequest(
                ChannelKey: null,
                SpeakerName: "群友甲",
                Text: "谢谢大佬帮忙",
                ExplicitAtBot: false,
                MentionsOther: false,
                QuotesOther: false), JsonOpts);
            dryResp.EnsureSuccessStatusCode();
            var dryResult = (await dryResp.Content.ReadFromJsonAsync<GroupAirDryRunResult>(JsonOpts))!;
            Assert.False(dryResult.WouldReply);
            Assert.Equal("stage1_thanking_other", dryResult.Reason);
        }
        finally
        {
            await app1.StopAsync();
            await app1.DisposeAsync();
        }

        // Boot 2: cold restart on same SQLite DB -> verify persisted config & edited Worldbook lore survived!
        WebApplication app2 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app2.StartAsync();
        try
        {
            string baseUrl = app2.Urls.First();
            string token = app2.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var reloadedCfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            Assert.Equal("deepseek-chat", reloadedCfg.Model.PreCortexModel);
            Assert.Equal("deepseek-v4-flash-planner", reloadedCfg.Model.PlannerModel);
            Assert.Equal(["200000001", "200000002"], reloadedCfg.OneBot.IgnoredUserIds);
            Assert.Equal(8, reloadedCfg.OneBot.GroupUnmentionedMinUnread);
            Assert.Equal(150.0, reloadedCfg.OneBot.GroupUnmentionedCooldownSeconds);
            Assert.Equal(2, reloadedCfg.Proactive.DailyLimit);
            Assert.Equal(1, reloadedCfg.Memory.MaxTaboosInPrompt);
            Assert.Equal(5, reloadedCfg.Memory.MaxGroupAirLessons);
            Assert.Equal(3, reloadedCfg.Memory.MaxPrivateAirLessons);

            // Verify 6D calibration survived cold restart!
            using var compAfterRestart = JsonDocument.Parse(await client.GetStringAsync($"/api/admin/companion/{sessionId}"));
            Assert.InRange(compAfterRestart.RootElement.GetProperty("projectedState").GetProperty("warmth").GetDouble(), 84.0, 85.0);
            Assert.InRange(compAfterRestart.RootElement.GetProperty("projectedState").GetProperty("energy").GetDouble(), 61.5, 62.5);

            using var cepackDoc = JsonDocument.Parse(await client.GetStringAsync("/api/admin/cepack/chihiro"));
            bool foundLore = cepackDoc.RootElement.GetProperty("loreEntries").EnumerateArray()
                .Any(e => e.GetProperty("entryId").GetString() == "wb_test_admin" &&
                          e.GetProperty("scope").GetString() == "private");
            Assert.True(foundLore, "Expected edited Worldbook lore entry to persist across restart.");
        }
        finally
        {
            await app2.StopAsync();
            await app2.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReviewFixes_PlannerModelOverride_FailClosedMalformedJson_SelfGuardStats_GetMsgImageRecovery_AndLedgerCaps()
    {
        using var dir = new TempWorkspaceDir("maibot_review_fixes");
        var clock = new MutableTestClock(Afternoon1648Cst);
        var spyGw = new CapturingGateway("看到图里的小猫啦。");

        var db = new SqliteSingleWriterActor(dir.FilePath("review.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenizer = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenizer);
        var metered = new UsageMeteringModelGateway(spyGw, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-chat");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);

        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions { DatabasePath = dir.FilePath("review.db") };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            EnableCloudPlanner = true,
            EnableVision = true,
            RecentImageWindowSeconds = 30.0
        };

        // Planner configured with distinct model override vs PreCortexModel ("deepseek-chat")
        var cloudPlanner = new CloudGroupAirPlanner(metered, clock, "deepseek-v4-flash-planner", "千寻");
        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        var oneBot = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);

        try
        {
            // 1. Planner passes explicit ModelOverride & meters under PlannerModel (not PreCortexModel)
            spyGw.NextPreCortexJson = """{"action":"wait","reason":"游戏攻略"}""";
            GroupPlannerDecision? dec1 = await cloudPlanner.DecideAsync(
                [new GroupPlannerWindowItem("1", "群友甲", "千寻带什么遗器", null, false, false)]);
            Assert.NotNull(dec1);
            Assert.False(dec1!.ShouldReply);
            Assert.Equal("deepseek-v4-flash-planner", spyGw.LastPreCortexPrompt!.ModelOverride);
            LlmUsageSummary usage = metered.GetUsageSummary(24);
            Assert.Contains(usage.ByModel, m => m.ModelName == "deepseek-v4-flash-planner");

            // 2. Planner fails closed on empty/unknown action JSON (never returns null that could fail-open on soft alias mention)
            spyGw.NextPreCortexJson = """{"action":"ignore"}""";
            GroupPlannerDecision? decUnknown = await cloudPlanner.DecideAsync(
                [new GroupPlannerWindowItem("2", "群友乙", "千寻词条", null, false, false)]);
            Assert.NotNull(decUnknown);
            Assert.False(decUnknown!.ShouldReply);
            Assert.Equal("cloud_planner_unknown_action_wait", decUnknown.Reason);

            // 3. Planner self-guard does NOT double-count ReplyCount + WaitCount
            var beforeStats = cloudPlanner.GetStats();
            spyGw.NextPreCortexJson = """{"action":"reply","msg_id":"m1","reason":"self"}""";
            GroupPlannerDecision? decSelf = await cloudPlanner.DecideAsync(
                [new GroupPlannerWindowItem("3", "千寻", "早安", null, false, true)]);
            Assert.NotNull(decSelf);
            Assert.False(decSelf!.ShouldReply);
            Assert.Equal("cloud_planner_self_guard", decSelf.Reason);
            var afterStats = cloudPlanner.GetStats();
            Assert.Equal(beforeStats.ReplyCount, afterStats.ReplyCount);
            Assert.Equal(beforeStats.WaitCount + 1, afterStats.WaitCount);

            // 4. Ledger dynamic caps (MaxTaboosInPrompt / MaxGroupAirLessons) actively govern SelectActiveForPrompt
            var sess = await sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));
            uint head = sess.HeadNodeId;
            for (int i = 1; i <= 5; i++)
            {
                var p = await ledger.ProposeAirLessonAsync(head, $"群聊规则_{i}", "group", "test", clock.CurrentWallUnixSeconds + i);
                await ledger.ApproveAirLessonAsync(head, p.LogicalKey, maxGroup: 6, now: clock.CurrentWallUnixSeconds + i);
            }
            ledger.UpdatePromptLimits(maxTaboos: 1, maxGroupAirLessons: 2, maxPrivateAirLessons: 1);
            ActiveLedgerSelection sel = ledger.SelectActiveForPrompt(head, ChannelScope.SocialGroup, clock.CurrentWallUnixSeconds + 10);
            Assert.Equal(2, sel.AirLessons.Count);

            // 5. Quoted image recovery via get_msg fallback when message_id predates service restart
            oneBot.CustomGetMsgFetcher = (msgId, _) =>
            {
                if (msgId != "pre_restart_999") return Task.FromResult<JsonElement?>(null);
                using var doc = JsonDocument.Parse("""
                    {
                      "status": "ok",
                      "data": {
                        "message_id": "pre_restart_999",
                        "message": [{"type":"image","data":{"url":"https://multimedia.nt.qq.com.cn/older_cat.png"}}]
                      }
                    }
                    """);
                return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
            };
            using var quotePreRestart = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 20001,
                  "sender": { "card": "示例用户" },
                  "message": [
                    {"type":"reply","data":{"id":"pre_restart_999"}},
                    {"type":"at","data":{"qq":"900000001"}},
                    {"type":"text","data":{"text":"帮我看看这张老图"}}
                  ]
                }
                """);
            OneBotProcessingResult recoveredRes = await oneBot.ProcessInboundEventAsync(quotePreRestart.RootElement);
            Assert.False(recoveredRes.ActiveSilence);
            Assert.NotNull(spyGw.LastStagePayload!.ImageUrls);
            Assert.Contains("https://multimedia.nt.qq.com.cn/older_cat.png", spyGw.LastStagePayload.ImageUrls!);

            // 6. RecentImageWindowSeconds = 30s strictly honored for same sender (45s later -> expired!)
            using var freshImg = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 20002,
                  "sender": { "card": "示例用户" },
                  "message": [{"type":"image","data":{"url":"https://multimedia.nt.qq.com.cn/short_window.png"}}]
                }
                """);
            await oneBot.ProcessInboundEventAsync(freshImg.RootElement);
            clock.Advance(45);
            using var expiredFollowup = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000001,
                  "user_id": 100000001,
                  "message_id": 20003,
                  "sender": { "card": "示例用户" },
                  "message": [
                    {"type":"at","data":{"qq":"900000001"}},
                    {"type":"text","data":{"text":"上面那张图怎么样"}}
                  ]
                }
                """);
            await oneBot.ProcessInboundEventAsync(expiredFollowup.RootElement);
            Assert.Null(spyGw.LastStagePayload!.ImageUrls);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task AirCalibration_PlannerTemperature_SingleFollowUpWindow_AndNoSecondaryAirGateVeto()
    {
        using var dir = new TempWorkspaceDir("maibot_air_calibration");
        var clock = new MutableTestClock(Afternoon1648Cst);
        var spyGw = new CapturingGateway("那确实挺香的，我也想去试试。");

        var db = new SqliteSingleWriterActor(dir.FilePath("cal.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenizer = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenizer);
        var metered = new UsageMeteringModelGateway(spyGw, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);

        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate(cooldownSeconds: 90.0, speakThreshold: 0.85);
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions { DatabasePath = dir.FilePath("cal.db") };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            BotAliases = ["千寻", "小寻"],
            DebounceWindowMs = 0,
            GroupBurstWindowSeconds = 60.0,
            GroupBurstMaxReplies = 3,
            GroupUnmentionedCooldownSeconds = 90.0,
            GroupUnmentionedMinUnread = 5,
            GroupFollowUpWindowSeconds = 45.0,
            EnableCloudPlanner = true
        };

        var cloudPlanner = new CloudGroupAirPlanner(metered, clock, "deepseek-v4-flash", "千寻", temperature: 0.42f);
        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        var oneBot = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);

        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        try
        {
            // 1. Direct @bot reply opens a fresh 45s single-follow-up window (even when airGate threshold is 0.85!)
            using var directAt = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 777001,
                  "message_id": 30001,
                  "sender": { "card": "群友甲" },
                  "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"中午吃什么呀"}}]
                }
                """);
            OneBotProcessingResult r1 = await oneBot.ProcessInboundEventAsync(directAt.RootElement);
            Assert.False(r1.ActiveSilence);
            Assert.Single(sent);

            // 2. 15s later (inside 45s follow-up window < 90s cooldown, unread=1 < 5): reaches Planner with Temp=0.42, MaxTokens=128 and replies ONCE
            clock.Advance(15);
            spyGw.NextPreCortexJson = """{"action":"reply","msg_id":"latest","reason":"群友顺着话题接话"}""";
            using var followUp1 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 777001,
                  "message_id": 30002,
                  "sender": { "card": "群友甲" },
                  "message": [{"type":"text","data":{"text":"打算去吃麻辣香锅"}}]
                }
                """);
            OneBotProcessingResult r2 = await oneBot.ProcessInboundEventAsync(followUp1.RootElement);
            Assert.False(r2.ActiveSilence);
            Assert.Equal(1, spyGw.PreCortexCalls);
            Assert.Equal(0.42f, spyGw.LastPreCortexPrompt!.Temperature);
            Assert.Equal(128, spyGw.LastPreCortexPrompt.MaxTokens);
            Assert.Equal(2, sent.Count);

            // 3. 10s later (follow-up slot already consumed): MUST be blocked by unmentioned_cooldown with 0 extra Planner calls (no snowball!)
            clock.Advance(10);
            using var followUp2 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 777002,
                  "message_id": 30003,
                  "sender": { "card": "群友乙" },
                  "message": [{"type":"text","data":{"text":"微辣还是中辣"}}]
                }
                """);
            OneBotProcessingResult r3 = await oneBot.ProcessInboundEventAsync(followUp2.RootElement);
            Assert.True(r3.ActiveSilence);
            Assert.Equal("unmentioned_cooldown", r3.BlockReason);
            Assert.Equal(1, spyGw.PreCortexCalls);

            // 4. Soft-alias mention quoting another message -> Planner approves (with updated Temp=0.55) -> NOT vetoed by GroupAirReadingGate!
            clock.Advance(100);
            cloudPlanner.UpdateRuntimeSettings(temperature: 0.55f);
            Assert.Equal(0.55f, cloudPlanner.GetStats().Temperature);
            spyGw.NextPreCortexJson = """{"action":"reply","msg_id":"latest","reason":"群友点名询问小寻"}""";
            using var quotedSoftAlias = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 777003,
                  "message_id": 30004,
                  "sender": { "card": "群友丙" },
                  "message": [
                    {"type":"reply","data":{"id":"30002"}},
                    {"type":"text","data":{"text":"小寻觉得微辣怎么样"}}
                  ]
                }
                """);
            OneBotProcessingResult r4 = await oneBot.ProcessInboundEventAsync(quotedSoftAlias.RootElement);
            Assert.False(r4.ActiveSilence);
            Assert.Equal(2, spyGw.PreCortexCalls);
            Assert.Equal(0.55f, spyGw.LastPreCortexPrompt!.Temperature);
            Assert.Equal(3, sent.Count);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdminConsole_PersistsPlannerTemperature_AndCepackRoutines_AcrossRestart()
    {
        using var dir = new TempWorkspaceDir("maibot_admin_routines");
        string dbPath = dir.FilePath("routines.db");
        string keyPath = dir.FilePath("dpo.key");
        string contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");

        // Boot 1: update PlannerTemperature and Cepack RoutineAffordances, test export endpoint
        WebApplication app1 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}",
                "--planner-temperature=0.38"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app1.StartAsync();
        try
        {
            string baseUrl = app1.Urls.First();
            string token = app1.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var initialCfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            Assert.Equal(0.38f, initialCfg.Model.PlannerTemperature, 2);

            var updatedCfg = initialCfg with
            {
                Model = initialCfg.Model with { PlannerTemperature = 0.48f },
                OneBot = initialCfg.OneBot with { GroupFollowUpWindowSeconds = 45.0, GroupUnmentionedCooldownSeconds = 90.0 }
            };
            using var putCfgResp = await client.PutAsJsonAsync("/api/admin/config", updatedCfg, JsonOpts);
            putCfgResp.EnsureSuccessStatusCode();

            // Seed default chihiro package by reading /api/admin/cepack/chihiro (first create session or ensure default exists)
            using var createResp = await client.PostAsJsonAsync("/api/session/create", new CreateSessionRequest("chihiro", EngineMode.Companion), JsonOpts);
            createResp.EnsureSuccessStatusCode();

            var routinesPayload = new AdminCepackRoutinesRequest(
            [
                new RoutineAffordanceSpec("rt_morning_1", "any", "morning", "书页间夹着的干花压平了，晨光正落在亚麻书签边。"),
                new RoutineAffordanceSpec("rt_morning_2", "any", "morning", "窗台小陶壶刚温好热牛奶，玻璃杯壁蒙着薄雾123。"),
                new RoutineAffordanceSpec("rt_evening_1", "any", "evening", "傍晚把晒过的绒毯收进屋里，灯盏刚点亮暖光。")
            ]);
            using var putRtResp = await client.PutAsJsonAsync("/api/admin/cepack/chihiro/routines", routinesPayload, JsonOpts);
            putRtResp.EnsureSuccessStatusCode();

            using var exportResp = await client.GetAsync("/api/admin/cepack/chihiro/export");
            exportResp.EnsureSuccessStatusCode();
            byte[] cepackBytes = await exportResp.Content.ReadAsByteArrayAsync();
            Assert.True(cepackBytes.Length > 100);
        }
        finally
        {
            await app1.StopAsync();
            await app1.DisposeAsync();
        }

        // Boot 2: cold restart -> verify PlannerTemperature and sanitized routines survived!
        WebApplication app2 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app2.StartAsync();
        try
        {
            string baseUrl = app2.Urls.First();
            string token = app2.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var reloadedCfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            Assert.Equal(0.48f, reloadedCfg.Model.PlannerTemperature, 2);
            Assert.Equal(45.0, reloadedCfg.OneBot.GroupFollowUpWindowSeconds);
            Assert.Equal(90.0, reloadedCfg.OneBot.GroupUnmentionedCooldownSeconds);

            using var cepackDoc = JsonDocument.Parse(await client.GetStringAsync("/api/admin/cepack/chihiro"));
            var routines = cepackDoc.RootElement.GetProperty("routineAffordances").EnumerateArray().ToArray();
            Assert.Equal(3, routines.Length);
            Assert.DoesNotContain("123", routines[1].GetProperty("residueText").GetString());
        }
        finally
        {
            await app2.StopAsync();
            await app2.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContextExpansion_Verbatim120_BoundedEpochs_Planner28Timestamps_Hydration_Quotes_TimeGaps_AndMultiTurnLore()
    {
        // 1. StageAssembler: Companion custom W_max=120 keeps 80 msgs verbatim; 420 msgs stay bounded in Tier-1a
        var assembler = new StageAssembler(new CompositeTokenCounter());
        static ImmutableArray<CanonicalMessage> MakeHist(int n) =>
            [.. Enumerable.Range(1, n).Select(i => new CanonicalMessage("user", $"[群友] 第{i}条消息内容测试"))];

        StageAssemblyResult res80 = assembler.Assemble(new StageAssemblyInput(
            "s_ctx", "chihiro", null, EngineMode.Companion, false,
            "world", "actor", string.Empty, MakeHist(80), "最新一条",
            CustomWMax: 120, CustomEvictionBlockN: 24, MaxTier1aEpochBlocks: 10));
        Assert.Equal(0, res80.EvictedMessageCount);
        Assert.Equal(80, res80.TrimmedHistoryAfterRollover.Length);

        StageAssemblyResult res420 = assembler.Assemble(new StageAssemblyInput(
            "s_ctx2", "chihiro", null, EngineMode.Companion, false,
            "world", "actor", string.Empty, MakeHist(420), "最新一条",
            CustomWMax: 120, CustomEvictionBlockN: 24, MaxTier1aEpochBlocks: 10));
        int epochLineCount = res420.Payload.Tier1aEpochLedgerBytes
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Length;
        Assert.InRange(epochLineCount, 1, 13);
        Assert.InRange(res420.TrimmedHistoryAfterRollover.Length, 96, 119);

        // 2. End-to-end OneBot + Planner(28) + 180-char quotes + get_msg quote recovery + 10m time gap + multi-turn lore + startup hydration
        using var dir = new TempWorkspaceDir("maibot_ctx_expansion");
        var clock = new MutableTestClock(Afternoon1648Cst);
        var spyGw = new CapturingGateway("青石市集的蜂蜜面包确实香。");

        var db = new SqliteSingleWriterActor(dir.FilePath("ctx.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        // Register a chihiro package with a group lore entry keyed on "青石市集"
        var samplePkg = new CompiledCepack(
            "chihiro",
            "千寻 (Chihiro)",
            CepackCompiler.FormatVersion,
            "world",
            "actor",
            [new LorebookEntry("lore_market", ["青石市集"], "青石市集东角的烘焙摊傍晚会烤出蜂蜜麦香面包。", false, false, 10, "group")],
            ImmutableArray<RegexScriptEntry>.Empty,
            new CepackDriverCatalog(
                "chihiro",
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
                StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
                ImmutableArray<RoutineAffordanceSpec>.Empty,
                ImmutableArray<StoryletSpec>.Empty,
                ImmutableArray<CognitiveRp.Kernel.Abstractions.Evolution.ArcPhaseDefinition>.Empty),
            ImmutableDictionary<string, byte[]>.Empty,
            ImmutableDictionary<string, byte[]>.Empty,
            ImmutableArray<string>.Empty);
        await cepackStore.PersistPackageAsync(samplePkg, "chihiro.cepack", clock.CurrentWallUnixSeconds);

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenizer = new CompositeTokenCounter();
        var metered = new UsageMeteringModelGateway(spyGw, db, clock, "deepseek", "deepseek-v4-flash", "deepseek-v4-flash");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);
        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, metered);
        var wbOpts = new WorkbenchOptions
        {
            DatabasePath = dir.FilePath("ctx.db"),
            PlannerMaxWindowSize = 28,
            CompanionHistoryWindow = 120,
            CompanionMaxRetainedEpochs = 10
        };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, metered, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        var obOpts = new OneBotOptions


        {


            BotQqId = "900000001",


            OwnerQqId = "100000001",
            DefaultCharacterId = "chihiro",
            DebounceWindowMs = 0,
            GroupUnmentionedCooldownSeconds = 90.0,
            GroupUnmentionedMinUnread = 20,
            GroupFollowUpWindowSeconds = 0.0,
            EnableCloudPlanner = true
        };
        var cloudPlanner = new CloudGroupAirPlanner(metered, clock, "deepseek-v4-flash", "千寻", temperature: 0.42f, maxWindowSize: 28);
        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        var oneBot = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);

        var sent = new List<OneBotOutboundAction>();
        oneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };
        oneBot.CustomGetMsgFetcher = (msgId, _) =>
        {
            if (msgId != "old_pre_restart_77") return Task.FromResult<JsonElement?>(null);
            using var doc = JsonDocument.Parse("""
                {
                  "status": "ok",
                  "data": {
                    "message_id": "old_pre_restart_77",
                    "sender": { "card": "老群友" },
                    "message": [{"type":"text","data":{"text":"重启前那条超过五十个字的详细上下文消息用来验证引用文本不会丢失也不会被截成半截"}}]
                  }
                }
                """);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        };

        try
        {
            // Send 18 silent messages (including one >90-char message and one mentioning 青石市集)
            string longMsg = "这是一条超过九十个字的详细群聊消息内容，前半段讲今天降温风很大，后半段专门提到青石市集新出炉的蜂蜜麦香面包尾巴部分也要完整保留下来。";
            using (var m1 = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                post_type = "message",
                message_type = "group",
                group_id = 700000002,
                user_id = 88001,
                message_id = 50001,
                sender = new { card = "群友甲" },
                message = new object[] { new { type = "text", data = new { text = longMsg } } }
            })))
            {
                await oneBot.ProcessInboundEventAsync(m1.RootElement);
            }

            // Message 2 quotes message 50001 -> verify full >48 char excerpt preserved!
            using (var m2 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 88002,
                  "message_id": 50002,
                  "sender": { "card": "群友乙" },
                  "message": [{"type":"reply","data":{"id":"50001"}},{"type":"text","data":{"text":"我也想买"}}]
                }
                """))
            {
                await oneBot.ProcessInboundEventAsync(m2.RootElement);
            }

            // Message 3 quotes pre-restart message old_pre_restart_77 -> recovered via CustomGetMsgFetcher!
            using (var m3 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 88003,
                  "message_id": 50003,
                  "sender": { "card": "群友丙" },
                  "message": [{"type":"reply","data":{"id":"old_pre_restart_77"}},{"type":"text","data":{"text":"确实如此"}}]
                }
                """))
            {
                await oneBot.ProcessInboundEventAsync(m3.RootElement);
            }

            for (int k = 4; k <= 19; k++)
            {
                clock.Advance(5);
                string body = k == 18 ? "刚才听说青石市集今晚有热面包" : $"日常闲聊第{k}句";
                using var mk = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    post_type = "message",
                    message_type = "group",
                    group_id = 700000002,
                    user_id = 88000 + k,
                    message_id = 50000 + k,
                    sender = new { card = $"群友{k}" },
                    message = new object[] { new { type = "text", data = new { text = body } } }
                }));
                await oneBot.ProcessInboundEventAsync(mk.RootElement);
            }

            // Advance 10 minutes (600s) before message 20 ("真的吗") so:
            // - unread reaches 20 -> wakes CloudGroupAirPlanner with 20 messages (>16!) and [mX HH:mm] timestamps
            // - Planner returns reply to "latest" -> [本次回应焦点] STILL binds "您" to 群友20!
            // - Tier1bHistory contains a 10-minute gap marker AND multi-turn Worldbook lore matches "青石市集" from m18!
            clock.Advance(600);
            spyGw.NextPreCortexJson = """{"action":"reply","msg_id":"latest","reason":"顺口接话"}""";
            using var m20 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 88020,
                  "message_id": 50020,
                  "sender": { "card": "群友20" },
                  "message": [{"type":"text","data":{"text":"真的吗"}}]
                }
                """);
            OneBotProcessingResult r20 = await oneBot.ProcessInboundEventAsync(m20.RootElement);
            Assert.False(r20.ActiveSilence);
            Assert.Equal(1, spyGw.PreCortexCalls);
            Assert.Contains("[m20 16:59]", spyGw.LastPreCortexPrompt!.UserPayload);
            Assert.Contains("蜂蜜麦香面包尾巴部分也要完整保留下来", spyGw.LastPreCortexPrompt.UserPayload);
            Assert.Contains("重启前那条超过五十个字的详细上下文消息", spyGw.LastPreCortexPrompt.UserPayload);

            // Replyer StagePayload assertions
            Assert.NotNull(spyGw.LastStagePayload);
            Assert.Contains("[本次回应焦点]", spyGw.LastStagePayload!.Tier2EphemeralTailStage);
            Assert.Contains("「您」只指「群友20」", spyGw.LastStagePayload.Tier2EphemeralTailStage);
            Assert.Contains("青石市集东角的烘焙摊", spyGw.LastStagePayload.Tier2EphemeralTailStage);
            Assert.True(spyGw.LastStagePayload.Tier1bHistory.Length >= 19);

            // Send one more turn after another 6-minute gap to verify time-gap marker appears inside Tier1bHistory
            clock.Advance(360);
            using var m21 = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "group",
                  "group_id": 700000002,
                  "user_id": 88021,
                  "message_id": 50021,
                  "sender": { "card": "群友21" },
                  "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"还在吗"}}]
                }
                """);
            await oneBot.ProcessInboundEventAsync(m21.RootElement);
            Assert.Contains(spyGw.LastStagePayload.Tier1bHistory, msg => msg.Content.Contains("距上条", StringComparison.Ordinal));

            // Simulate restart: new OneBotGatewayService loads channel map -> immediately hydrates group window from SQLite DAG!
            var oneBotRestarted = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, cloudPlanner);
            await oneBotRestarted.LoadChannelMapFromDbAsync();
            OneBotChannelRuntimeInfo grpInfo = Assert.Single(oneBotRestarted.GetChannelRuntimeInfos(), c => c.ChannelKey == "group:700000002");
            Assert.True(grpInfo.WindowSize >= 20, $"Expected hydrated group window >= 20 after restart, got {grpInfo.WindowSize}.");
            Assert.True(grpInfo.LastBotReplyWallTs > 0.0);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdminConsole_PersistsExpandedContextLimits_AcrossRestart()
    {
        using var dir = new TempWorkspaceDir("maibot_admin_ctx_limits");
        string dbPath = dir.FilePath("ctx_limits.db");
        string keyPath = dir.FilePath("dpo.key");
        string contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");

        WebApplication app1 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}",
                "--planner-window=28",
                "--companion-history-window=120",
                "--companion-max-epochs=10"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app1.StartAsync();
        try
        {
            string baseUrl = app1.Urls.First();
            string token = app1.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var initCfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            Assert.Equal(28, initCfg.Model.PlannerMaxWindowSize);
            Assert.Equal(120, initCfg.Model.CompanionHistoryWindow);
            Assert.Equal(10, initCfg.Model.CompanionMaxRetainedEpochs);

            var nextCfg = initCfg with
            {
                Model = initCfg.Model with
                {
                    PlannerMaxWindowSize = 32,
                    CompanionHistoryWindow = 144,
                    CompanionMaxRetainedEpochs = 8
                }
            };
            using var putResp = await client.PutAsJsonAsync("/api/admin/config", nextCfg, JsonOpts);
            putResp.EnsureSuccessStatusCode();
        }
        finally
        {
            await app1.StopAsync();
            await app1.DisposeAsync();
        }

        WebApplication app2 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dbPath}",
                $"--dpo-key={keyPath}"
            ],
            o => o.CustomClock = new MutableTestClock(Afternoon1648Cst));
        await app2.StartAsync();
        try
        {
            string baseUrl = app2.Urls.First();
            string token = app2.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var reloadedCfg = (await client.GetFromJsonAsync<EngineRuntimeConfig>("/api/admin/config", JsonOpts))!;
            Assert.Equal(32, reloadedCfg.Model.PlannerMaxWindowSize);
            Assert.Equal(144, reloadedCfg.Model.CompanionHistoryWindow);
            Assert.Equal(8, reloadedCfg.Model.CompanionMaxRetainedEpochs);
        }
        finally
        {
            await app2.StopAsync();
            await app2.DisposeAsync();
        }
    }

    private sealed class CapturingGateway(string replyText) : IModelGateway
    {
        public int StreamCalls { get; private set; }
        public int PreCortexCalls { get; private set; }
        public StagePayload? LastStagePayload { get; private set; }
        public PreCortexPrompt? LastPreCortexPrompt { get; private set; }
        public string NextPreCortexJson { get; set; } = """{"action":"wait","reason":"default"}""";

        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload stage,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            StreamCalls++;
            LastStagePayload = stage;
            await Task.Yield();
            yield return new ActorStreamChunk(
                DeltaText: replyText,
                IsCompleted: true,
                PromptTokens: 260,
                CachedPromptTokens: 200,
                CompletionTokens: 20,
                FinishReason: "stop",
                ResolvedModelName: "deepseek-v4-flash");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
        {
            PreCortexCalls++;
            LastPreCortexPrompt = prompt;
            return Task.FromResult(NextPreCortexJson);
        }

        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.Deserialize<TSchema>(NextPreCortexJson)!);

        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
