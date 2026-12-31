using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Storage;

namespace CognitiveRp.SleepDirector.Nrem;

public sealed record NremConsolidationOptions(
    float ArchiveThreshold = NremConsolidator.DefaultArchiveThreshold,
    int MaxNodesPerBatch = 64,
    bool RetireSupersededFacts = true,
    float FactMergeSimilarityThreshold = 0.88f,
    double StaleFactDecayDays = 45.0);

public sealed record NremRetentionDecision(
    SensoryEskRow Row,
    string CanonicalAudienceKey,
    float ImportanceScore,
    float RecencyRetention,
    bool HasTotemOrStcRescue,
    float RetentionScore,
    bool Archived);

public sealed record NremColdAuditRecord(
    uint OriginalRowId,
    string OriginalLogicalKey,
    string ColdLogicalKey,
    string CanonicalAudienceKey,
    float RetentionScore,
    uint ArchivedAtNodeId,
    SensoryEskRow ArchivedSnapshot);

public sealed record NremConsolidationResult(
    int PartitionsProcessed,
    int RowsEvaluated,
    IReadOnlyList<SparseEdge> CreatedEdges,
    IReadOnlyList<NremRetentionDecision> RetentionDecisions,
    IReadOnlyList<NremColdAuditRecord> ArchivedRecords,
    IReadOnlyList<LifecycleFactRow> UpdatedFacts,
    bool BudgetExhausted);

/// <summary>
/// Stage-2 NREM Offline Consolidator:
/// 1. Strictly partitions rows by canonical AudienceScope equivalence class BEFORE any linking/merging.
/// 2. Links MemoryLACE Supersedes / Contradicts SparseEdges strictly inside each audience partition.
/// 3. Scores SensoryEskRow retention via S_retain(m) and archives rows below threshold into cold audit records.
/// </summary>
public sealed class NremConsolidator
{
    public const float DefaultArchiveThreshold = 0.30f;

    private static readonly string[] ContradictionNegationMarkers =
        ["不是", "并非", "其实", "没", "不曾", "从未", "假", "谎", "相反", "否认"];

    private static readonly string[] SupersedeTransitionMarkers =
        ["已经", "现在", "改为", "换了", "搬", "不再", "离职", "升", "拆", "修好", "痊愈"];

    public async Task<NremConsolidationResult> ConsolidateAsync(
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        uint headNodeId,
        uint sleepNodeId,
        double sleepWallTs,
        NremConsolidationOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cowStore);
        ArgumentNullException.ThrowIfNull(timelineStore);

        options ??= new NremConsolidationOptions();
        int batchLimit = Math.Max(1, options.MaxNodesPerBatch);

        var dagStore = cowStore as TimelineDagStore;
        IReadOnlyList<SparseEdge> existingEdges = dagStore is not null
            ? dagStore.GetSparseEdges(headNodeId)
            : [];
        var existingEdgeSet = new HashSet<(string Src, string Tgt, SparseEdgeKind Kind)>(
            existingEdges.Select(e => (e.SourceKey, e.TargetKey, e.Kind)));

        // Exclude rows born on tainted turns or already archived
        var visibleEsks = cowStore.GetVisible<SensoryEskRow>(headNodeId)
            .Where(r => !r.IsArchived && !IsBornOnTaintedNode(timelineStore, r.BornNodeId))
            .ToList();

        var visibleFacts = cowStore.GetVisible<LifecycleFactRow>(headNodeId)
            .Where(r => !IsBornOnTaintedNode(timelineStore, r.BornNodeId))
            .ToList();

        // STRICT AUDIENCE PARTITIONING BEFORE ANY LINKING OR CONSOLIDATION
        var eskPartitions = PartitionByCanonicalAudience(visibleEsks);
        var factPartitions = PartitionByCanonicalAudience(visibleFacts);

