using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using Microsoft.Data.Sqlite;

namespace CognitiveRp.Kernel.Storage;

public sealed record BranchRef(
    string Name,
    uint HeadNodeId,
    ImmutableRowBitmap AncestorsBitmap,
    ImmutableRowBitmap VisibleRowBitmap,
    int TurnCount);

public sealed record EphemeralSwipeDraft(
    string DraftId,
    Guid SessionId,
    uint ParentNodeId,
    string DraftHash,
    string Text,
    TurnEnvelope? Envelope,
    ImmutableDictionary<string, float> ProposedFastStateDelta,
    double WallTs,
    double? SceneTs,
    string SceneLabel);

public sealed record SparseEdge(
    string SourceKey,
    string TargetKey,
    SparseEdgeKind Kind,
    float Weight,
    uint BornNodeId);

public sealed record PersistedSessionRow(
    Guid SessionId,
    string CharacterId,
    EngineMode Mode,
    double CreatedTs);

public sealed record TimelineHotWindowOptions(
    bool Enabled = true,
    int MaxHotNodesPerSession = 3000,
    double MinHotWindowHours = 72.0,
    int ColdLruCapacity = 512,
    int HistoricalBitmapLruCapacity = 128);

public sealed record TimelineMemoryDiagnostics(
    bool HotWindowEnabled,
    int MaxHotNodesPerSession,
    double MinHotWindowHours,
    int HotNodesInRam,
    int HotEnvelopesInRam,
    int CachedBitmapsInRam,
    int ColdNodeLruCount,
    int ColdEnvelopeLruCount,
    long ColdSqlNodeLoads,
    long ColdSqlEnvelopeLoads);

public sealed class TimelineDagStore : ITimelineReadStore, ICowRecordStore, IProactiveQueueStore
{
    public const int CheckpointInterval = 32;
    private const int PruneCommitCadence = 128;

    private readonly SqliteSingleWriterActor? _db;
    private readonly object _sync = new();
    private TimelineHotWindowOptions _hotWindowOptions;

    private readonly Dictionary<Guid, PersistedSessionRow> _persistedSessions = [];

    private readonly Dictionary<uint, TimelineNode> _nodes = [];
    private readonly Dictionary<string, TurnEnvelope> _envelopes = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, CowRecordHeader> _rows = [];
    private readonly Dictionary<uint, HashSet<uint>> _rowRetirements = [];
    private readonly Dictionary<Guid, Dictionary<string, BranchRef>> _branches = [];
    private readonly Dictionary<Guid, string> _activeBranchName = [];
    private readonly Dictionary<(Guid SessionId, uint ParentNodeId), List<EphemeralSwipeDraft>> _ephemeralSwipes = [];
    private readonly Dictionary<string, ProactiveQueueSnapshot> _proactiveQueues = new(StringComparer.Ordinal);
    private readonly List<SparseEdge> _sparseEdges = [];
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _sessionCommitGates = new();

    // Per-node snapshots of AncestorsBitmap & VisibleRowBitmap (branch heads + genesis when HotWindow is enabled)
    private readonly Dictionary<uint, ImmutableRowBitmap> _nodeAncestors = [];
    private readonly Dictionary<uint, ImmutableRowBitmap> _nodeVisibleRows = [];

    // Bounded LRU caches for cold SQLite lookups and historical non-head node bitmaps
    private readonly BoundedLruCache<uint, TimelineNode> _coldNodesLru;
    private readonly BoundedLruCache<string, TurnEnvelope> _coldEnvelopesLru;
    private readonly BoundedLruCache<uint, (ImmutableRowBitmap Anc, ImmutableRowBitmap Vis)> _historicalBitmapsLru;
    private readonly Dictionary<Guid, int> _commitsSinceLastPrune = [];
    private long _coldSqlNodeLoads;
    private long _coldSqlEnvelopeLoads;

    // Baseline parameters per session/character for deterministic replay
    private readonly Dictionary<Guid, (IReadOnlyDictionary<string, double> Baselines, IReadOnlyDictionary<string, double> HalfLives, IReadOnlyDictionary<string, double> Floors)> _sessionDynamics = [];

    private uint _nextNodeId = 1;
    private uint _nextRowId = 1;

    public TimelineDagStore(SqliteSingleWriterActor? db = null, TimelineHotWindowOptions? hotWindowOptions = null)
    {
        _db = db;
        _hotWindowOptions = SanitizeHotWindowOptions(hotWindowOptions ?? new TimelineHotWindowOptions());
        _coldNodesLru = new BoundedLruCache<uint, TimelineNode>(_hotWindowOptions.ColdLruCapacity);
        _coldEnvelopesLru = new BoundedLruCache<string, TurnEnvelope>(_hotWindowOptions.ColdLruCapacity);
        _historicalBitmapsLru = new BoundedLruCache<uint, (ImmutableRowBitmap, ImmutableRowBitmap)>(_hotWindowOptions.HistoricalBitmapLruCapacity);
    }

    public TimelineHotWindowOptions HotWindowOptions
    {
        get { lock (_sync) { return _hotWindowOptions; } }
    }

    public void UpdateHotWindowOptions(TimelineHotWindowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        TimelineHotWindowOptions sanitized = SanitizeHotWindowOptions(options);
        lock (_sync)
        {
            _hotWindowOptions = sanitized;
            if (sanitized.Enabled && _db is not null)
            {
                foreach (Guid sid in _branches.Keys.ToArray())
                {
                    PruneSessionHotWindowLocked(sid);
                }
            }
        }
    }

    public TimelineMemoryDiagnostics GetMemoryDiagnostics()
    {
        lock (_sync)
        {
            return new TimelineMemoryDiagnostics(
                HotWindowEnabled: _hotWindowOptions.Enabled,
                MaxHotNodesPerSession: _hotWindowOptions.MaxHotNodesPerSession,
                MinHotWindowHours: _hotWindowOptions.MinHotWindowHours,
                HotNodesInRam: _nodes.Count,
                HotEnvelopesInRam: _envelopes.Count,
                CachedBitmapsInRam: _nodeAncestors.Count + _historicalBitmapsLru.Count,
                ColdNodeLruCount: _coldNodesLru.Count,
                ColdEnvelopeLruCount: _coldEnvelopesLru.Count,
                ColdSqlNodeLoads: _coldSqlNodeLoads,
                ColdSqlEnvelopeLoads: _coldSqlEnvelopeLoads);
        }
    }

    private static TimelineHotWindowOptions SanitizeHotWindowOptions(TimelineHotWindowOptions opt) =>
        new(
            Enabled: opt.Enabled,
            MaxHotNodesPerSession: Math.Clamp(opt.MaxHotNodesPerSession, 16, 200_000),
            MinHotWindowHours: Math.Clamp(opt.MinHotWindowHours, 0.0, 720.0),
            ColdLruCapacity: Math.Clamp(opt.ColdLruCapacity, 32, 8192),
            HistoricalBitmapLruCapacity: Math.Clamp(opt.HistoricalBitmapLruCapacity, 16, 2048));

    public async Task InitializeAndLoadAsync(CancellationToken ct = default)
    {
        if (_db is null)
        {
            return;
        }

        await _db.EnsureSchemaAsync(ct).ConfigureAwait(false);
        using SqliteConnection conn = _db.OpenReadOnlyConnection();

        lock (_sync)
        {
            _persistedSessions.Clear();
            _nodes.Clear();
            _envelopes.Clear();
            _rows.Clear();
            _rowRetirements.Clear();
            _branches.Clear();
            _activeBranchName.Clear();
            _nodeAncestors.Clear();
            _nodeVisibleRows.Clear();
            _coldNodesLru.Clear();
            _coldEnvelopesLru.Clear();
            _historicalBitmapsLru.Clear();
            _commitsSinceLastPrune.Clear();
            _proactiveQueues.Clear();
            _sparseEdges.Clear();
            _nextNodeId = 1;
            _nextRowId = 1;

            // Load persisted session metadata
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT session_id, character_id, mode, created_ts FROM sessions ORDER BY created_ts ASC;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (Guid.TryParse(r.GetString(0), out Guid sid))
                    {
                        _persistedSessions[sid] = new PersistedSessionRow(
                            sid,
                            r.GetString(1),
                            (EngineMode)r.GetInt32(2),
                            r.GetDouble(3));
                    }
                }
            }

