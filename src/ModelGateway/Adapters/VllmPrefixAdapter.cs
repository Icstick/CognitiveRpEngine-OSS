using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record VllmPrefixOptions
{
    public Uri BaseUrl { get; init; } = new("http://127.0.0.1:8000");
    public string ActorModel { get; init; } = "vllm-actor";
    public string PreCortexModel { get; init; } = "vllm-precortex";
    public string? ApiKey { get; init; }
    public JsonSerializerOptions? PreCortexJsonOptions { get; init; }
}

/// <summary>
/// vLLM Automatic Prefix Caching (APC) adapter (/v1/chat/completions).
/// </summary>
public sealed class VllmPrefixAdapter : IModelGateway, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly VllmPrefixOptions _options;

    public VllmPrefixAdapter(VllmPrefixOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new VllmPrefixOptions();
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

        var requestDto = new ChatCompletionRequestDto(
            Model: _options.ActorModel,
            Messages: StagePromptFormatter.BuildCanonicalChatMessages(stage, includeTier2: true),
            MaxTokens: options.MaxTokens,
            Temperature: options.Temperature,
            TopP: options.TopP,
            Stream: true,
            StreamOptions: new StreamOptionsDto(IncludeUsage: true),
            ResponseFormat: new ResponseFormatDto("text"));

        using var request = CreateRequest("/v1/chat/completions", requestDto);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await foreach (var chunk in StagePromptFormatter.ReadOpenAiSseAsync(response, ct).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    public async Task<string> InvokePreCortexRawJsonAsync(PreCortexPrompt prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        float temp = Math.Clamp(prompt.Temperature, 0.0f, 1.5f);
        float topP = temp > 0.0f ? 0.95f : 1.0f;

        JsonElement schemaElem = StagePromptFormatter.ParseSchemaOrObject(prompt.JsonSchemaDefinition);
        var requestDto = new ChatCompletionRequestDto(
            Model: _options.PreCortexModel,
            Messages: StagePromptFormatter.BuildPreCortexMessages(prompt),
            MaxTokens: prompt.MaxTokens,
            Temperature: temp,
            TopP: topP,
            Stream: false,
            ResponseFormat: new ResponseFormatDto(
                "json_schema",
                new JsonSchemaSpecDto(prompt.JsonSchemaName, Strict: true, schemaElem)),
            GuidedJson: schemaElem);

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
            Stream: false);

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
