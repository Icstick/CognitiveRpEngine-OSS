using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Stage;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Epistemics;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Storage;

namespace CognitiveRp.Kernel.Retrieval;

public enum RetrievalIntent : byte
{
    Factual,
    Temporal,
    Relational,
    Causal
}

public sealed record RetrievedEvidenceItem(
    CowRecordHeader Record,
    string LogicalKey,
    string SummaryText,
    float FinalScore,
    float LexicalScore,
    float SemanticScore,
    LifecycleStateView? StateView,
    bool IsCollapseFlashback,
    bool IsWorkingEcho,
    bool IsNeutralAntiRuminationReserve);

public sealed record RetrievalResult(
    RetrievalIntent Intent,
    int EffectiveKEff,
    IReadOnlyList<RetrievedEvidenceItem> Items,
    bool CacheHit);

public sealed record RetrievalRequest(
    uint HeadNodeId,
    string ViewerActorId,
    ImmutableArray<string> PresentCast,
    string QueryText,
    double CurrentWallTs,
    IReadOnlyDictionary<string, float> CurrentState6D,
    float CurrentTension = 0f,
    float TargetTension = 0f,
    bool IsTheatreMode = false,
    int ConsecutiveLowMoodTurns = 0,
    ImmutableArray<string> PreviousWorkingEchoKeys = default,
    IReadOnlySet<string>? RecentlyInjectedNegativeKeys = null,
    UserOverrides? Overrides = null,
    IReadOnlySet<(uint RowId, string ActorId)>? Revocations = null,
    Func<uint, double?>? NodeWallTsResolver = null);

public sealed class HybridRetrievalPipeline
{
    public const int RrfK = 60;
    public const int WideSeedCount = 32;
    public const int RrfCandidateWindow = 256;
    public const int BeamWidth = 6;
    public const float UnigramWeight = 0.45f;
    public const float SemanticRrfWeight = 0.75f;
    public const float Hop1Rho = 0.65f;
    public const float Hop2Rho = 0.40f;
    public const float MoodBypassRadialThreshold = 0.45f;
    public const float AlphaMood = 0.25f;
    public const float NegativeCooldownMultiplier = 0.35f;

    private static readonly FrozenSet<char> CjkStopwordChars = FrozenSet.ToFrozenSet(
        ['的', '了', '在', '是', '我', '有', '和', '就', '不', '人', '都', '一', '上', '也', '很', '到', '说', '要', '去', '你', '会', '着', '看', '好', '这', '那', '吗', '啊', '呢', '吧', '把', '被', '让', '给', '对', '与']);

    private static readonly FrozenSet<string> CjkStopwords = FrozenSet.ToFrozenSet(
        ["的", "了", "在", "是", "我", "有", "和", "就", "不", "人", "都", "一", "一个", "上", "也", "很", "到", "说", "要", "去", "你", "会", "着", "没有", "看", "好", "自己", "这", "那", "吗", "啊", "呢", "吧", "把", "被", "让", "给", "对", "与"],
        StringComparer.Ordinal);

    private readonly IStaticTextEmbedder _embedder;
    private readonly int _lruCapacity;
    private readonly object _lruLock = new();
    private readonly Dictionary<CacheKey, LinkedListNode<(CacheKey Key, RetrievalResult Value)>> _lruMap = [];
    private readonly LinkedList<(CacheKey Key, RetrievalResult Value)> _lruList = [];

    // Incremental index structures (protected by _indexLock)
    private readonly object _indexLock = new();
    private SlotMeta[] _slots = new SlotMeta[256];
    private float[] _flatSemMatrix = new float[256 * StaticTextEmbedder.EmbeddingDim];
    private int _slotCount;
    private int[] _rowIdToSlot = [];
    private readonly ConditionalWeakTable<CowRecordHeader, BoxedSlot> _zeroRowIdTable = new();

    // Zero-string-allocation CJK inverted index: uint key = (c1 << 16) | c2 (c1==0 for unigram, c1!=0 for bigram)
    private readonly Dictionary<uint, List<PostingEntry>> _cjkInvertedIndex = [];
    private readonly Dictionary<string, List<PostingEntry>> _latinInvertedIndex = new(StringComparer.Ordinal);

    private readonly HashSet<string> _knownEntities = new(StringComparer.OrdinalIgnoreCase);
    private AhoCorasickTrie _entityTrie = AhoCorasickTrie.Empty;
    private bool _entityTrieDirty;

    // Reusable admission cache for repeated queries against identical (candidates, bitmap, viewer, cast)
    private IReadOnlyList<CowRecordHeader>? _lastCandidatesRef;
    private int _lastCandidatesCount;
    private ImmutableRowBitmap? _lastVisibleBitmapRef;
    private string? _lastViewerActorId;
    private bool _lastHasCast;
    private int[] _cachedActiveSlots = [];
    private int[] _cachedSlotToActiveIdx = [];
    private int _cachedAdmittedCount;
    private double _cachedTotalDocLen;

    public HybridRetrievalPipeline(IStaticTextEmbedder? embedder = null, int lruCapacity = 256)
    {
        _embedder = embedder ?? new StaticTextEmbedder();
        _lruCapacity = Math.Max(16, lruCapacity);
    }

    public void InvalidateCache()
    {
        lock (_lruLock)
        {
            _lruMap.Clear();
            _lruList.Clear();
        }
        lock (_indexLock)
        {
            _slotCount = 0;
            Array.Fill(_rowIdToSlot, -1);
            _cjkInvertedIndex.Clear();
            _latinInvertedIndex.Clear();
            _knownEntities.Clear();
            _entityTrie = AhoCorasickTrie.Empty;
            _entityTrieDirty = false;
            _lastCandidatesRef = null;
            _lastVisibleBitmapRef = null;
        }
    }

    public RetrievalResult Retrieve(
        RetrievalRequest req,
        IReadOnlyList<CowRecordHeader> allVisibleCandidatesAtHead,
        ImmutableRowBitmap visibleRowBitmap,
        IReadOnlyList<SparseEdge>? sparseEdges = null,
        IReadOnlyList<DyadicBeliefFrameRow>? dyadicBeliefs = null)
    {
        uint queryHash = Fnv1a32.HashNormalizedQuery(req.QueryText);
        var cacheKey = new CacheKey(req.HeadNodeId, req.ViewerActorId, queryHash, req.IsTheatreMode, req.Overrides is not null);
        if (req.Overrides is null && TryGetLru(cacheKey, out RetrievalResult? cached) && cached is not null)
        {
            return cached with { CacheHit = true };
        }

        int kEff = StateModulationMath.ComputeEasterbrookKEff(req.CurrentState6D, req.CurrentTension, req.IsTheatreMode);
        RetrievalIntent intent = ClassifyIntent(req.QueryText);

        if (allVisibleCandidatesAtHead.Count == 0)
        {
            return new RetrievalResult(intent, kEff, [], false);
        }

        lock (_indexLock)
        {
            return RetrieveWithIncrementalIndex(req, allVisibleCandidatesAtHead, visibleRowBitmap, sparseEdges, dyadicBeliefs, cacheKey, kEff, intent);
        }
    }

