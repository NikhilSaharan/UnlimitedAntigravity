using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelHub.Core;
using ModelHub.Infrastructure;

namespace ModelHub.Gateway;

/// <summary>
/// Loopback-only ASP.NET Core Minimal API host exposing /health, /v1/models, and /v1/chat/completions.
/// </summary>
public sealed class GatewayHost : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly GatewayOptions _options;
    private readonly ModelHubDbContext _db;
    private readonly IReadOnlyList<ILlmProvider> _providers;
    private readonly IModelDiscoveryService? _discovery;
    private readonly UiBridgeCallbacks? _uiCallbacks;
    private readonly string _uiSessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly ChatCompletionService _chatService;
    private WebApplication? _app;

    public GatewayHost(
        ModelHubDbContext db,
        IEnumerable<ILlmProvider> providers,
        IModelDiscoveryService? discovery = null,
        GatewayOptions? options = null,
        UiBridgeCallbacks? uiCallbacks = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(providers);

        _db = db;
        _providers = providers.ToList();
        _discovery = discovery;
        _options = options ?? new GatewayOptions();
        _uiCallbacks = uiCallbacks;
        _chatService = new ChatCompletionService(db, _providers, discovery);
    }

    public int BoundPort { get; private set; }

    public Uri BaseUri => new($"http://127.0.0.1:{BoundPort}");

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app is not null)
        {
            return;
        }

        _db.EnsureLocalApiKey();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = _options.MaxRequestBodyBytes;
            kestrel.Listen(IPAddress.Loopback, _options.Port);
        });

        var app = builder.Build();

        // Loopback Host header (DNS rebinding), Origin rejection (no CORS), and early size guard
        app.Use(async (context, next) =>
        {
            var effectivePort = BoundPort > 0 ? BoundPort : _options.Port;
            if (!LoopbackSecurityMiddleware.IsAllowedHostHeader(context.Request.Headers.Host.ToString(), effectivePort))
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Host header must be loopback (127.0.0.1 or localhost).",
                    code: "forbidden_host").ConfigureAwait(false);
                return;
            }

            var isV1Route = context.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase);
            if (LoopbackSecurityMiddleware.HasDisallowedOrigin(context.Request, isV1Route ? null : effectivePort))
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Browser Origin headers are not permitted on this local gateway.",
                    code: "forbidden_origin").ConfigureAwait(false);
                return;
            }

            if (context.Request.ContentLength.HasValue &&
                context.Request.ContentLength.Value > _options.MaxRequestBodyBytes)
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status413PayloadTooLarge,
                    $"Request payload exceeds the maximum limit of {_options.MaxRequestBodyBytes} bytes.",
                    code: "payload_too_large").ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        // GET /health (unauthenticated)
        app.MapGet("/health", (HttpContext ctx) =>
        {
            return Results.Json(new
            {
                status = "ok",
                port = BoundPort,
                version = "1.0.0"
            });
        });

        // GET /v1/models (Bearer auth)
        app.MapGet("/v1/models", async (HttpContext ctx) =>
        {
            if (!LoopbackSecurityMiddleware.IsAuthorized(ctx.Request, _db))
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Invalid or missing Bearer API key.",
                    type: "authentication_error",
                    code: "invalid_api_key").ConfigureAwait(false);
                return;
            }

            var availableOnly = string.Equals(ctx.Request.Query["available"], "true", StringComparison.OrdinalIgnoreCase);
            var models = availableOnly
                ? _db.GetAvailableModels()
                : _db.GetModels(enabled: true);

            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var data = new List<object>();

            if (!availableOnly || models.Count > 0)
            {
                foreach (var virtualId in ChatCompletionService.VirtualRouterIds)
                {
                    data.Add(new
                    {
                        id = virtualId,
                        @object = "model",
                        created,
                        owned_by = "modelhub",
                        provider = "modelhub",
                        context_length = 128000,
                        supports_tools = true,
                        supports_vision = true,
                        is_free = true
                    });
                }
            }

            foreach (var m in models)
            {
                data.Add(new
                {
                    id = m.ModelId,
                    @object = "model",
                    created,
                    owned_by = m.Provider,
                    provider = m.Provider,
                    display_name = m.DisplayName,
                    context_length = m.ContextLength,
                    max_output = m.MaxOutput,
                    supports_tools = m.SupportsTools,
                    supports_vision = m.SupportsVision,
                    is_free = m.IsFree,
                    rank = m.Rank
                });
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(ctx.Response.Body, new
            {
                @object = "list",
                data
            }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
        });

        // POST /v1/chat/completions (Bearer auth, streaming + non-streaming)
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            if (!LoopbackSecurityMiddleware.IsAuthorized(ctx.Request, _db))
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Invalid or missing Bearer API key.",
                    type: "authentication_error",
                    code: "invalid_api_key").ConfigureAwait(false);
                return;
            }

            ChatRequest? chatRequest;
            try
            {
                chatRequest = await JsonSerializer.DeserializeAsync<ChatRequest>(
                    ctx.Request.Body,
                    JsonOptions,
                    ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    ctx,
                    StatusCodes.Status413PayloadTooLarge,
                    $"Request payload exceeds the maximum limit of {_options.MaxRequestBodyBytes} bytes.",
                    code: "payload_too_large").ConfigureAwait(false);
                return;
            }
            catch (JsonException ex)
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    $"Invalid JSON body: {ex.Message}",
                    code: "invalid_json").ConfigureAwait(false);
                return;
            }

            if (chatRequest is null ||
                (chatRequest.Messages.Count == 0 && string.IsNullOrWhiteSpace(chatRequest.Message)))
            {
                await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Request must contain a non-empty 'messages' array.",
                    code: "missing_messages").ConfigureAwait(false);
                return;
            }

            await _chatService.ExecuteAsync(ctx, chatRequest, ctx.RequestAborted).ConfigureAwait(false);
        });

        UiManagementEndpoints.Map(
            app,
            _db,
            _providers,
            _discovery,
            () => BoundPort,
            _uiSessionToken,
            _uiCallbacks);

        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;

        if (addresses is not null)
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    BoundPort = uri.Port;
                    break;
                }
            }
        }

        if (BoundPort <= 0)
        {
            BoundPort = _options.Port;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_app is not null)
        {
            await _app.StopAsync(ct).ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _chatService.DisposeAsync().ConfigureAwait(false);
    }
}
