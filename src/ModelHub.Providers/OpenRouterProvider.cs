using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Providers;

public sealed class OpenRouterProvider : OpenAiCompatibleProviderBase
{
    public OpenRouterProvider(HttpMessageHandler? handler = null) : base(handler)
    {
    }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "openrouter",
        Name = "OpenRouter",
        BaseUrl = "https://openrouter.ai/api/v1",
        GetApiKeyUrl = "https://openrouter.ai/keys",
        RequiredQuirks = new[] { "HTTP-Referer", "X-Title: ModelHub" }
    };

    protected override void ApplyCustomHeaders(HttpRequestMessage req, Credential c)
    {
        req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://modelhub.local");
        req.Headers.TryAddWithoutValidation("X-Title", "ModelHub");
        req.Headers.TryAddWithoutValidation("User-Agent", "ModelHub/1.0");
    }

    public override Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return ExecuteKeyCheckAsync(async () =>
        {
            var url = $"{ResolveBaseUrl(c)}/key";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeaders(req, c);
            ApplyCustomHeaders(req, c);
            return await SendRawAsync(req, ct).ConfigureAwait(false);
        }, ct);
    }

    public override async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);

        var freeTierOnly = await IsFreeTierKeyAsync(c, ct).ConfigureAwait(false);
        var models = await base.ListModelsAsync(c, ct).ConfigureAwait(false);

        if (!freeTierOnly)
        {
            return models;
        }

        return models.Where(m => m.IsFree).ToList();
    }

    private async Task<bool> IsFreeTierKeyAsync(Credential c, CancellationToken ct)
    {
        try
        {
            var url = $"{ResolveBaseUrl(c)}/key";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeaders(req, c);
            ApplyCustomHeaders(req, c);

            using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (data.TryGetProperty("is_free_tier", out var freeProp) &&
                freeProp.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (data.TryGetProperty("limit_remaining", out var remProp) &&
                remProp.ValueKind == JsonValueKind.Number &&
                remProp.TryGetDecimal(out var remaining) &&
                remaining <= 0m)
            {
                return true;
            }

            // Also check account-level /credits balance in case the key has no per-key limit
            // but the account has $0 remaining credits.
            var creditsUrl = $"{ResolveBaseUrl(c)}/credits";
            using var creditsReq = new HttpRequestMessage(HttpMethod.Get, creditsUrl);
            ApplyAuthHeaders(creditsReq, c);
            ApplyCustomHeaders(creditsReq, c);
            using var creditsResp = await SendRawAsync(creditsReq, ct).ConfigureAwait(false);
            if (creditsResp.IsSuccessStatusCode)
            {
                var creditsBody = await creditsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var creditsDoc = JsonDocument.Parse(creditsBody);
                if (creditsDoc.RootElement.TryGetProperty("data", out var cData) &&
                    cData.ValueKind == JsonValueKind.Object &&
                    cData.TryGetProperty("total_credits", out var tcProp) &&
                    cData.TryGetProperty("total_usage", out var tuProp) &&
                    tcProp.ValueKind == JsonValueKind.Number &&
                    tuProp.ValueKind == JsonValueKind.Number &&
                    tcProp.TryGetDecimal(out var totalCredits) &&
                    tuProp.TryGetDecimal(out var totalUsage) &&
                    (totalCredits - totalUsage) <= 0m)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}