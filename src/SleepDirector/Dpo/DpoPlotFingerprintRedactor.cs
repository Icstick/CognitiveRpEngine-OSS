using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.Epistemics;
using CognitiveRp.Kernel.Abstractions.Memory;
using CognitiveRp.Kernel.Abstractions.Spatial;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Storage;
using CognitiveRp.Kernel.Training;
using Microsoft.Data.Sqlite;

namespace CognitiveRp.SleepDirector.Dpo;

public enum DpoRedactionStatus : byte
{
    ExportedClean,
    ExportedAfterNicknameRedaction,
    RejectedPlotFingerprint,
    RejectedTaintedTurn,
    RejectedDecryptionFailed,
    RejectedLengthRatioOutOfBounds
}

public sealed record PlotFingerprintProfile(
    ImmutableHashSet<string> DynamicNicknames,
    ImmutableHashSet<string> Injuries,
    ImmutableHashSet<string> PhysicalFingerprints)
{
    public static readonly PlotFingerprintProfile Empty = new(
        ImmutableHashSet<string>.Empty,
        ImmutableHashSet<string>.Empty,
        ImmutableHashSet<string>.Empty);
}

public sealed record DpoRedactionOptions(
    string? KeyFilePath = null,
    string? OutputDirectory = null,
    string? OutputFileName = null,
    bool RedactDynamicNicknames = true,
    string NicknameReplacement = "对方",
    PlotFingerprintProfile? ExtraProfile = null);

public sealed record DpoPairRedactionOutcome(
    DpoPreferencePairRow UpdatedRow,
    DpoRedactionStatus Status,
    ImmutableArray<string> MatchedFingerprints,
    string? RedactedChosenText,
    string? RedactedRejectedText,
    string? RejectionReason);

public sealed record DpoBatchRedactionResult(
    int TotalEvaluated,
    int ExportedCount,
    int RejectedCount,
    string? OutputJsonlPath,
    PlotFingerprintProfile DiscoveredProfile,
    IReadOnlyList<DpoPairRedactionOutcome> Outcomes);

public sealed record CleanDpoJsonlRecord(
    [property: JsonPropertyName("pair_id")] long PairId,
    [property: JsonPropertyName("character_id")] string CharacterId,
    [property: JsonPropertyName("full_stage_hash")] string FullStageHash,
    [property: JsonPropertyName("rejected_draft_hash")] string RejectedDraftHash,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("chosen")] string Chosen,
    [property: JsonPropertyName("rejected")] string Rejected,
    [property: JsonPropertyName("rejection_source")] string RejectionSource,
    [property: JsonPropertyName("linter_voice_gain")] float LinterVoiceGain,
    [property: JsonPropertyName("length_ratio")] float LengthRatio,
    [property: JsonPropertyName("m3_plot_fingerprint_cleared")] bool M3PlotFingerprintCleared,
    [property: JsonPropertyName("exported_to_jsonl")] bool ExportedToJsonl);

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(DpoDecryptedPayload))]
[JsonSerializable(typeof(CleanDpoJsonlRecord))]
internal sealed partial class SleepDpoJsonContext : JsonSerializerContext;

/// <summary>
/// Stage-3 DPO Plot-Fingerprint Redactor:
/// 1. Discovers dynamic nicknames, injuries (bandages/stitches/casts/tags), and plot-specific physical fingerprints.
/// 2. Decrypts staged M0 pairs via AesGcm (dpo_staging.key).
/// 3. Redacts or rejects plot-fingerprinted and tainted-turn pairs.
/// 4. Marks M3PlotFingerprintCleared = true &amp; ExportedToJsonl = true ONLY when clean, and exports JSONL to training/datasets/.
/// </summary>
public sealed class DpoPlotFingerprintRedactor
{
    private static ReadOnlySpan<byte> Magic => "DPO1"u8;

    private static readonly string[] BuiltInInjuryLexicon =
    [
        "绷带", "缝针", "拆线", "纱布", "石膏", "夹板", "创可贴", "淤青",
        "擦伤", "伤口", "血迹", "流血", "输液", "吊水", "病历", "退烧药",
        "止痛药", "疤痕", "伤疤", "骨折", "拐杖", "包扎", "拆绷带", "缝合线",
        "bandage", "stitches", "gauze", "splint", "wound", "bruise"
    ];