    private RetrievalResult RetrieveWithIncrementalIndex(
        RetrievalRequest req,
        IReadOnlyList<CowRecordHeader> candidates,
        ImmutableRowBitmap visibleRowBitmap,
        IReadOnlyList<SparseEdge>? sparseEdges,
        IReadOnlyList<DyadicBeliefFrameRow>? dyadicBeliefs,
        CacheKey cacheKey,
        int kEff,
        RetrievalIntent intent)
    {
        int totalCandidates = candidates.Count;
        bool hasViewer = !string.IsNullOrWhiteSpace(req.ViewerActorId);
        bool hasCast = !req.PresentCast.IsDefaultOrEmpty;

        // Fast reuse of admitted active slots when snapshot & viewer match
        bool canReuseAdmission =
            req.Revocations is null &&
            ReferenceEquals(candidates, _lastCandidatesRef) &&
            totalCandidates == _lastCandidatesCount &&
            ReferenceEquals(visibleRowBitmap, _lastVisibleBitmapRef) &&
            string.Equals(req.ViewerActorId, _lastViewerActorId, StringComparison.Ordinal) &&
            hasCast == _lastHasCast &&
            _cachedSlotToActiveIdx.Length >= _slotCount;

        if (!canReuseAdmission)
        {
            int[] candidateSlots = ArrayPool<int>.Shared.Rent(totalCandidates);
            try
            {
                List<(int CandidateIndex, CowRecordHeader Row)>? missing = null;
                for (int i = 0; i < totalCandidates; i++)
                {
                    CowRecordHeader row = candidates[i];
                    if (row is not (SensoryEskRow or LifecycleFactRow))
                    {
                        candidateSlots[i] = -1;
                        continue;
                    }

                    int slot = TryLookupExistingSlot(row);
                    if (slot >= 0)
                    {
                        candidateSlots[i] = slot;
                    }
                    else
                    {
                        candidateSlots[i] = -1;
                        missing ??= new List<(int, CowRecordHeader)>(Math.Min(totalCandidates, 1024));
                        missing.Add((i, row));
                    }
                }

                if (missing is { Count: > 0 })
                {
                    IndexNewRowsBatch(missing, candidateSlots);
                }

                if (_cachedActiveSlots.Length < totalCandidates)
                {
                    _cachedActiveSlots = new int[totalCandidates];
                }
                if (_cachedSlotToActiveIdx.Length < _slotCount)
                {
                    _cachedSlotToActiveIdx = new int[Math.Max(_slotCount, 256)];
                }
                Array.Fill(_cachedSlotToActiveIdx, -1, 0, _slotCount);

                int admitted = 0;
                double docLenSum = 0.0;

                for (int i = 0; i < totalCandidates; i++)
                {
                    int slot = candidateSlots[i];
                    if (slot < 0) continue;

                    ref readonly SlotMeta meta = ref _slots[slot];
                    if (meta.IsArchived) continue;
                    if (!AdmitFast(in meta, hasViewer, req.ViewerActorId, hasCast, visibleRowBitmap, req.Revocations))
                    {
                        continue;
                    }
                    if (_cachedSlotToActiveIdx[slot] >= 0) continue;

                    _cachedSlotToActiveIdx[slot] = admitted;
                    _cachedActiveSlots[admitted] = slot;
                    docLenSum += meta.DocLength;
                    admitted++;
                }

                _cachedAdmittedCount = admitted;
                _cachedTotalDocLen = docLenSum;
                if (req.Revocations is null)
                {
                    _lastCandidatesRef = candidates;
                    _lastCandidatesCount = totalCandidates;
                    _lastVisibleBitmapRef = visibleRowBitmap;
                    _lastViewerActorId = req.ViewerActorId;
                    _lastHasCast = hasCast;
                }
                else
                {
                    _lastCandidatesRef = null;
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(candidateSlots);
            }
        }

        int admittedCount = _cachedAdmittedCount;
        if (admittedCount == 0)
        {
            return new RetrievalResult(intent, kEff, [], false);
        }

        int[] activeSlots = _cachedActiveSlots;
        int[] slotToActiveIdx = _cachedSlotToActiveIdx;
        double totalDocLen = _cachedTotalDocLen;

        if (_entityTrieDirty)
        {
            _entityTrie = _knownEntities.Count == 0 ? AhoCorasickTrie.Empty : new AhoCorasickTrie(_knownEntities);
            _entityTrieDirty = false;
        }

        // Stage 1: Dual-Path Lexical + Semantic
        List<string> queryEntities = _entityTrie.FindMatches(req.QueryText);
        var qCjk = new Dictionary<uint, float>(32);
        var qLatin = new Dictionary<string, float>(8, StringComparer.Ordinal);
        TokenizeIntoCompact(req.QueryText, qCjk, qLatin);

        for (int e = 0; e < queryEntities.Count; e++)
        {
            TokenizeIntoCompact(queryEntities[e], qCjk, qLatin, extraMultiplier: 1.5f);
        }

        float[] querySem = ArrayPool<float>.Shared.Rent(StaticTextEmbedder.EmbeddingDim);
        float[] lexScores = ArrayPool<float>.Shared.Rent(admittedCount);
        float[] semScores = ArrayPool<float>.Shared.Rent(admittedCount);

        try
        {
            Array.Clear(lexScores, 0, admittedCount);
            _embedder.Embed256Float(req.QueryText, querySem.AsSpan(0, StaticTextEmbedder.EmbeddingDim));

            double avgDl = Math.Max(1.0, totalDocLen / admittedCount);
            float maxLex = ComputeInvertedBm25Plus(
                qCjk,
                qLatin,
                queryEntities,
                admittedCount,
                avgDl,
                activeSlots,
                slotToActiveIdx,
                lexScores);

            ComputeContiguousSemanticScores(querySem, activeSlots, admittedCount, semScores);

            ComputeTopRrfSeeds(lexScores, semScores, admittedCount, out var seedScores);

            float[] sNowRadial = StateModulationMath.ComputeSoftSaturatedRadialVector(req.CurrentState6D);
            float nowRadialNorm = SimdVectorMath.Norm(sNowRadial);
            if (maxLex < 1e-4f && nowRadialNorm > MoodBypassRadialThreshold)
            {
                var moodBypass = new List<(int ActiveIdx, float MoodScore)>();
                for (int a = 0; a < admittedCount; a++)
                {
                    ref readonly SlotMeta meta = ref _slots[activeSlots[a]];
                    if (!meta.IsEsk) continue;
                    float dot = meta.EncStateVec.Length == 0
                        ? 0f
                        : StateModulationMath.ComputeRadialDot(sNowRadial, meta.EncStateVec);
                    float score = Math.Max(0f, dot) + 0.5f * meta.UnresolvedConflict;
                    if (score > 0.25f)
                    {
                        moodBypass.Add((a, score));
                    }
                }
                moodBypass.Sort(static (x, y) => y.MoodScore.CompareTo(x.MoodScore));
                for (int b = 0; b < Math.Min(2, moodBypass.Count); b++)
                {
                    int aIdx = moodBypass[b].ActiveIdx;
                    if (!seedScores.ContainsKey(aIdx))
                    {
                        seedScores[aIdx] = 0.50f;
                    }
                }
            }

            ImmutableArray<string> flashbackKeys = dyadicBeliefs is null
                ? ImmutableArray<string>.Empty
                : PovFirewall.GetCollapseFlashbackPromotedKeys(dyadicBeliefs, req.HeadNodeId, req.ViewerActorId);

            bool needKeyMap = !flashbackKeys.IsDefaultOrEmpty ||
                              (sparseEdges is { Count: > 0 } && seedScores.Count > 0) ||
                              !req.PreviousWorkingEchoKeys.IsDefaultOrEmpty ||
                              req.Overrides is { PinnedKeys.IsDefaultOrEmpty: false };

            Dictionary<string, int>? keyToActiveIdx = null;
            if (needKeyMap)
            {
                keyToActiveIdx = new Dictionary<string, int>(admittedCount, StringComparer.Ordinal);
                for (int a = 0; a < admittedCount; a++)
                {
                    keyToActiveIdx[_slots[activeSlots[a]].Row.LogicalKey] = a;
                }
            }

            if (!flashbackKeys.IsDefaultOrEmpty && keyToActiveIdx is not null)
            {
                foreach (string fbKey in flashbackKeys)
                {
                    if (keyToActiveIdx.TryGetValue(fbKey, out int aIdx))
                    {
                        seedScores[aIdx] = Math.Max(seedScores.GetValueOrDefault(aIdx), 1.0f);
                    }
                }
            }

            // Stage 2
            var baseScores = new Dictionary<int, float>(seedScores);
            if (sparseEdges is { Count: > 0 } && seedScores.Count > 0 && keyToActiveIdx is not null)
            {
                ExpandTwoHopBeam(seedScores, keyToActiveIdx, activeSlots, sparseEdges, intent, baseScores);
            }

            if (!req.PreviousWorkingEchoKeys.IsDefaultOrEmpty && keyToActiveIdx is not null)
            {
                foreach (string echoKey in req.PreviousWorkingEchoKeys)
                {
                    if (keyToActiveIdx.TryGetValue(echoKey, out int aIdx) && !baseScores.ContainsKey(aIdx))
                    {
                        baseScores[aIdx] = 0.25f;
                    }
                }
            }

            if (req.Overrides is { PinnedKeys.IsDefaultOrEmpty: false } && keyToActiveIdx is not null)
            {
                foreach (string pin in req.Overrides.PinnedKeys)
                {
                    if (keyToActiveIdx.TryGetValue(pin, out int aIdx))
                    {
                        baseScores[aIdx] = Math.Max(baseScores.GetValueOrDefault(aIdx), 1.0f);
                    }
                }
            }

            // Stage 3
            float warmth = req.CurrentState6D.GetValueOrDefault("warmth", 58f);
            float barrier = req.CurrentState6D.GetValueOrDefault("barrier", 35f);
            bool inLowTrough = warmth < 40f || barrier > 65f;
            bool suspendAntiRumination = req.IsTheatreMode && req.TargetTension >= 6.0f;

            var flashbackSet = flashbackKeys.IsDefaultOrEmpty ? null : flashbackKeys.ToHashSet(StringComparer.Ordinal);
            var echoSet = req.PreviousWorkingEchoKeys.IsDefaultOrEmpty ? null : req.PreviousWorkingEchoKeys.ToHashSet(StringComparer.Ordinal);
            var mutedSet = req.Overrides is { MutedKeys.IsDefaultOrEmpty: false } ? req.Overrides.MutedKeys.ToHashSet(StringComparer.Ordinal) : null;
            var pinnedSet = req.Overrides is { PinnedKeys.IsDefaultOrEmpty: false } ? req.Overrides.PinnedKeys.ToHashSet(StringComparer.Ordinal) : null;

            var scoredItems = new List<RetrievedEvidenceItem>(baseScores.Count);
            float maxScore = 0f;

            foreach (var (aIdx, baseScore) in baseScores)
            {
                ref readonly SlotMeta meta = ref _slots[activeSlots[aIdx]];
                string lkey = meta.Row.LogicalKey;
                if (mutedSet is not null && mutedSet.Contains(lkey))
                {
                    continue;
                }

                float finalScore = ScoreCandidateStage3(
                    in meta,
                    baseScore,
                    req.CurrentWallTs,
                    req.NodeWallTsResolver,
                    sNowRadial,
                    inLowTrough,
                    suspendAntiRumination,
                    req.RecentlyInjectedNegativeKeys);

                bool isFlashback = flashbackSet is not null && flashbackSet.Contains(lkey);
                bool isPinned = pinnedSet is not null && pinnedSet.Contains(lkey);
                bool isEcho = echoSet is not null && echoSet.Contains(lkey);

                if (isFlashback || isPinned)
                {
                    finalScore = Math.Max(finalScore, 1.5f);
                }
                if (finalScore > maxScore) maxScore = finalScore;

                scoredItems.Add(new RetrievedEvidenceItem(
                    meta.Row,
                    lkey,
                    meta.DocText,
                    finalScore,
                    lexScores[aIdx],
                    semScores[aIdx],
                    meta.StateView,
                    isFlashback,
                    isEcho,
                    IsNeutralAntiRuminationReserve: false));
            }

            // Stage 4
            if (maxScore > 0f && echoSet is not null)
            {
                float echoFloor = maxScore * 0.5f;
                for (int i = 0; i < scoredItems.Count; i++)
                {
                    if (scoredItems[i].IsWorkingEcho && scoredItems[i].FinalScore < echoFloor)
                    {
                        scoredItems[i] = scoredItems[i] with { FinalScore = echoFloor };
                    }
                }
            }

            scoredItems.Sort(static (a, b) =>
            {
                int fb = b.IsCollapseFlashback.CompareTo(a.IsCollapseFlashback);
                return fb != 0 ? fb : b.FinalScore.CompareTo(a.FinalScore);
            });

            var finalSelection = new List<RetrievedEvidenceItem>(kEff);
            for (int i = 0; i < scoredItems.Count && finalSelection.Count < kEff; i++)
            {
                finalSelection.Add(scoredItems[i]);
            }

            if (!req.IsTheatreMode && !suspendAntiRumination && req.ConsecutiveLowMoodTurns >= 3)
            {
                bool hasNeutralFact = finalSelection.Any(it =>
                    it.Record is LifecycleFactRow lf && lf.StateView == LifecycleStateView.Current);

                if (!hasNeutralFact)
                {
                    RetrievedEvidenceItem? bestNeutral = scoredItems.FirstOrDefault(it =>
                        it.Record is LifecycleFactRow lf && lf.StateView == LifecycleStateView.Current);

                    if (bestNeutral is null)
                    {
                        int bestA = -1;
                        float bestNeutralScore = -1f;
                        for (int a = 0; a < admittedCount; a++)
                        {
                            ref readonly SlotMeta meta = ref _slots[activeSlots[a]];
                            if (meta.Row is LifecycleFactRow lf &&
                                lf.StateView == LifecycleStateView.Current &&
                                (mutedSet is null || !mutedSet.Contains(lf.LogicalKey)))
                            {
                                float combined = lexScores[a] + semScores[a] + 0.01f * lf.Confidence;
                                if (combined > bestNeutralScore)
                                {
                                    bestNeutralScore = combined;
                                    bestA = a;
                                }
                            }
                        }

                        if (bestA >= 0)
                        {
                            ref readonly SlotMeta bestMeta = ref _slots[activeSlots[bestA]];
                            bestNeutral = new RetrievedEvidenceItem(
                                bestMeta.Row,
                                bestMeta.Row.LogicalKey,
                                bestMeta.DocText,
                                Math.Max(0.1f, maxScore * 0.5f),
                                lexScores[bestA],
                                semScores[bestA],
                                LifecycleStateView.Current,
                                IsCollapseFlashback: false,
                                IsWorkingEcho: false,
                                IsNeutralAntiRuminationReserve: true);
                        }
                    }
                    else
                    {
                        bestNeutral = bestNeutral with { IsNeutralAntiRuminationReserve = true };
                    }

                    if (bestNeutral is not null)
                    {
                        if (finalSelection.Count >= kEff && finalSelection.Count > 0)
                        {
                            finalSelection[^1] = bestNeutral;
                        }
                        else
                        {
                            finalSelection.Add(bestNeutral);
                        }
                    }
                }
            }

            var result = new RetrievalResult(intent, kEff, finalSelection, CacheHit: false);
            if (req.Overrides is null)
            {
                PutLru(cacheKey, result);
            }
            return result;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(querySem);
            ArrayPool<float>.Shared.Return(lexScores);
            ArrayPool<float>.Shared.Return(semScores);
        }
    }

    private int TryLookupExistingSlot(CowRecordHeader row)
    {
        if (row.RowId != 0)
        {
            uint rid = row.RowId;
            if (rid < (uint)_rowIdToSlot.Length)
            {
                int slot = _rowIdToSlot[rid];
                if (slot >= 0 && ReferenceEquals(_slots[slot].Row, row))
                {
                    return slot;
                }
            }
            return -1;
        }

        return _zeroRowIdTable.TryGetValue(row, out BoxedSlot? boxed) ? boxed.Slot : -1;
    }

    private void IndexNewRowsBatch(List<(int CandidateIndex, CowRecordHeader Row)> missing, int[] candidateSlots)
    {
        int newCount = missing.Count;
        int startSlot = _slotCount;
        EnsureSlotCapacity(startSlot + newCount);

        var texts = new string[newCount];
        var docLengths = new float[newCount];
        var cjkTermsPerDoc = new (uint Key, float Tf)[newCount][];
        var latinTermsPerDoc = new (string Key, float Tf)[newCount][];

        if (newCount >= 64)
        {
            using var scratch = new ThreadLocal<(Dictionary<uint, float> Cjk, Dictionary<string, float> Latin)>(
                () => (new Dictionary<uint, float>(64), new Dictionary<string, float>(16, StringComparer.Ordinal)));

            Parallel.For(0, newCount, idx =>
            {
                var buf = scratch.Value;
                buf.Cjk.Clear();
                buf.Latin.Clear();
                PrepareDocCompact(missing[idx].Row, idx, startSlot + idx, texts, docLengths, cjkTermsPerDoc, latinTermsPerDoc, buf.Cjk, buf.Latin);
            });
        }
        else
        {
            var cjkScratch = new Dictionary<uint, float>(64);
            var latinScratch = new Dictionary<string, float>(16, StringComparer.Ordinal);
            for (int idx = 0; idx < newCount; idx++)
            {
                cjkScratch.Clear();
                latinScratch.Clear();
                PrepareDocCompact(missing[idx].Row, idx, startSlot + idx, texts, docLengths, cjkTermsPerDoc, latinTermsPerDoc, cjkScratch, latinScratch);
            }
        }

        for (int idx = 0; idx < newCount; idx++)
        {
            var (candIdx, row) = missing[idx];
            int slot = startSlot + idx;
            candidateSlots[candIdx] = slot;

            ImmutableArray<string> effAud = PovFirewall.GetEffectiveAudience(row);
            bool isPub = effAud.Contains(PovFirewall.PublicWorldAudience, StringComparer.Ordinal);
            string[] audArr = effAud.IsDefaultOrEmpty ? [] : [.. effAud];

            if (row is SensoryEskRow esk)
            {
                float[] encVec = esk.EncStateVec.IsDefaultOrEmpty ? [] : [.. esk.EncStateVec];
                _slots[slot] = new SlotMeta(
                    row,
                    texts[idx],
                    docLengths[idx],
                    esk.IsArchived,
                    IsEsk: true,
                    isPub,
                    audArr,
                    encVec,
                    StateView: null,
                    esk.Valence,
                    esk.UnresolvedConflict,
                    esk.ArousalNorm,
                    esk.StcRescueBoost,
                    esk.DecayTier);

                if (!esk.LinkedTotemIds.IsDefaultOrEmpty)
                {
                    foreach (string t in esk.LinkedTotemIds)
                    {
                        if (!string.IsNullOrWhiteSpace(t) && _knownEntities.Add(t))
                        {
                            _entityTrieDirty = true;
                        }
                    }
                }
            }
            else if (row is LifecycleFactRow lf)
            {
                float conflict = lf.ContradictsKeys.IsDefaultOrEmpty ? 0f : 0.4f;
                _slots[slot] = new SlotMeta(
                    row,
                    texts[idx],
                    docLengths[idx],
                    IsArchived: false,
                    IsEsk: false,
                    isPub,
                    audArr,
                    [],
                    lf.StateView,
                    Valence: 0f,
                    UnresolvedConflict: conflict,
                    ArousalNorm: 0f,
                    StcRescueBoost: 0f,
                    MemoryDecayTier.CoreFact);

                if (!lf.Entities.IsDefaultOrEmpty)
                {
                    foreach (string e in lf.Entities)
                    {
                        if (!string.IsNullOrWhiteSpace(e) && _knownEntities.Add(e))
                        {
                            _entityTrieDirty = true;
                        }
                    }
                }
            }

            if (row.RowId != 0)
            {
                EnsureRowIdCapacity(row.RowId);
                _rowIdToSlot[row.RowId] = slot;
            }
            else
            {
                _zeroRowIdTable.AddOrUpdate(row, new BoxedSlot(slot));
            }

            (uint Key, float Tf)[] cjkArr = cjkTermsPerDoc[idx];
            for (int t = 0; t < cjkArr.Length; t++)
            {
                var (k, tf) = cjkArr[t];
                ref List<PostingEntry>? postings = ref CollectionsMarshal.GetValueRefOrAddDefault(_cjkInvertedIndex, k, out bool exists);
                if (!exists || postings is null)
                {
                    postings = new List<PostingEntry>(4);
                }
                postings.Add(new PostingEntry(slot, tf));
            }

            (string Key, float Tf)[] latArr = latinTermsPerDoc[idx];
            for (int t = 0; t < latArr.Length; t++)
            {
                var (k, tf) = latArr[t];
                ref List<PostingEntry>? postings = ref CollectionsMarshal.GetValueRefOrAddDefault(_latinInvertedIndex, k, out bool exists);
                if (!exists || postings is null)
                {
                    postings = new List<PostingEntry>(4);
                }
                postings.Add(new PostingEntry(slot, tf));
            }
        }

        _slotCount = startSlot + newCount;
    }

    private void PrepareDocCompact(
        CowRecordHeader row,
        int localIdx,
        int targetSlot,
        string[] texts,
        float[] docLengths,
        (uint Key, float Tf)[][] cjkOut,
        (string Key, float Tf)[][] latinOut,
        Dictionary<uint, float> cjkScratch,
        Dictionary<string, float> latinScratch)
    {
        string docText = ExtractDocText(row);
        texts[localIdx] = docText;

        Span<float> vecDest = _flatSemMatrix.AsSpan(targetSlot * StaticTextEmbedder.EmbeddingDim, StaticTextEmbedder.EmbeddingDim);
        ImmutableArray<Half> stored = row switch
        {
            SensoryEskRow esk => esk.StaticSemVec256,
            LifecycleFactRow lf => lf.StaticSemVec256,
            _ => ImmutableArray<Half>.Empty
        };

        if (!stored.IsDefaultOrEmpty && stored.Length == StaticTextEmbedder.EmbeddingDim)
        {
            ReadOnlySpan<Half> hSpan = stored.AsSpan();
            for (int d = 0; d < StaticTextEmbedder.EmbeddingDim; d++)
            {
                vecDest[d] = (float)hSpan[d];
            }
            float norm = SimdVectorMath.Norm(vecDest);
            if (norm > 1e-6f)
            {
                SimdVectorMath.Divide(vecDest, norm, vecDest);
            }
        }
        else
        {
            _embedder.Embed256Float(docText, vecDest);
        }

        TokenizeIntoCompact(docText, cjkScratch, latinScratch);

        float len = 0f;
        var cjkArr = new (uint, float)[cjkScratch.Count];
        int ci = 0;
        foreach (var kv in cjkScratch)
        {
            cjkArr[ci++] = (kv.Key, kv.Value);
            len += kv.Value;
        }
        cjkOut[localIdx] = cjkArr;

        var latArr = latinScratch.Count == 0 ? [] : new (string, float)[latinScratch.Count];
        int li = 0;
        foreach (var kv in latinScratch)
        {
            latArr[li++] = (kv.Key, kv.Value);
            len += kv.Value;
        }
        latinOut[localIdx] = latArr;
        docLengths[localIdx] = Math.Max(1f, len);
    }

    private void EnsureSlotCapacity(int needed)
    {
        if (needed <= _slots.Length) return;
        int nextCap = Math.Max(needed, _slots.Length * 2);
        Array.Resize(ref _slots, nextCap);
        Array.Resize(ref _flatSemMatrix, nextCap * StaticTextEmbedder.EmbeddingDim);
    }

    private void EnsureRowIdCapacity(uint rowId)
    {
        if (rowId < (uint)_rowIdToSlot.Length) return;
        int oldLen = _rowIdToSlot.Length;
        int nextLen = Math.Max((int)rowId + 256, oldLen == 0 ? 1024 : oldLen * 2);
        Array.Resize(ref _rowIdToSlot, nextLen);
        Array.Fill(_rowIdToSlot, -1, oldLen, nextLen - oldLen);
    }

    private static bool AdmitFast(
        in SlotMeta meta,
        bool hasViewer,
        string viewerActorId,
        bool hasCast,
        ImmutableRowBitmap visibleRowBitmap,
        IReadOnlySet<(uint RowId, string ActorId)>? revocations)
    {
        if (!visibleRowBitmap.Contains(meta.Row.RowId))
        {
            return false;
        }
        if (!hasViewer)
        {
            return meta.IsPublicWorld;
        }
        if (!hasCast)
        {
            return meta.IsPublicWorld;
        }
        if (meta.IsPublicWorld)
        {
            return true;
        }

        bool allowed = false;
        string[] aud = meta.EffectiveAudience;
        for (int i = 0; i < aud.Length; i++)
        {
            if (string.Equals(aud[i], viewerActorId, StringComparison.Ordinal))
            {
                allowed = true;
                break;
            }
        }
        if (!allowed) return false;

        return revocations is null || !revocations.Contains((meta.Row.RowId, viewerActorId));
    }

    private float ComputeInvertedBm25Plus(
        Dictionary<uint, float> qCjk,
        Dictionary<string, float> qLatin,
        List<string> queryEntities,
        int admittedCount,
        double avgDl,
        int[] activeSlots,
        int[] slotToActiveIdx,
        float[] lexScores)
    {
        const float k1 = 1.2f;
        const float b = 0.75f;
        const float delta = 1.0f;
        bool allSlotsAdmitted = admittedCount == _slotCount;

        foreach (var (termKey, qWeight) in qCjk)
        {
            if (!_cjkInvertedIndex.TryGetValue(termKey, out var postings) || postings.Count == 0)
            {
                continue;
            }

            ScorePostingList(postings, qWeight, admittedCount, allSlotsAdmitted, avgDl, k1, b, delta, slotToActiveIdx, lexScores);
        }

        foreach (var (term, qWeight) in qLatin)
        {
            if (!_latinInvertedIndex.TryGetValue(term, out var postings) || postings.Count == 0)
            {
                continue;
            }

            ScorePostingList(postings, qWeight, admittedCount, allSlotsAdmitted, avgDl, k1, b, delta, slotToActiveIdx, lexScores);
        }

        if (queryEntities.Count > 0)
        {
            for (int a = 0; a < admittedCount; a++)
            {
                string docText = _slots[activeSlots[a]].DocText;
                for (int e = 0; e < queryEntities.Count; e++)
                {
                    if (docText.Contains(queryEntities[e], StringComparison.OrdinalIgnoreCase))
                    {
                        lexScores[a] += 0.65f;
                    }
                }
            }
        }

        float maxLex = 0f;
        for (int a = 0; a < admittedCount; a++)
        {
            if (lexScores[a] > maxLex) maxLex = lexScores[a];
        }
        return maxLex;
    }

    private void ScorePostingList(
        List<PostingEntry> postings,
        float qWeight,
        int admittedCount,
        bool allSlotsAdmitted,
        double avgDl,
        float k1,
        float b,
        float delta,
        int[] slotToActiveIdx,
        float[] lexScores)
    {
        int docFreq;
        if (allSlotsAdmitted)
        {
            docFreq = postings.Count;
        }
        else
        {
            docFreq = 0;
            for (int p = 0; p < postings.Count; p++)
            {
                int slot = postings[p].Slot;
                if (slot < slotToActiveIdx.Length && slotToActiveIdx[slot] >= 0)
                {
                    docFreq++;
                }
            }
            if (docFreq == 0) return;
        }

        float idf = (float)Math.Log((admittedCount + 1.0) / docFreq) * qWeight;
        float avgDlF = (float)avgDl;
        float oneMinusB = 1.0f - b;

        for (int p = 0; p < postings.Count; p++)
        {
            PostingEntry entry = postings[p];
            int slot = entry.Slot;
            int aIdx = allSlotsAdmitted ? slotToActiveIdx[slot] : (slot < slotToActiveIdx.Length ? slotToActiveIdx[slot] : -1);
            if (aIdx < 0) continue;

            float tf = entry.Tf;
            float lenNorm = oneMinusB + b * (_slots[slot].DocLength / avgDlF);
            float tfComp = ((tf * (k1 + 1.0f)) / (tf + k1 * lenNorm)) + delta;
            lexScores[aIdx] += idf * tfComp;
        }
    }

    private void ComputeContiguousSemanticScores(
        float[] querySem,
        int[] activeSlots,
        int admittedCount,
        float[] semScores)
    {
        if (admittedCount >= 1024)
        {
            const int chunkSize = 512;
            int numChunks = (admittedCount + chunkSize - 1) / chunkSize;
            Parallel.For(0, numChunks, c =>
            {
                int start = c * chunkSize;
                int end = Math.Min(admittedCount, start + chunkSize);
                ReadOnlySpan<float> qSpan = querySem.AsSpan(0, StaticTextEmbedder.EmbeddingDim);
                for (int a = start; a < end; a++)
                {
                    int off = activeSlots[a] * StaticTextEmbedder.EmbeddingDim;
                    semScores[a] = SimdVectorMath.Dot(qSpan, _flatSemMatrix.AsSpan(off, StaticTextEmbedder.EmbeddingDim));
                }
            });
        }
        else
        {
            ReadOnlySpan<float> qSpan = querySem.AsSpan(0, StaticTextEmbedder.EmbeddingDim);
            for (int a = 0; a < admittedCount; a++)
            {
                int off = activeSlots[a] * StaticTextEmbedder.EmbeddingDim;
                semScores[a] = SimdVectorMath.Dot(qSpan, _flatSemMatrix.AsSpan(off, StaticTextEmbedder.EmbeddingDim));
            }
        }
    }

    private static void ComputeTopRrfSeeds(
        float[] lexScores,
        float[] semScores,
        int admittedCount,
        out Dictionary<int, float> seedPool)
    {
        var topLex = ExtractTopKIndices(lexScores, admittedCount, minThreshold: 1e-5f, RrfCandidateWindow);
        var topSem = ExtractTopKIndices(semScores, admittedCount, minThreshold: 0.05f, RrfCandidateWindow);

        var rrfAcc = new Dictionary<int, float>(topLex.Count + topSem.Count);
        for (int r = 0; r < topLex.Count; r++)
        {
            int aIdx = topLex[r];
            rrfAcc[aIdx] = 1.0f / (RrfK + (r + 1));
        }

        for (int r = 0; r < topSem.Count; r++)
        {
            int aIdx = topSem[r];
            float term = SemanticRrfWeight / (RrfK + (r + 1));
            rrfAcc[aIdx] = rrfAcc.GetValueOrDefault(aIdx) + term;
        }

        var list = new List<(int ActiveIdx, float RrfScore)>(rrfAcc.Count);
        float maxRrf = 0f;
        foreach (var kv in rrfAcc)
        {
            list.Add((kv.Key, kv.Value));
            if (kv.Value > maxRrf) maxRrf = kv.Value;
        }

        list.Sort(static (a, b) => b.RrfScore.CompareTo(a.RrfScore));
        int seedLimit = Math.Min(WideSeedCount, list.Count);
        seedPool = new Dictionary<int, float>(seedLimit + 2);
        for (int i = 0; i < seedLimit; i++)
        {
            if (list[i].RrfScore > 0f)
            {
                seedPool[list[i].ActiveIdx] = maxRrf > 0f ? list[i].RrfScore / maxRrf : 0f;
            }
        }
    }

    private static List<int> ExtractTopKIndices(float[] scores, int count, float minThreshold, int k)
    {
        var heap = new PriorityQueue<int, float>(k + 1);
        for (int i = 0; i < count; i++)
        {
            float s = scores[i];
            if (s <= minThreshold) continue;

            if (heap.Count < k)
            {
                heap.Enqueue(i, s);
            }
            else if (heap.TryPeek(out _, out float minVal) && s > minVal)
            {
                heap.DequeueEnqueue(i, s);
            }
        }

        int n = heap.Count;
        var result = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            result.Add(heap.Dequeue());
        }
        result.Reverse();
        return result;
    }

