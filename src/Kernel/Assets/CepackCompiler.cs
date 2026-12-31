using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Evolution;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Memory;
using CognitiveRp.Kernel.Primitives;

namespace CognitiveRp.Kernel.Assets;

public sealed record LorebookEntry(
    string EntryId,
    ImmutableArray<string> Keys,
    string Content,
    bool Constant,
    bool UseRegex,
    int InsertionOrder,
    string Scope = "both");

public sealed record RegexScriptEntry(
    string ScriptId,
    string Pattern,
    string Replacement,
    ImmutableArray<string> Placements,
    bool Enabled,
    string? Warning);

public sealed record CepackInitialSeeds(
    ImmutableArray<DyadicBeliefFrameRow> Beliefs,
    ImmutableArray<OffScreenClockRow> Clocks,
    ImmutableArray<ProspectiveLedgerRow> Ledgers,
    ImmutableArray<SharedTotemRow> Totems)
{
    public static readonly CepackInitialSeeds Empty = new(
        ImmutableArray<DyadicBeliefFrameRow>.Empty,
        ImmutableArray<OffScreenClockRow>.Empty,
        ImmutableArray<ProspectiveLedgerRow>.Empty,
        ImmutableArray<SharedTotemRow>.Empty);

    public bool IsEmpty =>
        Beliefs.IsDefaultOrEmpty &&
        Clocks.IsDefaultOrEmpty &&
        Ledgers.IsDefaultOrEmpty &&
        Totems.IsDefaultOrEmpty;
}

public sealed record CompiledCepack(
    string CharacterId,
    string Name,
    string FormatVersion,
    string Tier0aWorldBytes,
    string Tier0bActorBytes,
    ImmutableArray<LorebookEntry> Tier2LoreEntries,
    ImmutableArray<RegexScriptEntry> RegexScripts,
    CepackDriverCatalog DriverCatalog,
    ImmutableDictionary<string, byte[]> Assets,
    ImmutableDictionary<string, byte[]> LegacyPreservedFiles,
    ImmutableArray<string> Warnings,
    CepackInitialSeeds? InitialSeeds = null);

public static partial class CepackCompiler
{
    public const string FormatVersion = "cognitive_card_v1";
    public const long MaxEntryBytes = 64L * 1024 * 1024;
    public const long MaxTotalUncompressedBytes = 256L * 1024 * 1024;

    private static readonly string[] DynamicMacroNames =
    [
        "time", "idleDuration", "random", "roll", "lastMessage", "date", "weekday"
    ];

    [GeneratedRegex(@"\{\{\s*(?<name>[a-zA-Z0-9_]+)(?::[^}]*)?\}\}", RegexOptions.Compiled)]
    private static partial Regex MacroRegex();

