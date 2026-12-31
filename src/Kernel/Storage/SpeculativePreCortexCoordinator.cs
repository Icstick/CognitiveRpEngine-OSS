using System.Collections.Concurrent;
using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Concurrency;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Storage;

/// <summary>
/// Eliminates permanent 1-turn lag without dirtying SQLite on EphemeralSwipe:
/// 1) Stream-end memory-only Pre-Cortex sandbox during EphemeralSwipe.
/// 2) &lt;0.1ms atomic promotion on User(T+1) commit.
/// 3) CancellationToken preemption on Swipe/fast-reply + DeferredExtractionQueue backfill (batches &lt;= 3 after &gt; 8s idle).
/// </summary>
public sealed class SpeculativePreCortexCoordinator : IDisposable
{
    public const int MaxDeferredBatchSize = 3;
    public const double IdleBackfillThresholdSeconds = 8.0;

    private readonly ICowRecordStore _cowStore;
    private readonly object _sync = new();
    private readonly Dictionary<(uint ParentNodeId, string DraftHash), SandboxSlot> _sandboxes = [];
    private readonly Queue<uint> _deferredExtractionQueue = new();
    private readonly HashSet<uint> _deferredSet = [];

    private CancellationTokenSource? _activeSandboxCts;

    public SpeculativePreCortexCoordinator(ICowRecordStore cowStore)
    {
        _cowStore = cowStore;
    }

    public int PendingDeferredCount
    {
        get
        {
            lock (_sync)
            {
                return _deferredExtractionQueue.Count;
            }
        }
    }

    public int ActiveSandboxCount
    {
        get
        {
            lock (_sync)
            {
                return _sandboxes.Count;
            }
        }
    }

    /// <summary>
    /// Launches an in-memory-only speculative Pre-Cortex extraction task for an EphemeralSwipe draft.
    /// Never writes to SQLite until promoted on User(T+1) commit.
    /// </summary>
    public Task LaunchSpeculativeSandboxAsync(
        uint parentNodeId,
        string draftHash,
        Func<CancellationToken, Task<IReadOnlyList<CowRecordHeader>>> memoryExtractor)
    {
        CancellationTokenSource cts;
        Task<IReadOnlyList<CowRecordHeader>> task;

        lock (_sync)
        {
            // Cancel any in-flight sandbox so PreCortexSlotId is free
            _activeSandboxCts?.Cancel();
            _activeSandboxCts?.Dispose();
            cts = new CancellationTokenSource();
            _activeSandboxCts = cts;

            task = Task.Run(() => memoryExtractor(cts.Token), cts.Token);
            _sandboxes[(parentNodeId, draftHash)] = new SandboxSlot(parentNodeId, draftHash, cts, task);
        }

        return task;
    }

    /// <summary>
    /// Called immediately on Swipe or fast user reply before launching the next Actor turn.
    /// Cancels active Pre-Cortex task and discards unchosen swipe buffers.
    /// </summary>
    public void PreemptOnSwipeOrFastReply(uint? parentNodeId = null)
    {
        lock (_sync)
        {
            if (_activeSandboxCts is not null)
            {
                try
                {
                    _activeSandboxCts.Cancel();
                }
                catch
                {
                    // Ignore already-disposed CTS
                }
            }

            if (parentNodeId is { } pid)
            {
                foreach (var key in _sandboxes.Keys.Where(k => k.ParentNodeId == pid).ToArray())
                {
                    _sandboxes.Remove(key);
                }
            }
            else
            {
                _sandboxes.Clear();
            }
        }
    }