    private float ScoreCandidateStage3(
        in SlotMeta meta,
        float baseScore,
        double nowWallTs,
        Func<uint, double?>? nodeWallTsResolver,
        float[] sNowRadial,
        bool inLowTrough,
        bool suspendAntiRumination,
        IReadOnlySet<string>? recentlyInjectedNegativeKeys)
    {
        double recency = 1.0;
        float conflict = meta.UnresolvedConflict;
        float moodBias = 0f;
        float pCool = 1.0f;

        if (meta.IsEsk)
        {
            double? bornTs = nodeWallTsResolver?.Invoke(meta.Row.BornNodeId);
            double elapsed = bornTs is { } bts ? Math.Max(0.0, nowWallTs - bts) : 0.0;
            double tauEff = StateModulationMath.ComputeEffectiveHalfLifeSeconds(
                meta.DecayTier, meta.ArousalNorm, meta.StcRescueBoost);
            recency = double.IsPositiveInfinity(tauEff) ? 1.0 : Math.Pow(2.0, -elapsed / Math.Max(tauEff, 1.0));

            float dot = meta.EncStateVec.Length == 0
                ? 0f
                : StateModulationMath.ComputeRadialDot(sNowRadial, meta.EncStateVec);

            float etaGuard = (!suspendAntiRumination && inLowTrough && meta.Valence < -0.1f) ? 0.25f : 1.0f;
            moodBias = Math.Clamp(AlphaMood * etaGuard * dot, -0.18f, 0.18f);

            if (!suspendAntiRumination &&
                meta.Valence < -0.1f &&
                recentlyInjectedNegativeKeys is not null &&
                recentlyInjectedNegativeKeys.Contains(meta.Row.LogicalKey))
            {
                pCool = NegativeCooldownMultiplier;
            }
        }
        else if (meta.StateView is { } sv)
        {
            recency = sv == LifecycleStateView.Current ? 1.0 : 0.80;
        }

        return baseScore
               * (float)(0.55 + 0.45 * recency)
               * (1.0f + 0.20f * conflict)
               * (1.0f + moodBias)
               * pCool;
    }

