using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Multimodal;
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
using CognitiveRp.Workbench.Endpoints;
using CognitiveRp.Workbench.Security;
using CognitiveRp.Workbench.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CognitiveRp.Workbench;

public partial class Program
{
    public static async Task Main(string[] args)
    {
        WebApplication app = WorkbenchHostBuilder.Build(args);
        await app.StartAsync().ConfigureAwait(false);

        WorkbenchOptions opts = app.Services.GetRequiredService<WorkbenchOptions>();
        if (opts.LaunchWebView2)
        {
            string? addr = app.Urls.FirstOrDefault(u => u.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
                           ?? app.Urls.FirstOrDefault();
            if (addr is not null && Uri.TryCreate(addr, UriKind.Absolute, out Uri? uri))
            {
                WebView2Launcher.TryLaunch(uri, out _);
            }
        }

        await app.WaitForShutdownAsync().ConfigureAwait(false);
    }
}

public static class WorkbenchHostBuilder
{
    public static WebApplication Build(
        string[] args,
        Action<WorkbenchOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null)
    {
        WorkbenchOptions options = ParseOptions(args);
        configureOptions?.Invoke(options);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        // Bind strictly to 127.0.0.1:{Port} when not explicitly overridden by --urls or ASPNETCORE_URLS
        bool hasExplicitUrls = args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)) ||
                               !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
        if (!hasExplicitUrls)
        {
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, options.Port);
            });
        }

        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        RegisterCoreServices(builder.Services, options);
        DiscoverAndRegisterEndpointModules(builder.Services);
        configureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        ConfigurePipeline(app);

        // Ensure SQLite schema, DAG state, global shared memory, life/physiology state & persisted .cepack packages are loaded synchronously before serving requests
        TimelineDagStore dagStore = app.Services.GetRequiredService<TimelineDagStore>();
        dagStore.InitializeAndLoadAsync().GetAwaiter().GetResult();
        SqliteGlobalSharedMemoryStore globalSharedStore = app.Services.GetRequiredService<SqliteGlobalSharedMemoryStore>();
        globalSharedStore.InitializeAndLoadAsync().GetAwaiter().GetResult();
        SqliteCompanionLifeStateStore lifeStateStore = app.Services.GetRequiredService<SqliteCompanionLifeStateStore>();
        lifeStateStore.InitializeAndLoadAsync().GetAwaiter().GetResult();
        CepackStore cepackStore = app.Services.GetRequiredService<CepackStore>();
        cepackStore.InitializeAndLoadAsync().GetAwaiter().GetResult();

        string? autoCepackPath = Environment.GetEnvironmentVariable("COGNITIVE_CEPACK_PATH");
        if (!string.IsNullOrWhiteSpace(autoCepackPath) &&
            File.Exists(autoCepackPath) &&
            cepackStore.GetPackage(options.DefaultOneBotCharacterId) is null)
        {
            WorkbenchSessionService sessions = app.Services.GetRequiredService<WorkbenchSessionService>();
            sessions.ImportCepack(Path.GetFileName(autoCepackPath), File.ReadAllBytes(autoCepackPath));
        }

        // Pre-hydrate all persisted SQLite sessions, homeostasis anchors & persisted physiology/life state before serving traffic
        app.Services.GetRequiredService<WorkbenchSessionService>().HydratePersistedSessions();
        app.Services.GetRequiredService<CompanionDriver>().HydratePhysiologyForCharacter(options.DefaultOneBotCharacterId);

        // Load persisted WebUI runtime config overrides (if any) cleanly on top of startup defaults
        app.Services.GetRequiredService<RuntimeConfigService>().InitializeAndLoadAsync().GetAwaiter().GetResult();

        return app;
    }

    public static void RegisterCoreServices(IServiceCollection services, WorkbenchOptions options)
    {
        services.AddSingleton(options);
        services.TryAddSingleton(sp => new WorkbenchAuthTokenService(sp.GetRequiredService<WorkbenchOptions>().InitialBearerToken));

        services.TryAddSingleton<IClockProvider>(sp => sp.GetRequiredService<WorkbenchOptions>().CustomClock ?? new SystemClockProvider());

        services.TryAddSingleton(sp => new SqliteSingleWriterActor(sp.GetRequiredService<WorkbenchOptions>().DatabasePath));
        services.TryAddSingleton<TimelineDagStore>(sp =>
        {
            WorkbenchOptions o = sp.GetRequiredService<WorkbenchOptions>();
            return new TimelineDagStore(
                sp.GetRequiredService<SqliteSingleWriterActor>(),
                new TimelineHotWindowOptions(
                    Enabled: o.TimelineHotWindowEnabled,
                    MaxHotNodesPerSession: o.TimelineHotWindowMaxNodes,
                    MinHotWindowHours: o.TimelineHotWindowMinHours));
        });
        services.TryAddSingleton<ITimelineReadStore>(sp => sp.GetRequiredService<TimelineDagStore>());
        services.TryAddSingleton<ICowRecordStore>(sp => sp.GetRequiredService<TimelineDagStore>());
        services.TryAddSingleton<IProactiveQueueStore>(sp => sp.GetRequiredService<TimelineDagStore>());

        services.TryAddSingleton(sp => new SqliteGlobalSharedMemoryStore(sp.GetRequiredService<SqliteSingleWriterActor>()));
        services.TryAddSingleton<IGlobalSharedMemoryStore>(sp => sp.GetRequiredService<SqliteGlobalSharedMemoryStore>());
        services.TryAddSingleton(sp => new SqliteCompanionLifeStateStore(sp.GetRequiredService<SqliteSingleWriterActor>()));
        services.TryAddSingleton<ICompanionLifeStateStore>(sp => sp.GetRequiredService<SqliteCompanionLifeStateStore>());

        services.TryAddSingleton(sp => new CepackStore(sp.GetRequiredService<SqliteSingleWriterActor>()));
        services.TryAddSingleton<ICepackAssetStore>(sp => sp.GetRequiredService<CepackStore>());

        services.TryAddSingleton<IStaticTextEmbedder>(sp =>
        {
            WorkbenchOptions o = sp.GetRequiredService<WorkbenchOptions>();
            string? weightsPath = ResolveModel2VecWeightsPath(o);
            StaticTextEmbedder embedder;
            try
            {
                embedder = new StaticTextEmbedder(weightsPath);
            }
            catch
            {
                // Graceful fallback to built-in lexicon if weights file is corrupted/unreadable
                embedder = new StaticTextEmbedder();
            }
            embedder.UseModel2Vec = o.UseModel2VecEmbeddings;
            return embedder;
        });
        services.TryAddSingleton(sp => new HybridRetrievalPipeline(sp.GetRequiredService<IStaticTextEmbedder>()));
        services.TryAddSingleton<ITokenCounter>(_ => new CompositeTokenCounter());
        services.TryAddSingleton(sp => new StageAssembler(sp.GetRequiredService<ITokenCounter>()));

        services.TryAddSingleton<UsageMeteringModelGateway>(sp =>
        {
            WorkbenchOptions opts = sp.GetRequiredService<WorkbenchOptions>();
            IModelGateway inner;
            string effectiveModel = opts.ActorModel;
            string effectivePreCortex = string.IsNullOrWhiteSpace(opts.PreCortexModel) ? effectiveModel : opts.PreCortexModel;

            if (opts.CustomGateway is not null)
            {
                inner = opts.CustomGateway;
            }
            else if (string.Equals(opts.GatewayKind, "local-lora-fallback", StringComparison.OrdinalIgnoreCase))
            {
                string fallbackModel = string.IsNullOrWhiteSpace(opts.FallbackModel)
                    ? "deepseek-v4-flash"
                    : opts.FallbackModel.Trim();
                effectiveModel = $"local-lora-{opts.LocalLoraId}->{fallbackModel}";
                effectivePreCortex = fallbackModel;

                var cloudFallback = new DeepSeekPrefixAdapter(new DeepSeekPrefixOptions
                {
                    BaseUrl = new Uri(opts.FallbackGatewayBaseUrl ?? "https://api.deepseek.com"),
                    ActorModel = fallbackModel,
                    PreCortexModel = fallbackModel,
                    DisableThinking = true,
                    ApiKey = !string.IsNullOrWhiteSpace(opts.GatewayApiKey)
                        ? opts.GatewayApiKey
                        : Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")
                });

                inner = new LocalLoraCloudFallbackGateway(
                    new LocalLoraCloudFallbackOptions
                    {
                        LocalBaseUrl = new Uri(opts.LocalLoraBaseUrl ?? "http://127.0.0.1:8089"),
                        LocalLoraId = opts.LocalLoraId,
                        LocalPlannerLoraId = opts.LocalPlannerLoraId
                    },
                    cloudFallback,
                    fallbackModel);
            }
            else if (string.Equals(opts.GatewayKind, "deepseek", StringComparison.OrdinalIgnoreCase))
            {
                effectiveModel = string.IsNullOrWhiteSpace(opts.ActorModel) ||
                                 string.Equals(opts.ActorModel, "qwen3-4b-rpg-roleplay-v2", StringComparison.Ordinal)
                    ? "deepseek-v4-flash"
                    : opts.ActorModel;
                effectivePreCortex = string.IsNullOrWhiteSpace(opts.PreCortexModel) ? effectiveModel : opts.PreCortexModel;

                inner = new DeepSeekPrefixAdapter(new DeepSeekPrefixOptions
                {
                    BaseUrl = new Uri(opts.GatewayBaseUrl ?? "https://api.deepseek.com"),
                    ActorModel = effectiveModel,
                    PreCortexModel = effectivePreCortex,
                    DisableThinking = opts.EnableThinking != true,
                    ApiKey = !string.IsNullOrWhiteSpace(opts.GatewayApiKey)
                        ? opts.GatewayApiKey
                        : Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")
                });
            }
            else if (string.Equals(opts.GatewayKind, "openai", StringComparison.OrdinalIgnoreCase))
            {
                Tier2PlacementPolicy placement = opts.Tier2Placement != Tier2PlacementPolicy.TrailingSystem
                    ? opts.Tier2Placement
                    : (opts.OpenAiLocalRpgCompat ? Tier2PlacementPolicy.AppendToTailUser : Tier2PlacementPolicy.TrailingSystem);
                bool? enableThinking = opts.EnableThinking ?? (opts.OpenAiLocalRpgCompat ? false : null);
                int headroom = opts.ReasoningTokenHeadroom > 0
                    ? opts.ReasoningTokenHeadroom
                    : (opts.OpenAiLocalRpgCompat ? 256 : 0);

                inner = new OpenAiCompatibleAdapter(new OpenAiCompatibleOptions
                {
                    BaseUrl = new Uri(opts.GatewayBaseUrl ?? "http://127.0.0.1:1234"),
                    ActorModel = effectiveModel,
                    PreCortexModel = effectivePreCortex,
                    ApiKey = opts.GatewayApiKey,
                    FoldTier2IntoUserTail = opts.OpenAiLocalRpgCompat,
                    StripLocalRpgWrapperTags = opts.OpenAiLocalRpgCompat,
                    Tier2Placement = placement,
                    EnableThinking = enableThinking,
                    ReasoningTokenHeadroom = headroom
                });
            }
            else if (string.Equals(opts.GatewayKind, "llamacpp", StringComparison.OrdinalIgnoreCase))
            {
                inner = new LlamaCppSlotAdapter(new LlamaCppSlotOptions
                {
                    BaseUrl = new Uri(opts.GatewayBaseUrl ?? "http://127.0.0.1:8080"),
                    ModelName = effectiveModel
                });
            }
            else
            {
                inner = new MockModelGateway(sp.GetRequiredService<ITokenCounter>());
            }

            var metered = new UsageMeteringModelGateway(
                inner,
                sp.GetRequiredService<SqliteSingleWriterActor>(),
                sp.GetRequiredService<IClockProvider>(),
                opts.GatewayKind,
                effectiveModel,
                effectivePreCortex);
            if (inner is LocalLoraCloudFallbackGateway localLoraGw)
            {
                localLoraGw.OnAuxiliaryUsage = metered.RecordAuxiliaryUsageAsync;
            }
            return metered;
        });
        services.TryAddSingleton<IModelGateway>(sp => sp.GetRequiredService<UsageMeteringModelGateway>());
        services.TryAddSingleton<IGroupAirPlanner>(sp =>
        {
            UsageMeteringModelGateway metered = sp.GetRequiredService<UsageMeteringModelGateway>();
            if (metered.InnerGateway is IGroupAirPlanner gwPlanner)
            {
                return gwPlanner;
            }
            WorkbenchOptions opts = sp.GetRequiredService<WorkbenchOptions>();
            if (!opts.UseMockGateway &&
                !string.Equals(opts.GatewayKind, "mock", StringComparison.OrdinalIgnoreCase))
            {
                return new CloudGroupAirPlanner(
                    metered,
                    sp.GetRequiredService<IClockProvider>(),
                    metered.PreCortexModel,
                    opts.BotAliases.FirstOrDefault() ?? "千寻",
                    opts.PlannerTemperature,
                    opts.PlannerMaxWindowSize);
            }
            return NullGroupAirPlanner.Instance;
        });
        services.TryAddSingleton<IParalinguisticCueBus, ParalinguisticCueBus>();

        services.TryAddSingleton(sp => new SpeculativePreCortexCoordinator(sp.GetRequiredService<ICowRecordStore>()));
        services.TryAddSingleton(sp => new DpoStagingCollector(
            sp.GetRequiredService<WorkbenchOptions>().DpoKeyPath,
            sp.GetRequiredService<SqliteSingleWriterActor>()));

        // Companion & Theatre mode drivers (extensible by M1/M2 endpoints without editing Program.cs)
        services.TryAddSingleton(sp => new CompanionHomeostasisEngine(
            sp.GetRequiredService<IClockProvider>(),
            sp.GetRequiredService<ICepackAssetStore>(),
            WorkbenchSessionService.DefaultCharacterId,
            useAutonomousCircadianFallback: sp.GetRequiredService<WorkbenchOptions>().UseAutonomousCircadian));
        services.TryAddSingleton(sp => new CompanionLedgerService(
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetService<IGlobalSharedMemoryStore>()));
        services.TryAddSingleton(sp => new CompanionLifeEngine(
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetRequiredService<ICompanionLifeStateStore>(),
            sp.GetRequiredService<IClockProvider>()));
        services.TryAddSingleton(sp => new CompanionContextRenderer(
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetRequiredService<CompanionLedgerService>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetService<CompanionLifeEngine>()));
        services.TryAddSingleton<GroupAirReadingGate>();
        services.TryAddSingleton(sp => new CompanionProactiveScheduler(
            sp.GetRequiredService<IProactiveQueueStore>(),
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<ITimelineReadStore>(),
            sp.GetRequiredService<CompanionLedgerService>(),
            sp.GetRequiredService<CompanionContextRenderer>(),
            sp.GetRequiredService<IClockProvider>()));
        services.TryAddSingleton(sp => new CompanionDriver(
            sp.GetRequiredService<CompanionHomeostasisEngine>(),
            sp.GetRequiredService<CompanionContextRenderer>(),
            sp.GetRequiredService<GroupAirReadingGate>(),
            sp.GetRequiredService<CompanionLedgerService>(),
            sp.GetRequiredService<CompanionProactiveScheduler>(),
            sp.GetRequiredService<ITimelineReadStore>(),
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetService<CompanionLifeEngine>(),
            sp.GetService<ICompanionLifeStateStore>()));

        services.TryAddSingleton(sp => new TheatreDriver(
            sp.GetRequiredService<ITimelineReadStore>(),
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetRequiredService<IModelGateway>()));

        services.TryAddSingleton<WorkbenchSessionService>();

        // SleepDirector & OneBot v11 MaiBot replacement channel stack
        services.TryAddSingleton(sp => new SleepOrchestrator(tokenCounter: sp.GetRequiredService<ITokenCounter>()));
        services.TryAddSingleton(sp =>
        {
            WorkbenchOptions o = sp.GetRequiredService<WorkbenchOptions>();
            return new OneBotOptions
            {
                WsUrl = o.OneBotWsUrl,
                AccessToken = o.OneBotAccessToken,
                OwnerQqId = o.OwnerQqId,
                BotQqId = o.BotQqId,
                DefaultCharacterId = o.DefaultOneBotCharacterId,
                BotAliases = [.. o.BotAliases],
                AllowedGroupIds = [.. o.OneBotAllowedGroups],
                AllowedPrivateUserIds = [.. o.OneBotAllowedPrivateUsers],
                IgnoredUserIds = [.. o.OneBotIgnoredUsers],
                IgnoredBotQqIds = [.. o.OneBotIgnoredBots],
                EnablePokeReaction = o.OneBotEnablePokeReaction,
                ShadowReadOnlyMode = o.OneBotShadowReadOnly,
                DebounceWindowMs = o.OneBotDebounceMs,
                MaxOutboundBubbles = o.OneBotMaxOutboundBubbles,
                StripOutboundBrackets = o.StripOutboundBrackets,
                GroupUnmentionedCooldownSeconds = o.GroupUnmentionedCooldownSeconds,
                GroupUnmentionedMinUnread = o.GroupUnmentionedMinUnread,
                GroupFollowUpWindowSeconds = o.GroupFollowUpWindowSeconds,
                DailySleepReviewHour = o.DailySleepReviewHour,
                NightlySleepTokenBudget = o.NightlySleepTokenBudget,
                PerSessionSleepTimeoutSeconds = o.PerSessionSleepTimeoutSeconds,
                SleepReviewOutputDir = o.SleepReviewOutputDir
            };
        });
        services.TryAddSingleton<RuntimeConfigService>();
        services.TryAddSingleton<IOneBotTurnExecutor, WorkbenchOneBotTurnExecutor>();
        services.TryAddSingleton(sp => new MaiBotCommandRouter(
            sp.GetRequiredService<OneBotOptions>(),
            sp.GetRequiredService<CompanionDriver>(),
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<ITimelineReadStore>(),
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetRequiredService<IProactiveQueueStore>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetRequiredService<SleepOrchestrator>(),
            sp.GetRequiredService<SqliteSingleWriterActor>(),
            sp.GetService<IModelGateway>()));
        services.TryAddSingleton(sp => new MaiBotLegacyMigrator(
            sp.GetRequiredService<CepackStore>(),
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<CompanionLedgerService>(),
            sp.GetRequiredService<IStaticTextEmbedder>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetRequiredService<CompanionDriver>()));
        services.TryAddSingleton(sp => new OneBotGatewayService(
            sp.GetRequiredService<OneBotOptions>(),
            sp.GetRequiredService<IOneBotTurnExecutor>(),
            sp.GetRequiredService<MaiBotCommandRouter>(),
            sp.GetRequiredService<SqliteSingleWriterActor>(),
            sp.GetRequiredService<ICowRecordStore>(),
            sp.GetRequiredService<ITimelineReadStore>(),
            sp.GetRequiredService<ICepackAssetStore>(),
            sp.GetRequiredService<IClockProvider>(),
            sp.GetRequiredService<SleepOrchestrator>(),
            sp.GetService<ILogger<OneBotGatewayService>>(),
            sp.GetService<CompanionDriver>(),
            sp.GetService<IGroupAirPlanner>(),
            sp.GetService<IModelGateway>()));
        services.AddHostedService(sp => sp.GetRequiredService<OneBotGatewayService>());
    }

    public static void DiscoverAndRegisterEndpointModules(IServiceCollection services)
    {
        var moduleInterface = typeof(IEndpointModule);
        var discoveredTypes = new HashSet<Type>();

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? asmName = asm.GetName().Name;
            if (asmName is null || !asmName.StartsWith("CognitiveRp", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Type type in GetLoadableTypes(asm))
            {
                if (!type.IsAbstract && !type.IsInterface && moduleInterface.IsAssignableFrom(type))
                {
                    discoveredTypes.Add(type);
                }
            }
        }

        // Also ensure Workbench assembly itself is always scanned
        foreach (Type type in GetLoadableTypes(typeof(Program).Assembly))
        {
            if (!type.IsAbstract && !type.IsInterface && moduleInterface.IsAssignableFrom(type))
            {
                discoveredTypes.Add(type);
            }
        }

        foreach (Type modType in discoveredTypes.OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton(moduleInterface, modType));
        }
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        app.UseMiddleware<LoopbackSecurityMiddleware>();

        // Root & Admin HTML bootstrap handoff (Cache-Control: no-store, embeds CSPRNG session token on loopback only)
        app.MapGet("/", (HttpContext context, WorkbenchAuthTokenService tokenService, IWebHostEnvironment env) =>
            ServeBootstrappedHtml(context, tokenService, env, "index.html"));
        app.MapGet("/admin", (HttpContext context, WorkbenchAuthTokenService tokenService, IWebHostEnvironment env) =>
            ServeBootstrappedHtml(context, tokenService, env, "admin.html"));
        app.MapGet("/config", (HttpContext context, WorkbenchAuthTokenService tokenService, IWebHostEnvironment env) =>
            ServeBootstrappedHtml(context, tokenService, env, "admin.html"));

        app.UseStaticFiles();

        foreach (IEndpointModule module in app.Services.GetServices<IEndpointModule>())
        {
            module.MapEndpoints(app);
        }
    }

    private static IResult ServeBootstrappedHtml(
        HttpContext context,
        WorkbenchAuthTokenService tokenService,
        IWebHostEnvironment env,
        string fileName)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        string htmlPath = Path.Combine(env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), fileName);
        if (!File.Exists(htmlPath))
        {
            return Results.NotFound($"Workbench {fileName} not found.");
        }

        string html = File.ReadAllText(htmlPath);
        IPAddress? remoteIp = context.Connection.RemoteIpAddress;
        bool isLoopbackPeer = remoteIp is null || IPAddress.IsLoopback(remoteIp);
        string reqHost = context.Request.Host.Host;
        bool isLoopbackHost = string.IsNullOrEmpty(reqHost) || LoopbackSecurityMiddleware.IsLoopbackHost(reqHost);
        bool hasForwardedHeader = context.Request.Headers.ContainsKey("X-Forwarded-For") ||
                                  context.Request.Headers.ContainsKey("X-Forwarded-Host") ||
                                  context.Request.Headers.ContainsKey("Forwarded");
        bool allowBootstrapToken = isLoopbackPeer && isLoopbackHost && !hasForwardedHeader && IsSameOriginNavigation(context);

        string bootstrapScript = allowBootstrapToken
            ? $"<script>window.__BOOTSTRAP_TOKEN__ = {JsonSerializer.Serialize(tokenService.Token)};</script>"
            : string.Empty;
        html = html.Replace("<!-- __BOOTSTRAP_TOKEN_SCRIPT__ -->", bootstrapScript, StringComparison.Ordinal);

        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// The bootstrap page embeds the reusable bearer token, so only same-origin navigations
    /// may receive it. Cross-port or explicitly CORS-allowed origins still receive plain HTML.
    /// </summary>
    private static bool IsSameOriginNavigation(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Origin", out var originHeader))
        {
            string[] origins = (originHeader.ToString() ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string ownOrigin = $"{context.Request.Scheme}://{context.Request.Host.Value}".TrimEnd('/');
            if (origins.Length != 1 || !string.Equals(origins[0].TrimEnd('/'), ownOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (context.Request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite))
        {
            string site = (fetchSite.ToString() ?? string.Empty).Trim();
            if (!site.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                !site.Equals("same-origin", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }

    private static WorkbenchOptions ParseOptions(string[] args)
    {
        var opts = new WorkbenchOptions();
        foreach (string arg in args)
        {
            if (arg.Equals("--webview2", StringComparison.OrdinalIgnoreCase))
            {
                opts.LaunchWebView2 = true;
            }
            else if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--port=".Length..], out int port))
            {
                opts.Port = port;
            }
            else if (arg.StartsWith("--db=", StringComparison.OrdinalIgnoreCase))
            {
                opts.DatabasePath = arg["--db=".Length..];
            }
            else if (arg.StartsWith("--dpo-key=", StringComparison.OrdinalIgnoreCase))
            {
                opts.DpoKeyPath = arg["--dpo-key=".Length..];
            }
            else if (arg.StartsWith("--gateway=", StringComparison.OrdinalIgnoreCase))
            {
                opts.GatewayKind = arg["--gateway=".Length..].Trim();
                opts.UseMockGateway = string.Equals(opts.GatewayKind, "mock", StringComparison.OrdinalIgnoreCase);
            }
            else if (arg.StartsWith("--gateway-url=", StringComparison.OrdinalIgnoreCase))
            {
                opts.GatewayBaseUrl = arg["--gateway-url=".Length..].Trim();
            }
            else if (arg.StartsWith("--model=", StringComparison.OrdinalIgnoreCase))
            {
                opts.ActorModel = arg["--model=".Length..].Trim();
            }
            else if (arg.StartsWith("--precortex-model=", StringComparison.OrdinalIgnoreCase))
            {
                opts.PreCortexModel = arg["--precortex-model=".Length..].Trim();
            }
            else if (arg.StartsWith("--api-key=", StringComparison.OrdinalIgnoreCase))
            {
                opts.GatewayApiKey = arg["--api-key=".Length..];
            }
            else if (arg.Equals("--openai-local-rpg", StringComparison.OrdinalIgnoreCase))
            {
                opts.OpenAiLocalRpgCompat = true;
            }
            else if (arg.StartsWith("--tier2-placement=", StringComparison.OrdinalIgnoreCase))
            {
                string val = arg["--tier2-placement=".Length..].Trim().ToLowerInvariant();
                opts.Tier2Placement = val switch
                {
                    "pre-user-system" or "pre_user_system" => Tier2PlacementPolicy.PreUserSystem,
                    "append-user" or "append_user" or "append-to-tail-user" => Tier2PlacementPolicy.AppendToTailUser,
                    _ => Tier2PlacementPolicy.TrailingSystem
                };
            }
            else if (arg.Equals("--disable-thinking", StringComparison.OrdinalIgnoreCase))
            {
                opts.EnableThinking = false;
            }
            else if (arg.Equals("--enable-thinking", StringComparison.OrdinalIgnoreCase))
            {
                opts.EnableThinking = true;
            }
            else if (arg.StartsWith("--reasoning-headroom=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--reasoning-headroom=".Length..], out int headroom) &&
                     headroom >= 0)
            {
                opts.ReasoningTokenHeadroom = headroom;
            }
            else if (arg.Equals("--strip-outbound-brackets", StringComparison.OrdinalIgnoreCase))
            {
                opts.StripOutboundBrackets = true;
            }
            else if (arg.StartsWith("--allowed-hosts=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.AllowedHosts, arg["--allowed-hosts=".Length..]);
            }
            else if (arg.StartsWith("--allowed-origins=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.AllowedOrigins, arg["--allowed-origins=".Length..]);
            }
            else if (arg.StartsWith("--onebot-ws=", StringComparison.OrdinalIgnoreCase))
            {
                opts.OneBotWsUrl = arg["--onebot-ws=".Length..].Trim();
            }
            else if (arg.StartsWith("--onebot-token=", StringComparison.OrdinalIgnoreCase))
            {
                opts.OneBotAccessToken = arg["--onebot-token=".Length..].Trim();
            }
            else if (arg.StartsWith("--owner-qq=", StringComparison.OrdinalIgnoreCase))
            {
                opts.OwnerQqId = arg["--owner-qq=".Length..].Trim();
            }
            else if (arg.StartsWith("--bot-qq=", StringComparison.OrdinalIgnoreCase))
            {
                opts.BotQqId = arg["--bot-qq=".Length..].Trim();
            }
            else if (arg.StartsWith("--bot-aliases=", StringComparison.OrdinalIgnoreCase))
            {
                opts.BotAliases.Clear();
                AddCsvTokens(opts.BotAliases, arg["--bot-aliases=".Length..]);
            }
            else if (arg.StartsWith("--onebot-groups=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.OneBotAllowedGroups, arg["--onebot-groups=".Length..]);
            }
            else if (arg.StartsWith("--onebot-private-users=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.OneBotAllowedPrivateUsers, arg["--onebot-private-users=".Length..]);
            }
            else if (arg.StartsWith("--onebot-ignored-users=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.OneBotIgnoredUsers, arg["--onebot-ignored-users=".Length..]);
            }
            else if (arg.StartsWith("--onebot-ignored-bots=", StringComparison.OrdinalIgnoreCase))
            {
                AddCsvTokens(opts.OneBotIgnoredBots, arg["--onebot-ignored-bots=".Length..]);
            }
            else if (arg.StartsWith("--group-unmentioned-cooldown=", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(arg["--group-unmentioned-cooldown=".Length..], out double gCool))
            {
                opts.GroupUnmentionedCooldownSeconds = Math.Clamp(gCool, 0.0, 3600.0);
            }
            else if (arg.StartsWith("--group-unmentioned-min-unread=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--group-unmentioned-min-unread=".Length..], out int gMinUnread))
            {
                opts.GroupUnmentionedMinUnread = Math.Clamp(gMinUnread, 1, 50);
            }
            else if (arg.StartsWith("--group-followup-window=", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(arg["--group-followup-window=".Length..], out double gFollow))
            {
                opts.GroupFollowUpWindowSeconds = Math.Clamp(gFollow, 0.0, 600.0);
            }
            else if (arg.StartsWith("--planner-temperature=", StringComparison.OrdinalIgnoreCase) &&
                     float.TryParse(arg["--planner-temperature=".Length..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pTemp))
            {
                opts.PlannerTemperature = Math.Clamp(pTemp, 0.0f, 1.2f);
            }
            else if (arg.StartsWith("--planner-window=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--planner-window=".Length..], out int pWin))
            {
                opts.PlannerMaxWindowSize = Math.Clamp(pWin, 4, 48);
            }
            else if (arg.StartsWith("--companion-history-window=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--companion-history-window=".Length..], out int cHist))
            {
                opts.CompanionHistoryWindow = Math.Clamp(cHist, 32, 256);
            }
            else if (arg.StartsWith("--companion-max-epochs=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--companion-max-epochs=".Length..], out int cEpochs))
            {
                opts.CompanionMaxRetainedEpochs = Math.Clamp(cEpochs, 0, 32);
            }
            else if (arg.Equals("--disable-hot-window", StringComparison.OrdinalIgnoreCase))
            {
                opts.TimelineHotWindowEnabled = false;
            }
            else if (arg.StartsWith("--hot-window-nodes=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--hot-window-nodes=".Length..], out int hwNodes))
            {
                opts.TimelineHotWindowMaxNodes = Math.Clamp(hwNodes, 128, 50000);
            }
            else if (arg.StartsWith("--hot-window-hours=", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(arg["--hot-window-hours=".Length..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double hwHours))
            {
                opts.TimelineHotWindowMinHours = Math.Clamp(hwHours, 1.0, 720.0);
            }
            else if (arg.StartsWith("--m2v-weights=", StringComparison.OrdinalIgnoreCase))
            {
                opts.Model2VecWeightsPath = arg["--m2v-weights=".Length..].Trim();
            }
            else if (arg.Equals("--disable-m2v", StringComparison.OrdinalIgnoreCase))
            {
                opts.UseModel2VecEmbeddings = false;
            }
            else if (arg.StartsWith("--nightly-sleep-tokens=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--nightly-sleep-tokens=".Length..], out int sleepTokens))
            {
                opts.NightlySleepTokenBudget = Math.Clamp(sleepTokens, 1_000, 100_000);
            }
            else if (arg.StartsWith("--local-lora-url=", StringComparison.OrdinalIgnoreCase))
            {
                opts.LocalLoraBaseUrl = arg["--local-lora-url=".Length..].Trim();
            }
            else if (arg.StartsWith("--local-lora-id=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--local-lora-id=".Length..], out int loraId))
            {
                opts.LocalLoraId = loraId;
            }
            else if (arg.StartsWith("--local-planner-lora-id=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--local-planner-lora-id=".Length..], out int plannerLoraId))
            {
                opts.LocalPlannerLoraId = plannerLoraId;
            }
            else if (arg.StartsWith("--fallback-url=", StringComparison.OrdinalIgnoreCase))
            {
                opts.FallbackGatewayBaseUrl = arg["--fallback-url=".Length..].Trim();
            }
            else if (arg.StartsWith("--fallback-model=", StringComparison.OrdinalIgnoreCase))
            {
                opts.FallbackModel = arg["--fallback-model=".Length..].Trim();
            }
            else if (arg.Equals("--onebot-shadow", StringComparison.OrdinalIgnoreCase))
            {
                opts.OneBotShadowReadOnly = true;
            }
            else if (arg.StartsWith("--onebot-debounce-ms=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--onebot-debounce-ms=".Length..], out int debounceMs))
            {
                opts.OneBotDebounceMs = Math.Clamp(debounceMs, 0, 5000);
            }
            else if (arg.StartsWith("--onebot-max-bubbles=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--onebot-max-bubbles=".Length..], out int maxBubbles))
            {
                opts.OneBotMaxOutboundBubbles = Math.Clamp(maxBubbles, 1, 4);
            }
            else if (arg.StartsWith("--daily-review-hour=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg["--daily-review-hour=".Length..], out int reviewHour))
            {
                opts.DailySleepReviewHour = ((reviewHour % 24) + 24) % 24;
            }
            else if (arg.StartsWith("--sleep-review-dir=", StringComparison.OrdinalIgnoreCase))
            {
                opts.SleepReviewOutputDir = arg["--sleep-review-dir=".Length..].Trim();
            }
            else if (arg.StartsWith("--character=", StringComparison.OrdinalIgnoreCase))
            {
                opts.DefaultOneBotCharacterId = arg["--character=".Length..].Trim();
            }
        }

        // Environment variable fallbacks for container / Docker deployments
        ApplyEnvFallbacks(opts);
        return opts;
    }

    private static void ApplyEnvFallbacks(WorkbenchOptions opts)
    {
        if (string.Equals(opts.GatewayKind, "mock", StringComparison.OrdinalIgnoreCase) &&
            Environment.GetEnvironmentVariable("COGNITIVE_GATEWAY") is { Length: > 0 } gwEnv)
        {
            opts.GatewayKind = gwEnv.Trim();
            opts.UseMockGateway = string.Equals(opts.GatewayKind, "mock", StringComparison.OrdinalIgnoreCase);
        }
        if (string.IsNullOrWhiteSpace(opts.GatewayBaseUrl) &&
            Environment.GetEnvironmentVariable("COGNITIVE_GATEWAY_URL") is { Length: > 0 } gwUrlEnv)
        {
            opts.GatewayBaseUrl = gwUrlEnv.Trim();
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_MODEL") is { Length: > 0 } modelEnv &&
            (string.IsNullOrWhiteSpace(opts.ActorModel) || string.Equals(opts.ActorModel, "qwen3-4b-rpg-roleplay-v2", StringComparison.Ordinal)))
        {
            opts.ActorModel = modelEnv.Trim();
        }
        if (string.IsNullOrWhiteSpace(opts.PreCortexModel) &&
            Environment.GetEnvironmentVariable("COGNITIVE_PRECORTEX_MODEL") is { Length: > 0 } preModelEnv)
        {
            opts.PreCortexModel = preModelEnv.Trim();
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_DEBOUNCE_MS") is { Length: > 0 } dbMsStr &&
            int.TryParse(dbMsStr.Trim(), out int envDbMs))
        {
            opts.OneBotDebounceMs = Math.Clamp(envDbMs, 0, 5000);
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_UNMENTIONED_COOLDOWN_SEC") is { Length: > 0 } coolStr &&
            double.TryParse(coolStr.Trim(), out double envCool))
        {
            opts.GroupUnmentionedCooldownSeconds = Math.Clamp(envCool, 0.0, 3600.0);
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_UNMENTIONED_MIN_UNREAD") is { Length: > 0 } unreadStr &&
            int.TryParse(unreadStr.Trim(), out int envUnread))
        {
            opts.GroupUnmentionedMinUnread = Math.Clamp(envUnread, 1, 50);
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_GROUP_FOLLOWUP_SEC") is { Length: > 0 } followStr &&
            double.TryParse(followStr.Trim(), out double envFollow))
        {
            opts.GroupFollowUpWindowSeconds = Math.Clamp(envFollow, 0.0, 600.0);
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_PLANNER_TEMPERATURE") is { Length: > 0 } pTempStr &&
            float.TryParse(pTempStr.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float envPTemp))
        {
            opts.PlannerTemperature = Math.Clamp(envPTemp, 0.0f, 1.2f);
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_PLANNER_WINDOW") is { Length: > 0 } pWinStr &&
            int.TryParse(pWinStr.Trim(), out int envPWin))
        {
            opts.PlannerMaxWindowSize = Math.Clamp(envPWin, 4, 48);
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_COMPANION_HISTORY_WINDOW") is { Length: > 0 } cHistStr &&
            int.TryParse(cHistStr.Trim(), out int envCHist))
        {
            opts.CompanionHistoryWindow = Math.Clamp(envCHist, 32, 256);
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_COMPANION_MAX_EPOCHS") is { Length: > 0 } cEpStr &&
            int.TryParse(cEpStr.Trim(), out int envCEp))
        {
            opts.CompanionMaxRetainedEpochs = Math.Clamp(envCEp, 0, 32);
        }
        if (opts.AllowedHosts.Count == 0)
        {
            AddCsvTokens(opts.AllowedHosts, Environment.GetEnvironmentVariable("COGNITIVE_ALLOWED_HOSTS"));
        }
        if (opts.AllowedOrigins.Count == 0)
        {
            AddCsvTokens(opts.AllowedOrigins, Environment.GetEnvironmentVariable("COGNITIVE_ALLOWED_ORIGINS"));
        }
        if (string.IsNullOrWhiteSpace(opts.OneBotWsUrl))
        {
            opts.OneBotWsUrl = Environment.GetEnvironmentVariable("ONEBOT_WS_URL");
        }
        if (string.IsNullOrWhiteSpace(opts.OneBotAccessToken))
        {
            opts.OneBotAccessToken = Environment.GetEnvironmentVariable("ONEBOT_ACCESS_TOKEN");
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_OWNER_QQ") is { Length: > 0 } ownerQq)
        {
            opts.OwnerQqId = ownerQq.Trim();
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_BOT_QQ") is { Length: > 0 } botQq)
        {
            opts.BotQqId = botQq.Trim();
        }
        if (Environment.GetEnvironmentVariable("ONEBOT_BOT_ALIASES") is { Length: > 0 } aliasesEnv)
        {
            opts.BotAliases.Clear();
            AddCsvTokens(opts.BotAliases, aliasesEnv);
        }
        if (opts.OneBotAllowedGroups.Count == 0)
        {
            AddCsvTokens(opts.OneBotAllowedGroups, Environment.GetEnvironmentVariable("ONEBOT_ALLOWED_GROUPS"));
        }
        if (opts.OneBotAllowedPrivateUsers.Count == 0)
        {
            AddCsvTokens(opts.OneBotAllowedPrivateUsers, Environment.GetEnvironmentVariable("ONEBOT_ALLOWED_PRIVATE_USERS"));
        }
        if (opts.OneBotIgnoredUsers.Count == 0)
        {
            AddCsvTokens(opts.OneBotIgnoredUsers, Environment.GetEnvironmentVariable("ONEBOT_IGNORED_USERS"));
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_LOCAL_LORA_URL") is { Length: > 0 } localLoraUrl)
        {
            opts.LocalLoraBaseUrl = localLoraUrl.Trim();
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_LOCAL_LORA_ID") is { Length: > 0 } localLoraIdStr &&
            int.TryParse(localLoraIdStr.Trim(), out int envLoraId))
        {
            opts.LocalLoraId = envLoraId;
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_LOCAL_PLANNER_LORA_ID") is { Length: > 0 } plannerLoraIdStr &&
            int.TryParse(plannerLoraIdStr.Trim(), out int envPlannerLoraId))
        {
            opts.LocalPlannerLoraId = envPlannerLoraId;
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_FALLBACK_URL") is { Length: > 0 } fallbackUrl)
        {
            opts.FallbackGatewayBaseUrl = fallbackUrl.Trim();
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_FALLBACK_MODEL") is { Length: > 0 } fallbackModel)
        {
            opts.FallbackModel = fallbackModel.Trim();
        }
        if (!opts.OneBotShadowReadOnly && IsTruthyEnv("ONEBOT_SHADOW_MODE"))
        {
            opts.OneBotShadowReadOnly = true;
        }
        if (!opts.StripOutboundBrackets && IsTruthyEnv("COGNITIVE_STRIP_OUTBOUND_BRACKETS"))
        {
            opts.StripOutboundBrackets = true;
        }
        if (string.IsNullOrWhiteSpace(opts.SleepReviewOutputDir))
        {
            opts.SleepReviewOutputDir = Environment.GetEnvironmentVariable("COGNITIVE_SLEEP_REVIEW_DIR");
        }
        if (string.IsNullOrWhiteSpace(opts.InitialBearerToken))
        {
            opts.InitialBearerToken = Environment.GetEnvironmentVariable("COGNITIVE_BEARER_TOKEN");
        }
        if (string.IsNullOrWhiteSpace(opts.Model2VecWeightsPath))
        {
            opts.Model2VecWeightsPath = Environment.GetEnvironmentVariable("COGNITIVE_M2V_WEIGHTS_PATH");
        }
        if (Environment.GetEnvironmentVariable("COGNITIVE_NIGHTLY_SLEEP_TOKENS") is { Length: > 0 } sleepTokStr &&
            int.TryParse(sleepTokStr.Trim(), out int envSleepTok))
        {
            opts.NightlySleepTokenBudget = Math.Clamp(envSleepTok, 1_000, 100_000);
        }
    }

    private static string? ResolveModel2VecWeightsPath(WorkbenchOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.Model2VecWeightsPath))
        {
            return File.Exists(opts.Model2VecWeightsPath) ? opts.Model2VecWeightsPath : null;
        }

        string? dbDir = !string.IsNullOrWhiteSpace(opts.DatabasePath)
            ? Path.GetDirectoryName(Path.GetFullPath(opts.DatabasePath))
            : null;
        string? dbParent = !string.IsNullOrWhiteSpace(dbDir) ? Directory.GetParent(dbDir)?.FullName : null;

        string?[] candidates =
        [
            !string.IsNullOrWhiteSpace(dbDir) ? Path.Combine(dbDir, "m2v_bge_zh_256.bin") : null,
            !string.IsNullOrWhiteSpace(dbParent) ? Path.Combine(dbParent, "data", "m2v_bge_zh_256.bin") : null,
            Path.Combine(AppContext.BaseDirectory, "data", "m2v_bge_zh_256.bin"),
            Path.Combine(Directory.GetCurrentDirectory(), "data", "m2v_bge_zh_256.bin")
        ];

        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static bool IsTruthyEnv(string name)
    {
        string? val = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.Equals(val, "1", StringComparison.Ordinal) ||
               string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(val, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddCsvTokens(List<string> target, string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return;
        foreach (string token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(token) && !target.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(token);
            }
        }
    }
}
