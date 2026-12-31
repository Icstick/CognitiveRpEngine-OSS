using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;

namespace CognitiveRp.SleepDirector.Rem;

public sealed record CrucibleEvidenceBeat(
    uint NodeId,
    string SceneKey,
    float Arousal,
    bool IsIrreversible,
    bool IsBetrayal = false,
    string? RuleTag = null);

public sealed record ArcEvaluationRequest(
    string CharacterId,
    string CounterpartId,
    uint HeadNodeId,
    uint SleepNodeId,
    IReadOnlyList<CrucibleEvidenceBeat>? ExplicitBeats = null,
    bool BetrayalTriggered = false,
    bool PersistProposal = true);

public sealed record ArcEvaluationResult(
    bool TransitionProposed,
    bool RegressionTriggered,
    bool Gate1IndependentScenesMet,
    bool Gate2CumulativeArousalMet,
    bool Gate3IrreversibleBeatMet,
    int IndependentSceneCount,
    float CumulativeCrucibleArousal,
    bool HasIrreversibleBeat,
    CharacterArcStateRow? ProposedRow,
    string DiagnosticReason);

/// <summary>
/// Stage-3 Bounded Character Arc Evaluator:
/// Enforces the 3-gate transition (MinIndependentEvidenceScenes + MinCumulativeCrucibleArousal +
/// RequiresIrreversibleCrucibleBeat -> PendingApproval) and betrayal regression (IsRegressedWithScar = true
/// clamped strictly within .cepack BoundedBaselines).
/// </summary>
public sealed class ArcPhaseEvaluator
{
    public async Task<ArcEvaluationResult> EvaluateAsync(
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        ICepackAssetStore cepackStore,
        ArcEvaluationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cowStore);
        ArgumentNullException.ThrowIfNull(timelineStore);
        ArgumentNullException.ThrowIfNull(cepackStore);
        ArgumentNullException.ThrowIfNull(request);

        CepackDriverCatalog? catalog = cepackStore.GetCatalog(request.CharacterId);
        if (catalog is null || catalog.ArcPhases.IsDefaultOrEmpty)
        {
            return new ArcEvaluationResult(
                false, false, false, false, false, 0, 0f, false, null,
                $"No .cepack ArcPhases defined for character '{request.CharacterId}'.");
        }

        // Load current CharacterArcStateRow for (CharacterId, CounterpartId)
        var visibleArcs = cowStore.GetVisible<CharacterArcStateRow>(request.HeadNodeId, request.CharacterId);
        CharacterArcStateRow? currentArc = visibleArcs
            .Where(a => string.Equals(a.CharacterId, request.CharacterId, StringComparison.Ordinal) &&
                        string.Equals(a.CounterpartId, request.CounterpartId, StringComparison.Ordinal))
            .OrderByDescending(a => a.BornNodeId)
            .ThenByDescending(a => a.RowId)
            .FirstOrDefault();

        ImmutableArray<ArcPhaseDefinition> phases = catalog.ArcPhases;
        int currentIndex = currentArc is null
            ? 0
            : FindPhaseIndex(phases, currentArc.CurrentPhaseId);
        if (currentIndex < 0) currentIndex = 0;

        ArcPhaseDefinition currentPhase = phases[currentIndex];
        ImmutableDictionary<string, float> baseBaselines = currentArc?.ActiveBaselines
            ?? ExtractTargetBaselines(currentPhase);

        // Gather crucible evidence beats from explicit beats + visible ESKs/nodes
        List<CrucibleEvidenceBeat> beats = CollectCrucibleBeats(
            cowStore, timelineStore, request, currentArc);

        // Check Betrayal / Regression first (stays within .cepack BoundedBaselines!)
        bool betrayalHit = request.BetrayalTriggered ||
                           beats.Any(b => b.IsBetrayal ||
                                          (!string.IsNullOrWhiteSpace(currentPhase.RegressionTriggerRule) &&
                                           !string.IsNullOrWhiteSpace(b.RuleTag) &&
                                           string.Equals(b.RuleTag, currentPhase.RegressionTriggerRule, StringComparison.OrdinalIgnoreCase)));