    private void ExpandTwoHopBeam(
        Dictionary<int, float> seedPool,
        Dictionary<string, int> keyToActiveIdx,
        int[] activeSlots,
        IReadOnlyList<SparseEdge> edges,
        RetrievalIntent intent,
        Dictionary<int, float> baseScores)
    {
        var adj = new Dictionary<string, List<(string Target, float Weight)>>(StringComparer.Ordinal);
        foreach (SparseEdge e in edges)
        {
            float intentMult = (intent, e.Kind) switch
            {
                (RetrievalIntent.Temporal, SparseEdgeKind.TemporalNext) => 1.25f,
                (RetrievalIntent.Causal, SparseEdgeKind.Causal) => 1.25f,
                (RetrievalIntent.Relational, SparseEdgeKind.Mentions or SparseEdgeKind.Supports) => 1.20f,
                _ => 1.0f
            };
            float w = e.Weight * intentMult;
            if (!adj.TryGetValue(e.SourceKey, out var list1))
            {
                list1 = [];
                adj[e.SourceKey] = list1;
            }
            list1.Add((e.TargetKey, w));

            if (!adj.TryGetValue(e.TargetKey, out var list2))
            {
                list2 = [];
                adj[e.TargetKey] = list2;
            }
            list2.Add((e.SourceKey, w * 0.85f));
        }

        var hop1Frontier = new List<(int ActiveIdx, float PathScore)>();
        foreach (var (seedActiveIdx, seedScore) in seedPool.OrderByDescending(kv => kv.Value).Take(BeamWidth))
        {
            string srcKey = _slots[activeSlots[seedActiveIdx]].Row.LogicalKey;
            if (!adj.TryGetValue(srcKey, out var neighbors)) continue;

            foreach (var (targetKey, w) in neighbors.OrderByDescending(n => n.Weight).Take(BeamWidth))
            {
                if (!keyToActiveIdx.TryGetValue(targetKey, out int tgtAIdx)) continue;
                float pathScore = seedScore * Math.Clamp(w, 0.1f, 1.0f);
                float bridged = Hop1Rho * pathScore;
                if (bridged > baseScores.GetValueOrDefault(tgtAIdx))
                {
                    baseScores[tgtAIdx] = bridged;
                }
                hop1Frontier.Add((tgtAIdx, pathScore));
            }
        }

        foreach (var (h1ActiveIdx, h1Score) in hop1Frontier.OrderByDescending(h => h.PathScore).Take(BeamWidth))
        {
            string midKey = _slots[activeSlots[h1ActiveIdx]].Row.LogicalKey;
            if (!adj.TryGetValue(midKey, out var neighbors)) continue;

            foreach (var (targetKey, w) in neighbors.OrderByDescending(n => n.Weight).Take(BeamWidth))
            {
                if (!keyToActiveIdx.TryGetValue(targetKey, out int tgtAIdx)) continue;
                float pathScore = h1Score * Math.Clamp(w, 0.1f, 1.0f);
                float bridged = Hop2Rho * pathScore;
                if (bridged > baseScores.GetValueOrDefault(tgtAIdx))
                {
                    baseScores[tgtAIdx] = bridged;
                }
            }
        }
    }

