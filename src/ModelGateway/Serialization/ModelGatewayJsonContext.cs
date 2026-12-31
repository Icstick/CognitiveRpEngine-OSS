using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Kernel.Abstractions.ModelGateway;

namespace CognitiveRp.ModelGateway.Serialization;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ChatMessageDto))]
[JsonSerializable(typeof(JsonSchemaSpecDto))]
[JsonSerializable(typeof(ResponseFormatDto))]
[JsonSerializable(typeof(StreamOptionsDto))]
[JsonSerializable(typeof(LlamaLoraSpecDto))]
[JsonSerializable(typeof(ChatTemplateKwargsDto))]
[JsonSerializable(typeof(DeepSeekThinkingDto))]
[JsonSerializable(typeof(ChatCompletionRequestDto))]
[JsonSerializable(typeof(PromptTokensDetailsDto))]
[JsonSerializable(typeof(ChatUsageDto))]
[JsonSerializable(typeof(ChatDeltaDto))]
[JsonSerializable(typeof(ChatChoiceDto))]
[JsonSerializable(typeof(ChatCompletionResponseDto))]
[JsonSerializable(typeof(LlamaTokenizeRequestDto))]
[JsonSerializable(typeof(LlamaTokenizeResponseDto))]
[JsonSerializable(typeof(LlamaSlotActionResponseDto))]
[JsonSerializable(typeof(AnthropicCacheControlDto))]
[JsonSerializable(typeof(AnthropicContentBlockDto))]
[JsonSerializable(typeof(AnthropicMessageDto))]
[JsonSerializable(typeof(AnthropicMessagesRequestDto))]
[JsonSerializable(typeof(AnthropicUsageDto))]
[JsonSerializable(typeof(AnthropicDeltaDto))]
[JsonSerializable(typeof(AnthropicMessageStartDto))]
[JsonSerializable(typeof(AnthropicSseEventDto))]
[JsonSerializable(typeof(AnthropicMessageResponseDto))]
[JsonSerializable(typeof(CanonicalMessage))]
[JsonSerializable(typeof(StagePayload))]
[JsonSerializable(typeof(ActorGenerationOptions))]
[JsonSerializable(typeof(ActorStreamChunk))]
[JsonSerializable(typeof(PreCortexPrompt))]
[JsonSerializable(typeof(string[]))]
public sealed partial class ModelGatewayJsonContext : JsonSerializerContext
{
    private static readonly JsonSerializerOptions DeterministicOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly ModelGatewayJsonContext DeterministicContext = new(DeterministicOptions);

    public static ModelGatewayJsonContext Deterministic => DeterministicContext;

    public static string SerializeDeterministic<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => JsonSerializer.Serialize(value, typeInfo);

    public static byte[] SerializeDeterministicUtf8<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
}
