using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Storage;
using Microsoft.Data.Sqlite;

namespace CognitiveRp.Kernel.Assets;

public sealed class CepackStore : ICepackAssetStore
{
    private static readonly DateTimeOffset DeterministicTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions SeedJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SqliteSingleWriterActor? _db;
    private readonly ConcurrentDictionary<string, CompiledCepack> _packages = new(StringComparer.Ordinal);

    public CepackStore(SqliteSingleWriterActor? db = null)
    {
        _db = db;
    }

    public void Register(CompiledCepack package)
    {
        _packages[package.CharacterId] = package;
    }

    public IReadOnlyList<string> GetRegisteredCharacterIds() =>
        [.. _packages.Keys.OrderBy(k => k, StringComparer.Ordinal)];

    public async Task PersistPackageAsync(
        CompiledCepack package,
        string fileName = "package.cepack",
        double updatedTs = 0.0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        Register(package);

        if (_db is null)
        {
            return;
        }

        byte[] blob = SerializeToCepackBytes(package);
        string safeFileName = string.IsNullOrWhiteSpace(fileName) ? $"{package.CharacterId}.cepack" : fileName;
        double ts = updatedTs > 0.0 ? updatedTs : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await _db.ExecuteWriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO cepack_packages(character_id, file_name, compiled_cepack_blob, updated_ts)
                VALUES (@cid, @fn, @blob, @ts);
                """;
            cmd.Parameters.AddWithValue("@cid", package.CharacterId);
            cmd.Parameters.AddWithValue("@fn", safeFileName);
            cmd.Parameters.AddWithValue("@blob", blob);
            cmd.Parameters.AddWithValue("@ts", ts);
            cmd.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);
    }

    public async Task InitializeAndLoadAsync(CancellationToken ct = default)
    {
        if (_db is null)
        {
            return;
        }

        await _db.EnsureSchemaAsync(ct).ConfigureAwait(false);
        using SqliteConnection conn = _db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT compiled_cepack_blob FROM cepack_packages ORDER BY character_id ASC;";
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            byte[] blob = (byte[])reader.GetValue(0);
            if (blob.Length > 0)
            {
                _ = LoadCepackBytes(blob, register: true);
            }
        }
    }

    public CompiledCepack? GetPackage(string characterId) =>
        _packages.TryGetValue(characterId, out CompiledCepack? pkg) ? pkg : null;

    public CepackDriverCatalog? GetCatalog(string characterId) =>
        _packages.TryGetValue(characterId, out CompiledCepack? pkg) ? pkg.DriverCatalog : null;

    public static void WriteCepackZip(string outputPath, CompiledCepack pkg)
    {
        string fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        byte[] bytes = SerializeToCepackBytes(pkg);
        File.WriteAllBytes(fullPath, bytes);
    }

    public static byte[] SerializeToCepackBytes(CompiledCepack pkg)
    {
        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

        var manifest = new JsonObject
        {
            ["format"] = pkg.FormatVersion,
            ["character_id"] = pkg.CharacterId,
            ["name"] = pkg.Name
        };
        entries["manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var tier0 = new JsonObject
        {
            ["tier0a_world"] = pkg.Tier0aWorldBytes,
            ["tier0b_actor"] = pkg.Tier0bActorBytes
        };
        entries["tier0_genesis.json"] = Encoding.UTF8.GetBytes(tier0.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        entries["dynamics.toml"] = Encoding.UTF8.GetBytes(SerializeDynamicsToml(pkg.DriverCatalog));
        entries["routine_affordances.toml"] = Encoding.UTF8.GetBytes(SerializeRoutineAffordancesToml(pkg.DriverCatalog.RoutineAffordances));
        entries["epistemic_pov.json"] = pkg.InitialSeeds is { IsEmpty: false } seeds
            ? Encoding.UTF8.GetBytes(JsonSerializer.Serialize(seeds, SeedJsonOptions))
            : "{}"u8.ToArray();
        entries["voice_anchors.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pkg.RegexScripts));
        entries["relational_seeds.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pkg.DriverCatalog.ArcPhases));

        var loreSb = new StringBuilder();
        foreach (LorebookEntry lore in pkg.Tier2LoreEntries)
        {
            loreSb.AppendLine(JsonSerializer.Serialize(lore));
        }
        entries["lore/entries.jsonl"] = Encoding.UTF8.GetBytes(loreSb.ToString());

        var storySb = new StringBuilder();
        foreach (StoryletSpec st in pkg.DriverCatalog.Storylets)
        {
            storySb.AppendLine(JsonSerializer.Serialize(st));
        }
        entries["storylets/pack.jsonl"] = Encoding.UTF8.GetBytes(storySb.ToString());

        if (pkg.DriverCatalog.LifeCatalog is { } lifeCat)
        {
            entries["life/catalog.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(lifeCat, SeedJsonOptions));
        }

        foreach (var (k, v) in pkg.Assets)
        {
            string norm = CepackCompiler.NormalizeSafeZipPath(k);
            entries[norm] = v;
        }
        foreach (var (k, v) in pkg.LegacyPreservedFiles)
        {
            string norm = CepackCompiler.NormalizeSafeZipPath(k);
            entries[norm] = v;
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, data) in entries)
            {
                ZipArchiveEntry e = zip.CreateEntry(path, CompressionLevel.Optimal);
                e.LastWriteTime = DeterministicTimestamp;
                using Stream s = e.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }

    public CompiledCepack LoadCepackZip(string cepackPath, bool register = true)
    {
        using FileStream fs = File.OpenRead(cepackPath);
        return LoadCepackStream(fs, register);
    }

    public CompiledCepack LoadCepackBytes(byte[] zipBytes, bool register = true)
    {
        using var ms = new MemoryStream(zipBytes, writable: false);
        return LoadCepackStream(ms, register);
    }

    public CompiledCepack LoadCepackStream(Stream stream, bool register = true)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            string norm = CepackCompiler.NormalizeSafeZipPath(entry.FullName);
            if (entry.Length > CepackCompiler.MaxEntryBytes)
            {
                throw new InvalidDataException($"Entry '{norm}' exceeds 64MB limit.");
            }
            files[norm] = CepackCompiler.ReadZipEntryBounded(
                entry,
                CepackCompiler.MaxEntryBytes,
                ref totalBytes,
                CepackCompiler.MaxTotalUncompressedBytes);
        }

        if (!files.TryGetValue("manifest.json", out byte[]? manBytes) ||
            !files.TryGetValue("tier0_genesis.json", out byte[]? t0Bytes))
        {
            throw new InvalidDataException("Invalid .cepack archive: missing manifest.json or tier0_genesis.json.");
        }

        JsonNode man = JsonNode.Parse(manBytes)!;
        string format = man["format"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(format, CepackCompiler.FormatVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported .cepack format '{format}'.");
        }

        string charId = man["character_id"]!.GetValue<string>();
        string name = man["name"]?.GetValue<string>() ?? charId;

        JsonNode t0 = JsonNode.Parse(t0Bytes)!;
        string tier0a = t0["tier0a_world"]?.GetValue<string>() ?? string.Empty;
        string tier0b = t0["tier0b_actor"]?.GetValue<string>() ?? string.Empty;

        var lore = new List<LorebookEntry>();
        if (files.TryGetValue("lore/entries.jsonl", out byte[]? loreBytes))
        {
            foreach (string line in Encoding.UTF8.GetString(loreBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                LorebookEntry? item = JsonSerializer.Deserialize<LorebookEntry>(line);
                if (item is not null) lore.Add(item);
            }
        }

        var storylets = new List<StoryletSpec>();
        if (files.TryGetValue("storylets/pack.jsonl", out byte[]? stBytes))
        {
            foreach (string line in Encoding.UTF8.GetString(stBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                StoryletSpec? st = JsonSerializer.Deserialize<StoryletSpec>(line);
                if (st is not null) storylets.Add(st);
            }
        }

        var regexScripts = files.TryGetValue("voice_anchors.json", out byte[]? vaBytes)
            ? JsonSerializer.Deserialize<ImmutableArray<RegexScriptEntry>>(vaBytes)
            : ImmutableArray<RegexScriptEntry>.Empty;

        var arcPhases = files.TryGetValue("relational_seeds.json", out byte[]? arcBytes)
            ? JsonSerializer.Deserialize<ImmutableArray<ArcPhaseDefinition>>(arcBytes)
            : ImmutableArray<ArcPhaseDefinition>.Empty;

        var (baselines, halfLives, floors) = files.TryGetValue("dynamics.toml", out byte[]? dynBytes)
            ? ParseDynamicsToml(Encoding.UTF8.GetString(dynBytes))
            : (StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
               StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
               StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors));

        var routines = files.TryGetValue("routine_affordances.toml", out byte[]? rtBytes)
            ? ParseRoutineAffordancesToml(Encoding.UTF8.GetString(rtBytes))
            : ImmutableArray<RoutineAffordanceSpec>.Empty;

        CepackInitialSeeds? initialSeeds = null;
        if (files.TryGetValue("epistemic_pov.json", out byte[]? povBytes) && povBytes.Length > 2)
        {
            CepackInitialSeeds? parsedSeeds = JsonSerializer.Deserialize<CepackInitialSeeds>(povBytes, SeedJsonOptions);
            if (parsedSeeds is not null)
            {
                var normalized = new CepackInitialSeeds(
                    parsedSeeds.Beliefs.IsDefault ? ImmutableArray<DyadicBeliefFrameRow>.Empty : parsedSeeds.Beliefs,
                    parsedSeeds.Clocks.IsDefault ? ImmutableArray<OffScreenClockRow>.Empty : parsedSeeds.Clocks,
                    parsedSeeds.Ledgers.IsDefault ? ImmutableArray<ProspectiveLedgerRow>.Empty : parsedSeeds.Ledgers,
                    parsedSeeds.Totems.IsDefault ? ImmutableArray<SharedTotemRow>.Empty : parsedSeeds.Totems);
                if (!normalized.IsEmpty)
                {
                    initialSeeds = normalized;
                }
            }
        }

        var assets = files.Where(kv => kv.Key.StartsWith("assets/", StringComparison.Ordinal))
            .ToImmutableDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var legacy = files.Where(kv => kv.Key.StartsWith("legacy/", StringComparison.Ordinal))
            .ToImmutableDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        CepackLifeCatalog? lifeCatalog = null;
        if (files.TryGetValue("life/catalog.json", out byte[]? lifeBytes) && lifeBytes.Length > 2)
        {
            lifeCatalog = JsonSerializer.Deserialize<CepackLifeCatalog>(lifeBytes, SeedJsonOptions);
        }

        var catalog = new CepackDriverCatalog(
            charId,
            baselines,
            halfLives,
            floors,
            routines,
            [.. storylets],
            arcPhases.IsDefault ? ImmutableArray<ArcPhaseDefinition>.Empty : arcPhases,
            lifeCatalog);

        var compiled = new CompiledCepack(
            charId,
            name,
            format,
            tier0a,
            tier0b,
            [.. lore],
            regexScripts.IsDefault ? ImmutableArray<RegexScriptEntry>.Empty : regexScripts,
            catalog,
            assets,
            legacy,
            ImmutableArray<string>.Empty,
            initialSeeds);

        if (register)
        {
            Register(compiled);
        }
        return compiled;
    }

    private static string SerializeDynamicsToml(CepackDriverCatalog cat)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[baselines]");
        foreach (var (k, v) in cat.DefaultBaselines.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{k} = {v}");
        }
        sb.AppendLine("[half_lives_seconds]");
        foreach (var (k, v) in cat.HalfLivesSeconds.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{k} = {v}");
        }
        sb.AppendLine("[floors]");
        foreach (var (k, v) in cat.Floors.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{k} = {v}");
        }
        return sb.ToString();
    }

    private static (ImmutableDictionary<string, float> Baselines, ImmutableDictionary<string, float> HalfLives, ImmutableDictionary<string, float> Floors) ParseDynamicsToml(string toml)
    {
        var baseMap = StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines).ToBuilder();
        var halfMap = StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds).ToBuilder();
        var floorMap = StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors).ToBuilder();

        string section = string.Empty;
        foreach (string rawLine in toml.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            if (!float.TryParse(line[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
            {
                continue;
            }
            switch (section)
            {
                case "baselines": baseMap[key] = val; break;
                case "half_lives_seconds": halfMap[key] = val; break;
                case "floors": floorMap[key] = val; break;
            }
        }

        return (baseMap.ToImmutable(), halfMap.ToImmutable(), floorMap.ToImmutable());
    }

    private static string SerializeRoutineAffordancesToml(ImmutableArray<RoutineAffordanceSpec> items)
    {
        if (items.IsDefaultOrEmpty) return string.Empty;
        var sb = new StringBuilder();
        foreach (RoutineAffordanceSpec r in items)
        {
            sb.AppendLine("[[routine]]");
            sb.AppendLine($"slice_id = \"{EscapeToml(r.SliceId)}\"");
            sb.AppendLine($"day_kind = \"{EscapeToml(r.DayKind)}\"");
            sb.AppendLine($"time_bucket = \"{EscapeToml(r.TimeBucket)}\"");
            sb.AppendLine($"residue_text = \"{EscapeToml(r.ResidueText)}\"");
        }
        return sb.ToString();
    }

    private static ImmutableArray<RoutineAffordanceSpec> ParseRoutineAffordancesToml(string toml)
    {
        var list = new List<RoutineAffordanceSpec>();
        string? sliceId = null, dayKind = null, bucket = null, residue = null;

        void Flush()
        {
            if (sliceId is not null && residue is not null)
            {
                list.Add(new RoutineAffordanceSpec(sliceId, dayKind ?? "any", bucket ?? "afternoon", residue));
            }
            sliceId = dayKind = bucket = residue = null;
        }

        foreach (string rawLine in toml.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            if (line == "[[routine]]")
            {
                Flush();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line[..eq].Trim();
            string v = line[(eq + 1)..].Trim().Trim('"');
            switch (k)
            {
                case "slice_id": sliceId = v; break;
                case "day_kind": dayKind = v; break;
                case "time_bucket": bucket = v; break;
                case "residue_text": residue = v; break;
            }
        }
        Flush();
        return [.. list];
    }

    private static string EscapeToml(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
