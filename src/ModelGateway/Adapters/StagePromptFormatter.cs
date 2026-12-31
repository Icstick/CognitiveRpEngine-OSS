using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public enum Tier2PlacementPolicy : byte
{
    TrailingSystem = 0,
    PreUserSystem = 1,
    AppendToTailUser = 2
}

internal static class StagePromptFormatter
{
    public static string BuildTier0Text(StagePayload stage)
        => string.IsNullOrEmpty(stage.Tier0bActorBytes)
            ? stage.Tier0aWorldBytes
            : string.Concat(stage.Tier0aWorldBytes, "\n\n", stage.Tier0bActorBytes);

    public static string BuildTier1aText(StagePayload stage)
    {
        if (string.IsNullOrEmpty(stage.EpochShadowSummaryBytes))
        {
            return stage.Tier1aEpochLedgerBytes;
        }

        if (string.IsNullOrEmpty(stage.Tier1aEpochLedgerBytes))
        {
            return stage.EpochShadowSummaryBytes;
        }

        if (stage.Tier1aEpochLedgerBytes.Contains(stage.EpochShadowSummaryBytes, StringComparison.Ordinal))
        {
            return stage.Tier1aEpochLedgerBytes;
        }

        return string.Concat(stage.Tier1aEpochLedgerBytes, "\n\n", stage.EpochShadowSummaryBytes);
    }

    public static List<ChatMessageDto> BuildCanonicalChatMessages(
        StagePayload stage,
        bool includeTier2 = true,
        Tier2PlacementPolicy tier2Placement = Tier2PlacementPolicy.TrailingSystem)
    {
        ArgumentNullException.ThrowIfNull(stage);

        var messages = new List<ChatMessageDto>(stage.Tier1bHistory.Length + 4);

        string tier0 = BuildTier0Text(stage);
        if (!string.IsNullOrEmpty(tier0))
        {
            messages.Add(new ChatMessageDto("system", tier0));
        }

        string tier1a = BuildTier1aText(stage);
        if (!string.IsNullOrEmpty(tier1a))
        {
            messages.Add(new ChatMessageDto("system", tier1a));
        }

        foreach (var msg in stage.Tier1bHistory)
        {
            messages.Add(new ChatMessageDto(msg.Role, msg.Content, msg.ActorName));
        }

        bool hasTier2 = includeTier2 && !string.IsNullOrEmpty(stage.Tier2EphemeralTailStage);
        if (hasTier2 && tier2Placement == Tier2PlacementPolicy.PreUserSystem)
        {
            messages.Add(new ChatMessageDto("system", stage.Tier2EphemeralTailStage));
        }

        string userContent = stage.CurrentUserPureMessage.Content;
        if (hasTier2 && tier2Placement == Tier2PlacementPolicy.AppendToTailUser)
        {
            string normalizedUser = userContent.EndsWith("\n\n", StringComparison.Ordinal)
                ? userContent
                : string.Concat(userContent.TrimEnd('\r', '\n'), "\n\n");
            userContent = string.Concat(normalizedUser, stage.Tier2EphemeralTailStage);
        }

        messages.Add(new ChatMessageDto(
            stage.CurrentUserPureMessage.Role,
            userContent,
            stage.CurrentUserPureMessage.ActorName));

        if (hasTier2 && tier2Placement == Tier2PlacementPolicy.TrailingSystem)
        {
            messages.Add(new ChatMessageDto("system", stage.Tier2EphemeralTailStage));
        }

        return messages;
    }

    public static List<ChatMessageDto> BuildPreCortexMessages(PreCortexPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return
        [
            new ChatMessageDto("system", prompt.SystemInstruction),
            new ChatMessageDto("user", prompt.UserPayload)
        ];
    }

    public static JsonElement ParseSchemaOrObject(string jsonSchemaDefinition)
    {
        if (string.IsNullOrWhiteSpace(jsonSchemaDefinition))
        {
            using var emptyDoc = JsonDocument.Parse("{}");
            return emptyDoc.RootElement.Clone();
        }

        using var doc = JsonDocument.Parse(jsonSchemaDefinition);
        return doc.RootElement.Clone();
    }

    public static async IAsyncEnumerable<ActorStreamChunk> ReadOpenAiSseAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        int lastPromptTokens = 0;
        int lastCachedTokens = 0;
        int lastCompletionTokens = 0;
        string? lastFinishReason = null;
        bool emittedCompleted = false;

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || line.StartsWith(':'))
            {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> payloadSpan = line.AsSpan(5).Trim();
            if (payloadSpan.IsEmpty)
            {
                continue;
            }

            if (payloadSpan.SequenceEqual("[DONE]"))
            {
                if (!emittedCompleted)
                {
                    emittedCompleted = true;
                    yield return new ActorStreamChunk(
                        string.Empty,
                        IsCompleted: true,
                        PromptTokens: lastPromptTokens,
                        CachedPromptTokens: lastCachedTokens,
                        CompletionTokens: lastCompletionTokens,
                        FinishReason: lastFinishReason ?? "stop");
                }

                yield break;
            }

            var dto = JsonSerializer.Deserialize(
                payloadSpan,
                ModelGatewayJsonContext.Default.ChatCompletionResponseDto);

            if (dto is null)
            {
                continue;
            }

            if (dto.Usage is { } usage)
            {
                lastPromptTokens = usage.PromptTokens;
                lastCompletionTokens = usage.CompletionTokens;
                lastCachedTokens = usage.PromptCacheHitTokens
                    ?? usage.PromptTokensDetails?.CachedTokens
                    ?? lastCachedTokens;
            }

            string deltaText = string.Empty;
            string? finishReason = null;

            if (dto.Choices is { Count: > 0 })
            {
                var choice = dto.Choices[0];
                deltaText = choice.Delta?.Content ?? choice.Message?.Content ?? string.Empty;
                finishReason = choice.FinishReason;
                if (finishReason is not null)
                {
                    lastFinishReason = finishReason;
                }
            }

            if (deltaText.Length > 0 || finishReason is not null)
            {
                bool isCompleted = finishReason is not null && dto.Usage is not null;
                if (isCompleted)
                {
                    emittedCompleted = true;
                }

                yield return new ActorStreamChunk(
                    deltaText,
                    IsCompleted: isCompleted,
                    PromptTokens: lastPromptTokens,
                    CachedPromptTokens: lastCachedTokens,
                    CompletionTokens: lastCompletionTokens,
                    FinishReason: finishReason);
            }
        }

        if (!emittedCompleted && !ct.IsCancellationRequested)
        {
            yield return new ActorStreamChunk(
                string.Empty,
                IsCompleted: true,
                PromptTokens: lastPromptTokens,
                CachedPromptTokens: lastCachedTokens,
                CompletionTokens: lastCompletionTokens,
                FinishReason: lastFinishReason ?? "stop");
        }
    }

    public static TSchema DeserializePreCortexSchema<TSchema>(string rawJson, JsonSerializerOptions? customOptions)
    {
        if (ModelGatewayJsonContext.Default.GetTypeInfo(typeof(TSchema)) is System.Text.Json.Serialization.Metadata.JsonTypeInfo<TSchema> aotInfo)
        {
            return JsonSerializer.Deserialize(rawJson, aotInfo)
                ?? throw new JsonException($"Failed to deserialize PreCortex response to {typeof(TSchema).Name}.");
        }

        return JsonSerializer.Deserialize<TSchema>(rawJson, customOptions ?? ModelGatewayJsonContext.Deterministic.Options)
            ?? throw new JsonException($"Failed to deserialize PreCortex response to {typeof(TSchema).Name}.");
    }
}
