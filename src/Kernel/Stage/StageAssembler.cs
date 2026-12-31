using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Retrieval;

namespace CognitiveRp.Kernel.Stage;

public sealed record StageAssemblyInput(
    string SessionId,
    string ActorId,
    string? ActiveLoraAdapterId,
    EngineMode Mode,
    bool IsNoLoraEnsemble,
    string Tier0aWorldBytes,
    string Tier0bActorBytes,
    string Tier1aEpochLedgerBytes,
    ImmutableArray<CanonicalMessage> Tier1bHistory,
    string CurrentUserText,
    string? CommitmentAnchor = null,
    string? SpatiotemporalAnchor = null,
    string? SpatialPropMicroAnchor = null,
    string? WhisperOrCompanionStateCue = null,
    string? PrivateThoughtEcho = null,
    IReadOnlyList<DyadicBeliefFrameRow>? DyadicBeliefs = null,
    uint HeadNodeId = 0,
    ProspectiveLedgerRow? DueZeigarnikItem = null,
    IReadOnlyList<string>? ApprovedTaboosAndAirLessons = null,
    IReadOnlyList<RetrievedEvidenceItem>? RetrievedMemories = null,
    IReadOnlyList<SharedTotemRow>? HitTotems = null,
    IReadOnlyList<IfThenScriptRow>? ActiveIfThenScripts = null,
    IReadOnlyList<string>? ReroutedLoreEntries = null,
    UserOverrides? Overrides = null,
    bool IsOwner = false,
    string[]? ImageUrls = null,
    int? CustomWMax = null,
    int? CustomEvictionBlockN = null,
    int? MaxTier1aEpochBlocks = null);

public sealed record StageAssemblyResult(
    StagePayload Payload,
    string FullStageHash,
    int Tier2TokenCount,
    int Tier2BudgetLimit,
    bool BoundarySentinelVerified,
    bool ShadowWarmupTriggered,
    StagePayload? ShadowWarmupPayload,
    string? NewEpochLedgerEntry,
    ImmutableArray<CanonicalMessage> TrimmedHistoryAfterRollover,
    int EvictedMessageCount = 0);

public sealed class StageAssembler
{
    public const int StandardTier2MaxTokens = 1000;
    public const int EnsembleTier2MaxTokens = 1350;

    public const int P0BudgetTokens = 280;
    public const int P0bBudgetTokens = 350;
    public const int P1BudgetTokens = 130;
    public const int P2BudgetTokens = 300;
    public const int P3BudgetTokens = 100;
    public const int P4BudgetTokens = 250;

    public const int DefaultWMax = 48;
    public const int DefaultEvictionBlockN = 16;
    public const int CompanionEvictionBlockN = 12;

    public const string PrimarySentinel = "<|stage_context|>\n";
    public const string FallbackSentinel = "---\n";

    private static readonly string[] CandidateSentinels =
    [
        "<|stage_context|>\n",
        "\u241E<|stage_context|>\n",
        "---\n",
        "\n<|stage_context|>\n"
    ];

    private readonly ITokenCounter _tokenCounter;
    private readonly ConcurrentDictionary<string, int> _lastHistoryCountByKey = new(StringComparer.Ordinal);

    public StageAssembler(ITokenCounter? tokenCounter = null)
    {
        _tokenCounter = tokenCounter ?? new ConservativeCharTokenCounter();
    }

