using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector.Dpo;
using CognitiveRp.SleepDirector.Linter;
using CognitiveRp.SleepDirector.Nrem;
using CognitiveRp.SleepDirector.Rem;

namespace CognitiveRp.SleepDirector;

public sealed record SleepRunOptions(
    int MaxTokensPerRun = 16_000,
    int MaxNodesPerBatch = 64,
    int MaxConcurrency = 2,
    float NremArchiveThreshold = NremConsolidator.DefaultArchiveThreshold,
    int RemMaxHops = 3,
    bool PersistProposals = true,
    bool RunDpoRedaction = false,
    DpoRedactionOptions? DpoOptions = null,
    bool RunBlindProbeSuite = false,
    IReadOnlyList<string>? BlindProbeResponses = null,
    string Tier0aWorldBytes = "",
    string Tier0bActorBytes = "");

public sealed record SleepRunRequest(
    Guid SessionId,
    string CharacterId,
    uint HeadNodeId,
    uint SleepNodeId,
    double SleepWallTs,
    string CounterpartId = "user",
    IReadOnlyList<uint>? TurnNodeIdsToLint = null,
    string? ActivePovActorId = null,
    IReadOnlyList<string>? NonPovActorNames = null,
    IReadOnlyList<DpoPreferencePairRow>? StagedDpoRows = null,
    IReadOnlyList<CrucibleEvidenceBeat>? ExplicitArcBeats = null,
    bool BetrayalTriggered = false);

public sealed record TurnLintRecord(
    uint NodeId,
    VoiceLintResult Result);

public sealed record SleepRunResult(
    int NodesProcessed,
    int TokensConsumed,
    bool BudgetExhausted,
    IReadOnlyList<TurnLintRecord> LintedTurns,
    IReadOnlySet<uint> TaintedNodeIds,
    IReadOnlyList<ProspectiveLedgerRow> PersistedProposals,
    NremConsolidationResult? NremResult,
    RemSynthesisResult? RemResult,
    ArcEvaluationResult? ArcResult,
    DpoBatchRedactionResult? DpoResult,
    BlindProbeSuiteResult? BlindProbeResult);

/// <summary>
/// Bounded Offline Sleep Orchestrator coordinating:
/// Stage-1 VoiceCraftLinter -> Stage-2 NremConsolidator -> Stage-3 REM + ArcPhaseEvaluator + DpoPlotFingerprintRedactor
/// -> Optional 30-Probe BlindProbeRunner, strictly bounded by maxTokensPerRun &amp; maxNodesPerBatch.
/// </summary>
public sealed class SleepOrchestrator
{
    private readonly VoiceCraftLinter _linter;
    private readonly NremConsolidator _nrem;
    private readonly RemInsightSynthesizer _rem;
    private readonly ArcPhaseEvaluator _arc;
    private readonly DpoPlotFingerprintRedactor _dpoRedactor;
    private readonly BlindProbeRunner _blindRunner;
    private readonly ITokenCounter _tokenCounter;

    public SleepOrchestrator(
        VoiceCraftLinter? linter = null,
        NremConsolidator? nrem = null,
        RemInsightSynthesizer? rem = null,
        ArcPhaseEvaluator? arc = null,
        DpoPlotFingerprintRedactor? dpoRedactor = null,
        BlindProbeRunner? blindRunner = null,
        ITokenCounter? tokenCounter = null)
    {
        _tokenCounter = tokenCounter ?? FallbackTokenCounter.Instance;
        _linter = linter ?? new VoiceCraftLinter();
        _nrem = nrem ?? new NremConsolidator();
        _rem = rem ?? new RemInsightSynthesizer(_tokenCounter);
        _arc = arc ?? new ArcPhaseEvaluator();
        _dpoRedactor = dpoRedactor ?? new DpoPlotFingerprintRedactor();
        _blindRunner = blindRunner ?? new BlindProbeRunner(_linter, _tokenCounter);
    }

    public async Task<SleepRunResult> RunSleepCycleAsync(
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        ICepackAssetStore? cepackStore,
        SleepRunRequest request,
        SleepRunOptions? options = null,
        SqliteSingleWriterActor? db = null,
        IModelGateway? gateway = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cowStore);
        ArgumentNullException.ThrowIfNull(timelineStore);
        ArgumentNullException.ThrowIfNull(request);

        options ??= new SleepRunOptions();
        int maxTokens = Math.Max(256, options.MaxTokensPerRun);
        int maxNodes = Math.Max(1, options.MaxNodesPerBatch);
        int maxConcurrency = Math.Max(1, options.MaxConcurrency);

        int tokensConsumed = 0;
        int nodesProcessed = 0;
        bool budgetExhausted = false;

