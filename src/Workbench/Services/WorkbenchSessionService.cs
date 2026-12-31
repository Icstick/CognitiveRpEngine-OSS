using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Drivers.Theatre;
using CognitiveRp.Kernel.Abstractions.Concurrency;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Multimodal;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;
using CognitiveRp.Kernel.Stage;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using CognitiveRp.Workbench.Security;

namespace CognitiveRp.Workbench.Services;

public sealed record SseFrame(string EventName, object Data);

public sealed partial class WorkbenchSessionService
{
    public const string DefaultCharacterId = "chihiro";

    private static readonly string[] DefaultBotAliases = ["千寻"];

    [GeneratedRegex(@"（[^）\r\n]{1,48}）|\([^)\r\n]{1,48}\)", RegexOptions.Compiled)]
    private static partial Regex OutboundStageBracketRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9._-])@(?<target>[\p{L}\p{N}_\-]+)", RegexOptions.Compiled)]
    private static partial Regex MentionTokenRegex();

    [GeneratedRegex(@"^\[(?<tag>[^\]\r\n]+)\](?<rest>.*)$", RegexOptions.Compiled)]
    private static partial Regex LeadingSpeakerBracketRegex();

    [GeneratedRegex(@"(?:（[^）]{1,36}）|\([^)]{1,36}\))\s*$", RegexOptions.Compiled)]
    private static partial Regex TrailingNicknameParensRegex();

    private static readonly string[] AnonymousGroupSubjectPrefixes =
        ["对方", "某群友", "群友", "有人", "某人", "大家", "网友", "群里有人", "群里"];

    private static readonly string[] BotNoiseFactMarkers =
        ["今日运势", "签到成功", "抽签结果", "大吉", "中吉", "小吉", "凶签", "签到积分"];

    private static readonly string[] EphemeralGroupChatterMarkers =
        ["刚才", "现在正在", "正准备", "准备去睡", "打算去水群", "刚吃完", "马上要去", "待会去", "一会儿去", "今晚打算", "今天刚"];

    private readonly TimelineDagStore _dagStore;
    private readonly CepackStore _cepackStore;
    private readonly HybridRetrievalPipeline _retrieval;
    private readonly StageAssembler _stageAssembler;
    private readonly IModelGateway _modelGateway;
    private readonly IParalinguisticCueBus _cueBus;
    private readonly IStaticTextEmbedder _embedder;
    private readonly SpeculativePreCortexCoordinator _preCortex;
    private readonly DpoStagingCollector _dpoCollector;
    private readonly CompanionDriver _companionDriver;
    private readonly TheatreDriver _theatreDriver;
    private readonly IClockProvider _clock;
    private readonly WorkbenchOptions? _options;
    private readonly RuntimeConfigService? _runtimeConfig;
    private readonly IGlobalSharedMemoryStore? _globalSharedStore;

    private readonly ConcurrentDictionary<Guid, SessionRuntime> _sessions = new();
    private readonly ConcurrentDictionary<string, byte> _registeredCharacters = new(StringComparer.Ordinal);

    public WorkbenchSessionService(
        TimelineDagStore dagStore,
        CepackStore cepackStore,
        HybridRetrievalPipeline retrieval,
        StageAssembler stageAssembler,
        IModelGateway modelGateway,
        IParalinguisticCueBus cueBus,
        IStaticTextEmbedder embedder,
        SpeculativePreCortexCoordinator preCortex,
        DpoStagingCollector dpoCollector,
        CompanionDriver companionDriver,
        TheatreDriver theatreDriver,
        IClockProvider clock,
        WorkbenchOptions? options = null,
        RuntimeConfigService? runtimeConfig = null,
        IGlobalSharedMemoryStore? globalSharedStore = null)
    {
        _dagStore = dagStore;
        _cepackStore = cepackStore;
        _retrieval = retrieval;
        _stageAssembler = stageAssembler;
        _modelGateway = modelGateway;
        _cueBus = cueBus;
        _embedder = embedder;
        _preCortex = preCortex;
        _dpoCollector = dpoCollector;
        _companionDriver = companionDriver;
        _theatreDriver = theatreDriver;
        _clock = clock;
        _options = options;
        _runtimeConfig = runtimeConfig;
        _globalSharedStore = globalSharedStore;
        CompanionHistoryWindow = Math.Clamp(options?.CompanionHistoryWindow ?? 120, 32, 256);
        CompanionMaxRetainedEpochs = Math.Clamp(options?.CompanionMaxRetainedEpochs ?? 10, 0, 32);

        foreach (string persistedCharId in _cepackStore.GetRegisteredCharacterIds())
        {
            _registeredCharacters[persistedCharId] = 1;
        }
        EnsureDefaultCharacterRegistered();
    }

    public int CompanionHistoryWindow { get; set; } = 120;
    public int CompanionMaxRetainedEpochs { get; set; } = 10;

    private int GetEffectiveCompanionHistoryWindow() =>
        Math.Clamp(_runtimeConfig?.Current.Model.CompanionHistoryWindow ?? CompanionHistoryWindow, 32, 256);

    private int GetEffectiveCompanionMaxRetainedEpochs() =>
        Math.Clamp(_runtimeConfig?.Current.Model.CompanionMaxRetainedEpochs ?? CompanionMaxRetainedEpochs, 0, 32);

    public IReadOnlyList<string> GetAvailableCharacters() =>
        [.. _registeredCharacters.Keys.OrderBy(x => x, StringComparer.Ordinal)];

    public IReadOnlyList<SessionSummaryDto> ListSessions(IReadOnlyDictionary<string, Guid>? channelMap = null)
    {
        var sessionToChannel = new Dictionary<Guid, string>();
        if (channelMap is not null)
        {
            foreach (var (key, sid) in channelMap)
            {
                sessionToChannel[sid] = key;
            }
        }

        var list = new List<SessionSummaryDto>(_sessions.Count);
        foreach (SessionRuntime rt in _sessions.Values)
        {
            BranchRef? br = _dagStore.GetActiveBranchRef(rt.SessionId);
            uint headId = br?.HeadNodeId ?? 0;
            TimelineNode? headNode = headId != 0 ? _dagStore.GetNode(headId) : null;
            double lastTs = headNode?.WallTs ?? 0.0;
            sessionToChannel.TryGetValue(rt.SessionId, out string? channelKey);

            list.Add(new SessionSummaryDto(
                SessionId: rt.SessionId,
                CharacterId: rt.CharacterId,
                CharacterName: rt.CharacterName,
                Mode: rt.Mode,
                HeadNodeId: headId,
                TurnCount: br?.TurnCount ?? 0,
                LastActivityTs: lastTs,
                ChannelKey: channelKey));
        }

        return list
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(s.ChannelKey))
            .ThenBy(s => s.ChannelKey?.StartsWith("private:", StringComparison.Ordinal) == true ? 0 : 1)
            .ThenByDescending(s => s.LastActivityTs)
            .ToArray();
    }

    public async Task<SessionCreateResponse> CreateSessionAsync(CreateSessionRequest request, CancellationToken ct = default)
    {
        string charId = string.IsNullOrWhiteSpace(request.CharacterId) ? DefaultCharacterId : request.CharacterId.Trim();
        CompiledCepack pkg = GetOrSeedCharacterPackage(charId);

        Guid sessionId = Guid.NewGuid();
        double now = _clock.CurrentWallUnixSeconds;
        var initialState = StateModulationMath.ToFloatDictionary(
            pkg.DriverCatalog.DefaultBaselines.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal));

        BranchRef branch = await _dagStore.CreateSessionAsync(sessionId, charId, request.Mode, now, initialState, ct).ConfigureAwait(false);

        _dagStore.ConfigureSessionDynamics(
            sessionId,
            pkg.DriverCatalog.DefaultBaselines.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal),
            pkg.DriverCatalog.HalfLivesSeconds.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal),
            pkg.DriverCatalog.Floors.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal));

        if (request.Mode == EngineMode.Companion)
        {
            CompanionHomeostasisEngine sessionEngine = _companionDriver.GetOrCreateSessionEngine(sessionId, charId);
            sessionEngine.ReloadCatalogProfile(charId);
            sessionEngine.ResetToBaseline(now);
        }

        if (pkg.InitialSeeds is { IsEmpty: false } seeds)
        {
            uint rootNodeId = branch.HeadNodeId;
            // Theatre-specific Beliefs & OffScreenClocks belong strictly to NarrativeRp mode
            // and must never leak into Companion sessions.
            if (request.Mode == EngineMode.NarrativeRp)
            {
                foreach (DyadicBeliefFrameRow belief in seeds.Beliefs)
                {
                    await _dagStore.AppendAsync(belief with
                    {
                        RowId = 0,
                        BornNodeId = rootNodeId,
                        RetiredAtNodeId = null,
                        ProvenanceNodeIds = [rootNodeId],
                        AnchoredEskLogicalKeys = belief.AnchoredEskLogicalKeys.IsDefault ? ImmutableArray<string>.Empty : belief.AnchoredEskLogicalKeys
                    }, ct).ConfigureAwait(false);
                }

                foreach (OffScreenClockRow clockRow in seeds.Clocks)
                {
                    await _dagStore.AppendAsync(clockRow with
                    {
                        RowId = 0,
                        BornNodeId = rootNodeId,
                        RetiredAtNodeId = null,
                        ProvenanceNodeIds = [rootNodeId],
                        RumorTraceCues = clockRow.RumorTraceCues.IsDefault ? ImmutableArray<string>.Empty : clockRow.RumorTraceCues
                    }, ct).ConfigureAwait(false);
                }
            }

            foreach (ProspectiveLedgerRow ledger in seeds.Ledgers)
            {
                bool isForeshadow = string.Equals(ledger.EntryKind, "foreshadow", StringComparison.OrdinalIgnoreCase);
                if (isForeshadow && request.Mode != EngineMode.NarrativeRp)
                {
                    continue;
                }
                if (!isForeshadow && request.Mode == EngineMode.NarrativeRp)
                {
                    continue;
                }

                await _dagStore.AppendAsync(ledger with
                {
                    RowId = 0,
                    BornNodeId = rootNodeId,
                    RetiredAtNodeId = null,
                    ProvenanceNodeIds = [rootNodeId],
                    Status = isForeshadow ? ForeshadowingStatus.Normalize(ledger.Status) : ledger.Status,
                    CreatedAtTs = ledger.CreatedAtTs > 0.0 ? ledger.CreatedAtTs : now,
                    AnchorTags = ledger.AnchorTags.IsDefault ? ImmutableArray<string>.Empty : ledger.AnchorTags
                }, ct).ConfigureAwait(false);
            }

            foreach (SharedTotemRow totem in seeds.Totems)
            {
                await _dagStore.AppendAsync(totem with
                {
                    RowId = 0,
                    BornNodeId = rootNodeId,
                    RetiredAtNodeId = null,
                    ProvenanceNodeIds = [rootNodeId],
                    SurfaceTriggers = totem.SurfaceTriggers.IsDefault ? ImmutableArray<string>.Empty : totem.SurfaceTriggers,
                    CoOwners = totem.CoOwners.IsDefault ? ImmutableArray<string>.Empty : totem.CoOwners
                }, ct).ConfigureAwait(false);
            }
        }

        ImmutableArray<string> presentCast = request.PresentCast is { Count: > 0 }
            ? [.. request.PresentCast.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal)]
            : ["user", charId];

        var runtime = new SessionRuntime(
            sessionId,
            charId,
            pkg.Name,
            request.Mode,
            presentCast,
            request.IsNoLoraEnsemble,
            request.ActiveLoraAdapterId);
        _sessions[sessionId] = runtime;

        var state6D = _dagStore.ReconstructStateAt(branch.HeadNodeId);
        return new SessionCreateResponse(
            sessionId,
            charId,
            pkg.Name,
            request.Mode,
            branch.Name,
            branch.HeadNodeId,
            state6D);
    }

    public int HydratePersistedSessions()
    {
        int restored = 0;
        foreach (PersistedSessionRow row in _dagStore.GetPersistedSessions())
        {
            if (TryRestoreSessionRuntime(row.SessionId, row.CharacterId, row.Mode))
            {
                restored++;
            }
        }
        return restored;
    }

    public async Task<T> RunWithSessionGateAsync<T>(Guid sessionId, Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionRuntime? runtime))
        {
            return await action(ct).ConfigureAwait(false);
        }

        await runtime.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action(ct).ConfigureAwait(false);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public bool TryRestoreSessionRuntime(
        Guid sessionId,
        string characterId,
        EngineMode mode,
        IReadOnlyList<string>? presentCast = null)
    {
        if (_sessions.ContainsKey(sessionId))
        {
            return true;
        }

        BranchRef? active = _dagStore.GetActiveBranchRef(sessionId);
        if (active is null)
        {
            return false;
        }

        string charId = string.IsNullOrWhiteSpace(characterId) ? DefaultCharacterId : characterId.Trim();
        CompiledCepack pkg = GetOrSeedCharacterPackage(charId);

        _dagStore.ConfigureSessionDynamics(
            sessionId,
            pkg.DriverCatalog.DefaultBaselines.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal),
            pkg.DriverCatalog.HalfLivesSeconds.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal),
            pkg.DriverCatalog.Floors.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.Ordinal));

        double now = _clock.CurrentWallUnixSeconds;
        TimelineNode? headNode = _dagStore.GetNode(active.HeadNodeId);
        double headWallTs = headNode?.WallTs > 0.0 ? headNode.WallTs : now;

        // Walk recent active branch history backwards (stopping as soon as we have lastUser, lastBot, and 16 recent speakers, capped at 128 nodes)
        double lastUserWallTs = 0.0;
        double lastBotWallTs = 0.0;
        var recentSpeakers = new List<bool>(16);

        uint? cursor = active.HeadNodeId;
        int scanned = 0;
        while (cursor is { } nid && nid != 0 && scanned < 128)
        {
            TimelineNode? n = _dagStore.GetNode(nid);
            if (n is null || n.SessionId != sessionId) break;
            scanned++;
            cursor = n.ParentId;

            if (n.TurnSeq <= 0 || string.Equals(n.SceneLabel, "state_calibration", StringComparison.Ordinal))
            {
                continue;
            }
            TurnEnvelope? env = _dagStore.GetEnvelope(n.EnvelopeId);
            if (env is null || env.Spans.IsDefaultOrEmpty)
            {
                continue;
            }

            bool isUser = string.Equals(env.SpeakerId, "user", StringComparison.OrdinalIgnoreCase);
            bool isSystem = string.Equals(env.SpeakerId, "system", StringComparison.OrdinalIgnoreCase);
            if (isSystem) continue;

            if (isUser)
            {
                if (n.WallTs > lastUserWallTs) lastUserWallTs = n.WallTs;
                if (recentSpeakers.Count < 16) recentSpeakers.Add(false);
            }
            else
            {
                if (n.WallTs > lastBotWallTs) lastBotWallTs = n.WallTs;
                if (recentSpeakers.Count < 16) recentSpeakers.Add(true);
            }

            if (lastUserWallTs > 0.0 && lastBotWallTs > 0.0 && recentSpeakers.Count >= 16)
            {
                break;
            }
        }
        recentSpeakers.Reverse();

        if (mode == EngineMode.Companion)
        {
            var state6D = _dagStore.ReconstructStateAt(active.HeadNodeId);
            CompanionHomeostasisEngine eng = _companionDriver.GetOrCreateSessionEngine(sessionId, charId);
            eng.ReloadCatalogProfile(charId);
            eng.RestoreAnchor(StateVector6D.FromDictionary(state6D, eng.Profile), headWallTs, 0.0);
            if (lastUserWallTs > 0.0) eng.LastUserMsgTs = lastUserWallTs;
            if (lastBotWallTs > 0.0) eng.LastBotSendTs = lastBotWallTs;
            eng.Tick(now);
        }

        ImmutableArray<string> cast = presentCast is { Count: > 0 }
            ? [.. presentCast.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal)]
            : ["user", charId];

        var runtime = new SessionRuntime(sessionId, charId, pkg.Name, mode, cast, false, null)
        {
            LastBotSendWallTs = lastBotWallTs
        };

        int spkStart = Math.Max(0, recentSpeakers.Count - 10);
        for (int i = spkStart; i < recentSpeakers.Count; i++)
        {
            runtime.RecordTurnSpeaker(recentSpeakers[i]);
        }

        _sessions[sessionId] = runtime;
        return true;
    }

    public bool HasSession(Guid sessionId) => _sessions.ContainsKey(sessionId);

    public async Task<TurnExecutionResult> ExecuteTurnNonStreamingAsync(TurnSendRequest request, CancellationToken ct = default)
    {
        (bool parseFailed, TurnParseResponse? parseResp) = await ValidateBeforeStreamAsync(request).ConfigureAwait(false);
        if (parseFailed || parseResp?.Envelope is null)
        {
            string reason = parseResp?.Ambiguities.FirstOrDefault()?.Reason ?? "Turn parse failed.";
            throw new InvalidOperationException(reason);
        }

        uint userNodeId = 0;
        string? draftId = null;
        string sharedText = string.Empty;
        IReadOnlyList<string> privateThoughts = Array.Empty<string>();
        bool activeSilence = false;
        string finishReason = "stop";
        KvTelemetrySnapshot? telemetry = null;

        await foreach (SseFrame frame in StreamTurnAsync(request, parseResp.Envelope, ct).ConfigureAwait(false))
        {
            if (frame.EventName == "telemetry" && frame.Data is KvTelemetrySnapshot snap)
            {
                telemetry = snap;
            }
            else if (frame.EventName == "done")
            {
                using JsonDocument doc = JsonSerializer.SerializeToDocument(frame.Data);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("userNodeId", out var uProp) && uProp.TryGetUInt32(out uint uid)) userNodeId = uid;
                if (root.TryGetProperty("draftId", out var dProp) && dProp.ValueKind == JsonValueKind.String) draftId = dProp.GetString();
                if (root.TryGetProperty("sharedText", out var sProp) && sProp.ValueKind == JsonValueKind.String) sharedText = sProp.GetString() ?? string.Empty;
                if (root.TryGetProperty("finishReason", out var fProp) && fProp.ValueKind == JsonValueKind.String) finishReason = fProp.GetString() ?? "stop";
                if (root.TryGetProperty("activeSilence", out var aProp) && aProp.ValueKind is JsonValueKind.True or JsonValueKind.False) activeSilence = aProp.GetBoolean();
                if (root.TryGetProperty("privateThoughts", out var pProp) && pProp.ValueKind == JsonValueKind.Array)
                {
                    privateThoughts = pProp.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToArray();
                }
            }
        }

        return new TurnExecutionResult(
            request.SessionId,
            userNodeId,
            draftId,
            sharedText,
            privateThoughts,
            activeSilence,
            finishReason,
            telemetry);
    }

    public SessionStateResponse GetSessionState(Guid sessionId)
    {
        SessionRuntime runtime = RequireSession(sessionId);
        BranchRef branch = _dagStore.GetActiveBranchRef(sessionId)
            ?? throw new KeyNotFoundException($"Active branch not found for session {sessionId}.");

        var state6D = GetProjectedState(runtime, branch.HeadNodeId);
        var branches = _dagStore.ListBranches(sessionId)
            .Select(b => new BranchSummaryDto(b.Name, b.HeadNodeId, b.TurnCount, string.Equals(b.Name, branch.Name, StringComparison.Ordinal)))
            .ToArray();

        var recentTurns = BuildTurnViewList(sessionId, branch.HeadNodeId, runtime);

        return new SessionStateResponse(
            sessionId,
            runtime.CharacterId,
            runtime.CharacterName,
            runtime.Mode,
            branch.Name,
            branch.HeadNodeId,
            branch.TurnCount,
            state6D,
            branches,
            recentTurns,
            runtime.LastKvTelemetry,
            runtime.LastWatermark,
            runtime.PresentCast,
            runtime.IsNoLoraEnsemble);
    }

    public TurnParseResponse ParseTurn(TurnParseRequest request)
    {
        SessionRuntime? runtime = request.SessionId is { } sid && _sessions.TryGetValue(sid, out var rt) ? rt : null;

        ImmutableArray<string> presentCast = request.PresentCast is { Count: > 0 }
            ? [.. request.PresentCast]
            : runtime?.PresentCast ?? ["user", DefaultCharacterId];

        ImmutableHashSet<string>? knownCast = request.KnownCast is { Count: > 0 }
            ? request.KnownCast.ToImmutableHashSet(StringComparer.Ordinal)
            : presentCast.ToImmutableHashSet(StringComparer.Ordinal);

        ImmutableArray<string> whisperRecipients = request.WhisperRecipients is { Count: > 0 }
            ? [.. request.WhisperRecipients]
            : ImmutableArray<string>.Empty;

        var input = new TurnParseInput(
            SceneId: string.IsNullOrWhiteSpace(request.SceneId) ? "scene_0" : request.SceneId,
            SpeakerId: string.IsNullOrWhiteSpace(request.SpeakerId) ? "user" : request.SpeakerId,
            PresentCast: presentCast,
            ImpairedCast: null,
            KnownCast: knownCast,
            WallTs: _clock.CurrentWallUnixSeconds,
            SceneTs: 0.0,
            PrimaryText: request.PrimaryText ?? string.Empty,
            PrivateThoughtSlot: request.PrivateThoughtSlot,
            WhisperSlot: request.WhisperSlot,
            WhisperRecipients: whisperRecipients,
            NarratorOocSlot: request.NarratorOocSlot,
            AllowPublicMentions: request.AllowPublicMentions || (runtime is not null && runtime.Mode == EngineMode.Companion));

        TurnParseResult parsed = TurnEnvelopeParser.Parse(input);
        return new TurnParseResponse(
            parsed.Status.ToString(),
            parsed.Status == ParseStatus.RequiresUserConfirmation,
            parsed.Envelope,
            parsed.Ambiguities);
    }

    public TurnPreviewResponse PreviewTurn(TurnPreviewRequest request)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);
        BranchRef branch = _dagStore.GetActiveBranchRef(request.SessionId)
            ?? throw new KeyNotFoundException($"Active branch not found for session {request.SessionId}.");

        UserOverrides? overrides = request.Overrides?.ToDomain();
        string actorId = string.IsNullOrWhiteSpace(request.ViewerActorId) ? runtime.CharacterId : request.ViewerActorId;
        string queryText = request.QueryText ?? string.Empty;
        double now = _clock.CurrentWallUnixSeconds;

        var state6D = GetProjectedState(runtime, branch.HeadNodeId);
        ChannelScope scope = request.ChannelScope ?? (runtime.Mode == EngineMode.Companion ? ChannelScope.Private : ChannelScope.SceneEnsemble);

        StageAssemblyResult assembled = AssembleStageForHead(
            runtime,
            branch.HeadNodeId,
            branch.Name,
            actorId,
            queryText,
            scope,
            now,
            state6D,
            overrides,
            isPreview: true,
            out StageDirective directive,
            out RetrievalResult retrieval);

        string tier0Hash = ComputeTier0Hash(assembled.Payload);
        string tier1Hash = ComputeTier1Hash(assembled.Payload);

        var pinnedSet = overrides is { PinnedKeys.IsDefaultOrEmpty: false }
            ? overrides.PinnedKeys.ToHashSet(StringComparer.Ordinal)
            : [];
        var mutedSet = overrides is { MutedKeys.IsDefaultOrEmpty: false }
            ? overrides.MutedKeys.ToHashSet(StringComparer.Ordinal)
            : [];

        var candidates = retrieval.Items.Select(item => new PreviewCandidateDto(
            LogicalKey: item.LogicalKey,
            Kind: item.Record.GetType().Name,
            SummaryText: item.SummaryText,
            FinalScore: item.FinalScore,
            LexicalScore: item.LexicalScore,
            SemanticScore: item.SemanticScore,
            IsPinned: pinnedSet.Contains(item.LogicalKey),
            IsMuted: mutedSet.Contains(item.LogicalKey),
            IsWorkingEcho: item.IsWorkingEcho,
            IsCollapseFlashback: item.IsCollapseFlashback,
            StateView: item.StateView?.ToString())).ToArray();

        return new TurnPreviewResponse(
            HeadNodeId: branch.HeadNodeId,
            Tier0Hash: tier0Hash,
            Tier1Hash: tier1Hash,
            FullStageHash: assembled.FullStageHash,
            Tier2Tokens: assembled.Tier2TokenCount,
            Tier2BudgetLimit: assembled.Tier2BudgetLimit,
            Bp4CachePreserved: true,
            BoundarySentinelVerified: assembled.BoundarySentinelVerified,
            Intent: retrieval.Intent.ToString(),
            EffectiveKEff: retrieval.EffectiveKEff,
            EphemeralP0Cue: directive.EphemeralP0Cue,
            SelectedBeatId: directive.SelectedBeatId,
            ActiveCommitmentAnchor: directive.ActiveCommitmentAnchor,
            BeatAborted: directive.BeatAborted,
            Tier2Preview: assembled.Payload.Tier2EphemeralTailStage,
            Candidates: candidates);
    }

    public async Task<(bool ParseFailed, TurnParseResponse? ParseResponse)> ValidateBeforeStreamAsync(TurnSendRequest request)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);

        // OneBot / plain-text channels bypass Theatre RP syntax fail-closed parsing so QQ emoticons
        // like ":)" / "1)" / unmatched brackets / "@群友: 内容" never trigger 422 ambiguity blocks.
        if (request.BypassRpSyntaxParser)
        {
            if (!request.AllowEmptyUserTurn && string.IsNullOrWhiteSpace(request.PrimaryText))
            {
                var emptyDirect = new TurnParseResponse(
                    ParseStatus.RequiresUserConfirmation.ToString(),
                    true,
                    null,
                    [new AmbiguitySpan(0, 0, "Turn content is empty.", string.Empty)]);
                return (true, emptyDirect);
            }

            ImmutableArray<ChannelSpan> directSpans = string.IsNullOrWhiteSpace(request.PrimaryText)
                ? ImmutableArray<ChannelSpan>.Empty
                : [new ChannelSpan(
                    "u_0",
                    ChannelKind.PublicSpeech,
                    request.PrimaryText,
                    runtime.PresentCast,
                    ["auditory", "visual"])];

            var directEnvelope = new TurnEnvelope(
                EnvelopeId: $"env_{Guid.NewGuid():N}",
                NodeId: 0,
                SceneId: request.ChannelScope == ChannelScope.SocialGroup ? "social_group" : "scene_main",
                SpeakerId: "user",
                PresentCast: runtime.PresentCast,
                ImpairedCast: ImmutableDictionary<string, string>.Empty,
                Spans: directSpans,
                WallTs: _clock.CurrentWallUnixSeconds,
                SceneTs: 0.0);

            return (false, new TurnParseResponse(
                ParseStatus.Ok.ToString(),
                false,
                directEnvelope,
                Array.Empty<AmbiguitySpan>()));
        }

        bool allowPublicMentions = runtime.Mode == EngineMode.Companion || request.ChannelScope == ChannelScope.SocialGroup;
        var parseReq = new TurnParseRequest(
            SessionId: request.SessionId,
            SceneId: "scene_main",
            SpeakerId: "user",
            PresentCast: runtime.PresentCast,
            KnownCast: runtime.PresentCast,
            PrimaryText: request.PrimaryText,
            PrivateThoughtSlot: request.PrivateThoughtSlot,
            WhisperSlot: request.WhisperSlot,
            WhisperRecipients: request.WhisperRecipients,
            NarratorOocSlot: request.NarratorOocSlot,
            AllowPublicMentions: allowPublicMentions);

        TurnParseResponse parsed = ParseTurn(parseReq);
        if (parsed.RequiresUserConfirmation)
        {
            return (true, parsed);
        }

        if (!request.AllowEmptyUserTurn &&
            parsed.Envelope is not null &&
            parsed.Envelope.Spans.IsDefaultOrEmpty)
        {
            var emptyFail = new TurnParseResponse(
                ParseStatus.RequiresUserConfirmation.ToString(),
                true,
                null,
                [new AmbiguitySpan(0, 0, "Turn content is empty.", string.Empty)]);
            return (true, emptyFail);
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return (false, parsed);
    }

    public async IAsyncEnumerable<SseFrame> StreamTurnAsync(
        TurnSendRequest request,
        TurnEnvelope userEnvelope,
        [EnumeratorCancellation] CancellationToken ct)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);
        await runtime.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            double now = _clock.CurrentWallUnixSeconds;
            BranchRef branch = _dagStore.GetActiveBranchRef(request.SessionId)
                ?? throw new KeyNotFoundException($"Active branch not found for session {request.SessionId}.");

            // 1. Promote any pending EphemeralSwipe at current head before User(T) commits
            uint currentHead = branch.HeadNodeId;
            if (runtime.ActiveDraftByParent.TryGetValue(currentHead, out string? pendingDraftId))
            {
                var swipes = _dagStore.GetEphemeralSwipes(request.SessionId, currentHead);
                EphemeralSwipeDraft? pendingDraft = swipes.FirstOrDefault(s => s.DraftId == pendingDraftId) ?? swipes.FirstOrDefault();
                if (pendingDraft is not null)
                {
                    TimelineNode promoted = await _dagStore.PromoteSwipeAsync(
                        request.SessionId,
                        currentHead,
                        pendingDraft.DraftId,
                        runtime.Mode,
                        now,
                        runtime.Mode == EngineMode.NarrativeRp ? (_dagStore.GetNode(currentHead)?.SceneTs ?? 0.0) + 60.0 : null,
                        "scene_main",
                        ct).ConfigureAwait(false);

                    TurnCommitWatermark watermark = await _preCortex.PromoteOrEnqueueDeferredAsync(
                        currentHead,
                        pendingDraft.DraftHash,
                        promoted.NodeId,
                        syncFastRulesApplied: true,
                        ct).ConfigureAwait(false);

                    runtime.LastWatermark = watermark;
                    runtime.ActiveDraftByParent.Remove(currentHead);
                    foreach (EphemeralSwipeDraft oldDraft in swipes)
                    {
                        runtime.DraftDetails.Remove(oldDraft.DraftId);
                    }

                    await NotifyDriverPostCommitAsync(runtime.Mode, promoted.NodeId, ct).ConfigureAwait(false);
                    yield return new SseFrame("watermark", watermark);

                    currentHead = promoted.NodeId;
                }
            }

            // 2. Commit User(T) turn to TimelineDagStore (with deterministic 6D FastStateDelta)
            double? nextSceneTs = runtime.Mode == EngineMode.NarrativeRp
                ? (_dagStore.GetNode(currentHead)?.SceneTs ?? 0.0) + 30.0
                : null;

            // Extract user text for event delta + query + Echo tracking
            string userVisibleQuery = string.Join(
                "\n",
                userEnvelope.Spans
                    .Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction or ChannelKind.Whisper)
                    .Select(s => s.Text));

            ChannelScope scope = request.ChannelScope ?? (runtime.Mode == EngineMode.Companion ? ChannelScope.Private : ChannelScope.SceneEnsemble);
            ImmutableDictionary<string, float> fastDelta = ComputeUserTurnFastDelta(runtime, currentHead, userVisibleQuery, scope, now, request.IsOwner);

            TimelineNode userNode = await _dagStore.CommitTurnAsync(
                request.SessionId,
                runtime.Mode,
                now,
                nextSceneTs,
                scope == ChannelScope.SocialGroup ? "social_group" : "scene_main",
                userEnvelope,
                fastDelta,
                taintedTurn: false,
                ct: ct).ConfigureAwait(false);

            runtime.RecordTurnSpeaker(isBot: false);

            if (runtime.Mode == EngineMode.Companion)
            {
                _companionDriver.MarkUserTurnPreApplied(userNode.NodeId);
            }

            await NotifyDriverPostCommitAsync(runtime.Mode, userNode.NodeId, ct).ConfigureAwait(false);

            // Fast-path short-circuit when OneBot/caller already decided ForceActiveSilence:
            // skip full DAG walk, RAG retrieval, BPE tokenization, and Blake3 stage assembly (0 LLM calls, 0 tokens).
            if (request.ForceActiveSilence)
            {
                string silenceReason = !string.IsNullOrWhiteSpace(request.ForceSilenceReason)
                    ? request.ForceSilenceReason
                    : "active_silence";
                var silenceTelemetry = new KvTelemetrySnapshot(
                    PromptTokens: 0,
                    CachedPromptTokens: 0,
                    CompletionTokens: 0,
                    CacheHitRate: 0.0,
                    Tier2Tokens: 0,
                    Tier2BudgetLimit: runtime.LastKvTelemetry?.Tier2BudgetLimit ?? 600,
                    Bp4CachePreserved: true,
                    FullStageHash: runtime.LastKvTelemetry?.FullStageHash ?? string.Empty,
                    PinSlotKey: runtime.LastKvTelemetry?.PinSlotKey ?? $"{request.SessionId:N}:{branch.Name}");
                runtime.LastKvTelemetry = silenceTelemetry;

                yield return new SseFrame("telemetry", silenceTelemetry);
                yield return new SseFrame("done", new
                {
                    sessionId = request.SessionId,
                    userNodeId = userNode.NodeId,
                    parentNodeId = userNode.NodeId,
                    draftId = (string?)null,
                    draftHash = string.Empty,
                    sharedText = string.Empty,
                    privateThoughts = Array.Empty<string>(),
                    hadUnclosedTrailingThought = false,
                    finishReason = silenceReason,
                    activeSilence = true,
                    fullStageHash = silenceTelemetry.FullStageHash,
                    selectedBeatId = (string?)null
                });
                yield break;
            }

            // 3. Assemble Stage + Shadow Warmup at Tier1bHistory.Count == 47
            var state6D = GetProjectedState(runtime, userNode.NodeId);
            UserOverrides? overrides = request.Overrides?.ToDomain();

            var signalInputs = new TurnSignalInputs(
                IsOwner: request.IsOwner,
                BotAliases: request.BotAliases,
                PendingGroupMessages: request.PendingGroupMessages,
                IsMediaOnly: request.IsMediaOnly,
                ExplicitMentionsBot: request.ExplicitMentionsBot,
                ExplicitMentionsOther: request.ExplicitMentionsOther,
                ImageUrls: request.ImageUrls,
                ReplyTargetHint: request.ReplyTargetHint,
                AirGatePreApproved: request.AirGatePreApproved);

            StageAssemblyResult assembled = AssembleStageForHead(
                runtime,
                userNode.NodeId,
                branch.Name,
                runtime.CharacterId,
                userVisibleQuery,
                scope,
                now,
                state6D,
                overrides,
                isPreview: false,
                out StageDirective directive,
                out RetrievalResult retrieval,
                signalInputs);

            // Group Air-Reading or forced burst active silence short-circuit: 0 LLM calls, 0 tokens.
            bool shouldSilence = request.ForceActiveSilence ||
                                 (runtime.Mode == EngineMode.Companion &&
                                  scope == ChannelScope.SocialGroup &&
                                  directive.AllowActiveSilence &&
                                  directive.SelectedActors.IsDefaultOrEmpty);
            if (shouldSilence)
            {
                string silenceReason = !string.IsNullOrWhiteSpace(request.ForceSilenceReason)
                    ? request.ForceSilenceReason
                    : "active_silence";
                var silenceTelemetry = new KvTelemetrySnapshot(
                    PromptTokens: 0,
                    CachedPromptTokens: 0,
                    CompletionTokens: 0,
                    CacheHitRate: 0.0,
                    Tier2Tokens: 0,
                    Tier2BudgetLimit: assembled.Tier2BudgetLimit,
                    Bp4CachePreserved: true,
                    FullStageHash: assembled.FullStageHash,
                    PinSlotKey: assembled.Payload.PinSlotKey);
                runtime.LastKvTelemetry = silenceTelemetry;

                yield return new SseFrame("telemetry", silenceTelemetry);
                yield return new SseFrame("done", new
                {
                    sessionId = request.SessionId,
                    userNodeId = userNode.NodeId,
                    parentNodeId = userNode.NodeId,
                    draftId = (string?)null,
                    draftHash = string.Empty,
                    sharedText = string.Empty,
                    privateThoughts = Array.Empty<string>(),
                    hadUnclosedTrailingThought = false,
                    finishReason = silenceReason,
                    activeSilence = true,
                    fullStageHash = assembled.FullStageHash,
                    selectedBeatId = (string?)null
                });
                yield break;
            }

            if (!string.IsNullOrWhiteSpace(assembled.NewEpochLedgerEntry))
            {
                BranchEpochState epoch = runtime.GetOrCreateBranchEpoch(branch.Name);
                epoch.Tier1aEpochLedger = assembled.Payload.Tier1aEpochLedgerBytes;
                if (assembled.EvictedMessageCount > 0)
                {
                    epoch.EvictedMessagesCount += assembled.EvictedMessageCount;
                    if (epoch.LastWindowNodeIds.Length >= assembled.EvictedMessageCount)
                    {
                        epoch.LastEvictedNodeId = epoch.LastWindowNodeIds[assembled.EvictedMessageCount - 1];
                    }
                }
                runtime.Tier1aEpochLedger = epoch.Tier1aEpochLedger;
            }

            if (assembled.ShadowWarmupTriggered && assembled.ShadowWarmupPayload is not null)
            {
                await _modelGateway.WarmUpStagePrefixAsync(assembled.ShadowWarmupPayload, ct).ConfigureAwait(false);
            }

            // Remember working echo keys for next turn
            runtime.PreviousWorkingEchoKeys = [.. retrieval.Items.Take(2).Select(i => i.LogicalKey)];

            // 4. Compute pre-turn paralinguistic prior
            float[] stateVec6 = BuildStateVec6(state6D);
            ProsodyAndExpressionPrior prior = _cueBus.ComputePreTurnPrior(
                stateVec6,
                ProximityBand.Conversational,
                "normal");
            yield return new SseFrame("prior", prior);

            // 5. Stream Pure Actor + tap ParalinguisticCueBus concurrently via tee Channel
            var genOptions = new ActorGenerationOptions(
                MaxTokens: Math.Clamp(request.MaxTokens, 32, 4096),
                Temperature: Math.Clamp(request.Temperature, 0f, 2f),
                TopP: 0.95f,
                AllowSilenceToken: directive.AllowActiveSilence);

            var cueChannel = Channel.CreateUnbounded<ActorStreamChunk>(new UnboundedChannelOptions
            {
                SingleWriter = true,
                SingleReader = true
            });

            var cueCollector = new List<MultimodalStreamEvent>();
            Task cueTask = Task.Run(async () =>
            {
                await foreach (MultimodalStreamEvent ev in _cueBus.TapActorStreamAsync(
                    cueChannel.Reader.ReadAllAsync(ct),
                    prior,
                    ct).ConfigureAwait(false))
                {
                    lock (cueCollector)
                    {
                        cueCollector.Add(ev);
                    }
                }
            }, ct);

            var stripper = new InnerThoughtStreamStripper();
            var rawTextBuilder = new StringBuilder(512);
            int promptTokens = 0;
            int cachedTokens = 0;
            int completionTokens = 0;
            string finishReason = "stop";

            await foreach (ActorStreamChunk chunk in _modelGateway.StreamPureActorAsync(assembled.Payload, genOptions, ct).ConfigureAwait(false))
            {
                await cueChannel.Writer.WriteAsync(chunk, ct).ConfigureAwait(false);

                if (chunk.PromptTokens > 0) promptTokens = chunk.PromptTokens;
                if (chunk.CachedPromptTokens > 0) cachedTokens = chunk.CachedPromptTokens;
                if (chunk.CompletionTokens > 0) completionTokens = chunk.CompletionTokens;
                if (!string.IsNullOrEmpty(chunk.FinishReason)) finishReason = chunk.FinishReason;

                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    rawTextBuilder.Append(chunk.DeltaText);
                    string strippedDelta = stripper.ProcessChunk(chunk.DeltaText, isCompleted: false);
                    if (!string.IsNullOrEmpty(strippedDelta))
                    {
                        yield return new SseFrame("text_delta", new
                        {
                            delta = strippedDelta,
                            rawLength = rawTextBuilder.Length
                        });
                    }
                }

                // Flush newly detected multimodal cues incrementally
                List<MultimodalStreamEvent>? flushedCues = null;
                lock (cueCollector)
                {
                    if (cueCollector.Count > 0)
                    {
                        flushedCues = [.. cueCollector];
                        cueCollector.Clear();
                    }
                }
                if (flushedCues is not null)
                {
                    foreach (MultimodalStreamEvent cue in flushedCues)
                    {
                        yield return new SseFrame("cue", new
                        {
                            kind = cue.Kind.ToString(),
                            payload = cue.Payload,
                            offset = cue.OffsetInTurnChars
                        });
                    }
                }
            }

            cueChannel.Writer.TryComplete();
            await cueTask.ConfigureAwait(false);

            List<MultimodalStreamEvent> trailingCues;
            lock (cueCollector)
            {
                trailingCues = [.. cueCollector];
                cueCollector.Clear();
            }
            foreach (MultimodalStreamEvent cue in trailingCues)
            {
                yield return new SseFrame("cue", new
                {
                    kind = cue.Kind.ToString(),
                    payload = cue.Payload,
                    offset = cue.OffsetInTurnChars
                });
            }

            // 6. Finalize 『……』 stripper (Fail-Closed on unclosed trailing 『...)
            StrippedTurnOutput stripped = stripper.FinalizeOnAbortOrComplete(finishReason);
            bool stripBrackets = (request.StripOutboundBrackets ?? _options?.StripOutboundBrackets ?? false)
                                 && runtime.Mode == EngineMode.Companion;
            string finalSharedText = stripBrackets
                ? StripParentheticalStageBrackets(stripped.SharedTier1bText)
                : stripped.SharedTier1bText;
            string actorSpeaker = directive.SelectedActors.IsDefaultOrEmpty ? runtime.CharacterId : directive.SelectedActors[0];

            var assistantSpans = new List<ChannelSpan>();
            int spIdx = 0;
            if (!string.IsNullOrWhiteSpace(finalSharedText))
            {
                assistantSpans.Add(new ChannelSpan(
                    $"asp_{spIdx++}",
                    ChannelKind.PublicSpeech,
                    finalSharedText,
                    runtime.PresentCast,
                    ["auditory", "visual"]));
            }
            foreach (string pt in stripped.PrivateThoughts)
            {
                assistantSpans.Add(new ChannelSpan(
                    $"asp_{spIdx++}",
                    ChannelKind.PrivateThought,
                    pt,
                    [actorSpeaker],
                    ["internal"]));
            }

            double botSendTs = _clock.CurrentWallUnixSeconds;
            var assistantEnvelope = new TurnEnvelope(
                EnvelopeId: $"env_{Guid.NewGuid():N}",
                NodeId: 0,
                SceneId: "scene_main",
                SpeakerId: actorSpeaker,
                PresentCast: runtime.PresentCast,
                ImpairedCast: ImmutableDictionary<string, string>.Empty,
                Spans: [.. assistantSpans],
                WallTs: botSendTs,
                SceneTs: nextSceneTs ?? 0.0);

            EphemeralSwipeDraft draft = _dagStore.HoldEphemeralSwipe(
                request.SessionId,
                userNode.NodeId,
                finalSharedText,
                assistantEnvelope,
                ImmutableDictionary<string, float>.Empty,
                assistantEnvelope.WallTs,
                assistantEnvelope.SceneTs,
                scope == ChannelScope.SocialGroup ? "social_group" : "scene_main");

            runtime.LastBotSendWallTs = botSendTs;
            runtime.RecordTurnSpeaker(isBot: true);

            string capturedShared = finalSharedText;
            string capturedActor = actorSpeaker;
            uint capturedParent = userNode.NodeId;

            if (request.AutoCommitAssistantTurn)
            {
                // OneBot / live channel replies cannot be swiped after delivery: promote immediately to SQLite
                // so assistant turns survive restarts, nudges/promises consume right away, and DraftDetails stays bounded.
                TimelineNode committedAssistant = await _dagStore.PromoteSwipeAsync(
                    request.SessionId,
                    userNode.NodeId,
                    draft.DraftId,
                    runtime.Mode,
                    botSendTs,
                    assistantEnvelope.SceneTs,
                    scope == ChannelScope.SocialGroup ? "social_group" : "scene_main",
                    ct).ConfigureAwait(false);

                runtime.ActiveDraftByParent.Remove(userNode.NodeId);
                runtime.DraftDetails.Remove(draft.DraftId);

                runtime.LastWatermark = new TurnCommitWatermark(
                    CommittedNodeId: committedAssistant.NodeId,
                    SyncFastRulesApplied: true,
                    SpeculativeSandboxHit: true,
                    AsyncPreCortexCompleted: false);

                await NotifyDriverPostCommitAsync(runtime.Mode, committedAssistant.NodeId, ct).ConfigureAwait(false);

                // Batch-extract durable user facts & shared episodes via cloud Flash every N turns
                // instead of truncating 60 chars of bot greetings on every single turn.
                string memoryUserText = scope == ChannelScope.SocialGroup
                    ? SanitizeGroupMemoryUserTurn(userVisibleQuery)
                    : userVisibleQuery;
                if (!string.IsNullOrWhiteSpace(capturedShared) && !string.IsNullOrWhiteSpace(memoryUserText))
                {
                    int batchSize = Math.Clamp(_runtimeConfig?.Current.Memory.ExtractBatchSize ?? 5, 2, 20);
                    bool shouldFlush = false;
                    lock (runtime.PendingMemorySync)
                    {
                        runtime.PendingCompanionMemoryTurns.Add(new PendingCompanionMemoryTurn(
                            committedAssistant.NodeId,
                            memoryUserText,
                            capturedShared,
                            stateVec6,
                            scope));
                        shouldFlush = runtime.PendingCompanionMemoryTurns.Count >= batchSize;
                    }

                    if (shouldFlush)
                    {
                        Guid sidCopy = request.SessionId;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await FlushPendingCompanionMemoriesAsync(sidCopy, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Background memory extraction must never crash live chat
                            }
                        }, CancellationToken.None);
                    }
                }
            }
            else
            {
                runtime.ActiveDraftByParent[userNode.NodeId] = draft.DraftId;
                runtime.DraftDetails[draft.DraftId] = new DraftMetadata(
                    stripped.PrivateThoughts,
                    stripped.HadUnclosedTrailingThought,
                    assembled.FullStageHash,
                    finishReason,
                    directive.EphemeralP0Cue);

                // 7. Launch memory-only Speculative Pre-Cortex Sandbox (0 SQLite writes until User(T+1) commit)
                _ = _preCortex.LaunchSpeculativeSandboxAsync(
                    userNode.NodeId,
                    draft.DraftHash,
                    sandboxCt => RunSpeculativeExtractionAsync(capturedActor, capturedParent, userVisibleQuery, capturedShared, stateVec6, sandboxCt));
            }

            double hitRate = promptTokens > 0 ? Math.Round(cachedTokens / (double)promptTokens, 4) : 0.0;
            var kvTelemetry = new KvTelemetrySnapshot(
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: completionTokens,
                CacheHitRate: hitRate,
                Tier2Tokens: assembled.Tier2TokenCount,
                Tier2BudgetLimit: assembled.Tier2BudgetLimit,
                Bp4CachePreserved: true,
                FullStageHash: assembled.FullStageHash,
                PinSlotKey: assembled.Payload.PinSlotKey);

            runtime.LastKvTelemetry = kvTelemetry;
            runtime.LastStagePayload = assembled.Payload;
            runtime.LastFullStageHash = assembled.FullStageHash;

            yield return new SseFrame("telemetry", kvTelemetry);
            yield return new SseFrame("done", new
            {
                sessionId = request.SessionId,
                userNodeId = userNode.NodeId,
                parentNodeId = userNode.NodeId,
                draftId = draft.DraftId,
                draftHash = draft.DraftHash,
                sharedText = finalSharedText,
                privateThoughts = stripped.PrivateThoughts,
                hadUnclosedTrailingThought = stripped.HadUnclosedTrailingThought,
                finishReason,
                activeSilence = false,
                fullStageHash = assembled.FullStageHash,
                selectedBeatId = directive.SelectedBeatId
            });
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task<TurnSwipeResponse> SwipeTurnAsync(TurnSwipeRequest request, CancellationToken ct = default)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);
        await runtime.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            BranchRef branch = _dagStore.GetActiveBranchRef(request.SessionId)
                ?? throw new KeyNotFoundException($"Active branch not found for session {request.SessionId}.");

            uint parentNodeId = request.ParentNodeId ?? branch.HeadNodeId;
            string action = (request.Action ?? "generate").Trim().ToLowerInvariant();

            if (action == "select")
            {
                var swipes = _dagStore.GetEphemeralSwipes(request.SessionId, parentNodeId);
                if (swipes.Count == 0)
                {
                    throw new KeyNotFoundException($"No ephemeral swipes found for parent node {parentNodeId}.");
                }

                int idx = !string.IsNullOrWhiteSpace(request.DraftId)
                    ? swipes.ToList().FindIndex(s => s.DraftId == request.DraftId)
                    : 0;
                if (idx < 0)
                {
                    throw new KeyNotFoundException($"Swipe '{request.DraftId}' not found.");
                }

                EphemeralSwipeDraft chosen = swipes[idx];
                string? previousId = runtime.ActiveDraftByParent.GetValueOrDefault(parentNodeId);
                runtime.ActiveDraftByParent[parentNodeId] = chosen.DraftId;

                (bool dpoCaptured, string? dpoMsg) = await TryCaptureSwipeDpoAsync(
                    runtime,
                    parentNodeId,
                    chosen,
                    swipes.FirstOrDefault(s => s.DraftId == previousId && s.DraftId != chosen.DraftId),
                    request,
                    ct).ConfigureAwait(false);

                DraftMetadata? meta = runtime.DraftDetails.GetValueOrDefault(chosen.DraftId);
                return new TurnSwipeResponse(
                    request.SessionId,
                    parentNodeId,
                    chosen.DraftId,
                    chosen.DraftHash,
                    chosen.Text,
                    meta?.PrivateThoughts ?? Array.Empty<string>(),
                    meta?.HadUnclosedTrailingThought ?? false,
                    swipes.Count,
                    idx,
                    Promoted: false,
                    CommittedNodeId: null,
                    FullStageHash: meta?.FullStageHash ?? runtime.LastFullStageHash ?? string.Empty,
                    KvTelemetry: runtime.LastKvTelemetry,
                    DpoCaptured: dpoCaptured,
                    DpoMessage: dpoMsg);
            }

            if (action == "promote")
            {
                var swipes = _dagStore.GetEphemeralSwipes(request.SessionId, parentNodeId);
                string targetDraftId = request.DraftId
                    ?? runtime.ActiveDraftByParent.GetValueOrDefault(parentNodeId)
                    ?? swipes.LastOrDefault()?.DraftId
                    ?? throw new KeyNotFoundException($"No ephemeral swipe available to promote on node {parentNodeId}.");

                EphemeralSwipeDraft chosen = swipes.First(s => s.DraftId == targetDraftId);
                EphemeralSwipeDraft? rejected = swipes.FirstOrDefault(s => s.DraftId != targetDraftId);

                double now = _clock.CurrentWallUnixSeconds;
                TimelineNode committed = await _dagStore.PromoteSwipeAsync(
                    request.SessionId,
                    parentNodeId,
                    targetDraftId,
                    runtime.Mode,
                    now,
                    runtime.Mode == EngineMode.NarrativeRp ? (_dagStore.GetNode(parentNodeId)?.SceneTs ?? 0.0) + 60.0 : null,
                    "scene_main",
                    ct).ConfigureAwait(false);

                TurnCommitWatermark watermark = await _preCortex.PromoteOrEnqueueDeferredAsync(
                    parentNodeId,
                    chosen.DraftHash,
                    committed.NodeId,
                    syncFastRulesApplied: true,
                    ct).ConfigureAwait(false);
                runtime.LastWatermark = watermark;
                runtime.ActiveDraftByParent.Remove(parentNodeId);

                await NotifyDriverPostCommitAsync(runtime.Mode, committed.NodeId, ct).ConfigureAwait(false);

                (bool dpoCaptured, string? dpoMsg) = await TryCaptureSwipeDpoAsync(
                    runtime,
                    committed.NodeId,
                    chosen,
                    rejected,
                    request,
                    ct).ConfigureAwait(false);

                DraftMetadata? meta = runtime.DraftDetails.GetValueOrDefault(chosen.DraftId);
                foreach (EphemeralSwipeDraft oldDraft in swipes)
                {
                    runtime.DraftDetails.Remove(oldDraft.DraftId);
                }
                return new TurnSwipeResponse(
                    request.SessionId,
                    parentNodeId,
                    chosen.DraftId,
                    chosen.DraftHash,
                    chosen.Text,
                    meta?.PrivateThoughts ?? Array.Empty<string>(),
                    meta?.HadUnclosedTrailingThought ?? false,
                    swipes.Count,
                    0,
                    Promoted: true,
                    CommittedNodeId: committed.NodeId,
                    FullStageHash: meta?.FullStageHash ?? runtime.LastFullStageHash ?? string.Empty,
                    KvTelemetry: runtime.LastKvTelemetry,
                    DpoCaptured: dpoCaptured,
                    DpoMessage: dpoMsg);
            }

            // Default action == "generate":
            // 1. Preempt active speculative Pre-Cortex immediately
            _preCortex.PreemptOnSwipeOrFastReply(parentNodeId);

            TimelineNode parentNode = _dagStore.GetNode(parentNodeId)
                ?? throw new KeyNotFoundException($"Node {parentNodeId} not found.");
            TurnEnvelope? parentEnv = _dagStore.GetEnvelope(parentNode.EnvelopeId);
            string queryText = parentEnv is null
                ? string.Empty
                : string.Join("\n", parentEnv.Spans.Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction).Select(s => s.Text));

            double wallTs = _clock.CurrentWallUnixSeconds;
            var state6D = GetProjectedState(runtime, parentNodeId);
            ChannelScope scope = runtime.Mode == EngineMode.Companion ? ChannelScope.Private : ChannelScope.SceneEnsemble;

            StageAssemblyResult assembled = AssembleStageForHead(
                runtime,
                parentNodeId,
                branch.Name,
                runtime.CharacterId,
                queryText,
                scope,
                wallTs,
                state6D,
                request.Overrides?.ToDomain(),
                isPreview: false,
                out StageDirective directive,
                out _);

            var genOptions = new ActorGenerationOptions(MaxTokens: 512, Temperature: 0.9f, TopP: 0.95f, AllowSilenceToken: directive.AllowActiveSilence);
            var stripper = new InnerThoughtStreamStripper();
            int promptTokens = 0, cachedTokens = 0, completionTokens = 0;
            string finishReason = "stop";

            await foreach (ActorStreamChunk chunk in _modelGateway.StreamPureActorAsync(assembled.Payload, genOptions, ct).ConfigureAwait(false))
            {
                if (chunk.PromptTokens > 0) promptTokens = chunk.PromptTokens;
                if (chunk.CachedPromptTokens > 0) cachedTokens = chunk.CachedPromptTokens;
                if (chunk.CompletionTokens > 0) completionTokens = chunk.CompletionTokens;
                if (!string.IsNullOrEmpty(chunk.FinishReason)) finishReason = chunk.FinishReason;
                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    stripper.ProcessChunk(chunk.DeltaText, isCompleted: false);
                }
            }

            StrippedTurnOutput stripped = stripper.FinalizeOnAbortOrComplete(finishReason);
            string actorSpeaker = directive.SelectedActors.IsDefaultOrEmpty ? runtime.CharacterId : directive.SelectedActors[0];

            var env = new TurnEnvelope(
                EnvelopeId: $"env_{Guid.NewGuid():N}",
                NodeId: 0,
                SceneId: "scene_main",
                SpeakerId: actorSpeaker,
                PresentCast: runtime.PresentCast,
                ImpairedCast: ImmutableDictionary<string, string>.Empty,
                Spans: [new ChannelSpan("asp_0", ChannelKind.PublicSpeech, stripped.SharedTier1bText, runtime.PresentCast, ["auditory"])],
                WallTs: _clock.CurrentWallUnixSeconds,
                SceneTs: parentNode.SceneTs ?? 0.0);

            EphemeralSwipeDraft newDraft = _dagStore.HoldEphemeralSwipe(
                request.SessionId,
                parentNodeId,
                stripped.SharedTier1bText,
                env,
                ImmutableDictionary<string, float>.Empty,
                env.WallTs,
                env.SceneTs,
                "scene_main");

            runtime.ActiveDraftByParent[parentNodeId] = newDraft.DraftId;
            runtime.DraftDetails[newDraft.DraftId] = new DraftMetadata(
                stripped.PrivateThoughts,
                stripped.HadUnclosedTrailingThought,
                assembled.FullStageHash,
                finishReason,
                directive.EphemeralP0Cue);

            // Launch new speculative Pre-Cortex sandbox for the regenerated draft
            float[] stateVec6 = BuildStateVec6(state6D);
            string sharedCopy = stripped.SharedTier1bText;
            _ = _preCortex.LaunchSpeculativeSandboxAsync(
                parentNodeId,
                newDraft.DraftHash,
                sandboxCt => RunSpeculativeExtractionAsync(actorSpeaker, parentNodeId, queryText, sharedCopy, stateVec6, sandboxCt));

            var allSwipes = _dagStore.GetEphemeralSwipes(request.SessionId, parentNodeId);
            double hitRate = promptTokens > 0 ? Math.Round(cachedTokens / (double)promptTokens, 4) : 0.0;
            var telemetry = new KvTelemetrySnapshot(
                promptTokens,
                cachedTokens,
                completionTokens,
                hitRate,
                assembled.Tier2TokenCount,
                assembled.Tier2BudgetLimit,
                true,
                assembled.FullStageHash,
                assembled.Payload.PinSlotKey);
            runtime.LastKvTelemetry = telemetry;

            return new TurnSwipeResponse(
                request.SessionId,
                parentNodeId,
                newDraft.DraftId,
                newDraft.DraftHash,
                stripped.SharedTier1bText,
                stripped.PrivateThoughts,
                stripped.HadUnclosedTrailingThought,
                allSwipes.Count,
                allSwipes.Count - 1,
                Promoted: false,
                CommittedNodeId: null,
                FullStageHash: assembled.FullStageHash,
                KvTelemetry: telemetry,
                DpoCaptured: false,
                DpoMessage: null);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    /// <summary>
    /// Executes a bot-initiated private proactive outreach turn WITHOUT committing a synthetic user node,
    /// preserving LastUserMsgTs and ActiveAbsenceHours while committing the assistant outreach reply directly to SQLite.
    /// </summary>
    public async Task<TurnExecutionResult> ExecuteProactiveOutreachAsync(
        Guid sessionId,
        string proactiveTier2Cue,
        string? sourceLogicalKey = null,
        string? entryKind = null,
        bool? stripOutboundBrackets = null,
        int maxTokens = 220,
        float temperature = 0.78f,
        CancellationToken ct = default)
    {
        SessionRuntime runtime = RequireSession(sessionId);
        await runtime.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            double now = _clock.CurrentWallUnixSeconds;
            BranchRef branch = _dagStore.GetActiveBranchRef(sessionId)
                ?? throw new KeyNotFoundException($"Active branch not found for session {sessionId}.");

            uint currentHead = branch.HeadNodeId;
            if (runtime.ActiveDraftByParent.TryGetValue(currentHead, out string? pendingDraftId))
            {
                var swipes = _dagStore.GetEphemeralSwipes(sessionId, currentHead);
                EphemeralSwipeDraft? pendingDraft = swipes.FirstOrDefault(s => s.DraftId == pendingDraftId) ?? swipes.FirstOrDefault();
                if (pendingDraft is not null)
                {
                    TimelineNode promoted = await _dagStore.PromoteSwipeAsync(
                        sessionId,
                        currentHead,
                        pendingDraft.DraftId,
                        runtime.Mode,
                        now,
                        null,
                        "scene_main",
                        ct).ConfigureAwait(false);
                    runtime.ActiveDraftByParent.Remove(currentHead);
                    foreach (EphemeralSwipeDraft s in swipes) runtime.DraftDetails.Remove(s.DraftId);
                    await NotifyDriverPostCommitAsync(runtime.Mode, promoted.NodeId, ct).ConfigureAwait(false);
                    currentHead = promoted.NodeId;
                }
            }

            var state6D = GetProjectedState(runtime, currentHead);
            const string heartbeatPrompt =
                "[系统静默心跳：此刻私聊安静了一阵，对方尚未开口；请顺着此刻状态用一两句轻柔日常自然搭个话头，若觉得不合时宜也可保持沉默]";

            var proactiveOverrides = new UserOverrides(
                PinnedKeys: ImmutableArray<string>.Empty,
                MutedKeys: ImmutableArray<string>.Empty,
                SwappedBeatId: null,
                DirectorSlip: proactiveTier2Cue,
                TensionOverride: null);

            var signalInputs = new TurnSignalInputs(
                IsOwner: true,
                BotAliases: null,
                PendingGroupMessages: 0,
                IsMediaOnly: false,
                ExplicitMentionsBot: true,
                ExplicitMentionsOther: false);

            StageAssemblyResult assembled = AssembleStageForHead(
                runtime,
                currentHead,
                branch.Name,
                runtime.CharacterId,
                heartbeatPrompt,
                ChannelScope.Private,
                now,
                state6D,
                proactiveOverrides,
                isPreview: false,
                out StageDirective directive,
                out _,
                signalInputs);

            var genOptions = new ActorGenerationOptions(
                MaxTokens: Math.Clamp(maxTokens, 32, 512),
                Temperature: Math.Clamp(temperature, 0f, 1.5f),
                TopP: 0.92f,
                AllowSilenceToken: true);

            var stripper = new InnerThoughtStreamStripper();
            int promptTokens = 0, cachedTokens = 0, completionTokens = 0;
            string finishReason = "stop";

            await foreach (ActorStreamChunk chunk in _modelGateway.StreamPureActorAsync(assembled.Payload, genOptions, ct).ConfigureAwait(false))
            {
                if (chunk.PromptTokens > 0) promptTokens = chunk.PromptTokens;
                if (chunk.CachedPromptTokens > 0) cachedTokens = chunk.CachedPromptTokens;
                if (chunk.CompletionTokens > 0) completionTokens = chunk.CompletionTokens;
                if (!string.IsNullOrEmpty(chunk.FinishReason)) finishReason = chunk.FinishReason;
                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    stripper.ProcessChunk(chunk.DeltaText, isCompleted: false);
                }
            }

            StrippedTurnOutput stripped = stripper.FinalizeOnAbortOrComplete(finishReason);
            bool stripBrackets = (stripOutboundBrackets ?? _options?.StripOutboundBrackets ?? false)
                                 && runtime.Mode == EngineMode.Companion;
            string finalSharedText = stripBrackets
                ? StripParentheticalStageBrackets(stripped.SharedTier1bText)
                : stripped.SharedTier1bText;

            double hitRate = promptTokens > 0 ? Math.Round(cachedTokens / (double)promptTokens, 4) : 0.0;
            var telemetry = new KvTelemetrySnapshot(
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: completionTokens,
                CacheHitRate: hitRate,
                Tier2Tokens: assembled.Tier2TokenCount,
                Tier2BudgetLimit: assembled.Tier2BudgetLimit,
                Bp4CachePreserved: true,
                FullStageHash: assembled.FullStageHash,
                PinSlotKey: assembled.Payload.PinSlotKey);
            runtime.LastKvTelemetry = telemetry;

            if (string.IsNullOrWhiteSpace(finalSharedText))
            {
                return new TurnExecutionResult(
                    sessionId,
                    currentHead,
                    null,
                    string.Empty,
                    stripped.PrivateThoughts,
                    ActiveSilence: true,
                    FinishReason: "proactive_silence",
                    Telemetry: telemetry);
            }

            string actorSpeaker = directive.SelectedActors.IsDefaultOrEmpty ? runtime.CharacterId : directive.SelectedActors[0];
            double botSendTs = _clock.CurrentWallUnixSeconds;
            var assistantSpans = new List<ChannelSpan>
            {
                new("asp_0", ChannelKind.PublicSpeech, finalSharedText, runtime.PresentCast, ["auditory", "visual"])
            };
            int pIdx = 1;
            foreach (string pt in stripped.PrivateThoughts)
            {
                assistantSpans.Add(new ChannelSpan($"asp_{pIdx++}", ChannelKind.PrivateThought, pt, [actorSpeaker], ["internal"]));
            }

            var assistantEnvelope = new TurnEnvelope(
                EnvelopeId: $"env_{Guid.NewGuid():N}",
                NodeId: 0,
                SceneId: "private_proactive",
                SpeakerId: actorSpeaker,
                PresentCast: runtime.PresentCast,
                ImpairedCast: ImmutableDictionary<string, string>.Empty,
                Spans: [.. assistantSpans],
                WallTs: botSendTs,
                SceneTs: 0.0);

            TimelineNode committedAssistant = await _dagStore.CommitTurnAsync(
                sessionId,
                runtime.Mode,
                botSendTs,
                null,
                "private_proactive",
                assistantEnvelope,
                ImmutableDictionary<string, float>.Empty,
                taintedTurn: false,
                ct: ct).ConfigureAwait(false);

            runtime.LastBotSendWallTs = botSendTs;
            runtime.RecordTurnSpeaker(isBot: true);
            await NotifyDriverPostCommitAsync(runtime.Mode, committedAssistant.NodeId, ct).ConfigureAwait(false);

            // Consume the triggering proactive nudge/promise explicitly so it is never repeated
            if (!string.IsNullOrWhiteSpace(sourceLogicalKey) && runtime.Mode == EngineMode.Companion)
            {
                ImmutableArray<string> promiseKeys = string.Equals(entryKind, CompanionLedgerService.KindPromise, StringComparison.OrdinalIgnoreCase)
                    ? [sourceLogicalKey]
                    : ImmutableArray<string>.Empty;
                ImmutableArray<string> nudgeKeys = string.Equals(entryKind, CompanionLedgerService.KindNudge, StringComparison.OrdinalIgnoreCase)
                    ? [sourceLogicalKey]
                    : ImmutableArray<string>.Empty;

                if (!promiseKeys.IsDefaultOrEmpty || !nudgeKeys.IsDefaultOrEmpty)
                {
                    await _companionDriver.LedgerService.MarkInjectedConsumedAsync(
                        committedAssistant.NodeId,
                        promiseKeys,
                        nudgeKeys,
                        now: botSendTs,
                        ct: ct).ConfigureAwait(false);
                }
            }

            return new TurnExecutionResult(
                sessionId,
                committedAssistant.NodeId,
                null,
                finalSharedText,
                stripped.PrivateThoughts,
                ActiveSilence: false,
                FinishReason: finishReason,
                Telemetry: telemetry);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task<DagBranchActionResponse> CheckoutBranchAsync(DagCheckoutRequest request, CancellationToken ct = default)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);
        BranchRef branch = await _dagStore.CheckoutBranchAsync(request.SessionId, request.BranchName, ct).ConfigureAwait(false);
        var state6D = GetProjectedState(runtime, branch.HeadNodeId);
        if (runtime.Mode == EngineMode.Companion)
        {
            CompanionHomeostasisEngine sessionEngine = _companionDriver.GetOrCreateSessionEngine(runtime.SessionId, runtime.CharacterId);
            var vec = StateVector6D.FromDictionary(state6D, sessionEngine.Profile);
            sessionEngine.RestoreAnchor(vec, _clock.CurrentWallUnixSeconds, 0.0);
        }
        return new DagBranchActionResponse(request.SessionId, branch.Name, branch.HeadNodeId, branch.TurnCount, state6D);
    }

    public async Task<DagBranchActionResponse> ForkBranchAsync(DagForkRequest request, CancellationToken ct = default)
    {
        SessionRuntime runtime = RequireSession(request.SessionId);
        BranchRef? activeBefore = _dagStore.GetActiveBranchRef(request.SessionId);
        BranchRef branch = await _dagStore.ForkBranchAsync(request.SessionId, request.NewBranchName, request.FromNodeId, request.Checkout, ct).ConfigureAwait(false);
        if (activeBefore is not null)
        {
            BranchEpochState srcEpoch = runtime.GetOrCreateBranchEpoch(activeBefore.Name);
            TimelineNode? forkNode = _dagStore.GetNode(request.FromNodeId);
            int forkTurnSeq = forkNode?.TurnSeq ?? 0;
            if (srcEpoch.EvictedMessagesCount > 0 && forkTurnSeq > srcEpoch.EvictedMessagesCount)
            {
                BranchEpochState dstEpoch = runtime.GetOrCreateBranchEpoch(branch.Name);
                dstEpoch.Tier1aEpochLedger = srcEpoch.Tier1aEpochLedger;
                dstEpoch.EvictedMessagesCount = srcEpoch.EvictedMessagesCount;
                dstEpoch.LastEvictedNodeId = srcEpoch.LastEvictedNodeId;
            }
        }
        var state6D = GetProjectedState(runtime, branch.HeadNodeId);
        if (runtime.Mode == EngineMode.Companion && request.Checkout)
        {
            CompanionHomeostasisEngine sessionEngine = _companionDriver.GetOrCreateSessionEngine(runtime.SessionId, runtime.CharacterId);
            var vec = StateVector6D.FromDictionary(state6D, sessionEngine.Profile);
            sessionEngine.RestoreAnchor(vec, _clock.CurrentWallUnixSeconds, 0.0);
        }
        return new DagBranchActionResponse(request.SessionId, branch.Name, branch.HeadNodeId, branch.TurnCount, state6D);
    }

    public DagTreeResponse GetDagTree(Guid sessionId)
    {
        SessionRuntime runtime = RequireSession(sessionId);
        BranchRef activeBranch = _dagStore.GetActiveBranchRef(sessionId)
            ?? throw new KeyNotFoundException($"Active branch not found for session {sessionId}.");

        var nodes = _dagStore.GetSessionNodes(sessionId).Select(n =>
        {
            TurnEnvelope? env = _dagStore.GetEnvelope(n.EnvelopeId);
            string speaker = env?.SpeakerId ?? (n.TurnSeq == 0 ? "system" : "unknown");
            string preview = n.TurnSeq == 0
                ? "Genesis"
                : string.Join(" ", env?.Spans.Where(s => s.Channel != ChannelKind.PrivateThought).Select(s => s.Text) ?? []);
            if (preview.Length > 72) preview = preview[..72] + "…";

            return new DagNodeDto(
                n.NodeId,
                n.ParentId,
                n.TurnSeq,
                n.Mode,
                n.WallTs,
                n.SceneTs,
                n.SceneLabel,
                speaker,
                preview,
                n.CommitState.ToString(),
                n.TaintedTurn);
        }).ToArray();

        var branches = _dagStore.ListBranches(sessionId)
            .Select(b => new BranchSummaryDto(b.Name, b.HeadNodeId, b.TurnCount, string.Equals(b.Name, activeBranch.Name, StringComparison.Ordinal)))
            .ToArray();

        string? selectedId = runtime.ActiveDraftByParent.GetValueOrDefault(activeBranch.HeadNodeId);
        var swipes = _dagStore.GetEphemeralSwipes(sessionId, activeBranch.HeadNodeId)
            .Select(s => new EphemeralSwipeDto(
                s.DraftId,
                s.ParentNodeId,
                s.DraftHash,
                s.Text.Length > 72 ? s.Text[..72] + "…" : s.Text,
                s.WallTs,
                string.Equals(s.DraftId, selectedId, StringComparison.Ordinal)))
            .ToArray();

        return new DagTreeResponse(sessionId, activeBranch.Name, activeBranch.HeadNodeId, nodes, branches, swipes);
    }

    public CepackImportResponse ImportCepack(string fileName, byte[] rawBytes) =>
        ImportCepackAsync(fileName, rawBytes, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<CepackImportResponse> ImportCepackAsync(string fileName, byte[] rawBytes, CancellationToken ct = default)
    {
        if (rawBytes.LongLength > CepackCompiler.MaxEntryBytes)
        {
            throw new InvalidDataException($"Import payload '{fileName}' exceeds 64MB limit.");
        }

        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        CompiledCepack pkg;

        if (ext == ".cepack")
        {
            pkg = _cepackStore.LoadCepackBytes(rawBytes, register: true);
        }
        else if (ext is ".charx" or ".zip")
        {
            pkg = CepackCompiler.CompileFromCharxBytes(rawBytes);
        }
        else if (ext == ".png")
        {
            pkg = CepackCompiler.CompileFromPngBytes(rawBytes);
        }
        else if (ext == ".risum")
        {
            pkg = CepackCompiler.CompileFromRisuMBytes(rawBytes);
        }
        else if (ext == ".json")
        {
            pkg = CepackCompiler.CompileFromCardJson(Encoding.UTF8.GetString(rawBytes));
        }
        else
        {
            // Sniff magic bytes (PNG / ZIP / RisuM / JSON)
            if (rawBytes.Length >= 4 && rawBytes[0] == 0x89 && rawBytes[1] == 0x50)
            {
                pkg = CepackCompiler.CompileFromPngBytes(rawBytes);
            }
            else if (rawBytes.Length >= 4 && rawBytes[0] == 0x50 && rawBytes[1] == 0x4B)
            {
                pkg = CepackCompiler.CompileFromCharxBytes(rawBytes);
            }
            else if (rawBytes.Length >= 6 && rawBytes[0] == 0x6F)
            {
                pkg = CepackCompiler.CompileFromRisuMBytes(rawBytes);
            }
            else
            {
                pkg = CepackCompiler.CompileFromCardJson(Encoding.UTF8.GetString(rawBytes));
            }
        }

        await _cepackStore.PersistPackageAsync(pkg, fileName, _clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        _registeredCharacters[pkg.CharacterId] = 1;

        return new CepackImportResponse(
            pkg.CharacterId,
            pkg.Name,
            pkg.FormatVersion,
            pkg.Tier0aWorldBytes.Length,
            pkg.Tier0bActorBytes.Length,
            pkg.Tier2LoreEntries.Length,
            pkg.RegexScripts.Length,
            pkg.Warnings);
    }

    private StageAssemblyResult AssembleStageForHead(
        SessionRuntime runtime,
        uint headNodeId,
        string branchName,
        string actorId,
        string queryText,
        ChannelScope scope,
        double wallTs,
        ImmutableDictionary<string, float> state6D,
        UserOverrides? overrides,
        bool isPreview,
        out StageDirective directive,
        out RetrievalResult retrieval,
        TurnSignalInputs? signalInputs = null)
    {
        CompiledCepack sessionPkg = GetOrSeedCharacterPackage(runtime.CharacterId);
        TimelineNode? headNode = _dagStore.GetNode(headNodeId);

        var ctx = new TurnContext(
            HeadNodeId: headNodeId,
            Mode: runtime.Mode,
            ChannelScope: scope,
            PresentCast: runtime.PresentCast,
            WallTs: wallTs,
            SceneTs: headNode?.SceneTs,
            SceneTurn: headNode?.TurnSeq ?? 0,
            ViewerActorId: actorId,
            UserInputText: queryText,
            CharacterId: runtime.CharacterId);

        TurnSignals signals = BuildTurnSignals(runtime, scope, queryText, wallTs, state6D, signalInputs);

        if (runtime.Mode == EngineMode.NarrativeRp)
        {
            directive = isPreview
                ? _theatreDriver.HotPathPreview(in ctx, in signals, overrides)
                : _theatreDriver.HotPathDirect(in ctx, in signals, overrides);
        }
        else
        {
            directive = _companionDriver.HotPathDirect(in ctx, in signals);
        }

        string effectiveActorId = isPreview
            ? actorId
            : (!directive.SelectedActors.IsDefaultOrEmpty &&
               !string.Equals(directive.SelectedActors[0], "user", StringComparison.OrdinalIgnoreCase)
                ? directive.SelectedActors[0]
                : actorId);

        CompiledCepack? actorPkg = string.Equals(effectiveActorId, runtime.CharacterId, StringComparison.Ordinal)
            ? sessionPkg
            : _cepackStore.GetPackage(effectiveActorId);

        string actorTier0b = actorPkg is not null
            ? actorPkg.Tier0bActorBytes
            : $"你是同台在场角色「{effectiveActorId}」。只依据你亲眼所见、亲耳所闻或被明确告知的事实说话与行动，保持独立人设与立场，绝不代演其他角色或用户。";

        IReadOnlyList<CowRecordHeader> visibleCandidates = _dagStore.GetVisible<CowRecordHeader>(headNodeId);
        var visibleBitmap = _dagStore.GetVisibleRowBitmap(headNodeId);
        var sparseEdges = _dagStore.GetSparseEdges(headNodeId);
        var dyadicBeliefs = _dagStore.GetVisible<DyadicBeliefFrameRow>(headNodeId, effectiveActorId);

        // Cross-session read-only Owner public-safe fact whitelist (default EMPTY; explicit admin opt-in only).
        // Private promises, nudges, episodes, totems, and un-whitelisted private facts NEVER enter SocialGroup.
        if (scope == ChannelScope.SocialGroup && _globalSharedStore is not null)
        {
            IReadOnlyList<PublicWhitelistedFactEntry> whitelisted = _globalSharedStore.ListWhitelistedFacts(onlyEnabled: true);
            if (whitelisted.Count > 0)
            {
                var merged = new List<CowRecordHeader>(visibleCandidates.Count + whitelisted.Count);
                merged.AddRange(visibleCandidates);
                Half[] semBuf = new Half[StaticTextEmbedder.EmbeddingDim];
                foreach (PublicWhitelistedFactEntry wf in whitelisted)
                {
                    _embedder.Embed256(wf.FactText, semBuf);
                    merged.Add(new LifecycleFactRow(
                        RowId: 0,
                        LogicalKey: $"global_public_fact:{wf.LogicalKey}",
                        BornNodeId: headNodeId,
                        RetiredAtNodeId: null,
                        ProvenanceNodeIds: ImmutableArray<uint>.Empty,
                        OwnerPov: effectiveActorId,
                        AudienceScope: [PovFirewall.PublicWorldAudience],
                        SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.95f),
                        FactText: wf.FactText,
                        Entities: wf.Entities,
                        SupersedesKey: null,
                        ContradictsKeys: ImmutableArray<string>.Empty,
                        StateView: LifecycleStateView.Current,
                        SupportCount: 2,
                        Confidence: 0.95f,
                        StaticSemVec256: [.. semBuf]));
                }
                visibleCandidates = merged;
                visibleBitmap = visibleBitmap.WithAdded(0);
            }
        }

        int? customWMax = null;
        int? customBlockN = null;
        int? maxEpochBlocks = null;
        BranchEpochState epoch = runtime.GetOrCreateBranchEpoch(branchName);
        if (runtime.Mode == EngineMode.Companion)
        {
            int compWMax = GetEffectiveCompanionHistoryWindow();
            int compBlockN = Math.Clamp(compWMax / 5, 8, Math.Max(8, compWMax / 2));
            int compMaxEpochs = GetEffectiveCompanionMaxRetainedEpochs();
            customWMax = compWMax;
            customBlockN = compBlockN;
            maxEpochBlocks = compMaxEpochs;

            if (epoch.LastAppliedHistoryWindow != 0 &&
                (epoch.LastAppliedHistoryWindow != compWMax || epoch.LastAppliedMaxEpochs != compMaxEpochs))
            {
                epoch.EvictedMessagesCount = 0;
                epoch.LastEvictedNodeId = 0;
                epoch.LastWindowNodeIds = [];
                epoch.Tier1aEpochLedger = string.Empty;
            }
            epoch.LastAppliedHistoryWindow = compWMax;
            epoch.LastAppliedMaxEpochs = compMaxEpochs;
        }

        var history = BuildHistoryForStage(
            runtime.SessionId,
            headNodeId,
            effectiveActorId,
            epoch,
            scope,
            customWMax,
            customBlockN,
            maxEpochBlocks,
            out string? currentUserTailText);
        string userMessageText = !string.IsNullOrWhiteSpace(queryText)
            ? queryText
            : currentUserTailText ?? "……";

        string recentContextSearchText = BuildRecentContextSearchText(history, userMessageText, signalInputs?.ReplyTargetHint, maxHistoryTurns: 6);
        string effectiveRetrievalQuery = scope == ChannelScope.SocialGroup
            ? BuildRecentContextSearchText(history, queryText, signalInputs?.ReplyTargetHint, maxHistoryTurns: 3, maxChars: 360)
            : queryText;

        var retrievalReq = new RetrievalRequest(
            HeadNodeId: headNodeId,
            ViewerActorId: effectiveActorId,
            PresentCast: runtime.PresentCast,
            QueryText: effectiveRetrievalQuery,
            CurrentWallTs: wallTs,
            CurrentState6D: state6D,
            CurrentTension: runtime.Mode == EngineMode.NarrativeRp ? _theatreDriver.GetBranchState(headNodeId).CurrentTension : 0f,
            TargetTension: runtime.Mode == EngineMode.NarrativeRp ? _theatreDriver.GetBranchState(headNodeId).TargetTension : 0f,
            IsTheatreMode: runtime.Mode == EngineMode.NarrativeRp,
            ConsecutiveLowMoodTurns: runtime.ConsecutiveLowMoodTurns,
            PreviousWorkingEchoKeys: runtime.PreviousWorkingEchoKeys,
            RecentlyInjectedNegativeKeys: runtime.RecentlyInjectedNegativeKeys,
            Overrides: overrides);

        retrieval = _retrieval.Retrieve(
            retrievalReq,
            visibleCandidates,
            visibleBitmap,
            sparseEdges,
            dyadicBeliefs);

        IEnumerable<LorebookEntry> lorePool = actorPkg is not null && !ReferenceEquals(actorPkg, sessionPkg)
            ? sessionPkg.Tier2LoreEntries.Concat(actorPkg.Tier2LoreEntries)
            : sessionPkg.Tier2LoreEntries;

        var scopedLore = lorePool
            .Where(l =>
            {
                string sc = (l.Scope ?? "both").Trim();
                if (sc.Equals("private", StringComparison.OrdinalIgnoreCase))
                {
                    return scope == ChannelScope.Private;
                }
                if (sc.Equals("group", StringComparison.OrdinalIgnoreCase))
                {
                    return scope == ChannelScope.SocialGroup;
                }
                return true;
            })
            .Where(l => l.Constant || l.Keys.Any(k => recentContextSearchText.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(l => l.Constant ? 0 : 1)
            .ThenBy(l => l.InsertionOrder)
            .ToArray();

        var constantLore = scopedLore.Where(l => l.Constant).Select(l => l.Content);
        var keywordLore = scopedLore.Where(l => !l.Constant).Take(5).Select(l => l.Content);
        var matchedLore = constantLore
            .Concat(keywordLore)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var totems = _dagStore.GetVisible<SharedTotemRow>(headNodeId);
        var scripts = _dagStore.GetVisible<IfThenScriptRow>(headNodeId, effectiveActorId)
            .Where(s => s.Approval == ApprovalStatus.Approved && s.Lifecycle == ScriptLifecycle.Promoted)
            .ToArray();

        string? ephemeralCue = directive.EphemeralP0Cue;
        if (runtime.Mode == EngineMode.Companion)
        {
            var p0Extra = new List<string>(2);
            string? identityAnchor = BuildCompanionIdentityAnchor(userMessageText, scope, signals.IsOwner);
            if (!string.IsNullOrWhiteSpace(identityAnchor))
            {
                p0Extra.Add(identityAnchor);
            }
            if (!string.IsNullOrWhiteSpace(signalInputs?.ReplyTargetHint))
            {
                p0Extra.Add($"[本次回应焦点] {signalInputs.ReplyTargetHint.Trim()}");
            }
            if (p0Extra.Count > 0)
            {
                string prefix = string.Join("\n", p0Extra);
                ephemeralCue = string.IsNullOrWhiteSpace(ephemeralCue)
                    ? prefix
                    : string.Concat(prefix, "\n", ephemeralCue);
            }
        }

        string spatiotemporalAnchor = runtime.Mode == EngineMode.NarrativeRp
            ? $"[场景:{headNode?.SceneLabel ?? "main"} | 场次:{headNode?.TurnSeq ?? 0}]"
            : CloudGroupAirPlanner.FormatBeijingClock(wallTs);

        var assemblyInput = new StageAssemblyInput(
            SessionId: runtime.SessionId.ToString("N"),
            ActorId: effectiveActorId,
            ActiveLoraAdapterId: runtime.ActiveLoraAdapterId,
            Mode: runtime.Mode,
            IsNoLoraEnsemble: runtime.IsNoLoraEnsemble,
            Tier0aWorldBytes: sessionPkg.Tier0aWorldBytes,
            Tier0bActorBytes: actorTier0b,
            Tier1aEpochLedgerBytes: epoch.Tier1aEpochLedger,
            Tier1bHistory: history,
            CurrentUserText: userMessageText,
            CommitmentAnchor: directive.ActiveCommitmentAnchor,
            SpatiotemporalAnchor: spatiotemporalAnchor,
            WhisperOrCompanionStateCue: ephemeralCue,
            DyadicBeliefs: dyadicBeliefs,
            HeadNodeId: headNodeId,
            RetrievedMemories: retrieval.Items,
            HitTotems: totems,
            ActiveIfThenScripts: scripts,
            ReroutedLoreEntries: matchedLore,
            Overrides: overrides,
            IsOwner: signals.IsOwner,
            ImageUrls: signalInputs?.ImageUrls,
            CustomWMax: customWMax,
            CustomEvictionBlockN: customBlockN,
            MaxTier1aEpochBlocks: maxEpochBlocks);

        return _stageAssembler.Assemble(assemblyInput);
    }

    private static string BuildRecentContextSearchText(
        ImmutableArray<CanonicalMessage> history,
        string currentText,
        string? replyTargetHint,
        int maxHistoryTurns,
        int maxChars = 0)
    {
        var sb = new StringBuilder(512);
        if (!history.IsDefaultOrEmpty && maxHistoryTurns > 0)
        {
            int start = Math.Max(0, history.Length - maxHistoryTurns);
            for (int i = start; i < history.Length; i++)
            {
                string c = history[i].Content;
                if (!string.IsNullOrWhiteSpace(c))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(c);
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(replyTargetHint))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(replyTargetHint);
        }
        if (!string.IsNullOrWhiteSpace(currentText))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(currentText);
        }
        string result = sb.ToString();
        if (maxChars > 0 && result.Length > maxChars)
        {
            result = result[^maxChars..];
        }
        return result;
    }

    private ImmutableArray<CanonicalMessage> BuildHistoryForStage(
        Guid sessionId,
        uint headNodeId,
        string viewerActorId,
        BranchEpochState epoch,
        ChannelScope scope,
        int? customWMax,
        int? customBlockN,
        int? maxEpochBlocks,
        out string? currentUserTail)
    {
        currentUserTail = null;
        var chain = new List<TimelineNode>();
        uint? cursor = headNodeId;
        bool stoppedAtEvictedAnchor = false;
        int maxScanCap = int.MaxValue;
        bool isColdCompanionFastForward =
            epoch.LastEvictedNodeId == 0 &&
            epoch.EvictedMessagesCount == 0 &&
            string.IsNullOrEmpty(epoch.Tier1aEpochLedger) &&
            customWMax is { } cw &&
            customBlockN is { } cb &&
            maxEpochBlocks is { } cm;
        if (isColdCompanionFastForward)
        {
            int maxHorizonScan = Math.Max(customWMax!.Value, (customWMax.Value - customBlockN!.Value) + (maxEpochBlocks!.Value * customBlockN.Value));
            maxScanCap = maxHorizonScan + customBlockN.Value + 32;
        }

        while (cursor is { } nid && nid != 0)
        {
            if (epoch.LastEvictedNodeId != 0 && nid == epoch.LastEvictedNodeId)
            {
                stoppedAtEvictedAnchor = true;
                break;
            }
            if (chain.Count >= maxScanCap)
            {
                break;
            }
            TimelineNode? node = _dagStore.GetNode(nid);
            if (node is null || node.SessionId != sessionId)
            {
                break;
            }
            if (node.TurnSeq > 0)
            {
                chain.Add(node);
            }
            cursor = node.ParentId;
        }
        chain.Reverse();

        if (chain.Count == 0)
        {
            epoch.LastWindowNodeIds = [];
            return ImmutableArray<CanonicalMessage>.Empty;
        }

        // If latest node is a user turn, pull it out as CurrentUserText tail rather than duplicating in Tier1bHistory
        int limit = chain.Count;
        TimelineNode last = chain[^1];
        TurnEnvelope? lastEnv = _dagStore.GetEnvelope(last.EnvelopeId);
        if (lastEnv is not null && string.Equals(lastEnv.SpeakerId, "user", StringComparison.OrdinalIgnoreCase))
        {
            currentUserTail = string.Join("\n", lastEnv.Spans.Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction or ChannelKind.Whisper).Select(s => s.Text));
            limit--;
        }

        int start;
        if (stoppedAtEvictedAnchor)
        {
            start = 0;
        }
        else if (isColdCompanionFastForward)
        {
            int wMax = customWMax!.Value;
            int nBlock = customBlockN!.Value;
            int maxEp = maxEpochBlocks!.Value;
            int maxHorizon = Math.Max(wMax, (wMax - nBlock) + (maxEp * nBlock));
            int localSkip = 0;
            if (limit > maxHorizon)
            {
                int fastForward = ((limit - maxHorizon) / nBlock) * nBlock;
                localSkip = Math.Clamp(fastForward, 0, Math.Max(0, limit - (wMax - nBlock)));
            }
            start = localSkip;
            if (start > 0)
            {
                epoch.LastEvictedNodeId = chain[start - 1].NodeId;
                epoch.EvictedMessagesCount = Math.Max(epoch.EvictedMessagesCount, chain[start - 1].TurnSeq);
            }
            else if (cursor is { } olderParent && olderParent != 0 && chain.Count >= maxScanCap)
            {
                epoch.LastEvictedNodeId = olderParent;
            }
        }
        else
        {
            start = Math.Clamp(epoch.EvictedMessagesCount, 0, limit);
            if (start > 0)
            {
                epoch.LastEvictedNodeId = chain[start - 1].NodeId;
            }
        }

        var messages = new List<CanonicalMessage>(Math.Max(0, limit - start));
        var messageNodeIds = new List<uint>(Math.Max(0, limit - start));
        TimeZoneInfo? groupTz = scope == ChannelScope.SocialGroup ? CompanionHomeostasisEngine.ResolveDefaultTimeZone() : null;
        double prevWallTs = 0.0;

        for (int i = start; i < limit; i++)
        {
            TimelineNode node = chain[i];
            TurnEnvelope? env = _dagStore.GetEnvelope(node.EnvelopeId);
            if (env is null) continue;

            var visibleSpans = PovFirewall.FilterEnvelopeSpansForViewer(env, viewerActorId);
            string body = string.Join("\n", visibleSpans.Select(s => s.Text));
            if (string.IsNullOrWhiteSpace(body)) continue;

            if (groupTz is not null && prevWallTs > 0.0 && node.WallTs > prevWallTs && (node.WallTs - prevWallTs) >= 300.0)
            {
                int gapMins = Math.Max(5, (int)Math.Round((node.WallTs - prevWallTs) / 60.0));
                DateTimeOffset localMsg = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)node.WallTs), groupTz);
                body = $"[── {localMsg:HH:mm}（距上条 {gapMins} 分钟）──]\n{body}";
            }
            if (node.WallTs > 0.0)
            {
                prevWallTs = node.WallTs;
            }

            bool isUser = string.Equals(env.SpeakerId, "user", StringComparison.OrdinalIgnoreCase);
            messages.Add(new CanonicalMessage(isUser ? "user" : "assistant", body, isUser ? null : env.SpeakerId));
            messageNodeIds.Add(node.NodeId);
        }

        epoch.LastWindowNodeIds = [.. messageNodeIds];
        return [.. messages];
    }

    private IReadOnlyList<TurnViewItem> BuildTurnViewList(Guid sessionId, uint headNodeId, SessionRuntime runtime)
    {
        const int MaxTurnViewItems = 500;
        var chain = new List<TimelineNode>(MaxTurnViewItems);
        uint? cursor = headNodeId;
        while (cursor is { } nid && nid != 0 && chain.Count < MaxTurnViewItems)
        {
            TimelineNode? node = _dagStore.GetNode(nid);
            if (node is null || node.SessionId != sessionId) break;
            if (node.TurnSeq > 0) chain.Add(node);
            cursor = node.ParentId;
        }
        chain.Reverse();

        var items = new List<TurnViewItem>(chain.Count + 1);
        foreach (TimelineNode node in chain)
        {
            if (string.Equals(node.SceneLabel, "state_calibration", StringComparison.Ordinal))
            {
                continue;
            }
            TurnEnvelope? env = _dagStore.GetEnvelope(node.EnvelopeId);
            var spans = env?.Spans ?? ImmutableArray<ChannelSpan>.Empty;
            if (spans.IsDefaultOrEmpty)
            {
                continue;
            }
            var thoughts = spans.Where(s => s.Channel == ChannelKind.PrivateThought).Select(s => s.Text).ToArray();
            items.Add(new TurnViewItem(
                node.NodeId,
                node.ParentId,
                node.TurnSeq,
                env?.SpeakerId ?? "unknown",
                node.CommitState.ToString(),
                null,
                node.WallTs,
                node.SceneTs,
                node.SceneLabel,
                spans,
                thoughts,
                node.TaintedTurn));
        }

        // Append active EphemeralSwipe at current head so UI renders latest assistant draft seamlessly
        var swipes = _dagStore.GetEphemeralSwipes(sessionId, headNodeId);
        if (swipes.Count > 0)
        {
            string? selectedId = runtime.ActiveDraftByParent.GetValueOrDefault(headNodeId);
            EphemeralSwipeDraft active = swipes.FirstOrDefault(s => s.DraftId == selectedId) ?? swipes[^1];
            DraftMetadata? meta = runtime.DraftDetails.GetValueOrDefault(active.DraftId);

            items.Add(new TurnViewItem(
                NodeId: 0,
                ParentId: active.ParentNodeId,
                TurnSeq: items.Count + 1,
                SpeakerId: active.Envelope?.SpeakerId ?? runtime.CharacterId,
                CommitState: nameof(CommitState.EphemeralSwipe),
                DraftId: active.DraftId,
                WallTs: active.WallTs,
                SceneTs: active.SceneTs,
                SceneLabel: active.SceneLabel,
                Spans: active.Envelope?.Spans ?? [new ChannelSpan("sw_0", ChannelKind.PublicSpeech, active.Text, runtime.PresentCast, ["auditory"])],
                PrivateThoughts: meta?.PrivateThoughts ?? Array.Empty<string>(),
                TaintedTurn: false));
        }

        return items;
    }

    private async Task<IReadOnlyList<CowRecordHeader>> RunSpeculativeExtractionAsync(
        string actorId,
        uint parentNodeId,
        string userText,
        string assistantText,
        float[] stateVec6,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(assistantText))
        {
            return Array.Empty<CowRecordHeader>();
        }

        string evidence = assistantText.Length <= 60 ? assistantText : assistantText[..60];
        Span<Half> semBuf = stackalloc Half[StaticTextEmbedder.EmbeddingDim];
        _embedder.Embed256($"{userText} {assistantText}", semBuf);

        string logicalKey = $"esk:h:{Blake3Hasher.HashHex16($"{actorId}:{parentNodeId}:{evidence}")}";
        var esk = new SensoryEskRow(
            RowId: 0,
            LogicalKey: logicalKey,
            BornNodeId: parentNodeId,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: [parentNodeId],
            OwnerPov: actorId,
            AudienceScope: ["user", actorId],
            SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.9f),
            TactileCues: ImmutableArray<string>.Empty,
            OlfactoryCues: ImmutableArray<string>.Empty,
            ThermalCues: ImmutableArray<string>.Empty,
            AuditorySilenceCues: ImmutableArray<string>.Empty,
            MicroSceneEvidence: evidence,
            VerbatimQuote: assistantText.Length <= 60 ? null : (assistantText.Length <= 120 ? assistantText : assistantText[..120]),
            LinkedTotemIds: ImmutableArray<string>.Empty,
            EncStateVec: [.. stateVec6],
            StaticSemVec256: [.. semBuf.ToArray()],
            ArousalNorm: 0.25f,
            Valence: 0.1f,
            UnresolvedConflict: 0.1f,
            BaseHalfLifeSeconds: 21f * 86400f,
            StcRescueBoost: 0f,
            DecayTier: MemoryDecayTier.Episodic);

        await Task.CompletedTask.ConfigureAwait(false);
        return [esk];
    }

    /// <summary>
    /// Drains buffered live Companion turns (up to 6 per batch) and invokes PreCortex Flash JSON
    /// to extract objective user facts (LifecycleFactRow) and shared micro-episodes (SensoryEskRow),
    /// deduplicating against existing visible memory via content hash and 256-dim cosine similarity.
    /// </summary>
    public async Task<int> FlushPendingCompanionMemoriesAsync(Guid sessionId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionRuntime? runtime))
        {
            return 0;
        }

        await runtime.MemoryExtractGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int configuredBatch = Math.Clamp(_runtimeConfig?.Current.Memory.ExtractBatchSize ?? 5, 2, 20);
            int maxDrain = Math.Max(6, configuredBatch);
            List<PendingCompanionMemoryTurn> batch;
            lock (runtime.PendingMemorySync)
            {
                if (runtime.PendingCompanionMemoryTurns.Count == 0)
                {
                    return 0;
                }
                int take = Math.Min(maxDrain, runtime.PendingCompanionMemoryTurns.Count);
                batch = runtime.PendingCompanionMemoryTurns.GetRange(0, take);
                runtime.PendingCompanionMemoryTurns.RemoveRange(0, take);
            }

            bool isGroupBatch = batch.Any(t => t.Scope == ChannelScope.SocialGroup);
            var dialogSb = new StringBuilder(1024);
            int validTurns = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                PendingCompanionMemoryTurn t = batch[i];
                string userLine = t.Scope == ChannelScope.SocialGroup
                    ? SanitizeGroupMemoryUserTurn(t.UserText)
                    : t.UserText;
                if (string.IsNullOrWhiteSpace(userLine))
                {
                    continue;
                }
                validTurns++;
                dialogSb.Append("[回合").Append(validTurns).Append("]\n");
                dialogSb.Append("对方: ").AppendLine(userLine.Length <= 240 ? userLine : userLine[..240] + "…");
                dialogSb.Append(runtime.CharacterName).Append(": ").AppendLine(t.AssistantText.Length <= 240 ? t.AssistantText : t.AssistantText[..240] + "…");
            }
            if (validTurns == 0)
            {
                return 0;
            }

            const string privateSystemPrompt = """
                你是伴侣型私聊记忆提炼器。请从以下最近几轮真实对话中，只提炼真正值得长期记住的：
                1) facts：关于说话者（主人）的客观稳定事实、偏好、近期计划或关系信息；
                2) episodes：双方共同经历的有温度的小片段或值得回味的话题。
                若只是“早安/嗯/哈哈”等日常寒暄且无实质信息，请直接返回 {"facts":[],"episodes":[]}。
                严格只输出 JSON：
                {"facts":[{"fact":"简洁中文事实","entities":["实体1"],"confidence":0.85}],"episodes":[{"summary":"客观短句(<=60字)","quote":"可选原话(<=48字)","arousal":0.3,"valence":0.2}]}
                """;

            const string groupSystemPrompt = """
                你是群聊记忆提炼器。请严格区分“长期稳定人物事实”与“一次性水群废话”：
                1) facts 仅记录【有明确具体群友昵称作主语】的长期稳定属性、长期偏好、固定身份或持续项目，且 entities 必须包含该具体群友昵称；
                   - 严禁提取无主语或泛指主语（如“对方…”“群友…”“有人…”“大家…”）；
                   - 严禁提取群昵称括号后缀玩梗/头衔、Bot 签到/运势/抽签指令输出；
                   - 严禁将“今天/刚才/现在/待会要去吃饭、睡觉、水群、打一把”等一次性瞬时闲聊写入 facts（若只是短期动态可标记 "ephemeral": true，普通水群请直接省略）；
                2) episodes：仅记录群里发生的有记忆点的小片段（<=60字）。
                若只是普通水群/寒暄/玩梗且无长期信息，请直接返回 {"facts":[],"episodes":[]}。
                严格只输出 JSON：
                {"facts":[{"fact":"[具体昵称]的稳定事实","entities":["具体昵称","实体"],"confidence":0.85,"ephemeral":false}],"episodes":[{"summary":"客观短句(<=60字)","quote":"可选原话(<=48字)","arousal":0.3,"valence":0.2}]}
                """;

            string systemPrompt = isGroupBatch ? groupSystemPrompt : privateSystemPrompt;

            var prePrompt = new PreCortexPrompt(
                SystemInstruction: systemPrompt,
                UserPayload: dialogSb.ToString(),
                JsonSchemaName: "companion_memory_batch",
                JsonSchemaDefinition: "{\"type\":\"object\",\"properties\":{\"facts\":{\"type\":\"array\"},\"episodes\":{\"type\":\"array\"}}}",
                MaxTokens: 512);

            string rawJson = await _modelGateway.InvokePreCortexRawJsonAsync(prePrompt, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                return 0;
            }

            string cleanJson = StripMarkdownJsonFence(rawJson);
            using JsonDocument doc = JsonDocument.Parse(cleanJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            uint anchorNodeId = batch[^1].CommittedNodeId;
            float[] anchorStateVec = batch[^1].StateVec6;
            var existingFacts = _dagStore.GetVisible<LifecycleFactRow>(anchorNodeId, runtime.CharacterId);
            var existingEsks = _dagStore.GetVisible<SensoryEskRow>(anchorNodeId, runtime.CharacterId);

            var existingFactKeys = existingFacts.Select(f => f.LogicalKey).ToHashSet(StringComparer.Ordinal);
            var existingEskKeys = existingEsks.Select(e => e.LogicalKey).ToHashSet(StringComparer.Ordinal);
            var existingFactVecs = existingFacts
                .Where(f => !f.StaticSemVec256.IsDefaultOrEmpty && f.StaticSemVec256.Length == StaticTextEmbedder.EmbeddingDim)
                .Select(f => f.StaticSemVec256)
                .ToList();
            var existingEskVecs = existingEsks
                .Where(e => !e.StaticSemVec256.IsDefaultOrEmpty && e.StaticSemVec256.Length == StaticTextEmbedder.EmbeddingDim)
                .Select(e => e.StaticSemVec256)
                .ToList();

            int appended = 0;

            if (doc.RootElement.TryGetProperty("facts", out JsonElement factsEl) && factsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in factsEl.EnumerateArray().Take(4))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string factText = item.TryGetProperty("fact", out var fp) && fp.ValueKind == JsonValueKind.String
                        ? (fp.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    if (factText.Length < 4) continue;

                    var entities = ImmutableArray.CreateBuilder<string>();
                    if (item.TryGetProperty("entities", out var entEl) && entEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement e in entEl.EnumerateArray())
                        {
                            if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                            {
                                entities.Add(e.GetString()!.Trim());
                            }
                        }
                    }
                    ImmutableArray<string> entityArr = entities.ToImmutable();
                    bool markedEphemeral = item.TryGetProperty("ephemeral", out var epEl) && epEl.ValueKind == JsonValueKind.True;

                    if (isGroupBatch)
                    {
                        if (!ValidateExtractedGroupFact(factText, entityArr, markedEphemeral, out bool routeToShortEpisode))
                        {
                            continue;
                        }

                        if (routeToShortEpisode)
                        {
                            string epKey = $"esk:h:{Blake3Hasher.HashHex16($"{runtime.CharacterId}:ephemeral:{factText}")}";
                            if (existingEskKeys.Contains(epKey)) continue;
                            Half[] epSem = new Half[StaticTextEmbedder.EmbeddingDim];
                            _embedder.Embed256(factText, epSem);
                            float epDedup = Math.Clamp(_runtimeConfig?.Current.Memory.DedupSimilarityThreshold ?? 0.88f, 0.70f, 0.99f);
                            if (IsNearDuplicateEmbedding(epSem, existingEskVecs, epDedup)) continue;

                            var shortEsk = new SensoryEskRow(
                                RowId: 0,
                                LogicalKey: epKey,
                                BornNodeId: anchorNodeId,
                                RetiredAtNodeId: null,
                                ProvenanceNodeIds: [anchorNodeId],
                                OwnerPov: runtime.CharacterId,
                                AudienceScope: ["user", runtime.CharacterId],
                                SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.75f),
                                TactileCues: ImmutableArray<string>.Empty,
                                OlfactoryCues: ImmutableArray<string>.Empty,
                                ThermalCues: ImmutableArray<string>.Empty,
                                AuditorySilenceCues: ImmutableArray<string>.Empty,
                                MicroSceneEvidence: factText.Length <= 60 ? factText : factText[..60],
                                VerbatimQuote: null,
                                LinkedTotemIds: ImmutableArray<string>.Empty,
                                EncStateVec: [.. anchorStateVec],
                                StaticSemVec256: [.. epSem],
                                ArousalNorm: 0.20f,
                                Valence: 0.05f,
                                UnresolvedConflict: 0.0f,
                                BaseHalfLifeSeconds: 3f * 86400f,
                                StcRescueBoost: 0f,
                                DecayTier: MemoryDecayTier.Episodic);

                            await _dagStore.AppendAsync(shortEsk, ct).ConfigureAwait(false);
                            existingEskKeys.Add(epKey);
                            existingEskVecs.Add([.. epSem]);
                            appended++;
                            continue;
                        }
                    }

                    string normKey = $"fact:h:{Blake3Hasher.HashHex16($"{runtime.CharacterId}:{factText}")}";
                    if (existingFactKeys.Contains(normKey)) continue;

                    Half[] semArr = new Half[StaticTextEmbedder.EmbeddingDim];
                    _embedder.Embed256(factText, semArr);
                    float dedupThreshold = Math.Clamp(_runtimeConfig?.Current.Memory.DedupSimilarityThreshold ?? 0.88f, 0.70f, 0.99f);
                    if (IsNearDuplicateEmbedding(semArr, existingFactVecs, dedupThreshold)) continue;

                    float conf = item.TryGetProperty("confidence", out var cp) && cp.TryGetSingle(out float cv)
                        ? Math.Clamp(cv, 0.3f, 1.0f)
                        : 0.85f;

                    var factRow = new LifecycleFactRow(
                        RowId: 0,
                        LogicalKey: normKey,
                        BornNodeId: anchorNodeId,
                        RetiredAtNodeId: null,
                        ProvenanceNodeIds: [anchorNodeId],
                        OwnerPov: runtime.CharacterId,
                        AudienceScope: ["user", runtime.CharacterId],
                        SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, conf),
                        FactText: factText,
                        Entities: entityArr,
                        SupersedesKey: null,
                        ContradictsKeys: ImmutableArray<string>.Empty,
                        StateView: LifecycleStateView.Current,
                        SupportCount: 1,
                        Confidence: conf,
                        StaticSemVec256: [.. semArr]);

                    await _dagStore.AppendAsync(factRow, ct).ConfigureAwait(false);
                    existingFactKeys.Add(normKey);
                    existingFactVecs.Add([.. semArr]);
                    appended++;
                }
            }

            if (doc.RootElement.TryGetProperty("episodes", out JsonElement epsEl) && epsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in epsEl.EnumerateArray().Take(3))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string summary = item.TryGetProperty("summary", out var sp) && sp.ValueKind == JsonValueKind.String
                        ? (sp.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    if (summary.Length < 4) continue;

                    string normKey = $"esk:h:{Blake3Hasher.HashHex16($"{runtime.CharacterId}:{summary}")}";
                    if (existingEskKeys.Contains(normKey)) continue;

                    Half[] semArr = new Half[StaticTextEmbedder.EmbeddingDim];
                    _embedder.Embed256(summary, semArr);
                    float dedupThreshold = Math.Clamp(_runtimeConfig?.Current.Memory.DedupSimilarityThreshold ?? 0.88f, 0.70f, 0.99f);
                    if (IsNearDuplicateEmbedding(semArr, existingEskVecs, dedupThreshold)) continue;

                    string? quote = item.TryGetProperty("quote", out var qp) && qp.ValueKind == JsonValueKind.String
                        ? qp.GetString()?.Trim()
                        : null;
                    if (string.IsNullOrWhiteSpace(quote)) quote = null;
                    float arousal = item.TryGetProperty("arousal", out var ap) && ap.TryGetSingle(out float av)
                        ? Math.Clamp(av, 0.0f, 1.0f)
                        : 0.3f;
                    float valence = item.TryGetProperty("valence", out var vp) && vp.TryGetSingle(out float vv)
                        ? Math.Clamp(vv, -1.0f, 1.0f)
                        : 0.2f;

                    var eskRow = new SensoryEskRow(
                        RowId: 0,
                        LogicalKey: normKey,
                        BornNodeId: anchorNodeId,
                        RetiredAtNodeId: null,
                        ProvenanceNodeIds: [anchorNodeId],
                        OwnerPov: runtime.CharacterId,
                        AudienceScope: ["user", runtime.CharacterId],
                        SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, null, 0.9f),
                        TactileCues: ImmutableArray<string>.Empty,
                        OlfactoryCues: ImmutableArray<string>.Empty,
                        ThermalCues: ImmutableArray<string>.Empty,
                        AuditorySilenceCues: ImmutableArray<string>.Empty,
                        MicroSceneEvidence: summary,
                        VerbatimQuote: quote,
                        LinkedTotemIds: ImmutableArray<string>.Empty,
                        EncStateVec: [.. anchorStateVec],
                        StaticSemVec256: [.. semArr],
                        ArousalNorm: arousal,
                        Valence: valence,
                        UnresolvedConflict: 0.1f,
                        BaseHalfLifeSeconds: 21f * 86400f,
                        StcRescueBoost: 0f,
                        DecayTier: MemoryDecayTier.Episodic);

                    await _dagStore.AppendAsync(eskRow, ct).ConfigureAwait(false);
                    existingEskKeys.Add(normKey);
                    existingEskVecs.Add([.. semArr]);
                    appended++;
                }
            }

            return appended;
        }
        finally
        {
            runtime.MemoryExtractGate.Release();
        }
    }

    private static string StripMarkdownJsonFence(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNl = s.IndexOf('\n');
            if (firstNl > 0) s = s[(firstNl + 1)..];
            int endFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) s = s[..endFence];
        }
        return s.Trim();
    }

    private static bool IsNearDuplicateEmbedding(Half[] candidate, List<ImmutableArray<Half>> existingList, float threshold)
    {
        if (existingList.Count == 0) return false;
        float[] candF = new float[candidate.Length];
        float candNorm = 0f;
        for (int i = 0; i < candidate.Length; i++)
        {
            float v = (float)candidate[i];
            candF[i] = v;
            candNorm += v * v;
        }
        candNorm = MathF.Sqrt(candNorm);
        if (candNorm < 1e-6f) return false;

        foreach (ImmutableArray<Half> ex in existingList)
        {
            if (ex.Length != candidate.Length) continue;
            float dot = 0f, exNorm = 0f;
            for (int i = 0; i < candidate.Length; i++)
            {
                float ev = (float)ex[i];
                dot += candF[i] * ev;
                exNorm += ev * ev;
            }
            exNorm = MathF.Sqrt(exNorm);
            if (exNorm > 1e-6f && (dot / (candNorm * exNorm)) >= threshold)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<(bool Captured, string? Message)> TryCaptureSwipeDpoAsync(
        SessionRuntime runtime,
        uint committedOrParentNodeId,
        EphemeralSwipeDraft chosen,
        EphemeralSwipeDraft? rejected,
        TurnSwipeRequest request,
        CancellationToken ct)
    {
        if (rejected is null || request.RejectionSource is null)
        {
            return (false, null);
        }

        DraftMetadata? chosenMeta = runtime.DraftDetails.GetValueOrDefault(chosen.DraftId);
        DraftMetadata? rejectedMeta = runtime.DraftDetails.GetValueOrDefault(rejected.DraftId);
        string chosenHash = chosenMeta?.FullStageHash ?? runtime.LastFullStageHash ?? string.Empty;
        string rejectedHash = rejectedMeta?.FullStageHash ?? chosenHash;

        DpoCaptureResult res = await _dpoCollector.TryCaptureAsync(new DpoCandidateInput(
            CharacterId: runtime.CharacterId,
            ParentNodeId: chosen.ParentNodeId,
            CommittedNodeId: committedOrParentNodeId,
            ChosenStageHash: chosenHash,
            RejectedStageHash: rejectedHash,
            ChosenText: chosen.Text,
            RejectedText: rejected.Text,
            RejectedFinishReason: rejectedMeta?.FinishReason,
            RejectionSource: request.RejectionSource.Value,
            ChosenVoiceScore: request.ChosenVoiceScore ?? 0.85f,
            RejectedVoiceScore: request.RejectedVoiceScore ?? 0.55f,
            StageContextPromptSummary: chosenMeta?.StageContextPromptSummary), ct).ConfigureAwait(false);

        return (res.Accepted, res.RejectionReason);
    }

    private ImmutableDictionary<string, float> ComputeUserTurnFastDelta(
        SessionRuntime runtime,
        uint currentHead,
        string userVisibleQuery,
        ChannelScope scope,
        double now,
        bool isOwner = true)
    {
        if (string.IsNullOrWhiteSpace(userVisibleQuery))
        {
            return ImmutableDictionary<string, float>.Empty;
        }

        string[] dims = ["closeness", "barrier", "warmth", "energy", "lingering", "fluster"];

        if (runtime.Mode == EngineMode.Companion)
        {
            CompanionHomeostasisEngine sessionEngine = _companionDriver.GetOrCreateSessionEngine(runtime.SessionId, runtime.CharacterId);
            var before = sessionEngine.ProjectStateReadOnly(now);
            bool isGroup = scope == ChannelScope.SocialGroup;
            sessionEngine.OnUserMessage(userVisibleQuery, now: now, isGroup: isGroup, isOwner: isOwner);
            var after = sessionEngine.AlignedAnchorState;

            var deltaBuilder = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
            foreach (string dim in dims)
            {
                float diff = (float)(after.Get(dim) - before.Get(dim));
                if (MathF.Abs(diff) > 1e-4f)
                {
                    deltaBuilder[dim] = diff;
                }
            }
            return deltaBuilder.ToImmutable();
        }

        var currentState = _dagStore.ReconstructStateAt(currentHead);
        CompiledCepack pkg = GetOrSeedCharacterPackage(runtime.CharacterId);
        var hits = CompanionEventDetector.DetectEvents(userVisibleQuery, isGroup: false);
        if (hits.Count == 0)
        {
            return ImmutableDictionary<string, float>.Empty;
        }

        var narBuilder = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        foreach (var hit in hits)
        {
            foreach (var (dim, rawDelta) in hit.Spec.Deltas)
            {
                float baseVal = currentState.GetValueOrDefault(dim, 50f);
                float acc = narBuilder.GetValueOrDefault(dim, 0f);
                float floor = pkg.DriverCatalog.Floors.GetValueOrDefault(dim, 0f);
                float clamped = Math.Clamp(baseVal + acc + (float)rawDelta, floor, 100f);
                float net = clamped - baseVal;
                if (MathF.Abs(net) > 1e-4f)
                {
                    narBuilder[dim] = net;
                }
            }
        }
        return narBuilder.ToImmutable();
    }

    private ValueTask NotifyDriverPostCommitAsync(EngineMode mode, uint nodeId, CancellationToken ct) =>
        mode == EngineMode.NarrativeRp
            ? _theatreDriver.OnPostCommitAsync(nodeId, ct)
            : _companionDriver.OnPostCommitAsync(nodeId, ct);

    private ImmutableDictionary<string, float> GetProjectedState(SessionRuntime runtime, uint headNodeId)
    {
        if (runtime.Mode == EngineMode.Companion)
        {
            CompanionHomeostasisEngine eng = _companionDriver.GetOrCreateSessionEngine(runtime.SessionId, runtime.CharacterId);
            if (eng.LastTickTs > 0.0)
            {
                return eng.ProjectStateReadOnly(_clock.CurrentWallUnixSeconds).ToImmutableFloatDictionary();
            }
            return _dagStore.ProjectStateAt(headNodeId, _clock.CurrentWallUnixSeconds);
        }
        return _dagStore.ReconstructStateAt(headNodeId);
    }

    private SessionRuntime RequireSession(Guid sessionId) =>
        _sessions.TryGetValue(sessionId, out SessionRuntime? runtime)
            ? runtime
            : throw new KeyNotFoundException($"Session {sessionId} not found.");

    private CompiledCepack GetOrSeedCharacterPackage(string characterId)
    {
        CompiledCepack? existing = _cepackStore.GetPackage(characterId);
        if (existing is not null)
        {
            _registeredCharacters[characterId] = 1;
            return existing;
        }

        if (string.Equals(characterId, DefaultCharacterId, StringComparison.OrdinalIgnoreCase))
        {
            EnsureDefaultCharacterRegistered();
            return _cepackStore.GetPackage(DefaultCharacterId)!;
        }

        // Seed minimal package if custom ID requested
        var catalog = new CepackDriverCatalog(
            characterId,
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
            ImmutableArray<RoutineAffordanceSpec>.Empty,
            ImmutableArray<StoryletSpec>.Empty,
            ImmutableArray<ArcPhaseDefinition>.Empty);

        var pkg = new CompiledCepack(
            characterId,
            characterId,
            CepackCompiler.FormatVersion,
            Tier0aWorldBytes: "这是一个注重真实感官细节、克制对白与因果一致性的双模认知舞台。严禁脱离场景直接宣布情绪结论，严禁替用户代演或吞下未闭合的心理活动。",
            Tier0bActorBytes: $"你是{characterId}。保持鲜明的个人边界、生活细节与克制而有温度的口吻。",
            Tier2LoreEntries: ImmutableArray<LorebookEntry>.Empty,
            RegexScripts: ImmutableArray<RegexScriptEntry>.Empty,
            DriverCatalog: catalog,
            Assets: ImmutableDictionary<string, byte[]>.Empty,
            LegacyPreservedFiles: ImmutableDictionary<string, byte[]>.Empty,
            Warnings: ImmutableArray<string>.Empty);

        _cepackStore.Register(pkg);
        _registeredCharacters[characterId] = 1;
        return pkg;
    }

    private void EnsureDefaultCharacterRegistered()
    {
        if (_cepackStore.GetPackage(DefaultCharacterId) is not null)
        {
            _registeredCharacters[DefaultCharacterId] = 1;
            return;
        }
        var routines = ImmutableArray.Create(
            new RoutineAffordanceSpec("rt_morning", "any", "morning", "刚给阳台的薄荷浇过水，水壶还温着。"),
            new RoutineAffordanceSpec("rt_afternoon", "any", "afternoon", "下午去旧书店翻了会儿诗集，袖口沾了点纸页味道。"),
            new RoutineAffordanceSpec("rt_evening", "any", "evening", "傍晚沿河岸步道散了会步，风吹得挺舒服。"),
            new RoutineAffordanceSpec("rt_night", "any", "late_night", "屋里只留了一盏台灯，准备早点收尾歇息。"));

        var storylets = ImmutableArray.Create(
            new StoryletSpec(
                "st_rain_umbrella",
                "tactical",
                ImmutableArray<string>.Empty,
                "下雨 打伞 雨伞 旧书店 避雨 淋湿",
                ComplexityScore: 3,
                TensionDelta: 1.2f,
                PressureLevel: 1,
                MoodMotif: "quiet_rain",
                Irreversible: false,
                CooldownTurns: 2,
                ActorWant: "借着雨声慢慢聊完手头那本旧书",
                ActiveFriction: "只带了一把折伞，雨势一时半会停不下来",
                CommitmentAnchor: "保持温和克制的分寸感，不急着打破安静",
                HookType: "门外雨声未停"),
            new StoryletSpec(
                "st_unsent_letter",
                "operational",
                ImmutableArray<string>.Empty,
                "旧信 信封 阁楼 旧书店 未寄出",
                ComplexityScore: 5,
                TensionDelta: 2.0f,
                PressureLevel: 2,
                MoodMotif: "quiet_nostalgia",
                Irreversible: true,
                CooldownTurns: 4,
                ActorWant: "把阁楼里那封没寄出的旧信收进旧书页",
                ActiveFriction: "对方恰好问起那封旧信",
                CommitmentAnchor: "还没想好怎么开口，先不主动提起",
                HookType: "旧信封微微卷起的边角"));

        var catalog = new CepackDriverCatalog(
            DefaultCharacterId,
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
            StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
            routines,
            storylets,
            ImmutableArray<ArcPhaseDefinition>.Empty,
            BuiltInLifeCatalog.CreateDefaultCatalog());

        var pkg = new CompiledCepack(
            DefaultCharacterId,
            "千寻",
            CepackCompiler.FormatVersion,
            Tier0aWorldBytes: "你生活在一座靠河的安静旧城「青石镇」，城里有旧书店、花茶铺、街角市集、河岸步道与植物园温室。你的日常节奏平缓、节制而真实。",
            Tier0bActorBytes: "你是千寻（Chihiro），一位温润克制、细心观察细节的织物与手账爱好者。你说话自然简短，不用客服腔，不堆叠辞藻，也不强行讨好；熟悉的人会让你慢慢放松，群聊里懂得看气氛，不打断别人的对话。",
            Tier2LoreEntries:
            [
                new LorebookEntry("lore_old_bookstore", ["旧书店", "书架", "铜铃"], "青石街拐角的旧书店推门会响一声清脆的铜铃，最里侧书架常能淘到绝版诗集。", false, false, 10)
            ],
            RegexScripts: ImmutableArray<RegexScriptEntry>.Empty,
            DriverCatalog: catalog,
            Assets: ImmutableDictionary<string, byte[]>.Empty,
            LegacyPreservedFiles: ImmutableDictionary<string, byte[]>.Empty,
            Warnings: ImmutableArray<string>.Empty);

        _cepackStore.Register(pkg);
        _registeredCharacters[DefaultCharacterId] = 1;
    }

    private static string ComputeTier0Hash(StagePayload p) =>
        Blake3Hasher.HashHex($"{p.Tier0aWorldBytes}\0{p.Tier0bActorBytes ?? string.Empty}");

    private static string ComputeTier1Hash(StagePayload p)
    {
        var sb = new StringBuilder(1024);
        sb.Append(p.Tier1aEpochLedgerBytes).Append('\0');
        foreach (CanonicalMessage msg in p.Tier1bHistory)
        {
            sb.Append(msg.Role).Append(':').Append(msg.ActorName ?? string.Empty).Append(':').Append(msg.Content).Append('\0');
        }
        return Blake3Hasher.HashHex(sb.ToString());
    }

    private static float[] BuildStateVec6(IReadOnlyDictionary<string, float> state) =>
    [
        state.GetValueOrDefault("closeness", 68f),
        state.GetValueOrDefault("barrier", 35f),
        state.GetValueOrDefault("warmth", 58f),
        state.GetValueOrDefault("energy", 72f),
        state.GetValueOrDefault("lingering", 15f),
        state.GetValueOrDefault("fluster", 10f)
    ];

    private TurnSignals BuildTurnSignals(
        SessionRuntime runtime,
        ChannelScope scope,
        string queryText,
        double wallTs,
        ImmutableDictionary<string, float> state6D,
        TurnSignalInputs? inputs)
    {
        bool isGroup = scope == ChannelScope.SocialGroup;
        bool isOwner = inputs?.IsOwner ?? true;
        bool mentionsBot = !isGroup || (inputs?.ExplicitMentionsBot ?? DetectsBotMention(queryText, runtime, inputs?.BotAliases));
        bool mentionsOther = isGroup && !mentionsBot && (inputs?.ExplicitMentionsOther ?? DetectsOtherMention(queryText, runtime, inputs?.BotAliases));
        bool isMediaOnly = (inputs?.IsMediaOnly ?? false) || IsMediaOnlyText(queryText);
        int pendingGroup = Math.Max(0, inputs?.PendingGroupMessages ?? 0);

        return new TurnSignals(
            IsOwner: isOwner,
            MentionsBot: mentionsBot,
            MentionsOther: mentionsOther,
            IsMediaOnly: isMediaOnly,
            PendingGroupMessages: pendingGroup,
            RecentSelfMessageRatio: runtime.RecentSelfMessageRatio,
            HasSevereDeviation: false,
            LastBotSendTs: runtime.LastBotSendWallTs,
            LastUserMsgTs: wallTs,
            CurrentState6D: state6D,
            ActiveCircadianFlags: ImmutableArray<string>.Empty,
            AirGatePreApproved: inputs?.AirGatePreApproved ?? false);
    }

    private bool DetectsBotMention(string text, SessionRuntime runtime, IReadOnlyList<string>? extraAliases)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string alias in EnumerateBotAliases(runtime, extraAliases))
        {
            if (text.Contains(alias, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private bool DetectsOtherMention(string text, SessionRuntime runtime, IReadOnlyList<string>? extraAliases)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var aliasSet = new HashSet<string>(EnumerateBotAliases(runtime, extraAliases), StringComparer.OrdinalIgnoreCase);
        foreach (Match m in MentionTokenRegex().Matches(text))
        {
            string target = m.Groups["target"].Value;
            if (!string.IsNullOrWhiteSpace(target) && !aliasSet.Contains(target))
            {
                return true;
            }
        }
        return false;
    }

    private IEnumerable<string> EnumerateBotAliases(SessionRuntime runtime, IReadOnlyList<string>? extraAliases)
    {
        if (!string.IsNullOrWhiteSpace(runtime.CharacterId)) yield return runtime.CharacterId;
        if (!string.IsNullOrWhiteSpace(runtime.CharacterName))
        {
            yield return runtime.CharacterName;
            int parenIdx = runtime.CharacterName.IndexOfAny(['(', '（', ' ']);
            if (parenIdx > 0)
            {
                yield return runtime.CharacterName[..parenIdx].Trim();
            }
        }
        if (_options is not null)
        {
            if (!string.IsNullOrWhiteSpace(_options.BotQqId)) yield return _options.BotQqId;
            foreach (string a in _options.BotAliases)
            {
                if (!string.IsNullOrWhiteSpace(a)) yield return a.Trim();
            }
        }
        if (extraAliases is not null)
        {
            foreach (string a in extraAliases)
            {
                if (!string.IsNullOrWhiteSpace(a)) yield return a.Trim();
            }
        }
        foreach (string a in DefaultBotAliases)
        {
            yield return a;
        }
    }

    private static string? BuildCompanionIdentityAnchor(string userMessageText, ChannelScope scope, bool isOwner)
    {
        string? speakerTag = TryExtractLeadingSpeakerTag(userMessageText);
        if (isOwner)
        {
            string ownerLabel = string.IsNullOrWhiteSpace(speakerTag)
                ? "阁下"
                : speakerTag.Replace("（主人）", string.Empty, StringComparison.Ordinal).Replace("(主人)", string.Empty, StringComparison.Ordinal).Trim();
            return $"[对话者身份] 当前正在对你说话的是你最亲近的主人（{ownerLabel}），不是其他群友；熟稔自然回应，切勿叫错名字或把群里别人的称呼安在他头上。";
        }

        if (scope == ChannelScope.SocialGroup && !string.IsNullOrWhiteSpace(speakerTag))
        {
            return $"[对话者身份] 当前正在对你说话的是普通群友「{speakerTag}」（不是主人）；礼貌简短回应，切勿将其认作主人或其他群友。";
        }

        return null;
    }

    private static string? TryExtractLeadingSpeakerTag(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.TrimStart();
        if (!t.StartsWith('[')) return null;
        int close = t.IndexOf(']');
        if (close <= 1 || close > 40) return null;
        string tag = t[1..close].Trim();
        if (tag.StartsWith("引用", StringComparison.Ordinal) ||
            tag.StartsWith("图片", StringComparison.Ordinal) ||
            tag.StartsWith("表情", StringComparison.Ordinal) ||
            tag.StartsWith("语音", StringComparison.Ordinal) ||
            tag.StartsWith("视频", StringComparison.Ordinal) ||
            tag.StartsWith("文件", StringComparison.Ordinal))
        {
            return null;
        }
        return tag;
    }

    private static bool IsMediaOnlyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }
        string stripped = Regex.Replace(text, @"\[(图片|表情|动画表情|语音|视频|文件|转发消息)[^\]]*\]", string.Empty).Trim();
        return stripped.Length == 0;
    }

    private static string StripParentheticalStageBrackets(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        string cleaned = OutboundStageBracketRegex().Replace(text, string.Empty);
        cleaned = Regex.Replace(cleaned, @"[ \t]{2,}", " ");
        cleaned = Regex.Replace(cleaned, @"\r?\n{3,}", "\n\n").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? text.Trim() : cleaned;
    }

    private sealed record TurnSignalInputs(
        bool IsOwner,
        IReadOnlyList<string>? BotAliases,
        int PendingGroupMessages,
        bool IsMediaOnly,
        bool? ExplicitMentionsBot = null,
        bool? ExplicitMentionsOther = null,
        string[]? ImageUrls = null,
        string? ReplyTargetHint = null,
        bool AirGatePreApproved = false);

    /// <summary>
    /// Strips [Bot]-tagged group lines and removes trailing parenthetical status/joke suffixes from speaker display names
    /// (e.g. "[示例用户（测试状态备注）] 今天吃什么" -> "[示例用户] 今天吃什么") before memory extraction.
    /// </summary>
    public static string SanitizeGroupMemoryUserTurn(string? rawUserText)
    {
        if (string.IsNullOrWhiteSpace(rawUserText))
        {
            return string.Empty;
        }

        string[] lines = rawUserText.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            // Drop any line spoken by a tagged Bot (e.g. "[XX [Bot]] ..." or "[Bot] ...")
            if (line.StartsWith("[Bot]", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(line, @"^\[[^\]\r\n]*\[Bot\]", RegexOptions.IgnoreCase))
            {
                continue;
            }

            Match m = LeadingSpeakerBracketRegex().Match(line);
            if (m.Success)
            {
                string tag = m.Groups["tag"].Value.Trim();
                string rest = m.Groups["rest"].Value;
                if (tag.Contains("[Bot]", StringComparison.OrdinalIgnoreCase) ||
                    tag.EndsWith("Bot", StringComparison.OrdinalIgnoreCase) && tag.Contains(" [", StringComparison.Ordinal))
                {
                    continue;
                }

                string cleanedTag = TrailingNicknameParensRegex().Replace(tag, string.Empty).Trim();
                if (cleanedTag.Length == 0)
                {
                    cleanedTag = tag;
                }
                kept.Add($"[{cleanedTag}]{rest}");
            }
            else
            {
                kept.Add(line);
            }
        }

        return string.Join("\n", kept).Trim();
    }

    /// <summary>
    /// Deterministic guard for SocialGroup fact extraction: rejects anonymous/subjectless statements and Bot noise,
    /// and routes ephemeral one-off chatter to short-half-life Episodic rows instead of permanent LifecycleFactRows.
    /// </summary>
    public static bool ValidateExtractedGroupFact(
        string factText,
        ImmutableArray<string> entities,
        bool markedEphemeral,
        out bool routeToShortEpisode)
    {
        routeToShortEpisode = false;
        string trimmed = (factText ?? string.Empty).Trim();
        if (trimmed.Length < 4)
        {
            return false;
        }

        foreach (string noise in BotNoiseFactMarkers)
        {
            if (trimmed.Contains(noise, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (string anonPrefix in AnonymousGroupSubjectPrefixes)
        {
            if (trimmed.StartsWith(anonPrefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        bool hasConcreteEntity = false;
        if (!entities.IsDefaultOrEmpty)
        {
            foreach (string ent in entities)
            {
                string e = ent.Trim();
                if (e.Length == 0) continue;
                if (e is "对方" or "群友" or "群友们" or "有人" or "某人" or "大家" or "用户" or "千寻" or "Bot")
                {
                    continue;
                }
                hasConcreteEntity = true;
                break;
            }
        }

        if (!hasConcreteEntity)
        {
            return false;
        }

        if (markedEphemeral)
        {
            routeToShortEpisode = true;
            return trimmed.Length >= 6;
        }

        foreach (string marker in EphemeralGroupChatterMarkers)
        {
            if (trimmed.Contains(marker, StringComparison.Ordinal))
            {
                routeToShortEpisode = true;
                return trimmed.Length >= 6;
            }
        }

        return true;
    }

    private sealed record PendingCompanionMemoryTurn(
        uint CommittedNodeId,
        string UserText,
        string AssistantText,
        float[] StateVec6,
        ChannelScope Scope = ChannelScope.Private);

    private sealed record DraftMetadata(
        IReadOnlyList<string> PrivateThoughts,
        bool HadUnclosedTrailingThought,
        string FullStageHash,
        string FinishReason,
        string? StageContextPromptSummary);

    private sealed class BranchEpochState
    {
        public string Tier1aEpochLedger { get; set; } = string.Empty;
        public int EvictedMessagesCount { get; set; }
        public uint LastEvictedNodeId { get; set; }
        public uint[] LastWindowNodeIds { get; set; } = [];
        public int LastAppliedHistoryWindow { get; set; }
        public int LastAppliedMaxEpochs { get; set; }
    }

    private sealed class SessionRuntime(
        Guid sessionId,
        string characterId,
        string characterName,
        EngineMode mode,
        ImmutableArray<string> presentCast,
        bool isNoLoraEnsemble,
        string? activeLoraAdapterId)
    {
        public Guid SessionId { get; } = sessionId;
        public string CharacterId { get; } = characterId;
        public string CharacterName { get; } = characterName;
        public EngineMode Mode { get; } = mode;
        public ImmutableArray<string> PresentCast { get; } = presentCast;
        public bool IsNoLoraEnsemble { get; } = isNoLoraEnsemble;
        public string? ActiveLoraAdapterId { get; } = activeLoraAdapterId;
        public string Tier1aEpochLedger { get; set; } = string.Empty;
        public Dictionary<string, BranchEpochState> BranchEpochs { get; } = new(StringComparer.Ordinal);
        public int ConsecutiveLowMoodTurns { get; set; }
        public ImmutableArray<string> PreviousWorkingEchoKeys { get; set; } = ImmutableArray<string>.Empty;
        public HashSet<string> RecentlyInjectedNegativeKeys { get; } = new(StringComparer.Ordinal);
        public Dictionary<uint, string> ActiveDraftByParent { get; } = [];
        public Dictionary<string, DraftMetadata> DraftDetails { get; } = new(StringComparer.Ordinal);
        public KvTelemetrySnapshot? LastKvTelemetry { get; set; }
        public TurnCommitWatermark? LastWatermark { get; set; }
        public StagePayload? LastStagePayload { get; set; }
        public string? LastFullStageHash { get; set; }
        public double LastBotSendWallTs { get; set; }
        private readonly Queue<bool> _recentTurnSpeakers = new(12);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public object PendingMemorySync { get; } = new();
        public List<PendingCompanionMemoryTurn> PendingCompanionMemoryTurns { get; } = [];
        public SemaphoreSlim MemoryExtractGate { get; } = new(1, 1);

        public double RecentSelfMessageRatio
        {
            get
            {
                if (_recentTurnSpeakers.Count == 0)
                {
                    return 0.0;
                }
                int botTurns = 0;
                foreach (bool isBot in _recentTurnSpeakers)
                {
                    if (isBot) botTurns++;
                }
                return botTurns / (double)_recentTurnSpeakers.Count;
            }
        }

        public void RecordTurnSpeaker(bool isBot)
        {
            if (_recentTurnSpeakers.Count >= 10)
            {
                _recentTurnSpeakers.Dequeue();
            }
            _recentTurnSpeakers.Enqueue(isBot);
        }

        public BranchEpochState GetOrCreateBranchEpoch(string branchName)
        {
            if (!BranchEpochs.TryGetValue(branchName, out BranchEpochState? epoch))
            {
                epoch = new BranchEpochState();
                BranchEpochs[branchName] = epoch;
            }
            return epoch;
        }
    }
}
