using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class StressAndResilienceTests : IDisposable
{
    private readonly string _testDir;

    public StressAndResilienceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_p11_stress_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
    }

    private static HttpClient CreateLoopbackClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 100 }) { BaseAddress = baseUri };

    [Fact]
    public async Task FiftyConcurrentSseStreams_CompleteWithZeroErrors()
    {
        using var db = new ModelHubDbContext(Path.Combine(_testDir, "concurrent50.db"));
        var streamCounter = 0;

        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"llama-3.3-70b\",\"context_length\":131072}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            var id = Interlocked.Increment(ref streamCounter);
            var sse =
                $"data: {{\"id\":\"s-{id}\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":\"<think>ok</think>\"}}}}]}}\n\n" +
                $"data: {{\"id\":\"s-{id}\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"stream-{id}\"}}}}]}}\n\n" +
                $"data: {{\"id\":\"s-{id}\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n" +
                "data: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");

        await using var gateway = new GatewayHost(db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);

        const int concurrency = 50;
        var tasks = Enumerable.Range(0, concurrency).Select(async idx =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
            {
                Content = new StringContent(
                    $"{{\"model\":\"auto\",\"stream\":true,\"messages\":[{{\"role\":\"user\",\"content\":\"ping {idx}\"}}]}}",
                    Encoding.UTF8,
                    "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
            using var resp = await client.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            return (resp.StatusCode, body);
        });

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("data: [DONE]", r.body, StringComparison.Ordinal);
            Assert.Contains("reasoning_content", r.body, StringComparison.Ordinal);
        });

        var logs = db.GetRecentLogs(100);
        Assert.Equal(concurrency, logs.Count);
    }

    [Fact]
    public async Task SuddenNetworkDrop_PreTtfbFailsOver_AndPostTtfbEmitsSseErrorCleanly()
    {
        using var db = new ModelHubDbContext(Path.Combine(_testDir, "netdrop.db"));
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var id = host.Contains("groq", StringComparison.Ordinal) ? "groq-drop" : "cerebras-ok";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\",\"context_length\":32768}}]}}", Encoding.UTF8, "application/json")
                };
            }

            if (host.Contains("groq", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new FailingAfterFirstReadStream(throwOnFirstRead: true))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"id\":\"ok\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Recovered\"}}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        db.SetModelRank("groq", "groq-drop", 95);
        db.SetModelRank("cerebras", "cerebras-ok", 70);

        await using var gateway = new GatewayHost(db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);

        // 1. Pre-TTFB network drop on groq fails over to cerebras
        using var req1 = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
        {
            Content = new StringContent("{\"model\":\"auto\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", Encoding.UTF8, "application/json")
        };
        req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var resp1 = await client.SendAsync(req1);
        var sse1 = await resp1.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        Assert.Contains("Recovered", sse1, StringComparison.Ordinal);

        // 2. Post-TTFB network drop on pinned cerebras stream emits structured SSE error + [DONE]
        using var db2 = new ModelHubDbContext(Path.Combine(_testDir, "netdrop_post.db"));
        var postDropHandler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"groq-post\",\"context_length\":32768}]}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingAfterFirstReadStream(throwOnFirstRead: false))
            };
        });
        var reg2 = ProviderRegistry.CreateDefault(postDropHandler);
        var disc2 = new ModelDiscoveryService(db2, reg2.All);
        await disc2.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await using var gw2 = new GatewayHost(db2, reg2.All, disc2, new GatewayOptions { Port = 0 });
        await gw2.StartAsync();

        var key2 = db2.EnsureLocalApiKey();
        using var client2 = CreateLoopbackClient(gw2.BaseUri);
        using var req2 = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
        {
            Content = new StringContent("{\"model\":\"auto\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", Encoding.UTF8, "application/json")
        };
        req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key2);
        using var resp2 = await client2.SendAsync(req2);
        var sse2 = await resp2.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Contains("FirstToken", sse2, StringComparison.Ordinal);
        Assert.Contains("\"network_error\"", sse2, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", sse2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SystemSleepWake_ExpiredCooldownsResumeRoutingAutomatically()
    {
        using var db = new ModelHubDbContext(Path.Combine(_testDir, "sleepwake.db"));
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"groq-awake\",\"context_length\":32768}]}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"wake-1\",\"model\":\"groq-awake\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Awake\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        var credId = db.GetCredentials("groq").Single().Id;

        // Simulate a cooldown that already expired during system sleep (-5 seconds)
        db.SetCooldown(credId, "groq-awake", -5, "pre_sleep_limit");
        Assert.False(db.IsOnCooldown(credId, "groq-awake"));

        await using var gateway = new GatewayHost(db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var key = db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
        {
            Content = new StringContent("{\"model\":\"auto\",\"messages\":[{\"role\":\"user\",\"content\":\"wake\"}]}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task CorruptDatabaseFile_QuarantinedAndRecoveredWithoutCrash()
    {
        var dbPath = Path.Combine(_testDir, "corrupt.db");
        await File.WriteAllBytesAsync(dbPath, Encoding.UTF8.GetBytes("NOT A VALID SQLITE DATABASE HEADER CORRUPTED BYTES!!!"));

        using var db = new ModelHubDbContext(dbPath);
        var apiKey = db.EnsureLocalApiKey();
        Assert.False(string.IsNullOrWhiteSpace(apiKey));

        var quarantineFiles = Directory.GetFiles(_testDir, "corrupt.db.corrupt.*.bak");
        Assert.Single(quarantineFiles);
    }

    [Fact]
    public async Task PortCollision_FailsCleanlyAndRecoversOnAlternatePort()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        using var db = new ModelHubDbContext(Path.Combine(_testDir, "portcollision.db"));
        var registry = ProviderRegistry.CreateDefault();

        await using var collidingHost = new GatewayHost(db, registry.All, null, new GatewayOptions { Port = occupiedPort });
        await Assert.ThrowsAnyAsync<Exception>(() => collidingHost.StartAsync());

        // Alternate ephemeral port succeeds cleanly
        await using var cleanHost = new GatewayHost(db, registry.All, null, new GatewayOptions { Port = 0 });
        await cleanHost.StartAsync();
        Assert.True(cleanHost.BoundPort > 0);
        Assert.NotEqual(occupiedPort, cleanHost.BoundPort);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }

    private sealed class FailingAfterFirstReadStream : Stream
    {
        private readonly bool _throwOnFirstRead;
        private int _reads;
        private readonly byte[] _firstChunk = Encoding.UTF8.GetBytes(
            "data: {\"id\":\"p1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"FirstToken\"}}]}\n\n");

        public FailingAfterFirstReadStream(bool throwOnFirstRead)
        {
            _throwOnFirstRead = throwOnFirstRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reads++;
            if (_throwOnFirstRead || _reads > 1)
            {
                throw new IOException("Simulated sudden network drop.");
            }

            var toCopy = Math.Min(buffer.Length, _firstChunk.Length);
            _firstChunk.AsSpan(0, toCopy).CopyTo(buffer.Span);
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
