using System.Text.Json;
using System.Text.Json.Serialization;
using CognitiveRp.Channels.OneBot;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.Kernel.Assets;
using CognitiveRp.Workbench.Services;

namespace CognitiveRp.Workbench.Endpoints;

public sealed class CoreEndpoints : IEndpointModule
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string Name => "Core";
    public string? ClientScriptPath => null;

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder api = routes.MapGroup("/api");

        api.MapGet("/workbench/capabilities", GetCapabilities);
        api.MapGet("/session/list", ListSessions);
        api.MapPost("/session/create", CreateSession);
        api.MapGet("/session/{id:guid}/state", GetSessionState);
        api.MapPost("/turn/parse", ParseTurn);
        api.MapPost("/turn/preview", PreviewTurn);
        api.MapPost("/turn/send", SendTurnSse);
        api.MapPost("/turn/swipe", SwipeTurn);
        api.MapPost("/dag/checkout", CheckoutBranch);
        api.MapPost("/dag/fork", ForkBranch);
        api.MapGet("/dag/{sessionId:guid}/tree", GetDagTree);
        api.MapPost("/cepack/import", ImportCepack);
    }

    private static IResult GetCapabilities(
        IEnumerable<IEndpointModule> modules,
        IModelGateway gateway,
        WorkbenchSessionService sessions,
        IWebHostEnvironment env)
    {
        var moduleDescriptors = new List<EndpointModuleDescriptor>();
        var scripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (IEndpointModule mod in modules)
        {
            moduleDescriptors.Add(new EndpointModuleDescriptor(mod.Name, mod.ClientScriptPath));
            if (!string.IsNullOrWhiteSpace(mod.ClientScriptPath))
            {
                scripts.Add(mod.ClientScriptPath);
            }
        }

        // Also discover well-known extension scripts if present under wwwroot/js/
        if (!string.IsNullOrWhiteSpace(env.WebRootPath))
        {
            string[] optionalScripts =
            [
                "/js/companion-aura.js",
                "/js/theatre-studio.js",
                "/js/approval-desk.js"
            ];

            foreach (string rel in optionalScripts)
            {
                string fullPath = Path.Combine(env.WebRootPath, rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                {
                    scripts.Add(rel);
                }
            }
        }

        string gatewayKind = gateway is UsageMeteringModelGateway metered
            ? metered.InnerGateway.GetType().Name
            : gateway.GetType().Name;

        return Results.Ok(new WorkbenchCapabilitiesResponse(
            Version: "1.2.0",
            GatewayKind: gatewayKind,
            Modules: moduleDescriptors,
            ClientScripts: [.. scripts.OrderBy(s => s, StringComparer.Ordinal)],
            AvailableCharacters: sessions.GetAvailableCharacters()));
    }

    private static IResult ListSessions(WorkbenchSessionService sessions, OneBotGatewayService? oneBot) =>
        Results.Ok(sessions.ListSessions(oneBot?.GetMappedChannelSessions()));

    private static async Task<IResult> CreateSession(
        CreateSessionRequest request,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        SessionCreateResponse created = await sessions.CreateSessionAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(created);
    }

    private static IResult GetSessionState(Guid id, WorkbenchSessionService sessions)
    {
        try
        {
            return Results.Ok(sessions.GetSessionState(id));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }
    }

    private static IResult ParseTurn(TurnParseRequest request, WorkbenchSessionService sessions)
    {
        TurnParseResponse result = sessions.ParseTurn(request);
        return Results.Ok(result);
    }

    private static IResult PreviewTurn(TurnPreviewRequest request, WorkbenchSessionService sessions)
    {
        try
        {
            return Results.Ok(sessions.PreviewTurn(request));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }
    }

    private static async Task SendTurnSse(
        HttpContext context,
        TurnSendRequest request,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        try
        {
            (bool parseFailed, TurnParseResponse? parseResp) = await sessions.ValidateBeforeStreamAsync(request).ConfigureAwait(false);
            if (parseFailed || parseResp?.Envelope is null)
            {
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(parseResp, SseJsonOptions, ct).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            await foreach (SseFrame frame in sessions.StreamTurnAsync(request, parseResp.Envelope, ct).ConfigureAwait(false))
            {
                string payload = JsonSerializer.Serialize(frame.Data, SseJsonOptions);
                await context.Response.WriteAsync($"event: {frame.EventName}\ndata: {payload}\n\n", ct).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (KeyNotFoundException ex)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "session_not_found", message = ex.Message }, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or aborted stream cleanly
        }
    }

    private static async Task<IResult> SwipeTurn(
        TurnSwipeRequest request,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        try
        {
            TurnSwipeResponse resp = await sessions.SwipeTurnAsync(request, ct).ConfigureAwait(false);
            return Results.Ok(resp);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "not_found", message = ex.Message });
        }
    }

    private static async Task<IResult> CheckoutBranch(
        DagCheckoutRequest request,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        try
        {
            return Results.Ok(await sessions.CheckoutBranchAsync(request, ct).ConfigureAwait(false));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "not_found", message = ex.Message });
        }
    }

    private static async Task<IResult> ForkBranch(
        DagForkRequest request,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        try
        {
            return Results.Ok(await sessions.ForkBranchAsync(request, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Results.BadRequest(new { error = "fork_failed", message = ex.Message });
        }
    }

    private static IResult GetDagTree(Guid sessionId, WorkbenchSessionService sessions)
    {
        try
        {
            return Results.Ok(sessions.GetDagTree(sessionId));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = "session_not_found", message = ex.Message });
        }
    }

    private static async Task<IResult> ImportCepack(
        HttpContext context,
        WorkbenchSessionService sessions,
        CancellationToken ct)
    {
        try
        {
            string fileName;
            byte[] rawBytes;

            if (context.Request.HasFormContentType)
            {
                IFormCollection form = await context.Request.ReadFormAsync(ct).ConfigureAwait(false);
                IFormFile? file = form.Files.FirstOrDefault();
                if (file is null || file.Length <= 0)
                {
                    return Results.BadRequest(new { error = "missing_file", message = "No character package file uploaded." });
                }
                if (file.Length > CepackCompiler.MaxEntryBytes)
                {
                    return Results.BadRequest(new { error = "file_too_large", message = "Uploaded file exceeds 64MB limit." });
                }

                fileName = file.FileName;
                using var ms = new MemoryStream((int)file.Length);
                await file.CopyToAsync(ms, ct).ConfigureAwait(false);
                rawBytes = ms.ToArray();
            }
            else
            {
                CepackImportJsonRequest? req = await context.Request.ReadFromJsonAsync<CepackImportJsonRequest>(ct).ConfigureAwait(false);
                if (req is null || string.IsNullOrWhiteSpace(req.Base64Content))
                {
                    return Results.BadRequest(new { error = "invalid_payload", message = "Expected multipart file or { fileName, base64Content } JSON." });
                }

                fileName = string.IsNullOrWhiteSpace(req.FileName) ? "import.json" : req.FileName;
                rawBytes = Convert.FromBase64String(req.Base64Content);
            }

            CepackImportResponse imported = await sessions.ImportCepackAsync(fileName, rawBytes, ct).ConfigureAwait(false);
            return Results.Ok(imported);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException)
        {
            return Results.BadRequest(new { error = "cepack_import_failed", message = ex.Message });
        }
    }
}
