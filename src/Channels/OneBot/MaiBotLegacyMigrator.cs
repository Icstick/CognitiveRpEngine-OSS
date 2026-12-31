using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CognitiveRp.Drivers.Companion;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;
using Microsoft.Data.Sqlite;

namespace CognitiveRp.Channels.OneBot;

public sealed record MaiBotMigrationRequest(
    Guid SessionId,
    string CharacterId = "chihiro",
    string? WorldbookTomlPath = null,
    string? EmberDbPath = null,
    string? SoulLedgerJsonPath = null,
    string? SoulStateJsonPath = null);

public sealed record MaiBotMigrationResult(
    int WorldbookEntriesImported,
    int EmberFragmentsImported,
    int PromisesImported,
    int NudgesImported,
    int TaboosPendingImported,
    int TaboosApprovedImported,
    int AirLessonsPendingImported,
    int AirLessonsApprovedImported,
    IReadOnlyList<string> Warnings,
    bool SoulStateRestored = false);

/// <summary>
/// Read-only legacy asset migrator from legacy MaiBot (worldbook.toml, ember.db, soul_ledger.json)
/// into CognitiveRpEngine (.cepack lorebook, CoW SensoryEskRow memories, and CompanionLedgerService).
/// </summary>
public sealed partial class MaiBotLegacyMigrator
{
    [GeneratedRegex(@"^\s*\[\[\s*(?<arr>[A-Za-z0-9_.\-]+)\s*\]\]\s*$")]
    private static partial Regex TomlArrayTableHeader();

    [GeneratedRegex(@"^\s*\[\s*(?<tbl>[A-Za-z0-9_.\-]+)\s*\]\s*$")]
    private static partial Regex TomlTableHeader();

