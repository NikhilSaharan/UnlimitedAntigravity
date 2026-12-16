using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class FailoverAndStreamingIntegrationTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public FailoverAndStreamingIntegrationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_p6_int_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    private static HttpClient CreateLoopbackClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = baseUri };

    [Fact]
    public async Task Streaming_PostTtfbError_DoesNotFailOver_EmitsSseErrorAndDone()
    {
        var backupInvoked = false;
        var postTtfbSse =
            "data: {\"id\":\"s1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n" +
            "data: {\"error\":{\"message\":\"mid-stream upstream crash\",\"code\":\"server_error\"}}\n\n";

        var handler = new FakeUpstreamHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var id = host.Contains("groq", StringComparison.Ordinal) ? "groq-primary" : "cerebras-backup";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\",\"context_length\":32768}}]}}", Encoding.UTF8, "application/json")
                };
            }

            if (host.Contains("cerebras", StringComparison.Ordinal))
            {
                backupInvoked = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"id\":\"backup\",\"choices\":[{\"delta\":{\"content\":\"Backup\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(postTtfbSse, Encoding.UTF8, "text/event-stream")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        _db.SetModelRank("groq", "groq-primary", 95);
        _db.SetModelRank("cerebras", "cerebras-backup", 60);

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        var sseOutput = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.False(backupInvoked, "Failover MUST NOT occur after first SSE byte was sent to client.");
        Assert.Contains("\"content\":\"Hello\"", sseOutput, StringComparison.Ordinal);
        Assert.Contains("\"error\"", sseOutput, StringComparison.Ordinal);
        Assert.Contains("mid-stream upstream crash", sseOutput, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", sseOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_PreTtfbErrorFrame_FailsOverSilentlyToHealthyProvider()
    {
        var preTtfbErrorSse = "data: {\"error\":{\"message\":\"overloaded before tokens\",\"code\":\"overloaded\"}}\n\n";
        var healthySse =
            "data: {\"id\":\"s2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Healthy\"}}]}\n\n" +
            "data: [DONE]\n\n";

        var handler = new FakeUpstreamHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var id = host.Contains("groq", StringComparison.Ordinal) ? "groq-primary" : "cerebras-backup";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\",\"context_length\":32768}}]}}", Encoding.UTF8, "application/json")
                };
            }

            if (host.Contains("groq", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(preTtfbErrorSse, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(healthySse, Encoding.UTF8, "text/event-stream")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        _db.SetModelRank("groq", "groq-primary", 95);
        _db.SetModelRank("cerebras", "cerebras-backup", 60);

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

        using var resp = await client.SendAsync(req);
        var sseOutput = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("\"content\":\"Healthy\"", sseOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("overloaded before tokens", sseOutput, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", sseOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StickySession_MultiTurnToolLoop_StaysOnSameModelEvenWhenRanksShift()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var id = host.Contains("groq", StringComparison.Ordinal) ? "groq-sticky" : "cerebras-other";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\",\"context_length\":32768,\"supported_parameters\":[\"tools\"]}}]}}", Encoding.UTF8, "application/json")
                };
            }

            if (host.Contains("groq", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"id\":\"g1\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call_stick_99\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"c1\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Wrong provider\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        _db.SetModelRank("groq", "groq-sticky", 95);
        _db.SetModelRank("cerebras", "cerebras-other", 60);

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);

        // Turn 1: groq wins by rank and returns tool call call_stick_99
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"messages\":[{\"role\":\"user\",\"content\":\"check file\"}],\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"parameters\":{\"type\":\"object\"}}}]}",
                Encoding.UTF8,
                "application/json")
        };
        req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // Even if Cerebras is temporarily ranked higher, Turn 2 with tool_call_id stays pinned to Groq!
        _db.SetModelRank("cerebras", "cerebras-other", 99);
        _db.SetModelRank("groq", "groq-sticky", 70);

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"auto\",\"messages\":[{\"role\":\"user\",\"content\":\"check file\"},{\"role\":\"tool\",\"tool_call_id\":\"call_stick_99\",\"content\":\"ok\"}],\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"parameters\":{\"type\":\"object\"}}}]}",
                Encoding.UTF8,
                "application/json")
        };
        req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var resp2 = await client.SendAsync(req2);
        var json2 = await resp2.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Contains("\"model\":\"groq-sticky\"", json2, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrong provider", json2, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }
}