    private static readonly Regex NicknameDeclarationRegex = new(
        @"(?:外号|昵称|小名)(?:叫|是|为|[:：])?\s*[「“""']?([\u4e00-\u9fa5A-Za-z0-9_]{2,8})[」”""']?|叫(?:她|他|你)[「“]([\u4e00-\u9fa5A-Za-z0-9_]{2,8})[」”]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PlotCodeOrRoomRegex = new(
        @"(?:\d{2,4}号?病房|\d{2,4}室|[A-Z]-\d{2,5}|\d{1,2}月\d{1,2}日)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public PlotFingerprintProfile DiscoverFingerprints(
        ICowRecordStore? cowStore,
        ITimelineReadStore? timelineStore,
        uint headNodeId,
        PlotFingerprintProfile? extraProfile = null,
        IEnumerable<string>? additionalTexts = null)
    {
        var nicknames = new HashSet<string>(StringComparer.Ordinal);
        var injuries = new HashSet<string>(BuiltInInjuryLexicon, StringComparer.OrdinalIgnoreCase);
        var physical = new HashSet<string>(StringComparer.Ordinal);

        if (extraProfile is not null)
        {
            foreach (string n in extraProfile.DynamicNicknames) if (!string.IsNullOrWhiteSpace(n)) nicknames.Add(n.Trim());
            foreach (string i in extraProfile.Injuries) if (!string.IsNullOrWhiteSpace(i)) injuries.Add(i.Trim());
            foreach (string p in extraProfile.PhysicalFingerprints) if (!string.IsNullOrWhiteSpace(p)) physical.Add(p.Trim());
        }

        if (cowStore is not null && headNodeId > 0)
        {
            foreach (SceneSpatialFrameRow frame in cowStore.GetVisible<SceneSpatialFrameRow>(headNodeId))
            {
                if (!frame.CastBodies.IsDefaultOrEmpty)
                {
                    foreach (ActorEmbodimentState body in frame.CastBodies)
                    {
                        if (!string.IsNullOrWhiteSpace(body.PhysicalConditionTag))
                        {
                            injuries.Add(body.PhysicalConditionTag.Trim());
                        }
                    }
                }

                if (!frame.FocalProps.IsDefaultOrEmpty)
                {
                    foreach (FocalPropState prop in frame.FocalProps)
                    {
                        if (!string.IsNullOrWhiteSpace(prop.Label) && prop.Label.Trim().Length >= 2)
                        {
                            physical.Add(prop.Label.Trim());
                        }
                        if (!string.IsNullOrWhiteSpace(prop.PhysicalState) && prop.PhysicalState.Trim().Length >= 2)
                        {
                            physical.Add(prop.PhysicalState.Trim());
                        }
                        if (!string.IsNullOrWhiteSpace(prop.DecayedPhysicalState) && prop.DecayedPhysicalState.Trim().Length >= 2)
                        {
                            physical.Add(prop.DecayedPhysicalState.Trim());
                        }
                    }
                }
            }

            foreach (LifecycleFactRow fact in cowStore.GetVisible<LifecycleFactRow>(headNodeId))
            {
                ScanTextForNicknamesAndCodes(fact.FactText, nicknames, physical);
            }

            foreach (SensoryEskRow esk in cowStore.GetVisible<SensoryEskRow>(headNodeId))
            {
                ScanTextForNicknamesAndCodes(esk.MicroSceneEvidence, nicknames, physical);
                if (!string.IsNullOrWhiteSpace(esk.VerbatimQuote))
                {
                    ScanTextForNicknamesAndCodes(esk.VerbatimQuote, nicknames, physical);
                }
            }
        }

        if (additionalTexts is not null)
        {
            foreach (string text in additionalTexts)
            {
                ScanTextForNicknamesAndCodes(text, nicknames, physical);
            }
        }

        return new PlotFingerprintProfile(
            nicknames.ToImmutableHashSet(StringComparer.Ordinal),
            injuries.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
            physical.ToImmutableHashSet(StringComparer.Ordinal));
    }

    public async Task<DpoBatchRedactionResult> ProcessAndExportAsync(
        IReadOnlyList<DpoPreferencePairRow> stagedRows,
        DpoRedactionOptions? options = null,
        ICowRecordStore? cowStore = null,
        ITimelineReadStore? timelineStore = null,
        uint headNodeId = 0,
        SqliteSingleWriterActor? db = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stagedRows);
        options ??= new DpoRedactionOptions();

        string keyPath = options.KeyFilePath ?? GetDefaultKeyPath();
        byte[]? key = File.Exists(keyPath) ? File.ReadAllBytes(keyPath) : null;

