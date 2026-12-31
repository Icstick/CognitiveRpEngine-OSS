using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.ModelGateway.Tokenizers;
using CognitiveRp.SleepDirector.Nrem;

namespace CognitiveRp.SleepDirector.Rem;

public sealed record RemSynthesisOptions(
    int MaxHops = 3,
    int MaxNodesPerBatch = 32,
    int MaxTokensPerRun = 4096,
    bool PersistDrafts = true,
    int MaxPendingDraftsPerSession = 8);

public sealed record RemInsightDraft(
    string DraftKey,
    string CanonicalAudienceKey,
    int HopCount,
    ImmutableArray<string> SourceLogicalKeys,
    ImmutableArray<uint> EvidenceNodeIds,
    string HypothesisSummary,
    IfThenScriptRow? ProposedScriptRow,
    ApprovalStatus Approval);

public sealed record RemSynthesisResult(
    int PartitionsScanned,
    int NodesVisited,
    int TokensConsumed,
    IReadOnlyList<RemInsightDraft> Drafts,
    bool BudgetExhausted);

/// <summary>
/// Stage-3 REM Synthesizer:
/// Performs bounded (&lt;= 3-hop) graph traversal strictly inside each AudienceScope partition
/// to generate candidate insights / IfThenScriptRow drafts marked ApprovalStatus.PendingApproval.
/// </summary>
public sealed class RemInsightSynthesizer
{
    public const int HardMaxHops = 3;

    private readonly ITokenCounter _tokenCounter;

    public RemInsightSynthesizer(ITokenCounter? tokenCounter = null)
    {
        _tokenCounter = tokenCounter ?? FallbackTokenCounter.Instance;
    }

