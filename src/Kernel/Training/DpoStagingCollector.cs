using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.Storage;
using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Primitives;
using CognitiveRp.Kernel.Storage;

namespace CognitiveRp.Kernel.Training;

public sealed record DpoCandidateInput(
    string CharacterId,
    uint ParentNodeId,
    uint CommittedNodeId,
    string ChosenStageHash,
    string RejectedStageHash,
    string ChosenText,
    string RejectedText,
    string? RejectedFinishReason,
    DpoRejectionSource RejectionSource,
    float ChosenVoiceScore,
    float RejectedVoiceScore,
    string? StageContextPromptSummary = null);

public sealed record DpoCaptureResult(
    bool Accepted,
    string? RejectionReason,
    DpoPreferencePairRow? Row);

public sealed record DpoDecryptedPayload(
    string CharacterId,
    uint ParentNodeId,
    uint CommittedNodeId,
    string FullStageHash,
    string ChosenText,
    string RejectedText,
    string? StageContextPromptSummary,
    DpoRejectionSource RejectionSource);

[JsonSerializable(typeof(DpoDecryptedPayload))]
internal sealed partial class DpoPayloadJsonContext : JsonSerializerContext;

/// <summary>
/// M0 Pure DPO Staging Collector:
/// Enforces FullStageHash equality, complete non-truncated rejected draft,
/// LinterVoiceGain &gt;= DeltaMin (or Stage1Linter / ExplicitUserVoiceTag), LengthRatio in [0.75, 1.35],
/// and encrypts staging payload exclusively via BCL AesGcm with 256-bit key.
/// </summary>
public sealed class DpoStagingCollector
{
    public const float DefaultDeltaMin = 0.15f;
    public const float MinLengthRatio = 0.75f;
    public const float MaxLengthRatio = 1.35f;

    private static ReadOnlySpan<byte> Magic => "DPO1"u8;

    private readonly string _keyFilePath;
    private readonly SqliteSingleWriterActor? _db;
    private readonly float _deltaMin;
    private readonly List<DpoPreferencePairRow> _inMemoryRows = [];
    private long _nextPairId = 1;

    public DpoStagingCollector(
        string? keyFilePath = null,
        SqliteSingleWriterActor? db = null,
        float deltaMin = DefaultDeltaMin)
    {
        _keyFilePath = keyFilePath ?? GetDefaultKeyPath();
        _db = db;
        _deltaMin = deltaMin;
    }

    public string KeyFilePath => _keyFilePath;

    public IReadOnlyList<DpoPreferencePairRow> GetCapturedRowsInMemory() => [.. _inMemoryRows];

