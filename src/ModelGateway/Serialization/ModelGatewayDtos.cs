using System.Text.Json;
using System.Text.Json.Serialization;

namespace CognitiveRp.ModelGateway.Serialization;

public sealed record ChatMessageDto(
    [property: JsonPropertyName("role"), JsonPropertyOrder(0)] string Role,
    [property: JsonPropertyName("content"), JsonPropertyOrder(1)] string Content,
    [property: JsonPropertyName("name"), JsonPropertyOrder(2)] string? Name = null);

public sealed record JsonSchemaSpecDto(
    [property: JsonPropertyName("name"), JsonPropertyOrder(0)] string Name,
    [property: JsonPropertyName("strict"), JsonPropertyOrder(1)] bool Strict,
    [property: JsonPropertyName("schema"), JsonPropertyOrder(2)] JsonElement Schema);

public sealed record ResponseFormatDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string Type,
    [property: JsonPropertyName("json_schema"), JsonPropertyOrder(1)] JsonSchemaSpecDto? JsonSchema = null);

public sealed record StreamOptionsDto(
    [property: JsonPropertyName("include_usage"), JsonPropertyOrder(0)] bool IncludeUsage);

public sealed record LlamaLoraSpecDto(
    [property: JsonPropertyName("id"), JsonPropertyOrder(0)] int Id,
    [property: JsonPropertyName("scale"), JsonPropertyOrder(1)] float Scale);

public sealed record ChatTemplateKwargsDto(
    [property: JsonPropertyName("enable_thinking"), JsonPropertyOrder(0)] bool EnableThinking);

public sealed record DeepSeekThinkingDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string Type);

public sealed record ChatCompletionRequestDto(
    [property: JsonPropertyName("model"), JsonPropertyOrder(0)] string Model,
    [property: JsonPropertyName("messages"), JsonPropertyOrder(1)] IReadOnlyList<ChatMessageDto> Messages,
    [property: JsonPropertyName("max_tokens"), JsonPropertyOrder(2)] int MaxTokens,
    [property: JsonPropertyName("temperature"), JsonPropertyOrder(3)] float Temperature,
    [property: JsonPropertyName("top_p"), JsonPropertyOrder(4)] float TopP,
    [property: JsonPropertyName("stream"), JsonPropertyOrder(5)] bool Stream,
    [property: JsonPropertyName("stream_options"), JsonPropertyOrder(6)] StreamOptionsDto? StreamOptions = null,
    [property: JsonPropertyName("response_format"), JsonPropertyOrder(7)] ResponseFormatDto? ResponseFormat = null,
    [property: JsonPropertyName("cache_prompt"), JsonPropertyOrder(8)] bool? CachePrompt = null,
    [property: JsonPropertyName("id_slot"), JsonPropertyOrder(9)] int? IdSlot = null,
    [property: JsonPropertyName("n_ctx"), JsonPropertyOrder(10)] int? NCtx = null,
    [property: JsonPropertyName("lora"), JsonPropertyOrder(11)] IReadOnlyList<LlamaLoraSpecDto>? Lora = null,
    [property: JsonPropertyName("grammar"), JsonPropertyOrder(12)] string? Grammar = null,
    [property: JsonPropertyName("guided_json"), JsonPropertyOrder(13)] JsonElement? GuidedJson = null,
    [property: JsonPropertyName("chat_template_kwargs"), JsonPropertyOrder(14)] ChatTemplateKwargsDto? ChatTemplateKwargs = null,
    [property: JsonPropertyName("thinking"), JsonPropertyOrder(15)] DeepSeekThinkingDto? Thinking = null);

public sealed record PromptTokensDetailsDto(
    [property: JsonPropertyName("cached_tokens"), JsonPropertyOrder(0)] int CachedTokens);

public sealed record ChatUsageDto(
    [property: JsonPropertyName("prompt_tokens"), JsonPropertyOrder(0)] int PromptTokens,
    [property: JsonPropertyName("completion_tokens"), JsonPropertyOrder(1)] int CompletionTokens,
    [property: JsonPropertyName("total_tokens"), JsonPropertyOrder(2)] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens_details"), JsonPropertyOrder(3)] PromptTokensDetailsDto? PromptTokensDetails = null,
    [property: JsonPropertyName("prompt_cache_hit_tokens"), JsonPropertyOrder(4)] int? PromptCacheHitTokens = null);

public sealed record ChatDeltaDto(
    [property: JsonPropertyName("role"), JsonPropertyOrder(0)] string? Role = null,
    [property: JsonPropertyName("content"), JsonPropertyOrder(1)] string? Content = null);

public sealed record ChatChoiceDto(
    [property: JsonPropertyName("index"), JsonPropertyOrder(0)] int Index,
    [property: JsonPropertyName("delta"), JsonPropertyOrder(1)] ChatDeltaDto? Delta = null,
    [property: JsonPropertyName("message"), JsonPropertyOrder(2)] ChatDeltaDto? Message = null,
    [property: JsonPropertyName("finish_reason"), JsonPropertyOrder(3)] string? FinishReason = null);