    public async Task<RemSynthesisResult> SynthesizeAsync(
        ICowRecordStore cowStore,
        ITimelineReadStore timelineStore,
        uint headNodeId,
        uint sleepNodeId,
        RemSynthesisOptions? options = null,
        CancellationToken ct = default,
        IModelGateway? gateway = null)
    {
        ArgumentNullException.ThrowIfNull(cowStore);
        ArgumentNullException.ThrowIfNull(timelineStore);

        options ??= new RemSynthesisOptions();
        int maxHops = Math.Clamp(options.MaxHops, 1, HardMaxHops);
        int maxNodes = Math.Max(1, options.MaxNodesPerBatch);
        int maxTokens = Math.Max(128, options.MaxTokensPerRun);

        var dagStore = cowStore as TimelineDagStore;
        IReadOnlyList<SparseEdge> edges = dagStore is not null ? dagStore.GetSparseEdges(headNodeId) : [];

        var visibleEsks = cowStore.GetVisible<SensoryEskRow>(headNodeId)
            .Where(e => !e.IsArchived && !(timelineStore.GetNode(e.BornNodeId)?.TaintedTurn ?? false))
            .ToList();
        var visibleFacts = cowStore.GetVisible<LifecycleFactRow>(headNodeId)
            .Where(f => !(timelineStore.GetNode(f.BornNodeId)?.TaintedTurn ?? false))
            .ToList();
        var existingScripts = cowStore.GetVisible<IfThenScriptRow>(headNodeId);

        // Backpressure guard: stop generating unreviewed drafts if session already hit pending cap
        int existingPending = existingScripts.Count(s => s.Approval == ApprovalStatus.PendingApproval);
        if (options.MaxPendingDraftsPerSession > 0 && existingPending >= options.MaxPendingDraftsPerSession)
        {
            return new RemSynthesisResult(
                PartitionsScanned: 0,
                NodesVisited: 0,
                TokensConsumed: 0,
                Drafts: [],
                BudgetExhausted: false);
        }

        int remainingDraftSlots = options.MaxPendingDraftsPerSession > 0
            ? Math.Max(0, options.MaxPendingDraftsPerSession - existingPending)
            : int.MaxValue;

        // Partition strictly by canonical AudienceScope
        var byAudience = new Dictionary<string, List<CowRecordHeader>>(StringComparer.Ordinal);
        foreach (SensoryEskRow esk in visibleEsks)
        {
            AddToPartition(byAudience, NremConsolidator.GetCanonicalAudienceKey(esk), esk);
        }
        foreach (LifecycleFactRow fact in visibleFacts)
        {
            AddToPartition(byAudience, NremConsolidator.GetCanonicalAudienceKey(fact), fact);
        }

        var drafts = new List<RemInsightDraft>();
        var llmCandidates = gateway is not null
            ? new List<(CowRecordHeader Start, CowRecordHeader End, List<string> Path, int Depth, string AudKey)>()
            : null;
        int nodesVisited = 0;
        int tokensConsumed = 0;
        bool budgetExhausted = false;

        foreach (string audKey in byAudience.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (nodesVisited >= maxNodes || tokensConsumed >= maxTokens || drafts.Count >= remainingDraftSlots)
            {
                budgetExhausted = nodesVisited >= maxNodes || tokensConsumed >= maxTokens;
                break;
            }

            List<CowRecordHeader> nodes = byAudience[audKey];
            if (nodes.Count < 2)
            {
                continue;
            }

            var nodeMap = new Dictionary<string, CowRecordHeader>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                nodeMap[n.LogicalKey] = n;
            }

            // Build intra-partition adjacency list ONLY (never crosses audience)
            var adj = BuildIntraPartitionAdjacency(nodes, nodeMap, edges);

            // Bounded <= 3-hop BFS from high-salience seeds (high arousal / unresolved conflict / facts)
            var seeds = nodes
                .OrderByDescending(GetSalienceScore)
                .ThenBy(n => n.BornNodeId)
                .ToList();

            var emittedSignatures = new HashSet<string>(StringComparer.Ordinal);

            foreach (CowRecordHeader seed in seeds)
            {
                if (nodesVisited >= maxNodes || tokensConsumed >= maxTokens || drafts.Count >= remainingDraftSlots)
                {
                    budgetExhausted = nodesVisited >= maxNodes || tokensConsumed >= maxTokens;
                    break;
                }

                var queue = new Queue<(string Key, int Depth, List<string> Path)>();
                var visited = new HashSet<string>(StringComparer.Ordinal) { seed.LogicalKey };
                queue.Enqueue((seed.LogicalKey, 0, [seed.LogicalKey]));

                while (queue.Count > 0)
                {
                    if (nodesVisited >= maxNodes || tokensConsumed >= maxTokens || drafts.Count >= remainingDraftSlots)
                    {
                        budgetExhausted = nodesVisited >= maxNodes || tokensConsumed >= maxTokens;
                        break;
                    }

                    (string curKey, int depth, List<string> path) = queue.Dequeue();
                    nodesVisited++;

                    if (depth >= 1 && depth <= maxHops)
                    {
                        CowRecordHeader endNode = nodeMap[curKey];
                        if (seed.RowId != endNode.RowId && ShouldEmitInsight(seed, endNode))
                        {
                            string sig = BuildCanonicalSignature(path);
                            if (emittedSignatures.Add(sig))
                            {
                                if (llmCandidates is not null)
                                {
                                    if (llmCandidates.Count < Math.Min(3, remainingDraftSlots))
                                    {
                                        llmCandidates.Add((seed, endNode, path, depth, audKey));
                                    }
                                    continue;
                                }

                                (RemInsightDraft? draft, int costTokens) = CreateDraft(
                                    seed, endNode, path, depth, audKey, sleepNodeId);
                                if (draft is not null)
                                {
                                    if (tokensConsumed + costTokens > maxTokens)
                                    {
                                        budgetExhausted = true;
                                        break;
                                    }

                                    tokensConsumed += costTokens;

                                    bool dupScript = draft.ProposedScriptRow is not null &&
                                        existingScripts.Any(s => string.Equals(s.LogicalKey, draft.ProposedScriptRow.LogicalKey, StringComparison.Ordinal));

                                    if (options.PersistDrafts && draft.ProposedScriptRow is not null && !dupScript)
                                    {
                                        uint assignedId = await cowStore.AppendAsync(draft.ProposedScriptRow, ct).ConfigureAwait(false);
                                        draft = draft with
                                        {
                                            ProposedScriptRow = draft.ProposedScriptRow with { RowId = assignedId }
                                        };
                                    }

                                    drafts.Add(draft);
                                }
                            }
                        }
                    }

                    if (depth >= maxHops)
                    {
                        continue;
                    }

                    if (adj.TryGetValue(curKey, out var neighbors))
                    {
                        foreach (string nextKey in neighbors)
                        {
                            if (visited.Add(nextKey))
                            {
                                var nextPath = new List<string>(path) { nextKey };
                                queue.Enqueue((nextKey, depth + 1, nextPath));
                            }
                        }
                    }
                }
            }
        }