        if (betrayalHit)
        {
            ImmutableDictionary<string, float> scarredBaselines = ApplyBoundedRegressionScar(
                baseBaselines, currentPhase.BoundedBaselines);

            ImmutableArray<uint> crucibleIds = MergeCrucibleNodeIds(
                currentArc?.QualifyingCrucibleNodes ?? ImmutableArray<uint>.Empty, beats);

            string scarKey = currentArc?.LogicalKey
                ?? $"arc:h:{Blake3Hasher.HashHex16($"{request.CharacterId}:{request.CounterpartId}")}";

            var regressedRow = new CharacterArcStateRow(
                RowId: 0,
                LogicalKey: scarKey,
                BornNodeId: request.SleepNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: AppendProvenance(currentArc?.ProvenanceNodeIds, request.SleepNodeId),
                CharacterId: request.CharacterId,
                CounterpartId: request.CounterpartId,
                CurrentPhaseId: currentPhase.PhaseId,
                ActiveBaselines: scarredBaselines,
                QualifyingCrucibleNodes: crucibleIds,
                IsRegressedWithScar: true,
                Approval: ApprovalStatus.PendingApproval);

            if (request.PersistProposal)
            {
                if (currentArc is not null)
                {
                    await cowStore.RetireAsync(currentArc.LogicalKey, request.SleepNodeId, ct).ConfigureAwait(false);
                }
                uint assignedId = await cowStore.AppendAsync(regressedRow, ct).ConfigureAwait(false);
                regressedRow = regressedRow with { RowId = assignedId };
            }

            return new ArcEvaluationResult(
                TransitionProposed: false,
                RegressionTriggered: true,
                Gate1IndependentScenesMet: false,
                Gate2CumulativeArousalMet: false,
                Gate3IrreversibleBeatMet: false,
                IndependentSceneCount: CountDistinctScenes(beats),
                CumulativeCrucibleArousal: SumSceneMaxArousal(beats),
                HasIrreversibleBeat: beats.Any(b => b.IsIrreversible),
                ProposedRow: regressedRow,
                DiagnosticReason: "Betrayal/regression rule triggered; emitted IsRegressedWithScar = true within .cepack bounded baselines.");
        }

        // Check forward phase transition to next phase
        if (currentIndex + 1 >= phases.Length)
        {
            return new ArcEvaluationResult(
                false, false, true, true, true,
                CountDistinctScenes(beats), SumSceneMaxArousal(beats), beats.Any(b => b.IsIrreversible),
                null, "Already at terminal arc phase.");
        }

        ArcPhaseDefinition nextPhase = phases[currentIndex + 1];

        int distinctScenes = CountDistinctScenes(beats);
        float cumulativeArousal = SumSceneMaxArousal(beats);
        bool hasIrreversible = beats.Any(b => b.IsIrreversible);

        bool gate1 = distinctScenes >= nextPhase.MinIndependentEvidenceScenes;
        bool gate2 = cumulativeArousal >= nextPhase.MinCumulativeCrucibleArousal;
        bool gate3 = !nextPhase.RequiresIrreversibleCrucibleBeat || hasIrreversible;

        if (!(gate1 && gate2 && gate3))
        {
            return new ArcEvaluationResult(
                TransitionProposed: false,
                RegressionTriggered: false,
                Gate1IndependentScenesMet: gate1,
                Gate2CumulativeArousalMet: gate2,
                Gate3IrreversibleBeatMet: gate3,
                IndependentSceneCount: distinctScenes,
                CumulativeCrucibleArousal: cumulativeArousal,
                HasIrreversibleBeat: hasIrreversible,
                ProposedRow: null,
                DiagnosticReason: $"3-gate transition to '{nextPhase.PhaseId}' not met (G1={gate1} [{distinctScenes}/{nextPhase.MinIndependentEvidenceScenes}], G2={gate2} [{cumulativeArousal:F2}/{nextPhase.MinCumulativeCrucibleArousal:F2}], G3={gate3}).");
        }

        ImmutableDictionary<string, float> nextBaselines = ClampToBoundedBaselines(
            ExtractTargetBaselines(nextPhase), nextPhase.BoundedBaselines);

        ImmutableArray<uint> nextCrucibleNodes = MergeCrucibleNodeIds(
            currentArc?.QualifyingCrucibleNodes ?? ImmutableArray<uint>.Empty, beats);