    public StageAssemblyResult Assemble(StageAssemblyInput input)
    {
        int wMax = input.CustomWMax is { } cw ? Math.Clamp(cw, 16, 512) : DefaultWMax;
        int defaultBlock = input.Mode == EngineMode.Companion ? CompanionEvictionBlockN : DefaultEvictionBlockN;
        int nBlock = input.CustomEvictionBlockN is { } cb
            ? Math.Clamp(cb, 4, Math.Max(4, wMax / 2))
            : (input.CustomWMax.HasValue ? Math.Clamp(wMax / 5, 8, Math.Max(8, wMax / 2)) : defaultBlock);

        ImmutableArray<CanonicalMessage> history = input.Tier1bHistory.IsDefault
            ? ImmutableArray<CanonicalMessage>.Empty
            : input.Tier1bHistory;

        string tier1a = input.Tier1aEpochLedgerBytes ?? string.Empty;
        string? newEpochEntry = null;
        bool shadowWarmupTriggered = false;
        StagePayload? shadowWarmupPayload = null;
        string stateKey = $"{input.SessionId}:{input.ActorId}";
        int prevHistoryCount = _lastHistoryCountByKey.TryGetValue(stateKey, out int prevCount) ? prevCount : -1;

        // Check rollover at W_max -> evict oldest N turns monotonically into Tier-1a (handles multi-block rehydration)
        int evictedTotal = 0;
        if (history.Length >= wMax)
        {
            var newEntries = new List<string>();
            while (history.Length >= wMax)
            {
                var evicted = history.Take(nBlock);
                string entry = BuildEpochLedgerEntry(evicted);
                newEntries.Add(entry);
                tier1a = AppendMonotonicEpoch(tier1a, entry);
                history = [.. history.Skip(nBlock)];
                evictedTotal += nBlock;
            }
            newEpochEntry = string.Join("\n", newEntries);
        }
        else if (history.Length == wMax - 1 ||
                 (history.Length == wMax - 2 && prevHistoryCount != wMax - 3))
        {
            // P1-SPEC-05: Trigger Shadow Warmup at Tier1bHistory.Count == W_max - 1 (or W_max - 2 when stepping by 2-message turns)
            shadowWarmupTriggered = true;
            var candidateEvicted = history.Take(nBlock);
            string shadowEntry = BuildEpochLedgerEntry(candidateEvicted);
            string shadowTier1a = AppendMonotonicEpoch(tier1a, shadowEntry);
            if (input.MaxTier1aEpochBlocks is { } shadowMaxBlocks)
            {
                shadowTier1a = TrimTier1aEpochLines(shadowTier1a, shadowMaxBlocks, out _);
            }
            var shadowHistory = history.Skip(nBlock).ToImmutableArray();
            string shadowUser = EnsureDoubleNewlineTail(input.CurrentUserText);

            shadowWarmupPayload = new StagePayload(
                Tier0aWorldBytes: input.Tier0aWorldBytes,
                Tier0bActorBytes: input.IsNoLoraEnsemble ? null : input.Tier0bActorBytes,
                Tier1aEpochLedgerBytes: shadowTier1a,
                Tier1bHistory: shadowHistory,
                CurrentUserPureMessage: new CanonicalMessage("user", shadowUser),
                Tier2EphemeralTailStage: PrimarySentinel,
                PinSlotKey: $"{input.SessionId}:{input.ActorId}:{input.ActiveLoraAdapterId ?? "base"}",
                ActiveLoraAdapterId: input.ActiveLoraAdapterId,
                Mode: input.Mode,
                EpochShadowSummaryBytes: null);
        }

        if (input.MaxTier1aEpochBlocks is { } maxBlocks)
        {
            tier1a = TrimTier1aEpochLines(tier1a, maxBlocks, out bool trimmed);
            if (trimmed)
            {
                newEpochEntry ??= "[trimmed]";
            }
        }

        _lastHistoryCountByKey[stateKey] = history.Length;

        // User(T) ends with "\n\n" BPE boundary guard
        string userPureContent = EnsureDoubleNewlineTail(input.CurrentUserText);
        var userPureMsg = new CanonicalMessage("user", userPureContent);

        // Tier-0 topology routing: No-LoRA ensemble moves Tier0b into Tier-2 P0b
        string? tier0b = input.IsNoLoraEnsemble ? null : input.Tier0bActorBytes;
        int tier2Budget = input.IsNoLoraEnsemble ? EnsembleTier2MaxTokens : StandardTier2MaxTokens;

        // Build Tier-2 with strict priority budgets & P0 CommitmentAnchor pinned FIRST
        string tier2Body = BuildTier2Body(input, tier2Budget);
        string sentinel = SelectNonMergingSentinel(userPureContent, tier2Body);
        string tier2Stage = sentinel + tier2Body;

        // Verify sentinel against ITokenCounter.AssertNoBoundaryMerge
        bool boundaryOk = _tokenCounter.AssertNoBoundaryMerge(userPureContent, tier2Stage);

        // Trim Tier-2 tail if total exceeds tier2Budget (never truncating P0 CommitmentAnchor)
        int tier2Tokens = _tokenCounter.CountTokens(tier2Stage);
        if (tier2Tokens > tier2Budget)
        {
            tier2Stage = TrimTier2PreservingAnchor(sentinel, input, tier2Budget);
            tier2Tokens = _tokenCounter.CountTokens(tier2Stage);
            boundaryOk = _tokenCounter.AssertNoBoundaryMerge(userPureContent, tier2Stage);
        }

        string pinSlotKey = $"{input.SessionId}:{input.ActorId}:{input.ActiveLoraAdapterId ?? "base"}";
        var payload = new StagePayload(
            Tier0aWorldBytes: input.Tier0aWorldBytes,
            Tier0bActorBytes: tier0b,
            Tier1aEpochLedgerBytes: tier1a,
            Tier1bHistory: history,
            CurrentUserPureMessage: userPureMsg,
            Tier2EphemeralTailStage: tier2Stage,
            PinSlotKey: pinSlotKey,
            ActiveLoraAdapterId: input.ActiveLoraAdapterId,
            Mode: input.Mode,
            EpochShadowSummaryBytes: null,
            IsOwner: input.IsOwner,
            ImageUrls: input.ImageUrls);

        string fullHash = ComputeFullStageHash(payload);

        return new StageAssemblyResult(
            Payload: payload,
            FullStageHash: fullHash,
            Tier2TokenCount: tier2Tokens,
            Tier2BudgetLimit: tier2Budget,
            BoundarySentinelVerified: boundaryOk,
            ShadowWarmupTriggered: shadowWarmupTriggered,
            ShadowWarmupPayload: shadowWarmupPayload,
            NewEpochLedgerEntry: newEpochEntry,
            TrimmedHistoryAfterRollover: history,
            EvictedMessageCount: evictedTotal);
    }