        // First pass: decrypt payloads so discovery can also inspect staged texts for nickname/code declarations
        var decryptedByPairId = new Dictionary<long, DpoDecryptedPayload>();
        var allPayloadTexts = new List<string>();
        foreach (DpoPreferencePairRow row in stagedRows)
        {
            if (TryDecryptPayload(row.RawEncryptedPayloadRef, key, out DpoDecryptedPayload? payload) && payload is not null)
            {
                decryptedByPairId[row.PairId] = payload;
                allPayloadTexts.Add(payload.ChosenText);
                allPayloadTexts.Add(payload.RejectedText);
                if (!string.IsNullOrWhiteSpace(payload.StageContextPromptSummary))
                {
                    allPayloadTexts.Add(payload.StageContextPromptSummary);
                }
            }
        }

        PlotFingerprintProfile profile = DiscoverFingerprints(
            cowStore, timelineStore, headNodeId, options.ExtraProfile, allPayloadTexts);

        var outcomes = new List<DpoPairRedactionOutcome>(stagedRows.Count);
        var exportRecords = new List<CleanDpoJsonlRecord>();
        var clearedAndExportedIds = new List<long>();

        foreach (DpoPreferencePairRow row in stagedRows)
        {
            ct.ThrowIfCancellationRequested();

            // Block any turn flagged as TaintedTurn by Stage-1 Linter
            if (timelineStore?.GetNode(row.CommittedNodeId)?.TaintedTurn == true)
            {
                DpoPreferencePairRow blocked = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                outcomes.Add(new DpoPairRedactionOutcome(
                    blocked,
                    DpoRedactionStatus.RejectedTaintedTurn,
                    ImmutableArray<string>.Empty,
                    null,
                    null,
                    "Committed node flagged TaintedTurn = true; blocked from positive DPO export."));
                continue;
            }

            if (!decryptedByPairId.TryGetValue(row.PairId, out DpoDecryptedPayload? payload))
            {
                DpoPreferencePairRow failed = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                outcomes.Add(new DpoPairRedactionOutcome(
                    failed,
                    DpoRedactionStatus.RejectedDecryptionFailed,
                    ImmutableArray<string>.Empty,
                    null,
                    null,
                    "Failed to decrypt AesGcm DPO payload (missing/invalid key or corrupted ciphertext)."));
                continue;
            }

            string prompt = payload.StageContextPromptSummary ?? $"character:{payload.CharacterId}";
            string chosen = payload.ChosenText;
            string rejected = payload.RejectedText;

            // Check injuries and plot-specific physical fingerprints (always hard-blocked)
            var matchedHard = FindMatches(chosen, rejected, prompt, profile.Injuries, StringComparison.OrdinalIgnoreCase);
            matchedHard.AddRange(FindMatches(chosen, rejected, prompt, profile.PhysicalFingerprints, StringComparison.Ordinal));
            matchedHard = matchedHard.Distinct(StringComparer.Ordinal).ToList();

            if (matchedHard.Count > 0)
            {
                DpoPreferencePairRow blocked = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                outcomes.Add(new DpoPairRedactionOutcome(
                    blocked,
                    DpoRedactionStatus.RejectedPlotFingerprint,
                    [.. matchedHard],
                    null,
                    null,
                    $"Blocked plot/injury fingerprint(s): {string.Join(", ", matchedHard)}"));
                continue;
            }

            // Check dynamic nicknames
            var matchedNicknames = FindMatches(chosen, rejected, prompt, profile.DynamicNicknames, StringComparison.Ordinal);
            bool redactedNickname = false;
            if (matchedNicknames.Count > 0)
            {
                if (!options.RedactDynamicNicknames)
                {
                    DpoPreferencePairRow blocked = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                    outcomes.Add(new DpoPairRedactionOutcome(
                        blocked,
                        DpoRedactionStatus.RejectedPlotFingerprint,
                        [.. matchedNicknames],
                        null,
                        null,
                        $"Blocked dynamic nickname(s): {string.Join(", ", matchedNicknames)}"));
                    continue;
                }

                string rep = string.IsNullOrWhiteSpace(options.NicknameReplacement) ? "对方" : options.NicknameReplacement;
                foreach (string nick in matchedNicknames.OrderByDescending(s => s.Length))
                {
                    chosen = chosen.Replace(nick, rep, StringComparison.Ordinal);
                    rejected = rejected.Replace(nick, rep, StringComparison.Ordinal);
                    prompt = prompt.Replace(nick, rep, StringComparison.Ordinal);
                }
                redactedNickname = true;

                // Post-redaction leak check & length ratio re-verification
                var residual = FindMatches(chosen, rejected, prompt, profile.DynamicNicknames, StringComparison.Ordinal);
                if (residual.Count > 0 || string.IsNullOrWhiteSpace(chosen) || string.IsNullOrWhiteSpace(rejected))
                {
                    DpoPreferencePairRow blocked = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                    outcomes.Add(new DpoPairRedactionOutcome(
                        blocked,
                        DpoRedactionStatus.RejectedPlotFingerprint,
                        [.. residual],
                        null,
                        null,
                        "Residual dynamic nickname detected after redaction."));
                    continue;
                }

                float postRatio = chosen.Length / (float)rejected.Length;
                if (postRatio < DpoStagingCollector.MinLengthRatio || postRatio > DpoStagingCollector.MaxLengthRatio)
                {
                    DpoPreferencePairRow blocked = row with { M3PlotFingerprintCleared = false, ExportedToJsonl = false };
                    outcomes.Add(new DpoPairRedactionOutcome(
                        blocked,
                        DpoRedactionStatus.RejectedLengthRatioOutOfBounds,
                        [.. matchedNicknames],
                        null,
                        null,
                        $"Post-redaction LengthRatio {postRatio:F3} outside [{DpoStagingCollector.MinLengthRatio}, {DpoStagingCollector.MaxLengthRatio}]."));
                    continue;
                }
            }

            // Clean! Mark M3PlotFingerprintCleared = true & ExportedToJsonl = true
            float finalLengthRatio = rejected.Length > 0 ? chosen.Length / (float)rejected.Length : row.LengthRatio;
            string fullStageHash = !string.IsNullOrWhiteSpace(row.FullStageHash)
                ? row.FullStageHash
                : payload.FullStageHash;

            DpoPreferencePairRow cleanRow = row with
            {
                LengthRatio = finalLengthRatio,
                M3PlotFingerprintCleared = true,
                ExportedToJsonl = true
            };

            exportRecords.Add(new CleanDpoJsonlRecord(
                PairId: cleanRow.PairId,
                CharacterId: cleanRow.CharacterId,
                FullStageHash: fullStageHash,
                RejectedDraftHash: cleanRow.RejectedDraftHash,
                Prompt: prompt,
                Chosen: chosen,
                Rejected: rejected,
                RejectionSource: cleanRow.RejectionSource.ToString(),
                LinterVoiceGain: cleanRow.LinterVoiceGain,
                LengthRatio: finalLengthRatio,
                M3PlotFingerprintCleared: true,
                ExportedToJsonl: true));
            clearedAndExportedIds.Add(cleanRow.PairId);

            outcomes.Add(new DpoPairRedactionOutcome(
                cleanRow,
                redactedNickname ? DpoRedactionStatus.ExportedAfterNicknameRedaction : DpoRedactionStatus.ExportedClean,
                [.. matchedNicknames],
                chosen,
                rejected,
                null));
        }

