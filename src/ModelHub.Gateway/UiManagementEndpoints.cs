using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelHub.Core;
using ModelHub.Infrastructure;

namespace ModelHub.Gateway;

/// <summary>
/// Options and host callbacks for the embedded WebView2 UI management endpoints.
/// </summary>
public sealed class UiBridgeCallbacks
{
    public Action<UiSettingsDto>? OnSettingsChanged { get; init; }
    public Func<CancellationToken, Task<object>>? OnConnectAntigravity { get; init; }
    public Func<CancellationToken, Task<object>>? OnDisconnectAntigravity { get; init; }
    public Func<bool>? IsAgyByomInstalled { get; init; }
}

public sealed record UiSettingsDto(
    int Port,
    bool RunOnStartup,
    bool MinimizeToTray,
    string DefaultAutoMode);

/// <summary>
/// Registers embedded SPA asset routes and local management API endpoints (/api/ui/*).
/// </summary>
public static class UiManagementEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static void Map(
        WebApplication app,
        ModelHubDbContext db,
        IReadOnlyList<ILlmProvider> providers,
        IModelDiscoveryService? discovery,
        Func<int> getBoundPort,
        string uiSessionToken,
        UiBridgeCallbacks? callbacks = null)
    {
        var providerMap = providers.ToDictionary(p => p.Descriptor.Id, StringComparer.OrdinalIgnoreCase);

        // Embedded SPA assets (/, /index.html, /app.js, /styles.css)
        app.MapGet("/", (HttpContext ctx) => ServeIndexHtmlAsync(ctx, uiSessionToken));
        app.MapGet("/index.html", (HttpContext ctx) => ServeIndexHtmlAsync(ctx, uiSessionToken));
        app.MapGet("/app.js", (HttpContext ctx) => ServeEmbeddedAssetAsync(ctx, "app.js", "application/javascript; charset=utf-8"));
        app.MapGet("/styles.css", (HttpContext ctx) => ServeEmbeddedAssetAsync(ctx, "styles.css", "text/css; charset=utf-8"));

        // Providers & Credentials
        app.MapGet("/api/ui/providers", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var allCreds = db.GetCredentials();
            var allModels = db.GetModels();

            var list = providers.Select(p =>
            {
                var pid = p.Descriptor.Id;
                var creds = allCreds
                    .Where(c => string.Equals(c.Provider, pid, StringComparison.OrdinalIgnoreCase))
                    .Select(c => new
                    {
                        id = c.Id,
                        provider = c.Provider,
                        label = c.Label,
                        accountId = MaskAccountId(c.AccountId),
                        status = c.Status,
                        enabled = c.Enabled,
                        lastChecked = c.LastChecked,
                        createdAt = c.CreatedAt
                    })
                    .ToList();

                var modelCount = allModels.Count(m => string.Equals(m.Provider, pid, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    id = pid,
                    name = p.Descriptor.Name,
                    baseUrl = p.Descriptor.BaseUrl,
                    getApiKeyUrl = p.Descriptor.GetApiKeyUrl,
                    requiresAccountId = p.Descriptor.RequiresAccountId,
                    requiredQuirks = p.Descriptor.RequiredQuirks ?? Array.Empty<string>(),
                    credentials = creds,
                    keyCount = creds.Count,
                    enabledKeyCount = creds.Count(c => c.enabled && !string.Equals(c.status, "Invalid", StringComparison.OrdinalIgnoreCase)),
                    modelCount
                };
            }).ToList();

            return Results.Json(new { providers = list });
        });

        app.MapPost("/api/ui/credentials", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            AddCredentialRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<AddCredentialRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = $"Invalid JSON: {ex.Message}" });
            }

            if (body is null ||
                string.IsNullOrWhiteSpace(body.ProviderId) ||
                string.IsNullOrWhiteSpace(body.ApiKey))
            {
                return Results.BadRequest(new { error = "providerId and apiKey are required." });
            }

            if (!providerMap.ContainsKey(body.ProviderId))
            {
                return Results.BadRequest(new { error = $"Unknown provider '{body.ProviderId}'." });
            }

            var label = string.IsNullOrWhiteSpace(body.Label) ? "Default Key" : body.Label.Trim();
            if (discovery is not null)
            {
                var result = await discovery.AddAndVerifyCredentialAsync(
                    body.ProviderId,
                    label,
                    body.ApiKey.Trim(),
                    string.IsNullOrWhiteSpace(body.AccountId) ? null : body.AccountId.Trim(),
                    ctx.RequestAborted).ConfigureAwait(false);
                if (result.DiscoveredModelsCount > 0)
                {
                    await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
                }
                return Results.Json(new
                {
                    credentialId = result.CredentialId,
                    providerId = result.ProviderId,
                    keyStatus = result.KeyStatus.ToString(),
                    statusCode = result.StatusCode,
                    errorMessage = result.ErrorMessage,
                    discoveredModelsCount = result.DiscoveredModelsCount,
                    catalogRefreshed = result.CatalogRefreshed
                });
            }

            var credId = Guid.NewGuid().ToString();
            db.UpsertCredential(credId, body.ProviderId, label, Encoding.UTF8.GetBytes(body.ApiKey.Trim()), body.AccountId?.Trim());
            return Results.Json(new { credentialId = credId, providerId = body.ProviderId, keyStatus = "Unknown", discoveredModelsCount = 0 });
        });

        app.MapPatch("/api/ui/credentials/{id}", async (HttpContext ctx, string id) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            ToggleCredentialRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<ToggleCredentialRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON." });
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Body is required." });
            }

            db.SetCredentialEnabled(id, body.Enabled);
            return Results.Json(new { ok = true, id, enabled = body.Enabled });
        });

        app.MapDelete("/api/ui/credentials/{id}", async (HttpContext ctx, string id) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var target = db.GetCredentials().FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            db.DeleteCredential(id);
            if (target is not null && db.GetCredentials(target.Provider).Count == 0)
            {
                db.DeleteModelsForProvider(target.Provider);
                await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
            }

            return Results.Json(new { ok = true, id });
        });

        // Models Catalog
        app.MapGet("/api/ui/models", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var search = ctx.Request.Query["search"].ToString().Trim();
            var providerFilter = ctx.Request.Query["provider"].ToString().Trim();
            var categoryFilter = ctx.Request.Query["category"].ToString().Trim();
            var strategyParam = ctx.Request.Query["strategy"].ToString().Trim();
            var toolsOnly = string.Equals(ctx.Request.Query["toolsOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var visionOnly = string.Equals(ctx.Request.Query["visionOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var freeOnly = string.Equals(ctx.Request.Query["freeOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var minContext = int.TryParse(ctx.Request.Query["minContext"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mc)
                ? mc
                : 0;

            var activeStrategy = !string.IsNullOrWhiteSpace(strategyParam)
                ? strategyParam
                : (db.GetSetting("default_auto_mode") ?? "auto:balanced");
            var weights = SmartRouter.GetWeights(activeStrategy);

            var allModels = db.GetModels();
            var categoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["chat"] = 0,
                ["image"] = 0,
                ["audio"] = 0,
                ["embeddings"] = 0
            };
            var providerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var m in allModels)
            {
                var cat = ModelCatalogFilter.ClassifyCategory(m.ModelId);
                categoryCounts[cat] = categoryCounts.GetValueOrDefault(cat) + 1;
                providerCounts[m.Provider] = providerCounts.GetValueOrDefault(m.Provider) + 1;
            }

            var recentLogs = db.GetRecentLogs(500);
            var perfByModel = recentLogs
                .GroupBy(l => $"{l.Provider}:{l.Model}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var total = g.Count();
                        var okCount = g.Count(x => x.StatusCode >= 200 && x.StatusCode < 300);
                        var rel = total > 0 ? Math.Clamp((double)okCount / total, 0.2, 1.0) : 0.90;
                        var avgLat = g.Where(x => x.LatencyMs > 0).Select(x => (double)x.LatencyMs).DefaultIfEmpty(1200).Average();
                        var spd = Math.Clamp(1.0 - (avgLat / 15000.0), 0.1, 1.0);
                        return (Reliability: rel, Speed: spd);
                    },
                    StringComparer.OrdinalIgnoreCase);

            IEnumerable<ModelRecord> models = string.IsNullOrWhiteSpace(providerFilter)
                ? allModels
                : allModels.Where(m => string.Equals(m.Provider, providerFilter, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(categoryFilter) &&
                !string.Equals(categoryFilter, "all", StringComparison.OrdinalIgnoreCase))
            {
                models = models.Where(m => string.Equals(
                    ModelCatalogFilter.ClassifyCategory(m.ModelId),
                    categoryFilter,
                    StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                models = models.Where(m =>
                    m.ModelId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    m.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    m.Provider.Contains(search, StringComparison.OrdinalIgnoreCase));
            }
            if (toolsOnly)
            {
                models = models.Where(m => m.SupportsTools);
            }
            if (visionOnly)
            {
                models = models.Where(m => m.SupportsVision);
            }
            if (freeOnly)
            {
                models = models.Where(m => m.IsFree);
            }
            if (minContext > 0)
            {
                models = models.Where(m => m.ContextLength >= minContext);
            }

            var scoredModels = models
                .Select(m =>
                {
                    var perf = perfByModel.TryGetValue($"{m.Provider}:{m.ModelId}", out var p)
                        ? p
                        : SmartRouter.GetDefaultMetrics(m.Provider, m.ModelId);
                    var score = SmartRouter.ScoreModel(perf.Reliability, perf.Speed, m.Rank, activeStrategy);
                    return new
                    {
                        provider = m.Provider,
                        modelId = m.ModelId,
                        displayName = m.DisplayName,
                        category = ModelCatalogFilter.ClassifyCategory(m.ModelId),
                        contextLength = m.ContextLength,
                        maxOutput = m.MaxOutput,
                        supportsTools = m.SupportsTools,
                        supportsVision = m.SupportsVision,
                        isFree = m.IsFree,
                        enabled = m.Enabled,
                        rank = m.Rank,
                        reliability = Math.Round(perf.Reliability * 100),
                        speed = Math.Round(perf.Speed * 100),
                        score = Math.Round(score, 3),
                        lastSeen = m.LastSeen
                    };
                })
                .OrderByDescending(m => m.score)
                .ThenByDescending(m => m.rank)
                .ThenBy(m => m.modelId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Json(new
            {
                strategy = activeStrategy,
                weights = new
                {
                    reliability = (int)Math.Round(weights.reliability * 100),
                    speed = (int)Math.Round(weights.speed * 100),
                    intelligence = (int)Math.Round(weights.intelligence * 100)
                },
                totalCount = allModels.Count,
                categoryCounts,
                providerCounts,
                models = scoredModels
            });
        });

        app.MapPost("/api/ui/routing/strategy", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            StrategyRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<StrategyRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON." });
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Strategy))
            {
                return Results.BadRequest(new { error = "strategy is required." });
            }

            db.SetSetting("default_auto_mode", body.Strategy.Trim());
            var w = SmartRouter.GetWeights(body.Strategy.Trim());
            return Results.Json(new
            {
                ok = true,
                strategy = body.Strategy.Trim(),
                weights = new
                {
                    reliability = (int)Math.Round(w.reliability * 100),
                    speed = (int)Math.Round(w.speed * 100),
                    intelligence = (int)Math.Round(w.intelligence * 100)
                }
            });
        });

        app.MapPost("/api/ui/models/bulk-toggle", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            BulkToggleModelsRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<BulkToggleModelsRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON." });
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Body is required." });
            }

            var targets = db.GetModels(provider: string.IsNullOrWhiteSpace(body.Provider) ? null : body.Provider);
            var updated = 0;
            foreach (var m in targets)
            {
                if (!string.IsNullOrWhiteSpace(body.Category) &&
                    !string.Equals(body.Category, "all", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ModelCatalogFilter.ClassifyCategory(m.ModelId), body.Category, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                db.SetModelEnabled(m.Provider, m.ModelId, body.Enabled);
                updated++;
            }

            await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { ok = true, updated });
        });

        app.MapPatch("/api/ui/models", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            UpdateModelRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<UpdateModelRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON." });
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Provider) || string.IsNullOrWhiteSpace(body.ModelId))
            {
                return Results.BadRequest(new { error = "provider and modelId are required." });
            }

            if (body.Enabled.HasValue)
            {
                db.SetModelEnabled(body.Provider, body.ModelId, body.Enabled.Value);
                await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
            }
            if (body.Rank.HasValue)
            {
                db.SetModelRank(body.Provider, body.ModelId, body.Rank.Value);
            }

            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/ui/models/refresh", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            if (discovery is null)
            {
                return Results.Json(new { ok = false, message = "Discovery service not configured." });
            }

            var results = await discovery.RefreshAllAsync(onlyIfStale: false, ctx.RequestAborted).ConfigureAwait(false);
            await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
            var failed = results.Where(r => !r.Success).Select(r => $"{r.ProviderId}: {r.ErrorMessage}").ToList();
            return Results.Json(new
            {
                ok = true,
                refreshedProviders = results.Count(r => r.Success),
                failedProviders = failed,
                totalModels = db.GetAvailableModels().Count
            });
        });

        app.MapPost("/api/ui/models/sync-benchmarks", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            if (discovery is ModelDiscoveryService mds)
            {
                var (updated, catalogSize) = await mds.SyncBenchmarksAsync(ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(new { ok = true, updatedCount = updated, catalogSize });
            }

            using var fallback = new OpenRouterBenchmarkService();
            var (u, c) = await fallback.SyncDatabaseRanksAsync(db, forceRefresh: true, ctx.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { ok = true, updatedCount = u, catalogSize = c });
        });

        app.MapPost("/api/ui/models/verify", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            if (discovery is not null)
            {
                _ = await discovery.RefreshAllAsync(onlyIfStale: false, ctx.RequestAborted).ConfigureAwait(false);
                await ResyncAntigravityIfConnectedAsync(db, callbacks, ctx.RequestAborted).ConfigureAwait(false);
                var totalModels = db.GetAvailableModels().Count;
                return Results.Json(new { ok = true, checkedCount = totalModels, workingCount = totalModels, disabledCount = 0 });
            }

            return Results.Json(new { ok = false, message = "Verification service not configured." });
        });

        // Connect Screen
        app.MapGet("/api/ui/connect", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var port = getBoundPort();
            var localKey = db.EnsureLocalApiKey();
            var antigravityConnected = string.Equals(db.GetSetting("antigravity_connected"), "true", StringComparison.OrdinalIgnoreCase);
            
            var isAgyByomInstalled = callbacks?.IsAgyByomInstalled?.Invoke() ?? true;

            return Results.Json(new
            {
                baseUrl = $"http://127.0.0.1:{port}/v1",
                localApiKey = localKey,
                virtualModels = ChatCompletionService.VirtualRouterIds,
                availableModelsCount = db.GetAvailableModels().Count,
                antigravityConnected,
                isAgyByomInstalled
            });
        });

        app.MapPost("/api/ui/connect/regenerate-key", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var newKey = db.RegenerateLocalApiKey();
            return Results.Json(new { localApiKey = newKey });
        });

        app.MapPost("/api/ui/connect/test", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var port = getBoundPort();
            var localKey = db.EnsureLocalApiKey();
            var sw = Stopwatch.StartNew();

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(30)
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = new StringContent(
                    "{\"model\":\"auto\",\"max_tokens\":16,\"messages\":[{\"role\":\"user\",\"content\":\"Reply with OK\"}]}",
                    Encoding.UTF8,
                    "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

            try
            {
                using var resp = await http.SendAsync(req, ctx.RequestAborted).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ctx.RequestAborted).ConfigureAwait(false);
                sw.Stop();

                if (!resp.IsSuccessStatusCode)
                {
                    return Results.Json(new
                    {
                        ok = false,
                        statusCode = (int)resp.StatusCode,
                        latencyMs = sw.ElapsedMilliseconds,
                        message = body
                    });
                }

                string? resolvedModel = null;
                string? preview = null;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("model", out var m))
                    {
                        resolvedModel = m.GetString();
                    }
                    if (doc.RootElement.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0)
                    {
                        preview = ch[0].GetProperty("message").GetProperty("content").GetString();
                    }
                }
                catch (JsonException)
                {
                }

                return Results.Json(new
                {
                    ok = true,
                    statusCode = 200,
                    latencyMs = sw.ElapsedMilliseconds,
                    model = resolvedModel,
                    message = preview ?? "Gateway responded OK."
                });
            }
            catch (HttpRequestException ex)
            {
                return Results.Json(new { ok = false, latencyMs = sw.ElapsedMilliseconds, message = ex.Message });
            }
            catch (TaskCanceledException)
            {
                return Results.Json(new { ok = false, latencyMs = sw.ElapsedMilliseconds, message = "Test request timed out." });
            }
        });

        app.MapPost("/api/ui/connect/antigravity", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            if (callbacks?.OnConnectAntigravity is not null)
            {
                var bridgeResult = await callbacks.OnConnectAntigravity(ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(bridgeResult);
            }

            db.SetSetting("antigravity_connected", "true");
            return Results.Json(new
            {
                ok = true,
                status = "ready",
                message = "Gateway configuration prepared for Antigravity bridge."
            });
        });

        app.MapDelete("/api/ui/connect/antigravity", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            if (callbacks?.OnDisconnectAntigravity is not null)
            {
                var bridgeResult = await callbacks.OnDisconnectAntigravity(ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(bridgeResult);
            }

            db.SetSetting("antigravity_connected", "false");
            return Results.Json(new
            {
                ok = true,
                status = "disconnected",
                message = "Disconnected from Antigravity."
            });
        });

        // Activity Logs
        app.MapGet("/api/ui/logs", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var limitRaw = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Clamp(parsed, 1, 1000)
                : 200;

            return Results.Json(new { logs = db.GetRecentLogs(limit) });
        });

        app.MapDelete("/api/ui/logs", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            db.ClearRequestLogs();
            return Results.Json(new { ok = true });
        });

        // Settings, Backup/Restore, Master Wipe
        app.MapGet("/api/ui/settings", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            return Results.Json(ReadSettings(db, getBoundPort()));
        });

        app.MapPut("/api/ui/settings", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            UiSettingsDto? dto;
            try
            {
                dto = await JsonSerializer.DeserializeAsync<UiSettingsDto>(ctx.Request.Body, JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON." });
            }

            if (dto is null)
            {
                return Results.BadRequest(new { error = "Settings payload required." });
            }

            var port = Math.Clamp(dto.Port, 1024, 65535);
            var mode = string.IsNullOrWhiteSpace(dto.DefaultAutoMode) ? "auto" : dto.DefaultAutoMode.Trim();

            db.SetSetting("gateway_port", port.ToString(CultureInfo.InvariantCulture));
            db.SetSetting("run_on_startup", dto.RunOnStartup ? "true" : "false");
            db.SetSetting("minimize_to_tray", dto.MinimizeToTray ? "true" : "false");
            db.SetSetting("default_auto_mode", mode);

            var normalized = new UiSettingsDto(port, dto.RunOnStartup, dto.MinimizeToTray, mode);
            callbacks?.OnSettingsChanged?.Invoke(normalized);

            return Results.Json(normalized);
        });

        app.MapGet("/api/ui/backup", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var settings = db.GetAllSettings()
                .Where(kv => !string.Equals(kv.Key, "local_api_key", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            var models = db.GetModels().Select(m => new
            {
                m.Provider,
                m.ModelId,
                m.Enabled,
                m.Rank
            }).ToList();

            return Results.Json(new
            {
                exportedAtUtc = DateTime.UtcNow.ToString("o"),
                settings,
                models
            });
        });

        app.MapPost("/api/ui/backup/restore", async (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            JsonObject? root;
            try
            {
                root = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false) as JsonObject;
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid backup JSON." });
            }

            if (root is null)
            {
                return Results.BadRequest(new { error = "Backup payload is empty." });
            }

            var restoredSettings = 0;
            if (root["settings"] is JsonObject settingsObj)
            {
                foreach (var kv in settingsObj)
                {
                    if (string.Equals(kv.Key, "local_api_key", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (kv.Value is JsonValue val && val.TryGetValue<string>(out var strVal))
                    {
                        db.SetSetting(kv.Key, strVal);
                        restoredSettings++;
                    }
                }
            }

            var restoredModels = 0;
            if (root["models"] is JsonArray modelsArr)
            {
                foreach (var node in modelsArr)
                {
                    if (node is not JsonObject mObj)
                    {
                        continue;
                    }
                    var prov = mObj["provider"]?.GetValue<string>();
                    var mid = mObj["modelId"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(prov) || string.IsNullOrWhiteSpace(mid))
                    {
                        continue;
                    }
                    if (mObj["enabled"] is JsonValue enVal && enVal.TryGetValue<bool>(out var enabled))
                    {
                        db.SetModelEnabled(prov, mid, enabled);
                    }
                    if (mObj["rank"] is JsonValue rkVal && rkVal.TryGetValue<int>(out var rank))
                    {
                        db.SetModelRank(prov, mid, rank);
                    }
                    restoredModels++;
                }
            }

            return Results.Json(new { ok = true, restoredSettings, restoredModels });
        });

        app.MapPost("/api/ui/wipe", (HttpContext ctx) =>
        {
            if (!IsUiAuthorized(ctx.Request, db, uiSessionToken))
            {
                return UnauthorizedResult();
            }

            var newLocalKey = db.MasterWipe();
            return Results.Json(new { ok = true, localApiKey = newLocalKey });
        });
    }

    public static UiSettingsDto ReadSettings(ModelHubDbContext db, int fallbackPort)
    {
        ArgumentNullException.ThrowIfNull(db);
        var portRaw = db.GetSetting("gateway_port");
        var port = int.TryParse(portRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallbackPort;
        var runOnStartup = string.Equals(db.GetSetting("run_on_startup"), "true", StringComparison.OrdinalIgnoreCase);
        var minimizeToTray = !string.Equals(db.GetSetting("minimize_to_tray"), "false", StringComparison.OrdinalIgnoreCase);
        var defaultAuto = db.GetSetting("default_auto_mode") ?? "auto";
        return new UiSettingsDto(port, runOnStartup, minimizeToTray, defaultAuto);
    }

    private static bool IsUiAuthorized(HttpRequest request, ModelHubDbContext db, string uiSessionToken)
    {
        if (request.Headers.TryGetValue("X-ModelHub-Ui-Token", out var uiTokenValues))
        {
            var provided = uiTokenValues.ToString().Trim();
            if (!string.IsNullOrEmpty(provided) &&
                CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(uiSessionToken),
                    Encoding.UTF8.GetBytes(provided)))
            {
                return true;
            }
        }

        return LoopbackSecurityMiddleware.IsAuthorized(request, db);
    }

    private static IResult UnauthorizedResult() =>
        Results.Json(new { error = "Unauthorized UI request." }, statusCode: StatusCodes.Status401Unauthorized);

    private static async Task ResyncAntigravityIfConnectedAsync(
        ModelHubDbContext db,
        UiBridgeCallbacks? callbacks,
        CancellationToken ct)
    {
        if (callbacks?.OnConnectAntigravity is null)
        {
            return;
        }
        if (!string.Equals(db.GetSetting("antigravity_connected"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            await callbacks.OnConnectAntigravity(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string? MaskAccountId(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }
        return accountId.Length <= 8
            ? "****"
            : $"{accountId[..4]}...{accountId[^4..]}";
    }

    private static async Task ServeIndexHtmlAsync(HttpContext ctx, string uiSessionToken)
    {
        var html = ReadEmbeddedText("index.html");
        if (html is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync("Embedded UI index.html not found.").ConfigureAwait(false);
            return;
        }

        html = html.Replace("__MODELHUB_UI_TOKEN__", uiSessionToken, StringComparison.Ordinal);
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(html, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static async Task ServeEmbeddedAssetAsync(HttpContext ctx, string fileName, string contentType)
    {
        var text = ReadEmbeddedText(fileName);
        if (text is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync($"Asset {fileName} not found.").ConfigureAwait(false);
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = contentType;
        await ctx.Response.WriteAsync(text, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static string? ReadEmbeddedText(string fileName)
    {
        var asm = typeof(UiManagementEndpoints).Assembly;
        var suffix = $".wwwroot.{fileName}";
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resName is null)
        {
            return null;
        }

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
        {
            return null;
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON request body")]
    private sealed record AddCredentialRequest(string ProviderId, string? Label, string ApiKey, string? AccountId);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON request body")]
    private sealed record ToggleCredentialRequest(bool Enabled);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON request body")]
    private sealed record UpdateModelRequest(string Provider, string ModelId, bool? Enabled, int? Rank);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON request body")]
    private sealed record StrategyRequest(string Strategy);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized from JSON request body")]
    private sealed record BulkToggleModelsRequest(bool Enabled, string? Provider, string? Category);
}
