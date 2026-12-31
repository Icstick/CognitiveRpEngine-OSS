using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Drivers;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Drivers.Theatre;

public sealed record TheatreBranchState(
    SceneClockState Clock,
    float CurrentTension,
    float TargetTension,
    int FlatBeats,
    int ChapterPayoffs,
    string ActiveCommitmentAnchor,
    ImmutableDictionary<string, int> BeatViewCounts,
    ImmutableDictionary<string, int> BeatLastSelectedTurn,
    ImmutableArray<string> RecentMotifs,
    ImmutableDictionary<string, int> ConsecutiveTurnsByActor,
    string? LastSelectedBeatId);

internal sealed record PendingTurnDirection(
    uint ParentHeadNodeId,
    string? SelectedBeatId,
    string? SelectedMotif,
    float TensionDelta,
    bool AbstainedToNullBeat,
    bool BeatAborted,
    string CommitmentAnchor,
    string? PrimaryActorId);

/// <summary>
/// Narrative Theatre Mode Driver (&lt;10ms zero-LLM hot path + async post-commit DAG/CoW persistence).
/// References ONLY CognitiveRp.Kernel.Abstractions.
/// </summary>
public sealed class TheatreDriver : IModeDriver
{
    private readonly ITimelineReadStore _timelineStore;
    private readonly ICowRecordStore _cowStore;
    private readonly ICepackAssetStore _assetStore;
    private readonly IClockProvider _clockProvider;
    private readonly IModelGateway? _modelGateway;
    private readonly TheatreDirectorOptions _options;

    private readonly BeatAbortDetector _abortDetector;
    private readonly ForeshadowingLedger _foreshadowing;
    private readonly OffScreenClockEngine _offScreenClockEngine;
    private readonly EpistemicAndSpatialEvaluator _epistemicSpatial;
    private readonly StoryletDirector _storyletDirector;
    private readonly FloorArbitrator _floorArbitrator;
    private readonly BoundedAutonomy _autonomy;
    private readonly StaggeredBurstCoordinator _burstCoordinator;
    private readonly TimeSkipCoordinator _timeSkipCoordinator;

    private readonly ConcurrentDictionary<uint, TheatreBranchState> _branchStates = new();
    private readonly ConcurrentDictionary<uint, PendingTurnDirection> _pendingDirections = new();
    private readonly ConcurrentDictionary<uint, EpistemicSpatialEvaluation> _lastEvaluations = new();

    public TheatreDriver(
        ITimelineReadStore timelineStore,
        ICowRecordStore cowStore,
        ICepackAssetStore assetStore,
        IClockProvider clockProvider,
        IModelGateway? modelGateway = null,
        TheatreDirectorOptions? options = null)
    {
        _timelineStore = timelineStore ?? throw new ArgumentNullException(nameof(timelineStore));
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _assetStore = assetStore ?? throw new ArgumentNullException(nameof(assetStore));
        _clockProvider = clockProvider ?? throw new ArgumentNullException(nameof(clockProvider));
        _modelGateway = modelGateway;
        _options = options ?? new TheatreDirectorOptions();

        _abortDetector = new BeatAbortDetector();
        _foreshadowing = new ForeshadowingLedger(_options.MaxNonUrgentChapterPayoffs);
        _offScreenClockEngine = new OffScreenClockEngine();
        _epistemicSpatial = new EpistemicAndSpatialEvaluator();
        _storyletDirector = new StoryletDirector(_options, _foreshadowing);
        _floorArbitrator = new FloorArbitrator(_options);
        _autonomy = new BoundedAutonomy(_options.Autonomy);
        _burstCoordinator = new StaggeredBurstCoordinator(_options.StaggeredClauseTimeoutMs);
        _timeSkipCoordinator = new TimeSkipCoordinator(_offScreenClockEngine);
    }

