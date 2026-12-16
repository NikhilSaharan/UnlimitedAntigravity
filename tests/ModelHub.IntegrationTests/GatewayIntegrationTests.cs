using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class GatewayIntegrationTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public GatewayIntegrationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_gw_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }

    private static HttpClient CreateLoopbackClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = baseUri };

    [Fact]
    public async Task HealthEndpoint_ReturnsOkWithoutAuth()
    {
        var registry = ProviderRegistry.CreateDefault();
        await using var gateway = new GatewayHost(_db, registry.All, options: new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var resp = await client.GetAsync(new Uri("/health", UriKind.Relative));
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("\"status\":\"ok\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_DnsRebindingHostHeader_RejectedWith403()
    {
        var registry = ProviderRegistry.CreateDefault();
        await using var gateway = new GatewayHost(_db, registry.All, options: new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/health");
        req.Headers.Host = "evil.attacker.com:3101";

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Security_BrowserOriginHeader_RejectedWith403AndNoCors()
    {
        var registry = ProviderRegistry.CreateDefault();
        await using var gateway = new GatewayHost(_db, registry.All, options: new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/health");
        req.Headers.TryAddWithoutValidation("Origin", "https://evil.example.com");

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.False(resp.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task ModelsEndpoint_RequiresBearerAuth_AndReturnsVirtualPlusAvailableModels()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"llama-3.3-70b-versatile\",\"context_length\":131072,\"supported_parameters\":[\"tools\"]}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq Key", "gsk_fake_0000000000000000000000000");

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);

        // 1. Missing auth -> 401
        using var unauthResp = await client.GetAsync(new Uri("/v1/models", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 2. Wrong auth -> 401
        using var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        wrongReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");
        using var wrongResp = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);

        // 3. Valid auth + ?available=true -> 200 with virtual + discovered model
        using var validReq = new HttpRequestMessage(HttpMethod.Get, "/v1/models?available=true");
        validReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var validResp = await client.SendAsync(validReq);
        var body = await validResp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        Assert.Contains("\"id\":\"auto\"", body, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"auto:fast\"", body, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"llama-3.3-70b-versatile\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_NonStreaming_DispatchesAndLogsMetadataOnly()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"llama-3.3-70b-versatile\",\"context_length\":131072,\"supported_parameters\":[\"tools\"]}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"chatcmpl-upstream-1\",\"model\":\"llama-3.3-70b-versatile\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Hello from ModelHub!\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":6}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq Key", "gsk_fake_0000000000000000000000000");

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"messages\":[{\"role\":\"user\",\"content\":\"secret prompt text\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        var json = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("Hello from ModelHub!", json, StringComparison.Ordinal);
        Assert.Contains("\"finish_reason\":\"stop\"", json, StringComparison.Ordinal);

        var logs = _db.GetRecentLogs(10);
        Assert.Single(logs);
        Assert.Equal("groq", logs[0].Provider);
        Assert.Equal("llama-3.3-70b-versatile", logs[0].Model);
        Assert.Equal(200, logs[0].StatusCode);
        Assert.Equal(12, logs[0].PromptTokens);
        Assert.Equal(6, logs[0].CompletionTokens);
    }

    [Fact]
    public async Task ChatCompletions_StreamingSse_StreamsChunksAndDone()
    {
        var sseBody =
            ": keep-alive\n\n" +
            "data: {\"id\":\"chatcmpl-s1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"Hi \"}}]}\n\n" +
            "data: {\"id\":\"chatcmpl-s1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"there\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"mistral-large-latest\",\"context_length\":128000}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("mistral", "Mistral Key", "mistral_fake_key_123456");

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"mistral-large-latest\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        var streamText = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("data: {\"id\":\"chatcmpl-s1\"", streamText, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", streamText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_ExceedingMaxPayloadLimit_Returns413()
    {
        var registry = ProviderRegistry.CreateDefault();
        await using var gateway = new GatewayHost(
            _db,
            registry.All,
            options: new GatewayOptions { Port = 0, MaxRequestBodyBytes = 256 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        var oversized = new string('x', 512);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                $"{{\"model\":\"auto\",\"messages\":[{{\"role\":\"user\",\"content\":\"{oversized}\"}}]}}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
    }

    [Fact]
    public async Task ChatCompletions_PreTtfbFailover_FailsOverOn503ToHealthyProvider()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var id = host.Contains("groq", StringComparison.Ordinal) ? "groq-model-a" : "cerebras-model-b";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\",\"context_length\":32768}}]}}", Encoding.UTF8, "application/json")
                };
            }

            if (host.Contains("groq", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"upstream overloaded\"}}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"chatcmpl-failover\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Recovered!\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        // Give Groq higher rank so it is tried first, then fails over to Cerebras
        _db.SetModelRank("groq", "groq-model-a", 95);
        _db.SetModelRank("cerebras", "cerebras-model-b", 70);

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("Recovered!", body, StringComparison.Ordinal);

        var logs = _db.GetRecentLogs(10);
        Assert.Single(logs);
        Assert.Equal("cerebras", logs[0].Provider);
        Assert.Equal(2, logs[0].Attempts);
    }
}
