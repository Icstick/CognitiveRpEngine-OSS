using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Adapters;
using CognitiveRp.SleepDirector;
using CognitiveRp.SleepDirector.Linter;
using CognitiveRp.Workbench;
using CognitiveRp.Workbench.Endpoints;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CognitiveRp.UnitTests.Challenges;

public sealed class LiveFindingsRegressionTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<(WebApplication App, HttpClient Client)> StartHostAsync(string dbPath, string keyPath, IClockProvider? clock = null)
    {
        var contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        var app = WorkbenchHostBuilder.Build(
            ["--contentRoot", contentRoot],
            opts =>
            {
                opts.BindHost = "127.0.0.1";
                opts.Port = 0;
                opts.DatabasePath = dbPath;
                opts.DpoKeyPath = keyPath;
                opts.UseMockGateway = true;
                opts.CustomClock = clock;
            });

        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var token = app.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;
        var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (app, client);
    }

    private static byte[] BuildSampleCepackBytes(
        string characterId,
        string name,
        string tier0b,
        IReadOnlyList<StoryletSpec>? storylets = null,
        IReadOnlyList<RegexScriptEntry>? voiceAnchors = null,
        CepackInitialSeeds? seeds = null)
    {
        var catalog = new CepackDriverCatalog(
            CharacterId: characterId,
            DefaultBaselines: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
            HalfLivesSeconds: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
            Floors: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
            RoutineAffordances: ImmutableArray<RoutineAffordanceSpec>.Empty,
            Storylets: storylets is null ? ImmutableArray<StoryletSpec>.Empty : [.. storylets],
            ArcPhases: ImmutableArray<ArcPhaseDefinition>.Empty);

        var pkg = new CompiledCepack(
            CharacterId: characterId,
            Name: name,
            FormatVersion: CepackCompiler.FormatVersion,
            Tier0aWorldBytes: "青石旧镇旧城舞台规则。",
            Tier0bActorBytes: tier0b,
            Tier2LoreEntries:
            [
                new LorebookEntry("lore_1", ["怀表", "手套"], $"{name}专属设定条目", false, false, 10)
            ],
            RegexScripts: voiceAnchors is null ? ImmutableArray<RegexScriptEntry>.Empty : [.. voiceAnchors],
            DriverCatalog: catalog,
            Assets: ImmutableDictionary<string, byte[]>.Empty,
            LegacyPreservedFiles: ImmutableDictionary<string, byte[]>.Empty,
            Warnings: ImmutableArray<string>.Empty,
            InitialSeeds: seeds);

        return CepackStore.SerializeToCepackBytes(pkg);
    }

    [Fact]
    public async Task CompanionDriver_IsolatesMultiSessionHomeostasisWithinSameProcess()
    {
        using var tmp = new TempWorkspaceDir("reg_comp_iso");
        // Fixed local daytime prevents CI (UTC) from entering the character's valid sleep-window aura.
        var daytimeClock = new MutableTestClock(new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds());
        var (app, client) = await StartHostAsync(tmp.FilePath("wb.db"), tmp.FilePath("dpo.key"), daytimeClock);
        try
        {
            var sessA = (await (await client.PostAsJsonAsync(
                "/api/session/create",
                new CreateSessionRequest("chihiro", EngineMode.Companion),
                JsonOpts)).Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;

            var sessB = (await (await client.PostAsJsonAsync(
                "/api/session/create",
                new CreateSessionRequest("chihiro", EngineMode.Companion),
                JsonOpts)).Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;

            // Session A gets maiden fluster trigger -> Blush Rose
            var sendA = await client.PostAsJsonAsync(
                "/api/turn/send",
                new TurnSendRequest(sessA.SessionId, "我刚才看见你蹲在石阶边偷偷看猫了，头顶呆毛还翘起来了，让我牵一下你的手套？"),
                JsonOpts);
            sendA.EnsureSuccessStatusCode();
            _ = await sendA.Content.ReadAsStringAsync();

            // Session B gets hostile taboo trigger -> Barrier spike, warmth drop, low fluster
            var sendB = await client.PostAsJsonAsync(
                "/api/turn/send",
                new TurnSendRequest(sessB.SessionId, "刚看到个葬礼整活，拿死人开玩笑不就图一乐嘛"),
                JsonOpts);
            sendB.EnsureSuccessStatusCode();
            _ = await sendB.Content.ReadAsStringAsync();

            var auraA = (await client.GetFromJsonAsync<CompanionAuraResponse>($"/api/companion/aura/{sessA.SessionId}?peek=true", JsonOpts))!;
            var auraB = (await client.GetFromJsonAsync<CompanionAuraResponse>($"/api/companion/aura/{sessB.SessionId}?peek=true", JsonOpts))!;

            Assert.Equal("blush-rose", auraA.AuraTone);
            Assert.True(auraA.PeekDebug!.State6D["fluster"] >= 45f, $"Session A fluster expected >=45, got {auraA.PeekDebug.State6D["fluster"]}");
            Assert.True(auraA.PeekDebug.State6D["barrier"] < 35f, $"Session A barrier leaked from Session B: {auraA.PeekDebug.State6D["barrier"]}");

            Assert.True(auraB.PeekDebug!.State6D["fluster"] <= 15f, $"Session B fluster leaked from Session A: {auraB.PeekDebug.State6D["fluster"]}");
            Assert.True(auraB.PeekDebug.State6D["barrier"] >= 49f, $"Session B barrier expected >=49, got {auraB.PeekDebug.State6D["barrier"]}");
            Assert.Equal("profane_dead", auraB.PeekDebug.LastEventName);
            Assert.NotEqual("profane_dead", auraA.PeekDebug.LastEventName);
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task CepackStore_PersistsImportedPackageToSqlite_AndReloadsAcrossHostRestart()
    {
        using var tmp = new TempWorkspaceDir("reg_cepack_persist");
        string dbPath = tmp.FilePath("persist.db");
        string keyPath = tmp.FilePath("dpo.key");

        byte[] cepackBytes = BuildSampleCepackBytes(
            characterId: "chihiro_persist",
            name: "千寻测试包",
            tier0b: "你是温润克制的千寻。",
            storylets:
            [
                new StoryletSpec("st_1", "tactical", ImmutableArray<string>.Empty, "怀表 裂纹", 4, 1.2f, 1, "quiet", false, 2, "看清裂纹", "递到眼前", "绝不透露凶兆", "铭文")
            ],
            voiceAnchors:
            [
                new RegexScriptEntry("no_brackets", @"（[^）]+）", "", ["voice_lint"], true, "禁止括号动作")
            ]);

        // Host 1: import .cepack via HTTP API, then shut down cleanly
        var (app1, client1) = await StartHostAsync(dbPath, keyPath);
        try
        {
            var impResp = await client1.PostAsJsonAsync(
                "/api/cepack/import",
                new CepackImportJsonRequest("chihiro_persist.cepack", Convert.ToBase64String(cepackBytes)),
                JsonOpts);
            impResp.EnsureSuccessStatusCode();
            var imp = (await impResp.Content.ReadFromJsonAsync<CepackImportResponse>(JsonOpts))!;
            Assert.Equal("chihiro_persist", imp.CharacterId);
            Assert.Equal(1, imp.RegexScriptCount);
        }
        finally
        {
            client1.Dispose();
            await app1.StopAsync();
            await app1.DisposeAsync();
        }

        // Host 2: cold restart on the same SQLite DB WITHOUT re-importing
        var (app2, client2) = await StartHostAsync(dbPath, keyPath);
        try
        {
            var caps = (await client2.GetFromJsonAsync<WorkbenchCapabilitiesResponse>("/api/workbench/capabilities", JsonOpts))!;
            Assert.Contains("chihiro_persist", caps.AvailableCharacters);

            var store = app2.Services.GetRequiredService<CepackStore>();
            var reloaded = store.GetPackage("chihiro_persist");
            Assert.NotNull(reloaded);
            Assert.Equal("千寻测试包", reloaded!.Name);
            Assert.Single(reloaded.Tier2LoreEntries);
            Assert.Single(reloaded.DriverCatalog.Storylets);
            Assert.Single(reloaded.RegexScripts);
        }
        finally
        {
            client2.Dispose();
            await app2.StopAsync();
            await app2.DisposeAsync();
        }
    }

    [Fact]
    public async Task TheatreDirector_ColdStartLexicalFallback_UserTurnReadiness_AndNormalizedForeshadowStatus()
    {
        using var tmp = new TempWorkspaceDir("reg_theatre_cold");
        var (app, client) = await StartHostAsync(tmp.FilePath("wb.db"), tmp.FilePath("dpo.key"));
        try
        {
            var seeds = new CepackInitialSeeds(
                Beliefs: ImmutableArray<DyadicBeliefFrameRow>.Empty,
                Clocks: ImmutableArray<OffScreenClockRow>.Empty,
                Ledgers:
                [
                    ProspectiveLedgerRow.Create(
                        0, "ledger:h:cold_fs", 0, null, ImmutableArray<uint>.Empty,
                        "foreshadow", "arc", "怀表内盖刻着古旧铭文", "Planted",
                        ApprovalStatus.AutoLowRisk, 0.0, 0.0, 0.0, 0.0,
                        expectedPayoffBeat: 3, lastHintedBeat: 0, anchorTags: ["st_watch_cold"])
                ],
                Totems: ImmutableArray<SharedTotemRow>.Empty);

            byte[] cepackBytes = BuildSampleCepackBytes(
                characterId: "chihiro_cold",
                name: "千寻冷启动",
                tier0b: "你是千寻。",
                storylets:
                [
                    new StoryletSpec("st_watch_cold", "tactical", ImmutableArray<string>.Empty, "怀表 裂纹 铭文", 5, 1.5f, 1, "mystery", false, 2, "检查裂纹", "递到眼前", "绝不泄露表盖暗语", "表盖铭文")
                ],
                seeds: seeds);

            (await client.PostAsJsonAsync(
                "/api/cepack/import",
                new CepackImportJsonRequest("chihiro_cold.cepack", Convert.ToBase64String(cepackBytes)),
                JsonOpts)).EnsureSuccessStatusCode();

            var sess = (await (await client.PostAsJsonAsync(
                "/api/session/create",
                new CreateSessionRequest("chihiro_cold", EngineMode.NarrativeRp, "study", ["user", "chihiro_cold"]),
                JsonOpts)).Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;

            // Verify initial "Planted" seed was normalized to lowercase canonical "planted"
            var dirBefore = (await client.GetFromJsonAsync<TheatreEndpoints.TheatreDirectorResponse>($"/api/theatre/director/{sess.SessionId}", JsonOpts))!;
            var fsBefore = Assert.Single(dirBefore.ForeshadowingItems);
            Assert.Equal(ForeshadowingStatus.Planted, fsBefore.Status);

            // Turn 1 WITHOUT swappedBeatId and WITHOUT pre-seeded StoryletReadinessRow:
            // cold-start lexical fallback selects st_watch_cold automatically and OnPostCommitAsync writes StoryletReadinessRow even though PresentCast[0] == "user"
            var sendResp = await client.PostAsJsonAsync(
                "/api/turn/send",
                new TurnSendRequest(sess.SessionId, "这只旧怀表昨夜出了裂纹，内盖还有古旧铭文。"),
                JsonOpts);
            sendResp.EnsureSuccessStatusCode();
            string sseBody = await sendResp.Content.ReadAsStringAsync();
            Assert.Contains("\"selectedBeatId\":\"st_watch_cold\"", sseBody);

            var dirAfter = (await client.GetFromJsonAsync<TheatreEndpoints.TheatreDirectorResponse>($"/api/theatre/director/{sess.SessionId}", JsonOpts))!;
            var st = Assert.Single(dirAfter.Storylets, s => s.StoryletId == "st_watch_cold");
            Assert.NotNull(st.NlReadyScore);
            Assert.True(st.NlReadyScore >= 0.65f, $"Expected persisted readiness >= 0.65 after user turn, got {st.NlReadyScore}");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnsemblePreview_SwitchesActorCardByViewer_AndDeduplicatesWorkingEcho()
    {
        using var tmp = new TempWorkspaceDir("reg_ensemble");
        var (app, client) = await StartHostAsync(tmp.FilePath("wb.db"), tmp.FilePath("dpo.key"));
        try
        {
            byte[] chihiroBytes = BuildSampleCepackBytes("chihiro_ens", "千寻", "你是旧城书肆守夜人千寻，擅长装帧修复。");
            byte[] mentorBytes = BuildSampleCepackBytes("mentor_ens", "长辈", "你是旧城织纺主事长辈，执掌工坊与旧城账册。");

            (await client.PostAsJsonAsync("/api/cepack/import", new CepackImportJsonRequest("chihiro_ens.cepack", Convert.ToBase64String(chihiroBytes)), JsonOpts)).EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync("/api/cepack/import", new CepackImportJsonRequest("mentor_ens.cepack", Convert.ToBase64String(mentorBytes)), JsonOpts)).EnsureSuccessStatusCode();

            var sess = (await (await client.PostAsJsonAsync(
                "/api/session/create",
                new CreateSessionRequest("chihiro_ens", EngineMode.NarrativeRp, "hall", ["user", "chihiro_ens", "mentor_ens"], IsNoLoraEnsemble: true),
                JsonOpts)).Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts))!;

            // Append an ESK where VerbatimQuote already contains MicroSceneEvidence as prefix
            var dag = app.Services.GetRequiredService<TimelineDagStore>();
            string fullQuote = "怀表盖内侧那道北境雪城刻痕在夜灯下微微发亮，指尖落上去时能感到一丝极轻的凉意，仿佛河岸风铃就在窗外响起。";
            string shortEvidence = fullQuote[..30];
            await dag.AppendAsync(new SensoryEskRow(
                RowId: 0,
                LogicalKey: "esk:h:dedup_test",
                BornNodeId: sess.HeadNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [sess.HeadNodeId],
                OwnerPov: "mentor_ens",
                AudienceScope: ["user", "chihiro_ens", "mentor_ens"],
                SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.95f),
                TactileCues: ImmutableArray<string>.Empty,
                OlfactoryCues: ImmutableArray<string>.Empty,
                ThermalCues: ImmutableArray<string>.Empty,
                AuditorySilenceCues: ImmutableArray<string>.Empty,
                MicroSceneEvidence: shortEvidence,
                VerbatimQuote: fullQuote,
                LinkedTotemIds: ImmutableArray<string>.Empty,
                EncStateVec: [68f, 35f, 58f, 72f, 15f, 10f],
                StaticSemVec256: ImmutableArray<Half>.Empty,
                ArousalNorm: 0.4f,
                Valence: 0.1f,
                UnresolvedConflict: 0.2f,
                BaseHalfLifeSeconds: 86400f,
                StcRescueBoost: 0f));

            // Preview as mentor_ens -> MUST inject mentor's card, NOT Chihiro's card, and MUST NOT duplicate shortEvidence twice
            var prevMentor = (await (await client.PostAsJsonAsync(
                "/api/turn/preview",
                new TurnPreviewRequest(sess.SessionId, "怀表 北境雪城 刻痕", "mentor_ens"),
                JsonOpts)).Content.ReadFromJsonAsync<TurnPreviewResponse>(JsonOpts))!;

            Assert.Contains("执掌工坊与旧城账册", prevMentor.Tier2Preview);
            Assert.DoesNotContain("擅长装帧修复", prevMentor.Tier2Preview);

            int firstIdx = prevMentor.Tier2Preview.IndexOf(shortEvidence, StringComparison.Ordinal);
            Assert.True(firstIdx >= 0, "Expected ESK memory in Tier2Preview.");
            int secondIdx = prevMentor.Tier2Preview.IndexOf(shortEvidence, firstIdx + shortEvidence.Length, StringComparison.Ordinal);
            Assert.Equal(-1, secondIdx);
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpenAiCompatibleAdapter_SupportsTier2PlacementPolicy_DisableThinking_AndReasoningHeadroom()
    {
        string? capturedBody = null;
        var handler = new CaptureStubHandler(reqBody =>
        {
            capturedBody = reqBody;
            const string sse =
                "data: {\"id\":\"cmpl_1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"阁下安好。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":6,\"total_tokens\":46}}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1234") };
        using var adapter = new OpenAiCompatibleAdapter(new OpenAiCompatibleOptions
        {
            BaseUrl = new Uri("http://127.0.0.1:1234"),
            ActorModel = "qwen/qwen3.5-9b",
            Tier2Placement = Tier2PlacementPolicy.AppendToTailUser,
            EnableThinking = false,
            ReasoningTokenHeadroom = 256
        }, http);

        var payload = new StagePayload(
            Tier0aWorldBytes: "世界规则",
            Tier0bActorBytes: "角色人设",
            Tier1aEpochLedgerBytes: "",
            Tier1bHistory: [new CanonicalMessage("user", "上一轮"), new CanonicalMessage("assistant", "上一轮回复", "chihiro")],
            CurrentUserPureMessage: new CanonicalMessage("user", "你好\n\n"),
            Tier2EphemeralTailStage: "<|stage_context|>\n[状态] 心绪微暖",
            PinSlotKey: "s1:chihiro:base",
            ActiveLoraAdapterId: null,
            Mode: EngineMode.Companion);

        var sb = new StringBuilder();
        await foreach (var chunk in adapter.StreamPureActorAsync(payload, new ActorGenerationOptions(MaxTokens: 180), CancellationToken.None))
        {
            sb.Append(chunk.DeltaText);
        }

        Assert.Equal("阁下安好。", sb.ToString());
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal(180 + 256, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());

        var msgs = root.GetProperty("messages");
        Assert.Equal("system", msgs[0].GetProperty("role").GetString());
        Assert.Equal("user", msgs[msgs.GetArrayLength() - 1].GetProperty("role").GetString());
        // No mid/trailing system message after index 0
        for (int i = 1; i < msgs.GetArrayLength(); i++)
        {
            Assert.NotEqual("system", msgs[i].GetProperty("role").GetString());
        }
        string tailUser = msgs[msgs.GetArrayLength() - 1].GetProperty("content").GetString()!;
        Assert.Contains("你好", tailUser);
        Assert.Contains("<|stage_context|>", tailUser);
    }

    [Fact]
    public async Task SleepOrchestrator_MarksTurnTainted_WhenCharacterVoiceAnchorRuleViolated()
    {
        var store = new TimelineDagStore();
        await store.InitializeAndLoadAsync();

        var cepackStore = new CepackStore();
        byte[] chihiroBytes = BuildSampleCepackBytes(
            characterId: "chihiro_lint",
            name: "千寻",
            tier0b: "你是千寻。",
            voiceAnchors:
            [
                new RegexScriptEntry("chihiro_no_brackets", @"（[^）\r\n]{1,40}）", "", ["voice_lint"], true, "千寻严禁使用括号描写神态动作"),
                new RegexScriptEntry("chihiro_forbidden_words", @"(?:凡人|神谕)", "", ["voice_lint"], true, "千寻严禁使用凡人或神谕")
            ]);
        cepackStore.LoadCepackBytes(chihiroBytes, register: true);

        var sid = Guid.NewGuid();
        double t0 = 1_700_000_000.0;
        _ = await store.CreateSessionAsync(sid, "chihiro_lint", EngineMode.Companion, t0);

        var violatingEnv = new TurnEnvelope(
            "env_viol", 0, "room", "chihiro_lint", ["user", "chihiro_lint"],
            ImmutableDictionary<string, string>.Empty,
            [new ChannelSpan("s0", ChannelKind.PublicSpeech, "（轻轻叹了口气）凡人，夜色深了，早些歇息吧。", ["user", "chihiro_lint"], ImmutableArray<string>.Empty)],
            t0 + 60, 0.0);
        var violNode = await store.CommitTurnAsync(
            sid, EngineMode.Companion, t0 + 60, null, "room", violatingEnv, ImmutableDictionary<string, float>.Empty);

        var orchestrator = new SleepOrchestrator(linter: new VoiceCraftLinter());
        var res = await orchestrator.RunSleepCycleAsync(
            store,
            store,
            cepackStore,
            new SleepRunRequest(sid, "chihiro_lint", violNode.NodeId, violNode.NodeId, t0 + 3600, TurnNodeIdsToLint: [violNode.NodeId]),
            new SleepRunOptions(RunDpoRedaction: false, PersistProposals: true));

        Assert.Contains(violNode.NodeId, res.TaintedNodeIds);
        Assert.True(store.GetNode(violNode.NodeId)!.TaintedTurn);
        Assert.Contains(res.LintedTurns[0].Result.Violations, v => v.Category == VoiceLintCategory.CharacterVoiceRuleViolation);
        Assert.Contains(res.PersistedProposals, p => p.Content.Contains("千寻严禁使用括号描写神态动作", StringComparison.Ordinal));
    }

    private sealed class CaptureStubHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return responder(body);
        }
    }
}
