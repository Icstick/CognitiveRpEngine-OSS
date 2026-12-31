using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Abstractions.Spatial;

namespace CognitiveRp.Kernel.Abstractions.Multimodal;

public readonly record struct ProsodyAndExpressionPrior(
    float SpeakingRateScale,
    float BreathinessAndTremor,
    float VocalWarmthBias,
    string BaseGazeAndBlushState,
    string FreestyleTtsStyleCue);

public enum MultimodalCueKind : byte { SpeechSegment, ProsodicPauseMs, BreathOrSigh, ExpressionShift, AmbientSfx, SuddenSilenceDuck }

public readonly record struct MultimodalStreamEvent(
    MultimodalCueKind Kind,
    string Payload,
    int OffsetInTurnChars);

/// <summary>H6 Hook: Non-invasive paralinguistic &amp; atmosphere side-channel.</summary>
public interface IParalinguisticCueBus
{
    ProsodyAndExpressionPrior ComputePreTurnPrior(
        ReadOnlySpan<float> stateVec,
        ProximityBand proximity,
        string circadianFlag);

    IAsyncEnumerable<MultimodalStreamEvent> TapActorStreamAsync(
        IAsyncEnumerable<ActorStreamChunk> rawTextStream,
        ProsodyAndExpressionPrior prior,
        CancellationToken ct);
}
