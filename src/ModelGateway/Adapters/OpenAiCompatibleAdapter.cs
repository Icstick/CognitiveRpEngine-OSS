using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record OpenAiCompatibleOptions
{
    public Uri BaseUrl { get; init; } = new("https://api.openai.com");
    public string ActorModel { get; init; } = "gpt-4.1";
    public string PreCortexModel { get; init; } = "gpt-4.1-mini";
    public string? ApiKey { get; init; }
    public JsonSerializerOptions? PreCortexJsonOptions { get; init; }
    public bool FoldTier2IntoUserTail { get; init; }
    public bool StripLocalRpgWrapperTags { get; init; }
    public Tier2PlacementPolicy Tier2Placement { get; init; } = Tier2PlacementPolicy.TrailingSystem;
    public bool? EnableThinking { get; init; }
    public int ReasoningTokenHeadroom { get; init; }
}

/// <summary>
/// Generic OpenAI-compatible adapter (/v1/chat/completions):
/// tools omitted, response_format "text" for Pure Actor, json_schema for PreCortex.
/// </summary>
public sealed partial class OpenAiCompatibleAdapter : IModelGateway, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly OpenAiCompatibleOptions _options;

    [GeneratedRegex(@"^[\u4e00-\u9fa5A-Za-z0-9_（）()\s]{1,20}[：:]\s*", RegexOptions.Compiled)]
    private static partial Regex LeadingSpeakerPrefixRegex();

    public OpenAiCompatibleAdapter(OpenAiCompatibleOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new OpenAiCompatibleOptions();
        if (httpClient is null)
        {
            _httpClient = new HttpClient { BaseAddress = _options.BaseUrl };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            if (_httpClient.BaseAddress is null)
            {
                _httpClient.BaseAddress = _options.BaseUrl;
            }
        }
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        Tier2PlacementPolicy placement = _options.Tier2Placement != Tier2PlacementPolicy.TrailingSystem
            ? _options.Tier2Placement
            : (_options.FoldTier2IntoUserTail ? Tier2PlacementPolicy.AppendToTailUser : Tier2PlacementPolicy.TrailingSystem);

        var messages = StagePromptFormatter.BuildCanonicalChatMessages(stage, includeTier2: true, tier2Placement: placement);
        int effectiveMaxTokens = _options.ReasoningTokenHeadroom > 0
            ? Math.Clamp(options.MaxTokens + _options.ReasoningTokenHeadroom, 32, 8192)
            : options.MaxTokens;
        ChatTemplateKwargsDto? templateKwargs = _options.EnableThinking.HasValue
            ? new ChatTemplateKwargsDto(_options.EnableThinking.Value)
            : null;

        var requestDto = new ChatCompletionRequestDto(
            Model: _options.ActorModel,
            Messages: messages,
            MaxTokens: effectiveMaxTokens,
            Temperature: options.Temperature,
            TopP: options.TopP,
            Stream: true,
            StreamOptions: new StreamOptionsDto(IncludeUsage: true),
            ResponseFormat: new ResponseFormatDto("text"),
            ChatTemplateKwargs: templateKwargs);

        using var request = CreateRequest("/v1/chat/completions", requestDto);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (!_options.StripLocalRpgWrapperTags)
        {
            await foreach (var chunk in StagePromptFormatter.ReadOpenAiSseAsync(response, ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
            yield break;
        }

        var raw = new StringBuilder(512);
        int promptTokens = 0;
        int cachedTokens = 0;
        int completionTokens = 0;
        string finishReason = "stop";

        await foreach (var chunk in StagePromptFormatter.ReadOpenAiSseAsync(response, ct).ConfigureAwait(false))
        {
            if (chunk.PromptTokens > 0) promptTokens = chunk.PromptTokens;
            if (chunk.CachedPromptTokens > 0) cachedTokens = chunk.CachedPromptTokens;
            if (chunk.CompletionTokens > 0) completionTokens = chunk.CompletionTokens;
            if (!string.IsNullOrEmpty(chunk.FinishReason)) finishReason = chunk.FinishReason;
            if (!string.IsNullOrEmpty(chunk.DeltaText)) raw.Append(chunk.DeltaText);
        }

        string cleaned = CleanLocalRpgOutput(raw.ToString());
        if (cleaned.Length == 0)
        {
            yield return new ActorStreamChunk(
                string.Empty,
                IsCompleted: true,
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: completionTokens,
                FinishReason: finishReason);
            yield break;
        }

        const int step = 16;
        for (int i = 0; i < cleaned.Length; i += step)
        {
            bool isLast = i + step >= cleaned.Length;
            string slice = cleaned.Substring(i, Math.Min(step, cleaned.Length - i));
            yield return new ActorStreamChunk(
                slice,
                IsCompleted: isLast,
                PromptTokens: promptTokens,
                CachedPromptTokens: cachedTokens,
                CompletionTokens: completionTokens,
                FinishReason: isLast ? finishReason : null);
        }
    }

    private static string CleanLocalRpgOutput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string text = raw;
        int thinkingEnd = text.LastIndexOf("</thinking>", StringComparison.OrdinalIgnoreCase);
        if (thinkingEnd >= 0)
        {
            text = text[(thinkingEnd + "</thinking>".Length)..];
        }
        else
        {
            int thinkEnd = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (thinkEnd >= 0)
            {
                text = text[(thinkEnd + "</think>".Length)..];
            }
        }

        text = text
            .Replace("<RESPONSE>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("</RESPONSE>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("<thinking>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("<think>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();

        text = LeadingSpeakerPrefixRegex().Replace(text, string.Empty, 1).Trim();
        return text;
    }

    public async Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        string model = !string.IsNullOrWhiteSpace(prompt.ModelOverride)
            ? prompt.ModelOverride.Trim()
            : _options.PreCortexModel;

        float temp = Math.Clamp(prompt.Temperature, 0.0f, 1.5f);
        float topP = temp > 0.0f ? 0.95f : 1.0f;

        var requestDto = new ChatCompletionRequestDto(
            Model: model,
            Messages: StagePromptFormatter.BuildPreCortexMessages(prompt),
            MaxTokens: prompt.MaxTokens,
            Temperature: temp,
            TopP: topP,
            Stream: false,
            ResponseFormat: new ResponseFormatDto(
                "json_schema",
                new JsonSchemaSpecDto(
                    prompt.JsonSchemaName,
                    Strict: true,
                    StagePromptFormatter.ParseSchemaOrObject(prompt.JsonSchemaDefinition))),
            ChatTemplateKwargs: _options.EnableThinking == false ? new ChatTemplateKwargsDto(false) : null);

        using var request = CreateRequest("/v1/chat/completions", requestDto);
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var dto = await response.Content.ReadFromJsonAsync(
            ModelGatewayJsonContext.Default.ChatCompletionResponseDto,
            ct).ConfigureAwait(false);

        return dto?.Choices is { Count: > 0 }
            ? dto.Choices[0].Message?.Content ?? dto.Choices[0].Delta?.Content ?? "{}"
            : "{}";
    }

    public async Task<TSchema> InvokePreCortexStructuredAsync<TSchema>(PreCortexPrompt prompt, CancellationToken ct)
    {
        string rawJson = await InvokePreCortexRawJsonAsync(prompt, ct).ConfigureAwait(false);
        return StagePromptFormatter.DeserializePreCortexSchema<TSchema>(rawJson, _options.PreCortexJsonOptions);
    }

    public async Task WarmUpStagePrefixAsync(StagePayload shadowPrefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shadowPrefix);

        var requestDto = new ChatCompletionRequestDto(
            Model: _options.ActorModel,
            Messages: StagePromptFormatter.BuildCanonicalChatMessages(shadowPrefix, includeTier2: false),
            MaxTokens: 1,
            Temperature: 0.0f,
            TopP: 1.0f,
            Stream: false,
            ResponseFormat: new ResponseFormatDto("text"));

        using var request = CreateRequest("/v1/chat/completions", requestDto);
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateRequest(string path, ChatCompletionRequestDto dto)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                ModelGatewayJsonContext.SerializeDeterministic(dto, ModelGatewayJsonContext.Deterministic.ChatCompletionRequestDto),
                Encoding.UTF8,
                "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        return req;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
