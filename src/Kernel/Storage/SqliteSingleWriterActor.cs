using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace CognitiveRp.Kernel.Storage;

public sealed class SqliteSingleWriterActor : IAsyncDisposable
{
    public const int BoundedCapacity = 4096;

    private readonly string _connectionString;
    private readonly string _readOnlyConnectionString;
    private readonly Channel<DbWorkItem> _channel;
    private readonly Task _writerLoopTask;
    private readonly CancellationTokenSource _disposeCts = new();

    private SqliteConnection? _writeConn;
    private bool _schemaInitialized;
    private int _disposed;

    public SqliteSingleWriterActor(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        string fullPath = Path.GetFullPath(databasePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        DatabasePath = fullPath;

        var writeBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        _connectionString = writeBuilder.ToString();

        var readBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        _readOnlyConnectionString = readBuilder.ToString();

        _channel = Channel.CreateBounded<DbWorkItem>(new BoundedChannelOptions(BoundedCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _writerLoopTask = Task.Factory.StartNew(
            RunWriterLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public string DatabasePath { get; }

    public Task EnsureSchemaAsync(CancellationToken ct = default) =>
        ExecuteWriteAsync((conn, tx) => InitializeSchema(conn, tx), ct);

    public Task ExecuteWriteAsync(Action<SqliteConnection, SqliteTransaction> action, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = DbWorkItem.FromAction(action, tcs);
        return EnqueueAndAwaitAsync(item, tcs, ct);
    }

    public Task<TResult> ExecuteWriteAsync<TResult>(
        Func<SqliteConnection, SqliteTransaction, TResult> func,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = DbWorkItem.FromFunc(func, tcs);
        return EnqueueAndAwaitResultAsync(item, tcs, ct);
    }

    public Task FlushAndCheckpointAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = DbWorkItem.Checkpoint(tcs);
        return EnqueueAndAwaitAsync(item, tcs, ct);
    }

    public SqliteConnection OpenReadOnlyConnection()
    {
        var conn = new SqliteConnection(_readOnlyConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    private async Task EnqueueAndAwaitAsync(DbWorkItem item, TaskCompletionSource tcs, CancellationToken ct)
    {
        await _channel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
        await tcs.Task.ConfigureAwait(false);
    }

    private async Task<TResult> EnqueueAndAwaitResultAsync<TResult>(
        DbWorkItem item,
        TaskCompletionSource<TResult> tcs,
        CancellationToken ct)
    {
        await _channel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task RunWriterLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out DbWorkItem? item))
                {
                    ProcessWorkItem(item);
                }
            }
        }
        catch (OperationCanceledException)
        {
            while (_channel.Reader.TryRead(out DbWorkItem? remaining))
            {
                ProcessWorkItem(remaining);
            }
        }
        finally
        {
            CloseAndClearPool();
        }
    }

    private void ProcessWorkItem(DbWorkItem item)
    {
        try
        {
            if (item.IsCheckpoint)
            {
                if (_writeConn is { State: System.Data.ConnectionState.Open })
                {
                    using var cmd = _writeConn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                CloseAndClearPool();
                item.Complete();
                return;
            }

            SqliteConnection conn = EnsureWriteConnectionOpen();
            if (!_schemaInitialized)
            {
                // deferred: false issues BEGIN IMMEDIATE
                using var initTx = conn.BeginTransaction(deferred: false);
                InitializeSchema(conn, initTx);
                initTx.Commit();
                _schemaInitialized = true;
            }

            // Explicit BEGIN IMMEDIATE ... COMMIT to prevent SQLITE_BUSY_SNAPSHOT across concurrent callers
            using SqliteTransaction tx = conn.BeginTransaction(deferred: false);
            try
            {
                item.Execute(conn, tx);
                tx.Commit();
                item.Complete();
            }
            catch (Exception ex)
            {
                try
                {
                    tx.Rollback();
                }
                catch
                {
                    // Ignore rollback errors if connection broke.
                }
                item.Fail(ex);
            }
        }
        catch (Exception ex)
        {
            item.Fail(ex);
        }
    }

    private SqliteConnection EnsureWriteConnectionOpen()
    {
        if (_writeConn is { State: System.Data.ConnectionState.Open })
        {
            return _writeConn;
        }

        _writeConn?.Dispose();
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText =
                "PRAGMA journal_mode=WAL; " +
                "PRAGMA synchronous=NORMAL; " +
                "PRAGMA busy_timeout=5000; " +
                "PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
        }
        _writeConn = conn;
        return conn;
    }

    private void CloseAndClearPool()
    {
        if (_writeConn is not null)
        {
            SqliteConnection conn = _writeConn;
            _writeConn = null;
            try
            {
                if (conn.State == System.Data.ConnectionState.Open)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                conn.Close();
            }
            catch
            {
                // Best-effort checkpoint & close
            }
            SqliteConnection.ClearPool(conn);
            conn.Dispose();
        }

        using (var roConn = new SqliteConnection(_readOnlyConnectionString))
        {
            SqliteConnection.ClearPool(roConn);
        }
        SqliteConnection.ClearAllPools();
    }

    private static void InitializeSchema(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
                session_id TEXT PRIMARY KEY,
                character_id TEXT NOT NULL,
                mode INTEGER NOT NULL,
                created_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS branch_refs (
                session_id TEXT NOT NULL,
                branch_name TEXT NOT NULL,
                head_node_id INTEGER NOT NULL,
                turn_count INTEGER NOT NULL,
                is_active INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (session_id, branch_name)
            );

            CREATE TABLE IF NOT EXISTS timeline_nodes (
                node_id INTEGER PRIMARY KEY,
                parent_id INTEGER NULL,
                session_id TEXT NOT NULL,
                mode INTEGER NOT NULL,
                turn_seq INTEGER NOT NULL,
                wall_ts REAL NOT NULL,
                scene_ts REAL NULL,
                scene_label TEXT NOT NULL,
                envelope_id TEXT NOT NULL,
                fast_state_delta_json TEXT NOT NULL,
                state_checkpoint_json TEXT NULL,
                commit_state INTEGER NOT NULL,
                tainted_turn INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_timeline_session ON timeline_nodes(session_id, turn_seq);

            CREATE TABLE IF NOT EXISTS turn_envelopes (
                envelope_id TEXT PRIMARY KEY,
                node_id INTEGER NOT NULL,
                payload_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_turn_envelopes_node ON turn_envelopes(node_id);

            CREATE TABLE IF NOT EXISTS cow_records (
                row_id INTEGER PRIMARY KEY,
                record_kind TEXT NOT NULL,
                logical_key TEXT NOT NULL,
                born_node_id INTEGER NOT NULL,
                retired_at_node_id INTEGER NULL,
                owner_pov TEXT NULL,
                payload_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_cow_logical ON cow_records(logical_key);
            CREATE INDEX IF NOT EXISTS idx_cow_born ON cow_records(born_node_id);

            CREATE TABLE IF NOT EXISTS cow_retirements (
                row_id INTEGER NOT NULL,
                retired_at_node_id INTEGER NOT NULL,
                PRIMARY KEY (row_id, retired_at_node_id)
            );

            CREATE TABLE IF NOT EXISTS sparse_edges (
                edge_id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_key TEXT NOT NULL,
                target_key TEXT NOT NULL,
                edge_kind INTEGER NOT NULL,
                weight REAL NOT NULL,
                born_node_id INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_edges_src ON sparse_edges(source_key);

            CREATE TABLE IF NOT EXISTS dpo_pairs (
                pair_id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_id TEXT NOT NULL,
                parent_node_id INTEGER NOT NULL,
                committed_node_id INTEGER NOT NULL,
                full_stage_hash TEXT NOT NULL,
                rejected_draft_hash TEXT NOT NULL,
                rejection_source INTEGER NOT NULL,
                linter_voice_gain REAL NOT NULL,
                length_ratio REAL NOT NULL,
                raw_encrypted_payload_ref TEXT NOT NULL,
                m3_plot_fingerprint_cleared INTEGER NOT NULL DEFAULT 0,
                exported_to_jsonl INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS proactive_queue (
                session_key TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS cepack_packages (
                character_id TEXT PRIMARY KEY,
                file_name TEXT NOT NULL,
                compiled_cepack_blob BLOB NOT NULL,
                updated_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS llm_usage (
                usage_id INTEGER PRIMARY KEY AUTOINCREMENT,
                wall_ts REAL NOT NULL,
                gateway_kind TEXT NOT NULL,
                model_name TEXT NOT NULL,
                call_kind TEXT NOT NULL,
                prompt_tokens INTEGER NOT NULL,
                cached_tokens INTEGER NOT NULL,
                completion_tokens INTEGER NOT NULL,
                cache_hit_rate REAL NOT NULL,
                latency_ms REAL NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_llm_usage_ts ON llm_usage(wall_ts);

            CREATE TABLE IF NOT EXISTS onebot_session_map (
                channel_key TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                character_id TEXT NOT NULL,
                is_group INTEGER NOT NULL,
                created_ts REAL NOT NULL,
                updated_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS onebot_audit_log (
                audit_id INTEGER PRIMARY KEY AUTOINCREMENT,
                wall_ts REAL NOT NULL,
                channel_key TEXT NOT NULL,
                event_kind TEXT NOT NULL,
                detail_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_onebot_audit_ts ON onebot_audit_log(wall_ts);

            CREATE TABLE IF NOT EXISTS onebot_speaker_directory (
                qq_id TEXT NOT NULL,
                group_id TEXT NOT NULL DEFAULT '',
                display_name TEXT NOT NULL,
                updated_ts REAL NOT NULL,
                PRIMARY KEY (qq_id, group_id)
            );

            CREATE TABLE IF NOT EXISTS runtime_config (
                config_key TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS cow_vector_backups (
                row_id INTEGER PRIMARY KEY,
                record_kind TEXT NOT NULL,
                old_vec_json TEXT NOT NULL,
                backed_up_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS global_ledger_rules (
                rule_key TEXT PRIMARY KEY,
                entry_kind TEXT NOT NULL,
                scope TEXT NOT NULL,
                content TEXT NOT NULL,
                status TEXT NOT NULL,
                approval TEXT NOT NULL,
                created_ts REAL NOT NULL,
                updated_ts REAL NOT NULL,
                reason TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_global_ledger_kind_scope ON global_ledger_rules(entry_kind, scope);

            CREATE TABLE IF NOT EXISTS owner_public_fact_whitelist (
                logical_key TEXT PRIMARY KEY,
                source_session_id TEXT NOT NULL,
                character_id TEXT NOT NULL,
                fact_text TEXT NOT NULL,
                entities_json TEXT NOT NULL DEFAULT '[]',
                enabled INTEGER NOT NULL DEFAULT 1,
                approved_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS companion_life_state (
                character_id TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_ts REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS companion_physiology_state (
                character_id TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_ts REAL NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _writerLoopTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            _disposeCts.Cancel();
            try
            {
                await _writerLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore
            }
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    private sealed class DbWorkItem
    {
        private readonly Action<SqliteConnection, SqliteTransaction>? _action;
        private readonly Action<Exception> _fail;
        private readonly Action _complete;

        private DbWorkItem(
            bool isCheckpoint,
            Action<SqliteConnection, SqliteTransaction>? action,
            Action complete,
            Action<Exception> fail)
        {
            IsCheckpoint = isCheckpoint;
            _action = action;
            _complete = complete;
            _fail = fail;
        }

        public bool IsCheckpoint { get; }

        public static DbWorkItem FromAction(Action<SqliteConnection, SqliteTransaction> action, TaskCompletionSource tcs) =>
            new(false, action, () => tcs.TrySetResult(), ex => tcs.TrySetException(ex));

        public static DbWorkItem FromFunc<TResult>(Func<SqliteConnection, SqliteTransaction, TResult> func, TaskCompletionSource<TResult> tcs)
        {
            TResult result = default!;
            return new DbWorkItem(
                false,
                (conn, tx) => result = func(conn, tx),
                () => tcs.TrySetResult(result),
                ex => tcs.TrySetException(ex));
        }

        public static DbWorkItem Checkpoint(TaskCompletionSource tcs) =>
            new(true, null, () => tcs.TrySetResult(), ex => tcs.TrySetException(ex));

        public void Execute(SqliteConnection conn, SqliteTransaction tx) => _action?.Invoke(conn, tx);
        public void Complete() => _complete();
        public void Fail(Exception ex) => _fail(ex);
    }
}