        var allAudienceKeys = eskPartitions.Keys
            .Union(factPartitions.Keys, StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var createdEdges = new List<SparseEdge>();
        var retentionDecisions = new List<NremRetentionDecision>();
        var archivedRecords = new List<NremColdAuditRecord>();
        var updatedFacts = new List<LifecycleFactRow>();

        int processedCount = 0;
        bool budgetExhausted = false;

        foreach (string audienceKey in allAudienceKeys)
        {
            ct.ThrowIfCancellationRequested();
            if (processedCount >= batchLimit)
            {
                budgetExhausted = true;
                break;
            }

            // 1. Intra-partition MemoryLACE Supersedes / Contradicts linking on LifecycleFactRow
            if (factPartitions.TryGetValue(audienceKey, out var partFacts) && partFacts.Count > 0)
            {
                var orderedFacts = partFacts
                    .OrderBy(f => f.BornNodeId)
                    .ThenBy(f => f.RowId)
                    .ToList();

                var supersededKeys = new HashSet<string>(StringComparer.Ordinal);
                var duplicateRetiredKeys = new HashSet<string>(StringComparer.Ordinal);
                var supportBoostByKey = new Dictionary<string, (int ExtraSupport, float MaxConf)>(StringComparer.Ordinal);

                for (int i = 0; i < orderedFacts.Count; i++)
                {
                    if (processedCount >= batchLimit)
                    {
                        budgetExhausted = true;
                        break;
                    }

                    LifecycleFactRow newer = orderedFacts[i];
                    processedCount++;

                    // Explicit SupersedesKey within same partition
                    if (!string.IsNullOrWhiteSpace(newer.SupersedesKey))
                    {
                        LifecycleFactRow? target = orderedFacts.FirstOrDefault(
                            f => string.Equals(f.LogicalKey, newer.SupersedesKey, StringComparison.Ordinal));
                        if (target is not null)
                        {
                            await TryEmitEdgeAsync(
                                dagStore, existingEdgeSet, createdEdges,
                                new SparseEdge(newer.LogicalKey, target.LogicalKey, SparseEdgeKind.Supersedes, 1.0f, sleepNodeId),
                                ct).ConfigureAwait(false);
                            supersededKeys.Add(target.LogicalKey);
                        }
                    }

                    // Explicit ContradictsKeys within same partition
                    if (!newer.ContradictsKeys.IsDefaultOrEmpty)
                    {
                        foreach (string cKey in newer.ContradictsKeys)
                        {
                            LifecycleFactRow? target = orderedFacts.FirstOrDefault(
                                f => string.Equals(f.LogicalKey, cKey, StringComparison.Ordinal));
                            if (target is not null)
                            {
                                await TryEmitEdgeAsync(
                                    dagStore, existingEdgeSet, createdEdges,
                                    new SparseEdge(newer.LogicalKey, target.LogicalKey, SparseEdgeKind.Contradicts, 0.95f, sleepNodeId),
                                    ct).ConfigureAwait(false);
                            }
                        }
                    }

                    // Pairwise inference STRICTLY inside the same audience partition
                    for (int j = 0; j < i; j++)
                    {
                        LifecycleFactRow older = orderedFacts[j];
                        if (duplicateRetiredKeys.Contains(older.LogicalKey))
                        {
                            continue;
                        }

                        // Near-duplicate semantic merge (same topic/entity or high 256d cosine >= threshold)
                        if (older.StateView == LifecycleStateView.Current &&
                            newer.StateView == LifecycleStateView.Current &&
                            ComputeHalfCosine(older.StaticSemVec256, newer.StaticSemVec256) >= options.FactMergeSimilarityThreshold)
                        {
                            duplicateRetiredKeys.Add(older.LogicalKey);
                            (int curExtra, float curMax) = supportBoostByKey.TryGetValue(newer.LogicalKey, out var prev)
                                ? prev
                                : (0, newer.Confidence);
                            supportBoostByKey[newer.LogicalKey] = (
                                curExtra + Math.Max(1, older.SupportCount),
                                Math.Min(1.0f, Math.Max(curMax, older.Confidence) + 0.03f));
                            continue;
                        }

                        if (!ShareTopicOrEntity(older, newer))
                        {
                            continue;
                        }

                        if (LooksContradictory(older.FactText, newer.FactText))
                        {
                            await TryEmitEdgeAsync(
                                dagStore, existingEdgeSet, createdEdges,
                                new SparseEdge(newer.LogicalKey, older.LogicalKey, SparseEdgeKind.Contradicts, 0.85f, sleepNodeId),
                                ct).ConfigureAwait(false);
                        }
                        else if (LooksSuperseding(older, newer))
                        {
                            await TryEmitEdgeAsync(
                                dagStore, existingEdgeSet, createdEdges,
                                new SparseEdge(newer.LogicalKey, older.LogicalKey, SparseEdgeKind.Supersedes, 0.90f, sleepNodeId),
                                ct).ConfigureAwait(false);
                            supersededKeys.Add(older.LogicalKey);
                        }
                    }
                }

                // Retire merged near-duplicate older facts and reinforce surviving facts
                foreach (string dupKey in duplicateRetiredKeys)
                {
                    await cowStore.RetireAsync(dupKey, sleepNodeId, ct).ConfigureAwait(false);
                }

                foreach (LifecycleFactRow fact in orderedFacts)
                {
                    if (duplicateRetiredKeys.Contains(fact.LogicalKey) || supersededKeys.Contains(fact.LogicalKey))
                    {
                        continue;
                    }

                    if (supportBoostByKey.TryGetValue(fact.LogicalKey, out var boost))
                    {
                        await cowStore.RetireAsync(fact.LogicalKey, sleepNodeId, ct).ConfigureAwait(false);
                        var reinforced = fact with
                        {
                            RowId = 0,
                            BornNodeId = sleepNodeId,
                            RetiredAtNodeId = null,
                            SupportCount = fact.SupportCount + boost.ExtraSupport,
                            Confidence = boost.MaxConf,
                            ProvenanceNodeIds = AppendProvenance(fact.ProvenanceNodeIds, sleepNodeId)
                        };
                        uint assignedId = await cowStore.AppendAsync(reinforced, ct).ConfigureAwait(false);
                        updatedFacts.Add(reinforced with { RowId = assignedId });
                        continue;
                    }

                    // Stale low-support fact confidence decay / historical transition
                    if (fact.StateView == LifecycleStateView.Current && fact.SupportCount <= 1)
                    {
                        double bornTs = timelineStore.GetNode(fact.BornNodeId)?.WallTs ?? sleepWallTs;
                        double ageDays = Math.Max(0.0, sleepWallTs - bornTs) / 86400.0;
                        bool stale = (ageDays >= options.StaleFactDecayDays && fact.Confidence < 0.75f) ||
                                     (ageDays >= Math.Max(14.0, options.StaleFactDecayDays * 0.5) && fact.Confidence < 0.55f);
                        if (stale)
                        {
                            float nextConf = MathF.Round(fact.Confidence * 0.85f, 3);
                            LifecycleStateView nextView = nextConf < 0.45f
                                ? LifecycleStateView.Historical
                                : LifecycleStateView.Current;
                            await cowStore.RetireAsync(fact.LogicalKey, sleepNodeId, ct).ConfigureAwait(false);
                            var decayed = fact with
                            {
                                RowId = 0,
                                BornNodeId = sleepNodeId,
                                RetiredAtNodeId = null,
                                Confidence = nextConf,
                                StateView = nextView,
                                ProvenanceNodeIds = AppendProvenance(fact.ProvenanceNodeIds, sleepNodeId)
                            };
                            uint assignedId = await cowStore.AppendAsync(decayed, ct).ConfigureAwait(false);
                            updatedFacts.Add(decayed with { RowId = assignedId });
                        }
                    }
                }

                if (options.RetireSupersededFacts && supersededKeys.Count > 0)
                {
                    foreach (LifecycleFactRow oldFact in orderedFacts)
                    {
                        if (!supersededKeys.Contains(oldFact.LogicalKey) ||
                            duplicateRetiredKeys.Contains(oldFact.LogicalKey) ||
                            oldFact.StateView == LifecycleStateView.Historical)
                        {
                            continue;
                        }

                        await cowStore.RetireAsync(oldFact.LogicalKey, sleepNodeId, ct).ConfigureAwait(false);
                        var historical = oldFact with
                        {
                            RowId = 0,
                            BornNodeId = sleepNodeId,
                            RetiredAtNodeId = null,
                            StateView = LifecycleStateView.Historical,
                            ProvenanceNodeIds = AppendProvenance(oldFact.ProvenanceNodeIds, sleepNodeId)
                        };
                        uint assignedId = await cowStore.AppendAsync(historical, ct).ConfigureAwait(false);
                        updatedFacts.Add(historical with { RowId = assignedId });
                    }
                }
            }

            if (budgetExhausted) break;

            // 2. Retention Scoring & Cold Archiving on SensoryEskRow inside this partition
            if (eskPartitions.TryGetValue(audienceKey, out var partEsks))
            {
                foreach (SensoryEskRow esk in partEsks.OrderBy(e => e.BornNodeId).ThenBy(e => e.RowId))
                {
                    ct.ThrowIfCancellationRequested();
                    if (processedCount >= batchLimit)
                    {
                        budgetExhausted = true;
                        break;
                    }
                    processedCount++;

                    double bornWallTs = timelineStore.GetNode(esk.BornNodeId)?.WallTs ?? sleepWallTs;
                    double elapsedSeconds = Math.Max(0.0, sleepWallTs - bornWallTs);

                    RetentionBreakdown breakdown = ComputeRetentionBreakdown(esk, elapsedSeconds);
                    bool shouldArchive = esk.DecayTier != MemoryDecayTier.CoreFact &&
                                         breakdown.RetentionScore < options.ArchiveThreshold;

                    retentionDecisions.Add(new NremRetentionDecision(
                        Row: esk,
                        CanonicalAudienceKey: audienceKey,
                        ImportanceScore: breakdown.ImportanceScore,
                        RecencyRetention: breakdown.RecencyRetention,
                        HasTotemOrStcRescue: breakdown.HasTotemOrStcRescue,
                        RetentionScore: breakdown.RetentionScore,
                        Archived: shouldArchive));

                    if (shouldArchive)
                    {
                        // Remove from hot index (VisibleRowBitmap)
                        await cowStore.RetireAsync(esk.LogicalKey, sleepNodeId, ct).ConfigureAwait(false);

                        // Preserve immutable cold audit record with IsArchived = true & RetiredAtNodeId = sleepNodeId
                        string coldKey = $"{esk.LogicalKey}:cold:{sleepNodeId}";
                        var coldSnapshot = esk with
                        {
                            RowId = 0,
                            LogicalKey = coldKey,
                            BornNodeId = sleepNodeId,
                            RetiredAtNodeId = sleepNodeId,
                            IsArchived = true,
                            ProvenanceNodeIds = AppendProvenance(esk.ProvenanceNodeIds, sleepNodeId)
                        };
                        uint coldRowId = await cowStore.AppendAsync(coldSnapshot, ct).ConfigureAwait(false);
                        coldSnapshot = coldSnapshot with { RowId = coldRowId };

                        archivedRecords.Add(new NremColdAuditRecord(
                            OriginalRowId: esk.RowId,
                            OriginalLogicalKey: esk.LogicalKey,
                            ColdLogicalKey: coldKey,
                            CanonicalAudienceKey: audienceKey,
                            RetentionScore: breakdown.RetentionScore,
                            ArchivedAtNodeId: sleepNodeId,
                            ArchivedSnapshot: coldSnapshot));
                    }
                }
            }
        }

        return new NremConsolidationResult(
            PartitionsProcessed: allAudienceKeys.Count,
            RowsEvaluated: processedCount,
            CreatedEdges: createdEdges,
            RetentionDecisions: retentionDecisions,
            ArchivedRecords: archivedRecords,
            UpdatedFacts: updatedFacts,
            BudgetExhausted: budgetExhausted);
    }