    [GeneratedRegex(@"""(?<val>(?:\\.|[^""])*)""|'(?<sval>[^']*)'")]
    private static partial Regex QuotedStringToken();

    private readonly CepackStore _cepackStore;
    private readonly ICowRecordStore _cowStore;
    private readonly CompanionLedgerService _ledgerService;
    private readonly IStaticTextEmbedder _embedder;
    private readonly IClockProvider _clock;
    private readonly CompanionDriver? _companionDriver;

    public MaiBotLegacyMigrator(
        CepackStore cepackStore,
        ICowRecordStore cowStore,
        CompanionLedgerService ledgerService,
        IStaticTextEmbedder embedder,
        IClockProvider clock,
        CompanionDriver? companionDriver = null)
    {
        _cepackStore = cepackStore ?? throw new ArgumentNullException(nameof(cepackStore));
        _cowStore = cowStore ?? throw new ArgumentNullException(nameof(cowStore));
        _ledgerService = ledgerService ?? throw new ArgumentNullException(nameof(ledgerService));
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _companionDriver = companionDriver;
    }

    public async Task<MaiBotMigrationResult> MigrateAsync(
        MaiBotMigrationRequest request,
        uint headNodeId,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        int worldbookImported = 0;
        int emberImported = 0;
        int promisesImported = 0;
        int nudgesImported = 0;
        int taboosPending = 0;
        int taboosApproved = 0;
        int airPending = 0;
        int airApproved = 0;

        string charId = string.IsNullOrWhiteSpace(request.CharacterId) ? "chihiro" : request.CharacterId.Trim();

        // 1. worldbook.toml -> LorebookEntry merged into CompiledCepack
        if (!string.IsNullOrWhiteSpace(request.WorldbookTomlPath))
        {
            if (!File.Exists(request.WorldbookTomlPath))
            {
                warnings.Add($"worldbook.toml not found: {request.WorldbookTomlPath}");
            }
            else
            {
                string tomlText = await File.ReadAllTextAsync(request.WorldbookTomlPath, Encoding.UTF8, ct).ConfigureAwait(false);
                List<LorebookEntry> parsedLore = ParseWorldbookToml(tomlText);
                worldbookImported = await MergeLoreIntoCepackAsync(charId, parsedLore, ct).ConfigureAwait(false);
            }
        }

        // 2. Read-only ember.db -> CoW SensoryEskRow
        if (!string.IsNullOrWhiteSpace(request.EmberDbPath))
        {
            if (!File.Exists(request.EmberDbPath))
            {
                warnings.Add($"ember.db not found: {request.EmberDbPath}");
            }
            else
            {
                emberImported = await ImportEmberDbReadOnlyAsync(request.EmberDbPath, charId, headNodeId, warnings, ct).ConfigureAwait(false);
            }
        }

        // 3. soul_ledger.json -> CompanionLedgerService (preserving PendingApproval vs Approved)
        if (!string.IsNullOrWhiteSpace(request.SoulLedgerJsonPath))
        {
            if (!File.Exists(request.SoulLedgerJsonPath))
            {
                warnings.Add($"soul_ledger.json not found: {request.SoulLedgerJsonPath}");
            }
            else
            {
                string jsonText = await File.ReadAllTextAsync(request.SoulLedgerJsonPath, Encoding.UTF8, ct).ConfigureAwait(false);
                (promisesImported, nudgesImported, taboosPending, taboosApproved, airPending, airApproved) =
                    await ImportSoulLedgerJsonAsync(jsonText, headNodeId, warnings, ct).ConfigureAwait(false);
            }
        }

        bool soulStateRestored = false;
        if (!string.IsNullOrWhiteSpace(request.SoulStateJsonPath))
        {
            if (!File.Exists(request.SoulStateJsonPath))
            {
                warnings.Add($"soul_state.json not found: {request.SoulStateJsonPath}");
            }
            else if (_companionDriver is not null)
            {
                string stateJson = await File.ReadAllTextAsync(request.SoulStateJsonPath, Encoding.UTF8, ct).ConfigureAwait(false);
                soulStateRestored = TryRestoreSoulStateJson(stateJson, request.SessionId, charId, warnings);
                if (soulStateRestored && _cowStore is CognitiveRp.Kernel.Storage.TimelineDagStore dagStore)
                {
                    CompanionHomeostasisEngine eng = _companionDriver.GetOrCreateSessionEngine(request.SessionId, charId);
                    await dagStore.RecordStateCalibrationAsync(
                        request.SessionId,
                        EngineMode.Companion,
                        _clock.CurrentWallUnixSeconds,
                        eng.AlignedAnchorState.ToImmutableFloatDictionary(),
                        ct).ConfigureAwait(false);
                }
            }
        }

        return new MaiBotMigrationResult(
            WorldbookEntriesImported: worldbookImported,
            EmberFragmentsImported: emberImported,
            PromisesImported: promisesImported,
            NudgesImported: nudgesImported,
            TaboosPendingImported: taboosPending,
            TaboosApprovedImported: taboosApproved,
            AirLessonsPendingImported: airPending,
            AirLessonsApprovedImported: airApproved,
            Warnings: warnings,
            SoulStateRestored: soulStateRestored);
    }

    public static List<LorebookEntry> ParseWorldbookToml(string tomlText)
    {
        var results = new List<LorebookEntry>();
        if (string.IsNullOrWhiteSpace(tomlText))
        {
            return results;
        }

        var blocks = new List<(string Section, Dictionary<string, string> Fields)>();
        string currentSection = string.Empty;
        Dictionary<string, string>? currentFields = null;

        string[] lines = tomlText.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            Match arrM = TomlArrayTableHeader().Match(trimmed);
            if (arrM.Success)
            {
                currentSection = arrM.Groups["arr"].Value;
                currentFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                blocks.Add((currentSection, currentFields));
                continue;
            }

            Match tblM = TomlTableHeader().Match(trimmed);
            if (tblM.Success)
            {
                currentSection = tblM.Groups["tbl"].Value;
                currentFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                blocks.Add((currentSection, currentFields));
                continue;
            }

            if (currentFields is null) continue;

            int eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            string key = trimmed[..eq].Trim();
            string rawVal = trimmed[(eq + 1)..].Trim();

            // Support multi-line triple-quoted strings """..."""
            if (rawVal.StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                string afterOpen = rawVal[3..];
                int closeSameLine = afterOpen.IndexOf("\"\"\"", StringComparison.Ordinal);
                if (closeSameLine >= 0)
                {
                    sb.Append(afterOpen[..closeSameLine]);
                }
                else
                {
                    sb.AppendLine(afterOpen);
                    while (i + 1 < lines.Length)
                    {
                        i++;
                        int closeIdx = lines[i].IndexOf("\"\"\"", StringComparison.Ordinal);
                        if (closeIdx >= 0)
                        {
                            sb.Append(lines[i][..closeIdx]);
                            break;
                        }
                        sb.AppendLine(lines[i]);
                    }
                }
                currentFields[key] = sb.ToString().Trim();
                continue;
            }

            // Support multi-line array values [...]
            if (rawVal.StartsWith('[') && !rawVal.Contains(']'))
            {
                var sb = new StringBuilder(rawVal);
                while (i + 1 < lines.Length && !sb.ToString().Contains(']'))
                {
                    i++;
                    sb.Append(' ').Append(lines[i].Trim());
                }
                rawVal = sb.ToString();
            }

            currentFields[key] = rawVal;
        }

        int order = 100;
        foreach (var (section, fields) in blocks)
        {
            string content = ExtractScalar(fields, "content", "text", "body", "value");
            if (string.IsNullOrWhiteSpace(content)) continue;

            string entryId = ExtractScalar(fields, "id", "entry_id", "name", "title");
            if (string.IsNullOrWhiteSpace(entryId))
            {
                entryId = $"wb_{section.Replace('.', '_')}_{order}";
            }

            List<string> keys = ExtractStringList(fields, "keys", "keywords", "triggers", "tags");
            if (keys.Count == 0)
            {
                keys.Add(entryId);
            }

            bool isConstant = string.Equals(ExtractScalar(fields, "constant", "always_on"), "true", StringComparison.OrdinalIgnoreCase);
            string rawScope = ExtractScalar(fields, "scope").Trim().ToLowerInvariant();
            string normScope = rawScope is "private" or "group" ? rawScope : "both";
            int insertionOrder = order++;
            string rawPriority = ExtractScalar(fields, "priority");
            if (int.TryParse(rawPriority, out int priority))
            {
                insertionOrder = 1000 - priority;
            }
            results.Add(new LorebookEntry(
                EntryId: entryId,
                Keys: [.. keys.Distinct(StringComparer.OrdinalIgnoreCase)],
                Content: content,
                Constant: isConstant,
                UseRegex: false,
                InsertionOrder: insertionOrder,
                Scope: normScope));
        }

        return results;
    }

    private async Task<int> MergeLoreIntoCepackAsync(
        string characterId,
        List<LorebookEntry> parsedLore,
        CancellationToken ct)
    {
        if (parsedLore.Count == 0)
        {
            return 0;
        }

        CompiledCepack? existing = _cepackStore.GetPackage(characterId);
        if (existing is null)
        {
            return 0;
        }

        var merged = new Dictionary<string, LorebookEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (LorebookEntry e in existing.Tier2LoreEntries)
        {
            merged[e.EntryId] = e;
        }

        int added = 0;
        foreach (LorebookEntry e in parsedLore)
        {
            merged[e.EntryId] = e;
            added++;
        }

        CompiledCepack updated = existing with
        {
            Tier2LoreEntries = [.. merged.Values.OrderBy(e => e.InsertionOrder)]
        };

        await _cepackStore.PersistPackageAsync(updated, $"{characterId}_migrated.cepack", _clock.CurrentWallUnixSeconds, ct).ConfigureAwait(false);
        return added;
    }

    private async Task<int> ImportEmberDbReadOnlyAsync(
        string emberDbPath,
        string characterId,
        uint headNodeId,
        List<string> warnings,
        CancellationToken ct)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(emberDbPath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();

        // Discover candidate table in ember.db
        var tables = new List<string>();
        using (var tCmd = conn.CreateCommand())
        {
            tCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
            using var reader = tCmd.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        string? targetTable = tables.FirstOrDefault(t =>
            t.Equals("fragment", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("ember_fragments", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("fragments", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("memory_fragments", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("memories", StringComparison.OrdinalIgnoreCase));

        if (targetTable is null)
        {
            warnings.Add($"No recognized fragment table found in ember.db (tables: {string.Join(", ", tables)}).");
            return 0;
        }

        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cCmd = conn.CreateCommand())
        {
            cCmd.CommandText = $"PRAGMA table_info(\"{targetTable}\");";
            using var reader = cCmd.ExecuteReader();
            while (reader.Read())
            {
                cols.Add(reader.GetString(1));
            }
        }

        string? contentCol = new[] { "content", "text", "fragment", "summary", "memory" }
            .FirstOrDefault(c => cols.Contains(c));
        if (contentCol is null)
        {
            warnings.Add($"Table '{targetTable}' has no content/text column.");
            return 0;
        }

        string? statusCol = new[] { "status", "state" }.FirstOrDefault(c => cols.Contains(c));
        string? archivedCol = new[] { "archived", "is_archived" }.FirstOrDefault(c => cols.Contains(c));
        string? weightCol = new[] { "weight", "salience", "importance", "arousal" }.FirstOrDefault(c => cols.Contains(c));
        string? valenceCol = new[] { "valence" }.FirstOrDefault(c => cols.Contains(c));

        var selectCols = new List<string> { $"\"{contentCol}\"" };
        if (statusCol is not null) selectCols.Add($"\"{statusCol}\"");
        if (archivedCol is not null) selectCols.Add($"\"{archivedCol}\"");
        if (weightCol is not null) selectCols.Add($"\"{weightCol}\"");
        if (valenceCol is not null) selectCols.Add($"\"{valenceCol}\"");

        var fragments = new List<(string Text, float Salience, float Valence)>();
        using (var qCmd = conn.CreateCommand())
        {
            string whereClause = statusCol is not null
                ? $" WHERE LOWER(COALESCE(\"{statusCol}\", '')) NOT IN ('archived', 'deleted')"
                : string.Empty;
            qCmd.CommandText = $"SELECT {string.Join(", ", selectCols)} FROM \"{targetTable}\"{whereClause} LIMIT 500;";
            using var reader = qCmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                string text = reader.GetString(0).Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;

                int colIdx = 1;
                if (statusCol is not null)
                {
                    string st = reader.IsDBNull(colIdx) ? string.Empty : reader.GetValue(colIdx).ToString() ?? string.Empty;
                    colIdx++;
                    if (st.Equals("archived", StringComparison.OrdinalIgnoreCase) ||
                        st.Equals("deleted", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                if (archivedCol is not null)
                {
                    bool arch = !reader.IsDBNull(colIdx) && Convert.ToInt32(reader.GetValue(colIdx)) != 0;
                    colIdx++;
                    if (arch) continue;
                }

                float salience = 0.35f;
                if (weightCol is not null)
                {
                    if (!reader.IsDBNull(colIdx))
                    {
                        salience = Math.Clamp(Convert.ToSingle(reader.GetValue(colIdx)), 0.05f, 1.0f);
                    }
                    colIdx++;
                }

                float valence = 0.15f;
                if (valenceCol is not null)
                {
                    if (!reader.IsDBNull(colIdx))
                    {
                        valence = Math.Clamp(Convert.ToSingle(reader.GetValue(colIdx)), -1.0f, 1.0f);
                    }
                }

                fragments.Add((text, salience, valence));
            }
        }

        int imported = 0;
        foreach (var (text, salience, valence) in fragments)
        {
            string evidence = text.Length <= 80 ? text : text[..80];
            var semArr = new Half[StaticTextEmbedder.EmbeddingDim];
            _embedder.Embed256(text, semArr);

            string key = $"esk:h:ember_{Blake3Hasher.HashHex16($"{characterId}:{text}")}";
            var row = new SensoryEskRow(
                RowId: 0,
                LogicalKey: key,
                BornNodeId: headNodeId,
                RetiredAtNodeId: null,
                ProvenanceNodeIds: [headNodeId],
                OwnerPov: characterId,
                AudienceScope: ["user", characterId],
                SourceTag: new SourceMonitoringTag(EpistemicMode.DirectWitnessed, "ember.db", 0.9f),
                TactileCues: ImmutableArray<string>.Empty,
                OlfactoryCues: ImmutableArray<string>.Empty,
                ThermalCues: ImmutableArray<string>.Empty,
                AuditorySilenceCues: ImmutableArray<string>.Empty,
                MicroSceneEvidence: evidence,
                VerbatimQuote: text.Length <= 140 ? text : text[..140],
                LinkedTotemIds: ImmutableArray<string>.Empty,
                EncStateVec: [68f, 35f, 58f, 72f, 20f, 10f],
                StaticSemVec256: [.. semArr],
                ArousalNorm: salience,
                Valence: valence,
                UnresolvedConflict: 0.1f,
                BaseHalfLifeSeconds: 30f * 86400f,
                StcRescueBoost: 0.15f,
                DecayTier: MemoryDecayTier.Episodic);

            await _cowStore.AppendAsync(row, ct).ConfigureAwait(false);
            imported++;
        }

        return imported;
    }

    private async Task<(int Promises, int Nudges, int TaboosPending, int TaboosApproved, int AirPending, int AirApproved)>
        ImportSoulLedgerJsonAsync(string jsonText, uint headNodeId, List<string> warnings, CancellationToken ct)
    {
        int promises = 0, nudges = 0, taboosPending = 0, taboosApproved = 0, airPending = 0, airApproved = 0;
        double now = _clock.CurrentWallUnixSeconds;

        using JsonDocument doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("soul_ledger.json root is not a JSON object.");
            return (0, 0, 0, 0, 0, 0);
        }

        if (doc.RootElement.TryGetProperty("promises", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in pArr.EnumerateArray())
            {
                string status = GetJsonStr(p, "status");
                string content = GetJsonStr(p, "content");
                if (!status.Equals("open", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }
                string person = GetJsonStr(p, "person");
                string due = GetJsonStr(p, "due_hint");
                await _ledgerService.AddPromiseAsync(
                    headNodeId,
                    content,
                    person: string.IsNullOrWhiteSpace(person) ? "主人" : person,
                    dueHint: due,
                    now: now,
                    ct: ct).ConfigureAwait(false);
                promises++;
            }
        }

        if (doc.RootElement.TryGetProperty("nudges", out var nArr) && nArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement n in nArr.EnumerateArray())
            {
                string status = GetJsonStr(n, "status");
                string content = GetJsonStr(n, "content");
                if (!status.Equals("pending", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }
                double minGap = n.TryGetProperty("min_gap_hours", out var mg) && mg.TryGetDouble(out double d) ? d : 2.0;
                await _ledgerService.AddNudgeAsync(headNodeId, content, minGapHours: minGap, now: now, ct: ct).ConfigureAwait(false);
                nudges++;
            }
        }

        if (doc.RootElement.TryGetProperty("taboos", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in tArr.EnumerateArray())
            {
                string status = GetJsonStr(t, "status");
                string content = GetJsonStr(t, "content");
                string reason = GetJsonStr(t, "reason");
                if (string.IsNullOrWhiteSpace(content)) continue;

                if (status.Equals("pending_approval", StringComparison.OrdinalIgnoreCase))
                {
                    await _ledgerService.ProposeTabooAsync(headNodeId, content, reason: reason, now: now, ct: ct).ConfigureAwait(false);
                    taboosPending++;
                }
                else if (status.Equals("approved", StringComparison.OrdinalIgnoreCase))
                {
                    var proposed = await _ledgerService.ProposeTabooAsync(headNodeId, content, reason: reason, now: now, ct: ct).ConfigureAwait(false);
                    await _ledgerService.ApproveTabooAsync(headNodeId, proposed.LogicalKey, now: now, ct: ct).ConfigureAwait(false);
                    taboosApproved++;
                }
            }
        }

        if (doc.RootElement.TryGetProperty("air_lessons", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in aArr.EnumerateArray())
            {
                string status = GetJsonStr(a, "status");
                string content = GetJsonStr(a, "content");
                string scope = GetJsonStr(a, "scope");
                string reason = GetJsonStr(a, "reason");
                if (string.IsNullOrWhiteSpace(content)) continue;

                if (status.Equals("pending_approval", StringComparison.OrdinalIgnoreCase))
                {
                    await _ledgerService.ProposeAirLessonAsync(headNodeId, content, scope: scope, reason: reason, now: now, ct: ct).ConfigureAwait(false);
                    airPending++;
                }
                else if (status.Equals("approved", StringComparison.OrdinalIgnoreCase))
                {
                    var proposed = await _ledgerService.ProposeAirLessonAsync(headNodeId, content, scope: scope, reason: reason, now: now, ct: ct).ConfigureAwait(false);
                    await _ledgerService.ApproveAirLessonAsync(headNodeId, proposed.LogicalKey, now: now, ct: ct).ConfigureAwait(false);
                    airApproved++;
                }
            }
        }

        return (promises, nudges, taboosPending, taboosApproved, airPending, airApproved);
    }

    private static string ExtractScalar(Dictionary<string, string> fields, params string[] names)
    {
        foreach (string n in names)
        {
            if (fields.TryGetValue(n, out string? raw) && !string.IsNullOrWhiteSpace(raw))
            {
                return UnquoteTomlScalar(raw);
            }
        }
        return string.Empty;
    }

    private static List<string> ExtractStringList(Dictionary<string, string> fields, params string[] names)
    {
        var list = new List<string>();
        foreach (string n in names)
        {
            if (!fields.TryGetValue(n, out string? raw) || string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.Trim();
            if (trimmed.StartsWith('['))
            {
                foreach (Match m in QuotedStringToken().Matches(trimmed))
                {
                    string v = m.Groups["val"].Success
                        ? m.Groups["val"].Value.Replace("\\\"", "\"", StringComparison.Ordinal)
                        : m.Groups["sval"].Value;
                    if (!string.IsNullOrWhiteSpace(v)) list.Add(v.Trim());
                }
            }
            else
            {
                string scalar = UnquoteTomlScalar(trimmed);
                foreach (string part in scalar.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrWhiteSpace(part)) list.Add(part);
                }
            }
            if (list.Count > 0) return list;
        }
        return list;
    }

    private static string UnquoteTomlScalar(string raw)
    {
        string t = raw.Trim();
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
        {
            return t[1..^1].Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal).Trim();
        }
        return t;
    }

    private bool TryRestoreSoulStateJson(string jsonText, Guid sessionId, string characterId, List<string> warnings)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                warnings.Add("soul_state.json root is not a JSON object.");
                return false;
            }

            CompanionHomeostasisEngine eng = _companionDriver!.GetOrCreateSessionEngine(sessionId, characterId);
            var p = eng.Profile;

            double ReadDim(string name, double fallback) =>
                doc.RootElement.TryGetProperty(name, out JsonElement el) && el.TryGetDouble(out double v)
                    ? Math.Clamp(v, p.GetFloor(name), 100.0)
                    : fallback;

            var vec = new StateVector6D(
                ReadDim("closeness", p.BaselineCloseness),
                ReadDim("barrier", p.BaselineBarrier),
                ReadDim("warmth", p.BaselineWarmth),
                ReadDim("energy", p.BaselineEnergy),
                ReadDim("lingering", p.BaselineLingering),
                ReadDim("fluster", p.BaselineFluster));

            eng.RestoreAnchor(vec, _clock.CurrentWallUnixSeconds, 0.0);

            if (doc.RootElement.TryGetProperty("last_user_msg_ts", out var lu) && lu.TryGetDouble(out double luTs) && luTs > 0.0)
            {
                eng.LastUserMsgTs = luTs;
            }
            if (doc.RootElement.TryGetProperty("last_bot_send_ts", out var lb) && lb.TryGetDouble(out double lbTs) && lbTs > 0.0)
            {
                eng.LastBotSendTs = lbTs;
            }
            return true;
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to restore soul_state.json: {ex.Message}");
            return false;
        }
    }

    private static string GetJsonStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
}
