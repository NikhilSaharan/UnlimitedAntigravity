using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class FakeUpstreamHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _handler;
    private readonly object _lock = new();
    public List<(HttpMethod Method, Uri Uri, HttpRequestMessage Request, string? Body)> Captured { get; } = new();

    public FakeUpstreamHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        _handler = handler;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        lock (_lock)
        {
            Captured.Add((request.Method, request.RequestUri!, request, body));
        }
        return _handler(request, body);
    }
}

public class ProviderContractTests
{
    private static Credential DummyCred(string provider, string? accountId = null) => new()
    {
        Provider = provider,
        Label = "fake-test",
        PlaintextApiKey = "test-fake-token-not-real",
        AccountId = accountId
    };

    [Theory]
    [InlineData("openrouter", "https://openrouter.ai/api/v1/key")]
    [InlineData("google", "https://generativelanguage.googleapis.com/v1beta/openai/models")]
    [InlineData("groq", "https://api.groq.com/openai/v1/models")]
    [InlineData("cerebras", "https://api.cerebras.ai/v1/models")]
    [InlineData("mistral", "https://api.mistral.ai/v1/models")]
    [InlineData("vercel", "https://ai-gateway.vercel.sh/v1/credits")]
    [InlineData("huggingface", "https://huggingface.co/api/whoami-v2")]
    public async Task ValidateKey_HitsExpectedEndpoint_ReturnsValidOn200(string providerId, string expectedUrl)
    {
        var handler = new FakeUpstreamHandler((req, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            });

        var registry = ProviderRegistry.CreateDefault(handler);
        var provider = registry.Get(providerId)!;

        var result = await provider.ValidateKeyAsync(DummyCred(providerId), CancellationToken.None);

        Assert.Equal(KeyStatus.Valid, result.Status);
        Assert.Single(handler.Captured);
        Assert.Equal(expectedUrl, handler.Captured[0].Uri.ToString());
    }