    public static CompiledCepack CompileFromCardJson(
        string cardJson,
        IReadOnlyDictionary<string, byte[]>? assets = null,
        IReadOnlyDictionary<string, byte[]>? legacyFiles = null)
    {
        cardJson = (cardJson ?? string.Empty).TrimStart('\uFEFF');
        JsonNode root = JsonNode.Parse(cardJson)
                        ?? throw new InvalidDataException("Character card JSON is empty or invalid.");

        JsonObject data = root["data"]?.AsObject() ?? root.AsObject();
        string name = data["name"]?.GetValue<string>() ?? "Unknown";
        string charId = data["extensions"]?["character_id"]?.GetValue<string>()
                        ?? data["name"]?.GetValue<string>()?.ToLowerInvariant().Replace(' ', '_')
                        ?? $"char_{Blake3Hasher.HashHex16(cardJson)}";

        var warnings = new List<string>();

        string rawWorld = JoinNonEmpty(
            data["system_prompt"]?.GetValue<string>(),
            data["scenario"]?.GetValue<string>());
        string rawActor = JoinNonEmpty(
            data["description"]?.GetValue<string>(),
            data["personality"]?.GetValue<string>(),
            data["mes_example"]?.GetValue<string>());

        // Strip dynamic macros from Tier-0 so KV Prefix stays frozen
        string tier0a = StripDynamicMacros(rawWorld, warnings, "Tier0a");
        string tier0b = StripDynamicMacros(rawActor, warnings, "Tier0b");

        // Reroute Lorebook entries: constant -> Tier0a; non-constant -> Tier-2 P4
        var loreEntries = new List<LorebookEntry>();
        var constantPromoted = new List<string>();

        JsonNode? bookNode = data["character_book"]?["entries"];
        if (bookNode is JsonArray entriesArr)
        {
            int idx = 0;
            foreach (JsonNode? item in entriesArr)
            {
                if (item is not JsonObject entryObj) continue;
                bool enabled = entryObj["enabled"]?.GetValue<bool>() ?? true;
                if (!enabled) continue;

                bool isConstant = (entryObj["constant"] ?? entryObj["alwaysActive"])?.GetValue<bool>() ?? false;
                bool useRegex = (entryObj["use_regex"] ?? entryObj["useRegex"])?.GetValue<bool>() ?? false;
                int order = (entryObj["insertion_order"] ?? entryObj["insertorder"])?.GetValue<int>() ?? idx;
                string content = entryObj["content"]?.GetValue<string>() ?? string.Empty;
                string entryId = entryObj["id"]?.ToString() ?? $"lore_{idx}";

                var keys = ExtractLorebookKeys(entryObj);

                if (isConstant)
                {
                    string clean = StripDynamicMacros(content, warnings, $"ConstantLore:{entryId}");
                    if (!string.IsNullOrWhiteSpace(clean))
                    {
                        constantPromoted.Add(clean);
                    }
                }
                else
                {
                    loreEntries.Add(new LorebookEntry(entryId, [.. keys], content, Constant: false, useRegex, order));
                }

                idx++;
            }
        }

        if (constantPromoted.Count > 0)
        {
            tier0a = JoinNonEmpty(tier0a, string.Join("\n", constantPromoted));
        }

        // Regex scripts: disable request / promptOnly by default with warning
        var regexList = new List<RegexScriptEntry>();
        JsonNode? regexArr = data["extensions"]?["regex_scripts"] ?? root["regex_scripts"];
        if (regexArr is JsonArray rArr)
        {
            int rIdx = 0;
            foreach (JsonNode? item in rArr)
            {
                if (item is not JsonObject rObj) continue;
                string id = rObj["id"]?.GetValue<string>() ?? $"rx_{rIdx++}";
                string pat = rObj["findRegex"]?.GetValue<string>() ?? string.Empty;
                string rep = rObj["replaceString"]?.GetValue<string>() ?? string.Empty;
                bool disabledFlag = rObj["disabled"]?.GetValue<bool>() ?? false;
                bool promptOnly = rObj["promptOnly"]?.GetValue<bool>() ?? false;

                var placements = new List<string>();
                if (rObj["placement"] is JsonArray pArr)
                {
                    foreach (JsonNode? p in pArr)
                    {
                        string? ps = p?.ToString();
                        if (!string.IsNullOrWhiteSpace(ps)) placements.Add(ps);
                    }
                }

                bool targetsRequestOrPrompt = promptOnly ||
                    placements.Any(p => p.Contains("request", StringComparison.OrdinalIgnoreCase) ||
                                        p.Contains("promptOnly", StringComparison.OrdinalIgnoreCase));

                bool finalEnabled = !disabledFlag && !targetsRequestOrPrompt;
                string? warn = null;
                if (targetsRequestOrPrompt)
                {
                    warn = $"Regex script '{id}' targets request/promptOnly and was disabled by default to protect Tier-0/1 KV prefix.";
                    warnings.Add(warn);
                }

                regexList.Add(new RegexScriptEntry(id, pat, rep, [.. placements], finalEnabled, warn));
            }
        }

        var legacyMap = legacyFiles is not null
            ? legacyFiles.ToImmutableDictionary(StringComparer.Ordinal)
            : ImmutableDictionary<string, byte[]>.Empty;

        if (!legacyMap.ContainsKey("legacy/card.json"))
        {
            legacyMap = legacyMap.SetItem("legacy/card.json", Encoding.UTF8.GetBytes(cardJson));
        }

        var assetMap = assets is not null
            ? assets.ToImmutableDictionary(StringComparer.Ordinal)
            : ImmutableDictionary<string, byte[]>.Empty;

        var catalog = new CepackDriverCatalog(
            CharacterId: charId,
            DefaultBaselines: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultBaselines),
            HalfLivesSeconds: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultHalfLivesSeconds),
            Floors: StateModulationMath.ToFloatDictionary(StateModulationMath.DefaultFloors),
            RoutineAffordances: ImmutableArray<RoutineAffordanceSpec>.Empty,
            Storylets: ImmutableArray<StoryletSpec>.Empty,
            ArcPhases: ImmutableArray<ArcPhaseDefinition>.Empty);

        return new CompiledCepack(
            CharacterId: charId,
            Name: name,
            FormatVersion: FormatVersion,
            Tier0aWorldBytes: tier0a,
            Tier0bActorBytes: tier0b,
            Tier2LoreEntries: [.. loreEntries],
            RegexScripts: [.. regexList],
            DriverCatalog: catalog,
            Assets: assetMap,
            LegacyPreservedFiles: legacyMap,
            Warnings: [.. warnings]);
    }

    public static CompiledCepack CompileFromPngBytes(byte[] pngBytes)
    {
        if (pngBytes.Length < 8 ||
            pngBytes[0] != 0x89 || pngBytes[1] != 0x50 || pngBytes[2] != 0x4E || pngBytes[3] != 0x47)
        {
            throw new InvalidDataException("Invalid PNG signature.");
        }

        string? ccv3Base64 = null;
        string? charaBase64 = null;

        int pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(pos, 4));
            if (len > MaxEntryBytes || pos + 12L + len > pngBytes.Length)
            {
                throw new InvalidDataException("PNG chunk length exceeds bounds.");
            }

            string chunkType = Encoding.ASCII.GetString(pngBytes, pos + 4, 4);
            ReadOnlySpan<byte> chunkData = pngBytes.AsSpan(pos + 8, (int)len);

            if (chunkType == "tEXt")
            {
                int nul = chunkData.IndexOf((byte)0);
                if (nul > 0)
                {
                    string key = Encoding.Latin1.GetString(chunkData[..nul]);
                    string val = Encoding.Latin1.GetString(chunkData[(nul + 1)..]);
                    AssignPngKeyword(key, val, ref ccv3Base64, ref charaBase64);
                }
            }
            else if (chunkType == "zTXt")
            {
                int nul = chunkData.IndexOf((byte)0);
                if (nul > 0 && nul + 2 <= chunkData.Length)
                {
                    string key = Encoding.Latin1.GetString(chunkData[..nul]);
                    byte compMethod = chunkData[nul + 1];
                    if (compMethod == 0)
                    {
                        string val = Encoding.UTF8.GetString(DecompressZlib(chunkData[(nul + 2)..]));
                        AssignPngKeyword(key, val, ref ccv3Base64, ref charaBase64);
                    }
                }
            }
            else if (chunkType == "iTXt")
            {
                int nul1 = chunkData.IndexOf((byte)0);
                if (nul1 > 0 && nul1 + 3 <= chunkData.Length)
                {
                    string key = Encoding.UTF8.GetString(chunkData[..nul1]);
                    byte compFlag = chunkData[nul1 + 1];
                    int cursor = nul1 + 3; // skip compFlag + compMethod
                    int nul2 = chunkData[cursor..].IndexOf((byte)0);
                    if (nul2 >= 0)
                    {
                        cursor += nul2 + 1;
                        int nul3 = chunkData[cursor..].IndexOf((byte)0);
                        if (nul3 >= 0)
                        {
                            cursor += nul3 + 1;
                            ReadOnlySpan<byte> textBytes = chunkData[cursor..];
                            string val = compFlag == 1
                                ? Encoding.UTF8.GetString(DecompressZlib(textBytes))
                                : Encoding.UTF8.GetString(textBytes);
                            AssignPngKeyword(key, val, ref ccv3Base64, ref charaBase64);
                        }
                    }
                }
            }
            else if (chunkType == "IEND")
            {
                break;
            }

            pos += 12 + (int)len;
        }

        string? chosenB64 = ccv3Base64 ?? charaBase64;
        if (string.IsNullOrWhiteSpace(chosenB64))
        {
            throw new InvalidDataException("PNG contains neither 'ccv3' nor 'chara' metadata chunk.");
        }

        string json = DecodeUtf8NoBom(Convert.FromBase64String(chosenB64.Trim()));
        var legacy = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["legacy/source_card.png"] = pngBytes
        };
        return CompileFromCardJson(json, null, legacy);
    }

    public static CompiledCepack CompileFromCharxBytes(byte[] charxBytes)
    {
        // Support both plain ZIP and SFX PNG+ZIP (locate embedded ZIP signature PK\x03\x04 or EOCD)
        int zipOffset = FindEmbeddedZipOffset(charxBytes);
        if (zipOffset < 0)
        {
            throw new InvalidDataException("CHARX payload does not contain a valid ZIP archive.");
        }

        using var ms = new MemoryStream(charxBytes, zipOffset, charxBytes.Length - zipOffset, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        string? cardJson = null;
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var legacy = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
            string normPath = NormalizeSafeZipPath(entry.FullName);

            if (entry.Length > MaxEntryBytes)
            {
                throw new InvalidDataException($"ZIP entry '{normPath}' exceeds 64MB limit ({entry.Length} bytes).");
            }

            byte[] data = ReadZipEntryBounded(entry, MaxEntryBytes, ref totalBytes, MaxTotalUncompressedBytes);
            if (string.Equals(normPath, "card.json", StringComparison.OrdinalIgnoreCase))
            {
                cardJson = DecodeUtf8NoBom(data);
                legacy["legacy/card.json"] = data;
            }
            else if (normPath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            {
                assets[normPath] = data;
            }
            else
            {
                // Handle both embeded:// and embedded:// references by preserving relative asset paths cleanly
                string normalizedAsset = normPath.StartsWith("embeded/", StringComparison.OrdinalIgnoreCase)
                    ? "assets/" + normPath["embeded/".Length..]
                    : normPath.StartsWith("embedded/", StringComparison.OrdinalIgnoreCase)
                        ? "assets/" + normPath["embedded/".Length..]
                        : normPath;

                if (normalizedAsset.StartsWith("assets/", StringComparison.Ordinal))
                {
                    assets[normalizedAsset] = data;
                }
                else
                {
                    legacy[$"legacy/{normPath}"] = data;
                }
            }
        }

        if (cardJson is null)
        {
            throw new InvalidDataException("CHARX archive is missing card.json.");
        }

        // Normalize embeded:// typo to embedded:// in card.json without losing original in legacy/card.json
        string normalizedJson = cardJson.Replace("embeded://", "embedded://", StringComparison.OrdinalIgnoreCase);
        return CompileFromCardJson(normalizedJson, assets, legacy);
    }

    public static CompiledCepack CompileFromRisuMBytes(byte[] risumBytes)
    {
        if (risumBytes.Length < 6)
        {
            throw new InvalidDataException("RisuM payload is too short.");
        }

        int pos = 0;
        byte magic = risumBytes[pos++];
        if (magic != 0x6F)
        {
            throw new InvalidDataException($"Invalid RisuM magic byte 0x{magic:X2}; expected 0x6F.");
        }

        byte version = risumBytes[pos++];
        uint mainLen = BinaryPrimitives.ReadUInt32LittleEndian(risumBytes.AsSpan(pos, 4));
        pos += 4;

        if (mainLen > MaxEntryBytes || pos + mainLen > risumBytes.Length)
        {
            throw new InvalidDataException("RisuM main payload length exceeds bounds.");
        }

        byte[] decodedMain = RPackDecode(risumBytes.AsSpan(pos, (int)mainLen));
        pos += (int)mainLen;

        string mainJson = DecodeUtf8NoBom(decodedMain);
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long totalBytes = decodedMain.Length;
        int assetIdx = 0;

        while (pos < risumBytes.Length)
        {
            byte mark = risumBytes[pos++];
            if (mark == 0x00)
            {
                break;
            }
            if (mark != 0x01 || pos + 4 > risumBytes.Length)
            {
                throw new InvalidDataException($"Unexpected RisuM chunk marker 0x{mark:X2}.");
            }

            uint assetLen = BinaryPrimitives.ReadUInt32LittleEndian(risumBytes.AsSpan(pos, 4));
            pos += 4;
            if (assetLen > MaxEntryBytes || pos + assetLen > risumBytes.Length)
            {
                throw new InvalidDataException("RisuM asset length exceeds bounds.");
            }
            totalBytes += assetLen;
            if (totalBytes > MaxTotalUncompressedBytes)
            {
                throw new InvalidDataException("RisuM total size exceeds 256MB limit.");
            }

            byte[] assetBytes = RPackDecode(risumBytes.AsSpan(pos, (int)assetLen));
            pos += (int)assetLen;
            assets[$"assets/risum_asset_{assetIdx++}.bin"] = assetBytes;
        }

        var legacy = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["legacy/risum_module.json"] = decodedMain,
            ["legacy/risum_version.txt"] = Encoding.UTF8.GetBytes($"version={version}")
        };

        // Normalize RisuM module JSON into CCv3-compatible structure if needed
        JsonNode? modNode = JsonNode.Parse(mainJson);
        if (modNode is JsonObject modObj && modObj["data"] is null && modObj["character_book"] is null)
        {
            JsonObject sourceMod = modObj["module"] as JsonObject ?? modObj;
            if (sourceMod["lorebook"] is not null || sourceMod["regex"] is not null || modObj["module"] is not null)
            {
                var wrapped = new JsonObject
                {
                    ["name"] = sourceMod["name"]?.DeepClone() ?? "RisuModule",
                    ["description"] = sourceMod["description"]?.DeepClone() ?? string.Empty,
                    ["character_book"] = new JsonObject
                    {
                        ["entries"] = sourceMod["lorebook"]?.DeepClone() ?? new JsonArray()
                    },
                    ["extensions"] = new JsonObject
                    {
                        ["regex_scripts"] = sourceMod["regex"]?.DeepClone() ?? new JsonArray()
                    }
                };
                mainJson = wrapped.ToJsonString();
            }
        }

        return CompileFromCardJson(mainJson, assets, legacy);
    }

    /// <summary>
    /// RPack byte-substitution encode/decode (bijective 256-byte involution/permutation).
    /// </summary>
    public static byte[] RPackEncode(ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = RPackEncodeLut[input[i]];
        }
        return output;
    }

    public static byte[] RPackDecode(ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = RPackDecodeLut[input[i]];
        }
        return output;
    }

    private static readonly byte[] RPackEncodeLut = BuildRPackEncodeLut();
    private static readonly byte[] RPackDecodeLut = BuildRPackDecodeLut(RPackEncodeLut);

    private static byte[] BuildRPackEncodeLut()
    {
        // Deterministic affine/XOR byte-substitution bijection over GF(256)
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = (byte)(((i * 167 + 43) & 0xFF) ^ 0x5A);
        }
        return lut;
    }

    private static byte[] BuildRPackDecodeLut(byte[] encodeLut)
    {
        var inv = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            inv[encodeLut[i]] = (byte)i;
        }
        return inv;
    }

    public static string StripDynamicMacros(string text, List<string> warnings, string location)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return MacroRegex().Replace(text, match =>
        {
            string macroName = match.Groups["name"].Value;
            if (DynamicMacroNames.Contains(macroName, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"Stripped dynamic macro '{match.Value}' from {location} to keep Tier-0 KV prefix frozen.");
                return string.Empty;
            }
            return match.Value;
        }).Trim();
    }

    internal static string NormalizeSafeZipPath(string rawPath)
    {
        string normalized = rawPath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(normalized))
        {
            throw new InvalidDataException($"Unsafe ZIP entry path '{rawPath}'.");
        }
        return normalized;
    }

    internal static byte[] ReadZipEntryBounded(
        ZipArchiveEntry entry,
        long maxEntryBytes,
        ref long runningTotalBytes,
        long maxTotalBytes)
    {
        using Stream stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[81920];
        long entryRead = 0;

        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryRead += read;
            runningTotalBytes += read;
            if (entryRead > maxEntryBytes)
            {
                throw new InvalidDataException($"ZIP entry '{entry.FullName}' exceeds {maxEntryBytes} byte limit.");
            }
            if (runningTotalBytes > maxTotalBytes)
            {
                throw new InvalidDataException($"ZIP archive exceeds {maxTotalBytes} byte total limit.");
            }
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static void AssignPngKeyword(string key, string val, ref string? ccv3, ref string? chara)
    {
        if (string.Equals(key, "ccv3", StringComparison.OrdinalIgnoreCase))
        {
            ccv3 = val;
        }
        else if (string.Equals(key, "chara", StringComparison.OrdinalIgnoreCase))
        {
            chara = val;
        }
    }

    private static byte[] DecompressZlib(ReadOnlySpan<byte> compressed)
    {
        using var ms = new MemoryStream(compressed.ToArray());
        using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        byte[] buf = new byte[16384];
        long total = 0;
        int n;
        while ((n = zlib.Read(buf, 0, buf.Length)) > 0)
        {
            total += n;
            if (total > MaxEntryBytes)
            {
                throw new InvalidDataException("Decompressed PNG metadata exceeds 64MB limit.");
            }
            outMs.Write(buf, 0, n);
        }
        return outMs.ToArray();
    }

    private static int FindEmbeddedZipOffset(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x03 && data[i + 3] == 0x04)
            {
                return i;
            }
        }
        return -1;
    }

    private static List<string> ExtractLorebookKeys(JsonObject entryObj)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string trimmed = raw.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                keys.Add(trimmed);
            }
        }

        void ParseNode(JsonNode? node)
        {
            if (node is JsonArray arr)
            {
                foreach (JsonNode? item in arr)
                {
                    string? s = item?.GetValue<string>();
                    AddKey(s);
                }
            }
            else if (node is JsonValue val && val.TryGetValue<string>(out string? commaStr))
            {
                foreach (string part in commaStr.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    AddKey(part);
                }
            }
        }

        ParseNode(entryObj["keys"]);
        ParseNode(entryObj["key"]);
        return keys;
    }

    private static string DecodeUtf8NoBom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }
        return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static string JoinNonEmpty(params string?[] parts) =>
        string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
}
