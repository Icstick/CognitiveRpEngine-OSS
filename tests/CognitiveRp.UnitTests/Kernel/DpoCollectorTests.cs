using CognitiveRp.Kernel.Abstractions.Time;
using CognitiveRp.Kernel.Training;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class DpoCollectorTests
{
    [Fact]
    public async Task RejectsHashMismatch_TruncatedDraft_AndOutOfBoundsLengthRatio_AndRoundTripsAesGcm()
    {
        using var tmp = new TempWorkspaceDir("dpo_aes");
        var keyPath = tmp.FilePath("dpo_staging.key");
        var collector = new DpoStagingCollector(keyFilePath: keyPath, deltaMin: 0.15f);

        // 1. Mismatched FullStageHash -> rejected
        var hashMismatch = await collector.TryCaptureAsync(new DpoCandidateInput(
            CharacterId: "chihiro",
            ParentNodeId: 1,
            CommittedNodeId: 2,
            ChosenStageHash: "hash_a",
            RejectedStageHash: "hash_b",
            ChosenText: "她把茶杯推到桌边，指尖在杯壁停了一秒。",
            RejectedText: "她温和地把热茶递给了你，笑着点点头。",
            RejectedFinishReason: "stop",
            RejectionSource: DpoRejectionSource.UserSwipe,
            ChosenVoiceScore: 0.90f,
            RejectedVoiceScore: 0.60f));
        Assert.False(hashMismatch.Accepted);

        // 2. Truncated draft (finish_reason == "length") -> rejected
        var truncated = await collector.TryCaptureAsync(new DpoCandidateInput(
            CharacterId: "chihiro",
            ParentNodeId: 1,
            CommittedNodeId: 2,
            ChosenStageHash: "hash_same",
            RejectedStageHash: "hash_same",
            ChosenText: "她把茶杯推到桌边，指尖在杯壁停了一秒。",
            RejectedText: "她温和地把热茶递给了你，刚要开口说",
            RejectedFinishReason: "length",
            RejectionSource: DpoRejectionSource.Stage1Linter,
            ChosenVoiceScore: 0.90f,
            RejectedVoiceScore: 0.60f));
        Assert.False(truncated.Accepted);

        // 3. LengthRatio outside [0.75, 1.35] -> rejected
        var badRatio = await collector.TryCaptureAsync(new DpoCandidateInput(
            CharacterId: "chihiro",
            ParentNodeId: 1,
            CommittedNodeId: 2,
            ChosenStageHash: "hash_same",
            RejectedStageHash: "hash_same",
            ChosenText: "她把茶杯推到桌边，指尖在杯壁停了一秒，随后转身把客厅的落地窗帘拉开半寸。",
            RejectedText: "好。",
            RejectedFinishReason: "stop",
            RejectionSource: DpoRejectionSource.Stage1Linter,
            ChosenVoiceScore: 0.90f,
            RejectedVoiceScore: 0.60f));
        Assert.False(badRatio.Accepted);

        // 4. Valid pair -> accepted, encrypted with AesGcm, M3PlotFingerprintCleared == false, round-trip decrypts cleanly
        var chosen = "别站门边吹风了，锅里还温着姜汤，先过来坐。";
        var rejected = "我理解你今天淋了雨，先把外套脱下来喝杯热茶吧。";
        var accepted = await collector.TryCaptureAsync(new DpoCandidateInput(
            CharacterId: "chihiro",
            ParentNodeId: 1,
            CommittedNodeId: 2,
            ChosenStageHash: "hash_same_valid",
            RejectedStageHash: "hash_same_valid",
            ChosenText: chosen,
            RejectedText: rejected,
            RejectedFinishReason: "stop",
            RejectionSource: DpoRejectionSource.Stage1Linter,
            ChosenVoiceScore: 0.92f,
            RejectedVoiceScore: 0.65f,
            StageContextPromptSummary: "雨夜玄关"));

        Assert.True(accepted.Accepted);
        Assert.NotNull(accepted.Row);
        Assert.False(accepted.Row!.M3PlotFingerprintCleared);
        Assert.False(accepted.Row.ExportedToJsonl);
        Assert.InRange(accepted.Row.LengthRatio, 0.75f, 1.35f);
        Assert.True(File.Exists(keyPath));

        var decrypted = collector.DecryptPayload(accepted.Row.RawEncryptedPayloadRef);
        Assert.Equal("hash_same_valid", decrypted.FullStageHash);
        Assert.Equal(chosen, decrypted.ChosenText);
        Assert.Equal(rejected, decrypted.RejectedText);
        Assert.Equal("chihiro", decrypted.CharacterId);
    }
}