    public readonly record struct RetentionBreakdown(
        float ImportanceScore,
        float RecencyRetention,
        bool HasTotemOrStcRescue,
        float RetentionScore);

    private static float ComputeHalfCosine(ImmutableArray<Half> a, ImmutableArray<Half> b)
    {
        if (a.IsDefaultOrEmpty || b.IsDefaultOrEmpty || a.Length != b.Length)
        {
            return 0f;
        }
        double dot = 0.0, na = 0.0, nb = 0.0;
        for (int i = 0; i < a.Length; i++)
        {
            double va = (double)a[i];
            double vb = (double)b[i];
            dot += va * vb;
            na += va * va;
            nb += vb * vb;
        }
        double denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom > 1e-8 ? (float)(dot / denom) : 0f;
    }

    /// <summary>
    /// Computes S_retain(m) = 0.65 * (I(m)/100) + 0.35 * R(m, t_sleep) + 0.20 * I[is_totem_anchor(m) or B_STC(m) > 0].
    /// </summary>
    public static RetentionBreakdown ComputeRetentionBreakdown(
        SensoryEskRow row,
        double elapsedSeconds,
        float? importanceOverride = null)
    {
        float importance = importanceOverride ?? ComputeImportanceScore(row);
        float recency = (float)StateModulationMath.ComputeRecencyRetention(
            elapsedSeconds, row.DecayTier, row.ArousalNorm, row.StcRescueBoost);
        bool hasRescue = (!row.LinkedTotemIds.IsDefaultOrEmpty && row.LinkedTotemIds.Length > 0) ||
                         row.StcRescueBoost > 0f;

        float score = 0.65f * (importance / 100.0f) +
                      0.35f * recency +
                      (hasRescue ? 0.20f : 0.0f);

        return new RetentionBreakdown(importance, recency, hasRescue, score);
    }