    public BoundedAutonomy Autonomy => _autonomy;
    public StaggeredBurstCoordinator StaggeredBurst => _burstCoordinator;
    public ForeshadowingLedger Foreshadowing => _foreshadowing;
    public TimeSkipCoordinator TimeSkip => _timeSkipCoordinator;
    public EpistemicAndSpatialEvaluator EpistemicSpatial => _epistemicSpatial;

    public StageDirective HotPathDirect(in TurnContext ctx, in TurnSignals signals) =>
        HotPathDirect(in ctx, in signals, overrides: null);

    public StageDirective HotPathDirect(in TurnContext ctx, in TurnSignals signals, UserOverrides? overrides)
    {
        (StageDirective directive, PendingTurnDirection pending, EpistemicSpatialEvaluation epistemicSpatial) =
            EvaluateHotPathCore(in ctx, in signals, overrides, cacheMissingBranchState: true);

        _lastEvaluations[ctx.HeadNodeId] = epistemicSpatial;
        _pendingDirections[ctx.HeadNodeId] = pending;
        return directive;
    }

    /// <summary>
    /// Pure, side-effect-free preview evaluation for the same TurnContext/UserOverrides.
    /// Does NOT mutate _pendingDirections, _lastEvaluations, or _branchStates.
    /// </summary>
    public StageDirective HotPathPreview(in TurnContext ctx, in TurnSignals signals, UserOverrides? overrides = null)
    {
        (StageDirective directive, _, _) =
            EvaluateHotPathCore(in ctx, in signals, overrides, cacheMissingBranchState: false);
        return directive;
    }

