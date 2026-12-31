using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Evolution;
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
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.ModelGateway.Multimodal;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector;
using CognitiveRp.Workbench;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CognitiveRp.UnitTests.OneBot;

public sealed class OneBotMaiBotReplacementTests
{
    private const double BaseWallTs = 1_760_000_000.0;

    // -----------------------------------------------------------------
    // 1. CQ-code & array segment parsing + emoji/bracket/2-bubble format
    // -----------------------------------------------------------------
    [Fact]
    public void CqNormalizer_ParsesArrayAndCqString_AndFormatsCleanTwoBubbles()
    {
        using var arrDoc = JsonDocument.Parse("""
            [
              {"type":"reply","data":{"id":"msg_100"}},
              {"type":"at","data":{"qq":"900000001","name":"千寻"}},
              {"type":"text","data":{"text":"今晚去青石市集吗？"}}
            ]
            """);

        NormalizedOneBotMessage parsedArr = CqMessageNormalizer.Normalize(
            arrDoc.RootElement,
            rawMessageFallback: null,
            botQqId: "900000001",
            botAliases: ["千寻", "小寻"],
            lookupReplyExcerpt: id => id == "msg_100" ? "主人: 今晚有空吗" : null);

        Assert.True(parsedArr.MentionsBot);
        Assert.False(parsedArr.MentionsOther);
        Assert.False(parsedArr.IsMediaOnly);
        Assert.Equal("msg_100", parsedArr.ReplyToMessageId);
        Assert.Contains("[引用: 主人: 今晚有空吗]", parsedArr.PlainText);
        Assert.Contains("今晚去青石市集吗", parsedArr.PlainText);

        NormalizedOneBotMessage mediaOnly = CqMessageNormalizer.NormalizeCqString(
            "[CQ:image,file=cat.png][CQ:face,id=12]",
            botQqId: "900000001");
        Assert.True(mediaOnly.IsMediaOnly);
        Assert.False(mediaOnly.MentionsBot);

        NormalizedOneBotMessage mentionOther = CqMessageNormalizer.NormalizeCqString(
            "[CQ:at,qq=999888] 明天一起打本吗",
            botQqId: "900000001");
        Assert.False(mentionOther.MentionsBot);
        Assert.True(mentionOther.MentionsOther);

        string messyReply = "『内心不要慌』 （轻笑一声）阁下稍等🌸✨\n我先把毛线收进篮子里，顺便给您倒杯温茶😊\n今晚的风有点凉，出门记得添件披肩。";
        IReadOnlyList<string> bubbles = CqMessageNormalizer.FormatOutboundBubbles(
            messyReply,
            maxBubbles: 2,
            stripStageBrackets: true);

        Assert.Equal(2, bubbles.Count);
        string joined = string.Join("\n", bubbles);
        Assert.DoesNotContain("『", joined);
        Assert.DoesNotContain("（轻笑一声）", joined);
        Assert.DoesNotContain("🌸", joined);
        Assert.DoesNotContain("😊", joined);
        Assert.Contains("阁下稍等", bubbles[0]);
    }