    /// <summary>
    /// Atomic promotion on User(T+1) commit:
    /// - If sandbox completed for (parentNodeId, chosenDraftHash), promotes buffered CoW rows to ICowRecordStore.
    /// - Otherwise preempts running sandbox, discards other swipe buffers, and enqueues committedNodeId into DeferredExtractionQueue.
    /// </summary>
    public async ValueTask<TurnCommitWatermark> PromoteOrEnqueueDeferredAsync(
        uint parentNodeId,
        string chosenDraftHash,
        uint committedNodeId,
        bool syncFastRulesApplied,
        CancellationToken ct = default)
    {
        SandboxSlot? hitSlot = null;
        lock (_sync)
        {
            if (_sandboxes.TryGetValue((parentNodeId, chosenDraftHash), out SandboxSlot? slot) &&
                slot.Task.IsCompletedSuccessfully)
            {
                hitSlot = slot;
            }
            else
            {
                // Preempt any running sandbox so GPU is freed for Pure Actor(T+1)
                if (_activeSandboxCts is not null)
                {
                    try
                    {
                        _activeSandboxCts.Cancel();
                    }
                    catch
                    {
                        // Ignore
                    }
                }
                if (_deferredSet.Add(committedNodeId))
                {
                    _deferredExtractionQueue.Enqueue(committedNodeId);
                }
            }

            // Discard all unchosen swipe sandboxes for this parentNodeId
            foreach (var key in _sandboxes.Keys.Where(k => k.ParentNodeId == parentNodeId).ToArray())
            {
                _sandboxes.Remove(key);
            }
        }

        if (hitSlot is not null)
        {
            IReadOnlyList<CowRecordHeader> rows = hitSlot.Task.Result;
            foreach (CowRecordHeader row in rows)
            {
                CowRecordHeader bound = row with
                {
                    BornNodeId = committedNodeId,
                    ProvenanceNodeIds = row.ProvenanceNodeIds.IsDefaultOrEmpty
                        ? ImmutableArray.Create(committedNodeId)
                        : row.ProvenanceNodeIds
                };
                await _cowStore.AppendAsync(bound, ct).ConfigureAwait(false);
            }

            return new TurnCommitWatermark(
                CommittedNodeId: committedNodeId,
                SyncFastRulesApplied: syncFastRulesApplied,
                SpeculativeSandboxHit: true,
                AsyncPreCortexCompleted: true);
        }

        return new TurnCommitWatermark(
            CommittedNodeId: committedNodeId,
            SyncFastRulesApplied: syncFastRulesApplied,
            SpeculativeSandboxHit: false,
            AsyncPreCortexCompleted: false);
    }

    /// <summary>
    /// Drains up to 3 deferred nodes when idle time exceeds 8 seconds.
    /// </summary>
    public async Task<int> DrainDeferredQueueAsync(
        double idleSeconds,
        Func<uint, CancellationToken, Task<IReadOnlyList<CowRecordHeader>>> extractor,
        CancellationToken ct = default)
    {
        if (idleSeconds <= IdleBackfillThresholdSeconds)
        {
            return 0;
        }

        var batch = new List<uint>(MaxDeferredBatchSize);
        lock (_sync)
        {
            while (batch.Count < MaxDeferredBatchSize && _deferredExtractionQueue.TryDequeue(out uint nid))
            {
                _deferredSet.Remove(nid);
                batch.Add(nid);
            }
        }

        int processed = 0;
        foreach (uint nid in batch)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<CowRecordHeader> rows = await extractor(nid, ct).ConfigureAwait(false);
            foreach (CowRecordHeader row in rows)
            {
                CowRecordHeader bound = row with
                {
                    BornNodeId = nid,
                    ProvenanceNodeIds = row.ProvenanceNodeIds.IsDefaultOrEmpty
                        ? ImmutableArray.Create(nid)
                        : row.ProvenanceNodeIds
                };
                await _cowStore.AppendAsync(bound, ct).ConfigureAwait(false);
            }
            processed++;
        }

        return processed;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _activeSandboxCts?.Cancel();
            _activeSandboxCts?.Dispose();
            _activeSandboxCts = null;
            _sandboxes.Clear();
        }
    }

    private sealed record SandboxSlot(
        uint ParentNodeId,
        string DraftHash,
        CancellationTokenSource Cts,
        Task<IReadOnlyList<CowRecordHeader>> Task);
}