    public async Task<StageAssemblyResult> AssembleAndWarmupAsync(
        StageAssemblyInput input,
        IModelGateway? gateway,
        CancellationToken ct = default)
    {
        StageAssemblyResult result = Assemble(input);
        if (result.ShadowWarmupTriggered && result.ShadowWarmupPayload is not null && gateway is not null)
        {
            await gateway.WarmUpStagePrefixAsync(result.ShadowWarmupPayload, ct).ConfigureAwait(false);
        }
        return result;
    }

    public static string ComputeFullStageHash(StagePayload payload)
    {
        var sb = new StringBuilder(4096);
        sb.Append(payload.Tier0aWorldBytes).Append('\0');
        sb.Append(payload.Tier0bActorBytes ?? string.Empty).Append('\0');
        sb.Append(payload.Tier1aEpochLedgerBytes).Append('\0');
        foreach (CanonicalMessage msg in payload.Tier1bHistory)
        {
            sb.Append(msg.Role).Append(':').Append(msg.ActorName ?? string.Empty).Append(':').Append(msg.Content).Append('\0');
        }
        sb.Append(payload.CurrentUserPureMessage.Content).Append('\0');
        sb.Append(payload.Tier2EphemeralTailStage);
        return Blake3Hasher.HashHex(sb.ToString());
    }

    private string BuildTier2Body(StageAssemblyInput input, int totalBudget)
    {
        var sections = new List<string>();

        // P0 (<= 220t): CommitmentAnchor pinned FIRST (never truncated), then spatiotemporal, spatial/prop, whisper/state, DirectorSlip
        string p0 = BuildP0Section(input, P0BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p0)) sections.Add(p0);

        // P0b (<= 350t): Only in No-LoRA ensemble
        if (input.IsNoLoraEnsemble && !string.IsNullOrWhiteSpace(input.Tier0bActorBytes))
        {
            string p0b = FitBudget($"[P0b 角色卡]\n{input.Tier0bActorBytes}", P0bBudgetTokens);
            if (!string.IsNullOrWhiteSpace(p0b)) sections.Add(p0b);
        }

