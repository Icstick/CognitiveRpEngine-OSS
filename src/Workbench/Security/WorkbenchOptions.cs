using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.ModelGateway.Adapters;

namespace CognitiveRp.Workbench.Security;

public sealed class WorkbenchOptions
{
    public string BindHost { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5179;
    public bool LaunchWebView2 { get; set; }
    public string DatabasePath { get; set; } = GetDefaultDatabasePath();
    public string DpoKeyPath { get; set; } = GetDefaultDpoKeyPath();
    public string? InitialBearerToken { get; set; }
    public bool UseMockGateway { get; set; } = true;
    public string GatewayKind { get; set; } = "mock";
    public string? GatewayBaseUrl { get; set; }
    public string ActorModel { get; set; } = "qwen3-4b-rpg-roleplay-v2";
    public string? PreCortexModel { get; set; }
    public string? GatewayApiKey { get; set; }
    public bool OpenAiLocalRpgCompat { get; set; }
    public Tier2PlacementPolicy Tier2Placement { get; set; } = Tier2PlacementPolicy.TrailingSystem;
    public bool? EnableThinking { get; set; }
    public int ReasoningTokenHeadroom { get; set; }
    public bool StripOutboundBrackets { get; set; }
    public List<string> AllowedHosts { get; } = [];
    public List<string> AllowedOrigins { get; } = [];

    // OneBot v11 / Companion channel options
    public string? OneBotWsUrl { get; set; }
    public string? OneBotAccessToken { get; set; }
    public string OwnerQqId { get; set; } = string.Empty;
    public string BotQqId { get; set; } = string.Empty;
    public string DefaultOneBotCharacterId { get; set; } = "chihiro";
    public List<string> BotAliases { get; } = ["千寻"];
    public List<string> OneBotAllowedGroups { get; } = [];
    public List<string> OneBotAllowedPrivateUsers { get; } = [];
    public List<string> OneBotIgnoredUsers { get; } = [];
    public List<string> OneBotIgnoredBots { get; } = [];
    public bool OneBotEnablePokeReaction { get; set; } = true;
    public bool OneBotShadowReadOnly { get; set; }
    public int OneBotDebounceMs { get; set; } = 2500;
    public int OneBotMaxOutboundBubbles { get; set; } = 2;
    public double GroupUnmentionedCooldownSeconds { get; set; } = 30.0;
    public int GroupUnmentionedMinUnread { get; set; } = 4;
    public double GroupFollowUpWindowSeconds { get; set; } = 0.0;
    public float PlannerTemperature { get; set; } = 0.42f;
    public int PlannerMaxWindowSize { get; set; } = 28;
    public int CompanionHistoryWindow { get; set; } = 120;
    public int CompanionMaxRetainedEpochs { get; set; } = 10;
    public bool TimelineHotWindowEnabled { get; set; } = true;
    public int TimelineHotWindowMaxNodes { get; set; } = 3000;
    public double TimelineHotWindowMinHours { get; set; } = 72.0;
    public string? Model2VecWeightsPath { get; set; }
    public bool UseModel2VecEmbeddings { get; set; } = true;
    public int DailySleepReviewHour { get; set; } = 4;
    public int NightlySleepTokenBudget { get; set; } = 30_000;
    public int PerSessionSleepTimeoutSeconds { get; set; } = 45;
    public string? SleepReviewOutputDir { get; set; }

    // Dual-tier local LoRA + cloud DeepSeek failover options
    public string LocalLoraBaseUrl { get; set; } = "http://127.0.0.1:8089";
    public int LocalLoraId { get; set; } = 0;
    public int LocalPlannerLoraId { get; set; } = 1;
    public string FallbackGatewayBaseUrl { get; set; } = "https://api.deepseek.com";
    public string FallbackModel { get; set; } = "deepseek-v4-flash";
    public bool UseAutonomousCircadian { get; set; } = true;

    public IModelGateway? CustomGateway { get; set; }
    public IClockProvider? CustomClock { get; set; }

    public static string GetDefaultDatabasePath()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        return Path.Combine(baseDir, "CognitiveRpEngine", "workbench.db");
    }

    public static string GetDefaultDpoKeyPath()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        return Path.Combine(baseDir, "CognitiveRpEngine", "dpo_staging.key");
    }
}