    private (StageDirective Directive, PendingTurnDirection Pending, EpistemicSpatialEvaluation Evaluation) EvaluateHotPathCore(
        in TurnContext ctx,
        in TurnSignals signals,
        UserOverrides? overrides,
        bool cacheMissingBranchState)
    {
        // Touch _clockProvider only as metadata; SceneClock is immune to WallTs offline gaps.
        _ = _clockProvider.LocalTimeZone;

        TheatreBranchState state = GetOrInitBranchState(ctx.HeadNodeId, cacheIfMissing: cacheMissingBranchState);
        SceneClock projectedClock = new(state.Clock.SceneTs, state.Clock.SceneTurn, state.Clock.SceneLabel, state.Clock.ChapterIndex);
        SceneClockState projectedClockState = projectedClock.ProjectForTurn(ctx.SceneTs, ctx.SceneTurn, _options.DefaultSceneStepSeconds);

        float effectiveTension = overrides?.TensionOverride ?? state.CurrentTension;

        // 1. Severe deviation check (<0.1ms)
        BeatAbortResult abortResult = _abortDetector.Detect(in ctx, in signals);

        // 2. Read visible branch-projected CoW rows (<2ms)
        IReadOnlyList<StoryletReadinessRow> readinessRows = _cowStore.GetVisible<StoryletReadinessRow>(ctx.HeadNodeId);
        IReadOnlyList<ProspectiveLedgerRow> ledgerRows = _cowStore.GetVisible<ProspectiveLedgerRow>(ctx.HeadNodeId);
        IReadOnlyList<DyadicBeliefFrameRow> beliefRows = _cowStore.GetVisible<DyadicBeliefFrameRow>(ctx.HeadNodeId, ctx.ViewerActorId);
        IReadOnlyList<SceneSpatialFrameRow> spatialRows = _cowStore.GetVisible<SceneSpatialFrameRow>(ctx.HeadNodeId);
        IReadOnlyList<OffScreenClockRow> offScreenClocks = _cowStore.GetVisible<OffScreenClockRow>(ctx.HeadNodeId);
        IReadOnlyList<CharacterArcStateRow> arcRows = _cowStore.GetVisible<CharacterArcStateRow>(ctx.HeadNodeId);

        SceneSpatialFrameRow? spatialFrame = spatialRows.Count > 0 ? spatialRows[^1] : null;
        double frameBornSceneTs = spatialFrame is not null
            ? _timelineStore.GetNode(spatialFrame.BornNodeId)?.SceneTs ?? state.Clock.SceneTs
            : state.Clock.SceneTs;

        // 3. Evaluate OffScreenClocks (read-only projection on hot path)
        OffScreenClockStepResult clockStep = OffScreenClockEngine.EvaluateStep(offScreenClocks, projectedClockState.SceneTs);

        // 4. Select Storylet beat (unless aborted)
        CepackDriverCatalog? catalog = string.IsNullOrWhiteSpace(ctx.CharacterId)
            ? null
            : _assetStore.GetCatalog(ctx.CharacterId);
        IReadOnlyList<StoryletSpec> storylets = catalog is not null && !catalog.Storylets.IsDefault
            ? catalog.Storylets
            : Array.Empty<StoryletSpec>();

        StoryletSelectionResult selection;
        if (abortResult.BeatAborted)
        {
            string pinnedAnchor = !string.IsNullOrWhiteSpace(state.ActiveCommitmentAnchor)
                ? state.ActiveCommitmentAnchor
                : _options.DefaultCommitmentAnchor;
            selection = new StoryletSelectionResult(
                SelectedBeat: null,
                AbstainedToNullBeat: false,
                WinningScore: 0f,
                NullThreshold: _options.NullBeatThreshold,
                NextFlatBeats: state.FlatBeats,
                PinnedCommitmentAnchor: pinnedAnchor,
                CandidateScores: ImmutableArray<StoryletScoreBreakdown>.Empty);
        }
        else
        {
            var directorContext = new StoryletDirectorContext(
                ctx,
                signals,
                projectedClockState,
                effectiveTension,
                state.TargetTension,
                state.FlatBeats,
                state.ChapterPayoffs,
                state.ActiveCommitmentAnchor,
                state.BeatViewCounts,
                state.BeatLastSelectedTurn,
                state.RecentMotifs,
                readinessRows,
                ledgerRows,
                beliefRows,
                arcRows,
                spatialFrame,
                clockStep.UnlockedStoryletIds,
                overrides?.SwappedBeatId);

            selection = _storyletDirector.SelectNextBeat(storylets, directorContext);
        }

        // 5. Arbitrate floor (Top-1 fast path vs Top-2 staggered shock burst)
        TurnEnvelope? lastEnv = null;
        TimelineNode? headNode = _timelineStore.GetNode(ctx.HeadNodeId);
        if (headNode is not null && !string.IsNullOrWhiteSpace(headNode.EnvelopeId))
        {
            lastEnv = _timelineStore.GetEnvelope(headNode.EnvelopeId);
        }

        FloorArbitrationResult arbitration = _floorArbitrator.Arbitrate(
            in ctx,
            in signals,
            selection.SelectedBeat,
            abortResult,
            effectiveTension,
            beliefRows,
            spatialFrame,
            state.ConsecutiveTurnsByActor,
            lastEnv?.ImpairedCast);

        string primarySpeaker = !arbitration.SelectedActors.IsDefaultOrEmpty
            ? arbitration.SelectedActors[0]
            : (!string.IsNullOrWhiteSpace(ctx.CharacterId) ? ctx.CharacterId : ctx.ViewerActorId);

        // 6. 2nd-order ToM + Embodied Spatial evaluation
        string evalViewer = !string.IsNullOrWhiteSpace(ctx.ViewerActorId) ? ctx.ViewerActorId : primarySpeaker;
        EpistemicSpatialEvaluation epistemicSpatial = _epistemicSpatial.Evaluate(
            ctx.HeadNodeId,
            evalViewer,
            primarySpeaker,
            projectedClockState.SceneTs,
            frameBornSceneTs,
            beliefRows,
            spatialFrame);

        // 7. Format Tier-2 P0 Whisper with 硬底线(Commitment) pinned FIRST (<= 120 chars)
        string whisperLine = Tier2WhisperFormatter.FormatBeatWhisper(
            selection.PinnedCommitmentAnchor,
            selection.SelectedBeat?.ActorWant,
            selection.SelectedBeat?.ActiveFriction,
            selection.SelectedBeat?.HookType,
            _options.MaxWhisperChars);

        string? abortCue = abortResult.BeatAborted
            ? $"触发节拍中止({abortResult.Kind})，搁置预设剧情，按硬底线「{selection.PinnedCommitmentAnchor}」即时应对。"
            : null;

        string ephemeralP0 = Tier2WhisperFormatter.ComposeTier2P0Cue(
            whisperLine,
            epistemicSpatial.SpatialMicroAnchor,
            epistemicSpatial.PretendUnawareLocks,
            clockStep.LeakedRumorCues,
            overrides?.DirectorSlip,
            abortResult.BeatAborted,
            abortCue);

        var pending = new PendingTurnDirection(
            ctx.HeadNodeId,
            selection.SelectedBeat?.StoryletId,
            selection.SelectedBeat?.MoodMotif,
            selection.SelectedBeat?.TensionDelta ?? 0f,
            selection.AbstainedToNullBeat,
            abortResult.BeatAborted,
            selection.PinnedCommitmentAnchor,
            primarySpeaker);

        var directive = new StageDirective(
            EphemeralP0Cue: ephemeralP0,
            SelectedActors: arbitration.SelectedActors,
            AllowActiveSilence: false,
            ActiveCommitmentAnchor: selection.PinnedCommitmentAnchor,
            SelectedBeatId: selection.SelectedBeat?.StoryletId,
            BeatAborted: abortResult.BeatAborted,
            UseStaggeredDualBurst: arbitration.UseStaggeredDualBurst,
            SecondaryMaxTokens: arbitration.SecondaryMaxTokens);

        return (directive, pending, epistemicSpatial);
    }

