using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Storage;

namespace CognitiveRp.Kernel.Storage;

/// <summary>
/// Thread-safe SQLite-backed cross-session read-only global shared memory store.
/// Invariants:
/// 1) global_ledger_rules ONLY allows 'taboo' and 'air_lesson' (never 'promise' or 'nudge').
/// 2) owner_public_fact_whitelist starts empty and is ONLY modified via explicit admin opt-in.
/// </summary>
public sealed class SqliteGlobalSharedMemoryStore : IGlobalSharedMemoryStore
{
    private readonly SqliteSingleWriterActor? _db;
    private readonly object _sync = new();
    private readonly Dictionary<string, GlobalLedgerRuleEntry> _rules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PublicWhitelistedFactEntry> _whitelistedFacts = new(StringComparer.Ordinal);

    public SqliteGlobalSharedMemoryStore(SqliteSingleWriterActor? db = null)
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

        var loadedRules = new Dictionary<string, GlobalLedgerRuleEntry>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT rule_key, entry_kind, scope, content, status, approval, created_ts, updated_ts, reason
                FROM global_ledger_rules;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string key = reader.GetString(0);
                string kind = reader.GetString(1);
                if (!IsAllowedGlobalRuleKind(kind))
                {
                    continue;
                }
                string scope = NormalizeGlobalScope(kind, reader.GetString(2));
                string content = reader.GetString(3);
                string status = reader.GetString(4);
                ApprovalStatus approval = Enum.TryParse<ApprovalStatus>(reader.GetString(5), ignoreCase: true, out var parsed)
                    ? parsed
                    : ApprovalStatus.PendingApproval;
                double createdTs = reader.GetDouble(6);
                double updatedTs = reader.GetDouble(7);
                string reason = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);

                loadedRules[key] = new GlobalLedgerRuleEntry(
                    key, kind, scope, content, status, approval, createdTs, updatedTs, reason);
            }
        }

        var loadedFacts = new Dictionary<string, PublicWhitelistedFactEntry>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT logical_key, source_session_id, character_id, fact_text, entities_json, enabled, approved_ts
                FROM owner_public_fact_whitelist;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string key = reader.GetString(0);
                Guid sourceSessionId = Guid.TryParse(reader.GetString(1), out Guid g) ? g : Guid.Empty;
                string charId = reader.GetString(2);
                string factText = reader.GetString(3);
                string entitiesJson = reader.IsDBNull(4) ? "[]" : reader.GetString(4);
                bool enabled = reader.GetInt32(5) != 0;
                double approvedTs = reader.GetDouble(6);

                ImmutableArray<string> entities = ImmutableArray<string>.Empty;
                try
                {
                    string[]? parsed = JsonSerializer.Deserialize<string[]>(entitiesJson);
                    if (parsed is { Length: > 0 })
                    {
                        entities = [.. parsed.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())];
                    }
                }
                catch
                {
                    // Ignore malformed entity JSON
                }

                loadedFacts[key] = new PublicWhitelistedFactEntry(
                    key, sourceSessionId, charId, factText, entities, enabled, approvedTs);
            }
        }

        lock (_sync)
        {
            _rules.Clear();
            foreach (var kv in loadedRules) _rules[kv.Key] = kv.Value;
            _whitelistedFacts.Clear();
            foreach (var kv in loadedFacts) _whitelistedFacts[kv.Key] = kv.Value;
        }
    }

    public IReadOnlyList<GlobalLedgerRuleEntry> ListGlobalRules(string? entryKind = null, bool onlyApproved = false)
    {
        string? cleanKind = string.IsNullOrWhiteSpace(entryKind) ? null : entryKind.Trim().ToLowerInvariant();
        lock (_sync)
        {
            return _rules.Values
                .Where(r => (cleanKind is null || string.Equals(r.EntryKind, cleanKind, StringComparison.OrdinalIgnoreCase))
                            && (!onlyApproved || r.Approval == ApprovalStatus.Approved))
                .OrderByDescending(r => r.UpdatedAtTs)
                .ThenBy(r => r.RuleKey, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public async ValueTask<GlobalLedgerRuleEntry> UpsertGlobalRuleAsync(
        string entryKind,
        string scope,
        string content,
        ApprovalStatus approval,
        double nowTs,
        string reason = "",
        string? ruleKey = null,
        CancellationToken ct = default)
    {
        string normKind = (entryKind ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsAllowedGlobalRuleKind(normKind))
        {
            throw new InvalidOperationException(
                $"Global shared ledger forbids entryKind '{entryKind}'. Only 'taboo' and 'air_lesson' are allowed; promises/nudges are strictly session-private.");
        }

        string cleanContent = (content ?? string.Empty).Trim();
        if (cleanContent.Length == 0)
        {
            throw new ArgumentException("Global rule content cannot be empty.", nameof(content));
        }
        if (cleanContent.Length > 120)
        {
            cleanContent = cleanContent[..120];
        }

        string normScope = NormalizeGlobalScope(normKind, scope);
        string status = approval switch
        {
            ApprovalStatus.Approved => "approved",
            ApprovalStatus.Rejected => "rejected",
            ApprovalStatus.Revoked => "revoked",
            ApprovalStatus.Superseded => "superseded",
            _ => "pending_approval"
        };

        string key = string.IsNullOrWhiteSpace(ruleKey)
            ? MakeDeterministicRuleKey(normKind, normScope, cleanContent)
            : ruleKey.Trim();

        GlobalLedgerRuleEntry entry;
        lock (_sync)
        {
            double createdTs = _rules.TryGetValue(key, out var existing) ? existing.CreatedAtTs : nowTs;
            entry = new GlobalLedgerRuleEntry(
                RuleKey: key,
                EntryKind: normKind,
                Scope: normScope,
                Content: cleanContent,
                Status: status,
                Approval: approval,
                CreatedAtTs: createdTs,
                UpdatedAtTs: nowTs,
                Reason: (reason ?? string.Empty).Trim());
            _rules[key] = entry;
        }

        if (_db is not null)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO global_ledger_rules(
                        rule_key, entry_kind, scope, content, status, approval, created_ts, updated_ts, reason)
                    VALUES (@k, @kind, @scope, @content, @status, @app, @cts, @uts, @reason)
                    ON CONFLICT(rule_key) DO UPDATE SET
                        entry_kind = excluded.entry_kind,
                        scope = excluded.scope,
                        content = excluded.content,
                        status = excluded.status,
                        approval = excluded.approval,
                        updated_ts = excluded.updated_ts,
                        reason = excluded.reason;
                    """;
                cmd.Parameters.AddWithValue("@k", entry.RuleKey);
                cmd.Parameters.AddWithValue("@kind", entry.EntryKind);
                cmd.Parameters.AddWithValue("@scope", entry.Scope);
                cmd.Parameters.AddWithValue("@content", entry.Content);
                cmd.Parameters.AddWithValue("@status", entry.Status);
                cmd.Parameters.AddWithValue("@app", entry.Approval.ToString());
                cmd.Parameters.AddWithValue("@cts", entry.CreatedAtTs);
                cmd.Parameters.AddWithValue("@uts", entry.UpdatedAtTs);
                cmd.Parameters.AddWithValue("@reason", entry.Reason);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }

        return entry;
    }

    public async ValueTask<bool> DeleteOrRevokeGlobalRuleAsync(string ruleKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return false;
        string cleanKey = ruleKey.Trim();
        bool existed;
        lock (_sync)
        {
            existed = _rules.Remove(cleanKey);
        }

        if (_db is not null)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM global_ledger_rules WHERE rule_key = @k;";
                cmd.Parameters.AddWithValue("@k", cleanKey);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }

        return existed;
    }

    public IReadOnlyList<PublicWhitelistedFactEntry> ListWhitelistedFacts(bool onlyEnabled = false)
    {
        lock (_sync)
        {
            return _whitelistedFacts.Values
                .Where(f => !onlyEnabled || f.Enabled)
                .OrderByDescending(f => f.ApprovedAtTs)
                .ThenBy(f => f.LogicalKey, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public async ValueTask<PublicWhitelistedFactEntry> UpsertWhitelistedFactAsync(
        string logicalKey,
        Guid sourceSessionId,
        string characterId,
        string factText,
        ImmutableArray<string> entities,
        bool enabled,
        double nowTs,
        CancellationToken ct = default)
    {
        string cleanKey = (logicalKey ?? string.Empty).Trim();
        string cleanFact = (factText ?? string.Empty).Trim();
        if (cleanKey.Length == 0) throw new ArgumentException("LogicalKey cannot be empty.", nameof(logicalKey));
        if (cleanFact.Length == 0) throw new ArgumentException("FactText cannot be empty.", nameof(factText));

        ImmutableArray<string> cleanEntities = entities.IsDefaultOrEmpty
            ? ImmutableArray<string>.Empty
            : [.. entities.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).Distinct(StringComparer.Ordinal)];

        var entry = new PublicWhitelistedFactEntry(
            LogicalKey: cleanKey,
            SourceSessionId: sourceSessionId,
            CharacterId: string.IsNullOrWhiteSpace(characterId) ? "chihiro" : characterId.Trim(),
            FactText: cleanFact,
            Entities: cleanEntities,
            Enabled: enabled,
            ApprovedAtTs: nowTs);

        lock (_sync)
        {
            _whitelistedFacts[cleanKey] = entry;
        }

        if (_db is not null)
        {
            string entitiesJson = JsonSerializer.Serialize(cleanEntities.ToArray());
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO owner_public_fact_whitelist(
                        logical_key, source_session_id, character_id, fact_text, entities_json, enabled, approved_ts)
                    VALUES (@k, @sid, @cid, @text, @ents, @en, @ts)
                    ON CONFLICT(logical_key) DO UPDATE SET
                        source_session_id = excluded.source_session_id,
                        character_id = excluded.character_id,
                        fact_text = excluded.fact_text,
                        entities_json = excluded.entities_json,
                        enabled = excluded.enabled,
                        approved_ts = excluded.approved_ts;
                    """;
                cmd.Parameters.AddWithValue("@k", entry.LogicalKey);
                cmd.Parameters.AddWithValue("@sid", entry.SourceSessionId.ToString("D"));
                cmd.Parameters.AddWithValue("@cid", entry.CharacterId);
                cmd.Parameters.AddWithValue("@text", entry.FactText);
                cmd.Parameters.AddWithValue("@ents", entitiesJson);
                cmd.Parameters.AddWithValue("@en", entry.Enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("@ts", entry.ApprovedAtTs);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }

        return entry;
    }

    public async ValueTask<bool> RemoveWhitelistedFactAsync(string logicalKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(logicalKey)) return false;
        string cleanKey = logicalKey.Trim();
        bool existed;
        lock (_sync)
        {
            existed = _whitelistedFacts.Remove(cleanKey);
        }

        if (_db is not null)
        {
            await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM owner_public_fact_whitelist WHERE logical_key = @k;";
                cmd.Parameters.AddWithValue("@k", cleanKey);
                cmd.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }

        return existed;
    }

    private static bool IsAllowedGlobalRuleKind(string kind) =>
        string.Equals(kind, "taboo", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "air_lesson", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeGlobalScope(string kind, string? rawScope)
    {
        string s = (rawScope ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(kind, "taboo", StringComparison.OrdinalIgnoreCase))
        {
            return s is "group" or "private" ? s : "both";
        }
        return s is "private" or "both" ? s : "group";
    }

    private static string MakeDeterministicRuleKey(string kind, string scope, string content)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}|{scope}|{content}"));
        return $"global:{kind}:{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}";
    }
}