    private static void TokenizeIntoCompact(
        ReadOnlySpan<char> text,
        Dictionary<uint, float> cjkOut,
        Dictionary<string, float> latinOut,
        float extraMultiplier = 1.0f)
    {
        if (text.IsEmpty) return;

        var latinLookup = latinOut.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> latinBuf = stackalloc char[64];
        int latinLen = 0;
        char prevCjk = '\0';

        void FlushLatin(Span<char> buf, ref int len)
        {
            if (len == 0) return;
            ReadOnlySpan<char> word = StemLatinSpan(buf[..len]);
            if (word.Length >= 2)
            {
                ref float slot = ref CollectionsMarshal.GetValueRefOrAddDefault(latinLookup, word, out _);
                slot += extraMultiplier;
            }
            len = 0;
        }

        foreach (char raw in text)
        {
            if (IsCjkChar(raw))
            {
                FlushLatin(latinBuf, ref latinLen);
                if (!CjkStopwordChars.Contains(raw))
                {
                    ref float uniSlot = ref CollectionsMarshal.GetValueRefOrAddDefault(cjkOut, (uint)raw, out _);
                    uniSlot += UnigramWeight * extraMultiplier;
                }
                if (prevCjk != '\0')
                {
                    uint biKey = ((uint)prevCjk << 16) | raw;
                    ref float biSlot = ref CollectionsMarshal.GetValueRefOrAddDefault(cjkOut, biKey, out _);
                    biSlot += extraMultiplier;
                }
                prevCjk = raw;
            }
            else if (char.IsAsciiLetterOrDigit(raw))
            {
                prevCjk = '\0';
                if (latinLen < latinBuf.Length)
                {
                    latinBuf[latinLen++] = char.ToLowerInvariant(raw);
                }
            }
            else
            {
                prevCjk = '\0';
                FlushLatin(latinBuf, ref latinLen);
            }
        }
        FlushLatin(latinBuf, ref latinLen);
    }

