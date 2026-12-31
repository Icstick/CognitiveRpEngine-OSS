using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Dpo;
using CognitiveRp.SleepDirector.Linter;
using CognitiveRp.Workbench;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CognitiveRp.UnitTests.Challenges;

public sealed class DriversWorkbenchSleepChallengeTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task SleepOrchestrator_WithSqliteDb_UpdatesInMemoryTimelineDagStoreTaintedFlag_BlockingSubsequentDpoExport()
    {
        using var tmp = new TempWorkspaceDir("ch_sleep_taint");
        var dbPath = tmp.FilePath("sleep.db");
        var keyPath = tmp.FilePath("dpo.key");
        var outDir = tmp.FilePath("datasets");

        await using var db = new SqliteSingleWriterActor(dbPath);
        var store = new TimelineDagStore(db);
        await store.InitializeAndLoadAsync();

        var sid = Guid.NewGuid();
        double t0 = 1_700_000_000.0;
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, t0);
        var badEnv = new TurnEnvelope(
            "env_bad", 0, "room", "chihiro", ["user", "chihiro"],
            ImmutableDictionary<string, string>.Empty,
            [new ChannelSpan("s", ChannelKind.PublicSpeech,
                "我理解你的感受，我们需要建立健康的边界感和安全依恋，你现在感觉怎么样？",
                ["user", "chihiro"], ImmutableArray<string>.Empty)],
            t0 + 60, t0 + 60);
        var badNode = await store.CommitTurnAsync(
            sid, EngineMode.Companion, t0 + 60, null, "room", badEnv, ImmutableDictionary<string, float>.Empty);

        // Stage a DPO pair pointing at badNode before sleep linting runs
        var collector = new DpoStagingCollector(keyPath, db);
        var staged = await collector.TryCaptureAsync(new DpoCandidateInput(
            "chihiro", root.HeadNodeId, badNode.NodeId, "stage_h1", "stage_h1",
            "别站门口吹风了，锅里还留着半碗热汤，先喝一点吧。",
            "我理解你的委屈和情绪波动，我们一起慢慢聊这件事好吗？",
            "stop", DpoRejectionSource.Stage1Linter, 0.9f, 0.5f));
        Assert.True(staged.Accepted);

        var orchestrator = new SleepOrchestrator(linter: new VoiceCraftLinter());
        var sleepRes = await orchestrator.RunSleepCycleAsync(
            store,
            store,
            new CepackStore(),
            new SleepRunRequest(sid, "chihiro", badNode.NodeId, badNode.NodeId, t0 + 3600, TurnNodeIdsToLint: [badNode.NodeId]),
            new SleepRunOptions(RunDpoRedaction: false),
            db: db);

        Assert.Contains(badNode.NodeId, sleepRes.TaintedNodeIds);
        // Live in-memory TimelineDagStore must reflect TaintedTurn = true immediately without cold DB reload
        Assert.True(store.GetNode(badNode.NodeId)!.TaintedTurn);

        // Subsequent M3 DPO redactor reading from the same TimelineDagStore must reject the tainted pair
        var redactor = new DpoPlotFingerprintRedactor();
        var batch = await redactor.ProcessAndExportAsync(
            [staged.Row!],
            new DpoRedactionOptions(KeyFilePath: keyPath, OutputDirectory: outDir, OutputFileName: "should_block.jsonl"),
            cowStore: store,
            timelineStore: store,
            headNodeId: badNode.NodeId,
            db: db);

        Assert.Equal(0, batch.ExportedCount);
        Assert.Equal(1, batch.RejectedCount);
        Assert.Equal(DpoRedactionStatus.RejectedTaintedTurn, batch.Outcomes[0].Status);
    }

    [Fact]
    public async Task DpoPlotFingerprintRedactor_ExportedJsonl_PassesSimpoLcDpoValidation()
    {
        using var tmp = new TempWorkspaceDir("ch_dpo_contract");
        var keyPath = tmp.FilePath("dpo.key");
        var outDir = tmp.FilePath("datasets");

        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();
        var sid = Guid.NewGuid();
        var root = await store.CreateSessionAsync(sid, "chihiro", EngineMode.Companion, 1_700_000_000.0);

        var collector = new DpoStagingCollector(keyPath);
        var pair = await collector.TryCaptureAsync(new DpoCandidateInput(
            "chihiro",
            root.HeadNodeId,
            root.HeadNodeId,
            "blake3_stage_hash_001",
            "blake3_stage_hash_001",
            "别站玄关吹风了，鞋都湿透了。先换双袜子，锅里还温着热汤。",
            "先换一双干净袜子吧，厨房锅里正好还温着一些热汤可以暖暖身子。",
            "stop",
            DpoRejectionSource.Stage1Linter,
            0.92f,
            0.55f,
            "下雨夜刚回到家"));
        Assert.True(pair.Accepted);

        var redactor = new DpoPlotFingerprintRedactor();
        var batch = await redactor.ProcessAndExportAsync(
            [pair.Row!],
            new DpoRedactionOptions(KeyFilePath: keyPath, OutputDirectory: outDir, OutputFileName: "m3_export.jsonl"));

        Assert.Equal(1, batch.ExportedCount);
        Assert.True(File.Exists(batch.OutputJsonlPath));

        var repoRoot = TestRepoLocator.FindRepoRoot();
        var trainDir = Path.Combine(repoRoot, "training");
        var simpo = Path.Combine(trainDir, "simpo_lc_dpo.py");

        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = $"\"{simpo}\" --dataset \"{batch.OutputJsonlPath}\" --mode validate --json",
            WorkingDirectory = trainDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(15_000);

        Assert.True(proc.ExitCode == 0, $"simpo_lc_dpo.py rejected M3-exported JSONL (exit={proc.ExitCode}):\nSTDERR: {stderr}\nSTDOUT: {stdout}");
    }

    [Fact]
    public async Task LoopbackSecurityMiddleware_RejectsMultipleOriginHeadersWithNonLoopbackSecondOrigin()
    {
        using var tmp = new TempWorkspaceDir("ch_wb_origin");
        var contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        var app = WorkbenchHostBuilder.Build(
            ["--contentRoot", contentRoot],
            opts =>
            {
                opts.BindHost = "127.0.0.1";
                opts.Port = 0;
                opts.DatabasePath = tmp.FilePath("wb.db");
                opts.DpoKeyPath = tmp.FilePath("dpo.key");
                opts.UseMockGateway = true;
            });

        await app.StartAsync();
        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var uri = new Uri(baseUrl);
            var token = app.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;

            using var tcp = new TcpClient(uri.Host, uri.Port);
            using var ns = tcp.GetStream();
            string rawHttp =
                $"GET /api/workbench/capabilities HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{uri.Port}\r\n" +
                $"Authorization: Bearer {token}\r\n" +
                $"Origin: http://127.0.0.1:{uri.Port}\r\n" +
                $"Origin: https://evil.com\r\n" +
                $"Connection: close\r\n\r\n";

            await ns.WriteAsync(Encoding.ASCII.GetBytes(rawHttp));
            using var sr = new StreamReader(ns, Encoding.ASCII);
            string statusLine = (await sr.ReadLineAsync()) ?? string.Empty;

            Assert.Contains("403", statusLine);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorkbenchPreviewTurn_WithSwappedBeatOverride_DoesNotCorruptPendingDirectionForSubsequentPromote()
    {
        using var tmp = new TempWorkspaceDir("ch_wb_preview");
        var contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        var app = WorkbenchHostBuilder.Build(
            ["--contentRoot", contentRoot],
            opts =>
            {
                opts.BindHost = "127.0.0.1";
                opts.Port = 0;
                opts.DatabasePath = tmp.FilePath("wb.db");
                opts.DpoKeyPath = tmp.FilePath("dpo.key");
                opts.UseMockGateway = true;
            });

        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var token = app.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            var theatre = app.Services.GetRequiredService<TheatreDriver>();
            var dag = app.Services.GetRequiredService<TimelineDagStore>();

            var createResp = await client.PostAsJsonAsync(
                "/api/session/create",
                new CreateSessionRequest("chihiro", EngineMode.NarrativeRp, "study", ["user", "chihiro"]),
                JsonOpts);
            createResp.EnsureSuccessStatusCode();
            var sess = (await createResp.Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;

            // Enable st_rain_umbrella (TensionDelta = 1.2f) + urgent foreshadowing so it beats NullBeatThreshold (0.28)
            await dag.AppendAsync(new StoryletReadinessRow(
                0, "storylet_ready:h:st_rain_umbrella", sess.HeadNodeId, null, [sess.HeadNodeId],
                "st_rain_umbrella", 0.9f, sess.HeadNodeId));
            await dag.AppendAsync(ProspectiveLedgerRow.Create(
                0, "foreshadow:h:rain_umbrella", sess.HeadNodeId, null, [sess.HeadNodeId],
                ForeshadowingLedger.ForeshadowEntryKind, "tactical", "门口伞架上的湿伞",
                ForeshadowingStatus.Hinted, ApprovalStatus.AutoLowRisk,
                1_700_000_000.0, 0.0, 0.0, 0.0,
                expectedPayoffBeat: 1, lastHintedBeat: 0,
                anchorTags: ["st_rain_umbrella"]));

            // Send turn -> generates draft with st_rain_umbrella
            var sendResp = await client.PostAsJsonAsync(
                "/api/turn/send",
                new TurnSendRequest(sess.SessionId, "下雨了打伞吗"),
                JsonOpts);
            sendResp.EnsureSuccessStatusCode();
            _ = await sendResp.Content.ReadAsStringAsync();

            var stateAfterSend = await client.GetFromJsonAsync<SessionStateResponse>($"/api/session/{sess.SessionId}/state", JsonOpts);
            uint userHead = stateAfterSend!.HeadNodeId;

            // Read-only preview with SwappedBeatId = "st_unsent_letter" (TensionDelta = 2.0f)
            var prevResp = await client.PostAsJsonAsync(
                "/api/turn/preview",
                new TurnPreviewRequest(
                    sess.SessionId,
                    "预览",
                    "chihiro",
                    new UserOverridesDto(SwappedBeatId: "st_unsent_letter")),
                JsonOpts);
            prevResp.EnsureSuccessStatusCode();

            // Promote the original draft -> must NOT inherit st_unsent_letter or TensionDelta=2.0f from preview
            var promResp = await client.PostAsJsonAsync(
                "/api/turn/swipe",
                new TurnSwipeRequest(sess.SessionId, Action: "promote", ParentNodeId: userHead),
                JsonOpts);
            promResp.EnsureSuccessStatusCode();
            var prom = (await promResp.Content.ReadFromJsonAsync<TurnSwipeResponse>(JsonOpts))!;
            var committedState = theatre.GetBranchState(prom.CommittedNodeId!.Value);

            Assert.Equal("st_rain_umbrella", committedState.LastSelectedBeatId);
            Assert.NotEqual("st_unsent_letter", committedState.LastSelectedBeatId);
            Assert.True(Math.Abs(committedState.CurrentTension - 5.2f) < 0.05f,
                $"Expected tension ~5.2 from st_rain_umbrella, got {committedState.CurrentTension} (beat={committedState.LastSelectedBeatId}).");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void CompanionHomeostasisEngine_SubSecondAdvanceClockSemigroup_PreservesMicroStepParityAtUnixEpoch()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        double t0 = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        var init = new StateVector6D(75.05, 65.0, 82.0, 34.95, 25.0, 18.0);

        var engSmall = new CompanionHomeostasisEngine(timeZone: tz);
        var engBig = new CompanionHomeostasisEngine(timeZone: tz);
        engSmall.RestoreAnchor(init, t0, 0.0);
        engBig.RestoreAnchor(init, t0, 0.0);

        for (int i = 0; i < 3000; i++)
        {
            engSmall.AdvanceClock(0.1);
        }
        engBig.AdvanceClock(300.0);

        foreach (var dim in CompanionDimensions.All)
        {
            double diff = Math.Abs(engSmall.AlignedAnchorState.Get(dim) - engBig.AlignedAnchorState.Get(dim));
            Assert.True(diff < 1e-5, $"Dimension '{dim}' drifted by {diff:E3} across 3000x0.1s vs 300.0s (pending={engSmall.PendingUnalignedSeconds:F6}).");
        }
    }
}
