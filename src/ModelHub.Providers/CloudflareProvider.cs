using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Providers;

public sealed partial class CloudflareProvider : OpenAiCompatibleProviderBase
{
    [GeneratedRegex(@"^[0-9a-fA-F]{32}$", RegexOptions.Compiled)]
    private static partial Regex Hex32Regex();

    public CloudflareProvider(HttpMessageHandler? handler = null)
        : base(handler, TimeSpan.FromSeconds(60))
    {
    }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "cloudflare",
        Name = "Cloudflare Workers AI",
        BaseUrl = "https://api.cloudflare.com/client/v4/accounts/{accountId}/ai/v1",
        GetApiKeyUrl = "https://dash.cloudflare.com",
        RequiresAccountId = true,
        RequiredQuirks = new[] { "32_hex_account_id", "flatten_array_content", "empty_string_tool_call_content", "60s_timeout" }
    };

    public static bool IsValidAccountId(string? accountId) =>
        !string.IsNullOrWhiteSpace(accountId) && Hex32Regex().IsMatch(accountId);

    protected override Uri ResolveBaseUrl(Credential c)
    {
        if (!IsValidAccountId(c.AccountId))
        {
            throw new ArgumentException("Cloudflare Account ID must be exactly 32 hex characters.", nameof(c));
        }
        return new Uri(Descriptor.BaseUrl.Replace("{accountId}", c.AccountId, StringComparison.Ordinal));
    }

    public override Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (!IsValidAccountId(c.AccountId))
        {
            return Task.FromResult(new KeyCheckResult
            {
                Status = KeyStatus.Invalid,
                ErrorMessage = "Cloudflare Account ID must be exactly 32 hex characters.",
                Descriptor = Descriptor
            });
        }

        return ExecuteKeyCheckAsync(async () =>
        {
            // 1. Try user token verify
            var userVerifyUrl = "https://api.cloudflare.com/client/v4/user/tokens/verify";
            using var req1 = new HttpRequestMessage(HttpMethod.Get, userVerifyUrl);
            ApplyAuthHeaders(req1, c);
            var resp1 = await SendRawAsync(req1, ct).ConfigureAwait(false);
            if (resp1.IsSuccessStatusCode || resp1.StatusCode == HttpStatusCode.Unauthorized)
            {
                return resp1;
            }
            resp1.Dispose();

            // 2. Fallback to account-scoped token verify
            var acctVerifyUrl = $"https://api.cloudflare.com/client/v4/accounts/{c.AccountId}/tokens/verify";
            using var req2 = new HttpRequestMessage(HttpMethod.Get, acctVerifyUrl);
            ApplyAuthHeaders(req2, c);
            return await SendRawAsync(req2, ct).ConfigureAwait(false);
        }, ct);
    }

    public override async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct)
    {
        if (!IsValidAccountId(c.AccountId))
        {
            throw new ArgumentException("Cloudflare Account ID must be exactly 32 hex characters.", nameof(c));
        }

        var url = $"https://api.cloudflare.com/client/v4/accounts/{c.AccountId}/ai/models/search";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuthHeaders(req, c);

        using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new ProviderHttpException(
                (int)resp.StatusCode,
                UpstreamErrorMapper.ClassifyHttpError((int)resp.StatusCode, body, resp.Headers),
                UpstreamErrorMapper.ExtractErrorMessage(body, resp.StatusCode));
        }

        return ParseCloudflareModels(body);
    }

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        base.TransformRequestPayload(payload, c, r);
        if (payload["messages"] is not JsonArray messages)
        {
            return;
        }

        foreach (var node in messages)
        {
            if (node is not JsonObject msg)
            {
                continue;
            }

            var role = msg["role"]?.GetValue<string>() ?? string.Empty;

            // Assistant tool-call messages: send "" instead of null content
            if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                msg["tool_calls"] is JsonArray &&
                (msg["content"] is null || msg["content"]!.GetValueKind() == JsonValueKind.Null))
            {
                msg["content"] = "";
                continue;
            }

            // Flatten array content to a string (except user messages with images)
            if (msg["content"] is JsonArray contentParts)
            {
                var hasImage = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) &&
                               ContainsImagePart(contentParts);

                if (!hasImage)
                {
                    var sb = new StringBuilder();
                    foreach (var part in contentParts)
                    {
                        if (part is JsonObject partObj &&
                            partObj["text"] is JsonValue textVal &&
                            textVal.TryGetValue<string>(out var text))
                        {
                            sb.Append(text);
                        }
                    }
                    msg["content"] = sb.ToString();
                }
            }
        }
    }

    private static bool ContainsImagePart(JsonArray parts)
    {
        foreach (var part in parts)
        {
            if (part is JsonObject obj &&
                obj["type"] is JsonValue typeVal &&
                typeVal.TryGetValue<string>(out var typeStr) &&
                typeStr.Contains("image", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private IReadOnlyList<ModelInfo> ParseCloudflareModels(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var list = new List<ModelInfo>();  // Changed from new List<ModelInfo>()
        if (!doc.RootElement.TryGetProperty("result", out var resultProp) || resultProp.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in resultProp.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var desc = item.TryGetProperty("description", out var dProp) ? dProp.GetString() : name;
            var taskName = item.TryGetProperty("task", out var tProp) &&
                           tProp.ValueKind == JsonValueKind.Object &&
                           tProp.TryGetProperty("name", out var tnProp)
                ? tnProp.GetString()
                : null;

            // Skip non-text-generation tasks at discovery time if tagged
            if (taskName is not null &&
                !taskName.Contains("Text Generation", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(new ModelInfo
            {
                Provider = Descriptor.Id,
                ModelId = name,
                DisplayName = name,
                ContextLength = 0,
                MaxOutputTokens = 0,
                SupportsTools = false,
                IsFree = false,
                Rank = 50
            });
        }

        return list.AsReadOnly();  // Return as IReadOnlyList but internally use List
    }
}