using System.Collections.Concurrent;
using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Companion;

/// <summary>
/// Companion mode driver (Wall Clock + Borbély physiology + 300s semigroup + 0-LLM routine affordances +
/// 7-gate replannable proactive queue + p5 group air-reading gate).
/// References ONLY Kernel.Abstractions.
/// </summary>
public sealed class CompanionDriver : IModeDriver
{
    private const int MaxPendingRenderCache = 64;

    private readonly CompanionHomeostasisEngine _engine;
    private readonly CompanionContextRenderer _renderer;
    private readonly GroupAirReadingGate _airGate;
    private readonly CompanionLedgerService _ledgerService;
    private readonly CompanionProactiveScheduler _proactiveScheduler;
    private readonly ITimelineReadStore _timelineStore;
    private readonly ICepackAssetStore _assetStore;
    private readonly CompanionLifeEngine? _lifeEngine;
    private readonly ICompanionLifeStateStore? _lifeStateStore;
    private readonly ConcurrentDictionary<uint, CompanionRenderResult> _pendingRenderConsumption = new();
    private readonly ConcurrentDictionary<uint, byte> _preAppliedUserNodes = new();
    private readonly ConcurrentDictionary<Guid, CompanionHomeostasisEngine> _sessionEngines = new();
    private (BodyPhysiologySnapshot Snapshot, double WallTs)? _latestGlobalBodySnapshot;
    private (LifestyleSnapshot Snapshot, double WallTs)? _latestGlobalLifestyleSnapshot;

    public void MarkUserTurnPreApplied(uint nodeId)
    {
        if (_preAppliedUserNodes.Count > 256)
        {
            _preAppliedUserNodes.Clear();
        }
        _preAppliedUserNodes[nodeId] = 1;
    }

    public void BroadcastBodySnapshot(BodyPhysiologySnapshot snapshot, double wallTs)
    {
        if (snapshot is null || !snapshot.Ok)
        {
            return;
        }

        _latestGlobalBodySnapshot = (snapshot, wallTs);
        _engine.UpdateBodySnapshot(snapshot, wallTs);
        foreach (CompanionHomeostasisEngine eng in _sessionEngines.Values)
        {
            eng.UpdateBodySnapshot(snapshot, wallTs);
        }
    }

    public void BroadcastLifestyleSnapshot(LifestyleSnapshot snapshot, double wallTs)
    {
        if (snapshot is null)
        {
            return;
        }

        _latestGlobalLifestyleSnapshot = (snapshot, wallTs);
        _engine.UpdateLifestyleSnapshot(snapshot, wallTs);
        foreach (CompanionHomeostasisEngine eng in _sessionEngines.Values)
        {
            eng.UpdateLifestyleSnapshot(snapshot, wallTs);
        }
    }

