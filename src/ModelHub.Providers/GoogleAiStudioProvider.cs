using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Providers;

public sealed class GoogleAiStudioProvider : OpenAiCompatibleProviderBase
{
    public ThoughtSignatureCache ThoughtSignatures { get; }

    public GoogleAiStudioProvider(HttpMessageHandler? handler = null, ThoughtSignatureCache? cache = null)
        : base(handler, TimeSpan.FromSeconds(60))
    {
        ThoughtSignatures = cache ?? new ThoughtSignatureCache();
    }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "google",
        Name = "Google AI Studio",
        BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
        GetApiKeyUrl = "https://aistudio.google.com/apikey",
        RequiredQuirks = new[] { "thought_signature_cache", "strip_json_schema_keywords", "60s_timeout" }
    };

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        // 1. Strip unsupported JSON-Schema keywords from tool definitions
        if (payload["tools"] is JsonArray tools)
        {
            foreach (var toolNode in tools)
            {
                if (toolNode is JsonObject toolObj &&
                    toolObj["function"] is JsonObject fnObj &&
                    fnObj["parameters"] is JsonNode paramsNode)
                {
                    fnObj["parameters"] = JsonSchemaCleaner.StripUnsupportedKeywords(paramsNode);
                }
            }
        }

        // 2. Re-inject cached thought_signature into assistant tool_calls in history
        if (payload["messages"] is JsonArray messages)
        {
            foreach (var msgNode in messages)
            {
                if (msgNode is not JsonObject msgObj ||
                    !string.Equals(msgObj["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase) ||
                    msgObj["tool_calls"] is not JsonArray toolCalls)
                {
                    continue;
                }

                foreach (var tcNode in toolCalls)
                {
                    if (tcNode is not JsonObject tcObj)
                    {
                        continue;
                    }

                    var tcId = tcObj["id"]?.GetValue<string>();
                    var fnObj = tcObj["function"] as JsonObject;
                    var name = fnObj?["name"]?.GetValue<string>();
                    var args = fnObj?["arguments"]?.GetValue<string>();

                    var existingSig = tcObj["extra_content"]?["google"]?["thought_signature"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(existingSig))
                    {
                        ThoughtSignatures.Set(tcId, name, args, existingSig);
                        continue;
                    }

                    var cachedSig = ThoughtSignatures.TryGet(tcId, name, args);
                    var sigToInject = !string.IsNullOrEmpty(cachedSig)
                        ? cachedSig
                        : "skip_thought_signature_validator";

                    var extraContent = tcObj["extra_content"] as JsonObject ?? new JsonObject();
                    var googleObj = extraContent["google"] as JsonObject ?? new JsonObject();
                    googleObj["thought_signature"] = sigToInject;
                    extraContent["google"] = googleObj;
                    tcObj["extra_content"] = extraContent;
                }
            }
        }
    }

    public override async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);

        var openAiModels = await base.ListModelsAsync(c, ct).ConfigureAwait(false);
        var generateContentModels = await FetchGenerateContentModelNamesAsync(c, ct).ConfigureAwait(false);

        if (generateContentModels is null || generateContentModels.Count == 0)
        {
            return openAiModels;
        }

        var result = new List<ModelInfo>();
        foreach (var m in openAiModels)
        {
            if (generateContentModels.TryGetValue(m.ModelId, out var displayName) ||
                generateContentModels.TryGetValue($"models/{m.ModelId}", out displayName))
            {
                result.Add(m with
                {
                    DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : m.DisplayName,
                    IsFree = true
                });
            }
        }
        return result;
    }

    private async Task<Dictionary<string, string>?> FetchGenerateContentModelNamesAsync(Credential c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.PlaintextApiKey))
        {
            return null;
        }

        try
        {
            var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(c.PlaintextApiKey)}&pageSize=1000";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var supported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var displayName = item.TryGetProperty("displayName", out var dProp) ? dProp.GetString() : null;

                if (item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                    methods.ValueKind == JsonValueKind.Array)
                {
                    var supportsGenerate = false;
                    foreach (var m in methods.EnumerateArray())
                    {
                        if (m.ValueKind == JsonValueKind.String &&
                            string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsGenerate = true;
                            break;
                        }
                    }

                    if (supportsGenerate)
                    {
                        supported[name] = displayName ?? name;
                        if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                        {
                            var shortName = name["models/".Length..];
                            supported[shortName] = displayName ?? shortName;
                        }
                    }
                }
            }

            return supported;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public override async Task<UpstreamResponse> SendChatAsync(Credential c, ChatRequest r, CancellationToken ct)
    {
        var resp = await base.SendChatAsync(c, r, ct).ConfigureAwait(false);
        if (!resp.IsError && resp.ToolCalls is not null)
        {
            foreach (var tc in resp.ToolCalls)
            {
                if (!string.IsNullOrEmpty(tc.ThoughtSignature))
                {
                    ThoughtSignatures.Set(tc.Id, tc.Name, tc.Arguments, tc.ThoughtSignature);
                }
            }
        }
        return resp;
    }
}