    public async Task<DpoCaptureResult> TryCaptureAsync(DpoCandidateInput input, CancellationToken ct = default)
    {
        // 1. Identical FullStageHash
        if (string.IsNullOrWhiteSpace(input.ChosenStageHash) ||
            !string.Equals(input.ChosenStageHash, input.RejectedStageHash, StringComparison.Ordinal))
        {
            return new DpoCaptureResult(false, "FullStageHash mismatch between chosen and rejected drafts.", null);
        }

        // 2. Rejected must be complete and non-truncated
        if (string.IsNullOrWhiteSpace(input.ChosenText) ||
            string.IsNullOrWhiteSpace(input.RejectedText) ||
            IsTruncatedFinishReason(input.RejectedFinishReason))
        {
            return new DpoCaptureResult(false, $"Rejected draft is empty or truncated (finishReason={input.RejectedFinishReason}).", null);
        }

        // 3. LengthRatio strictly in [0.75, 1.35]
        float lengthRatio = input.ChosenText.Length / (float)input.RejectedText.Length;
        if (lengthRatio < MinLengthRatio || lengthRatio > MaxLengthRatio)
        {
            return new DpoCaptureResult(false, $"LengthRatio {lengthRatio:F3} outside [{MinLengthRatio}, {MaxLengthRatio}].", null);
        }

        // 4. Quality / source gate
        float voiceGain = input.ChosenVoiceScore - input.RejectedVoiceScore;
        bool sourceOverride = input.RejectionSource is DpoRejectionSource.Stage1Linter or DpoRejectionSource.ExplicitUserVoiceTag;
        if (!sourceOverride && voiceGain < _deltaMin)
        {
            return new DpoCaptureResult(false, $"LinterVoiceGain {voiceGain:F3} < DeltaMin {_deltaMin:F3}.", null);
        }

        // Encrypt raw payload via BCL AesGcm (256-bit key + 12B nonce + 16B tag)
        var payloadObj = new DpoDecryptedPayload(
            input.CharacterId,
            input.ParentNodeId,
            input.CommittedNodeId,
            input.ChosenStageHash,
            input.ChosenText,
            input.RejectedText,
            input.StageContextPromptSummary,
            input.RejectionSource);

        string payloadJson = JsonSerializer.Serialize(payloadObj, DpoPayloadJsonContext.Default.DpoDecryptedPayload);
        string encryptedRef = EncryptPayload(Encoding.UTF8.GetBytes(payloadJson));
        string rejectedHash = Blake3Hasher.HashHex(input.RejectedText);

        long pairId = Interlocked.Increment(ref _nextPairId) - 1;
        var row = new DpoPreferencePairRow(
            PairId: pairId,
            CharacterId: input.CharacterId,
            ParentNodeId: input.ParentNodeId,
            CommittedNodeId: input.CommittedNodeId,
            FullStageHash: input.ChosenStageHash,
            RejectedDraftHash: rejectedHash,
            RejectionSource: input.RejectionSource,
            LinterVoiceGain: voiceGain,
            LengthRatio: lengthRatio,
            RawEncryptedPayloadRef: encryptedRef,
            M3PlotFingerprintCleared: false,
            ExportedToJsonl: false);

        if (_db is not null)
        {
            long dbPairId = await _db.ExecuteWriteAsync((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO dpo_pairs(
                        character_id, parent_node_id, committed_node_id, full_stage_hash,
                        rejected_draft_hash, rejection_source, linter_voice_gain, length_ratio,
                        raw_encrypted_payload_ref, m3_plot_fingerprint_cleared, exported_to_jsonl)
                    VALUES (@cid, @pid, @cnid, @fsh, @rdh, @rsrc, @gain, @lr, @enc, 0, 0);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("@cid", row.CharacterId);
                cmd.Parameters.AddWithValue("@pid", row.ParentNodeId);
                cmd.Parameters.AddWithValue("@cnid", row.CommittedNodeId);
                cmd.Parameters.AddWithValue("@fsh", row.FullStageHash);
                cmd.Parameters.AddWithValue("@rdh", row.RejectedDraftHash);
                cmd.Parameters.AddWithValue("@rsrc", (int)row.RejectionSource);
                cmd.Parameters.AddWithValue("@gain", row.LinterVoiceGain);
                cmd.Parameters.AddWithValue("@lr", row.LengthRatio);
                cmd.Parameters.AddWithValue("@enc", row.RawEncryptedPayloadRef);
                return (long)(cmd.ExecuteScalar() ?? pairId);
            }, ct).ConfigureAwait(false);

            row = row with { PairId = dbPairId };
        }

        lock (_inMemoryRows)
        {
            _inMemoryRows.Add(row);
        }

        return new DpoCaptureResult(true, null, row);
    }

    public DpoDecryptedPayload DecryptPayload(string encryptedBase64Ref)
    {
        byte[] blob = Convert.FromBase64String(encryptedBase64Ref);
        if (blob.Length < 4 + 12 + 16 || !blob.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new CryptographicException("Invalid DPO encrypted payload header.");
        }

        byte[] key = LoadOrCreate256BitKey(_keyFilePath);
        ReadOnlySpan<byte> nonce = blob.AsSpan(4, 12);
        ReadOnlySpan<byte> tag = blob.AsSpan(16, 16);
        ReadOnlySpan<byte> cipher = blob.AsSpan(32);
        byte[] plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);

        return JsonSerializer.Deserialize(plain, DpoPayloadJsonContext.Default.DpoDecryptedPayload)
               ?? throw new InvalidDataException("Failed to deserialize decrypted DPO payload.");
    }

    private string EncryptPayload(ReadOnlySpan<byte> plaintext)
    {
        byte[] key = LoadOrCreate256BitKey(_keyFilePath);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] cipher = new byte[plaintext.Length];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);

        byte[] output = new byte[4 + 12 + 16 + cipher.Length];
        Magic.CopyTo(output.AsSpan(0, 4));
        nonce.CopyTo(output.AsSpan(4, 12));
        tag.CopyTo(output.AsSpan(16, 16));
        cipher.CopyTo(output.AsSpan(32));
        return Convert.ToBase64String(output);
    }

    private static byte[] LoadOrCreate256BitKey(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            byte[] existing = File.ReadAllBytes(full);
            if (existing.Length == 32)
            {
                return existing;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(full, key);
        return key;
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

    private static bool IsTruncatedFinishReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }
        return reason.Equals("length", StringComparison.OrdinalIgnoreCase) ||
               reason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase) ||
               reason.Equals("abort", StringComparison.OrdinalIgnoreCase) ||
               reason.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ||
               reason.Equals("canceled", StringComparison.OrdinalIgnoreCase);
    }
}