    public void ApplyHomeostasisSettings(Action<CompanionHomeostasisEngine> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_engine);
        foreach (CompanionHomeostasisEngine eng in _sessionEngines.Values)
        {
            configure(eng);
        }
    }

    public void ReloadCatalogProfileForAll(string characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId)) return;
        if (string.Equals(_engine.CharacterId, characterId, StringComparison.Ordinal))
        {
            _engine.ReloadCatalogProfile(characterId);
        }
        foreach (CompanionHomeostasisEngine eng in _sessionEngines.Values)
        {
            if (string.Equals(eng.CharacterId, characterId, StringComparison.Ordinal))
            {
                eng.ReloadCatalogProfile(characterId);
            }
        }
    }

    public CompanionHomeostasisEngine GetOrCreateSessionEngine(Guid sessionId, string? characterId = null)
    {
        if (sessionId == Guid.Empty)
        {
            if (!string.IsNullOrWhiteSpace(characterId) && !string.Equals(_engine.CharacterId, characterId, StringComparison.Ordinal))
            {
                _engine.ReloadCatalogProfile(characterId);
            }
            return _engine;
        }

        CompanionHomeostasisEngine eng = _sessionEngines.GetOrAdd(
            sessionId,
            _ =>
            {
                CompanionHomeostasisEngine created = _engine.CreateIsolatedSessionEngine(characterId);
                if (_latestGlobalBodySnapshot is { } body)
                {
                    created.UpdateBodySnapshot(body.Snapshot, body.WallTs);
                }
                if (_latestGlobalLifestyleSnapshot is { } life)
                {
                    created.UpdateLifestyleSnapshot(life.Snapshot, life.WallTs);
                }
                var savedPhys = _lifeStateStore?.GetPhysiologyState(created.CharacterId);
                if (savedPhys is not null)
                {
                    created.RestorePhysiologyState(savedPhys);
                }
                return created;
            });
        if (!string.IsNullOrWhiteSpace(characterId) && !string.Equals(eng.CharacterId, characterId, StringComparison.Ordinal))
        {
            eng.ReloadCatalogProfile(characterId);
        }
        return eng;
    }

    public CompanionDriver(
        CompanionHomeostasisEngine engine,
        CompanionContextRenderer renderer,
        GroupAirReadingGate airGate,
        CompanionLedgerService ledgerService,
        CompanionProactiveScheduler proactiveScheduler,
        ITimelineReadStore timelineStore,
        ICepackAssetStore assetStore,
        CompanionLifeEngine? lifeEngine = null,
        ICompanionLifeStateStore? lifeStateStore = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _airGate = airGate ?? throw new ArgumentNullException(nameof(airGate));
        _ledgerService = ledgerService ?? throw new ArgumentNullException(nameof(ledgerService));
        _proactiveScheduler = proactiveScheduler ?? throw new ArgumentNullException(nameof(proactiveScheduler));
        _timelineStore = timelineStore ?? throw new ArgumentNullException(nameof(timelineStore));
        _assetStore = assetStore ?? throw new ArgumentNullException(nameof(assetStore));
        _lifeEngine = lifeEngine;
        _lifeStateStore = lifeStateStore;

        // Hydrate persisted autonomous physiology state on startup if available
        if (_lifeStateStore is not null && !string.IsNullOrWhiteSpace(_engine.CharacterId))
        {
            var savedPhys = _lifeStateStore.GetPhysiologyState(_engine.CharacterId);
            if (savedPhys is not null)
            {
                _engine.RestorePhysiologyState(savedPhys);
            }
        }
    }

    public CompanionHomeostasisEngine HomeostasisEngine => _engine;
    public CompanionContextRenderer Renderer => _renderer;
    public GroupAirReadingGate AirReadingGate => _airGate;
    public CompanionLedgerService LedgerService => _ledgerService;
    public CompanionProactiveScheduler ProactiveScheduler => _proactiveScheduler;
    public CompanionLifeEngine? LifeEngine => _lifeEngine;

    public void HydratePhysiologyForCharacter(string characterId)
    {
        if (_lifeStateStore is null || string.IsNullOrWhiteSpace(characterId)) return;
        var saved = _lifeStateStore.GetPhysiologyState(characterId);
        if (saved is null) return;
        _engine.RestorePhysiologyState(saved);
        foreach (CompanionHomeostasisEngine eng in _sessionEngines.Values)
        {
            if (string.Equals(eng.CharacterId, characterId, StringComparison.Ordinal))
            {
                eng.RestorePhysiologyState(saved);
            }
        }
    }

    public async ValueTask PersistPhysiologyAsync(CompanionHomeostasisEngine eng, double wallTs, CancellationToken ct = default)
    {
        if (_lifeStateStore is null) return;
        var snap = eng.ExportPhysiologyState(wallTs);
        await _lifeStateStore.SavePhysiologyStateAsync(snap, ct).ConfigureAwait(false);
    }

    public StageDirective HotPathDirect(in TurnContext ctx, in TurnSignals signals)
    {
        string charId = ResolveCharacterId(in ctx);
        bool isGroup = ctx.ChannelScope == ChannelScope.SocialGroup;

        if (isGroup && !signals.AirGatePreApproved)
        {
            var airDecision = _airGate.Evaluate(in signals, ctx.WallTs);
            if (!airDecision.ShouldSpeak)
            {
                return new StageDirective(
                    EphemeralP0Cue: string.Empty,
                    SelectedActors: ImmutableArray<string>.Empty,
                    AllowActiveSilence: true);
            }
        }

        // Project read-only view without mutating committed anchor state on hot path.
        Guid sessionId = ctx.HeadNodeId != 0 ? (_timelineStore.GetNode(ctx.HeadNodeId)?.SessionId ?? Guid.Empty) : Guid.Empty;
        CompanionHomeostasisEngine targetEngine = GetOrCreateSessionEngine(sessionId, charId);
        var projectionEngine = BuildReadOnlyProjectionEngine(targetEngine, in ctx, in signals, charId);

        if (_lifeEngine is { Enabled: true })
        {
            var lifeEval = _lifeEngine.EvaluateAt(charId, ctx.WallTs, persistIfChanged: true);
            projectionEngine.SetBuiltInLifeFlags(lifeEval.IsSleeping, lifeEval.IsQuiet);
            if (lifeEval.MealTriggered)
            {
                targetEngine.RecordMealOrSnack(ctx.WallTs);
                projectionEngine.RecordMealOrSnack(ctx.WallTs);
            }
            if (lifeEval.TeaCaffeineMg > 0.0)
            {
                targetEngine.RecordCaffeineIntake(lifeEval.TeaCaffeineMg, ctx.WallTs);
                projectionEngine.RecordCaffeineIntake(lifeEval.TeaCaffeineMg, ctx.WallTs);
            }
        }

        var renderResult = _renderer.RenderContextWithMeta(
            projectionEngine,
            ctx.ChannelScope,
            ctx.HeadNodeId,
            charId,
            now: ctx.WallTs,
            maxChars: CompanionContextRenderer.DefaultMaxChars,
            enableAbsencePrompt: targetEngine.EnableAbsencePrompt,
            userInputText: ctx.UserInputText,
            groupCooldownKey: sessionId != Guid.Empty ? sessionId.ToString("N") : "group_default",
            recordLifeGroupEmission: true);

        // Enforce daily low_glucose cap when emitted
        targetEngine.RecordLowGlucoseEmissionIfTriggered(ctx.WallTs);

        if (!renderResult.UsedPromiseLogicalKeys.IsDefaultOrEmpty || !renderResult.UsedNudgeLogicalKeys.IsDefaultOrEmpty)
        {
            if (_pendingRenderConsumption.Count >= MaxPendingRenderCache)
            {
                _pendingRenderConsumption.Clear();
            }
            _pendingRenderConsumption[ctx.HeadNodeId] = renderResult;
        }

        var selectedActors = string.IsNullOrWhiteSpace(charId)
            ? ctx.PresentCast
            : [charId];

        bool allowActiveSilence = isGroup || string.IsNullOrWhiteSpace(ctx.UserInputText);

        return new StageDirective(
            EphemeralP0Cue: renderResult.Text,
            SelectedActors: selectedActors,
            AllowActiveSilence: allowActiveSilence);
    }

    public async ValueTask OnPostCommitAsync(uint committedNodeId, CancellationToken ct)
    {
        var node = _timelineStore.GetNode(committedNodeId);
        if (node is null)
        {
            return;
        }

        var envelope = !string.IsNullOrWhiteSpace(node.EnvelopeId)
            ? _timelineStore.GetEnvelope(node.EnvelopeId)
            : null;

        string? nodeCharId = ResolveNodeCharacterId(envelope, _engine.CharacterId);
        CompanionHomeostasisEngine targetEngine = GetOrCreateSessionEngine(node.SessionId, nodeCharId);
        targetEngine.Tick(node.WallTs);

        string sessionKey = node.SessionId.ToString("N");
        bool isBotTurn = envelope is not null
            && (string.Equals(envelope.SpeakerId, targetEngine.CharacterId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(envelope.SpeakerId, _engine.CharacterId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(envelope.SpeakerId, "assistant", StringComparison.OrdinalIgnoreCase)
                || string.Equals(envelope.SpeakerId, "bot", StringComparison.OrdinalIgnoreCase));

        if (isBotTurn)
        {
            targetEngine.OnBotSent(node.WallTs);

            uint lookupHead = node.ParentId ?? committedNodeId;
            if (_pendingRenderConsumption.TryRemove(lookupHead, out var consumed)
                || _pendingRenderConsumption.TryRemove(committedNodeId, out consumed))
            {
                await _ledgerService.MarkInjectedConsumedAsync(
                    committedNodeId,
                    consumed.UsedPromiseLogicalKeys,
                    consumed.UsedNudgeLogicalKeys,
                    now: node.WallTs,
                    ct: ct).ConfigureAwait(false);
            }

            targetEngine.ClearPendingAbsence();
            await _proactiveScheduler.WithdrawPendingAsync(sessionKey, now: node.WallTs, ct: ct).ConfigureAwait(false);
        }
        else
        {
            if (!_preAppliedUserNodes.TryRemove(committedNodeId, out _))
            {
                string userText = ExtractUserTurnText(envelope);
                bool isGroup = IsGroupNode(node, envelope);
                targetEngine.OnUserMessage(userText, now: node.WallTs, isGroup: isGroup, isOwner: true);
                if (!isGroup && _lifeEngine is { Enabled: true } && CompanionLifeEngine.IsGoodnightMessage(userText))
                {
                    await _lifeEngine.OnOwnerGoodnightAsync(targetEngine.CharacterId, node.WallTs, ct).ConfigureAwait(false);
                }
            }
            if (_lifeEngine is { Enabled: true })
            {
                var lifeEval = await _lifeEngine.EvaluateAndPersistAsync(targetEngine.CharacterId, node.WallTs, ct).ConfigureAwait(false);
                targetEngine.SetBuiltInLifeFlags(lifeEval.IsSleeping, lifeEval.IsQuiet);
                if (lifeEval.MealTriggered) targetEngine.RecordMealOrSnack(node.WallTs);
                if (lifeEval.TeaCaffeineMg > 0.0) targetEngine.RecordCaffeineIntake(lifeEval.TeaCaffeineMg, node.WallTs);
            }
            await PersistPhysiologyAsync(targetEngine, node.WallTs, ct).ConfigureAwait(false);
            await _proactiveScheduler.WithdrawPendingAsync(sessionKey, now: node.WallTs, ct: ct).ConfigureAwait(false);
        }
    }

    private CompanionHomeostasisEngine BuildReadOnlyProjectionEngine(
        CompanionHomeostasisEngine sourceEngine,
        in TurnContext ctx,
        in TurnSignals signals,
        string charId)
    {
        var scratch = sourceEngine.CloneForReadOnlyProjection();
        if (!string.IsNullOrWhiteSpace(charId) && !string.Equals(scratch.CharacterId, charId, StringComparison.Ordinal))
        {
            scratch.ReloadCatalogProfile(charId);
        }

        if (sourceEngine.LastTickTs > 0.0)
        {
            if (scratch.LastUserMsgTs <= 0.0 && signals.LastUserMsgTs > 0.0)
            {
                scratch.LastUserMsgTs = signals.LastUserMsgTs;
            }
            if (scratch.LastBotSendTs <= 0.0 && signals.LastBotSendTs > 0.0)
            {
                scratch.LastBotSendTs = signals.LastBotSendTs;
            }
        }
        else
        {
            var state = StateVector6D.FromDictionary(signals.CurrentState6D, scratch.Profile);
            scratch.RestoreAnchor(state, ctx.WallTs, 0.0);
            scratch.LastUserMsgTs = signals.LastUserMsgTs;
            scratch.LastBotSendTs = signals.LastBotSendTs;
        }

        // Propagate active circadian/physiology signal overrides if provided on TurnSignals.
        if (!signals.ActiveCircadianFlags.IsDefaultOrEmpty)
        {
            ApplySignalFlagsToScratch(scratch, signals.ActiveCircadianFlags, ctx.WallTs);
        }

        // Preview user input events read-only on scratch when present (skip if already applied on committed user node).
        if (!string.IsNullOrWhiteSpace(ctx.UserInputText) && !_preAppliedUserNodes.ContainsKey(ctx.HeadNodeId))
        {
            scratch.OnUserMessage(
                ctx.UserInputText,
                now: ctx.WallTs,
                isGroup: ctx.ChannelScope == ChannelScope.SocialGroup,
                isOwner: signals.IsOwner);
        }
        else if (ctx.WallTs > scratch.LastTickTs)
        {
            scratch.Tick(ctx.WallTs);
        }

        return scratch;
    }

    private static void ApplySignalFlagsToScratch(
        CompanionHomeostasisEngine scratch,
        ImmutableArray<string> activeFlags,
        double wallTs)
    {
        bool lowGlucose = activeFlags.Contains("low_glucose", StringComparer.OrdinalIgnoreCase);
        bool sleeping = activeFlags.Contains("body_sleeping", StringComparer.OrdinalIgnoreCase);
        bool drowsy = activeFlags.Contains("drowsy_adenosine", StringComparer.OrdinalIgnoreCase);
        bool caffeineAlert = activeFlags.Contains("caffeine_alert", StringComparer.OrdinalIgnoreCase);
        bool morningGroggy = activeFlags.Contains("morning_groggy", StringComparer.OrdinalIgnoreCase);
        bool highStress = activeFlags.Contains("high_stress", StringComparer.OrdinalIgnoreCase);
        bool mwSleep = activeFlags.Contains("maiweave_sleeping", StringComparer.OrdinalIgnoreCase);
        bool mwQuiet = activeFlags.Contains("maiweave_quiet", StringComparer.OrdinalIgnoreCase);

        if (lowGlucose || sleeping || drowsy || caffeineAlert || morningGroggy || highStress)
        {
            scratch.UpdateBodySnapshot(new BodyPhysiologySnapshot(
                Ok: true,
                Glucose: lowGlucose ? 3.5 : null,
                Stress: highStress ? 75.0 : null,
                Sleeping: sleeping,
                Adenosine: caffeineAlert ? 0.65 : (drowsy ? 0.72 : null),
                RAdenosine: drowsy ? 0.72 : (caffeineAlert ? 0.30 : null),
                Caffeine: caffeineAlert ? 120.0 : null,
                CircShiftHours: morningGroggy ? 1.2 : null,
                CarBoost: morningGroggy ? 0.40 : null),
                now: wallTs);
        }

        if (mwSleep || mwQuiet)
        {
            scratch.UpdateLifestyleSnapshot(new LifestyleSnapshot(
                Sleeping: mwSleep,
                EffectiveSleeping: mwSleep,
                Quiet: mwQuiet),
                now: wallTs);
        }
    }

    private string ResolveCharacterId(in TurnContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.CharacterId))
        {
            return ctx.CharacterId;
        }
        if (!string.IsNullOrWhiteSpace(_engine.CharacterId))
        {
            return _engine.CharacterId;
        }
        if (!ctx.PresentCast.IsDefaultOrEmpty)
        {
            return ctx.PresentCast[0];
        }
        return ctx.ViewerActorId;
    }

    private static string? ResolveNodeCharacterId(TurnEnvelope? envelope, string fallback)
    {
        if (envelope is not null)
        {
            if (!string.IsNullOrWhiteSpace(envelope.SpeakerId) &&
                !string.Equals(envelope.SpeakerId, "user", StringComparison.OrdinalIgnoreCase))
            {
                return envelope.SpeakerId;
            }
            if (!envelope.PresentCast.IsDefaultOrEmpty)
            {
                foreach (string actor in envelope.PresentCast)
                {
                    if (!string.IsNullOrWhiteSpace(actor) &&
                        !string.Equals(actor, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        return actor;
                    }
                }
            }
        }
        return fallback;
    }

    private static string ExtractUserTurnText(TurnEnvelope? envelope)
    {
        if (envelope is null || envelope.Spans.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(
            "\n",
            envelope.Spans
                .Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction or ChannelKind.Whisper)
                .Select(s => s.Text));
    }

    private static bool IsGroupNode(TimelineNode node, TurnEnvelope? envelope)
    {
        if (string.Equals(node.SceneLabel, "group", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.SceneLabel, "social_group", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (envelope is not null && !envelope.PresentCast.IsDefaultOrEmpty && envelope.PresentCast.Length > 2)
        {
            return true;
        }
        return false;
    }
}
