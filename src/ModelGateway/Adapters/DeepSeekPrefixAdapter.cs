using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Adapters;

public sealed record DeepSeekPrefixOptions
{
    public Uri BaseUrl { get; init; } = new("https://api.deepseek.com");
    public string ActorModel { get; init; } = "deepseek-chat";
    public string PreCortexModel { get; init; } = "deepseek-chat";
    public string? ApiKey { get; init; }
    public bool DisableThinking { get; init; } = true;
    public JsonSerializerOptions? PreCortexJsonOptions { get; init; }
    public bool EnableImageDownload { get; init; } = true;
}

/// <summary>
/// DeepSeek Context Caching adapter (/chat/completions), preserving byte-identical prefix,
/// mapping prompt_cache_hit_tokens -> CachedPromptTokens, and supporting SSRF-guarded
/// multimodal vision blocks on the final user turn (preserving Tier-0/Tier-1 prefix cache).
/// </summary>
public sealed class DeepSeekPrefixAdapter : IModelGateway, IDisposable
{
    private const int MaxImageBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions MultimodalJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly HttpClient _imageHttpClient;
    private volatile DeepSeekPrefixOptions _options;

    public DeepSeekPrefixAdapter(DeepSeekPrefixOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new DeepSeekPrefixOptions();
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

        // Resolve once inside the connect callback, reject any non-public answer, then connect to
        // the validated IP directly. This closes the DNS look-up/use gap for image fetches.
        var imageHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = async (ctx, ct) =>
            {
                string host = ctx.DnsEndPoint.Host;
                IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                if (addresses.Length == 0 || addresses.Any(a => !IsPublicIp(a)))
                {
                    throw new HttpRequestException("Blocked image host: DNS answer is not exclusively public.");
                }

                Exception? lastError = null;
                foreach (IPAddress address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, ctx.DnsEndPoint.Port), ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or IOException)
                    {
                        lastError = ex;
                        socket.Dispose();
                    }
                }
                throw new HttpRequestException("Could not connect to a validated public image address.", lastError);
            }
        };
        _imageHttpClient = new HttpClient(imageHandler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
    }

    public DeepSeekPrefixOptions CurrentOptions => _options;

    public void UpdateRuntimeOptions(
        string? actorModel = null,
        string? preCortexModel = null,
        bool? disableThinking = null,
        bool? enableImageDownload = null)
    {
        DeepSeekPrefixOptions cur = _options;
        _options = cur with
        {
            ActorModel = !string.IsNullOrWhiteSpace(actorModel) ? actorModel.Trim() : cur.ActorModel,
            PreCortexModel = !string.IsNullOrWhiteSpace(preCortexModel) ? preCortexModel.Trim() : cur.PreCortexModel,
            DisableThinking = disableThinking ?? cur.DisableThinking,
            EnableImageDownload = enableImageDownload ?? cur.EnableImageDownload
        };
    }

    public async IAsyncEnumerable<ActorStreamChunk> StreamPureActorAsync(
        StagePayload stage,
        ActorGenerationOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(options);

        List<ChatMessageDto> canonicalMessages = StagePromptFormatter.BuildCanonicalChatMessages(stage, includeTier2: true);
        HttpResponseMessage? response = null;

        if (stage.ImageUrls is { Length: > 0 })
        {
            List<string> resolvedImages = await ResolveSafeImageUrisAsync(stage.ImageUrls, ct).ConfigureAwait(false);
            if (resolvedImages.Count > 0)
            {
                using var mmRequest = CreateMultimodalRequest("/chat/completions", canonicalMessages, resolvedImages, options);
                HttpResponseMessage mmResponse = await _httpClient.SendAsync(mmRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (mmResponse.IsSuccessStatusCode)
                {
                    response = mmResponse;
                }
                else if (mmResponse.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    // Gracefully fall back to text-only if upstream rejects an unsupported image format (e.g. animated GIF)
                    mmResponse.Dispose();
                }
                else
                {
                    mmResponse.EnsureSuccessStatusCode();
                }
            }
        }

        if (response is null)
        {
            var requestDto = new ChatCompletionRequestDto(
                Model: _options.ActorModel,
                Messages: canonicalMessages,
                MaxTokens: options.MaxTokens,
                Temperature: options.Temperature,
                TopP: options.TopP,
                Stream: true,
                StreamOptions: new StreamOptionsDto(IncludeUsage: true),
                ResponseFormat: null,
                Thinking: _options.DisableThinking ? new DeepSeekThinkingDto("disabled") : null);

            using var request = CreateRequest("/chat/completions", requestDto);
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }

        using (response)
        {
            await foreach (var chunk in StagePromptFormatter.ReadOpenAiSseAsync(response, ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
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
            ResponseFormat: new ResponseFormatDto("json_object"),
            Thinking: _options.DisableThinking ? new DeepSeekThinkingDto("disabled") : null);

        using var request = CreateRequest("/chat/completions", requestDto);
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

        using var request = CreateRequest("/chat/completions", requestDto);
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

    private HttpRequestMessage CreateMultimodalRequest(
        string path,
        List<ChatMessageDto> canonicalMessages,
        List<string> imageUris,
        ActorGenerationOptions options)
    {
        int lastUserIdx = -1;
        for (int i = canonicalMessages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(canonicalMessages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                lastUserIdx = i;
                break;
            }
        }

        var rawMessages = new List<object>(canonicalMessages.Count);
        for (int i = 0; i < canonicalMessages.Count; i++)
        {
            ChatMessageDto m = canonicalMessages[i];
            if (i == lastUserIdx)
            {
                var contentParts = new List<object>(1 + imageUris.Count)
                {
                    new { type = "text", text = m.Content }
                };
                foreach (string img in imageUris)
                {
                    contentParts.Add(new { type = "image_url", image_url = new { url = img } });
                }

                if (string.IsNullOrEmpty(m.Name))
                {
                    rawMessages.Add(new { role = m.Role, content = contentParts });
                }
                else
                {
                    rawMessages.Add(new { role = m.Role, content = contentParts, name = m.Name });
                }
            }
            else
            {
                if (string.IsNullOrEmpty(m.Name))
                {
                    rawMessages.Add(new { role = m.Role, content = m.Content });
                }
                else
                {
                    rawMessages.Add(new { role = m.Role, content = m.Content, name = m.Name });
                }
            }
        }

        var body = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["model"] = _options.ActorModel,
            ["messages"] = rawMessages,
            ["max_tokens"] = options.MaxTokens,
            ["temperature"] = options.Temperature,
            ["top_p"] = options.TopP,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true }
        };
        if (_options.DisableThinking)
        {
            body["thinking"] = new { type = "disabled" };
        }

        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, MultimodalJsonOptions), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        return req;
    }

    private async Task<List<string>> ResolveSafeImageUrisAsync(IReadOnlyList<string> rawUrls, CancellationToken ct)
    {
        var resolved = new List<string>(2);
        foreach (string raw in rawUrls.Take(2))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("data:image/gif", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Length <= (MaxImageBytes * 4 / 3) + 128)
                {
                    resolved.Add(trimmed);
                }
                continue;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
                (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                 !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!await IsSafeExternalHostAsync(uri.Host, ct).ConfigureAwait(false))
            {
                continue;
            }

            if (!_options.EnableImageDownload)
            {
                if (uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                resolved.Add(trimmed);
                continue;
            }

            (string? dataUri, bool isUnsupportedGif) = await TryDownloadAsDataUriAsync(uri, ct).ConfigureAwait(false);
            if (isUnsupportedGif)
            {
                // Skip animated/static GIF images before hitting DeepSeek vision endpoint (avoids HTTP 400 round-trip)
                continue;
            }
            // Download failures, redirects, non-images and oversized responses are dropped; never
            // hand the unvalidated original URL to the upstream model as a second-hop fetch target.
            if (dataUri is not null)
            {
                resolved.Add(dataUri);
            }
        }
        return resolved;
    }

    private async Task<(string? DataUri, bool IsUnsupportedGif)> TryDownloadAsDataUriAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var resp = await _imageHttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, false);
            }
            if (resp.Content.Headers.ContentLength is > MaxImageBytes)
            {
                return (null, false);
            }
            if (string.Equals(resp.Content.Headers.ContentType?.MediaType, "image/gif", StringComparison.OrdinalIgnoreCase))
            {
                return (null, true);
            }

            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int total = 0;
            while (true)
            {
                int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                if (total > MaxImageBytes) return (null, false);
                ms.Write(buf, 0, n);
            }

            if (total == 0) return (null, false);
            if (IsGifBytes(ms.GetBuffer().AsSpan(0, total)))
            {
                return (null, true);
            }

            // Trust only raster image magic bytes; declared Content-Type and a default fallback must not
            // turn HTML/JSON/other fetched bytes into an image payload for the upstream model.
            string? mediaType = DetectRasterImageMime(ms.GetBuffer(), total);
            if (mediaType is null)
            {
                return (null, false);
            }

            return ($"data:{mediaType};base64,{Convert.ToBase64String(ms.GetBuffer(), 0, total)}", false);
        }
        catch
        {
            return (null, false);
        }
    }

    public static async Task<bool> IsSafeExternalHostAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string clean = host.Trim().TrimEnd('.');
        if (clean.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(clean, out IPAddress? literalIp))
        {
            return IsPublicIp(literalIp);
        }

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(clean, ct).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(IsPublicIp);
        }
        catch
        {
            // Fail closed: an unresolved or timed-out name is never considered a safe external host.
            return false;
        }
    }

    private static bool IsPublicIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false; // this-network, private, loopback
            if (b[0] == 169 && b[1] == 254) return false;                 // link-local
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;     // private
            if (b[0] == 192 && b[1] == 168) return false;                 // private
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;    // CGNAT
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;      // IETF protocol assignments
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return false;      // TEST-NET-1
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;   // benchmarking
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;    // TEST-NET-2
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;    // TEST-NET-3
            if (b[0] >= 224) return false;                                // multicast + reserved/broadcast
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            if ((b[0] & 0xE0) != 0x20) return false; // only global unicast 2000::/3 is eligible
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // documentation 2001:db8::/32
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02) return false; // benchmarking 2001:2::/48
            return true;
        }

        return false;
    }

    public static bool IsGifBytes(ReadOnlySpan<byte> data) =>
        data.Length >= 6 &&
        data[0] == (byte)'G' &&
        data[1] == (byte)'I' &&
        data[2] == (byte)'F' &&
        data[3] == (byte)'8' &&
        (data[4] == (byte)'7' || data[4] == (byte)'9') &&
        data[5] == (byte)'a';

    private static string? DetectRasterImageMime(byte[] data, int len)
    {
        if (len >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) return "image/png";
        if (len >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        if (len >= 12 && data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return "image/webp";
        return null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
        _imageHttpClient.Dispose();
    }
}