        // -----------------------------------------------------------------
        // Stage 1: VoiceCraftLinter across target turn nodes (bounded)
        // -----------------------------------------------------------------
        IReadOnlyList<uint> candidateNodes = ResolveNodesToLint(timelineStore, request, maxNodes);
        var lintRecords = new List<TurnLintRecord>(candidateNodes.Count);
        var taintedIds = new HashSet<uint>();
        var pendingProposals = new List<PendingLessonProposal>();
        var previousAssistantTexts = new List<string>();
        ChannelScope defaultScope = ChannelScope.Private;

        foreach (uint nid in candidateNodes)
        {
            ct.ThrowIfCancellationRequested();
            if (nodesProcessed >= maxNodes || tokensConsumed >= maxTokens)
            {
                budgetExhausted = true;
                break;
            }

            TimelineNode? node = timelineStore.GetNode(nid);
            if (node is null) continue;
            if (node.TaintedTurn) taintedIds.Add(nid);

            TurnEnvelope? env = timelineStore.GetEnvelope(node.EnvelopeId);
            if (env is null) continue;

            // Only lint assistant/actor turns (skip pure user turns if marked "user")
            if (string.Equals(env.SpeakerId, "user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string assistantText = ExtractLintableText(env);
            if (string.IsNullOrWhiteSpace(assistantText)) continue;

            int turnTokens = _tokenCounter.CountTokens(assistantText);
            if (tokensConsumed + turnTokens > maxTokens)
            {
                budgetExhausted = true;
                break;
            }

            tokensConsumed += turnTokens;
            nodesProcessed++;

            bool isSocialGroup = string.Equals(node.SceneLabel, "social_group", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(node.SceneLabel, "group", StringComparison.OrdinalIgnoreCase) ||
                                 env.PresentCast.Length > 2;
            ChannelScope scope = node.Mode == EngineMode.Companion
                ? (isSocialGroup ? ChannelScope.SocialGroup : ChannelScope.Private)
                : (env.PresentCast.Length > 1 ? ChannelScope.SceneEnsemble : defaultScope);

            string? priorUserText = ResolvePriorUserText(timelineStore, node);
            IReadOnlyList<string>? nonPovActors = env.PresentCast.IsDefaultOrEmpty
                ? request.NonPovActorNames
                : [.. env.PresentCast.Where(a => !string.Equals(a, env.SpeakerId, StringComparison.Ordinal))];

            IReadOnlyList<CharacterVoiceAnchorRule>? charRules = ResolveCharacterVoiceRules(
                cepackStore,
                env.SpeakerId,
                request.CharacterId);

            VoiceLintResult lint = _linter.Lint(new VoiceLintInput(
                AssistantText: assistantText,
                Mode: node.Mode,
                ChannelScope: scope,
                UserPromptText: priorUserText,
                PreviousAssistantTurns: previousAssistantTexts,
                ActivePovActorId: request.ActivePovActorId ?? env.SpeakerId,
                NonPovActorNames: nonPovActors,
                CharacterRules: charRules));

            previousAssistantTexts.Add(assistantText);
            lintRecords.Add(new TurnLintRecord(nid, lint));

            if (lint.TaintedTurn)
            {
                taintedIds.Add(nid);
                foreach (PendingLessonProposal prop in lint.ProposedLessons)
                {
                    pendingProposals.Add(prop);
                }
            }
        }

        // Propagate tainted flags into TimelineDagStore (in-memory + SQLite) or SQLite fallback
        if (taintedIds.Count > 0)
        {
            if (timelineStore is TimelineDagStore dagStore)
            {
                foreach (uint tid in taintedIds)
                {
                    await dagStore.MarkNodeTaintedAsync(tid, true, ct).ConfigureAwait(false);
                }
            }
            else if (db is not null)
            {
                var idsSnapshot = taintedIds.ToArray();
                await db.ExecuteWriteAsync((conn, tx) =>
                {
                    foreach (uint tid in idsSnapshot)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "UPDATE timeline_nodes SET tainted_turn = 1 WHERE node_id = @nid;";
                        cmd.Parameters.AddWithValue("@nid", tid);
                        cmd.ExecuteNonQuery();
                    }
                }, ct).ConfigureAwait(false);
            }
        }

        var persistedProposals = new List<ProspectiveLedgerRow>();
        if (options.PersistProposals && pendingProposals.Count > 0)
        {
            IReadOnlyList<ProspectiveLedgerRow> saved = await _linter.PersistPendingProposalsAsync(
                cowStore, request.SleepNodeId, pendingProposals, request.SleepWallTs, ct).ConfigureAwait(false);
            persistedProposals.AddRange(saved);
        }

        // Overlay tainted flags so Stage-2/3 immediately exclude newly tainted turns
        ITimelineReadStore taintedAwareStore = new TaintedOverlayTimelineStore(timelineStore, taintedIds);

        // -----------------------------------------------------------------
        // Stage 2: NREM Audience-Partitioned Consolidation & Retention
        // -----------------------------------------------------------------
        int remainingNodes = Math.Max(1, maxNodes - nodesProcessed);
        NremConsolidationResult? nremResult = null;
        if (!budgetExhausted)
        {
            nremResult = await _nrem.ConsolidateAsync(
                cowStore,
                taintedAwareStore,
                request.HeadNodeId,
                request.SleepNodeId,
                request.SleepWallTs,
                new NremConsolidationOptions(
                    ArchiveThreshold: options.NremArchiveThreshold,
                    MaxNodesPerBatch: remainingNodes),
                ct).ConfigureAwait(false);

            nodesProcessed += nremResult.RowsEvaluated;
            if (nremResult.BudgetExhausted) budgetExhausted = true;
        }

        // -----------------------------------------------------------------
        // Stage 3a: Bounded <= 3-hop REM Synthesis (PendingApproval drafts)
        // -----------------------------------------------------------------
        RemSynthesisResult? remResult = null;
        if (!budgetExhausted && tokensConsumed < maxTokens)
        {
            int remNodeBudget = Math.Max(1, maxNodes - Math.Min(nodesProcessed, maxNodes - 1));
            int remTokenBudget = Math.Max(128, maxTokens - tokensConsumed);
            remResult = await _rem.SynthesizeAsync(
                cowStore,
                taintedAwareStore,
                request.HeadNodeId,
                request.SleepNodeId,
                new RemSynthesisOptions(
                    MaxHops: Math.Clamp(options.RemMaxHops, 1, RemInsightSynthesizer.HardMaxHops),
                    MaxNodesPerBatch: remNodeBudget,
                    MaxTokensPerRun: remTokenBudget,
                    PersistDrafts: options.PersistProposals),
                ct,
                gateway: gateway).ConfigureAwait(false);

            tokensConsumed += remResult.TokensConsumed;
            if (remResult.BudgetExhausted) budgetExhausted = true;
        }

        // -----------------------------------------------------------------
        // Stage 3b: Bounded 3-Gate Character Arc Evaluation
        // -----------------------------------------------------------------
        ArcEvaluationResult? arcResult = null;
        if (cepackStore is not null)
        {
            arcResult = await _arc.EvaluateAsync(
                cowStore,
                taintedAwareStore,
                cepackStore,
                new ArcEvaluationRequest(
                    CharacterId: request.CharacterId,
                    CounterpartId: request.CounterpartId,
                    HeadNodeId: request.HeadNodeId,
                    SleepNodeId: request.SleepNodeId,
                    ExplicitBeats: request.ExplicitArcBeats,
                    BetrayalTriggered: request.BetrayalTriggered,
                    PersistProposal: options.PersistProposals),
                ct).ConfigureAwait(false);
        }

        // -----------------------------------------------------------------
        // Stage 3c: DPO AesGcm Decryption & Plot-Fingerprint Redaction
        // -----------------------------------------------------------------
        DpoBatchRedactionResult? dpoResult = null;
        if (options.RunDpoRedaction)
        {
            IReadOnlyList<DpoPreferencePairRow>? staged = request.StagedDpoRows;
            if (staged is null && db is not null)
            {
                staged = DpoPlotFingerprintRedactor.LoadPendingFromDb(db, request.CharacterId);
            }

            if (staged is { Count: > 0 })
            {
                dpoResult = await _dpoRedactor.ProcessAndExportAsync(
                    staged,
                    options.DpoOptions,
                    cowStore,
                    taintedAwareStore,
                    request.HeadNodeId,
                    db,
                    ct).ConfigureAwait(false);
            }
        }

        // -----------------------------------------------------------------
        // Optional: 30-Probe Blind Runner under remaining token budget
        // -----------------------------------------------------------------
        BlindProbeSuiteResult? blindResult = null;
        if (options.RunBlindProbeSuite)
        {
            if (options.BlindProbeResponses is not null)
            {
                blindResult = _blindRunner.EvaluateResponses(options.BlindProbeResponses);
                tokensConsumed += blindResult.TokensConsumed;
            }
            else if (gateway is not null && tokensConsumed < maxTokens)
            {
                int remTokens = maxTokens - tokensConsumed;
                blindResult = await _blindRunner.RunWithGatewayAsync(
                    gateway,
                    request.CharacterId,
                    options.Tier0aWorldBytes,
                    options.Tier0bActorBytes,
                    maxTokensBudget: remTokens,
                    maxConcurrency: maxConcurrency,
                    ct: ct).ConfigureAwait(false);
                tokensConsumed += blindResult.TokensConsumed;
            }
        }

        if (tokensConsumed >= maxTokens || nodesProcessed >= maxNodes)
        {
            budgetExhausted = true;
        }

        return new SleepRunResult(
            NodesProcessed: nodesProcessed,
            TokensConsumed: tokensConsumed,
            BudgetExhausted: budgetExhausted,
            LintedTurns: lintRecords,
            TaintedNodeIds: taintedIds,
            PersistedProposals: persistedProposals,
            NremResult: nremResult,
            RemResult: remResult,
            ArcResult: arcResult,
            DpoResult: dpoResult,
            BlindProbeResult: blindResult);
    }

    private static IReadOnlyList<CharacterVoiceAnchorRule>? ResolveCharacterVoiceRules(
        ICepackAssetStore? cepackStore,
        string? speakerId,
        string fallbackCharacterId)
    {
        if (cepackStore is not CepackStore concreteStore)
        {
            return null;
        }

        CompiledCepack? pkg = (!string.IsNullOrWhiteSpace(speakerId) ? concreteStore.GetPackage(speakerId) : null)
                              ?? concreteStore.GetPackage(fallbackCharacterId);
        if (pkg is null || pkg.RegexScripts.IsDefaultOrEmpty)
        {
            return null;
        }

        var rules = new List<CharacterVoiceAnchorRule>();
        foreach (RegexScriptEntry entry in pkg.RegexScripts)
        {
            if (!entry.Enabled || string.IsNullOrWhiteSpace(entry.Pattern))
            {
                continue;
            }

            bool isLintRule = entry.Placements.IsDefaultOrEmpty ||
                              entry.Placements.Any(p =>
                                  p.Equals("voice_lint", StringComparison.OrdinalIgnoreCase) ||
                                  p.Equals("forbidden", StringComparison.OrdinalIgnoreCase));
            if (!isLintRule)
            {
                continue;
            }

            string proposal = !string.IsNullOrWhiteSpace(entry.Warning)
                ? entry.Warning
                : !string.IsNullOrWhiteSpace(entry.Replacement)
                    ? entry.Replacement
                    : $"禁触发角色声线禁令[{entry.ScriptId}]";

            rules.Add(new CharacterVoiceAnchorRule(
                RuleId: entry.ScriptId,
                ForbiddenPattern: entry.Pattern,
                LessonProposal: proposal));
        }

        return rules.Count > 0 ? rules : null;
    }

    private static IReadOnlyList<uint> ResolveNodesToLint(
        ITimelineReadStore timelineStore,
        SleepRunRequest request,
        int maxNodes)
    {
        if (request.TurnNodeIdsToLint is { Count: > 0 })
        {
            return [.. request.TurnNodeIdsToLint.Take(maxNodes)];
        }

        var chain = new List<uint>();
        uint? cursor = request.HeadNodeId;
        while (cursor is { } nid && nid > 0 && chain.Count < maxNodes)
        {
            TimelineNode? node = timelineStore.GetNode(nid);
            if (node is null) break;
            if (node.TurnSeq > 0)
            {
                chain.Add(nid);
            }
            cursor = node.ParentId;
        }
        chain.Reverse();
        return chain;
    }

    private static string ExtractLintableText(TurnEnvelope env)
    {
        if (env.Spans.IsDefaultOrEmpty) return string.Empty;
        return string.Join(
            "\n",
            env.Spans
                .Where(s => s.Channel is ChannelKind.PublicSpeech or ChannelKind.ObservableAction or ChannelKind.Whisper)
                .Select(s => s.Text));
    }

    private static string? ResolvePriorUserText(ITimelineReadStore timelineStore, TimelineNode node)
    {
        if (node.ParentId is not { } pid) return null;
        TimelineNode? parent = timelineStore.GetNode(pid);
        if (parent is null) return null;
        TurnEnvelope? pEnv = timelineStore.GetEnvelope(parent.EnvelopeId);
        if (pEnv is null || pEnv.Spans.IsDefaultOrEmpty) return null;
        return string.Join(" ", pEnv.Spans.Select(s => s.Text));
    }

    private sealed class TaintedOverlayTimelineStore(
        ITimelineReadStore inner,
        HashSet<uint> extraTaintedIds) : ITimelineReadStore
    {
        public TimelineNode? GetNode(uint nodeId)
        {
            TimelineNode? node = inner.GetNode(nodeId);
            if (node is not null && extraTaintedIds.Contains(nodeId) && !node.TaintedTurn)
            {
                return node with { TaintedTurn = true };
            }
            return node;
        }

        public BranchRefSnapshot? GetActiveBranch(Guid sessionId) => inner.GetActiveBranch(sessionId);
        public TurnEnvelope? GetEnvelope(string envelopeId) => inner.GetEnvelope(envelopeId);
        public ImmutableDictionary<string, float> ReconstructStateAt(uint nodeId) => inner.ReconstructStateAt(nodeId);
    }
}
