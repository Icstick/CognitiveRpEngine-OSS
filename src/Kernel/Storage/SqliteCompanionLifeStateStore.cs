using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Storage;

public sealed class SqliteCompanionLifeStateStore : ICompanionLifeStateStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly SqliteSingleWriterActor? _db;
    private readonly object _sync = new();
    private readonly Dictionary<string, CompanionLifeStateSnapshot> _lifeStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompanionPhysiologyPersistedState> _physStates = new(StringComparer.Ordinal);

    public SqliteCompanionLifeStateStore(SqliteSingleWriterActor? db = null)
    {
        _db = db;
    }

    public async Task InitializeAndLoadAsync(CancellationToken ct = default)
    {
        if (_db is null)
        {
            return;
        }

        await _db.EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var conn = _db.OpenReadOnlyConnection();

        var loadedLife = new Dictionary<string, CompanionLifeStateSnapshot>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT character_id, payload_json FROM companion_life_state;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string cid = reader.GetString(0);
                string raw = reader.GetString(1);
                try
                {
                    var snap = JsonSerializer.Deserialize<CompanionLifeStateSnapshot>(raw, JsonOpts);
                    if (snap is not null) loadedLife[cid] = snap;
                }
                catch
                {
                    // Skip malformed state JSON cleanly
                }
            }
        }

        var loadedPhys = new Dictionary<string, CompanionPhysiologyPersistedState>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT character_id, payload_json FROM companion_physiology_state;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string cid = reader.GetString(0);
                string raw = reader.GetString(1);
                try
                {
                    var snap = JsonSerializer.Deserialize<CompanionPhysiologyPersistedState>(raw, JsonOpts);
                    if (snap is not null) loadedPhys[cid] = snap;
                }
                catch
                {
                    // Skip malformed state JSON cleanly
                }
            }
        }

        lock (_sync)
        {
            _lifeStates.Clear();
            foreach (var kv in loadedLife) _lifeStates[kv.Key] = kv.Value;
            _physStates.Clear();
            foreach (var kv in loadedPhys) _physStates[kv.Key] = kv.Value;
        }
    }

    public CompanionLifeStateSnapshot? GetLifeState(string characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId)) return null;
        lock (_sync)
        {
            return _lifeStates.TryGetValue(characterId.Trim(), out var s) ? s : null;
        }
    }

    public async ValueTask SaveLifeStateAsync(CompanionLifeStateSnapshot state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        string cid = state.CharacterId.Trim();
        lock (_sync)
        {
            _lifeStates[cid] = state;
        }

        if (_db is not null)
        {
            string json = JsonSerializer.Serialize(state, JsonOpts);
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO companion_life_state(character_id, payload_json, updated_ts)
                    VALUES (@cid, @json, @ts)
                    ON CONFLICT(character_id) DO UPDATE SET
                        payload_json = excluded.payload_json,
                        updated_ts = excluded.updated_ts;
                    """;
                cmd.Parameters.AddWithValue("@cid", cid);
                cmd.Parameters.AddWithValue("@json", json);
                cmd.Parameters.AddWithValue("@ts", state.LastEvaluatedWallTs);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
    }

    public CompanionPhysiologyPersistedState? GetPhysiologyState(string characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId)) return null;
        lock (_sync)
        {
            return _physStates.TryGetValue(characterId.Trim(), out var s) ? s : null;
        }
    }

    public async ValueTask SavePhysiologyStateAsync(CompanionPhysiologyPersistedState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        string cid = state.CharacterId.Trim();
        lock (_sync)
        {
            _physStates[cid] = state;
        }

        if (_db is not null)
        {
            string json = JsonSerializer.Serialize(state, JsonOpts);
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO companion_physiology_state(character_id, payload_json, updated_ts)
                    VALUES (@cid, @json, @ts)
                    ON CONFLICT(character_id) DO UPDATE SET
                        payload_json = excluded.payload_json,
                        updated_ts = excluded.updated_ts;
                    """;
                cmd.Parameters.AddWithValue("@cid", cid);
                cmd.Parameters.AddWithValue("@json", json);
                cmd.Parameters.AddWithValue("@ts", state.UpdatedWallTs);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
    }
}