public sealed record ChatCompletionResponseDto(
    [property: JsonPropertyName("id"), JsonPropertyOrder(0)] string? Id = null,
    [property: JsonPropertyName("choices"), JsonPropertyOrder(1)] IReadOnlyList<ChatChoiceDto>? Choices = null,
    [property: JsonPropertyName("usage"), JsonPropertyOrder(2)] ChatUsageDto? Usage = null);

public sealed record LlamaTokenizeRequestDto(
    [property: JsonPropertyName("content"), JsonPropertyOrder(0)] string Content,
    [property: JsonPropertyName("add_special"), JsonPropertyOrder(1)] bool AddSpecial = false);

public sealed record LlamaTokenizeResponseDto(
    [property: JsonPropertyName("tokens"), JsonPropertyOrder(0)] int[] Tokens);

public sealed record LlamaSlotActionResponseDto(
    [property: JsonPropertyName("id_slot"), JsonPropertyOrder(0)] int IdSlot,
    [property: JsonPropertyName("n_erased"), JsonPropertyOrder(1)] int NErased);

public sealed record AnthropicCacheControlDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string Type,
    [property: JsonPropertyName("ttl"), JsonPropertyOrder(1)] string? Ttl = null);

public sealed record AnthropicContentBlockDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string Type,
    [property: JsonPropertyName("text"), JsonPropertyOrder(1)] string Text,
    [property: JsonPropertyName("cache_control"), JsonPropertyOrder(2)] AnthropicCacheControlDto? CacheControl = null);

public sealed record AnthropicMessageDto(
    [property: JsonPropertyName("role"), JsonPropertyOrder(0)] string Role,
    [property: JsonPropertyName("content"), JsonPropertyOrder(1)] IReadOnlyList<AnthropicContentBlockDto> Content);

public sealed record AnthropicMessagesRequestDto(
    [property: JsonPropertyName("model"), JsonPropertyOrder(0)] string Model,
    [property: JsonPropertyName("max_tokens"), JsonPropertyOrder(1)] int MaxTokens,
    [property: JsonPropertyName("temperature"), JsonPropertyOrder(2)] float Temperature,
    [property: JsonPropertyName("top_p"), JsonPropertyOrder(3)] float TopP,
    [property: JsonPropertyName("stream"), JsonPropertyOrder(4)] bool Stream,
    [property: JsonPropertyName("system"), JsonPropertyOrder(5)] IReadOnlyList<AnthropicContentBlockDto> System,
    [property: JsonPropertyName("messages"), JsonPropertyOrder(6)] IReadOnlyList<AnthropicMessageDto> Messages);

public sealed record AnthropicUsageDto(
    [property: JsonPropertyName("input_tokens"), JsonPropertyOrder(0)] int InputTokens,
    [property: JsonPropertyName("output_tokens"), JsonPropertyOrder(1)] int OutputTokens,
    [property: JsonPropertyName("cache_creation_input_tokens"), JsonPropertyOrder(2)] int CacheCreationInputTokens = 0,
    [property: JsonPropertyName("cache_read_input_tokens"), JsonPropertyOrder(3)] int CacheReadInputTokens = 0);

public sealed record AnthropicDeltaDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string? Type = null,
    [property: JsonPropertyName("text"), JsonPropertyOrder(1)] string? Text = null,
    [property: JsonPropertyName("stop_reason"), JsonPropertyOrder(2)] string? StopReason = null);

public sealed record AnthropicMessageStartDto(
    [property: JsonPropertyName("id"), JsonPropertyOrder(0)] string? Id = null,
    [property: JsonPropertyName("usage"), JsonPropertyOrder(1)] AnthropicUsageDto? Usage = null);

public sealed record AnthropicSseEventDto(
    [property: JsonPropertyName("type"), JsonPropertyOrder(0)] string Type,
    [property: JsonPropertyName("message"), JsonPropertyOrder(1)] AnthropicMessageStartDto? Message = null,
    [property: JsonPropertyName("index"), JsonPropertyOrder(2)] int? Index = null,
    [property: JsonPropertyName("delta"), JsonPropertyOrder(3)] AnthropicDeltaDto? Delta = null,
    [property: JsonPropertyName("usage"), JsonPropertyOrder(4)] AnthropicUsageDto? Usage = null);

public sealed record AnthropicMessageResponseDto(
    [property: JsonPropertyName("id"), JsonPropertyOrder(0)] string? Id = null,
    [property: JsonPropertyName("content"), JsonPropertyOrder(1)] IReadOnlyList<AnthropicContentBlockDto>? Content = null,
    [property: JsonPropertyName("stop_reason"), JsonPropertyOrder(2)] string? StopReason = null,
    [property: JsonPropertyName("usage"), JsonPropertyOrder(3)] AnthropicUsageDto? Usage = null);