        // P1 (<= 130t): Unclosed private_thought echo + PretendUnaware Stanislavski lock + <=1 due Zeigarnik + approved taboos/air_lessons
        string p1 = BuildP1Section(input, P1BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p1)) sections.Add(p1);

        // P2 (<= 300t): Working Echo + Collapse Flashback + POV-filtered ESKs & A-TMA facts
        string p2 = BuildP2Section(input, P2BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p2)) sections.Add(p2);

        // P3 (<= 100t): Hit SharedTotem (<=1) + IfThenScript (<=2)
        string p3 = BuildP3Section(input, P3BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p3)) sections.Add(p3);

        // P4 (<= 250t): Rerouted Lorebook entries
        string p4 = BuildP4Section(input, P4BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p4)) sections.Add(p4);

        return string.Join("\n", sections);
    }

    private string BuildP0Section(StageAssemblyInput input, int budget)
    {
        var lines = new List<string>();
        int used = 0;

        // Hard CommitmentAnchor MUST be pinned FIRST and NEVER truncated
        if (!string.IsNullOrWhiteSpace(input.CommitmentAnchor))
        {
            string anchorLine = $"[硬底线(Commitment)] {input.CommitmentAnchor.Trim()}";
            lines.Add(anchorLine);
            used += _tokenCounter.CountTokens(anchorLine);
        }

        void TryAddLine(string? content, string prefix = "")
        {
            if (string.IsNullOrWhiteSpace(content)) return;
            string line = string.IsNullOrEmpty(prefix) ? content.Trim() : $"{prefix}{content.Trim()}";
            int t = _tokenCounter.CountTokens(line);
            if (used + t <= budget)
            {
                lines.Add(line);
                used += t;
            }
        }

        TryAddLine(input.SpatiotemporalAnchor, "[时空] ");
        TryAddLine(input.SpatialPropMicroAnchor, "[空间/道具] ");
        if (!string.IsNullOrWhiteSpace(input.WhisperOrCompanionStateCue))
        {
            foreach (string subLine in input.WhisperOrCompanionStateCue.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                TryAddLine(subLine);
            }
        }
        TryAddLine(input.Overrides?.DirectorSlip, "[导演手记] ");

        return string.Join("\n", lines);
    }

    private string BuildP1Section(StageAssemblyInput input, int budget)
    {
        var lines = new List<string>();
        int used = 0;

        void TryAddLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            int t = _tokenCounter.CountTokens(line);
            if (used + t <= budget)
            {
                lines.Add(line);
                used += t;
            }
        }

        if (!string.IsNullOrWhiteSpace(input.PrivateThoughtEcho))
        {
            TryAddLine($"[未闭合心声] {input.PrivateThoughtEcho.Trim()}");
        }

        if (input.DyadicBeliefs is { Count: > 0 })
        {
            foreach (string lockLine in PovFirewall.RenderPretendUnawareLocks(input.DyadicBeliefs, input.ActorId))
            {
                TryAddLine(lockLine);
            }
        }

        if (input.DueZeigarnikItem is { } z)
        {
            TryAddLine($"[未尽事项({z.EntryKind})] {z.Content}");
        }

        if (input.ApprovedTaboosAndAirLessons is { Count: > 0 })
        {
            foreach (string rule in input.ApprovedTaboosAndAirLessons)
            {
                TryAddLine($"[分寸] {rule}");
            }
        }

        return string.Join("\n", lines);
    }

    private string BuildP2Section(StageAssemblyInput input, int budget)
    {
        if (input.RetrievedMemories is null || input.RetrievedMemories.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        int used = 0;
        var muted = input.Overrides is { MutedKeys.IsDefaultOrEmpty: false }
            ? input.Overrides.MutedKeys.ToHashSet(StringComparer.Ordinal)
            : null;

        foreach (RetrievedEvidenceItem item in input.RetrievedMemories)
        {
            if (muted is not null && muted.Contains(item.LogicalKey))
            {
                continue;
            }

            string tag = item.IsCollapseFlashback
                ? "[闪回]"
                : item.IsWorkingEcho
                    ? "[余韵]"
                    : item.StateView is { } sv
                        ? $"[事实:{sv}]"
                        : "[记忆]";

            string line = $"{tag} {item.SummaryText}";
            int t = _tokenCounter.CountTokens(line);
            if (used + t <= budget)
            {
                lines.Add(line);
                used += t;
            }
        }

        return string.Join("\n", lines);
    }

    private string BuildP3Section(StageAssemblyInput input, int budget)
    {
        var lines = new List<string>();
        int used = 0;

        if (input.HitTotems is { Count: > 0 })
        {
            SharedTotemRow totem = input.HitTotems[0];
            string line = $"[信物:{totem.Label}] {totem.UnspokenMeaning}";
            int t = _tokenCounter.CountTokens(line);
            if (used + t <= budget)
            {
                lines.Add(line);
                used += t;
            }
        }

        if (input.ActiveIfThenScripts is { Count: > 0 })
        {
            int added = 0;
            foreach (IfThenScriptRow sc in input.ActiveIfThenScripts)
            {
                if (sc.Approval != ApprovalStatus.Approved || sc.Lifecycle != ScriptLifecycle.Promoted) continue;
                if (added >= 2) break;
                string line = $"[习惯] 若{sc.IfObservableCue} -> {sc.MicroResponseBias}";
                int t = _tokenCounter.CountTokens(line);
                if (used + t <= budget)
                {
                    lines.Add(line);
                    used += t;
                    added++;
                }
            }
        }

        return string.Join("\n", lines);
    }

    private string BuildP4Section(StageAssemblyInput input, int budget)
    {
        if (input.ReroutedLoreEntries is null || input.ReroutedLoreEntries.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        int used = 0;
        foreach (string lore in input.ReroutedLoreEntries)
        {
            if (string.IsNullOrWhiteSpace(lore)) continue;
            string line = $"[设定] {lore.Trim()}";
            int t = _tokenCounter.CountTokens(line);
            if (used + t <= budget)
            {
                lines.Add(line);
                used += t;
            }
        }
        return string.Join("\n", lines);
    }

    private string TrimTier2PreservingAnchor(string sentinel, StageAssemblyInput input, int budget)
    {
        // Drop lower-priority sections in reverse order (P4 -> P3 -> P2 -> P1) while keeping P0 CommitmentAnchor intact.
        var sList = new List<string>();
        string p0 = BuildP0Section(input, P0BudgetTokens);
        if (!string.IsNullOrWhiteSpace(p0)) sList.Add(p0);
        if (input.IsNoLoraEnsemble && !string.IsNullOrWhiteSpace(input.Tier0bActorBytes))
        {
            sList.Add(FitBudget($"[P0b 角色卡]\n{input.Tier0bActorBytes}", P0bBudgetTokens));
        }

        string p1 = BuildP1Section(input, P1BudgetTokens);
        string p2 = BuildP2Section(input, P2BudgetTokens);
        string p3 = BuildP3Section(input, P3BudgetTokens);
        string p4 = BuildP4Section(input, P4BudgetTokens);

        var candidates = new[] { p1, p2, p3, p4 };
        foreach (string c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            sList.Add(c);
            string candidateStage = sentinel + string.Join("\n", sList);
            if (_tokenCounter.CountTokens(candidateStage) > budget)
            {
                sList.RemoveAt(sList.Count - 1);
                break;
            }
        }

        return sentinel + string.Join("\n", sList);
    }

    private string FitBudget(string text, int maxTokens)
    {
        if (_tokenCounter.CountTokens(text) <= maxTokens)
        {
            return text;
        }
        int approxChars = Math.Max(16, (int)(maxTokens / 1.3));
        return approxChars < text.Length ? text[..approxChars] : text;
    }

    private string SelectNonMergingSentinel(string userPureContent, string tier2Body)
    {
        foreach (string candidate in CandidateSentinels)
        {
            if (_tokenCounter.AssertNoBoundaryMerge(userPureContent, candidate + tier2Body))
            {
                return candidate;
            }
        }
        return FallbackSentinel;
    }

    private static string EnsureDoubleNewlineTail(string text)
    {
        string trimmedEnd = (text ?? string.Empty).TrimEnd('\r', '\n');
        return trimmedEnd + "\n\n";
    }

    private static string BuildEpochLedgerEntry(IEnumerable<CanonicalMessage> evicted)
    {
        var items = evicted as IReadOnlyList<CanonicalMessage> ?? [.. evicted];
        var sb = new StringBuilder();
        var bodySb = new StringBuilder();
        int count = 0;
        foreach (CanonicalMessage msg in items)
        {
            if (count > 0) bodySb.Append(" | ");
            string snippet = msg.Content.Replace('\n', ' ').Trim();
            if (snippet.Length > 96) snippet = snippet[..96] + "…";
            bodySb.Append($"{msg.Role}:{snippet}");
            count++;
        }
        string blockHash = Blake3Hasher.HashHex16(bodySb.ToString())[..8];
        sb.Append($"[Epoch#{count}:{blockHash}] ").Append(bodySb);
        return sb.ToString();
    }

    private static string TrimTier1aEpochLines(string existingTier1a, int maxBlocks, out bool trimmed)
    {
        trimmed = false;
        if (maxBlocks <= 0)
        {
            if (!string.IsNullOrEmpty(existingTier1a))
            {
                trimmed = true;
            }
            return string.Empty;
        }
        if (string.IsNullOrWhiteSpace(existingTier1a))
        {
            return string.Empty;
        }

        string[] lines = existingTier1a.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int slack = Math.Max(2, maxBlocks / 3);
        if (lines.Length <= maxBlocks + slack)
        {
            return existingTier1a;
        }

        trimmed = true;
        return string.Join("\n", lines[^maxBlocks..]);
    }

    private static string AppendMonotonicEpoch(string existingTier1a, string newEntry)
    {
        if (string.IsNullOrWhiteSpace(existingTier1a))
        {
            return newEntry;
        }
        return existingTier1a.TrimEnd() + "\n" + newEntry;
    }

    private sealed class ConservativeCharTokenCounter : ITokenCounter
    {
        public int CountTokens(ReadOnlySpan<char> text)
        {
            double est = 0.0;
            foreach (char c in text)
            {
                est += c >= 0x2E80 ? 1.15 : 0.45;
            }
            return (int)Math.Ceiling(est * 1.15);
        }

        public bool AssertNoBoundaryMerge(string userPureTail, string tier2Head) =>
            userPureTail.EndsWith("\n\n", StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(tier2Head) &&
            !tier2Head.StartsWith("\n\n", StringComparison.Ordinal);
    }
}
