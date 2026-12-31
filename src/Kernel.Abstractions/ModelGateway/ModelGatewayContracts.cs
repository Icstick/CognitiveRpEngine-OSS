using System.Collections.Immutable;
using CognitiveRp.Kernel.Abstractions.Time;

namespace CognitiveRp.Kernel.Abstractions.ModelGateway;

public sealed record CanonicalMessage(string Role, string Content, string? ActorName = null);

public sealed record StagePayload(
    string Tier0aWorldBytes,
    string? Tier0bActorBytes,
    string Tier1aEpochLedgerBytes,
    ImmutableArray<CanonicalMessage> Tier1bHistory,
    CanonicalMessage CurrentUserPureMessage,
    string Tier2EphemeralTailStage,
    string PinSlotKey,
    string? ActiveLoraAdapterId = null,
    EngineMode Mode = EngineMode.NarrativeRp,
    string? EpochShadowSummaryBytes = null,
    bool IsOwner = false,
    string[]? ImageUrls = null);

public sealed record ActorGenerationOptions(
    int MaxTokens = 512,
    float Temperature = 0.85f,
    float TopP = 0.95f,
    bool AllowSilenceToken = false);

public sealed record ActorStreamChunk(
    string DeltaText,
    bool IsCompleted,
    int PromptTokens = 0,
    int CachedPromptTokens = 0,
    int CompletionTokens = 0,
    string? FinishReason = null,
    string? ResolvedModelName = null);

public sealed record PreCortexPrompt(
    string SystemInstruction,
    string UserPayload,
    string JsonSchemaName,
    string JsonSchemaDefinition,
    int MaxTokens = 1024,
    string? ModelOverride = null,
    float Temperature = 0.0f);

public interface ITokenCounter
{
    int CountTokens(ReadOnlySpan<char> text);
    bool AssertNoBoundaryMerge(string userPureTail, string tier2Head);
}

public interface IModelGateway
{
    IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        CancellationToken ct);

    Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct);
    Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct);
    Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct);
}
