using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Providers;

public sealed class NvidiaNimProvider : OpenAiCompatibleProviderBase
{
    public NvidiaNimProvider(HttpMessageHandler? handler = null)
        : base(handler, TimeSpan.FromSeconds(180))
    {
    }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "nvidia",
        Name = "NVIDIA NIM",
        BaseUrl = "https://integrate.api.nvidia.com/v1",
        GetApiKeyUrl = "https://build.nvidia.com/settings/api-keys",
        RequiredQuirks = new[] { "parallel_tool_calls_false", "180s_timeout", "validate_1_token_chat" }
    };

    public override Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return ExecuteKeyCheckAsync(async () =>
        {
            var url = $"{ResolveBaseUrl(c)}/chat/completions";
            var probePayload = new JsonObject
            {
                ["model"] = "meta/llama-3.1-8b-instruct",
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "user", ["content"] = "hi" }
                },
                ["max_tokens"] = 1
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(probePayload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            ApplyAuthHeaders(req, c);
            var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return resp;
            }

            // If the probe model is deprecated/rate-limited (e.g. 404/429), fall back to /models.
            resp.Dispose();
            var modelsUrl = $"{ResolveBaseUrl(c)}/models";
            using var modelsReq = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
            ApplyAuthHeaders(modelsReq, c);
            return await SendRawAsync(modelsReq, ct).ConfigureAwait(false);
        }, ct);
    }

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        base.TransformRequestPayload(payload, c, r);
        if (payload["tools"] is JsonArray tools && tools.Count > 0)
        {
            payload["parallel_tool_calls"] = false;
        }
    }
}