    // -----------------------------------------------------------------
    // 2. @千寻 public mention 200 + F1 0-LLM active silence short-circuit
    // -----------------------------------------------------------------
    [Fact]
    public async Task CompanionGroup_AllowsPublicAtMention_AndShortCircuitsUnmentionedSilenceWithZeroLlmCalls()
    {
        using var dir = new TempWorkspaceDir("maibot_silence");
        var clock = new MutableTestClock(BaseWallTs);
        var countingGateway = new CountingGateway("时候不早了，阁下也早些歇着吧。");
        await using var harness = await CreateHarnessAsync(dir, clock, countingGateway);

        SessionCreateResponse sess = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));

        // 2a. Bare @千寻 mention in group parses cleanly (no 422 whisper error) and invokes LLM
        TurnExecutionResult mentioned = await harness.Sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: sess.SessionId,
            PrimaryText: "@千寻 听说青石市集今天新来了几只小猫",
            ChannelScope: ChannelScope.SocialGroup,
            IsOwner: false));

        Assert.False(mentioned.ActiveSilence);
        Assert.Equal(1, countingGateway.StreamCallCount);
        Assert.Contains("歇着吧", mentioned.SharedText);

        // 2b. Unmentioned group chatter (F1) short-circuits BEFORE LLM (0 additional calls, 0 tokens)
        TurnExecutionResult silent = await harness.Sessions.ExecuteTurnNonStreamingAsync(new TurnSendRequest(
            SessionId: sess.SessionId,
            PrimaryText: "群友甲：昨晚的外卖也太难吃了吧",
            ChannelScope: ChannelScope.SocialGroup,
            IsOwner: false));

        Assert.True(silent.ActiveSilence);
        Assert.Equal("active_silence", silent.FinishReason);
        Assert.Equal(string.Empty, silent.SharedText);
        Assert.Equal(1, countingGateway.StreamCallCount); // Still 1! Zero LLM call for F1
        Assert.NotNull(silent.Telemetry);
        Assert.Equal(0, silent.Telemetry!.PromptTokens);
        Assert.Equal(0, silent.Telemetry.CompletionTokens);

        // 2c. NarrativeRp mode still fails closed on unknown whisper "@Ghost: secret"
        SessionCreateResponse theatre = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.NarrativeRp));
        (bool parseFailed, TurnParseResponse? parseResp) = await harness.Sessions.ValidateBeforeStreamAsync(new TurnSendRequest(
            SessionId: theatre.SessionId,
            PrimaryText: "@不存在的路人: 偷偷告诉你一件事"));
        Assert.True(parseFailed);
        Assert.NotNull(parseResp);
        Assert.True(parseResp!.RequiresUserConfirmation);
    }

    // -----------------------------------------------------------------
    // 3. Companion seed filtering (no Theatre Beliefs/Clocks leak, clean baseline)
    // -----------------------------------------------------------------
    [Fact]
    public async Task ChihiroCepack_CompanionExcludesTheatreBeliefsAndClocks_AndHasZeroPreTriggeredPromises()
    {
        using var dir = new TempWorkspaceDir("maibot_seeds");
        var clock = new MutableTestClock(BaseWallTs);
        await using var harness = await CreateHarnessAsync(dir, clock, new CountingGateway("嗯，我在听。"));

        string cepackPath = Path.Combine(TestRepoLocator.FindRepoRoot(), "examples", "chihiro_sample.cepack");
        Assert.True(File.Exists(cepackPath), $"Expected chihiro_sample.cepack at {cepackPath}");
        await harness.Sessions.ImportCepackAsync("chihiro_sample.cepack", await File.ReadAllBytesAsync(cepackPath));

        SessionCreateResponse companion = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));
        SessionCreateResponse theatre = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.NarrativeRp));

        var compBeliefs = harness.DagStore.GetVisible<DyadicBeliefFrameRow>(companion.HeadNodeId);
        var compClocks = harness.DagStore.GetVisible<OffScreenClockRow>(companion.HeadNodeId);
        var compLedgers = harness.DagStore.GetVisible<ProspectiveLedgerRow>(companion.HeadNodeId);

        Assert.Empty(compBeliefs);
        Assert.Empty(compClocks);
        Assert.DoesNotContain(compLedgers, l => l.EntryKind == CompanionLedgerService.KindPromise);
        Assert.DoesNotContain(compLedgers, l => l.EntryKind == CompanionLedgerService.KindNudge);

        var theatreBeliefs = harness.DagStore.GetVisible<DyadicBeliefFrameRow>(theatre.HeadNodeId);
        var theatreClocks = harness.DagStore.GetVisible<OffScreenClockRow>(theatre.HeadNodeId);
        Assert.NotEmpty(theatreBeliefs);
        Assert.NotEmpty(theatreClocks);
    }

    // -----------------------------------------------------------------
    // 4. Owner vs non-owner /soul & /ledger command routing
    // -----------------------------------------------------------------
    [Fact]
    public async Task CommandRouter_EnforcesOwnerGuard_AndExecutesSoulAndLedgerCommands()
    {
        using var dir = new TempWorkspaceDir("maibot_cmds");
        var clock = new MutableTestClock(BaseWallTs);
        await using var harness = await CreateHarnessAsync(dir, clock, new CountingGateway("好的。"));

        SessionCreateResponse sess = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));

        // Non-owner rejected
        CommandRouteResult deniedSoul = await harness.CommandRouter.TryExecuteAsync(
            "/soul status", "111222333", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(deniedSoul.IsCommand);
        Assert.False(deniedSoul.Authorized);
        Assert.Contains("只有主人", deniedSoul.ReplyText);

        CommandRouteResult deniedLedger = await harness.CommandRouter.TryExecuteAsync(
            "/ledger promise 帮我买咖啡", "111222333", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(deniedLedger.IsCommand);
        Assert.False(deniedLedger.Authorized);

        // Owner /soul status, set, preview, sleep
        CommandRouteResult status = await harness.CommandRouter.TryExecuteAsync(
            "/soul status", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(status.Authorized);
        Assert.Contains("亲近", status.ReplyText);

        CommandRouteResult setWarmth = await harness.CommandRouter.TryExecuteAsync(
            "/soul set 温度 82", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(setWarmth.Authorized);
        Assert.Contains("82.0", setWarmth.ReplyText);

        CommandRouteResult sleep = await harness.CommandRouter.TryExecuteAsync(
            "/soul sleep", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(sleep.Authorized);
        Assert.Contains("Sleep/读空气复盘完成", sleep.ReplyText);

        // Owner /ledger promise -> propose taboo -> verify unapproved not selected -> approve -> selected
        CommandRouteResult addPromise = await harness.CommandRouter.TryExecuteAsync(
            "/ledger promise 明天一起去青石市集 | 明晚", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(addPromise.Authorized);
        Assert.Contains("已记下约定", addPromise.ReplyText);

        CommandRouteResult proposeTaboo = await harness.CommandRouter.TryExecuteAsync(
            "/ledger propose 严禁说凡人 | 禁词", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(proposeTaboo.Authorized);
        Assert.Contains("pending_approval", proposeTaboo.ReplyText);

        var beforeApprove = harness.CompanionDriver.LedgerService.SelectActiveForPrompt(
            sess.HeadNodeId, ChannelScope.Private, clock.CurrentWallUnixSeconds);
        Assert.Empty(beforeApprove.Taboos);

        ProspectiveLedgerRow pendingRow = harness.DagStore.GetVisible<ProspectiveLedgerRow>(sess.HeadNodeId)
            .First(r => r.EntryKind == CompanionLedgerService.KindTaboo);
        CommandRouteResult approved = await harness.CommandRouter.TryExecuteAsync(
            $"/ledger approve {pendingRow.LogicalKey}", "100000001", sess.SessionId, sess.HeadNodeId, "chihiro");
        Assert.True(approved.Authorized);
        Assert.Contains("已批准生效", approved.ReplyText);

        var afterApprove = harness.CompanionDriver.LedgerService.SelectActiveForPrompt(
            sess.HeadNodeId, ChannelScope.Private, clock.CurrentWallUnixSeconds);
        Assert.Single(afterApprove.Taboos);
    }

    [Fact]
    public async Task CommandRouter_FailsClosedWhenOwnerUnset_AndShadowModeDoesNotMutateState()
    {
        // Unset owner must deny every command even when the sender id is empty or arbitrary.
        using var noOwnerDir = new TempWorkspaceDir("maibot_no_owner");
        var clock = new MutableTestClock(BaseWallTs);
        await using (var noOwnerHarness = await CreateHarnessAsync(
            noOwnerDir, clock, new CountingGateway("不应调用。"), configureOneBot: ob => ob.OwnerQqId = ""))
        {
            SessionCreateResponse sess = await noOwnerHarness.Sessions.CreateSessionAsync(new CreateSessionRequest(
                CharacterId: "chihiro", Mode: EngineMode.Companion));
            foreach (string sender in new[] { "", "100000001", "111222333" })
            {
                CommandRouteResult denied = await noOwnerHarness.CommandRouter.TryExecuteAsync(
                    "/soul set energy 28", sender, sess.SessionId, sess.HeadNodeId, "chihiro");
                Assert.True(denied.IsCommand);
                Assert.False(denied.Authorized);
                Assert.Equal("owner_only", denied.DeniedReason);
            }
            StateVector6D state = noOwnerHarness.CompanionDriver.GetOrCreateSessionEngine(sess.SessionId, "chihiro")
                .ProjectStateReadOnly(clock.CurrentWallUnixSeconds);
            Assert.NotEqual(28.0, state.Energy);
        }

        // Shadow mode suppresses outbound replies, and must not execute commands or mutate state.
        using var shadowDir = new TempWorkspaceDir("maibot_shadow_cmd");
        await using var shadowHarness = await CreateHarnessAsync(
            shadowDir, clock, new CountingGateway("不应调用。"), configureOneBot: ob => ob.ShadowReadOnlyMode = true);
        SessionCreateResponse shadowSess = await shadowHarness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro", Mode: EngineMode.Companion));
        var sent = new List<OneBotOutboundAction>();
        shadowHarness.OneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };
        double beforeEnergy = shadowHarness.CompanionDriver.GetOrCreateSessionEngine(shadowSess.SessionId, "chihiro")
            .ProjectStateReadOnly(clock.CurrentWallUnixSeconds).Energy;
        using var commandDoc = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "private",
              "message_id": 7001,
              "user_id": 100000001,
              "sender": {"nickname": "示例用户"},
              "message": [{"type":"text","data":{"text":"/soul set energy 28"}}]
            }
            """);
        OneBotProcessingResult shadowRes = await shadowHarness.OneBot.ProcessInboundEventAsync(commandDoc.RootElement);
        Assert.True(shadowRes.Handled);
        Assert.True(shadowRes.IsCommand);
        Assert.True(shadowRes.ShadowSuppressed);
        Assert.Equal("shadow_read_only", shadowRes.BlockReason);
        Assert.Empty(sent);
        Assert.Equal(beforeEnergy, shadowHarness.CompanionDriver.GetOrCreateSessionEngine(shadowSess.SessionId, "chihiro")
            .ProjectStateReadOnly(clock.CurrentWallUnixSeconds).Energy, precision: 3);
    }

    // -----------------------------------------------------------------
    // 5. End-to-end OneBot inbound + ShadowReadOnlyMode + 60s burst guard
    // -----------------------------------------------------------------
    [Fact]
    public async Task OneBotGateway_HandlesInboundMapping_ShadowReadOnly_AndGroupBurstLock()
    {
        using var dir = new TempWorkspaceDir("maibot_onebot");
        var clock = new MutableTestClock(BaseWallTs);
        var sentActions = new List<OneBotOutboundAction>();

        await using var harness = await CreateHarnessAsync(
            dir,
            clock,
            new CountingGateway("阁下晚安🌸\n记得早些休息。"),
            configureOneBot: ob =>
            {
                ob.ShadowReadOnlyMode = false;
                ob.GroupBurstMaxReplies = 2;
                ob.GroupBurstWindowSeconds = 60.0;
            });

        harness.OneBot.CustomOutboundSender = (act, _) =>
        {
            sentActions.Add(act);
            return Task.CompletedTask;
        };

        // Private owner message -> dispatches 2 clean emoji-free bubbles & persists channel map
        using var privDoc = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "private",
              "message_id": 1001,
              "user_id": 100000001,
              "sender": {"nickname": "示例用户"},
              "message": [{"type":"text","data":{"text":"千寻晚上好"}}]
            }
            """);
        OneBotProcessingResult privRes = await harness.OneBot.ProcessInboundEventAsync(privDoc.RootElement);
        Assert.True(privRes.Handled);
        Assert.False(privRes.ShadowSuppressed);
        Assert.Equal(2, privRes.OutboundBubbles.Count);
        Assert.Equal(2, sentActions.Count);
        Assert.All(sentActions, a => Assert.DoesNotContain("🌸", a.MessageText));

        // Group burst lock: 2 mentioned replies from group members succeed, 3rd within 60s is rate-limited;
        // Owner explicitly @mentioning bot remains exempt from group burst lock.
        sentActions.Clear();
        using var grpDoc = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "message_id": 2001,
              "group_id": 888888,
              "user_id": 999888,
              "sender": {"card": "群友甲"},
              "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"在吗"}}]
            }
            """);
        using var grpOwnerDoc = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "message_id": 2004,
              "group_id": 888888,
              "user_id": 100000001,
              "sender": {"card": "示例用户"},
              "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"小寻还在吗"}}]
            }
            """);
        OneBotProcessingResult g1 = await harness.OneBot.ProcessInboundEventAsync(grpDoc.RootElement);
        OneBotProcessingResult g2 = await harness.OneBot.ProcessInboundEventAsync(grpDoc.RootElement);
        OneBotProcessingResult g3 = await harness.OneBot.ProcessInboundEventAsync(grpDoc.RootElement);
        OneBotProcessingResult gOwner = await harness.OneBot.ProcessInboundEventAsync(grpOwnerDoc.RootElement);

        Assert.False(g1.BlockedByRateLimit);
        Assert.False(g2.BlockedByRateLimit);
        Assert.True(g3.BlockedByRateLimit);
        Assert.Equal("group_burst_lock_60s", g3.BlockReason);
        Assert.False(gOwner.BlockedByRateLimit);
        Assert.False(gOwner.ActiveSilence);

        // ShadowReadOnlyMode: runs cognition, writes onebot_audit_log, sends ZERO outbound actions
        using var shadowDir = new TempWorkspaceDir("maibot_shadow");
        var shadowSent = new List<OneBotOutboundAction>();
        await using var shadowHarness = await CreateHarnessAsync(
            shadowDir,
            clock,
            new CountingGateway("嗯，我记下了。"),
            configureOneBot: ob => ob.ShadowReadOnlyMode = true);
        shadowHarness.OneBot.CustomOutboundSender = (act, _) =>
        {
            shadowSent.Add(act);
            return Task.CompletedTask;
        };

        OneBotProcessingResult shadowRes = await shadowHarness.OneBot.ProcessInboundEventAsync(privDoc.RootElement);
        Assert.True(shadowRes.Handled);
        Assert.True(shadowRes.ShadowSuppressed);
        Assert.NotEmpty(shadowRes.OutboundBubbles);
        Assert.Empty(shadowSent);

        using var conn = shadowHarness.Db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM onebot_audit_log WHERE event_kind = 'shadow_reply';";
        long auditCount = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.Equal(1, auditCount);
    }

    // -----------------------------------------------------------------
    // 6. MaiBotLegacyMigrator (worldbook.toml + ember.db + soul_ledger.json)
    // -----------------------------------------------------------------
    [Fact]
    public async Task LegacyMigrator_ImportsWorldbookEmberAndSoulLedger_PreservingGates()
    {
        using var dir = new TempWorkspaceDir("maibot_migrate");
        var clock = new MutableTestClock(BaseWallTs);
        await using var harness = await CreateHarnessAsync(dir, clock, new CountingGateway("ok"));

        string cepackPath = Path.Combine(TestRepoLocator.FindRepoRoot(), "examples", "chihiro_sample.cepack");
        await harness.Sessions.ImportCepackAsync("chihiro_sample.cepack", await File.ReadAllBytesAsync(cepackPath));
        SessionCreateResponse sess = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));

        // Create legacy worldbook.toml
        string wbPath = dir.FilePath("worldbook.toml");
        await File.WriteAllTextAsync(wbPath, """
            [[entries]]
            id = "wb_milk_tea"
            keys = ["奶茶", "半糖"]
            content = "阁下喝奶茶喜欢半糖去冰。"

            [[entries]]
            id = "wb_styx_bell"
            keys = ["风铃", "窗沿"]
            content = "窗沿挂着一枚淡紫色小风铃。"
            """, Encoding.UTF8);

        // Create legacy ember.db
        string emberPath = dir.FilePath("ember.db");
        using (var ec = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = emberPath }.ToString()))
        {
            ec.Open();
            using var cmd = ec.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE ember_fragments (id INTEGER PRIMARY KEY, content TEXT, status TEXT, weight REAL);
                INSERT INTO ember_fragments (content, status, weight) VALUES ('下雨天一起在廊下躲过雨', 'active', 0.8);
                INSERT INTO ember_fragments (content, status, weight) VALUES ('已归档的旧噪音', 'archived', 0.2);
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        // Create legacy soul_ledger.json
        string ledgerPath = dir.FilePath("soul_ledger.json");
        await File.WriteAllTextAsync(ledgerPath, """
            {
              "version": 2,
              "promises": [
                {"id": 1, "person": "主人", "content": "周末一起逛市集", "due_hint": "周末", "status": "open"},
                {"id": 2, "person": "主人", "content": "已完成旧约定", "status": "done"}
              ],
              "nudges": [
                {"id": 3, "content": "问问今天睡得好不好", "min_gap_hours": 1.0, "status": "pending"}
              ],
              "taboos": [
                {"id": 4, "content": "待批避雷条", "reason": "review", "status": "pending_approval"},
                {"id": 5, "content": "已批避雷条", "reason": "owner", "status": "approved"},
                {"id": 6, "content": "被拒避雷条", "status": "rejected"}
              ],
              "air_lessons": [
                {"id": 7, "scope": "group", "content": "群里他人斗嘴时不硬插话", "status": "approved"},
                {"id": 8, "scope": "private", "content": "待批私聊经验", "status": "pending_approval"}
              ]
            }
            """, Encoding.UTF8);

        MaiBotMigrationResult res = await harness.Migrator.MigrateAsync(
            new MaiBotMigrationRequest(sess.SessionId, "chihiro", wbPath, emberPath, ledgerPath),
            sess.HeadNodeId);

        Assert.Equal(2, res.WorldbookEntriesImported);
        Assert.Equal(1, res.EmberFragmentsImported);
        Assert.Equal(1, res.PromisesImported);
        Assert.Equal(1, res.NudgesImported);
        Assert.Equal(1, res.TaboosPendingImported);
        Assert.Equal(1, res.TaboosApprovedImported);
        Assert.Equal(1, res.AirLessonsPendingImported);
        Assert.Equal(1, res.AirLessonsApprovedImported);

        CompiledCepack? updatedPkg = harness.CepackStore.GetPackage("chihiro");
        Assert.NotNull(updatedPkg);
        Assert.Contains(updatedPkg!.Tier2LoreEntries, l => l.EntryId == "wb_milk_tea");

        var esks = harness.DagStore.GetVisible<SensoryEskRow>(sess.HeadNodeId);
        Assert.Contains(esks, e => e.MicroSceneEvidence.Contains("廊下躲过雨"));
        Assert.DoesNotContain(esks, e => e.MicroSceneEvidence.Contains("已归档"));

        var activePriv = harness.CompanionDriver.LedgerService.SelectActiveForPrompt(
            sess.HeadNodeId, ChannelScope.Private, clock.CurrentWallUnixSeconds + 7200);
        Assert.Single(activePriv.Taboos);
        Assert.Equal("已批避雷条", activePriv.Taboos[0].Content);
        Assert.Single(activePriv.Promises);

        var activeGrp = harness.CompanionDriver.LedgerService.SelectActiveForPrompt(
            sess.HeadNodeId, ChannelScope.SocialGroup, clock.CurrentWallUnixSeconds + 7200);
        Assert.Single(activeGrp.AirLessons);
        Assert.Equal("群里他人斗嘴时不硬插话", activeGrp.AirLessons[0].Content);
    }

    // -----------------------------------------------------------------
    // 7. UsageMeteringModelGateway + AllowedHosts + /health + /api/maibot/*
    // -----------------------------------------------------------------
    [Fact]
    public async Task WorkbenchHost_ExposesUnauthHealth_RespectsAllowedHosts_AndMetersLlmUsage()
    {
        using var dir = new TempWorkspaceDir("maibot_host");
        string contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");

        WebApplication app = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                $"--db={dir.FilePath("host.db")}",
                $"--dpo-key={dir.FilePath("dpo.key")}",
                "--allowed-hosts=bot.example.com",
                "--allowed-origins=https://bot.example.com"
            ],
            configureOptions: o =>
            {
                o.CustomGateway = new CountingGateway("阁下放心，一切安好。");
            });

        await app.StartAsync();
        try
        {
            string baseUrl = app.Urls.First();
            string token = app.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;

            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 7a. Unauthenticated GET /health returns 200 OK
            using var healthResp = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            string healthBody = await healthResp.Content.ReadAsStringAsync();
            Assert.Contains("\"status\":\"ok\"", healthBody);
            Assert.DoesNotContain("onebot", healthBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("botQqId", healthBody, StringComparison.OrdinalIgnoreCase);

            // 7b. Whitelisted reverse-proxy Host & Origin pass; non-whitelisted Host returns 403
            using var allowedReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            allowedReq.Headers.Host = "bot.example.com";
            allowedReq.Headers.TryAddWithoutValidation("Origin", "https://bot.example.com");
            using var allowedResp = await client.SendAsync(allowedReq);
            Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);
            Assert.Equal("https://bot.example.com", allowedResp.Headers.GetValues("Access-Control-Allow-Origin").First());

            using var evilReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            evilReq.Headers.Host = "evil.attacker.example";
            using var evilResp = await client.SendAsync(evilReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilResp.StatusCode);

            // 7c. Authenticated session turn records usage into SQLite llm_usage -> GET /api/maibot/usage
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var createResp = await client.PostAsJsonAsync("/api/session/create", new { characterId = "chihiro", mode = "Companion" });
            createResp.EnsureSuccessStatusCode();
            var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            var created = await createResp.Content.ReadFromJsonAsync<SessionCreateResponse>(jsonOpts);
            Assert.NotNull(created);

            using var turnResp = await client.PostAsJsonAsync("/api/turn/send", new
            {
                sessionId = created!.SessionId,
                primaryText = "今天过得怎么样？"
            });
            turnResp.EnsureSuccessStatusCode();
            _ = await turnResp.Content.ReadAsStringAsync();

            using var usageResp = await client.GetAsync("/api/maibot/usage?hours=24");
            usageResp.EnsureSuccessStatusCode();
            string usageJson = await usageResp.Content.ReadAsStringAsync();
            using var usageDoc = JsonDocument.Parse(usageJson);
            Assert.True(usageDoc.RootElement.GetProperty("totalCalls").GetInt64() >= 1);
            Assert.True(usageDoc.RootElement.GetProperty("totalPromptTokens").GetInt64() > 0);

            // 7d. Body & MaiWeave bridges update companion physiology cleanly
            using var bodyResp = await client.PostAsJsonAsync("/api/maibot/bridge/body", new
            {
                sessionId = created.SessionId,
                characterId = "chihiro",
                glucose = 3.4,
                energy = 28.0
            });
            bodyResp.EnsureSuccessStatusCode();
            string bodyJson = await bodyResp.Content.ReadAsStringAsync();
            Assert.Contains("low_glucose", bodyJson);

            using var mwResp = await client.PostAsJsonAsync("/api/maibot/bridge/maiweave", new
            {
                sessionId = created.SessionId,
                characterId = "chihiro",
                quiet = true
            });
            mwResp.EnsureSuccessStatusCode();
            string mwJson = await mwResp.Content.ReadAsStringAsync();
            Assert.Contains("maiweave_quiet", mwJson);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------
    // 8. Private-chat whitelist, legacy fragment table + worldbook scope + soul_state.json
    // -----------------------------------------------------------------
    [Fact]
    public async Task PrivateWhitelist_RealEmberFragmentSchema_WorldbookScope_AndSoulStateRestore()
    {
        using var dir = new TempWorkspaceDir("maibot_cserver_parity");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("嗯，我知道了。");
        await using var harness = await CreateHarnessAsync(
            dir,
            clock,
            gw,
            configureOneBot: ob => ob.AllowedPrivateUserIds = ["100000001"]);

        // 8a. Non-whitelisted private QQ is blocked with 0 LLM calls
        using var strangerDoc = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "private",
              "message_id": 3001,
              "user_id": 999000111,
              "sender": {"nickname": "路人"},
              "message": [{"type":"text","data":{"text":"你好啊"}}]
            }
            """);
        OneBotProcessingResult blocked = await harness.OneBot.ProcessInboundEventAsync(strangerDoc.RootElement);
        Assert.False(blocked.Handled);
        Assert.Equal("private_user_not_allowed", blocked.BlockReason);
        Assert.Equal(0, gw.StreamCallCount);

        // 8b. Legacy MaiBot worldbook.toml (with scope="private" vs "both"), ember.db (table "fragment"), and soul_state.json
        string cepackPath = Path.Combine(TestRepoLocator.FindRepoRoot(), "examples", "chihiro_sample.cepack");
        await harness.Sessions.ImportCepackAsync("chihiro_sample.cepack", await File.ReadAllBytesAsync(cepackPath));
        SessionCreateResponse sess = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest(
            CharacterId: "chihiro",
            Mode: EngineMode.Companion));

        string wbPath = dir.FilePath("worldbook.toml");
        await File.WriteAllTextAsync(wbPath, """
            [[entry]]
            id = "priv_secret"
            keys = ["丝绒手套"]
            text = "仅私聊可见的贴近细节。"
            priority = 90
            scope = "private"

            [[entry]]
            id = "both_oldtown"
            keys = ["丝绒手套"]
            text = "旧城公开背景说明。"
            priority = 60
            scope = "both"
            """, Encoding.UTF8);

        string emberPath = dir.FilePath("ember.db");
        using (var ec = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = emberPath }.ToString()))
        {
            ec.Open();
            using var cmd = ec.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE fragment (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    text TEXT NOT NULL,
                    valence REAL NOT NULL DEFAULT 0.0,
                    arousal REAL NOT NULL DEFAULT 0.0,
                    state TEXT NOT NULL DEFAULT 'active'
                );
                INSERT INTO fragment (text, valence, arousal, state) VALUES ('青石市集的橘猫蹭了手套', 0.45, 0.72, 'active');
                INSERT INTO fragment (text, valence, arousal, state) VALUES ('旧归档碎片', -0.2, 0.1, 'archived');
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        string statePath = dir.FilePath("soul_state.json");
        await File.WriteAllTextAsync(statePath, """
            {"closeness": 74.5, "barrier": 29.0, "warmth": 64.0, "energy": 41.0, "lingering": 22.0, "fluster": 11.0}
            """, Encoding.UTF8);

        MaiBotMigrationResult mig = await harness.Migrator.MigrateAsync(
            new MaiBotMigrationRequest(sess.SessionId, "chihiro", wbPath, emberPath, null, statePath),
            sess.HeadNodeId);

        Assert.Equal(2, mig.WorldbookEntriesImported);
        Assert.Equal(1, mig.EmberFragmentsImported);
        Assert.True(mig.SoulStateRestored);

        var eng = harness.CompanionDriver.GetOrCreateSessionEngine(sess.SessionId, "chihiro");
        Assert.Equal(74.5, eng.AlignedAnchorState.Closeness, precision: 1);
        Assert.Equal(41.0, eng.AlignedAnchorState.Energy, precision: 1);

        // Verify scope isolation in TurnPreview: private sees priv_secret, group does NOT!
        TurnPreviewResponse privPreview = harness.Sessions.PreviewTurn(new TurnPreviewRequest(
            sess.SessionId, QueryText: "丝绒手套", ChannelScope: ChannelScope.Private));
        TurnPreviewResponse grpPreview = harness.Sessions.PreviewTurn(new TurnPreviewRequest(
            sess.SessionId, QueryText: "@千寻 丝绒手套", ChannelScope: ChannelScope.SocialGroup));

        Assert.Contains("仅私聊可见的贴近细节", privPreview.Tier2Preview);
        Assert.DoesNotContain("仅私聊可见的贴近细节", grpPreview.Tier2Preview);
        Assert.Contains("旧城公开背景说明", grpPreview.Tier2Preview);
    }

    // -----------------------------------------------------------------
    // 9. LocalLoraCloudFallbackGateway primary lora=0 + cloud failover
    // -----------------------------------------------------------------
    [Fact]
    public async Task LocalLoraCloudFallbackGateway_SendsLoraId0_AndFailsOverToCloudOnErrorOrBadOutput()
    {
        string? capturedLocalBody = null;
        int mode = 0; // 0 = ok, 1 = 503, 2 = pure-paren bad output

        var stubHandler = new StubHttpHandler(async (req, ct) =>
        {
            capturedLocalBody = await req.Content!.ReadAsStringAsync(ct);
            if (mode == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            string reply = mode == 2 ? "（静静地低头看手里的毛线）" : "嗯，这会儿刚好闲着。";
            string json = JsonSerializer.Serialize(new
            {
                id = "local-1",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = reply }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 120, completion_tokens = 12, total_tokens = 132 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var localClient = new HttpClient(stubHandler) { BaseAddress = new Uri("http://127.0.0.1:8089") };
        var cloudFallback = new CountingGateway("云端兜底回复：阁下久等了。");
        using var gateway = new LocalLoraCloudFallbackGateway(
            new LocalLoraCloudFallbackOptions { LocalLoraId = 0 },
            cloudFallback,
            "deepseek-v4-flash",
            localClient);

        var stage = new StagePayload(
            Tier0aWorldBytes: "world",
            Tier0bActorBytes: "actor",
            Tier1aEpochLedgerBytes: "",
            Tier1bHistory: ImmutableArray<CanonicalMessage>.Empty,
            CurrentUserPureMessage: new CanonicalMessage("user", "今天忙吗"),
            Tier2EphemeralTailStage: "[心境] 平静",
            PinSlotKey: "pin_test",
            Mode: EngineMode.Companion);
        var genOpts = new ActorGenerationOptions(MaxTokens: 160, Temperature: 0.7f, TopP: 0.9f, AllowSilenceToken: false);

        // 9a. Local primary succeeds with lora id=0
        var sb = new StringBuilder();
        await foreach (var ch in gateway.StreamPureActorAsync(stage, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Equal("嗯，这会儿刚好闲着。", sb.ToString());
        Assert.NotNull(capturedLocalBody);
        Assert.Contains("\"lora\":[{\"id\":0,\"scale\":1", capturedLocalBody);
        Assert.Equal(0, cloudFallback.StreamCallCount);

        // 9b. Local returns 503 -> transparent cloud fallback
        mode = 1;
        sb.Clear();
        await foreach (var ch in gateway.StreamPureActorAsync(stage, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Contains("云端兜底回复", sb.ToString());
        Assert.Equal(1, cloudFallback.StreamCallCount);

        // 9c. Local returns pure-parenthetical stage direction -> transparent cloud fallback
        mode = 2;
        sb.Clear();
        await foreach (var ch in gateway.StreamPureActorAsync(stage, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Contains("云端兜底回复", sb.ToString());
        Assert.Equal(2, cloudFallback.StreamCallCount);
        Assert.Equal("local_bad_output", gateway.GetStats().LastFallbackReason);
    }

    // -----------------------------------------------------------------
    // 10. Per-speaker debounce isolation (never merge two group members)
    // -----------------------------------------------------------------
    [Fact]
    public async Task Debounce_FlushesImmediatelyOnDifferentSpeaker_NeverMergingTwoGroupMembers()
    {
        using var dir = new TempWorkspaceDir("maibot_debounce_speakers");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("好的，记住了。");
        await using var harness = await CreateHarnessAsync(
            dir,
            clock,
            gw,
            configureOneBot: ob =>
            {
                ob.DebounceWindowMs = 150;
                ob.OwnerQqId = "100000001";
            });

        var sent = new List<OneBotOutboundAction>();
        harness.OneBot.CustomOutboundSender = (a, _) =>
        {
            sent.Add(a);
            return Task.CompletedTask;
        };

        using var ownerImg = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "message_id": 5001,
              "group_id": 700000001,
              "user_id": 100000001,
              "sender": {"card": "示例用户"},
              "message": [{"type":"image","data":{"file":"cat.jpg"}}]
            }
            """);
        using var xiaoWangAt = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "message_id": 5002,
              "group_id": 700000001,
              "user_id": 222333444,
              "sender": {"card": "测试群友甲"},
              "message": [{"type":"at","data":{"qq":"900000001"}},{"type":"text","data":{"text":"千寻，早安"}}]
            }
            """);

        // Owner sends image, 20ms later XiaoWang mentions bot -> MUST flush as 2 separate timeline turns!
        await harness.OneBot.EnqueueInboundWithDebounceAsync(ownerImg.RootElement);
        await Task.Delay(20);
        await harness.OneBot.EnqueueInboundWithDebounceAsync(xiaoWangAt.RootElement);
        await Task.Delay(450);

        Assert.True(harness.OneBot.GetMappedChannelSessions().TryGetValue("group:700000001", out Guid gid));
        var nodes = harness.DagStore.GetSessionNodes(gid).Where(n => n.TurnSeq > 0).ToList();
        var userTexts = nodes
            .Select(n => harness.DagStore.GetEnvelope(n.EnvelopeId))
            .Where(e => e is not null && e.SpeakerId == "user")
            .Select(e => string.Join("\n", e!.Spans.Select(s => s.Text)))
            .ToList();

        Assert.True(userTexts.Count >= 2, $"Expected >=2 separate user turns, got {userTexts.Count}");
        Assert.Contains(userTexts, t => t.Contains("示例用户（主人）") && t.Contains("[图片]") && !t.Contains("测试群友甲"));
        Assert.Contains(userTexts, t => t.Contains("[测试群友甲]") && t.Contains("千寻，早安") && !t.Contains("示例用户"));
    }

    // -----------------------------------------------------------------
    // 11. Speaker directory (speakers.json) + @QQ resolution + bubble dedup
    // -----------------------------------------------------------------
    [Fact]
    public async Task SpeakerDirectory_ImportsSpeakersJson_ResolvesAtQqToNickname_AndDeduplicatesBubbles()
    {
        using var dir = new TempWorkspaceDir("maibot_speakers");
        var clock = new MutableTestClock(BaseWallTs);
        await using var harness = await CreateHarnessAsync(dir, clock, new CountingGateway("好的。"));

        string speakersPath = dir.FilePath("speakers.json");
        await File.WriteAllTextAsync(speakersPath, """
            {
              "version": 1,
              "recent": {
                "a": {"user_id": "200000003", "name": "测试群友丙", "group": "700000001", "ts": 100},
                "b": {"user_id": "100000001", "name": "示例用户", "group": "700000001", "ts": 200}
              },
              "latest": {}
            }
            """, Encoding.UTF8);

        int count = await harness.OneBot.ImportSpeakersJsonAsync(speakersPath);
        Assert.True(count >= 2);
        Assert.Equal("测试群友丙", harness.OneBot.LookupSpeakerName("700000001", "200000003"));
        Assert.Equal("示例用户", harness.OneBot.LookupSpeakerName("700000001", "100000001"));

        using var atDoc = JsonDocument.Parse("""
            [
              {"type":"at","data":{"qq":"200000003"}},
              {"type":"text","data":{"text":"早安测试群友丙"}}
            ]
            """);
        NormalizedOneBotMessage norm = CqMessageNormalizer.Normalize(
            atDoc.RootElement,
            null,
            "900000001",
            ["千寻"],
            lookupQqDisplayName: qq => harness.OneBot.LookupSpeakerName("700000001", qq));

        Assert.Contains("@测试群友丙", norm.PlainText);
        Assert.DoesNotContain("200000003", norm.PlainText);

        // Outbound bubble deduplication & @echo leak filtering
        IReadOnlyList<string> deduped = CqMessageNormalizer.FormatOutboundBubbles(
            "示例，您自己说的。\n@示例用户 小寻，我是谁 示例，您自己说的。",
            maxBubbles: 2);
        Assert.Single(deduped);
        Assert.Equal("示例，您自己说的。", deduped[0]);
    }

    // -----------------------------------------------------------------
    // 12. LocalLoraGateway: multi-line unpack, repeat_penalty, identity & repetition escalation
    // -----------------------------------------------------------------
    [Fact]
    public async Task LocalLoraGateway_UnpacksMultilineHistory_EscalatesIdentityQueries_AndEscalatesOnRepetition()
    {
        string? capturedBody = null;
        string localReply = "在呢。\n早上好。";

        var stubHandler = new StubHttpHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            string json = JsonSerializer.Serialize(new
            {
                id = "local-2",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = localReply }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 180, completion_tokens = 14, total_tokens = 194 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var localClient = new HttpClient(stubHandler) { BaseAddress = new Uri("http://127.0.0.1:8089") };
        var cloudFallback = new CountingGateway("云端精准识别：您是我最熟悉的人呀。");
        using var gateway = new LocalLoraCloudFallbackGateway(
            new LocalLoraCloudFallbackOptions { LocalLoraId = 0, RepeatPenalty = 1.15f },
            cloudFallback,
            "deepseek-v4-flash",
            localClient);

        var genOpts = new ActorGenerationOptions(MaxTokens: 128, Temperature: 0.7f, TopP: 0.9f, AllowSilenceToken: false);

        // 12a. Normal greeting unpacks multi-line user turn, uses [群聊 G1 最近消息], repeat_penalty=1.15, and owner hint
        var stageNormal = new StagePayload(
            Tier0aWorldBytes: "world",
            Tier0bActorBytes: "actor",
            Tier1aEpochLedgerBytes: "",
            Tier1bHistory:
            [
                new CanonicalMessage("user", "[示例用户（主人）] [图片]\n[测试群友甲] @测试群友丙 早安测试群友丙"),
                new CanonicalMessage("assistant", "早安呀。")
            ],
            CurrentUserPureMessage: new CanonicalMessage("user", "[示例用户（主人）] @千寻 小寻"),
            Tier2EphemeralTailStage: "[对话者身份] 主人",
            PinSlotKey: "pin_test",
            Mode: EngineMode.Companion);

        var sb = new StringBuilder();
        await foreach (var ch in gateway.StreamPureActorAsync(stageNormal, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Contains("早上好", sb.ToString());
        Assert.NotNull(capturedBody);
        Assert.Contains("\"repeat_penalty\":1.15", capturedBody);
        Assert.Contains("[群聊 G1 最近消息]", capturedBody);
        Assert.Contains("[m2] 测试群友甲", capturedBody);
        Assert.Contains("最亲近的主人「示例用户」", capturedBody);
        Assert.Equal(0, cloudFallback.StreamCallCount);

        // 12b. Identity query ("小寻，我是谁") escalates directly to cloud DeepSeek without calling 4B local
        var stageIdentity = stageNormal with
        {
            CurrentUserPureMessage = new CanonicalMessage("user", "[示例用户（主人）] @千寻 小寻，我是谁")
        };
        sb.Clear();
        await foreach (var ch in gateway.StreamPureActorAsync(stageIdentity, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Contains("云端精准识别", sb.ToString());
        Assert.Equal(1, cloudFallback.StreamCallCount);
        Assert.Equal("identity_or_memory_query", gateway.GetStats().LastFallbackReason);

        // 12c. Local model repeating previous assistant reply triggers anti-repetition escalation to cloud
        localReply = "示例，您自己说的。";
        var stageRepeat = stageNormal with
        {
            Tier1bHistory =
            [
                new CanonicalMessage("assistant", "示例，您自己说的。")
            ],
            CurrentUserPureMessage = new CanonicalMessage("user", "[测试群友甲] @千寻 今天天气不错")
        };
        sb.Clear();
        await foreach (var ch in gateway.StreamPureActorAsync(stageRepeat, genOpts, CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }
        Assert.Contains("云端精准识别", sb.ToString());
        Assert.Equal(2, cloudFallback.StreamCallCount);
        Assert.Equal("local_repetition_with_history", gateway.GetStats().LastFallbackReason);
    }

    // -----------------------------------------------------------------
    // 13. Batch 1: OneBot plain-text parser bypass + immediate assistant commit
    // -----------------------------------------------------------------
    [Fact]
    public async Task OneBot_BypassesRpSyntaxParser_AndAutoCommitsAssistantTurnImmediately()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_bypass_commit");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("没关系的，阁下不必拘束。");
        await using var harness = await CreateHarnessAsync(dir, clock, gw, opts =>
        {
            opts.AllowedGroupIds.Add("700000001");
        });

        var sent = new List<OneBotOutboundAction>();
        harness.OneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        // Text full of QQ emoticons & unmatched brackets & "@Name: content" that would fail Theatre RP parser
        using var ev = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "group_id": 700000001,
              "user_id": 100000001,
              "message_id": 7701,
              "sender": { "card": "示例用户" },
              "message": [
                {"type":"at","data":{"qq":"900000001","name":"千寻"}},
                {"type":"text","data":{"text":"1) 早上好 :) （还没说完 @测试群友丙: 记得带伞"}}
              ]
            }
            """);

        OneBotProcessingResult res = await harness.OneBot.ProcessInboundEventAsync(ev.RootElement);
        Assert.True(res.Handled);
        Assert.False(res.ActiveSilence);
        Assert.Single(sent);
        Assert.NotNull(res.SessionId);

        // Assistant turn MUST be committed immediately to SQLite (TurnCount == 2, 0 pending ephemeral swipes)
        SessionStateResponse st = harness.Sessions.GetSessionState(res.SessionId!.Value);
        Assert.Equal(2, st.TurnCount);
        Assert.Empty(harness.DagStore.GetEphemeralSwipes(res.SessionId.Value, st.HeadNodeId));
        Assert.Equal(2, st.RecentTurns.Count);
        Assert.Equal("chihiro", st.RecentTurns[^1].SpeakerId);
    }

    // -----------------------------------------------------------------
    // 14. Batch 1: GET / bootstrap token loopback-only guard
    // -----------------------------------------------------------------
    [Fact]
    public async Task RootBootstrapToken_InjectedOnlyOnDirectLoopback_OmittedBehindProxyOrAllowedHost()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_bootstrap_guard");
        string wbRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        WebApplication app = WorkbenchHostBuilder.Build(
            ["--urls=http://127.0.0.1:0", $"--contentRoot={wbRoot}"],
            configureOptions: opts =>
            {
                opts.DatabasePath = dir.FilePath("wb.db");
                opts.DpoKeyPath = dir.FilePath("dpo.key");
                opts.AllowedHosts.Add("proxy.example.com");
            });

        await app.StartAsync();
        try
        {
            string baseUrl = app.Urls.First();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 14a. Direct loopback request receives bootstrap token
            using HttpResponseMessage okDirect = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, okDirect.StatusCode);
            string directHtml = await okDirect.Content.ReadAsStringAsync();
            Assert.Contains("window.__BOOTSTRAP_TOKEN__", directHtml);

            // 14b. Proxied request with X-Forwarded-For does NOT leak bootstrap token
            using var fwdReq = new HttpRequestMessage(HttpMethod.Get, "/");
            fwdReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
            using HttpResponseMessage okFwd = await http.SendAsync(fwdReq);
            Assert.Equal(HttpStatusCode.OK, okFwd.StatusCode);
            string fwdHtml = await okFwd.Content.ReadAsStringAsync();
            Assert.DoesNotContain("window.__BOOTSTRAP_TOKEN__", fwdHtml);

            // 14c. Whitelisted non-loopback Host header does NOT leak bootstrap token
            using var hostReq = new HttpRequestMessage(HttpMethod.Get, "/");
            hostReq.Headers.Host = "proxy.example.com";
            using HttpResponseMessage okHost = await http.SendAsync(hostReq);
            Assert.Equal(HttpStatusCode.OK, okHost.StatusCode);
            string hostHtml = await okHost.Content.ReadAsStringAsync();
            Assert.DoesNotContain("window.__BOOTSTRAP_TOKEN__", hostHtml);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------
    // 15. Batch 1: @all ignored, bot reply echo tracked, @bot [image] not silenced
    // -----------------------------------------------------------------
    [Fact]
    public async Task OneBot_AtAllIgnored_BotReplyTracked_AndAtBotImageNotSilenced()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_mentions");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("我看到啦，挺可爱的一张图呢。");
        await using var harness = await CreateHarnessAsync(dir, clock, gw);
        harness.OneBot.CustomOutboundSender = (_, _) => Task.CompletedTask;

        // 15a. @全体成员 must NOT set MentionsBot
        NormalizedOneBotMessage atAll = CqMessageNormalizer.NormalizeCqString(
            "[CQ:at,qq=all] 明天上午开会",
            botQqId: "900000001",
            botAliases: ["千寻", "小寻"]);
        Assert.False(atAll.MentionsBot);
        Assert.False(atAll.ExplicitAtBot);
        Assert.Contains("@全体成员", atAll.PlainText);

        // 15b. Outbound bot message_id echo tracked -> inbound [CQ:reply] to that ID sets MentionsBot = true
        using var sendEcho = JsonDocument.Parse("""
            {"status":"ok","retcode":0,"data":{"message_id":99001},"echo":"send_test123"}
            """);
        await harness.OneBot.ProcessInboundEventAsync(sendEcho.RootElement);

        using var replyToBot = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "group_id": 700000001,
              "user_id": 8880001,
              "message_id": 99002,
              "sender": { "card": "群友甲" },
              "message": [
                {"type":"reply","data":{"id":"99001"}},
                {"type":"text","data":{"text":"真的吗"}}
              ]
            }
            """);
        OneBotProcessingResult replyRes = await harness.OneBot.ProcessInboundEventAsync(replyToBot.RootElement);
        Assert.True(replyRes.Handled);
        Assert.False(replyRes.ActiveSilence);
        Assert.Equal(1, gw.StreamCallCount);

        // 15c. @千寻 [图片] (IsMediaOnly + MentionsBot) must NOT be silenced by GroupAirReadingGate
        using var atImage = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "group_id": 700000001,
              "user_id": 100000001,
              "message_id": 99003,
              "sender": { "card": "示例用户" },
              "message": [
                {"type":"at","data":{"qq":"900000001","name":"千寻"}},
                {"type":"image","data":{"file":"cat.png"}}
              ]
            }
            """);
        OneBotProcessingResult imgRes = await harness.OneBot.ProcessInboundEventAsync(atImage.RootElement);
        Assert.True(imgRes.Handled);
        Assert.False(imgRes.ActiveSilence);
        Assert.Equal(2, gw.StreamCallCount);
    }

    // -----------------------------------------------------------------
    // 16. Batch 1: Restart hydration restores /soul calibration, timestamps & offline decay
    // -----------------------------------------------------------------
    [Fact]
    public async Task RestartHydration_RestoresSoulCalibration_Timestamps_AndOfflineDecay()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_hydration");
        var clock = new MutableTestClock(BaseWallTs);
        Guid savedSid;

        // First boot: chat 1 turn + /soul set energy 28
        {
            var gw1 = new CountingGateway("我先歇一会儿。");
            await using var h1 = await CreateHarnessAsync(dir, clock, gw1);
            h1.OneBot.CustomOutboundSender = (_, _) => Task.CompletedTask;

            using var privEv = JsonDocument.Parse("""
                {
                  "post_type": "message",
                  "message_type": "private",
                  "user_id": 100000001,
                  "message_id": 5001,
                  "sender": { "nickname": "示例用户" },
                  "message": [{"type":"text","data":{"text":"晚安，千寻"}}]
                }
                """);
            OneBotProcessingResult turnRes = await h1.OneBot.ProcessInboundEventAsync(privEv.RootElement);
            savedSid = turnRes.SessionId!.Value;

            uint head = h1.Sessions.GetSessionState(savedSid).HeadNodeId;
            CommandRouteResult setRes = await h1.CommandRouter.TryExecuteAsync("/soul set energy 28", "100000001", savedSid, head, "chihiro");
            Assert.True(setRes.Authorized);
            Assert.Contains("28.0", setRes.ReplyText);
            await h1.Db.FlushAndCheckpointAsync();
        }

        // Second boot (+6h later): hydrate persisted sessions from SQLite
        clock.Advance(6 * 3600);
        {
            var gw2 = new CountingGateway("早上好。");
            await using var h2 = await CreateHarnessAsync(dir, clock, gw2);
            int restored = h2.Sessions.HydratePersistedSessions();
            Assert.True(restored >= 1);
            Assert.True(h2.Sessions.HasSession(savedSid));

            CompanionHomeostasisEngine eng = h2.CompanionDriver.GetOrCreateSessionEngine(savedSid, "chihiro");
            Assert.Equal(BaseWallTs, eng.LastUserMsgTs, precision: 2);
            Assert.Equal(BaseWallTs, eng.LastBotSendTs, precision: 2);

            // Energy started at 28 and decayed smoothly back toward baseline (~72) over 6h, so 28 < Energy < 70
            StateVector6D projected = eng.ProjectStateReadOnly(clock.CurrentWallUnixSeconds);
            Assert.InRange(projected.Energy, 32.0, 71.5);
        }
    }

    // -----------------------------------------------------------------
    // 17. Batch 1: Private proactive outreach closed loop + nudge consumption
    // -----------------------------------------------------------------
    [Fact]
    public async Task PrivateProactiveOutreach_TriggersAfterSilence_PreservesLastUserTs_AndConsumesNudge()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_proactive");
        // Choose 2026-12-25 10:00 Asia/Shanghai (UTC+8 = 02:00 UTC) so +5h is 15:00 Asia/Shanghai (inside [08:00, 22:00))
        double morningShanghai = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        var clock = new MutableTestClock(morningShanghai);
        var gw = new CountingGateway("阁下，下午茶备好了，记得休息一下眼睛。");
        await using var harness = await CreateHarnessAsync(dir, clock, gw);

        var sent = new List<OneBotOutboundAction>();
        harness.OneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        using var privMsg = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "private",
              "user_id": 100000001,
              "message_id": 6001,
              "sender": { "nickname": "示例用户" },
              "message": [{"type":"text","data":{"text":"我先忙一会儿"}}]
            }
            """);
        OneBotProcessingResult firstRes = await harness.OneBot.ProcessInboundEventAsync(privMsg.RootElement);
        Guid sid = firstRes.SessionId!.Value;
        sent.Clear();

        // Add a pending nudge on the private session
        uint head = harness.Sessions.GetSessionState(sid).HeadNodeId;
        await harness.CommandRouter.TryExecuteAsync("/ledger nudge 问问下午茶喝了没", "100000001", sid, head, "chihiro");

        // Advance 5 hours (> 4h bidirectional silence, 15:00 Asia/Shanghai)
        clock.Advance(5 * 3600);
        OneBotProcessingResult? proactiveRes = await harness.OneBot.TryRunProactiveTickAsync();

        Assert.NotNull(proactiveRes);
        Assert.False(proactiveRes!.ActiveSilence);
        Assert.Single(sent);
        Assert.Equal("send_private_msg", sent[0].Action);
        Assert.Equal("100000001", sent[0].TargetId);

        // LastUserMsgTs MUST remain morningShanghai (no synthetic user node!), while LastBotSendTs advanced
        CompanionHomeostasisEngine eng = harness.CompanionDriver.GetOrCreateSessionEngine(sid, "chihiro");
        Assert.Equal(morningShanghai, eng.LastUserMsgTs, precision: 2);
        Assert.True(eng.LastBotSendTs >= morningShanghai + 5 * 3600);

        // Nudge MUST be consumed (0 pending nudges left)
        uint newHead = harness.Sessions.GetSessionState(sid).HeadNodeId;
        var pendingNudges = harness.DagStore.GetVisible<ProspectiveLedgerRow>(newHead)
            .Where(r => r.EntryKind == CompanionLedgerService.KindNudge && r.Status == "pending")
            .ToArray();
        Assert.Empty(pendingNudges);
    }

    // -----------------------------------------------------------------
    // 18. Batch 1: Global Body bridge broadcast updates all active sessions
    // -----------------------------------------------------------------
    [Fact]
    public async Task GlobalBodyBridge_BroadcastsPhysiologyAcrossAllActiveSessions()
    {
        using var dir = new TempWorkspaceDir("maibot_b1_body_broadcast");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("嗯。");
        await using var harness = await CreateHarnessAsync(dir, clock, gw);

        SessionCreateResponse s1 = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));
        SessionCreateResponse s2 = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));

        harness.CompanionDriver.BroadcastBodySnapshot(
            new BodyPhysiologySnapshot(Ok: true, Energy: 24.0, Glucose: 3.4),
            clock.CurrentWallUnixSeconds);

        Assert.True(harness.CompanionDriver.GetOrCreateSessionEngine(s1.SessionId, "chihiro").ExternalFlags(clock.CurrentWallUnixSeconds).LowGlucose);
        Assert.True(harness.CompanionDriver.GetOrCreateSessionEngine(s2.SessionId, "chihiro").ExternalFlags(clock.CurrentWallUnixSeconds).LowGlucose);
    }

    // -----------------------------------------------------------------
    // 19. Batch 2: Stage-2 lora_id=1 Planner (wait on build talk, quote-reply on unread)
    // -----------------------------------------------------------------
    [Fact]
    public async Task Stage2Planner_FiltersSoftAliasWait_AndRepliesWithOutboundQuoteOnUnreadTrigger()
    {
        using var dir = new TempWorkspaceDir("maibot_b2_planner");
        var clock = new MutableTestClock(BaseWallTs);
        var replyerGw = new CountingGateway("我平时也爱喝乌龙茶，阁下也试试吧。\n天冷喝点热的舒服。");

        string plannerJson = """{"action":"wait"}""";
        var capturedBodies = new List<string>();
        using var localHttp = new HttpClient(new StubHttpHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            string respJson = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = plannerJson }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 110, completion_tokens = 9, prompt_cache_hit_tokens = 70 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://127.0.0.1:8089")
        };

        using var plannerGw = new LocalLoraCloudFallbackGateway(
            new LocalLoraCloudFallbackOptions { LocalLoraId = 0, LocalPlannerLoraId = 1 },
            replyerGw,
            "deepseek-v4-flash",
            localHttp);

        await using var harness = await CreateHarnessAsync(dir, clock, replyerGw, groupPlanner: plannerGw);
        var sent = new List<OneBotOutboundAction>();
        harness.OneBot.CustomOutboundSender = (act, _) => { sent.Add(act); return Task.CompletedTask; };

        // 19a. Soft alias substring ("千寻带什么遗器") consults Planner (lora_id=1) -> wait -> 0 Replyer calls
        using var gameTalk = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "group",
              "group_id": 700000001,
              "user_id": 777001,
              "message_id": 8801,
              "sender": { "card": "群友A" },
              "message": [{"type":"text","data":{"text":"下半场千寻带什么遗器比较好"}}]
            }
            """);
        OneBotProcessingResult waitRes = await harness.OneBot.ProcessInboundEventAsync(gameTalk.RootElement);
        Assert.True(waitRes.ActiveSilence);
        Assert.Equal("planner_wait", waitRes.BlockReason);
        Assert.Equal(0, replyerGw.StreamCallCount);
        Assert.Single(capturedBodies);
        Assert.Contains("\"id\":1", capturedBodies[0]);

        // 19b. 4 unread unmentioned messages wake Stage-2 Planner -> {"action":"reply","msg_id":"m2"} -> outbound quote-reply to 8802
        plannerJson = """{"action":"reply","msg_id":"m2"}""";
        for (int i = 2; i <= 5; i++)
        {
            string msgText = i == 2 ? "冬天好想喝热乌龙茶啊" : $"闲聊消息{i}";
            string evJson = JsonSerializer.Serialize(new
            {
                post_type = "message",
                message_type = "group",
                group_id = 700000001,
                user_id = 777000 + i,
                message_id = 8800 + i,
                sender = new { card = $"群友{i}" },
                message = new[] { new { type = "text", data = new { text = msgText } } }
            });
            using var ev = JsonDocument.Parse(evJson);
            OneBotProcessingResult r = await harness.OneBot.ProcessInboundEventAsync(ev.RootElement);
            if (i < 5)
            {
                Assert.True(r.ActiveSilence);
            }
            else
            {
                Assert.False(r.ActiveSilence);
            }
        }

        Assert.Equal(1, replyerGw.StreamCallCount);
        Assert.Equal(2, sent.Count);
        Assert.Equal("8802", sent[0].ReplyToMessageId); // First bubble quotes m2 (8802)
        Assert.Null(sent[1].ReplyToMessageId);           // Second bubble does not repeat quote
    }

    // -----------------------------------------------------------------
    // 20. Batch 2: Sticker summary + Multimodal Vision escalation + HTTP 400 fallback + SSRF guard
    // -----------------------------------------------------------------
    [Fact]
    public async Task MultimodalVision_ExtractsStickerSummary_EscalatesToDeepSeek_AndFallsBackOn400()
    {
        using var arrDoc = JsonDocument.Parse("""
            [
              {"type":"mface","data":{"summary":"[猫猫叹气]","url":"https://gchat.qpic.cn/sticker1.png"}},
              {"type":"image","data":{"summary":"[雪景]","url":"https://multimedia.nt.qq.com.cn/snow.jpg"}},
              {"type":"text","data":{"text":"你看这张"}}
            ]
            """);
        NormalizedOneBotMessage norm = CqMessageNormalizer.Normalize(arrDoc.RootElement, null, "900000001");
        Assert.Contains("[表情:猫猫叹气]", norm.PlainText);
        Assert.Contains("[图片:雪景]", norm.PlainText);
        Assert.NotNull(norm.ImageUrls);
        Assert.Equal(2, norm.ImageUrls!.Count);

        // SSRF guard must block loopback/private hosts
        Assert.False(await DeepSeekPrefixAdapter.IsSafeExternalHostAsync("127.0.0.1", CancellationToken.None));
        Assert.False(await DeepSeekPrefixAdapter.IsSafeExternalHostAsync("localhost", CancellationToken.None));
        Assert.False(await DeepSeekPrefixAdapter.IsSafeExternalHostAsync("192.168.1.10", CancellationToken.None));
        Assert.False(await DeepSeekPrefixAdapter.IsSafeExternalHostAsync("169.254.169.254", CancellationToken.None));
        foreach (string blockedHost in new[] { "0.0.0.0", "192.0.2.1", "198.18.0.1", "240.0.0.1", "::1", "fc00::1", "2001:db8::1", "nonexistent.invalid" })
        {
            Assert.False(await DeepSeekPrefixAdapter.IsSafeExternalHostAsync(blockedHost, CancellationToken.None), blockedHost);
        }

        var cloudBodies = new List<string>();
        int callIdx = 0;
        using var cloudHttp = new HttpClient(new StubHttpHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            cloudBodies.Add(body);
            callIdx++;
            if (callIdx == 1)
            {
                // First multimodal attempt returns 400 -> adapter must gracefully retry text-only!
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"unsupported_image\"}", Encoding.UTF8, "application/json")
                };
            }
            string sse = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"雪景很安静呢。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":8,\"prompt_cache_hit_tokens\":80}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }))
        {
            BaseAddress = new Uri("https://api.deepseek.com")
        };

        using var dsAdapter = new DeepSeekPrefixAdapter(new DeepSeekPrefixOptions
        {
            ActorModel = "deepseek-v4-flash",
            EnableImageDownload = false
        }, cloudHttp);

        using var localHttp = new HttpClient(new StubHttpHandler((_, _) =>
            throw new InvalidOperationException("Local LoRA must NOT be invoked for multimodal_image!")))
        {
            BaseAddress = new Uri("http://127.0.0.1:8089")
        };

        using var dualGw = new LocalLoraCloudFallbackGateway(new LocalLoraCloudFallbackOptions(), dsAdapter, "deepseek-v4-flash", localHttp);
        var stage = new StagePayload(
            Tier0aWorldBytes: "世界观",
            Tier0bActorBytes: "你是千寻",
            Tier1aEpochLedgerBytes: string.Empty,
            Tier1bHistory: ImmutableArray<CanonicalMessage>.Empty,
            CurrentUserPureMessage: new CanonicalMessage("user", "[图片:雪景] 你看这张\n\n"),
            Tier2EphemeralTailStage: "<|stage_context|>\n",
            PinSlotKey: "vis_test",
            Mode: EngineMode.Companion,
            IsOwner: true,
            ImageUrls: ["data:image/png;base64,iVBORw0KGgo="]);

        var sb = new StringBuilder();
        await foreach (var ch in dualGw.StreamPureActorAsync(stage, new ActorGenerationOptions(), CancellationToken.None))
        {
            sb.Append(ch.DeltaText);
        }

        Assert.Contains("雪景很安静", sb.ToString());
        Assert.Equal("multimodal_image", dualGw.GetStats().LastFallbackReason);
        Assert.Equal(2, cloudBodies.Count);
        Assert.Contains("\"image_url\"", cloudBodies[0]);
        Assert.DoesNotContain("\"image_url\"", cloudBodies[1]);
    }

    // -----------------------------------------------------------------
    // 21. Batch 2: Batched Cloud Flash memory extraction + deduplication
    // -----------------------------------------------------------------
    [Fact]
    public async Task BatchedFlashMemoryExtraction_PersistsFactsAndEpisodes_AndDeduplicates()
    {
        using var dir = new TempWorkspaceDir("maibot_b2_memory");
        var clock = new MutableTestClock(BaseWallTs);
        var mockGw = new MockModelGateway
        {
            DefaultActorResponse = "我记在心里啦。"
        };
        const string extractedJson = """
            {
              "facts": [
                { "fact": "示例用户偏爱乌龙茶，最近在读一本旧书", "entities": ["主人", "乌龙茶"], "confidence": 0.92 }
              ],
              "episodes": [
                { "summary": "周末上午聊起读书与热茶", "quote": "周末多读一会儿书也不算偷懒", "arousal": 0.35, "valence": 0.45 }
              ]
            }
            """;
        mockGw.DefaultPreCortexJson = extractedJson;

        await using var harness = await CreateHarnessAsync(dir, clock, mockGw);
        harness.OneBot.CustomOutboundSender = (_, _) => Task.CompletedTask;

        Guid sid = Guid.Empty;
        for (int i = 1; i <= 4; i++)
        {
            string evJson = JsonSerializer.Serialize(new
            {
                post_type = "message",
                message_type = "private",
                user_id = 100000001,
                message_id = 7100 + i,
                sender = new { nickname = "示例用户" },
                message = new[] { new { type = "text", data = new { text = $"第{i}句话：最近喜欢喝乌龙茶" } } }
            });
            using var ev = JsonDocument.Parse(evJson);
            OneBotProcessingResult r = await harness.OneBot.ProcessInboundEventAsync(ev.RootElement);
            sid = r.SessionId!.Value;
        }

        int inserted1 = await harness.Sessions.FlushPendingCompanionMemoriesAsync(sid);
        Assert.Equal(2, inserted1); // 1 LifecycleFactRow + 1 SensoryEskRow

        uint head = harness.Sessions.GetSessionState(sid).HeadNodeId;
        Assert.Single(harness.DagStore.GetVisible<LifecycleFactRow>(head, "chihiro"));
        Assert.Single(harness.DagStore.GetVisible<SensoryEskRow>(head, "chihiro"));

        // Send 1 more turn and flush with identical JSON -> deduplicator must insert 0 duplicates
        using var ev5 = JsonDocument.Parse("""
            {
              "post_type": "message",
              "message_type": "private",
              "user_id": 100000001,
              "message_id": 7105,
              "sender": { "nickname": "示例用户" },
              "message": [{"type":"text","data":{"text":"还是喜欢喝乌龙茶"}}]
            }
            """);
        await harness.OneBot.ProcessInboundEventAsync(ev5.RootElement);
        int inserted2 = await harness.Sessions.FlushPendingCompanionMemoriesAsync(sid);
        Assert.Equal(0, inserted2);
    }

    // -----------------------------------------------------------------
    // 22. Batch 2: Session list orders mapped OneBot channels first
    // -----------------------------------------------------------------
    [Fact]
    public async Task ListSessions_OrdersMappedOneBotChannelsFirst()
    {
        using var dir = new TempWorkspaceDir("maibot_b2_sessions");
        var clock = new MutableTestClock(BaseWallTs);
        var gw = new CountingGateway("嗯。");
        await using var harness = await CreateHarnessAsync(dir, clock, gw);

        SessionCreateResponse sBlank = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));
        SessionCreateResponse sGroup = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));
        SessionCreateResponse sPriv = await harness.Sessions.CreateSessionAsync(new CreateSessionRequest("chihiro", EngineMode.Companion));

        await harness.OneBot.BindChannelSessionAsync("group:700000001", sGroup.SessionId, isGroup: true);
        await harness.OneBot.BindChannelSessionAsync("private:100000001", sPriv.SessionId, isGroup: false);

        IReadOnlyList<SessionSummaryDto> list = harness.Sessions.ListSessions(harness.OneBot.GetMappedChannelSessions());
        Assert.Equal(3, list.Count);
        Assert.Equal("private:100000001", list[0].ChannelKey);
        Assert.Equal("group:700000001", list[1].ChannelKey);
        Assert.Null(list[2].ChannelKey);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    // -----------------------------------------------------------------
    // Local harness & counting gateway
    // -----------------------------------------------------------------
    private sealed class CountingGateway(string replyText) : IModelGateway
    {
        private int _streamCalls;
        public int StreamCallCount => Volatile.Read(ref _streamCalls);

        public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
            StagePayload stage,
            ActorGenerationOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref _streamCalls);
            await Task.Yield();
            yield return new ActorStreamChunk(
                DeltaText: replyText,
                IsCompleted: true,
                PromptTokens: 240,
                CachedPromptTokens: 180,
                CompletionTokens: 24,
                FinishReason: "stop");
        }

        public Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct) =>
            Task.FromResult("{}");

        public Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.Deserialize<TSchema>("{}")!);

        public Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class TestHarness(
        SqliteSingleWriterActor db,
        TimelineDagStore dagStore,
        CepackStore cepackStore,
        CompanionDriver companionDriver,
        WorkbenchSessionService sessions,
        MaiBotCommandRouter commandRouter,
        OneBotGatewayService oneBot,
        MaiBotLegacyMigrator migrator) : IAsyncDisposable
    {
        public SqliteSingleWriterActor Db { get; } = db;
        public TimelineDagStore DagStore { get; } = dagStore;
        public CepackStore CepackStore { get; } = cepackStore;
        public CompanionDriver CompanionDriver { get; } = companionDriver;
        public WorkbenchSessionService Sessions { get; } = sessions;
        public MaiBotCommandRouter CommandRouter { get; } = commandRouter;
        public OneBotGatewayService OneBot { get; } = oneBot;
        public MaiBotLegacyMigrator Migrator { get; } = migrator;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
        }
    }

    private static async Task<TestHarness> CreateHarnessAsync(
        TempWorkspaceDir dir,
        IClockProvider clock,
        IModelGateway innerGateway,
        Action<OneBotOptions>? configureOneBot = null,
        IGroupAirPlanner? groupPlanner = null)
    {
        var db = new SqliteSingleWriterActor(dir.FilePath("maibot.db"));
        var dagStore = new TimelineDagStore(db);
        await dagStore.InitializeAndLoadAsync();
        var cepackStore = new CepackStore(db);
        await cepackStore.InitializeAndLoadAsync();

        var embedder = new StaticTextEmbedder();
        var retrieval = new HybridRetrievalPipeline(embedder);
        var tokenizer = new CompositeTokenCounter();
        var assembler = new StageAssembler(tokenizer);
        var meteredGateway = new UsageMeteringModelGateway(innerGateway, db, clock, "test", "test-model");
        var cueBus = new ParalinguisticCueBus();
        var preCortex = new SpeculativePreCortexCoordinator(dagStore);
        var dpo = new DpoStagingCollector(dir.FilePath("dpo.key"), db);

        var homeostasis = new CompanionHomeostasisEngine(clock, cepackStore, "chihiro");
        var ledger = new CompanionLedgerService(dagStore, clock);
        var renderer = new CompanionContextRenderer(cepackStore, ledger, clock);
        var airGate = new GroupAirReadingGate();
        var proactive = new CompanionProactiveScheduler(dagStore, dagStore, dagStore, ledger, renderer, clock);
        var companion = new CompanionDriver(homeostasis, renderer, airGate, ledger, proactive, dagStore, cepackStore);
        var theatre = new CognitiveRp.Drivers.Theatre.TheatreDriver(dagStore, dagStore, cepackStore, clock, meteredGateway);

        var wbOpts = new WorkbenchOptions { DatabasePath = dir.FilePath("maibot.db") };
        var sessions = new WorkbenchSessionService(
            dagStore, cepackStore, retrieval, assembler, meteredGateway, cueBus, embedder, preCortex, dpo, companion, theatre, clock, wbOpts);

        var obOpts = new OneBotOptions { BotQqId = "900000001", OwnerQqId = "100000001", DefaultCharacterId = "chihiro", DebounceWindowMs = 0 };
        configureOneBot?.Invoke(obOpts);

        var sleep = new SleepOrchestrator(tokenCounter: tokenizer);
        var executor = new WorkbenchOneBotTurnExecutor(sessions);
        var router = new MaiBotCommandRouter(obOpts, companion, dagStore, dagStore, cepackStore, dagStore, clock, sleep, db);
        var oneBot = new OneBotGatewayService(obOpts, executor, router, db, dagStore, dagStore, cepackStore, clock, sleep, null, companion, groupPlanner);
        var migrator = new MaiBotLegacyMigrator(cepackStore, dagStore, ledger, embedder, clock, companion);

        return new TestHarness(db, dagStore, cepackStore, companion, sessions, router, oneBot, migrator);
    }
}
