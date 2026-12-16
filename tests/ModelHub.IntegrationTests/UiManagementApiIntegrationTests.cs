using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2234:Pass system uri objects instead of strings", Justification = "Test readability with relative endpoints")]
public sealed class UiManagementApiIntegrationTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public UiManagementApiIntegrationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_p8_ui_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    private static HttpClient CreateLoopbackClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = baseUri };

    [Fact]
    public async Task EmbeddedSpaAssets_ServedWithUiToken_AndEnforcesSameOriginAndAuth()
    {
        var registry = ProviderRegistry.CreateDefault(new FakeUpstreamHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }));
        var discovery = new ModelDiscoveryService(_db, registry.All);

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        using var client = CreateLoopbackClient(gateway.BaseUri);

        // 1. Embedded SPA HTML, JS, CSS
        var html = await client.GetStringAsync("/");
        Assert.Contains("ModelHub", html, StringComparison.Ordinal);
        Assert.DoesNotContain("__MODELHUB_UI_TOKEN__", html, StringComparison.Ordinal);

        var tokenMatch = Regex.Match(html, @"name=""modelhub-ui-token""\s+content=""([^""]+)""");
        Assert.True(tokenMatch.Success);
        var uiToken = tokenMatch.Groups[1].Value;

        var jsResp = await client.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        var cssResp = await client.GetAsync("/styles.css");
        Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);

        // 2. Unauthenticated UI API call rejected with 401
        var unauthResp = await client.GetAsync("/api/ui/providers");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 3. Cross-origin UI API call rejected with 403
        using var evilReq = new HttpRequestMessage(HttpMethod.Get, "/api/ui/providers");
        evilReq.Headers.Add("Origin", "http://evil.example");
        evilReq.Headers.Add("X-ModelHub-Ui-Token", uiToken);
        var evilResp = await client.SendAsync(evilReq);
        Assert.Equal(HttpStatusCode.Forbidden, evilResp.StatusCode);

        // 4. Same-origin UI API call with token succeeds & returns all 9 providers
        using var okReq = new HttpRequestMessage(HttpMethod.Get, "/api/ui/providers");
        okReq.Headers.Add("Origin", $"http://127.0.0.1:{gateway.BoundPort}");
        okReq.Headers.Add("X-ModelHub-Ui-Token", uiToken);
        var okResp = await client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        var body = await okResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(9, doc.RootElement.GetProperty("providers").GetArrayLength());
    }

    [Fact]
    public async Task UiWorkflow_Providers_Models_Connect_Logs_Settings_Backup_AndMasterWipe()
    {
        var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"llama-3.3-70b\",\"context_length\":131072,\"supported_parameters\":[\"tools\"]},{\"id\":\"llama-3.1-8b-instant\",\"context_length\":8192}]}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"test-1\",\"model\":\"llama-3.3-70b\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":1}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        UiSettingsDto? observedSettingsCallback = null;

        await using var gateway = new GatewayHost(
            _db,
            registry.All,
            discovery,
            new GatewayOptions { Port = 0 },
            new UiBridgeCallbacks { OnSettingsChanged = s => observedSettingsCallback = s });
        await gateway.StartAsync();

        using var client = CreateLoopbackClient(gateway.BaseUri);
        var html = await client.GetStringAsync("/");
        var uiToken = Regex.Match(html, @"name=""modelhub-ui-token""\s+content=""([^""]+)""").Groups[1].Value;
        client.DefaultRequestHeaders.Add("X-ModelHub-Ui-Token", uiToken);

        // 1. Add key via UI endpoint
        var addResp = await client.PostAsync("/api/ui/credentials", new StringContent(
            "{\"providerId\":\"groq\",\"label\":\"Work Key\",\"apiKey\":\"gsk_secret_value_1234567890\"}",
            Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.OK, addResp.StatusCode);
        var addJson = await addResp.Content.ReadAsStringAsync();
        Assert.Contains("\"Valid\"", addJson, StringComparison.Ordinal);

        // Verify plaintext key is NEVER exposed in /api/ui/providers
        var provJson = await client.GetStringAsync("/api/ui/providers");
        Assert.DoesNotContain("gsk_secret_value_1234567890", provJson, StringComparison.Ordinal);

        // 2. Models screen: search/filter & update rank
        var toolsModels = await client.GetStringAsync("/api/ui/models?provider=groq&search=70b");
        Assert.Contains("llama-3.3-70b", toolsModels, StringComparison.Ordinal);
        Assert.DoesNotContain("llama-3.1-8b-instant", toolsModels, StringComparison.Ordinal);

        var patchModel = await client.PatchAsync("/api/ui/models", new StringContent(
            "{\"provider\":\"groq\",\"modelId\":\"llama-3.3-70b\",\"rank\":99,\"enabled\":true}",
            Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.OK, patchModel.StatusCode);

        // 3. Connect screen: get info + test gateway
        var connectJson = await client.GetStringAsync("/api/ui/connect");
        Assert.Contains($"http://127.0.0.1:{gateway.BoundPort}/v1", connectJson, StringComparison.Ordinal);

        var testResp = await client.PostAsync("/api/ui/connect/test", new StringContent("{}", Encoding.UTF8, "application/json"));
        var testJson = await testResp.Content.ReadAsStringAsync();
        Assert.Contains("\"ok\":true", testJson, StringComparison.Ordinal);

        // 4. Activity Log recorded the test request
        var logsJson = await client.GetStringAsync("/api/ui/logs?limit=20");
        Assert.Contains("llama-3.3-70b", logsJson, StringComparison.Ordinal);

        // 5. Settings + Backup + Restore + Master Wipe
        var putSettings = await client.PutAsync("/api/ui/settings", new StringContent(
            "{\"port\":3199,\"runOnStartup\":true,\"minimizeToTray\":false,\"defaultAutoMode\":\"auto:smart\"}",
            Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.OK, putSettings.StatusCode);
        Assert.NotNull(observedSettingsCallback);
        Assert.Equal(3199, observedSettingsCallback!.Port);

        var backupJson = await client.GetStringAsync("/api/ui/backup");
        Assert.DoesNotContain("local_api_key", backupJson, StringComparison.Ordinal);
        Assert.Contains("auto:smart", backupJson, StringComparison.Ordinal);

        var wipeResp = await client.PostAsync("/api/ui/wipe", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, wipeResp.StatusCode);
        Assert.Empty(_db.GetCredentials());
        Assert.Empty(_db.GetModels());
        Assert.Empty(_db.GetRecentLogs());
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