    public static float ComputeImportanceScore(SensoryEskRow row)
    {
        float tierBase = row.DecayTier switch
        {
            MemoryDecayTier.CoreFact => 100f,
            MemoryDecayTier.Milestone => 75f,
            MemoryDecayTier.Episodic => 35f,
            MemoryDecayTier.ChitChat => 15f,
            _ => 35f
        };

        float dynamicBoost = Math.Clamp(row.ArousalNorm, 0f, 1f) * 35f +
                             Math.Clamp(row.UnresolvedConflict, 0f, 1f) * 25f +
                             (!string.IsNullOrWhiteSpace(row.VerbatimQuote) ? 8f : 0f);

        return Math.Clamp(tierBase + dynamicBoost, 0f, 100f);
    }

    public static string GetCanonicalAudienceKey(CowRecordHeader row)
    {
        ImmutableArray<string> aud = PovFirewall.GetEffectiveAudience(row);
        if (aud.IsDefaultOrEmpty)
        {
            return string.Empty;
        }
        return string.Join("|", aud.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
    }

    private static Dictionary<string, List<TRow>> PartitionByCanonicalAudience<TRow>(IEnumerable<TRow> rows)
        where TRow : CowRecordHeader
    {
        var map = new Dictionary<string, List<TRow>>(StringComparer.Ordinal);
        foreach (TRow row in rows)
        {
            string key = GetCanonicalAudienceKey(row);
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add(row);
        }
        return map;
    }

    private static bool IsBornOnTaintedNode(ITimelineReadStore timelineStore, uint bornNodeId)
    {
        TimelineNode? node = timelineStore.GetNode(bornNodeId);
        return node is not null && node.TaintedTurn;
    }

    private static async Task TryEmitEdgeAsync(
        TimelineDagStore? dagStore,
        HashSet<(string Src, string Tgt, SparseEdgeKind Kind)> seen,
        List<SparseEdge> created,
        SparseEdge edge,
        CancellationToken ct)
    {
        var tuple = (edge.SourceKey, edge.TargetKey, edge.Kind);
        if (!seen.Add(tuple))
        {
            return;
        }

        if (dagStore is not null)
        {
            await dagStore.AddSparseEdgeAsync(edge, ct).ConfigureAwait(false);
        }
        created.Add(edge);
    }

    private static bool ShareTopicOrEntity(LifecycleFactRow older, LifecycleFactRow newer)
    {
        if (!older.Entities.IsDefaultOrEmpty && !newer.Entities.IsDefaultOrEmpty)
        {
            foreach (string e in older.Entities)
            {
                if (newer.Entities.Contains(e, StringComparer.Ordinal))
                {
                    return true;
                }
            }
        }

        if (!older.StaticSemVec256.IsDefaultOrEmpty && !newer.StaticSemVec256.IsDefaultOrEmpty &&
            older.StaticSemVec256.Length == StaticTextEmbedder.EmbeddingDim &&
            newer.StaticSemVec256.Length == StaticTextEmbedder.EmbeddingDim)
        {
            Span<float> a = stackalloc float[StaticTextEmbedder.EmbeddingDim];
            Span<float> b = stackalloc float[StaticTextEmbedder.EmbeddingDim];
            for (int i = 0; i < StaticTextEmbedder.EmbeddingDim; i++)
            {
                a[i] = (float)older.StaticSemVec256[i];
                b[i] = (float)newer.StaticSemVec256[i];
            }
            if (SimdVectorMath.CosineSimilarity(a, b) >= 0.72f)
            {
                return true;
            }
        }

        return CountSharedBigrams(older.FactText, newer.FactText) >= 2;
    }

    private static bool LooksContradictory(string olderText, string newerText)
    {
        bool oldNeg = ContradictionNegationMarkers.Any(m => olderText.Contains(m, StringComparison.Ordinal));
        bool newNeg = ContradictionNegationMarkers.Any(m => newerText.Contains(m, StringComparison.Ordinal));
        return oldNeg != newNeg;
    }

    private static bool LooksSuperseding(LifecycleFactRow older, LifecycleFactRow newer)
    {
        if (SupersedeTransitionMarkers.Any(m => newer.FactText.Contains(m, StringComparison.Ordinal)))
        {
            return true;
        }
        return newer.BornNodeId > older.BornNodeId && newer.Confidence >= older.Confidence &&
               !older.Entities.IsDefaultOrEmpty && !newer.Entities.IsDefaultOrEmpty &&
               older.Entities.Intersect(newer.Entities, StringComparer.Ordinal).Any();
    }

    private static int CountSharedBigrams(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || a.Length < 2 || b.Length < 2)
        {
            return 0;
        }

        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < a.Length - 1; i++)
        {
            if (!char.IsWhiteSpace(a[i]) && !char.IsWhiteSpace(a[i + 1]) &&
                !char.IsPunctuation(a[i]) && !char.IsPunctuation(a[i + 1]))
            {
                setA.Add(a.Substring(i, 2));
            }
        }

        int shared = 0;
        var counted = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < b.Length - 1; i++)
        {
            string bg = b.Substring(i, 2);
            if (setA.Contains(bg) && counted.Add(bg))
            {
                shared++;
            }
        }
        return shared;
    }

    private static ImmutableArray<uint> AppendProvenance(ImmutableArray<uint> existing, uint nodeId)
    {
        if (existing.IsDefaultOrEmpty) return [nodeId];
        return existing.Contains(nodeId) ? existing : existing.Add(nodeId);
    }
}