    [Fact]
    public async Task ValidateKey_Nvidia_UsesOneTokenChatCompletion()
    {
        var handler = new FakeUpstreamHandler((req, body) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"1\",\"choices\":[{\"message\":{\"content\":\"hi\"}}]}", Encoding.UTF8, "application/json")
            });

        var provider = new NvidiaNimProvider(handler);
        var result = await provider.ValidateKeyAsync(DummyCred("nvidia"), CancellationToken.None);

        Assert.Equal(KeyStatus.Valid, result.Status);
        Assert.Equal(HttpMethod.Post, handler.Captured[0].Method);
        Assert.Equal("https://integrate.api.nvidia.com/v1/chat/completions", handler.Captured[0].Uri.ToString());
        Assert.Contains("\"max_tokens\":1", handler.Captured[0].Body);
    }

    [Fact]
    public async Task ValidateKey_Cloudflare_Checks32HexAccountIdAndVerifiesToken()
    {
        var provider = new CloudflareProvider(new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)));
        var badResult = await provider.ValidateKeyAsync(DummyCred("cloudflare", "not-hex"), CancellationToken.None);
        Assert.Equal(KeyStatus.Invalid, badResult.Status);

        var validAccountId = "0123456789abcdef0123456789abcdef";
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/user/tokens/verify"))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json")
            };
        });

        var cf = new CloudflareProvider(handler);
        var okResult = await cf.ValidateKeyAsync(DummyCred("cloudflare", validAccountId), CancellationToken.None);

        Assert.Equal(KeyStatus.Valid, okResult.Status);
        Assert.Equal(2, handler.Captured.Count);
        Assert.Equal($"https://api.cloudflare.com/client/v4/accounts/{validAccountId}/tokens/verify", handler.Captured[1].Uri.ToString());
    }

    [Fact]
    public async Task ValidateKey_401MarksInvalid_NetworkErrorMarksUnknown()
    {
        var h401 = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid_api_key\"}}", Encoding.UTF8, "application/json")
        });
        var p401 = new GroqProvider(h401);
        var r401 = await p401.ValidateKeyAsync(DummyCred("groq"), CancellationToken.None);
        Assert.Equal(KeyStatus.Invalid, r401.Status);

        var hNet = new FakeUpstreamHandler((_, _) => throw new HttpRequestException("DNS failure"));
        var pNet = new GroqProvider(hNet);
        var rNet = await pNet.ValidateKeyAsync(DummyCred("groq"), CancellationToken.None);
        Assert.Equal(KeyStatus.Unknown, rNet.Status);
    }

    [Fact]
    public async Task ListModels_AllStandardProviders_ParseOpenAiDataArray()
    {
        var handler = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[{\"id\":\"model-a\",\"context_length\":32768,\"supported_parameters\":[\"tools\"]}]}", Encoding.UTF8, "application/json")
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        foreach (var provider in registry.All)
        {
            if (provider.Descriptor.Id == "cloudflare") continue;

            var models = await provider.ListModelsAsync(DummyCred(provider.Descriptor.Id), CancellationToken.None);
            Assert.Single(models);
            Assert.Equal("model-a", models[0].ModelId);
            Assert.True(models[0].SupportsTools);
        }
    }

    [Fact]
    public async Task ListModels_Cloudflare_UsesModelsSearchEndpoint()
    {
        var acct = "0123456789abcdef0123456789abcdef";
        var handler = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"result\":[{\"name\":\"@cf/meta/llama-3.1-8b-instruct\",\"task\":{\"name\":\"Text Generation\"}}]}", Encoding.UTF8, "application/json")
        });

        var cf = new CloudflareProvider(handler);
        var models = await cf.ListModelsAsync(DummyCred("cloudflare", acct), CancellationToken.None);

        Assert.Single(models);
        Assert.Equal("@cf/meta/llama-3.1-8b-instruct", models[0].ModelId);
        Assert.Equal($"https://api.cloudflare.com/client/v4/accounts/{acct}/ai/models/search", handler.Captured[0].Uri.ToString());
    }

    [Fact]
    public async Task OpenRouter_SendsRefererAndTitleHeaders()
    {
        var handler = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"1\",\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", Encoding.UTF8, "application/json")
        });

        var provider = new OpenRouterProvider(handler);
        var resp = await provider.SendChatAsync(DummyCred("openrouter"), new ChatRequest
        {
            Model = "openai/gpt-4o-mini",
            Message = "hello"
        }, CancellationToken.None);

        Assert.False(resp.IsError);
        Assert.True(handler.Captured[0].Request.Headers.Contains("HTTP-Referer"));
        Assert.True(handler.Captured[0].Request.Headers.Contains("X-Title"));
    }

    [Fact]
    public async Task Nvidia_ForcesParallelToolCallsFalse_WhenToolsExist()
    {
        var handler = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"1\",\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", Encoding.UTF8, "application/json")
        });

        var tool = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"parameters\":{\"type\":\"object\"}}}");
        var provider = new NvidiaNimProvider(handler);
        await provider.SendChatAsync(DummyCred("nvidia"), new ChatRequest
        {
            Model = "meta/llama-3.1-70b-instruct",
            Message = "hi",
            Tools = new[] { tool }
        }, CancellationToken.None);

        Assert.Contains("\"parallel_tool_calls\":false", handler.Captured[0].Body);
    }

    [Theory]
    [InlineData("groq")]
    [InlineData("cerebras")]
    [InlineData("mistral")]
    public async Task GroqCerebrasMistral_StripReasoningContentFromHistory(string providerId)
    {
        var handler = new FakeUpstreamHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"1\",\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", Encoding.UTF8, "application/json")
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var provider = registry.Get(providerId)!;

        await provider.SendChatAsync(DummyCred(providerId), new ChatRequest
        {
            Model = "test-model",
            Messages = new[]
            {
                new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") },
                new ChatMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement("hello"), ReasoningContent = "secret thought" },
                new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement("next") }
            }
        }, CancellationToken.None);

        Assert.DoesNotContain("reasoning_content", handler.Captured[0].Body);
    }

    [Fact]
    public async Task OpenRouter_FiltersOutPaidModels_WhenKeyIsFreeTier()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/key", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"is_free_tier\":true,\"limit_remaining\":null}}", Encoding.UTF8, "application/json")
                };
            }

            var modelsJson = """
            {
              "data": [
                {
                  "id": "openai/gpt-6.3-astra",
                  "name": "GPT 6.3 Astra",
                  "context_length": 128000,
                  "pricing": { "prompt": "0.00001", "completion": "0.00003" }
                },
                {
                  "id": "meta-llama/llama-3.3-70b-instruct:free",
                  "name": "Llama 3.3 70B Free",
                  "context_length": 131072,
                  "pricing": { "prompt": "0", "completion": "0" }
                }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            };
        });

        var provider = new OpenRouterProvider(handler);
        var models = await provider.ListModelsAsync(DummyCred("openrouter"), CancellationToken.None);

        Assert.Single(models);
        Assert.Equal("meta-llama/llama-3.3-70b-instruct:free", models[0].ModelId);
        Assert.True(models[0].IsFree);
    }
}