        // Live gateway path: refine up to 3 top candidate pairs via a single bounded JSON call
        if (gateway is not null && llmCandidates is { Count: > 0 } && tokensConsumed < maxTokens)
        {
            var sb = new StringBuilder(512);
            for (int i = 0; i < llmCandidates.Count; i++)
            {
                var c = llmCandidates[i];
                sb.Append('[').Append(i).Append("] 线索A: ").Append(Truncate(SummarizeNodeCue(c.Start), 60))
                  .Append(" | 线索B: ").AppendLine(Truncate(SummarizeNodeCue(c.End), 60));
            }

            const string remPrompt = """
                你是角色的夜间 REM 反思提炼器。下面有几对同一语境下关联的记忆片段。
                只当某对线索确实能提炼出一条稳定、有价值、符合角色细腻克制性格的「若观察到…则倾向…」微行为习惯时，才输出草稿；
                若只是偶然水群/普通闲聊/无规律关联，请直接忽略并返回 {"drafts":[]}。
                严格只输出 JSON：
                {"drafts":[{"pairIndex":0,"ifCue":"<=24字可观察线索","thenState":"<=24字预期状态","bias":"<=28字具体微回应倾向"}]}
                """;

            string payload = sb.ToString();
            int promptEst = _tokenCounter.CountTokens(remPrompt) + _tokenCounter.CountTokens(payload);
            if (tokensConsumed + promptEst + 128 <= maxTokens)
            {
                try
                {
                    string raw = await gateway.InvokePreCortexRawJsonAsync(
                        new PreCortexPrompt(
                            SystemInstruction: remPrompt,
                            UserPayload: payload,
                            JsonSchemaName: "rem_if_then_drafts",
                            JsonSchemaDefinition: "{\"type\":\"object\",\"properties\":{\"drafts\":{\"type\":\"array\"}}}",
                            MaxTokens: Math.Min(512, Math.Max(128, maxTokens - tokensConsumed - promptEst))),
                        ct).ConfigureAwait(false);

                    tokensConsumed += promptEst + _tokenCounter.CountTokens(raw ?? string.Empty);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        string cleaned = StripJsonFence(raw);
                        using JsonDocument doc = JsonDocument.Parse(cleaned);
                        if (doc.RootElement.TryGetProperty("drafts", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in arr.EnumerateArray().Take(remainingDraftSlots))
                            {
                                if (item.ValueKind != JsonValueKind.Object) continue;
                                int idx = item.TryGetProperty("pairIndex", out var pi) && pi.TryGetInt32(out int v) ? v : 0;
                                if (idx < 0 || idx >= llmCandidates.Count) continue;
                                string ifCue = item.TryGetProperty("ifCue", out var ic) && ic.ValueKind == JsonValueKind.String ? (ic.GetString() ?? "").Trim() : "";
                                string thenSt = item.TryGetProperty("thenState", out var ts) && ts.ValueKind == JsonValueKind.String ? (ts.GetString() ?? "").Trim() : "";
                                string bias = item.TryGetProperty("bias", out var bs) && bs.ValueKind == JsonValueKind.String ? (bs.GetString() ?? "").Trim() : "";
                                if (ifCue.Length < 4 || bias.Length < 4) continue;

                                var c = llmCandidates[idx];
                                string ownerPov = ResolveOwnerPov(c.Start, c.End);
                                string scriptKey = $"if_then:h:{Blake3Hasher.HashHex16($"{c.AudKey}:{c.Start.LogicalKey}:{c.End.LogicalKey}")}";
                                bool dupScript = existingScripts.Any(s => string.Equals(s.LogicalKey, scriptKey, StringComparison.Ordinal));
                                if (dupScript) continue;

                                var evidenceNodes = ImmutableArray.CreateBuilder<uint>();
                                if (c.Start.BornNodeId > 0) evidenceNodes.Add(c.Start.BornNodeId);
                                if (c.End.BornNodeId > 0 && !evidenceNodes.Contains(c.End.BornNodeId)) evidenceNodes.Add(c.End.BornNodeId);
                                if (evidenceNodes.Count == 0) evidenceNodes.Add(sleepNodeId);

                                var scriptRow = new IfThenScriptRow(
                                    RowId: 0,
                                    LogicalKey: scriptKey,
                                    BornNodeId: sleepNodeId,
                                    RetiredAtNodeId: null,
                                    ProvenanceNodeIds: evidenceNodes.ToImmutable(),
                                    OwnerPov: ownerPov,
                                    TargetId: ResolveTargetId(c.AudKey, ownerPov),
                                    IfObservableCue: Truncate(ifCue, 28),
                                    ThenExpectedState: Truncate(string.IsNullOrEmpty(thenSt) ? ifCue : thenSt, 28),
                                    MicroResponseBias: Truncate(bias, 36),
                                    EvidenceNodeIds: evidenceNodes.ToImmutable(),
                                    Lifecycle: ScriptLifecycle.Candidate,
                                    Approval: ApprovalStatus.PendingApproval,
                                    ContradictionCount: 0);

                                if (options.PersistDrafts)
                                {
                                    uint assignedId = await cowStore.AppendAsync(scriptRow, ct).ConfigureAwait(false);
                                    scriptRow = scriptRow with { RowId = assignedId };
                                }

                                drafts.Add(new RemInsightDraft(
                                    DraftKey: scriptKey,
                                    CanonicalAudienceKey: c.AudKey,
                                    HopCount: c.Depth,
                                    SourceLogicalKeys: [.. c.Path],
                                    EvidenceNodeIds: evidenceNodes.ToImmutable(),
                                    HypothesisSummary: $"若出现「{scriptRow.IfObservableCue}」→「{scriptRow.MicroResponseBias}」",
                                    ProposedScriptRow: scriptRow,
                                    Approval: ApprovalStatus.PendingApproval));
                            }
                        }
                    }
                }
                catch
                {
                    // Never allow LLM synthesis parse/network failure to crash sleep cycle
                }
            }
            else
            {
                budgetExhausted = true;
            }
        }

        return new RemSynthesisResult(
            PartitionsScanned: byAudience.Count,
            NodesVisited: nodesVisited,
            TokensConsumed: tokensConsumed,
            Drafts: drafts,
            BudgetExhausted: budgetExhausted);
    }

    private static string StripJsonFence(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = s.IndexOf('\n');
            if (nl > 0) s = s[(nl + 1)..];
            int end = s.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) s = s[..end];
        }
        return s.Trim();
    }

    private (RemInsightDraft? Draft, int CostTokens) CreateDraft(
        CowRecordHeader start,
        CowRecordHeader end,
        List<string> path,
        int hopCount,
        string audienceKey,
        uint sleepNodeId)
    {
        string ownerPov = ResolveOwnerPov(start, end);
        string startCue = SummarizeNodeCue(start);
        string endCue = SummarizeNodeCue(end);
        if (string.IsNullOrWhiteSpace(startCue) || string.IsNullOrWhiteSpace(endCue))
        {
            return (null, 0);
        }

        string hypothesis = $"若出现「{Truncate(startCue, 20)}」，往往连带「{Truncate(endCue, 20)}」";
        int tokens = _tokenCounter.CountTokens(startCue) + _tokenCounter.CountTokens(endCue) + _tokenCounter.CountTokens(hypothesis);

        var evidenceNodes = ImmutableArray.CreateBuilder<uint>();
        foreach (string key in path)
        {
            if (key == start.LogicalKey && !evidenceNodes.Contains(start.BornNodeId)) evidenceNodes.Add(start.BornNodeId);
            if (key == end.LogicalKey && !evidenceNodes.Contains(end.BornNodeId)) evidenceNodes.Add(end.BornNodeId);
        }
        if (evidenceNodes.Count == 0) evidenceNodes.Add(sleepNodeId);

        string scriptKey = $"if_then:h:{Blake3Hasher.HashHex16($"{audienceKey}:{start.LogicalKey}:{end.LogicalKey}")}";
        var scriptRow = new IfThenScriptRow(
            RowId: 0,
            LogicalKey: scriptKey,
            BornNodeId: sleepNodeId,
            RetiredAtNodeId: null,
            ProvenanceNodeIds: evidenceNodes.ToImmutable(),
            OwnerPov: ownerPov,
            TargetId: ResolveTargetId(audienceKey, ownerPov),
            IfObservableCue: Truncate(startCue, 28),
            ThenExpectedState: Truncate(endCue, 28),
            MicroResponseBias: "先看动作与停顿再回应，不直接点破",
            EvidenceNodeIds: evidenceNodes.ToImmutable(),
            Lifecycle: ScriptLifecycle.Candidate,
            Approval: ApprovalStatus.PendingApproval,
            ContradictionCount: 0);

        var draft = new RemInsightDraft(
            DraftKey: scriptKey,
            CanonicalAudienceKey: audienceKey,
            HopCount: hopCount,
            SourceLogicalKeys: [.. path],
            EvidenceNodeIds: evidenceNodes.ToImmutable(),
            HypothesisSummary: hypothesis,
            ProposedScriptRow: scriptRow,
            Approval: ApprovalStatus.PendingApproval);

        return (draft, tokens);
    }

    private static Dictionary<string, List<string>> BuildIntraPartitionAdjacency(
        List<CowRecordHeader> nodes,
        Dictionary<string, CowRecordHeader> nodeMap,
        IReadOnlyList<SparseEdge> edges)
    {
        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Link(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.Ordinal)) return;
            if (!adj.TryGetValue(a, out var la))
            {
                la = [];
                adj[a] = la;
            }
            if (!la.Contains(b, StringComparer.Ordinal)) la.Add(b);
            if (!adj.TryGetValue(b, out var lb))
            {
                lb = [];
                adj[b] = lb;
            }
            if (!lb.Contains(a, StringComparer.Ordinal)) lb.Add(a);
        }

        // Explicit SparseEdges where BOTH endpoints reside inside the same audience partition
        foreach (SparseEdge e in edges)
        {
            if (nodeMap.ContainsKey(e.SourceKey) && nodeMap.ContainsKey(e.TargetKey))
            {
                Link(e.SourceKey, e.TargetKey);
            }
        }

        // Implicit intra-partition totem / entity links
        for (int i = 0; i < nodes.Count; i++)
        {
            for (int j = i + 1; j < nodes.Count; j++)
            {
                if (ShareTotemOrEntity(nodes[i], nodes[j]))
                {
                    Link(nodes[i].LogicalKey, nodes[j].LogicalKey);
                }
            }
        }

        return adj;
    }

    private static bool ShareTotemOrEntity(CowRecordHeader a, CowRecordHeader b)
    {
        if (a is SensoryEskRow ea && b is SensoryEskRow eb &&
            !ea.LinkedTotemIds.IsDefaultOrEmpty && !eb.LinkedTotemIds.IsDefaultOrEmpty)
        {
            foreach (string t in ea.LinkedTotemIds)
            {
                if (eb.LinkedTotemIds.Contains(t, StringComparer.Ordinal)) return true;
            }
        }

        if (a is LifecycleFactRow fa && b is LifecycleFactRow fb &&
            !fa.Entities.IsDefaultOrEmpty && !fb.Entities.IsDefaultOrEmpty)
        {
            foreach (string ent in fa.Entities)
            {
                if (fb.Entities.Contains(ent, StringComparer.Ordinal)) return true;
            }
        }

        if (a is SensoryEskRow es && b is LifecycleFactRow lf && !lf.Entities.IsDefaultOrEmpty)
        {
            foreach (string ent in lf.Entities)
            {
                if (!string.IsNullOrEmpty(ent) && es.MicroSceneEvidence.Contains(ent, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (b is SensoryEskRow es2 && a is LifecycleFactRow lf2 && !lf2.Entities.IsDefaultOrEmpty)
        {
            foreach (string ent in lf2.Entities)
            {
                if (!string.IsNullOrEmpty(ent) && es2.MicroSceneEvidence.Contains(ent, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ShouldEmitInsight(CowRecordHeader a, CowRecordHeader b)
    {
        float sal = GetSalienceScore(a) + GetSalienceScore(b);
        return sal >= 0.40f || a is SensoryEskRow || b is SensoryEskRow;
    }

    private static float GetSalienceScore(CowRecordHeader row) => row switch
    {
        SensoryEskRow esk => esk.ArousalNorm * 0.6f + esk.UnresolvedConflict * 0.4f + (esk.LinkedTotemIds.IsDefaultOrEmpty ? 0f : 0.25f),
        LifecycleFactRow lf => lf.Confidence * 0.5f + (lf.ContradictsKeys.IsDefaultOrEmpty ? 0f : 0.3f),
        _ => 0.2f
    };

    private static string ResolveOwnerPov(CowRecordHeader a, CowRecordHeader b)
    {
        if (a is SensoryEskRow ea) return ea.OwnerPov;
        if (a is LifecycleFactRow fa) return fa.OwnerPov;
        if (b is SensoryEskRow eb) return eb.OwnerPov;
        if (b is LifecycleFactRow fb) return fb.OwnerPov;
        return "assistant";
    }

    private static string ResolveTargetId(string audienceKey, string ownerPov)
    {
        foreach (string part in audienceKey.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!string.Equals(part, ownerPov, StringComparison.Ordinal) &&
                !string.Equals(part, "*", StringComparison.Ordinal))
            {
                return part;
            }
        }
        return "user";
    }

    private static string SummarizeNodeCue(CowRecordHeader row) => row switch
    {
        SensoryEskRow esk => !string.IsNullOrWhiteSpace(esk.MicroSceneEvidence)
            ? esk.MicroSceneEvidence
            : string.Join("、", esk.TactileCues.Concat(esk.AuditorySilenceCues).Take(2)),
        LifecycleFactRow lf => lf.FactText,
        _ => row.LogicalKey
    };

    private static string BuildCanonicalSignature(List<string> path)
    {
        if (path.Count == 0) return string.Empty;
        string first = path[0];
        string last = path[^1];
        return string.CompareOrdinal(first, last) <= 0 ? $"{first}->{last}" : $"{last}->{first}";
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen];

    private static void AddToPartition(
        Dictionary<string, List<CowRecordHeader>> map,
        string key,
        CowRecordHeader row)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(row);
    }
}
