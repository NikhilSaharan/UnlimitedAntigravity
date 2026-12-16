using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using ModelHub.Core;

namespace ModelHub.Providers;

public sealed class GroqProvider : OpenAiCompatibleProviderBase
{
    public GroqProvider(HttpMessageHandler? handler = null) : base(handler) { }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "groq",
        Name = "Groq",
        BaseUrl = "https://api.groq.com/openai/v1",
        GetApiKeyUrl = "https://console.groq.com/keys",
        RequiredQuirks = new[] { "strip_reasoning_content" }
    };

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        base.TransformRequestPayload(payload, c, r);
        StripReasoningContentFromHistory(payload);
    }
}

public sealed class CerebrasProvider : OpenAiCompatibleProviderBase
{
    public CerebrasProvider(HttpMessageHandler? handler = null) : base(handler) { }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "cerebras",
        Name = "Cerebras",
        BaseUrl = "https://api.cerebras.ai/v1",
        GetApiKeyUrl = "https://cloud.cerebras.ai",
        RequiredQuirks = new[] { "strip_reasoning_content" }
    };

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        base.TransformRequestPayload(payload, c, r);
        StripReasoningContentFromHistory(payload);
    }
}

public sealed class MistralProvider : OpenAiCompatibleProviderBase
{
    public MistralProvider(HttpMessageHandler? handler = null) : base(handler) { }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "mistral",
        Name = "Mistral",
        BaseUrl = "https://api.mistral.ai/v1",
        GetApiKeyUrl = "https://console.mistral.ai/api-keys/",
        RequiredQuirks = new[] { "strip_reasoning_content" }
    };

    protected override void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        base.TransformRequestPayload(payload, c, r);
        StripReasoningContentFromHistory(payload);
    }
}

public sealed class VercelAiGatewayProvider : OpenAiCompatibleProviderBase
{
    public VercelAiGatewayProvider(HttpMessageHandler? handler = null) : base(handler) { }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "vercel",
        Name = "Vercel AI Gateway",
        BaseUrl = "https://ai-gateway.vercel.sh/v1",
        GetApiKeyUrl = "https://vercel.com/ai-gateway"
    };

    public override Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return ExecuteKeyCheckAsync(async () =>
        {
            var url = $"{ResolveBaseUrl(c)}/credits";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeaders(req, c);
            return await SendRawAsync(req, ct).ConfigureAwait(false);
        }, ct);
    }

    public override async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);

        var freeOnly = await HasZeroBalanceAsync(c, ct).ConfigureAwait(false);
        var models = await base.ListModelsAsync(c, ct).ConfigureAwait(false);
        return freeOnly ? models.Where(m => m.IsFree).ToList() : models;
    }

    private async Task<bool> HasZeroBalanceAsync(Credential c, CancellationToken ct)
    {
        try
        {
            var url = $"{ResolveBaseUrl(c)}/credits";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeaders(req, c);
            using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("balance", out var balProp))
            {
                if (balProp.ValueKind == JsonValueKind.Number && balProp.TryGetDecimal(out var num))
                {
                    return num <= 0m;
                }
                if (balProp.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(balProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed <= 0m;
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

public sealed class HuggingFaceProvider : OpenAiCompatibleProviderBase
{
    public HuggingFaceProvider(HttpMessageHandler? handler = null) : base(handler) { }

    public override ProviderDescriptor Descriptor { get; } = new()
    {
        Id = "huggingface",
        Name = "Hugging Face",
        BaseUrl = "https://router.huggingface.co/v1",
        GetApiKeyUrl = "https://huggingface.co/settings/tokens"
    };

    public override Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return ExecuteKeyCheckAsync(async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://huggingface.co/api/whoami-v2");
            ApplyAuthHeaders(req, c);
            return await SendRawAsync(req, ct).ConfigureAwait(false);
        }, ct);
    }
}

public sealed class ProviderRegistry
{
    private readonly Dictionary<string, ILlmProvider> _providers;

    public ProviderRegistry(IEnumerable<ILlmProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = new Dictionary<string, ILlmProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers)
        {
            _providers[p.Descriptor.Id] = p;
        }
    }

    public static ProviderRegistry CreateDefault(HttpMessageHandler? handler = null) =>
        new(new ILlmProvider[]
        {
            new OpenRouterProvider(handler),
            new GoogleAiStudioProvider(handler),
            new GroqProvider(handler),
            new CloudflareProvider(handler),
            new NvidiaNimProvider(handler),
            new CerebrasProvider(handler),
            new MistralProvider(handler),
            new VercelAiGatewayProvider(handler),
            new HuggingFaceProvider(handler)
        });

    public IReadOnlyCollection<ILlmProvider> All => _providers.Values;

    public ILlmProvider? Get(string id) =>
        _providers.TryGetValue(id, out var provider) ? provider : null;
}
