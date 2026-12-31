using System.Net;
using System.Text.Json;

namespace CognitiveRp.Workbench.Security;

/// <summary>
/// Enforces strict local-only security on all Workbench endpoints:
/// - Rejects non-loopback Host headers (DNS rebinding protection) with 403 Forbidden.
/// - Rejects non-loopback Origin headers (CSRF protection, zero wildcard CORS) with 403 Forbidden.
/// - Enforces CSPRNG 256-bit Bearer token via CryptographicOperations.FixedTimeEquals on all /api/* routes (401 Unauthorized).
/// </summary>
public sealed class LoopbackSecurityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly WorkbenchAuthTokenService _tokenService;
    private readonly HashSet<string> _allowedHosts;
    private readonly HashSet<string> _allowedOrigins;

    public LoopbackSecurityMiddleware(
        RequestDelegate next,
        WorkbenchAuthTokenService tokenService,
        WorkbenchOptions? options = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
        _allowedHosts = options?.AllowedHosts is { Count: > 0 }
            ? new HashSet<string>(options.AllowedHosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(NormalizeHostToken), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _allowedOrigins = options?.AllowedOrigins is { Count: > 0 }
            ? new HashSet<string>(options.AllowedOrigins.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim().TrimEnd('/')), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Never allow wildcard CORS headers from upstream or downstream.
        context.Response.OnStarting(() =>
        {
            if (context.Response.Headers.TryGetValue("Access-Control-Allow-Origin", out var values) &&
                values.Any(v => string.Equals(v, "*", StringComparison.Ordinal)))
            {
                context.Response.Headers.Remove("Access-Control-Allow-Origin");
            }
            return Task.CompletedTask;
        });

        // 1. Strict loopback or explicitly whitelisted Host validation across ALL Host header values
        if (context.Request.Headers.TryGetValue("Host", out var hostValues))
        {
            List<string> hostTokens = SplitHeaderValues(hostValues);
            if (hostTokens.Count == 0 ||
                hostTokens.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 ||
                hostTokens.Any(h => !IsAllowedHostHeader(h)))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "forbidden_host", "Non-loopback or conflicting Host header rejected.").ConfigureAwait(false);
                return;
            }
        }

        string? rawHost = context.Request.Host.Host;
        if (!string.IsNullOrEmpty(rawHost) && !IsAllowedHost(rawHost))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "forbidden_host", "Non-loopback Host header rejected.").ConfigureAwait(false);
            return;
        }

        // 2. Strict Origin validation across ALL Origin header values (zero wildcard CORS).
        //    Same-origin requests and explicitly configured origins are allowed only; never trust
        //    arbitrary loopback ports or schemes merely because their host resolves to loopback.
        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            List<string> originTokens = SplitHeaderValues(originValues);
            string requestOrigin = $"{context.Request.Scheme}://{context.Request.Host.Value}";
            if (originTokens.Count == 0 ||
                originTokens.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 ||
                originTokens.Any(o => !IsAllowedOrigin(o, requestOrigin)))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "forbidden_origin", "Non-loopback or conflicting Origin header rejected.").ConfigureAwait(false);
                return;
            }

            string origin = originTokens[0];

            // Echo explicit validated loopback origin only (never "*")
            context.Response.Headers["Access-Control-Allow-Origin"] = origin;
            context.Response.Headers["Vary"] = "Origin";
            context.Response.Headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type";
            context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";

            if (HttpMethods.IsOptions(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
        }

        // 3. Allow unauthenticated GET /health probe for container and reverse-proxy health checks,
        //    enforce Bearer auth on all /api/* routes
        PathString path = context.Request.Path;
        if (HttpMethods.IsGet(context.Request.Method) &&
            path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            string? authHeader = context.Request.Headers.Authorization.FirstOrDefault();
            if (!_tokenService.VerifyAuthorizationHeader(authHeader))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer realm=\"CognitiveRpWorkbench\"";
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Valid 256-bit Bearer token required.").ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    public static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string normalized = host.Trim();
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("127.0.0.1", StringComparison.Ordinal))
        {
            return true;
        }

        if (IPAddress.TryParse(normalized, out IPAddress? ip))
        {
            return IPAddress.IsLoopback(ip);
        }

        return false;
    }


    private static List<string> SplitHeaderValues(Microsoft.Extensions.Primitives.StringValues headerValues)
    {
        var tokens = new List<string>(headerValues.Count);
        foreach (string? raw in headerValues)
        {
            if (raw is null)
            {
                continue;
            }
            foreach (string part in raw.Split(',', StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrEmpty(part))
                {
                    tokens.Add(part);
                }
            }
        }
        return tokens;
    }

    private bool IsAllowedHost(string host)
    {
        if (IsLoopbackHost(host))
        {
            return true;
        }
        return _allowedHosts.Count > 0 && _allowedHosts.Contains(NormalizeHostToken(host));
    }

    private bool IsAllowedHostHeader(string hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }
        if (IsLoopbackHostHeader(hostHeader))
        {
            return true;
        }
        if (_allowedHosts.Count == 0)
        {
            return false;
        }
        string normalized = NormalizeHostToken(hostHeader);
        return _allowedHosts.Contains(normalized);
    }

    private bool IsAllowedOrigin(string? origin, string requestOrigin)
    {
        if (string.IsNullOrWhiteSpace(origin) || string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string normalized = origin.Trim().TrimEnd('/');
        if (string.Equals(normalized, requestOrigin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return _allowedOrigins.Count > 0 && _allowedOrigins.Contains(normalized);
    }

    private static string NormalizeHostToken(string raw)
    {
        string trimmed = raw.Trim();
        if (Uri.TryCreate($"http://{trimmed}", UriKind.Absolute, out Uri? uri))
        {
            return uri.Host;
        }
        return trimmed;
    }

    private static bool IsLoopbackHostHeader(string hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }
        if (Uri.TryCreate($"http://{hostHeader.Trim()}", UriKind.Absolute, out Uri? uri))
        {
            return IsLoopbackHost(uri.Host);
        }
        return IsLoopbackHost(hostHeader);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        string json = JsonSerializer.Serialize(new { error = code, message });
        return context.Response.WriteAsync(json);
    }
}