        string? outputPath = null;
        if (exportRecords.Count > 0)
        {
            string outDir = Path.GetFullPath(options.OutputDirectory ?? GetDefaultDatasetsDirectory());
            Directory.CreateDirectory(outDir);
            string fileName = string.IsNullOrWhiteSpace(options.OutputFileName)
                ? $"dpo_clean_{exportRecords[0].CharacterId}.jsonl"
                : options.OutputFileName;
            outputPath = Path.Combine(outDir, fileName);

            var sb = new StringBuilder();
            foreach (CleanDpoJsonlRecord rec in exportRecords)
            {
                sb.AppendLine(JsonSerializer.Serialize(rec, SleepDpoJsonContext.Default.CleanDpoJsonlRecord));
            }
            await File.WriteAllTextAsync(
                outputPath,
                sb.ToString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                ct).ConfigureAwait(false);
        }

        if (db is not null && clearedAndExportedIds.Count > 0)
        {
            await db.ExecuteWriteAsync((conn, tx) =>
            {
                foreach (long pid in clearedAndExportedIds)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE dpo_pairs SET m3_plot_fingerprint_cleared = 1, exported_to_jsonl = 1 WHERE pair_id = @pid;";
                    cmd.Parameters.AddWithValue("@pid", pid);
                    cmd.ExecuteNonQuery();
                }
            }, ct).ConfigureAwait(false);
        }

        return new DpoBatchRedactionResult(
            TotalEvaluated: stagedRows.Count,
            ExportedCount: exportRecords.Count,
            RejectedCount: stagedRows.Count - exportRecords.Count,
            OutputJsonlPath: outputPath,
            DiscoveredProfile: profile,
            Outcomes: outcomes);
    }

    public static IReadOnlyList<DpoPreferencePairRow> LoadPendingFromDb(SqliteSingleWriterActor db, string? characterId = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        using SqliteConnection conn = db.OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = characterId is null
            ? """
              SELECT pair_id, character_id, parent_node_id, committed_node_id, full_stage_hash,
                     rejected_draft_hash, rejection_source, linter_voice_gain, length_ratio,
                     raw_encrypted_payload_ref, m3_plot_fingerprint_cleared, exported_to_jsonl
              FROM dpo_pairs
              WHERE exported_to_jsonl = 0
              ORDER BY pair_id ASC;
              """
            : """
              SELECT pair_id, character_id, parent_node_id, committed_node_id, full_stage_hash,
                     rejected_draft_hash, rejection_source, linter_voice_gain, length_ratio,
                     raw_encrypted_payload_ref, m3_plot_fingerprint_cleared, exported_to_jsonl
              FROM dpo_pairs
              WHERE exported_to_jsonl = 0 AND character_id = @cid
              ORDER BY pair_id ASC;
              """;
        if (characterId is not null)
        {
            cmd.Parameters.AddWithValue("@cid", characterId);
        }

        var list = new List<DpoPreferencePairRow>();
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new DpoPreferencePairRow(
                PairId: r.GetInt64(0),
                CharacterId: r.GetString(1),
                ParentNodeId: (uint)r.GetInt64(2),
                CommittedNodeId: (uint)r.GetInt64(3),
                FullStageHash: r.GetString(4),
                RejectedDraftHash: r.GetString(5),
                RejectionSource: (DpoRejectionSource)r.GetInt32(6),
                LinterVoiceGain: r.GetFloat(7),
                LengthRatio: r.GetFloat(8),
                RawEncryptedPayloadRef: r.GetString(9),
                M3PlotFingerprintCleared: r.GetInt32(10) != 0,
                ExportedToJsonl: r.GetInt32(11) != 0));
        }
        return list;
    }

    public static bool TryDecryptPayload(string encryptedBase64Ref, byte[]? key, out DpoDecryptedPayload? payload)
    {
        payload = null;
        if (key is null || key.Length != 32 || string.IsNullOrWhiteSpace(encryptedBase64Ref))
        {
            return false;
        }

        try
        {
            byte[] blob = Convert.FromBase64String(encryptedBase64Ref);
            if (blob.Length < 4 + 12 + 16 || !blob.AsSpan(0, 4).SequenceEqual(Magic))
            {
                return false;
            }

            ReadOnlySpan<byte> nonce = blob.AsSpan(4, 12);
            ReadOnlySpan<byte> tag = blob.AsSpan(16, 16);
            ReadOnlySpan<byte> cipher = blob.AsSpan(32);
            byte[] plain = new byte[cipher.Length];

            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);

            payload = JsonSerializer.Deserialize(plain, SleepDpoJsonContext.Default.DpoDecryptedPayload);
            return payload is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void ScanTextForNicknamesAndCodes(
        string text,
        HashSet<string> nicknames,
        HashSet<string> physical)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        foreach (Match m in NicknameDeclarationRegex.Matches(text))
        {
            string val = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            val = val.Trim();
            if (val.Length >= 2)
            {
                nicknames.Add(val);
            }
        }

        foreach (Match m in PlotCodeOrRoomRegex.Matches(text))
        {
            string val = m.Value.Trim();
            if (val.Length >= 2)
            {
                physical.Add(val);
            }
        }
    }

    private static List<string> FindMatches(
        string chosen,
        string rejected,
        string prompt,
        IEnumerable<string> tokens,
        StringComparison comparison)
    {
        var hits = new List<string>();
        foreach (string token in tokens)
        {
            if (string.IsNullOrWhiteSpace(token)) continue;
            if (chosen.Contains(token, comparison) ||
                rejected.Contains(token, comparison) ||
                prompt.Contains(token, comparison))
            {
                hits.Add(token);
            }
        }
        return hits;
    }

    private static string GetDefaultKeyPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            localAppData = Path.GetTempPath();
        }
        return Path.Combine(localAppData, "CognitiveRpEngine", "dpo_staging.key");
    }

    private static string GetDefaultDatasetsDirectory()
    {
        return Path.Combine(Directory.GetCurrentDirectory(), "training", "datasets");
    }
}