    public async ValueTask OnPostCommitAsync(uint committedNodeId, CancellationToken ct)
    {
        TimelineNode? node = _timelineStore.GetNode(committedNodeId);
        uint parentId = node?.ParentId ?? 0;

        TheatreBranchState prev = GetOrInitBranchState(parentId);
        _pendingDirections.TryRemove(parentId, out PendingTurnDirection? pending);

        // 1. Advance SceneClock strictly on committed scene action (immune to WallTs)
        var clock = new SceneClock(prev.Clock.SceneTs, prev.Clock.SceneTurn, prev.Clock.SceneLabel, prev.Clock.ChapterIndex);
        string nextLabel = node is not null && !string.IsNullOrWhiteSpace(node.SceneLabel)
            ? node.SceneLabel
            : prev.Clock.SceneLabel;
        SceneClockState nextClock = clock.AdvanceOnAction(node?.SceneTs, _options.DefaultSceneStepSeconds) with
        {
            SceneLabel = nextLabel
        };

        // 2. Reconstruct numeric deltas & update tension budget / FlatBeats
        ImmutableDictionary<string, float> reconstructed = _timelineStore.ReconstructStateAt(committedNodeId);
        float tensionDelta = pending?.TensionDelta ?? 0f;
        if (node is not null && node.FastStateDelta.TryGetValue("tension_delta", out float nodeTensionDelta))
        {
            tensionDelta = nodeTensionDelta;
        }
        else if (reconstructed.TryGetValue("tension", out float reconTension))
        {
            tensionDelta = reconTension - prev.CurrentTension;
        }

        float nextTension = Math.Clamp(prev.CurrentTension + tensionDelta, 0f, 10f);
        int nextFlatBeats = pending switch
        {
            { AbstainedToNullBeat: true } => prev.FlatBeats + 1,
            { SelectedBeatId: not null } => 0,
            _ => prev.FlatBeats
        };

        if (reconstructed.TryGetValue("flat_beats", out float reconFlat))
        {
            nextFlatBeats = Math.Max(0, (int)Math.Round(reconFlat));
        }

        // Update beat view counts, cooldowns, motif history, and actor turn streaks
        ImmutableDictionary<string, int> nextViewCounts = prev.BeatViewCounts;
        ImmutableDictionary<string, int> nextLastTurn = prev.BeatLastSelectedTurn;
        ImmutableArray<string> nextMotifs = prev.RecentMotifs;
        string? lastBeatId = prev.LastSelectedBeatId;

        if (pending is { SelectedBeatId: not null } p)
        {
            int count = nextViewCounts.TryGetValue(p.SelectedBeatId, out int c) ? c : 0;
            nextViewCounts = nextViewCounts.SetItem(p.SelectedBeatId, count + 1);
            nextLastTurn = nextLastTurn.SetItem(p.SelectedBeatId, nextClock.SceneTurn);
            lastBeatId = p.SelectedBeatId;

            if (!string.IsNullOrWhiteSpace(p.SelectedMotif))
            {
                var motifBuilder = nextMotifs.ToBuilder();
                motifBuilder.Add(p.SelectedMotif);
                while (motifBuilder.Count > 6)
                {
                    motifBuilder.RemoveAt(0);
                }

                nextMotifs = motifBuilder.ToImmutable();
            }
        }

        TurnEnvelope? env = node is not null && !string.IsNullOrWhiteSpace(node.EnvelopeId)
            ? _timelineStore.GetEnvelope(node.EnvelopeId)
            : null;

        ImmutableDictionary<string, int> nextConsecutiveActors = UpdateActorStreaks(
            prev.ConsecutiveTurnsByActor,
            env?.SpeakerId ?? pending?.PrimaryActorId);

        // 3. Audit & update ForeshadowingLedger (ProspectiveLedgerRow)
        int nextChapterPayoffs = prev.ChapterPayoffs;
        await _foreshadowing.MarkOverdueRowsAsync(_cowStore, committedNodeId, nextClock.SceneTurn, nextClock.SceneTs, ct).ConfigureAwait(false);

        if (pending is { SelectedBeatId: not null } beatDir)
        {
            IReadOnlyList<ProspectiveLedgerRow> ledgerRows = _cowStore.GetVisible<ProspectiveLedgerRow>(committedNodeId);
            foreach (ProspectiveLedgerRow row in ledgerRows)
            {
                if (!ForeshadowingLedger.IsForeshadowRow(row))
                {
                    continue;
                }

                bool tagMatch = !row.AnchorTags.IsDefaultOrEmpty &&
                                row.AnchorTags.Contains(beatDir.SelectedBeatId, StringComparer.OrdinalIgnoreCase);
                if (!tagMatch)
                {
                    continue;
                }

                if (string.Equals(row.Status, ForeshadowingStatus.Planted, StringComparison.OrdinalIgnoreCase))
                {
                    await _foreshadowing.TransitionStatusAsync(
                        _cowStore,
                        row,
                        committedNodeId,
                        ForeshadowingStatus.Hinted,
                        nextClock.SceneTurn,
                        nextClock.SceneTs,
                        nextChapterPayoffs,
                        ct).ConfigureAwait(false);
                }
                else if ((string.Equals(row.Status, ForeshadowingStatus.Hinted, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(row.Status, ForeshadowingStatus.Overdue, StringComparison.OrdinalIgnoreCase)) &&
                         _foreshadowing.CanPayOff(row, nextClock.SceneTurn, nextChapterPayoffs))
                {
                    ProspectiveLedgerRow? paid = await _foreshadowing.TransitionStatusAsync(
                        _cowStore,
                        row,
                        committedNodeId,
                        ForeshadowingStatus.PaidOff,
                        nextClock.SceneTurn,
                        nextClock.SceneTs,
                        nextChapterPayoffs,
                        ct).ConfigureAwait(false);
                    if (paid is not null)
                    {
                        nextChapterPayoffs++;
                    }
                }
            }
        }

        // 4. Advance & persist OffScreenClockRow
        await _offScreenClockEngine
            .AdvanceAndPersistAsync(_cowStore, committedNodeId, nextClock.SceneTs, ct)
            .ConfigureAwait(false);

        // 5. Persist decayed FocalPropState in SceneSpatialFrameRow if DecayAfterSceneSeconds elapsed
        IReadOnlyList<SceneSpatialFrameRow> spatialRows = _cowStore.GetVisible<SceneSpatialFrameRow>(committedNodeId);
        if (spatialRows.Count > 0)
        {
            SceneSpatialFrameRow currentSpatial = spatialRows[^1];
            double frameBornTs = _timelineStore.GetNode(currentSpatial.BornNodeId)?.SceneTs ?? nextClock.SceneTs;
            double elapsed = Math.Max(0.0, nextClock.SceneTs - frameBornTs);
            (ImmutableArray<FocalPropState> effectiveProps, bool anyDecayed) =
                EpistemicAndSpatialEvaluator.EvaluatePropDecay(currentSpatial, elapsed);

            if (anyDecayed)
            {
                await _cowStore.RetireAsync(currentSpatial.LogicalKey, committedNodeId, ct).ConfigureAwait(false);
                ImmutableArray<uint> provenance = currentSpatial.ProvenanceNodeIds.IsDefault
                    ? [committedNodeId]
                    : currentSpatial.ProvenanceNodeIds.Add(committedNodeId);

                await _cowStore.AppendAsync(
                    currentSpatial with
                    {
                        RowId = 0,
                        BornNodeId = committedNodeId,
                        RetiredAtNodeId = null,
                        ProvenanceNodeIds = provenance,
                        FocalProps = effectiveProps
                    },
                    ct).ConfigureAwait(false);
            }
        }

        // 6. Update StoryletReadinessRow via ICowRecordStore (resolving non-user cast catalogs)
        ImmutableArray<StoryletSpec> presentStorylets = ResolveStoryletsForEnvelope(env);
        if (!presentStorylets.IsDefaultOrEmpty)
        {
            await UpdateStoryletReadinessAsync(committedNodeId, env, presentStorylets, ct).ConfigureAwait(false);
        }

        string nextAnchor = pending?.CommitmentAnchor ?? prev.ActiveCommitmentAnchor;
        _branchStates[committedNodeId] = new TheatreBranchState(
            nextClock,
            nextTension,
            prev.TargetTension,
            nextFlatBeats,
            nextChapterPayoffs,
            nextAnchor,
            nextViewCounts,
            nextLastTurn,
            nextMotifs,
            nextConsecutiveActors,
            lastBeatId);
    }

    public async ValueTask<TimeSkipResult> ExecuteTimeSkipAsync(
        uint headNodeId,
        TimeSkipDirective directive,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(directive);

        TheatreBranchState state = GetOrInitBranchState(headNodeId);
        var clock = new SceneClock(state.Clock.SceneTs, state.Clock.SceneTurn, state.Clock.SceneLabel, state.Clock.ChapterIndex);

        TimeSkipResult result = await _timeSkipCoordinator
            .ExecuteAsync(clock, directive, _cowStore, _timelineStore, headNodeId, ct)
            .ConfigureAwait(false);

        if (result.Success)
        {
            int nextPayoffs = directive.AdvanceChapter ? 0 : state.ChapterPayoffs;
            _branchStates[headNodeId] = state with
            {
                Clock = result.UpdatedClock,
                ChapterPayoffs = nextPayoffs
            };
        }

        return result;
    }

    public TheatreBranchState GetBranchState(uint nodeId) => GetOrInitBranchState(nodeId);

    public EpistemicSpatialEvaluation? GetLastEvaluation(uint headNodeId) =>
        _lastEvaluations.TryGetValue(headNodeId, out EpistemicSpatialEvaluation? eval) ? eval : null;

    private TheatreBranchState GetOrInitBranchState(uint headNodeId, bool cacheIfMissing = true)
    {
        if (_branchStates.TryGetValue(headNodeId, out TheatreBranchState? existing))
        {
            return existing;
        }

        TimelineNode? node = _timelineStore.GetNode(headNodeId);
        ImmutableDictionary<string, float> recon = _timelineStore.ReconstructStateAt(headNodeId);

        double sceneTs = node?.SceneTs ?? (recon.TryGetValue("scene_ts", out float st) ? st : 0.0);
        int sceneTurn = node?.TurnSeq ?? 0;
        string sceneLabel = node is not null && !string.IsNullOrWhiteSpace(node.SceneLabel)
            ? node.SceneLabel
            : "scene_0";

        float tension = recon.TryGetValue("tension", out float t) ? Math.Clamp(t, 0f, 10f) : 4.0f;
        float targetTension = recon.TryGetValue("target_tension", out float tt)
            ? Math.Clamp(tt, 0f, 10f)
            : _options.DefaultTargetTension;
        int flatBeats = recon.TryGetValue("flat_beats", out float fb) ? Math.Max(0, (int)Math.Round(fb)) : 0;
        int chapterPayoffs = recon.TryGetValue("chapter_payoffs", out float cp) ? Math.Max(0, (int)Math.Round(cp)) : 0;

        var initialized = new TheatreBranchState(
            new SceneClockState(sceneTs, sceneTurn, sceneLabel),
            tension,
            targetTension,
            flatBeats,
            chapterPayoffs,
            _options.DefaultCommitmentAnchor,
            ImmutableDictionary<string, int>.Empty,
            ImmutableDictionary<string, int>.Empty,
            ImmutableArray<string>.Empty,
            ImmutableDictionary<string, int>.Empty,
            LastSelectedBeatId: null);

        return cacheIfMissing ? _branchStates.GetOrAdd(headNodeId, initialized) : initialized;
    }

    private async ValueTask UpdateStoryletReadinessAsync(
        uint committedNodeId,
        TurnEnvelope? env,
        ImmutableArray<StoryletSpec> storylets,
        CancellationToken ct)
    {
        string combinedText = env is null || env.Spans.IsDefaultOrEmpty
            ? string.Empty
            : string.Join(' ', env.Spans.Select(s => s.Text));

        if (string.IsNullOrWhiteSpace(combinedText))
        {
            return;
        }

        Dictionary<string, float>? preCortexScores = null;
        if (_modelGateway is not null)
        {
            try
            {
                string storyletList = string.Join('\n', storylets
                    .Where(s => !string.IsNullOrWhiteSpace(s.NlTriggerDesc))
                    .Select(s => $"- {s.StoryletId}: {s.NlTriggerDesc}"));

                if (!string.IsNullOrWhiteSpace(storyletList))
                {
                    var prompt = new PreCortexPrompt(
                        SystemInstruction: "Evaluate readiness [0.0, 1.0] for each Storylet based on the latest turn. Output JSON {\"scores\":[{\"storyletId\":\"...\",\"score\":0.8}]}.",
                        UserPayload: $"Turn:\n{combinedText}\n\nStorylets:\n{storyletList}",
                        JsonSchemaName: "storylet_readiness_list",
                        JsonSchemaDefinition: "{\"type\":\"object\",\"properties\":{\"scores\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"storyletId\":{\"type\":\"string\"},\"score\":{\"type\":\"number\"}},\"required\":[\"storyletId\",\"score\"],\"additionalProperties\":false}}},\"required\":[\"scores\"],\"additionalProperties\":false}",
                        MaxTokens: 512);

                    string rawJson = await _modelGateway.InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
                    preCortexScores = TryParseReadinessMap(rawJson);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fallback cleanly to deterministic readiness projection when Pre-Cortex is unavailable
            }
        }

        IReadOnlyList<StoryletReadinessRow> existingRows = _cowStore.GetVisible<StoryletReadinessRow>(committedNodeId);
        var existingById = existingRows.ToDictionary(r => r.StoryletId, StringComparer.Ordinal);

        foreach (StoryletSpec storylet in storylets)
        {
            if (string.IsNullOrWhiteSpace(storylet.NlTriggerDesc))
            {
                continue;
            }

            float lexicalScore = StoryletDirector.ComputeLexicalNlReadiness(storylet, combinedText);
            bool hasExisting = existingById.TryGetValue(storylet.StoryletId, out StoryletReadinessRow? oldRow);
            float score;
            if (preCortexScores is not null && preCortexScores.TryGetValue(storylet.StoryletId, out float aiScore))
            {
                score = Math.Clamp(Math.Max(aiScore, lexicalScore * 0.85f), 0f, 1f);
            }
            else if (hasExisting)
            {
                // Lexical fallback without Pre-Cortex signal preserves prior readiness and only boosts on new keyword hits
                score = Math.Max(oldRow!.NlReadyScore, lexicalScore);
            }
            else
            {
                score = lexicalScore;
            }

            string logicalKey = TheatreKeyHelper.MakeLogicalKey("storylet_ready", storylet.StoryletId);
            if (hasExisting)
            {
                if (Math.Abs(oldRow!.NlReadyScore - score) < 0.01f)
                {
                    continue;
                }

                await _cowStore.RetireAsync(oldRow.LogicalKey, committedNodeId, ct).ConfigureAwait(false);
            }

            var row = new StoryletReadinessRow(
                RowId: 0,
                LogicalKey: logicalKey,
                BornNodeId: committedNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [committedNodeId],
                StoryletId: storylet.StoryletId,
                NlReadyScore: score,
                EvaluatedAtNodeId: committedNodeId);

            await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, float>? TryParseReadinessMap(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        string trimmed = rawJson.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = trimmed.IndexOf('\n');
            int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
            {
                trimmed = trimmed[(firstNewline + 1)..lastFence].Trim();
            }
        }

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("scores", out JsonElement scoresElem) &&
            scoresElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in scoresElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("storyletId", out JsonElement idElem) &&
                    item.TryGetProperty("score", out JsonElement scElem) &&
                    idElem.ValueKind == JsonValueKind.String &&
                    scElem.ValueKind == JsonValueKind.Number &&
                    scElem.TryGetSingle(out float val))
                {
                    string? sid = idElem.GetString();
                    if (!string.IsNullOrWhiteSpace(sid))
                    {
                        result[sid] = Math.Clamp(val, 0f, 1f);
                    }
                }
            }
        }

        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetSingle(out float val))
            {
                result[prop.Name] = Math.Clamp(val, 0f, 1f);
            }
        }

        return result.Count > 0 ? result : null;
    }

    private ImmutableArray<StoryletSpec> ResolveStoryletsForEnvelope(TurnEnvelope? env)
    {
        if (env is null)
        {
            return ImmutableArray<StoryletSpec>.Empty;
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env.SpeakerId) &&
            !string.Equals(env.SpeakerId, "user", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(env.SpeakerId);
        }
        if (!env.PresentCast.IsDefaultOrEmpty)
        {
            foreach (string actor in env.PresentCast)
            {
                if (!string.IsNullOrWhiteSpace(actor) &&
                    !string.Equals(actor, "user", StringComparison.OrdinalIgnoreCase) &&
                    !candidates.Contains(actor, StringComparer.Ordinal))
                {
                    candidates.Add(actor);
                }
            }
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var merged = ImmutableArray.CreateBuilder<StoryletSpec>();
        foreach (string cid in candidates)
        {
            CepackDriverCatalog? catalog = _assetStore.GetCatalog(cid);
            if (catalog is null || catalog.Storylets.IsDefaultOrEmpty)
            {
                continue;
            }
            foreach (StoryletSpec st in catalog.Storylets)
            {
                if (seenIds.Add(st.StoryletId))
                {
                    merged.Add(st);
                }
            }
        }
        return merged.ToImmutable();
    }

    private static ImmutableDictionary<string, int> UpdateActorStreaks(
        ImmutableDictionary<string, int> previous,
        string? speakerId)
    {
        if (string.IsNullOrWhiteSpace(speakerId))
        {
            return previous;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        int prevStreak = previous.TryGetValue(speakerId, out int s) ? s : 0;
        builder[speakerId] = prevStreak + 1;
        return builder.ToImmutable();
    }
}