    public static Dictionary<string, float> TokenizeWeighted(ReadOnlySpan<char> text)
    {
        var weights = new Dictionary<string, float>(StringComparer.Ordinal);
        if (text.IsEmpty)
        {
            return weights;
        }

        var lookup = weights.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> latinBuf = stackalloc char[64];
        int latinLen = 0;
        char? prevCjk = null;

        void FlushLatin(Span<char> buf, ref int len)
        {
            if (len == 0) return;
            ReadOnlySpan<char> word = StemLatinSpan(buf[..len]);
            if (word.Length >= 2)
            {
                ref float slot = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, word, out _);
                slot += 1.0f;
            }
            len = 0;
        }

        Span<char> uniSpan = stackalloc char[1];
        Span<char> biSpan = stackalloc char[2];

        foreach (char raw in text)
        {
            if (IsCjkChar(raw))
            {
                FlushLatin(latinBuf, ref latinLen);
                uniSpan[0] = raw;
                string uniKey = new(uniSpan);
                if (!CjkStopwords.Contains(uniKey))
                {
                    weights[uniKey] = weights.GetValueOrDefault(uniKey) + UnigramWeight;
                }
                if (prevCjk is { } p)
                {
                    biSpan[0] = p;
                    biSpan[1] = raw;
                    ref float biSlot = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, biSpan, out _);
                    biSlot += 1.0f;
                }
                prevCjk = raw;
            }
            else if (char.IsAsciiLetterOrDigit(raw))
            {
                prevCjk = null;
                if (latinLen < latinBuf.Length)
                {
                    latinBuf[latinLen++] = char.ToLowerInvariant(raw);
                }
            }
            else
            {
                prevCjk = null;
                FlushLatin(latinBuf, ref latinLen);
            }
        }
        FlushLatin(latinBuf, ref latinLen);
        return weights;
    }

    private static ReadOnlySpan<char> StemLatinSpan(ReadOnlySpan<char> token)
    {
        if (token.Length > 4 && token.EndsWith("ing", StringComparison.Ordinal)) return token[..^3];
        if (token.Length > 3 && token.EndsWith("ed", StringComparison.Ordinal)) return token[..^2];
        if (token.Length > 3 && token.EndsWith("es", StringComparison.Ordinal)) return token[..^2];
        if (token.Length > 3 && token[^1] == 's' && token[^2] != 's') return token[..^1];
        return token;
    }

    private static bool IsCjkChar(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF');

    public static RetrievalIntent ClassifyIntent(ReadOnlySpan<char> query)
    {
        string q = query.ToString();
        if (q.Contains("为什么", StringComparison.Ordinal) || q.Contains("因为", StringComparison.Ordinal) ||
            q.Contains("导致", StringComparison.Ordinal) || q.Contains("怎么会", StringComparison.Ordinal))
        {
            return RetrievalIntent.Causal;
        }
        if (q.Contains("什么时候", StringComparison.Ordinal) || q.Contains("上次", StringComparison.Ordinal) ||
            q.Contains("之前", StringComparison.Ordinal) || q.Contains("昨天", StringComparison.Ordinal) ||
            q.Contains("几天", StringComparison.Ordinal))
        {
            return RetrievalIntent.Temporal;
        }
        if (q.Contains("秘密", StringComparison.Ordinal) || q.Contains("约定", StringComparison.Ordinal) ||
            q.Contains("关系", StringComparison.Ordinal) || q.Contains("瞒", StringComparison.Ordinal))
        {
            return RetrievalIntent.Relational;
        }
        return RetrievalIntent.Factual;
    }

    private static string ExtractDocText(CowRecordHeader row) => row switch
    {
        SensoryEskRow esk => BuildEskDocText(esk),
        LifecycleFactRow lf => lf.FactText,
        _ => string.Empty
    };

    private static string BuildEskDocText(SensoryEskRow esk)
    {
        bool hasTactile = !esk.TactileCues.IsDefaultOrEmpty;
        bool hasOlf = !esk.OlfactoryCues.IsDefaultOrEmpty;
        bool hasTherm = !esk.ThermalCues.IsDefaultOrEmpty;
        bool hasAud = !esk.AuditorySilenceCues.IsDefaultOrEmpty;
        string evidence = (esk.MicroSceneEvidence ?? string.Empty).Trim();
        string quote = (esk.VerbatimQuote ?? string.Empty).Trim();
        bool hasQuote = quote.Length > 0;

        string primaryText;
        if (!hasQuote)
        {
            primaryText = evidence;
        }
        else if (evidence.Length == 0 || quote.Contains(evidence, StringComparison.Ordinal))
        {
            primaryText = quote;
        }
        else if (evidence.Contains(quote, StringComparison.Ordinal))
        {
            primaryText = evidence;
        }
        else
        {
            primaryText = string.Concat(evidence, " ", quote);
        }

        if (!hasTactile && !hasOlf && !hasTherm && !hasAud)
        {
            return primaryText;
        }

        var sb = new System.Text.StringBuilder(primaryText.Length + 64);
        sb.Append(primaryText);
        if (hasTactile) foreach (string s in esk.TactileCues) sb.Append(' ').Append(s);
        if (hasOlf) foreach (string s in esk.OlfactoryCues) sb.Append(' ').Append(s);
        if (hasTherm) foreach (string s in esk.ThermalCues) sb.Append(' ').Append(s);
        if (hasAud) foreach (string s in esk.AuditorySilenceCues) sb.Append(' ').Append(s);
        return sb.ToString();
    }

    private bool TryGetLru(CacheKey key, out RetrievalResult? value)
    {
        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = null;
            return false;
        }
    }

    private void PutLru(CacheKey key, RetrievalResult value)
    {
        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var existing))
            {
                _lruList.Remove(existing);
                existing.Value = (key, value);
                _lruList.AddFirst(existing);
                return;
            }

            if (_lruMap.Count >= _lruCapacity && _lruList.Last is { } last)
            {
                _lruMap.Remove(last.Value.Key);
                _lruList.RemoveLast();
            }

            var node = new LinkedListNode<(CacheKey Key, RetrievalResult Value)>((key, value));
            _lruList.AddFirst(node);
            _lruMap[key] = node;
        }
    }

    private readonly record struct PostingEntry(int Slot, float Tf);

    private sealed class BoxedSlot(int slot)
    {
        public readonly int Slot = slot;
    }

    private readonly record struct SlotMeta(
        CowRecordHeader Row,
        string DocText,
        float DocLength,
        bool IsArchived,
        bool IsEsk,
        bool IsPublicWorld,
        string[] EffectiveAudience,
        float[] EncStateVec,
        LifecycleStateView? StateView,
        float Valence,
        float UnresolvedConflict,
        float ArousalNorm,
        float StcRescueBoost,
        MemoryDecayTier DecayTier);

    private readonly record struct CacheKey(
        uint HeadNodeId,
        string ViewerActorId,
        uint QueryHash,
        bool IsTheatreMode,
        bool HasOverrides);
}