        string logicalKey = currentArc?.LogicalKey
            ?? $"arc:h:{Blake3Hasher.HashHex16($"{request.CharacterId}:{request.CounterpartId}")}";

        var proposed = new CharacterArcStateRow(
            RowId: 0,
            LogicalKey: logicalKey,
            BornNodeId: request.SleepNodeId,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: AppendProvenance(currentArc?.ProvenanceNodeIds, request.SleepNodeId),
            CharacterId: request.CharacterId,
            CounterpartId: request.CounterpartId,
            CurrentPhaseId: nextPhase.PhaseId,
            ActiveBaselines: nextBaselines,
            QualifyingCrucibleNodes: nextCrucibleNodes,
            IsRegressedWithScar: currentArc?.IsRegressedWithScar ?? false,
            Approval: ApprovalStatus.PendingApproval);

        if (request.PersistProposal)
        {
            if (currentArc is not null)
            {
                await cowStore.RetireAsync(currentArc.LogicalKey, request.SleepNodeId, ct).ConfigureAwait(false);
            }
            uint assignedId = await cowStore.AppendAsync(proposed, ct).ConfigureAwait(false);
            proposed = proposed with { RowId = assignedId };
        }

        return new ArcEvaluationResult(
            TransitionProposed: true,
            RegressionTriggered: false,
            Gate1IndependentScenesMet: gate1,
            Gate2CumulativeArousalMet: gate2,
            Gate3IrreversibleBeatMet: gate3,
            IndependentSceneCount: distinctScenes,
            CumulativeCrucibleArousal: cumulativeArousal,
            HasIrreversibleBeat: hasIrreversible,
            ProposedRow: proposed,
            DiagnosticReason: $"All 3 gates passed; proposed transition '{currentPhase.PhaseId}' -> '{nextPhase.PhaseId}' (PendingApproval).");
    }

    private static List<CrucibleEvidenceBeat> CollectCrucibleBeats(
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        ArcEvaluationRequest request,
        CharacterArcStateRow? currentArc)
    {
        var beats = new List<CrucibleEvidenceBeat>();
        var seenNodes = new HashSet<uint>();

        if (request.ExplicitBeats is { Count: > 0 })
        {
            foreach (CrucibleEvidenceBeat b in request.ExplicitBeats)
            {
                TimelineNode? node = timelineStore.GetNode(b.NodeId);
                if (node is not null && node.TaintedTurn) continue;
                beats.Add(b);
                seenNodes.Add(b.NodeId);
            }
        }

        // Also inspect existing QualifyingCrucibleNodes & visible SensoryEskRow born on non-tainted crucible nodes
        if (currentArc is not null && !currentArc.QualifyingCrucibleNodes.IsDefaultOrEmpty)
        {
            foreach (uint nid in currentArc.QualifyingCrucibleNodes)
            {
                if (!seenNodes.Add(nid)) continue;
                TimelineNode? node = timelineStore.GetNode(nid);
                if (node is null || node.TaintedTurn) continue;

                string sceneKey = string.IsNullOrWhiteSpace(node.SceneLabel) ? $"node:{nid}" : node.SceneLabel;
                float jump = StateModulationMath.ComputeStepJumpNorm(node.FastStateDelta);
                beats.Add(new CrucibleEvidenceBeat(nid, sceneKey, Math.Clamp(jump, 0.25f, 1.0f), IsIrreversible: false));
            }
        }

        var esks = cowStore.GetVisible<SensoryEskRow>(request.HeadNodeId, request.CharacterId);
        foreach (SensoryEskRow esk in esks)
        {
            if (esk.IsArchived || seenNodes.Contains(esk.BornNodeId)) continue;
            if (esk.ArousalNorm < 0.45f && esk.DecayTier != MemoryDecayTier.Milestone) continue;
            TimelineNode? node = timelineStore.GetNode(esk.BornNodeId);
            if (node is not null && node.TaintedTurn) continue;

            seenNodes.Add(esk.BornNodeId);
            string sceneKey = node is not null && !string.IsNullOrWhiteSpace(node.SceneLabel)
                ? node.SceneLabel
                : $"node:{esk.BornNodeId}";
            beats.Add(new CrucibleEvidenceBeat(
                esk.BornNodeId,
                sceneKey,
                Math.Clamp(esk.ArousalNorm, 0f, 1f),
                IsIrreversible: esk.DecayTier == MemoryDecayTier.Milestone));
        }

        return beats;
    }

    private static int CountDistinctScenes(List<CrucibleEvidenceBeat> beats)
    {
        var scenes = new HashSet<string>(StringComparer.Ordinal);
        foreach (CrucibleEvidenceBeat b in beats)
        {
            string key = string.IsNullOrWhiteSpace(b.SceneKey) ? $"node:{b.NodeId}" : b.SceneKey.Trim();
            scenes.Add(key);
        }
        return scenes.Count;
    }

    private static float SumSceneMaxArousal(List<CrucibleEvidenceBeat> beats)
    {
        // Aggregate per distinct scene using max arousal in that scene so multiple turns in one scene
        // cannot inflate cumulative independent-scene arousal.
        var byScene = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (CrucibleEvidenceBeat b in beats)
        {
            string key = string.IsNullOrWhiteSpace(b.SceneKey) ? $"node:{b.NodeId}" : b.SceneKey.Trim();
            float a = Math.Clamp(b.Arousal, 0f, 1f);
            if (!byScene.TryGetValue(key, out float prev) || a > prev)
            {
                byScene[key] = a;
            }
        }
        float total = 0f;
        foreach (float v in byScene.Values) total += v;
        return total;
    }

    private static ImmutableDictionary<string, float> ExtractTargetBaselines(ArcPhaseDefinition phase)
    {
        if (phase.BoundedBaselines is null || phase.BoundedBaselines.IsEmpty)
        {
            return StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines);
        }

        var builder = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        foreach (var (dim, range) in phase.BoundedBaselines)
        {
            builder[dim] = Math.Clamp(range.TargetBase, range.MinBase, range.MaxBase);
        }
        return builder.ToImmutable();
    }

    private static ImmutableDictionary<string, float> ClampToBoundedBaselines(
        ImmutableDictionary<string, float> values,
        ImmutableDictionary<string, BoundedBaselineRange> bounds)
    {
        var builder = values.ToBuilder();
        foreach (var (dim, range) in bounds)
        {
            float current = builder.TryGetValue(dim, out float v) ? v : range.TargetBase;
            builder[dim] = Math.Clamp(current, range.MinBase, range.MaxBase);
        }
        return builder.ToImmutable();
    }

    private static ImmutableDictionary<string, float> ApplyBoundedRegressionScar(
        ImmutableDictionary<string, float> current,
        ImmutableDictionary<string, BoundedBaselineRange> bounds)
    {
        var builder = current.ToBuilder();
        foreach (var (dim, range) in bounds)
        {
            float curVal = builder.TryGetValue(dim, out float v) ? v : range.TargetBase;
            float shifted = dim switch
            {
                "barrier" => curVal + 12f,
                "closeness" => curVal - 10f,
                "warmth" => curVal - 10f,
                _ => curVal
            };
            builder[dim] = Math.Clamp(shifted, range.MinBase, range.MaxBase);
        }
        return builder.ToImmutable();
    }

    private static int FindPhaseIndex(ImmutableArray<ArcPhaseDefinition> phases, string phaseId)
    {
        for (int i = 0; i < phases.Length; i++)
        {
            if (string.Equals(phases[i].PhaseId, phaseId, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static ImmutableArray<uint> MergeCrucibleNodeIds(
        ImmutableArray<uint> existing,
        List<CrucibleEvidenceBeat> beats)
    {
        var set = new List<uint>();
        if (!existing.IsDefaultOrEmpty)
        {
            foreach (uint id in existing)
            {
                if (!set.Contains(id)) set.Add(id);
            }
        }
        foreach (CrucibleEvidenceBeat b in beats)
        {
            if (!set.Contains(b.NodeId)) set.Add(b.NodeId);
        }
        return [.. set];
    }

    private static ImmutableArray<uint> AppendProvenance(ImmutableArray<uint>? existing, uint sleepNodeId)
    {
        if (existing is not { IsDefaultOrEmpty: false } arr) return [sleepNodeId];
        return arr.Contains(sleepNodeId) ? arr : arr.Add(sleepNodeId);
    }
}