            // Load cow_records ordered by row_id
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT row_id, retired_at_node_id, payload_json FROM cow_records ORDER BY row_id ASC;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    uint rowId = (uint)r.GetInt64(0);
                    uint? retiredAt = r.IsDBNull(1) ? null : (uint)r.GetInt64(1);
                    CowRecordHeader row = KernelCowJsonContext.DeserializeCowRecord(r.GetString(2));
                    if (retiredAt is not null)
                    {
                        AddRetirementLocked(rowId, retiredAt.Value);
                    }
                    if (row.RetiredAtNodeId is { } embeddedRet)
                    {
                        AddRetirementLocked(rowId, embeddedRet);
                    }
                    _rows[rowId] = row.RetiredAtNodeId is not null ? WithRetiredAt(row, null) : row;
                    if (rowId >= _nextRowId) _nextRowId = rowId + 1;
                }
            }

            // Load branch-scoped cow_retirements
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT row_id, retired_at_node_id FROM cow_retirements;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    uint rowId = (uint)r.GetInt64(0);
                    uint retNodeId = (uint)r.GetInt64(1);
                    AddRetirementLocked(rowId, retNodeId);
                }
            }

            // Load raw branch_refs
            var rawBranches = new List<(Guid SessionId, string BranchName, uint HeadNodeId, int TurnCount, bool IsActive)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT session_id, branch_name, head_node_id, turn_count, is_active FROM branch_refs;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    rawBranches.Add((
                        Guid.Parse(r.GetString(0)),
                        r.GetString(1),
                        (uint)r.GetInt64(2),
                        r.GetInt32(3),
                        r.GetInt32(4) != 0));
                }
            }

            if (_hotWindowOptions.Enabled)
            {
                // Hot-window startup: scan lightweight node skeleton first to compute exact branch bitmaps and hot-window set
                var parentById = new Dictionary<uint, uint>();
                var wallTsById = new Dictionary<uint, double>();
                var hasCkpt = new HashSet<uint>();
                var genesisBySession = new Dictionary<Guid, uint>();

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT node_id, parent_id, session_id, turn_seq, wall_ts, (state_checkpoint_json IS NOT NULL)
                        FROM timeline_nodes ORDER BY node_id ASC;
                        """;
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        uint nodeId = (uint)r.GetInt64(0);
                        if (nodeId >= _nextNodeId) _nextNodeId = nodeId + 1;
                        if (!r.IsDBNull(1))
                        {
                            parentById[nodeId] = (uint)r.GetInt64(1);
                        }
                        else if (Guid.TryParse(r.GetString(2), out Guid gsid))
                        {
                            genesisBySession[gsid] = nodeId;
                        }
                        wallTsById[nodeId] = r.GetDouble(4);
                        if (r.GetInt32(5) != 0)
                        {
                            hasCkpt.Add(nodeId);
                        }
                    }
                }

                var hotNodeIds = new HashSet<uint>();
                foreach (uint genId in genesisBySession.Values)
                {
                    hotNodeIds.Add(genId);
                    ImmutableRowBitmap genAnc = ImmutableRowBitmap.Empty.WithAdded(genId);
                    _nodeAncestors[genId] = genAnc;
                    _nodeVisibleRows[genId] = ComputeVisibleRowsForAncestorsLocked(genAnc);
                }

                int maxHot = _hotWindowOptions.MaxHotNodesPerSession;
                double minWindowSec = _hotWindowOptions.MinHotWindowHours * 3600.0;

                foreach (var (sessionId, branchName, headNodeId, turnCount, isActive) in rawBranches)
                {
                    if (!_branches.TryGetValue(sessionId, out var sessionBranches))
                    {
                        sessionBranches = new Dictionary<string, BranchRef>(StringComparer.Ordinal);
                        _branches[sessionId] = sessionBranches;
                    }

                    ImmutableRowBitmap anc = ImmutableRowBitmap.Empty;
                    ImmutableRowBitmap vis = ImmutableRowBitmap.Empty;
                    if (headNodeId != 0 && wallTsById.ContainsKey(headNodeId))
                    {
                        var ancIds = new List<uint>();
                        uint cursor = headNodeId;
                        while (true)
                        {
                            ancIds.Add(cursor);
                            if (!parentById.TryGetValue(cursor, out uint pid) || pid == 0 || pid == cursor)
                            {
                                break;
                            }
                            cursor = pid;
                        }

                        anc = ImmutableRowBitmap.FromBulk(ancIds);
                        vis = ComputeVisibleRowsForAncestorsLocked(anc);
                        _nodeAncestors[headNodeId] = anc;
                        _nodeVisibleRows[headNodeId] = vis;

                        double headWallTs = wallTsById[headNodeId];
                        double minWallTs = headWallTs - minWindowSec;
                        bool searchingCheckpoint = false;
                        int extraSteps = 0;

                        for (int i = 0; i < ancIds.Count; i++)
                        {
                            uint nid = ancIds[i];
                            if (!searchingCheckpoint)
                            {
                                hotNodeIds.Add(nid);
                                bool withinCount = (i + 1) < maxHot;
                                bool withinTime = minWindowSec > 0.0 && wallTsById.GetValueOrDefault(nid, 0.0) >= minWallTs;
                                if (!withinCount && !withinTime)
                                {
                                    if (hasCkpt.Contains(nid))
                                    {
                                        break;
                                    }
                                    searchingCheckpoint = true;
                                }
                            }
                            else
                            {
                                hotNodeIds.Add(nid);
                                extraSteps++;
                                if (hasCkpt.Contains(nid) || extraSteps >= CheckpointInterval)
                                {
                                    break;
                                }
                            }
                        }
                    }

                    sessionBranches[branchName] = new BranchRef(branchName, headNodeId, anc, vis, turnCount);
                    if (isActive)
                    {
                        _activeBranchName[sessionId] = branchName;
                    }
                }

                // Materialize ONLY hot TimelineNodes (zero string/JSON allocations for cold rows)
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT node_id, parent_id, session_id, mode, turn_seq, wall_ts, scene_ts,
                               scene_label, envelope_id, fast_state_delta_json, state_checkpoint_json,
                               commit_state, tainted_turn
                        FROM timeline_nodes ORDER BY node_id ASC;
                        """;
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        uint nodeId = (uint)r.GetInt64(0);
                        if (!hotNodeIds.Contains(nodeId))
                        {
                            continue;
                        }
                        _nodes[nodeId] = ReadTimelineNode(r);
                    }
                }

                // Materialize ONLY hot TurnEnvelopes (check integer node_id before reading payload_json!)
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT node_id, payload_json FROM turn_envelopes;";
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        uint nodeId = (uint)r.GetInt64(0);
                        if (!hotNodeIds.Contains(nodeId))
                        {
                            continue;
                        }
                        TurnEnvelope? env = JsonSerializer.Deserialize(r.GetString(1), KernelCowJsonContext.Default.TurnEnvelope);
                        if (env is not null)
                        {
                            _envelopes[env.EnvelopeId] = env;
                        }
                    }
                }
            }
            else
            {
                // Full-load fallback mode (HotWindowOptions.Enabled == false)
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT node_id, parent_id, session_id, mode, turn_seq, wall_ts, scene_ts,
                               scene_label, envelope_id, fast_state_delta_json, state_checkpoint_json,
                               commit_state, tainted_turn
                        FROM timeline_nodes ORDER BY node_id ASC;
                        """;
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        TimelineNode node = ReadTimelineNode(r);
                        _nodes[node.NodeId] = node;
                        if (node.NodeId >= _nextNodeId) _nextNodeId = node.NodeId + 1;

                        ImmutableRowBitmap anc = node.ParentId is { } pid && _nodeAncestors.TryGetValue(pid, out var pAnc)
                            ? pAnc.WithAdded(node.NodeId)
                            : ImmutableRowBitmap.Empty.WithAdded(node.NodeId);
                        _nodeAncestors[node.NodeId] = anc;

                        ImmutableRowBitmap vis = node.ParentId is { } pid2 && _nodeVisibleRows.TryGetValue(pid2, out var pVis)
                            ? pVis
                            : ImmutableRowBitmap.Empty;
                        _nodeVisibleRows[node.NodeId] = vis;
                    }
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT payload_json FROM turn_envelopes;";
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        TurnEnvelope? env = JsonSerializer.Deserialize(r.GetString(0), KernelCowJsonContext.Default.TurnEnvelope);
                        if (env is not null)
                        {
                            _envelopes[env.EnvelopeId] = env;
                        }
                    }
                }

                RecomputeAllNodeVisibleBitmaps();

                foreach (var (sessionId, branchName, headNodeId, turnCount, isActive) in rawBranches)
                {
                    if (!_branches.TryGetValue(sessionId, out var sessionBranches))
                    {
                        sessionBranches = new Dictionary<string, BranchRef>(StringComparer.Ordinal);
                        _branches[sessionId] = sessionBranches;
                    }

                    ImmutableRowBitmap anc = headNodeId != 0 && _nodeAncestors.TryGetValue(headNodeId, out var a) ? a : ImmutableRowBitmap.Empty;
                    ImmutableRowBitmap vis = headNodeId != 0 && _nodeVisibleRows.TryGetValue(headNodeId, out var v) ? v : ImmutableRowBitmap.Empty;
                    sessionBranches[branchName] = new BranchRef(branchName, headNodeId, anc, vis, turnCount);
                    if (isActive)
                    {
                        _activeBranchName[sessionId] = branchName;
                    }
                }
            }

            // Load sparse_edges
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT source_key, target_key, edge_kind, weight, born_node_id FROM sparse_edges;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    _sparseEdges.Add(new SparseEdge(
                        r.GetString(0),
                        r.GetString(1),
                        (SparseEdgeKind)r.GetInt32(2),
                        r.GetFloat(3),
                        (uint)r.GetInt64(4)));
                }
            }

            // Load proactive_queue
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT session_key, payload_json FROM proactive_queue;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ProactiveQueueSnapshot? snap = JsonSerializer.Deserialize(r.GetString(1), KernelCowJsonContext.Default.ProactiveQueueSnapshot);
                    if (snap is not null)
                    {
                        _proactiveQueues[r.GetString(0)] = snap;
                    }
                }
            }
        }
    }

    public async Task<BranchRef> CreateSessionAsync(
        Guid sessionId,
        string characterId,
        EngineMode mode,
        double createdWallTs,
        ImmutableDictionary<string, float>? initialState = null,
        CancellationToken ct = default)
    {
        var rootState = initialState ?? StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines);
        TimelineNode rootNode;
        BranchRef mainBranch;

        lock (_sync)
        {
            uint rootId = _nextNodeId++;
            string envId = $"env_root_{rootId}";
            rootNode = new TimelineNode(
                rootId,
                null,
                sessionId,
                mode,
                TurnSeq: 0,
                WallTs: createdWallTs,
                SceneTs: mode == EngineMode.NarrativeRp ? 0.0 : null,
                SceneLabel: "genesis",
                EnvelopeId: envId,
                FastStateDelta: ImmutableDictionary<string, float>.Empty,
                StateCheckpoint: rootState,
                CommitState: CommitState.Committed);

            _nodes[rootId] = rootNode;
            var anc = ImmutableRowBitmap.Empty.WithAdded(rootId);
            _nodeAncestors[rootId] = anc;
            _nodeVisibleRows[rootId] = ImmutableRowBitmap.Empty;

            mainBranch = new BranchRef("main", rootId, anc, ImmutableRowBitmap.Empty, 0);
            _branches[sessionId] = new Dictionary<string, BranchRef>(StringComparer.Ordinal) { ["main"] = mainBranch };
            _activeBranchName[sessionId] = "main";
            _persistedSessions[sessionId] = new PersistedSessionRow(sessionId, characterId, mode, createdWallTs);
        }

        if (_db is not null)
        {
            string deltaJson = JsonSerializer.Serialize(rootNode.FastStateDelta, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
            string ckptJson = JsonSerializer.Serialize(rootNode.StateCheckpoint!, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR REPLACE INTO sessions(session_id, character_id, mode, created_ts) VALUES (@sid, @cid, @m, @ts);";
                    cmd.Parameters.AddWithValue("@sid", sessionId.ToString());
                    cmd.Parameters.AddWithValue("@cid", characterId);
                    cmd.Parameters.AddWithValue("@m", (int)mode);
                    cmd.Parameters.AddWithValue("@ts", createdWallTs);
                    cmd.ExecuteNonQuery();
                }
                InsertTimelineNode(conn, tx, rootNode, deltaJson, ckptJson);
                UpsertBranchRef(conn, tx, sessionId, mainBranch, isActive: true);
            }, ct).ConfigureAwait(false);
        }

        return mainBranch;
    }

    public IReadOnlyList<PersistedSessionRow> GetPersistedSessions()
    {
        lock (_sync)
        {
            return [.. _persistedSessions.Values.OrderBy(s => s.CreatedTs)];
        }
    }

    /// <summary>
    /// Persists an explicit state calibration checkpoint (e.g. /soul set, /soul reset, soul_state.json import)
    /// as a zero-span system node at exact wallTs without altering user-visible TurnCount.
    /// </summary>
    public async Task<TimelineNode?> RecordStateCalibrationAsync(
        Guid sessionId,
        EngineMode mode,
        double wallTs,
        ImmutableDictionary<string, float> calibratedState,
        CancellationToken ct = default)
    {
        SemaphoreSlim gate = _sessionCommitGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TimelineNode node;
            BranchRef updatedBranch;
            TurnEnvelope storedEnvelope;

            lock (_sync)
            {
                if (!_branches.TryGetValue(sessionId, out var sessionBranches) ||
                    !_activeBranchName.TryGetValue(sessionId, out string? activeBranch) ||
                    !sessionBranches.TryGetValue(activeBranch, out BranchRef? current))
                {
                    return null;
                }

                uint nodeId = _nextNodeId++;
                TimelineNode parent = GetOrLoadNodeLocked(current.HeadNodeId)
                    ?? throw new InvalidOperationException($"Head node {current.HeadNodeId} not found for session {sessionId}.");
                string envId = $"env_cal_{nodeId}_{Guid.NewGuid():N}";
                storedEnvelope = new TurnEnvelope(
                    EnvelopeId: envId,
                    NodeId: nodeId,
                    SceneId: "state_calibration",
                    SpeakerId: "system",
                    PresentCast: ImmutableArray<string>.Empty,
                    ImpairedCast: ImmutableDictionary<string, string>.Empty,
                    Spans: ImmutableArray<ChannelSpan>.Empty,
                    WallTs: wallTs,
                    SceneTs: parent.SceneTs ?? 0.0);
                _envelopes[envId] = storedEnvelope;

                node = new TimelineNode(
                    nodeId,
                    parent.NodeId,
                    sessionId,
                    mode,
                    parent.TurnSeq,
                    wallTs,
                    parent.SceneTs,
                    "state_calibration",
                    envId,
                    ImmutableDictionary<string, float>.Empty,
                    calibratedState,
                    CommitState.Committed,
                    TaintedTurn: false);

                _nodes[nodeId] = node;
                ImmutableRowBitmap nextAnc = current.AncestorsBitmap.WithAdded(nodeId);
                ImmutableRowBitmap nextVis = current.VisibleRowBitmap;
                _nodeAncestors[nodeId] = nextAnc;
                _nodeVisibleRows[nodeId] = nextVis;

                updatedBranch = new BranchRef(activeBranch, nodeId, nextAnc, nextVis, current.TurnCount);
                sessionBranches[activeBranch] = updatedBranch;
                TrimSupersededNodeBitmapLocked(sessionBranches, parent);
            }

            if (_db is not null)
            {
                string deltaJson = JsonSerializer.Serialize(node.FastStateDelta, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
                string ckptJson = JsonSerializer.Serialize(node.StateCheckpoint!, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
                string envJson = JsonSerializer.Serialize(storedEnvelope, KernelCowJsonContext.Default.TurnEnvelope);

                await _db.ExecuteWriteAsync((conn, tx) =>
                {
                    InsertTimelineNode(conn, tx, node, deltaJson, ckptJson);
                    using (var envCmd = conn.CreateCommand())
                    {
                        envCmd.Transaction = tx;
                        envCmd.CommandText = "INSERT OR REPLACE INTO turn_envelopes(envelope_id, node_id, payload_json) VALUES (@eid, @nid, @json);";
                        envCmd.Parameters.AddWithValue("@eid", storedEnvelope.EnvelopeId);
                        envCmd.Parameters.AddWithValue("@nid", node.NodeId);
                        envCmd.Parameters.AddWithValue("@json", envJson);
                        envCmd.ExecuteNonQuery();
                    }
                    UpsertBranchRef(conn, tx, sessionId, updatedBranch, isActive: true);
                }, ct).ConfigureAwait(false);
            }

            return node;
        }
        finally
        {
            gate.Release();
        }
    }

    public void ConfigureSessionDynamics(
        Guid sessionId,
        IReadOnlyDictionary<string, double> baselines,
        IReadOnlyDictionary<string, double> halfLivesSeconds,
        IReadOnlyDictionary<string, double> floors)
    {
        lock (_sync)
        {
            _sessionDynamics[sessionId] = (baselines, halfLivesSeconds, floors);
        }
    }

    public async Task<TimelineNode> CommitTurnAsync(
        Guid sessionId,
        EngineMode mode,
        double wallTs,
        double? sceneTs,
        string sceneLabel,
        TurnEnvelope envelope,
        ImmutableDictionary<string, float> fastStateDelta,
        bool taintedTurn = false,
        string? branchName = null,
        CancellationToken ct = default)
    {
        SemaphoreSlim gate = _sessionCommitGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TimelineNode node;
            BranchRef updatedBranch;
            TurnEnvelope storedEnvelope;
            bool isTargetActive;

            lock (_sync)
            {
                if (!_branches.TryGetValue(sessionId, out var sessionBranches))
                {
                    throw new InvalidOperationException($"Session {sessionId} has not been created.");
                }

                string activeBranch = _activeBranchName[sessionId];
                string targetBranch = branchName ?? activeBranch;
                isTargetActive = string.Equals(targetBranch, activeBranch, StringComparison.Ordinal);
                if (!sessionBranches.TryGetValue(targetBranch, out BranchRef? current))
                {
                    throw new InvalidOperationException($"Branch '{targetBranch}' not found for session {sessionId}.");
                }

                uint nodeId = _nextNodeId++;
                TimelineNode parent = GetOrLoadNodeLocked(current.HeadNodeId)
                    ?? throw new InvalidOperationException($"Head node {current.HeadNodeId} not found for session {sessionId}.");
                int turnSeq = parent.TurnSeq + 1;

                storedEnvelope = envelope with { NodeId = nodeId };
                _envelopes[storedEnvelope.EnvelopeId] = storedEnvelope;

                // Compute next state and persist StateCheckpoint every M = 32 depth steps
                ImmutableDictionary<string, float>? checkpoint = null;
                if (turnSeq % CheckpointInterval == 0)
                {
                    var priorAnchor = ReconstructAnchorLocked(parent.NodeId);
                    var evolvedAnchor = AdvanceAndApplyDeltaLocked(sessionId, priorAnchor, parent.WallTs, wallTs, mode, fastStateDelta);
                    checkpoint = StateModulationMath.ProjectStateReadOnly(evolvedAnchor, 0.0);
                }

                node = new TimelineNode(
                    nodeId,
                    parent.NodeId,
                    sessionId,
                    mode,
                    turnSeq,
                    wallTs,
                    sceneTs,
                    sceneLabel,
                    storedEnvelope.EnvelopeId,
                    fastStateDelta,
                    checkpoint,
                    CommitState.Committed,
                    taintedTurn);

                _nodes[nodeId] = node;
                ImmutableRowBitmap nextAnc = current.AncestorsBitmap.WithAdded(nodeId);
                ImmutableRowBitmap nextVis = current.VisibleRowBitmap;
                _nodeAncestors[nodeId] = nextAnc;
                _nodeVisibleRows[nodeId] = nextVis;

                updatedBranch = new BranchRef(targetBranch, nodeId, nextAnc, nextVis, current.TurnCount + 1);
                sessionBranches[targetBranch] = updatedBranch;
                TrimSupersededNodeBitmapLocked(sessionBranches, parent);

                // Clear ephemeral swipes anchored on parent once committed
                _ephemeralSwipes.Remove((sessionId, parent.NodeId));

                if (_hotWindowOptions.Enabled && _db is not null)
                {
                    int c = _commitsSinceLastPrune.GetValueOrDefault(sessionId, 0) + 1;
                    if (c >= PruneCommitCadence)
                    {
                        _commitsSinceLastPrune[sessionId] = 0;
                        PruneSessionHotWindowLocked(sessionId);
                    }
                    else
                    {
                        _commitsSinceLastPrune[sessionId] = c;
                    }
                }
            }

            if (_db is not null)
            {
                string deltaJson = JsonSerializer.Serialize(node.FastStateDelta, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
                string? ckptJson = node.StateCheckpoint is null
                    ? null
                    : JsonSerializer.Serialize(node.StateCheckpoint, KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
                string envJson = JsonSerializer.Serialize(storedEnvelope, KernelCowJsonContext.Default.TurnEnvelope);

                await _db.ExecuteWriteAsync((conn, tx) =>
                {
                    InsertTimelineNode(conn, tx, node, deltaJson, ckptJson);
                    using (var envCmd = conn.CreateCommand())
                    {
                        envCmd.Transaction = tx;
                        envCmd.CommandText = "INSERT OR REPLACE INTO turn_envelopes(envelope_id, node_id, payload_json) VALUES (@eid, @nid, @json);";
                        envCmd.Parameters.AddWithValue("@eid", storedEnvelope.EnvelopeId);
                        envCmd.Parameters.AddWithValue("@nid", node.NodeId);
                        envCmd.Parameters.AddWithValue("@json", envJson);
                        envCmd.ExecuteNonQuery();
                    }
                    UpsertBranchRef(conn, tx, sessionId, updatedBranch, isActive: isTargetActive);
                }, ct).ConfigureAwait(false);
            }

            return node;
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask MarkNodeTaintedAsync(uint nodeId, bool tainted = true, CancellationToken ct = default)
    {
        lock (_sync)
        {
            TimelineNode? existing = GetOrLoadNodeLocked(nodeId);
            if (existing is null)
            {
                throw new KeyNotFoundException($"TimelineNode {nodeId} not found.");
            }
            TimelineNode updated = existing with { TaintedTurn = tainted };
            if (_nodes.ContainsKey(nodeId))
            {
                _nodes[nodeId] = updated;
            }
            else
            {
                _coldNodesLru.Set(nodeId, updated);
            }
        }

        if (_db is not null)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE timeline_nodes SET tainted_turn = @tainted WHERE node_id = @id;";
                cmd.Parameters.AddWithValue("@tainted", tainted ? 1 : 0);
                cmd.Parameters.AddWithValue("@id", nodeId);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Holds an EphemeralSwipe draft strictly in memory. Never enters VisibleRowBitmap or SQLite until promoted.
    /// </summary>
    public EphemeralSwipeDraft HoldEphemeralSwipe(
        Guid sessionId,
        uint parentNodeId,
        string text,
        TurnEnvelope? envelope = null,
        ImmutableDictionary<string, float>? proposedFastStateDelta = null,
        double wallTs = 0.0,
        double? sceneTs = null,
        string sceneLabel = "")
    {
        string draftHash = Blake3Hasher.HashHex(text);
        var draft = new EphemeralSwipeDraft(
            DraftId: $"swipe_{Guid.NewGuid():N}",
            SessionId: sessionId,
            ParentNodeId: parentNodeId,
            DraftHash: draftHash,
            Text: text,
            Envelope: envelope,
            ProposedFastStateDelta: proposedFastStateDelta ?? ImmutableDictionary<string, float>.Empty,
            WallTs: wallTs,
            SceneTs: sceneTs,
            SceneLabel: sceneLabel);

        lock (_sync)
        {
            var key = (sessionId, parentNodeId);
            if (!_ephemeralSwipes.TryGetValue(key, out var list))
            {
                list = [];
                _ephemeralSwipes[key] = list;
            }
            list.Add(draft);
        }

        return draft;
    }

    public IReadOnlyList<EphemeralSwipeDraft> GetEphemeralSwipes(Guid sessionId, uint parentNodeId)
    {
        lock (_sync)
        {
            return _ephemeralSwipes.TryGetValue((sessionId, parentNodeId), out var list)
                ? [.. list]
                : [];
        }
    }

    public void DiscardEphemeralSwipes(Guid sessionId, uint parentNodeId)
    {
        lock (_sync)
        {
            _ephemeralSwipes.Remove((sessionId, parentNodeId));
        }
    }

    public async Task<TimelineNode> PromoteSwipeAsync(
        Guid sessionId,
        uint parentNodeId,
        string draftId,
        EngineMode mode,
        double wallTs,
        double? sceneTs,
        string sceneLabel,
        CancellationToken ct = default)
    {
        EphemeralSwipeDraft chosen;
        lock (_sync)
        {
            if (!_ephemeralSwipes.TryGetValue((sessionId, parentNodeId), out var list))
            {
                throw new KeyNotFoundException("No ephemeral swipes exist for the specified parent node.");
            }
            chosen = list.FirstOrDefault(d => d.DraftId == draftId)
                     ?? throw new KeyNotFoundException($"Ephemeral swipe '{draftId}' not found.");
        }

        TurnEnvelope env = chosen.Envelope ?? new TurnEnvelope(
            EnvelopeId: $"env_{Guid.NewGuid():N}",
            NodeId: 0,
            SceneId: sceneLabel,
            SpeakerId: "assistant",
            PresentCast: ImmutableArray<string>.Empty,
            ImpairedCast: ImmutableDictionary<string, string>.Empty,
            Spans: [new ChannelSpan("s0", ChannelKind.PublicSpeech, chosen.Text, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty)],
            WallTs: wallTs,
            SceneTs: sceneTs ?? 0.0);

        return await CommitTurnAsync(
            sessionId,
            mode,
            wallTs,
            sceneTs,
            sceneLabel,
            env,
            chosen.ProposedFastStateDelta,
            taintedTurn: false,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<BranchRef> ForkBranchAsync(
        Guid sessionId,
        string newBranchName,
        uint fromNodeId,
        bool checkout = true,
        CancellationToken ct = default)
    {
        SemaphoreSlim gate = _sessionCommitGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BranchRef forked;
            lock (_sync)
            {
                TimelineNode? node = GetOrLoadNodeLocked(fromNodeId);
                if (node is null || node.SessionId != sessionId)
                {
                    throw new ArgumentException($"Node {fromNodeId} does not belong to session {sessionId}.", nameof(fromNodeId));
                }
                if (!_branches.TryGetValue(sessionId, out var sessionBranches))
                {
                    throw new InvalidOperationException($"Session {sessionId} not found.");
                }
                if (sessionBranches.ContainsKey(newBranchName))
                {
                    throw new InvalidOperationException($"Branch '{newBranchName}' already exists.");
                }

                ImmutableRowBitmap anc = ResolveAncestorsBitmapLocked(fromNodeId);
                ImmutableRowBitmap vis = ResolveVisibleRowBitmapLocked(fromNodeId);
                _nodeAncestors[fromNodeId] = anc;
                _nodeVisibleRows[fromNodeId] = vis;
                forked = new BranchRef(newBranchName, fromNodeId, anc, vis, node.TurnSeq);
                sessionBranches[newBranchName] = forked;
                if (checkout)
                {
                    _activeBranchName[sessionId] = newBranchName;
                }
            }

            if (_db is not null)
            {
                await _db.ExecuteWriteAsync((conn, tx) =>
                {
                    if (checkout)
                    {
                        ClearActiveBranchFlag(conn, tx, sessionId);
                    }
                    UpsertBranchRef(conn, tx, sessionId, forked, isActive: checkout);
                }, ct).ConfigureAwait(false);
            }

            return forked;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<BranchRef> CheckoutBranchAsync(Guid sessionId, string branchName, CancellationToken ct = default)
    {
        SemaphoreSlim gate = _sessionCommitGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BranchRef target;
            lock (_sync)
            {
                if (!_branches.TryGetValue(sessionId, out var sessionBranches) ||
                    !sessionBranches.TryGetValue(branchName, out target!))
                {
                    throw new KeyNotFoundException($"Branch '{branchName}' not found for session {sessionId}.");
                }
                _activeBranchName[sessionId] = branchName;
            }

            if (_db is not null)
            {
                await _db.ExecuteWriteAsync((conn, tx) =>
                {
                    ClearActiveBranchFlag(conn, tx, sessionId);
                    UpsertBranchRef(conn, tx, sessionId, target, isActive: true);
                }, ct).ConfigureAwait(false);
            }

            return target;
        }
        finally
        {
            gate.Release();
        }
    }

    public IReadOnlyList<BranchRef> ListBranches(Guid sessionId)
    {
        lock (_sync)
        {
            return _branches.TryGetValue(sessionId, out var map) ? [.. map.Values] : [];
        }
    }

    public BranchRef? GetActiveBranchRef(Guid sessionId)
    {
        lock (_sync)
        {
            if (_branches.TryGetValue(sessionId, out var map) &&
                _activeBranchName.TryGetValue(sessionId, out string? name) &&
                map.TryGetValue(name, out var branch))
            {
                return branch;
            }
            return null;
        }
    }

    public ImmutableRowBitmap GetAncestorsBitmap(uint headNodeId)
    {
        lock (_sync)
        {
            return ResolveAncestorsBitmapLocked(headNodeId);
        }
    }

    public ImmutableRowBitmap GetVisibleRowBitmap(uint headNodeId)
    {
        lock (_sync)
        {
            return ResolveVisibleRowBitmapLocked(headNodeId);
        }
    }

    public IReadOnlyList<TimelineNode> GetSessionNodes(Guid sessionId)
    {
        lock (_sync)
        {
            return [.. _nodes.Values.Where(n => n.SessionId == sessionId).OrderBy(n => n.NodeId)];
        }
    }

    public async Task AddSparseEdgeAsync(SparseEdge edge, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _sparseEdges.Add(edge);
        }

        if (_db is not null)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO sparse_edges(source_key, target_key, edge_kind, weight, born_node_id) VALUES (@s, @t, @k, @w, @b);";
                cmd.Parameters.AddWithValue("@s", edge.SourceKey);
                cmd.Parameters.AddWithValue("@t", edge.TargetKey);
                cmd.Parameters.AddWithValue("@k", (int)edge.Kind);
                cmd.Parameters.AddWithValue("@w", edge.Weight);
                cmd.Parameters.AddWithValue("@b", edge.BornNodeId);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<SparseEdge> GetSparseEdges(uint headNodeId)
    {
        lock (_sync)
        {
            ImmutableRowBitmap anc = ResolveAncestorsBitmapLocked(headNodeId);
            return [.. _sparseEdges.Where(e => anc.Contains(e.BornNodeId))];
        }
    }

    // ITimelineReadStore implementation
    public TimelineNode? GetNode(uint nodeId)
    {
        lock (_sync)
        {
            return GetOrLoadNodeLocked(nodeId);
        }
    }

    public BranchRefSnapshot? GetActiveBranch(Guid sessionId)
    {
        lock (_sync)
        {
            if (_branches.TryGetValue(sessionId, out var map) &&
                _activeBranchName.TryGetValue(sessionId, out string? name) &&
                map.TryGetValue(name, out var br))
            {
                return new BranchRefSnapshot(sessionId, br.Name, br.HeadNodeId, br.TurnCount);
            }
            return null;
        }
    }

    public TurnEnvelope? GetEnvelope(string envelopeId)
    {
        lock (_sync)
        {
            return GetOrLoadEnvelopeLocked(envelopeId);
        }
    }

    public ImmutableDictionary<string, float> ReconstructStateAt(uint nodeId)
    {
        lock (_sync)
        {
            return ReconstructStateLocked(nodeId);
        }
    }

    public ImmutableDictionary<string, float> ProjectStateAt(uint nodeId, double targetWallTs)
    {
        lock (_sync)
        {
            TimelineNode? node = GetOrLoadNodeLocked(nodeId);
            if (node is null)
            {
                return ImmutableDictionary<string, float>.Empty;
            }
            StateClockAnchor anchor = ReconstructAnchorLocked(nodeId);
            if (node.Mode != EngineMode.Companion || targetWallTs <= node.WallTs)
            {
                return StateModulationMath.ProjectStateReadOnly(anchor);
            }

            var (baselines, halfLives, floors) = GetSessionDynamicsLocked(node.SessionId);
            return StateModulationMath.ProjectStateReadOnly(anchor, targetWallTs - node.WallTs, baselines, halfLives, floors);
        }
    }

    // ICowRecordStore implementation
    public IReadOnlyList<TRow> GetVisible<TRow>(uint headNodeId, string? ownerPov = null) where TRow : CowRecordHeader
    {
        lock (_sync)
        {
            ImmutableRowBitmap vis = ResolveVisibleRowBitmapLocked(headNodeId);
            if (vis.IsEmpty)
            {
                return [];
            }

            uint[] ids = vis.ToArray();
            var list = new List<TRow>();
            foreach (uint id in ids)
            {
                if (_rows.TryGetValue(id, out CowRecordHeader? row) && row is TRow typed)
                {
                    if (ownerPov is null || MatchesOwnerPov(typed, ownerPov))
                    {
                        list.Add(typed);
                    }
                }
            }
            return list;
        }
    }

    public CowRecordHeader? GetRowByLogicalKey(uint headNodeId, string logicalKey)
    {
        lock (_sync)
        {
            ImmutableRowBitmap vis = ResolveVisibleRowBitmapLocked(headNodeId);
            if (vis.IsEmpty)
            {
                return null;
            }
            foreach (uint id in vis.ToArray())
            {
                if (_rows.TryGetValue(id, out CowRecordHeader? row) &&
                    string.Equals(row.LogicalKey, logicalKey, StringComparison.Ordinal))
                {
                    return row;
                }
            }
            return null;
        }
    }

    public async ValueTask<uint> AppendAsync(CowRecordHeader record, CancellationToken ct = default)
    {
        CowRecordHeader stored;
        uint? initialRetiredAt;
        lock (_sync)
        {
            uint rowId = record.RowId == 0 ? _nextRowId++ : record.RowId;
            if (rowId >= _nextRowId)
            {
                _nextRowId = rowId + 1;
            }

            initialRetiredAt = record.RetiredAtNodeId;
            if (initialRetiredAt is { } retNodeId)
            {
                AddRetirementLocked(rowId, retNodeId);
            }

            stored = WithRowId(record, rowId);
            _rows[rowId] = initialRetiredAt is not null ? WithRetiredAt(stored, null) : stored;

            // Update VisibleRowBitmap for all cached branch heads/nodes descended from BornNodeId
            foreach (var (nodeId, anc) in _nodeAncestors)
            {
                if (!anc.Contains(stored.BornNodeId))
                {
                    continue;
                }
                if (IsRowRetiredInAncestorsLocked(rowId, anc))
                {
                    continue;
                }

                ImmutableRowBitmap curVis = _nodeVisibleRows.GetValueOrDefault(nodeId, ImmutableRowBitmap.Empty);
                curVis = RemoveSameLogicalKey(curVis, stored.LogicalKey, stored.RowId);
                curVis = curVis.WithAdded(stored.RowId);
                _nodeVisibleRows[nodeId] = curVis;
            }

            _historicalBitmapsLru.Clear();
            RefreshAllBranchBitmapsLocked();
        }

        if (_db is not null)
        {
            string json = KernelCowJsonContext.SerializeCowRecord(stored);
            string kind = ExtractKindDiscriminator(json);
            string? ownerPov = TryGetOwnerPov(stored);

            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT OR REPLACE INTO cow_records(
                            row_id, record_kind, logical_key, born_node_id, retired_at_node_id, owner_pov, payload_json)
                        VALUES (@rid, @kind, @lkey, @born, @ret, @pov, @json);
                        """;
                    cmd.Parameters.AddWithValue("@rid", stored.RowId);
                    cmd.Parameters.AddWithValue("@kind", kind);
                    cmd.Parameters.AddWithValue("@lkey", stored.LogicalKey);
                    cmd.Parameters.AddWithValue("@born", stored.BornNodeId);
                    cmd.Parameters.AddWithValue("@ret", initialRetiredAt.HasValue ? (object)initialRetiredAt.Value : DBNull.Value);
                    cmd.Parameters.AddWithValue("@pov", ownerPov is not null ? ownerPov : DBNull.Value);
                    cmd.Parameters.AddWithValue("@json", json);
                    cmd.ExecuteNonQuery();
                }

                if (initialRetiredAt is { } retId)
                {
                    using var retCmd = conn.CreateCommand();
                    retCmd.Transaction = tx;
                    retCmd.CommandText = "INSERT OR IGNORE INTO cow_retirements(row_id, retired_at_node_id) VALUES (@rid, @ret);";
                    retCmd.Parameters.AddWithValue("@rid", stored.RowId);
                    retCmd.Parameters.AddWithValue("@ret", retId);
                    retCmd.ExecuteNonQuery();
                }
            }, ct).ConfigureAwait(false);
        }

        return stored.RowId;
    }

    public async ValueTask RetireAsync(string logicalKey, uint retiredAtNodeId, CancellationToken ct = default)
    {
        var retiredRowIds = new List<uint>();
        lock (_sync)
        {
            ImmutableRowBitmap retAnc = ResolveAncestorsBitmapLocked(retiredAtNodeId);
            foreach (uint rowId in _rows.Keys.ToArray())
            {
                CowRecordHeader r = _rows[rowId];
                if (!string.Equals(r.LogicalKey, logicalKey, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!retAnc.IsEmpty && !retAnc.Contains(r.BornNodeId))
                {
                    continue;
                }
                if (!retAnc.IsEmpty && IsRowRetiredInAncestorsLocked(rowId, retAnc))
                {
                    continue;
                }

                AddRetirementLocked(rowId, retiredAtNodeId);
                retiredRowIds.Add(rowId);

                foreach (var (nodeId, anc) in _nodeAncestors)
                {
                    if (anc.Contains(retiredAtNodeId))
                    {
                        _nodeVisibleRows[nodeId] = _nodeVisibleRows[nodeId].WithRemoved(rowId);
                    }
                }
            }
            _historicalBitmapsLru.Clear();
            RefreshAllBranchBitmapsLocked();
        }

        if (_db is not null && retiredRowIds.Count > 0)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                foreach (uint rowId in retiredRowIds)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR IGNORE INTO cow_retirements(row_id, retired_at_node_id) VALUES (@rid, @ret);";
                    cmd.Parameters.AddWithValue("@rid", rowId);
                    cmd.Parameters.AddWithValue("@ret", retiredAtNodeId);
                    cmd.ExecuteNonQuery();
                }
            }, ct).ConfigureAwait(false);
        }
    }

    // IProactiveQueueStore implementation
    public ProactiveQueueSnapshot GetSnapshot(string sessionKey)
    {
        lock (_sync)
        {
            if (_proactiveQueues.TryGetValue(sessionKey, out ProactiveQueueSnapshot? snap))
            {
                return snap;
            }
            return new ProactiveQueueSnapshot(
                LastTriggerTs: 0.0,
                LastReason: string.Empty,
                DailyDate: string.Empty,
                DailyCount: 0,
                AlignedAnchorWallTs: 0.0,
                PendingUnalignedSeconds: 0.0,
                PendingIntents: ImmutableArray<ProactiveIntentItem>.Empty);
        }
    }

    public async ValueTask SaveSnapshotAsync(string sessionKey, ProactiveQueueSnapshot snapshot, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _proactiveQueues[sessionKey] = snapshot;
        }

        if (_db is not null)
        {
            string json = JsonSerializer.Serialize(snapshot, KernelCowJsonContext.Default.ProactiveQueueSnapshot);
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO proactive_queue(session_key, payload_json) VALUES (@k, @json);";
                cmd.Parameters.AddWithValue("@k", sessionKey);
                cmd.Parameters.AddWithValue("@json", json);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
    }

    public sealed record MemoryReembedResult(
        int FactsReembedded,
        int EpisodesReembedded,
        int VectorsBackedUp,
        int SkippedRetired);

    public sealed record MemoryVectorRestoreResult(
        int RestoredCount,
        int MissingBackupCount);

    public sealed record FactDedupResult(
        int ScannedFacts,
        int RetiredDuplicates,
        IReadOnlyList<string> RetiredLogicalKeys);

    /// <summary>
    /// Non-destructively re-embeds all active LifecycleFactRow and SensoryEskRow entries using <paramref name="embedder"/>.
    /// Original vectors are preserved once in <c>cow_vector_backups</c> (INSERT OR IGNORE) so switching back is lossless.
    /// </summary>
    public async Task<MemoryReembedResult> ReembedActiveMemoriesAsync(
        CognitiveRp.Kernel.Abstractions.Memory.IStaticTextEmbedder embedder,
        double nowTs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(embedder);

        var activeIds = new HashSet<uint>();
        var updates = new List<(uint RowId, string Kind, string OldVecJson, CowRecordHeader UpdatedRow, string UpdatedJson)>();
        int factsCount = 0;
        int episodesCount = 0;
        int skippedRetired = 0;

        lock (_sync)
        {
            // Union of all currently visible row IDs across every active branch head
            foreach (var sessionMap in _branches.Values)
            {
                foreach (BranchRef br in sessionMap.Values)
                {
                    ImmutableRowBitmap vis = ResolveVisibleRowBitmapLocked(br.HeadNodeId);
                    foreach (uint id in vis.ToArray())
                    {
                        activeIds.Add(id);
                    }
                }
            }

            Half[] vecBuf = new Half[CognitiveRp.Kernel.Memory.StaticTextEmbedder.EmbeddingDim];
            foreach (var (rowId, row) in _rows.ToArray())
            {
                if (row is not (LifecycleFactRow or SensoryEskRow))
                {
                    continue;
                }
                if (activeIds.Count > 0 && !activeIds.Contains(rowId))
                {
                    skippedRetired++;
                    continue;
                }

                if (row is LifecycleFactRow fact)
                {
                    string oldJson = SerializeHalfVector(fact.StaticSemVec256);
                    embedder.Embed256(fact.FactText, vecBuf);
                    LifecycleFactRow updated = fact with { StaticSemVec256 = [.. vecBuf] };
                    _rows[rowId] = updated;
                    string payloadJson = KernelCowJsonContext.SerializeCowRecord(updated);
                    updates.Add((rowId, "fact", oldJson, updated, payloadJson));
                    factsCount++;
                }
                else if (row is SensoryEskRow esk)
                {
                    string oldJson = SerializeHalfVector(esk.StaticSemVec256);
                    string text = string.IsNullOrWhiteSpace(esk.VerbatimQuote)
                        ? esk.MicroSceneEvidence
                        : $"{esk.MicroSceneEvidence} {esk.VerbatimQuote}";
                    embedder.Embed256(text, vecBuf);
                    SensoryEskRow updated = esk with { StaticSemVec256 = [.. vecBuf] };
                    _rows[rowId] = updated;
                    string payloadJson = KernelCowJsonContext.SerializeCowRecord(updated);
                    updates.Add((rowId, "esk", oldJson, updated, payloadJson));
                    episodesCount++;
                }
            }
        }

        int backedUp = 0;
        if (_db is not null && updates.Count > 0)
        {
            backedUp = await _db.ExecuteWriteAsync((conn, tx) =>
            {
                int ins = 0;
                foreach (var u in updates)
                {
                    using (var bakCmd = conn.CreateCommand())
                    {
                        bakCmd.Transaction = tx;
                        bakCmd.CommandText = """
                            INSERT OR IGNORE INTO cow_vector_backups(row_id, record_kind, old_vec_json, backed_up_ts)
                            VALUES (@rid, @kind, @oldVec, @ts);
                            """;
                        bakCmd.Parameters.AddWithValue("@rid", u.RowId);
                        bakCmd.Parameters.AddWithValue("@kind", u.Kind);
                        bakCmd.Parameters.AddWithValue("@oldVec", u.OldVecJson);
                        bakCmd.Parameters.AddWithValue("@ts", nowTs);
                        ins += bakCmd.ExecuteNonQuery();
                    }

                    using (var updCmd = conn.CreateCommand())
                    {
                        updCmd.Transaction = tx;
                        updCmd.CommandText = "UPDATE cow_records SET payload_json = @json WHERE row_id = @rid;";
                        updCmd.Parameters.AddWithValue("@rid", u.RowId);
                        updCmd.Parameters.AddWithValue("@json", u.UpdatedJson);
                        updCmd.ExecuteNonQuery();
                    }
                }
                return ins;
            }, ct).ConfigureAwait(false);
        }

        return new MemoryReembedResult(factsCount, episodesCount, backedUp, skippedRetired);
    }

    /// <summary>
    /// Restores backed-up legacy vectors from <c>cow_vector_backups</c> back into RAM and <c>cow_records</c>.
    /// </summary>
    public async Task<MemoryVectorRestoreResult> RestoreBackedUpVectorsAsync(CancellationToken ct = default)
    {
        if (_db is null)
        {
            return new MemoryVectorRestoreResult(0, 0);
        }

        var backups = new Dictionary<uint, ImmutableArray<Half>>();
        using (var conn = _db.OpenReadOnlyConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT row_id, old_vec_json FROM cow_vector_backups;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                uint rowId = (uint)reader.GetInt64(0);
                string raw = reader.GetString(1);
                ImmutableArray<Half> vec = DeserializeHalfVector(raw);
                if (!vec.IsDefaultOrEmpty)
                {
                    backups[rowId] = vec;
                }
            }
        }

        var updates = new List<(uint RowId, string PayloadJson)>();
        int missing = 0;

        lock (_sync)
        {
            foreach (var (rowId, oldVec) in backups)
            {
                if (!_rows.TryGetValue(rowId, out CowRecordHeader? row))
                {
                    missing++;
                    continue;
                }

                CowRecordHeader? restored = row switch
                {
                    LifecycleFactRow f => f with { StaticSemVec256 = oldVec },
                    SensoryEskRow e => e with { StaticSemVec256 = oldVec },
                    _ => null
                };
                if (restored is null)
                {
                    missing++;
                    continue;
                }

                _rows[rowId] = restored;
                updates.Add((rowId, KernelCowJsonContext.SerializeCowRecord(restored)));
            }
        }

        if (updates.Count > 0)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                foreach (var u in updates)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE cow_records SET payload_json = @json WHERE row_id = @rid;";
                    cmd.Parameters.AddWithValue("@rid", u.RowId);
                    cmd.Parameters.AddWithValue("@json", u.PayloadJson);
                    cmd.ExecuteNonQuery();
                }
            }, ct).ConfigureAwait(false);
        }

        return new MemoryVectorRestoreResult(updates.Count, missing);
    }

    /// <summary>
    /// Soft-retires redundant near-duplicate active LifecycleFactRows at <paramref name="headNodeId"/>
    /// whose 256d static embeddings exceed <paramref name="similarityThreshold"/>, preserving the higher-support / newer row.
    /// </summary>
    public async Task<FactDedupResult> DeduplicateNearDuplicateFactsAsync(
        uint headNodeId,
        float similarityThreshold = 0.88f,
        CancellationToken ct = default)
    {
        float threshold = Math.Clamp(similarityThreshold, 0.70f, 0.99f);
        var facts = GetVisible<LifecycleFactRow>(headNodeId)
            .OrderByDescending(f => f.SupportCount)
            .ThenByDescending(f => f.BornNodeId)
            .ThenByDescending(f => f.RowId)
            .ToList();

        var kept = new List<(LifecycleFactRow Row, float[] Vec)>();
        var toRetire = new List<string>();

        foreach (LifecycleFactRow f in facts)
        {
            if (f.StaticSemVec256.IsDefaultOrEmpty || f.StaticSemVec256.Length != CognitiveRp.Kernel.Memory.StaticTextEmbedder.EmbeddingDim)
            {
                kept.Add((f, []));
                continue;
            }

            float[] vec = ToNormalizedFloatVec(f.StaticSemVec256);
            bool isDup = false;
            foreach (var (kRow, kVec) in kept)
            {
                if (kVec.Length != vec.Length) continue;
                if (!string.Equals(kRow.OwnerPov, f.OwnerPov, StringComparison.Ordinal)) continue;
                float dot = 0f;
                for (int d = 0; d < vec.Length; d++) dot += vec[d] * kVec[d];
                if (dot >= threshold)
                {
                    isDup = true;
                    break;
                }
            }

            if (isDup)
            {
                toRetire.Add(f.LogicalKey);
            }
            else
            {
                kept.Add((f, vec));
            }
        }

        foreach (string key in toRetire)
        {
            await RetireAsync(key, headNodeId, ct).ConfigureAwait(false);
        }

        return new FactDedupResult(facts.Count, toRetire.Count, toRetire);
    }

    private static string SerializeHalfVector(ImmutableArray<Half> vec)
    {
        if (vec.IsDefaultOrEmpty) return "[]";
        float[] floats = new float[vec.Length];
        for (int i = 0; i < vec.Length; i++) floats[i] = (float)vec[i];
        return JsonSerializer.Serialize(floats);
    }

    private static ImmutableArray<Half> DeserializeHalfVector(string raw)
    {
        try
        {
            float[]? floats = JsonSerializer.Deserialize<float[]>(raw);
            if (floats is null || floats.Length == 0) return ImmutableArray<Half>.Empty;
            Half[] halves = new Half[floats.Length];
            for (int i = 0; i < floats.Length; i++) halves[i] = (Half)floats[i];
            return [.. halves];
        }
        catch
        {
            return ImmutableArray<Half>.Empty;
        }
    }

    private static float[] ToNormalizedFloatVec(ImmutableArray<Half> vec)
    {
        float[] arr = new float[vec.Length];
        double normSq = 0.0;
        for (int i = 0; i < vec.Length; i++)
        {
            float v = (float)vec[i];
            arr[i] = v;
            normSq += v * v;
        }
        float norm = (float)Math.Sqrt(normSq);
        if (norm > 1e-6f)
        {
            for (int i = 0; i < arr.Length; i++) arr[i] /= norm;
        }
        return arr;
    }

    private ImmutableDictionary<string, float> ReconstructStateLocked(uint nodeId)
    {
        TimelineNode? target = GetOrLoadNodeLocked(nodeId);
        if (target is null)
        {
            return ImmutableDictionary<string, float>.Empty;
        }
        var (baselines, halfLives, floors) = GetSessionDynamicsLocked(target.SessionId);
        StateClockAnchor anchor = ReconstructAnchorLocked(nodeId);
        return StateModulationMath.ProjectStateReadOnly(anchor, 0.0, baselines, halfLives, floors);
    }

    private StateClockAnchor ReconstructAnchorLocked(uint nodeId)
    {
        var chain = new List<TimelineNode>();
        uint? cursor = nodeId;
        ImmutableDictionary<string, float>? baseCheckpoint = null;
        double baseWallTs = 0.0;

        while (cursor is { } id && GetOrLoadNodeLocked(id) is { } node)
        {
            if (node.StateCheckpoint is not null)
            {
                baseCheckpoint = node.StateCheckpoint;
                baseWallTs = node.WallTs;
                break;
            }
            chain.Add(node);
            cursor = node.ParentId;
        }

        var state = baseCheckpoint ?? StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines);
        StateClockAnchor anchor = StateModulationMath.CreateAnchor(state, baseWallTs);
        double prevWallTs = baseWallTs;

        for (int i = chain.Count - 1; i >= 0; i--)
        {
            TimelineNode step = chain[i];
            anchor = AdvanceAndApplyDeltaLocked(step.SessionId, anchor, prevWallTs, step.WallTs, step.Mode, step.FastStateDelta);
            prevWallTs = step.WallTs;
        }

        return anchor;
    }

    private StateClockAnchor AdvanceAndApplyDeltaLocked(
        Guid sessionId,
        StateClockAnchor anchor,
        double prevWallTs,
        double nextWallTs,
        EngineMode mode,
        ImmutableDictionary<string, float> fastDelta)
    {
        var (baselines, halfLives, floors) = GetSessionDynamicsLocked(sessionId);

        StateClockAnchor cur = anchor;
        if (mode == EngineMode.Companion && nextWallTs > prevWallTs)
        {
            cur = StateModulationMath.AdvanceClock(cur, nextWallTs - prevWallTs, baselines, halfLives, floors);
        }

        if (fastDelta.IsEmpty)
        {
            return cur;
        }

        var builder = cur.AlignedState.ToBuilder();
        foreach (var kv in fastDelta)
        {
            double baseVal = builder.TryGetValue(kv.Key, out double existing) ? existing : 50.0;
            double floor = floors.TryGetValue(kv.Key, out double f) ? f : 0.0;
            builder[kv.Key] = Math.Clamp(baseVal + kv.Value, floor, 100.0);
        }
        return cur with { AlignedState = builder.ToImmutable() };
    }

    private (IReadOnlyDictionary<string, double> Baselines, IReadOnlyDictionary<string, double> HalfLives, IReadOnlyDictionary<string, double> Floors) GetSessionDynamicsLocked(Guid sessionId)
    {
        if (_sessionDynamics.TryGetValue(sessionId, out var dyn))
        {
            return dyn;
        }
        return (StateModulationMath.DefaultBaselines, StateModulationMath.DefaultHalfLivesSeconds, StateModulationMath.DefaultFloors);
    }

    private ImmutableRowBitmap RemoveSameLogicalKey(ImmutableRowBitmap bitmap, string logicalKey, uint excludeRowId)
    {
        foreach (uint id in bitmap.ToArray())
        {
            if (id != excludeRowId &&
                _rows.TryGetValue(id, out CowRecordHeader? existing) &&
                string.Equals(existing.LogicalKey, logicalKey, StringComparison.Ordinal))
            {
                bitmap = bitmap.WithRemoved(id);
            }
        }
        return bitmap;
    }

    private void AddRetirementLocked(uint rowId, uint retiredAtNodeId)
    {
        if (!_rowRetirements.TryGetValue(rowId, out HashSet<uint>? set))
        {
            set = [];
            _rowRetirements[rowId] = set;
        }
        set.Add(retiredAtNodeId);
    }

    private bool IsRowRetiredInAncestorsLocked(uint rowId, ImmutableRowBitmap ancestors)
    {
        if (!_rowRetirements.TryGetValue(rowId, out HashSet<uint>? set))
        {
            return false;
        }
        foreach (uint retId in set)
        {
            if (ancestors.Contains(retId))
            {
                return true;
            }
        }
        return false;
    }

    private ImmutableRowBitmap ComputeVisibleRowsForAncestorsLocked(ImmutableRowBitmap anc)
    {
        var byLogicalKey = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var row in _rows.Values.OrderBy(r => r.RowId))
        {
            if (!anc.Contains(row.BornNodeId))
            {
                continue;
            }
            if (IsRowRetiredInAncestorsLocked(row.RowId, anc))
            {
                byLogicalKey.Remove(row.LogicalKey);
                continue;
            }
            byLogicalKey[row.LogicalKey] = row.RowId;
        }
        return ImmutableRowBitmap.FromBulk(byLogicalKey.Values);
    }

    private void RecomputeAllNodeVisibleBitmaps()
    {
        foreach (uint nodeId in _nodes.Keys.OrderBy(k => k))
        {
            ImmutableRowBitmap anc = _nodeAncestors[nodeId];
            _nodeVisibleRows[nodeId] = ComputeVisibleRowsForAncestorsLocked(anc);
        }
    }

    private ImmutableRowBitmap ResolveAncestorsBitmapLocked(uint nodeId)
    {
        if (nodeId == 0) return ImmutableRowBitmap.Empty;
        if (_nodeAncestors.TryGetValue(nodeId, out ImmutableRowBitmap? direct)) return direct;
        if (_historicalBitmapsLru.TryGet(nodeId, out var cached)) return cached.Anc;

        var resolved = ReconstructAndCacheBitmapsLocked(nodeId);
        return resolved.Anc;
    }

    private ImmutableRowBitmap ResolveVisibleRowBitmapLocked(uint nodeId)
    {
        if (nodeId == 0) return ImmutableRowBitmap.Empty;
        if (_nodeVisibleRows.TryGetValue(nodeId, out ImmutableRowBitmap? direct)) return direct;
        if (_historicalBitmapsLru.TryGet(nodeId, out var cached)) return cached.Vis;

        var resolved = ReconstructAndCacheBitmapsLocked(nodeId);
        return resolved.Vis;
    }

    private (ImmutableRowBitmap Anc, ImmutableRowBitmap Vis) ReconstructAndCacheBitmapsLocked(uint nodeId)
    {
        var walked = new List<uint>();
        ImmutableRowBitmap? baseAnc = null;
        uint? cursor = nodeId;
        while (cursor is { } cid && cid != 0)
        {
            if (_nodeAncestors.TryGetValue(cid, out ImmutableRowBitmap? cachedAnc))
            {
                baseAnc = cachedAnc;
                break;
            }
            if (_historicalBitmapsLru.TryGet(cid, out var hist))
            {
                baseAnc = hist.Anc;
                break;
            }
            TimelineNode? n = GetOrLoadNodeLocked(cid);
            if (n is null)
            {
                break;
            }
            walked.Add(cid);
            cursor = n.ParentId;
        }

        if (baseAnc is null && walked.Count == 0)
        {
            return (ImmutableRowBitmap.Empty, ImmutableRowBitmap.Empty);
        }

        ImmutableRowBitmap anc;
        if (baseAnc is null)
        {
            anc = ImmutableRowBitmap.FromBulk(walked);
        }
        else
        {
            anc = baseAnc;
            for (int i = walked.Count - 1; i >= 0; i--)
            {
                anc = anc.WithAdded(walked[i]);
            }
        }

        ImmutableRowBitmap vis = ComputeVisibleRowsForAncestorsLocked(anc);
        _historicalBitmapsLru.Set(nodeId, (anc, vis));
        return (anc, vis);
    }

    private void TrimSupersededNodeBitmapLocked(Dictionary<string, BranchRef> sessionBranches, TimelineNode parent)
    {
        if (!_hotWindowOptions.Enabled || parent.ParentId is null)
        {
            return;
        }
        foreach (BranchRef br in sessionBranches.Values)
        {
            if (br.HeadNodeId == parent.NodeId)
            {
                return;
            }
        }
        _nodeAncestors.Remove(parent.NodeId);
        _nodeVisibleRows.Remove(parent.NodeId);
    }

    private void PruneSessionHotWindowLocked(Guid sessionId)
    {
        if (!_hotWindowOptions.Enabled || _db is null || !_branches.TryGetValue(sessionId, out var sessionBranches))
        {
            return;
        }

        var keepIds = new HashSet<uint>();
        int maxHot = _hotWindowOptions.MaxHotNodesPerSession;
        double minWindowSec = _hotWindowOptions.MinHotWindowHours * 3600.0;

        // Preserve any node with active ephemeral swipes
        foreach (var (sid, parentId) in _ephemeralSwipes.Keys)
        {
            if (sid == sessionId)
            {
                keepIds.Add(parentId);
            }
        }

        // Preserve Genesis root(s)
        foreach (TimelineNode n in _nodes.Values)
        {
            if (n.SessionId == sessionId && n.ParentId is null)
            {
                keepIds.Add(n.NodeId);
            }
        }

        // Preserve each branch's hot window (max(count, hours)) + walk back to nearest checkpoint
        foreach (BranchRef br in sessionBranches.Values)
        {
            if (br.HeadNodeId == 0 || !_nodes.TryGetValue(br.HeadNodeId, out TimelineNode? headNode))
            {
                continue;
            }
            double minWallTs = headNode.WallTs - minWindowSec;
            bool searchingCkpt = false;
            int keptOnBranch = 0;
            int extraSteps = 0;
            uint? cursor = br.HeadNodeId;

            while (cursor is { } cid && cid != 0 && _nodes.TryGetValue(cid, out TimelineNode? cur))
            {
                keepIds.Add(cid);
                keptOnBranch++;
                if (!searchingCkpt)
                {
                    bool withinCount = keptOnBranch < maxHot;
                    bool withinTime = minWindowSec > 0.0 && cur.WallTs >= minWallTs;
                    if (!withinCount && !withinTime)
                    {
                        if (cur.StateCheckpoint is not null)
                        {
                            break;
                        }
                        searchingCkpt = true;
                    }
                }
                else
                {
                    extraSteps++;
                    if (cur.StateCheckpoint is not null || extraSteps >= CheckpointInterval)
                    {
                        break;
                    }
                }
                cursor = cur.ParentId;
            }
        }

        var evictNodes = new List<TimelineNode>();
        foreach (TimelineNode n in _nodes.Values)
        {
            if (n.SessionId == sessionId && !keepIds.Contains(n.NodeId))
            {
                evictNodes.Add(n);
            }
        }

        foreach (TimelineNode ev in evictNodes)
        {
            _nodes.Remove(ev.NodeId);
            _envelopes.Remove(ev.EnvelopeId);
            _nodeAncestors.Remove(ev.NodeId);
            _nodeVisibleRows.Remove(ev.NodeId);
        }
    }

    private TimelineNode? GetOrLoadNodeLocked(uint nodeId)
    {
        if (nodeId == 0) return null;
        if (_nodes.TryGetValue(nodeId, out TimelineNode? hot)) return hot;
        if (_coldNodesLru.TryGet(nodeId, out TimelineNode? cached)) return cached;
        if (_db is null) return null;

        using SqliteConnection conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT node_id, parent_id, session_id, mode, turn_seq, wall_ts, scene_ts,
                   scene_label, envelope_id, fast_state_delta_json, state_checkpoint_json,
                   commit_state, tainted_turn
            FROM timeline_nodes WHERE node_id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", nodeId);
        using SqliteDataReader r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }
        TimelineNode loaded = ReadTimelineNode(r);
        _coldSqlNodeLoads++;
        _coldNodesLru.Set(nodeId, loaded);
        return loaded;
    }

    private TurnEnvelope? GetOrLoadEnvelopeLocked(string envelopeId)
    {
        if (string.IsNullOrEmpty(envelopeId)) return null;
        if (_envelopes.TryGetValue(envelopeId, out TurnEnvelope? hot)) return hot;
        if (_coldEnvelopesLru.TryGet(envelopeId, out TurnEnvelope? cached)) return cached;
        if (_db is null) return null;

        using SqliteConnection conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM turn_envelopes WHERE envelope_id = @eid LIMIT 1;";
        cmd.Parameters.AddWithValue("@eid", envelopeId);
        object? raw = cmd.ExecuteScalar();
        if (raw is not string json)
        {
            return null;
        }
        TurnEnvelope? loaded = JsonSerializer.Deserialize(json, KernelCowJsonContext.Default.TurnEnvelope);
        if (loaded is not null)
        {
            _coldSqlEnvelopeLoads++;
            _coldEnvelopesLru.Set(envelopeId, loaded);
        }
        return loaded;
    }

    private static TimelineNode ReadTimelineNode(SqliteDataReader r)
    {
        uint nodeId = (uint)r.GetInt64(0);
        uint? parentId = r.IsDBNull(1) ? null : (uint)r.GetInt64(1);
        Guid sessionId = Guid.Parse(r.GetString(2));
        var mode = (EngineMode)r.GetInt32(3);
        int turnSeq = r.GetInt32(4);
        double wallTs = r.GetDouble(5);
        double? sceneTs = r.IsDBNull(6) ? null : r.GetDouble(6);
        string sceneLabel = r.GetString(7);
        string envelopeId = r.GetString(8);
        var delta = JsonSerializer.Deserialize(r.GetString(9), KernelCowJsonContext.Default.ImmutableDictionaryStringSingle)
                    ?? ImmutableDictionary<string, float>.Empty;
        var checkpoint = r.IsDBNull(10)
            ? null
            : JsonSerializer.Deserialize(r.GetString(10), KernelCowJsonContext.Default.ImmutableDictionaryStringSingle);
        var commitState = (CommitState)r.GetInt32(11);
        bool tainted = r.GetInt32(12) != 0;

        return new TimelineNode(
            nodeId, parentId, sessionId, mode, turnSeq, wallTs, sceneTs,
            sceneLabel, envelopeId, delta, checkpoint, commitState, tainted);
    }

    private sealed class BoundedLruCache<TKey, TValue>(int capacity) where TKey : notnull
    {
        private readonly int _capacity = Math.Max(1, capacity);
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = [];
        private readonly LinkedList<(TKey Key, TValue Value)> _list = new();

        public int Count => _map.Count;

        public bool TryGet(TKey key, out TValue value)
        {
            if (_map.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            if (_map.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? existing))
            {
                existing.Value = (key, value);
                _list.Remove(existing);
                _list.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(TKey Key, TValue Value)>((key, value));
            _list.AddFirst(node);
            _map[key] = node;

            while (_map.Count > _capacity && _list.Last is { } tail)
            {
                _list.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }

        public void Clear()
        {
            _map.Clear();
            _list.Clear();
        }
    }

    private void RefreshAllBranchBitmapsLocked()
    {
        foreach (var sessionMap in _branches.Values)
        {
            foreach (string name in sessionMap.Keys.ToArray())
            {
                BranchRef br = sessionMap[name];
                ImmutableRowBitmap anc = _nodeAncestors.GetValueOrDefault(br.HeadNodeId, ImmutableRowBitmap.Empty);
                ImmutableRowBitmap vis = _nodeVisibleRows.GetValueOrDefault(br.HeadNodeId, ImmutableRowBitmap.Empty);
                sessionMap[name] = br with { AncestorsBitmap = anc, VisibleRowBitmap = vis };
            }
        }
    }

    private static bool MatchesOwnerPov(CowRecordHeader row, string ownerPov) => row switch
    {
        SensoryEskRow esk => string.Equals(esk.OwnerPov, ownerPov, StringComparison.Ordinal),
        IfThenScriptRow it => string.Equals(it.OwnerPov, ownerPov, StringComparison.Ordinal),
        LifecycleFactRow lf => string.Equals(lf.OwnerPov, ownerPov, StringComparison.Ordinal),
        DyadicBeliefFrameRow db => string.Equals(db.OwnerPov, ownerPov, StringComparison.Ordinal),
        CharacterArcStateRow arc => string.Equals(arc.CharacterId, ownerPov, StringComparison.Ordinal),
        SharedTotemRow totem => totem.CoOwners.IsDefaultOrEmpty || totem.CoOwners.Contains(ownerPov),
        _ => true
    };

    private static string? TryGetOwnerPov(CowRecordHeader row) => row switch
    {
        SensoryEskRow esk => esk.OwnerPov,
        IfThenScriptRow it => it.OwnerPov,
        LifecycleFactRow lf => lf.OwnerPov,
        DyadicBeliefFrameRow db => db.OwnerPov,
        CharacterArcStateRow arc => arc.CharacterId,
        _ => null
    };

    private static CowRecordHeader WithRowId(CowRecordHeader row, uint rowId) => row with { RowId = rowId };
    private static CowRecordHeader WithRetiredAt(CowRecordHeader row, uint? retiredAt) => row with { RetiredAtNodeId = retiredAt };

    private static string ExtractKindDiscriminator(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("$kind", out JsonElement kindEl)
            ? kindEl.GetString() ?? "unknown"
            : "unknown";
    }

    private static void InsertTimelineNode(
        SqliteConnection conn,
        SqliteTransaction tx,
        TimelineNode node,
        string deltaJson,
        string? ckptJson)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO timeline_nodes(
                node_id, parent_id, session_id, mode, turn_seq, wall_ts, scene_ts,
                scene_label, envelope_id, fast_state_delta_json, state_checkpoint_json,
                commit_state, tainted_turn)
            VALUES (@nid, @pid, @sid, @mode, @seq, @wts, @sts, @slabel, @eid, @delta, @ckpt, @cstate, @tainted);
            """;
        cmd.Parameters.AddWithValue("@nid", node.NodeId);
        cmd.Parameters.AddWithValue("@pid", node.ParentId.HasValue ? (object)node.ParentId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@sid", node.SessionId.ToString());
        cmd.Parameters.AddWithValue("@mode", (int)node.Mode);
        cmd.Parameters.AddWithValue("@seq", node.TurnSeq);
        cmd.Parameters.AddWithValue("@wts", node.WallTs);
        cmd.Parameters.AddWithValue("@sts", node.SceneTs.HasValue ? (object)node.SceneTs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@slabel", node.SceneLabel);
        cmd.Parameters.AddWithValue("@eid", node.EnvelopeId);
        cmd.Parameters.AddWithValue("@delta", deltaJson);
        cmd.Parameters.AddWithValue("@ckpt", ckptJson is not null ? ckptJson : DBNull.Value);
        cmd.Parameters.AddWithValue("@cstate", (int)node.CommitState);
        cmd.Parameters.AddWithValue("@tainted", node.TaintedTurn ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private static void UpsertBranchRef(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid sessionId,
        BranchRef branch,
        bool isActive)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO branch_refs(session_id, branch_name, head_node_id, turn_count, is_active)
            VALUES (@sid, @bname, @head, @turns, @active);
            """;
        cmd.Parameters.AddWithValue("@sid", sessionId.ToString());
        cmd.Parameters.AddWithValue("@bname", branch.Name);
        cmd.Parameters.AddWithValue("@head", branch.HeadNodeId);
        cmd.Parameters.AddWithValue("@turns", branch.TurnCount);
        cmd.Parameters.AddWithValue("@active", isActive ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private static void ClearActiveBranchFlag(SqliteConnection conn, SqliteTransaction tx, Guid sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE branch_refs SET is_active = 0 WHERE session_id = @sid;";
        cmd.Parameters.AddWithValue("@sid", sessionId.ToString());
        cmd.ExecuteNonQuery();
    }
}
