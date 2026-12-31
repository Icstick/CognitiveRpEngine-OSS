using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Workbench;
using CognitiveRp.Workbench.Endpoints;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CognitiveRp.UnitTests.Workbench;

public sealed class WorkbenchSecurityAndApiTests
{
    private sealed record PendingApprovalEnvelope(Guid SessionId, uint HeadNodeId, int Count, List<PendingApprovalItemDto> Items);

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<(WebApplication App, HttpClient Client, string Token)> StartTestHostAsync(TempWorkspaceDir tmp)
    {
        var contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        var app = WorkbenchHostBuilder.Build(
            ["--contentRoot", contentRoot],
            configureOptions: opts =>
            {
                opts.BindHost = "127.0.0.1";
                opts.Port = 0;
                opts.DatabasePath = tmp.FilePath("workbench.db");
                opts.DpoKeyPath = tmp.FilePath("dpo_staging.key");
                opts.UseMockGateway = true;
            });

        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var baseUrl = addresses?.FirstOrDefault() ?? throw new InvalidOperationException("Workbench test server did not expose a bound address.");
        var token = app.Services.GetRequiredService<WorkbenchAuthTokenService>().Token;

        var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (app, client, token);
    }

    [Fact]
    public async Task SecurityGuard_EnforcesBearer401_NonLoopbackOriginAndHost403_ZeroWildcardCors()
    {
        using var tmp = new TempWorkspaceDir("wb_sec");
        var (app, client, token) = await StartTestHostAsync(tmp);
        try
        {
            using var unauthClient = new HttpClient { BaseAddress = client.BaseAddress };

            // 1. Missing Bearer -> 401
            var noAuthResp = await unauthClient.GetAsync("/api/workbench/capabilities");
            Assert.Equal(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);

            // 2. Wrong Bearer -> 401
            using var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/api/workbench/capabilities");
            wrongReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid_token");
            var wrongResp = await unauthClient.SendAsync(wrongReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);

            // 3. Non-loopback Origin (even with valid Bearer) -> 403 + zero wildcard CORS
            using var evilOriginReq = new HttpRequestMessage(HttpMethod.Get, "/api/workbench/capabilities");
            evilOriginReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            evilOriginReq.Headers.Add("Origin", "https://evil.example");
            var evilOriginResp = await unauthClient.SendAsync(evilOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilOriginResp.StatusCode);
            Assert.False(evilOriginResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var corsVals) && corsVals.Contains("*"));

            // 4. Non-loopback Host -> 403
            using var evilHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/workbench/capabilities");
            evilHostReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            evilHostReq.Headers.Host = "evil.example:5179";
            var evilHostResp = await unauthClient.SendAsync(evilHostReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilHostResp.StatusCode);

            // 5. Root shell GET / returns Cache-Control: no-store without wildcard CORS
            var shellResp = await unauthClient.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, shellResp.StatusCode);
            Assert.True(shellResp.Headers.CacheControl?.NoStore ?? false);
            Assert.False(shellResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var shellCors) && shellCors.Contains("*"));

            // 6. Capabilities discovery lists Core + Companion + Theatre + Approval modules
            var caps = await client.GetFromJsonAsync<WorkbenchCapabilitiesResponse>("/api/workbench/capabilities", JsonOpts);
            Assert.NotNull(caps);
            Assert.True(caps!.Modules.Count >= 4);
            Assert.Contains(caps.ClientScripts, s => s.Contains("companion", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(caps.ClientScripts, s => s.Contains("theatre", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SecurityGuard_RejectsCrossPortLoopbackOrigin_AndNeverBootstrapsTokenForCrossOrigin()
    {
        using var tmp = new TempWorkspaceDir("wb_cors_scope");
        var (app, client, _) = await StartTestHostAsync(tmp);
        try
        {
            Uri ownUri = client.BaseAddress!;
            string otherOrigin = $"http://127.0.0.1:{(ownUri.Port == 49999 ? 49998 : 49999)}";
            using var unauth = new HttpClient { BaseAddress = client.BaseAddress };

            // Another service on a different loopback port is a different origin, not a trusted sibling.
            using var crossPort = new HttpRequestMessage(HttpMethod.Get, "/admin");
            crossPort.Headers.TryAddWithoutValidation("Origin", otherOrigin);
            using HttpResponseMessage crossPortResp = await unauth.SendAsync(crossPort);
            Assert.Equal(HttpStatusCode.Forbidden, crossPortResp.StatusCode);
            Assert.False(crossPortResp.Headers.Contains("Access-Control-Allow-Origin"));

            using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/admin/config");
            preflight.Headers.TryAddWithoutValidation("Origin", otherOrigin);
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using HttpResponseMessage preflightResp = await unauth.SendAsync(preflight);
            Assert.Equal(HttpStatusCode.Forbidden, preflightResp.StatusCode);
            Assert.False(preflightResp.Headers.Contains("Access-Control-Allow-Origin"));
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }

        // Even when an operator explicitly allows a cross-origin frontend, it gets plain HTML, never the admin token.
        using var tmp2 = new TempWorkspaceDir("wb_cors_explicit");
        string contentRoot = Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench");
        string allowedOrigin = "https://trusted.example";
        WebApplication app2 = WorkbenchHostBuilder.Build(
            [
                "--contentRoot", contentRoot,
                "--urls=http://127.0.0.1:0",
                "--allowed-origins=" + allowedOrigin
            ],
            opts =>
            {
                opts.BindHost = "127.0.0.1";
                opts.Port = 0;
                opts.DatabasePath = tmp2.FilePath("wb2.db");
                opts.DpoKeyPath = tmp2.FilePath("dpo2.key");
                opts.UseMockGateway = true;
            });
        await app2.StartAsync();
        try
        {
            string baseUrl = app2.Urls.First().TrimEnd('/');
            using var plain = new HttpClient { BaseAddress = new Uri(baseUrl) };
            using var explicitOriginReq = new HttpRequestMessage(HttpMethod.Get, "/admin");
            explicitOriginReq.Headers.TryAddWithoutValidation("Origin", allowedOrigin);
            using HttpResponseMessage explicitOriginResp = await plain.SendAsync(explicitOriginReq);
            Assert.Equal(HttpStatusCode.OK, explicitOriginResp.StatusCode);
            Assert.Equal(allowedOrigin, explicitOriginResp.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.DoesNotContain("window.__BOOTSTRAP_TOKEN__", await explicitOriginResp.Content.ReadAsStringAsync());

            using var crossSiteReq = new HttpRequestMessage(HttpMethod.Get, "/admin");
            crossSiteReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            using HttpResponseMessage crossSiteResp = await plain.SendAsync(crossSiteReq);
            Assert.Equal(HttpStatusCode.OK, crossSiteResp.StatusCode);
            Assert.DoesNotContain("window.__BOOTSTRAP_TOKEN__", await crossSiteResp.Content.ReadAsStringAsync());

            using var sameOriginReq = new HttpRequestMessage(HttpMethod.Get, "/admin");
            sameOriginReq.Headers.TryAddWithoutValidation("Origin", baseUrl);
            sameOriginReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            using HttpResponseMessage sameOriginResp = await plain.SendAsync(sameOriginReq);
            Assert.Equal(HttpStatusCode.OK, sameOriginResp.StatusCode);
            Assert.Contains("window.__BOOTSTRAP_TOKEN__", await sameOriginResp.Content.ReadAsStringAsync());
        }
        finally
        {
            await app2.StopAsync();
            await app2.DisposeAsync();
        }
    }

    [Fact]
    public void AdminConsole_EscapesUntrustedTotemTriggersBeforeHtmlInterpolation()
    {
        string adminJs = File.ReadAllText(Path.Combine(TestRepoLocator.FindRepoRoot(), "src", "Workbench", "wwwroot", "js", "admin.js"));
        Assert.Contains("(t.triggers || []).map(esc).join(', ')", adminJs, StringComparison.Ordinal);
        Assert.DoesNotContain("(t.triggers || []).join(', ')", adminJs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParseAmbiguity_PreviewOverridesZeroPrefixInvalidation_Aura_Matrix_AndApprovalWork()
    {
        using var tmp = new TempWorkspaceDir("wb_api");
        var (app, client, _) = await StartTestHostAsync(tmp);
        try
        {
            // 1. /api/turn/parse fails closed on dangling brackets
            var parseResp = await client.PostAsJsonAsync("/api/turn/parse", new TurnParseRequest(
                SceneId: "s1",
                SpeakerId: "user",
                PresentCast: ["user", "chihiro"],
                KnownCast: ["user", "chihiro"],
                PrimaryText: "我看了她一眼（内心：还没说完"),
                JsonOpts);
            parseResp.EnsureSuccessStatusCode();
            var parsed = await parseResp.Content.ReadFromJsonAsync<TurnParseResponse>(JsonOpts);
            Assert.NotNull(parsed);
            Assert.True(parsed!.RequiresUserConfirmation);
            Assert.NotEmpty(parsed.Ambiguities);

            // 2. Companion session -> /api/companion/aura/{id} qualitative default vs ?peek=true
            var compCreate = await client.PostAsJsonAsync("/api/session/create", new CreateSessionRequest(
                CharacterId: "chihiro",
                Mode: EngineMode.Companion,
                InitialSceneLabel: "living_room"), JsonOpts);
            compCreate.EnsureSuccessStatusCode();
            var compSession = await compCreate.Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts);
            Assert.NotNull(compSession);

            var auraDefault = await client.GetFromJsonAsync<CompanionAuraResponse>($"/api/companion/aura/{compSession!.SessionId}", JsonOpts);
            Assert.NotNull(auraDefault);
            Assert.False(auraDefault!.PeekEnabled);
            Assert.Null(auraDefault.PeekDebug);
            Assert.False(string.IsNullOrWhiteSpace(auraDefault.AuraLabel));

            var auraPeek = await client.GetFromJsonAsync<CompanionAuraResponse>($"/api/companion/aura/{compSession.SessionId}?peek=true", JsonOpts);
            Assert.NotNull(auraPeek);
            Assert.True(auraPeek!.PeekEnabled);
            Assert.NotNull(auraPeek.PeekDebug);
            Assert.NotEmpty(auraPeek.PeekDebug!.State6D);

            // 3. Theatre session -> /api/turn/preview with UserOverrides preserves Tier0Hash & Tier1Hash
            var theatreCreate = await client.PostAsJsonAsync("/api/session/create", new CreateSessionRequest(
                CharacterId: "sora",
                Mode: EngineMode.NarrativeRp,
                InitialSceneLabel: "study",
                PresentCast: ["user", "sora", "rin"],
                IsNoLoraEnsemble: true), JsonOpts);
            theatreCreate.EnsureSuccessStatusCode();
            var theatreSession = await theatreCreate.Content.ReadFromJsonAsync<SessionCreateResponse>(JsonOpts);
            Assert.NotNull(theatreSession);

            // Seed a memory row + belief row + pending approval row via TimelineDagStore / ICowRecordStore
            var dagStore = app.Services.GetRequiredService<TimelineDagStore>();
            await dagStore.AppendAsync(TestDataFactory.MakeEsk(
                0, "esk:h:wb_mem_1", theatreSession!.HeadNodeId, "sora", ["sora", "user"], "书桌抽屉里压着半张旧电报。"));
            await dagStore.AppendAsync(new DyadicBeliefFrameRow(
                0, "dyadic_belief:h:wb_1", theatreSession.HeadNodeId, null, [theatreSession.HeadNodeId],
                "sora", "rin", "rin took the ledger", SecondOrderStance.PretendUnaware, 0.9f, "wait", ImmutableArray<string>.Empty));
            var pendingProposal = ProspectiveLedgerRow.Create(
                0, "ledger:h:wb_pending_1", theatreSession.HeadNodeId, null, [theatreSession.HeadNodeId],
                "taboo", "private", "禁止在对话里使用治疗腔说教。", "pending", ApprovalStatus.PendingApproval,
                1_700_000_000, 0, 86400, 7200);
            await dagStore.AppendAsync(pendingProposal);

            var previewBaseResp = await client.PostAsJsonAsync("/api/turn/preview", new TurnPreviewRequest(
                SessionId: theatreSession.SessionId,
                QueryText: "电报在抽屉里吗",
                ViewerActorId: "sora"), JsonOpts);
            previewBaseResp.EnsureSuccessStatusCode();
            var previewBase = await previewBaseResp.Content.ReadFromJsonAsync<TurnPreviewResponse>(JsonOpts);
            Assert.NotNull(previewBase);

            var previewOverriddenResp = await client.PostAsJsonAsync("/api/turn/preview", new TurnPreviewRequest(
                SessionId: theatreSession.SessionId,
                QueryText: "电报在抽屉里吗",
                ViewerActorId: "sora",
                Overrides: new UserOverridesDto(
                    PinnedKeys: ["esk:h:wb_mem_1"],
                    MutedKeys: Array.Empty<string>(),
                    DirectorSlip: "先压低视线，不要立刻翻抽屉。")), JsonOpts);
            previewOverriddenResp.EnsureSuccessStatusCode();
            var previewOverridden = await previewOverriddenResp.Content.ReadFromJsonAsync<TurnPreviewResponse>(JsonOpts);
            Assert.NotNull(previewOverridden);

            Assert.Equal(previewBase!.Tier0Hash, previewOverridden!.Tier0Hash);
            Assert.Equal(previewBase.Tier1Hash, previewOverridden.Tier1Hash);
            Assert.True(previewOverridden.Bp4CachePreserved);
            Assert.Contains("先压低视线", previewOverridden.Tier2Preview);

            // 4. Theatre Epistemic Matrix & DAG Diff
            var matrix = await client.GetFromJsonAsync<TheatreEndpoints.EpistemicMatrixResponse>(
                $"/api/theatre/epistemic-matrix/{theatreSession.SessionId}", JsonOpts);
            Assert.NotNull(matrix);
            Assert.NotEmpty(matrix!.Secrets);

            var forkResp = await client.PostAsJsonAsync("/api/dag/fork", new DagForkRequest(
                theatreSession.SessionId, "alt_wb", theatreSession.HeadNodeId, Checkout: true), JsonOpts);
            forkResp.EnsureSuccessStatusCode();
            await dagStore.AppendAsync(new DyadicBeliefFrameRow(
                0, "dyadic_belief:h:wb_2", theatreSession.HeadNodeId, null, [theatreSession.HeadNodeId],
                "rin", "sora", "secret route", SecondOrderStance.UnilateralSecret, 0.8f, null, ImmutableArray<string>.Empty));

            var diff = await client.GetFromJsonAsync<TheatreEndpoints.DagWorldlineDiffResponse>(
                $"/api/dag/diff?sessionId={theatreSession.SessionId}&branchA=main&branchB=alt_wb", JsonOpts);
            Assert.NotNull(diff);
            Assert.Equal("main", diff!.BranchA);
            Assert.Equal("alt_wb", diff.BranchB);

            // 5. Approval Desk pending & decide
            var pendingEnv = await client.GetFromJsonAsync<PendingApprovalEnvelope>(
                $"/api/approval/pending/{theatreSession.SessionId}", JsonOpts);
            Assert.NotNull(pendingEnv);
            var targetItem = Assert.Single(pendingEnv!.Items, p => p.LogicalKey == "ledger:h:wb_pending_1");

            var decideResp = await client.PostAsJsonAsync(
                $"/api/approval/{Uri.EscapeDataString(targetItem.Id)}/decide",
                new ApprovalDecideRequest(theatreSession.SessionId, "approve", "verified"),
                JsonOpts);
            decideResp.EnsureSuccessStatusCode();

            var pendingAfter = await client.GetFromJsonAsync<PendingApprovalEnvelope>(
                $"/api/approval/pending/{theatreSession.SessionId}", JsonOpts);
            Assert.DoesNotContain(pendingAfter!.Items, p => p.LogicalKey == "ledger:h:wb_pending_1");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
