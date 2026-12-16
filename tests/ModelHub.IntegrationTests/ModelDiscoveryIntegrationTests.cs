using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class ModelDiscoveryIntegrationTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public ModelDiscoveryIntegrationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_disc_int_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    [Fact]
    public async Task AddAndVerifyCredential_ValidKey_ImmediatelyPopulatesCatalog_ExcludingNonChatModels()
    {
        var openRouterModelsJson = @"{
            ""data"": [
                {
                    ""id"": ""deepseek/deepseek-chat-v3:free"",
                    ""name"": ""DeepSeek V3 Free"",
                    ""context_length"": 131072,
                    ""max_completion_tokens"": 8192,
                    ""supported_parameters"": [""tools"", ""temperature""],
                    ""architecture"": { ""input_modalities"": [""text""] },
                    ""pricing"": { ""prompt"": ""0"", ""completion"": ""0"" }
                },
                {
                    ""id"": ""openai/gpt-4o-mini"",
                    ""name"": ""GPT-4o Mini"",
                    ""context_length"": 128000,
                    ""supported_parameters"": [""tools""],
                    ""architecture"": { ""modality"": ""text+image->text"" },
                    ""pricing"": { ""prompt"": ""0.00000015"", ""completion"": ""0.0000006"" }
                },
                { ""id"": ""openai/text-embedding-3-small"", ""context_length"": 8191 },
                { ""id"": ""openai/whisper-large-v3"", ""context_length"": 4096 },
                { ""id"": ""black-forest-labs/flux-1-schnell"", ""context_length"": 4096 },
                { ""id"": ""openai/omni-moderation-latest"", ""context_length"": 4096 }
            ]
        }";

        using var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/key", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"label\":\"ok\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(openRouterModelsJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);

        var addResult = await discovery.AddAndVerifyCredentialAsync(
            "openrouter",
            "Personal OR",
            "sk-or-v1-fakekey000000000000000000000000",
            ct: CancellationToken.None);

        Assert.Equal(KeyStatus.Valid, addResult.KeyStatus);
        Assert.True(addResult.CatalogRefreshed);
        Assert.Equal(2, addResult.DiscoveredModelsCount);

        var available = _db.GetAvailableModels(provider: "openrouter");
        Assert.Equal(2, available.Count);

        var freeModel = available.First(m => m.ModelId == "deepseek/deepseek-chat-v3:free");
        Assert.True(freeModel.IsFree);
        Assert.True(freeModel.SupportsTools);
        Assert.False(freeModel.SupportsVision);
        Assert.Equal(131072, freeModel.ContextLength);

        var visionModel = available.First(m => m.ModelId == "openai/gpt-4o-mini");
        Assert.False(visionModel.IsFree);
        Assert.True(visionModel.SupportsTools);
        Assert.True(visionModel.SupportsVision);
    }

    [Fact]
    public async Task AddAndVerifyCredential_Invalid401Key_DoesNotPopulateCatalog()
    {
        using var handler = new FakeUpstreamHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"invalid_api_key\"}}", Encoding.UTF8, "application/json")
            });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);

        var addResult = await discovery.AddAndVerifyCredentialAsync(
            "groq",
            "Bad Groq",
            "gsk_invalid000000000000000000000000000",
            ct: CancellationToken.None);

        Assert.Equal(KeyStatus.Invalid, addResult.KeyStatus);
        Assert.False(addResult.CatalogRefreshed);
        Assert.Equal(0, addResult.DiscoveredModelsCount);
        Assert.Empty(_db.GetAvailableModels(provider: "groq"));
    }

    [Fact]
    public async Task RefreshAll_OnlyIfStale_SkipsRecentAndRefreshesStale()
    {
        using var handler = new FakeUpstreamHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/credits", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"balance\":\"10.0\"}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"data\":[{\"id\":\"vercel-free-model\",\"pricing\":{\"input\":\"0\",\"output\":\"0\"},\"tags\":[\"tool-use\",\"vision\"]}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);

        await discovery.AddAndVerifyCredentialAsync("vercel", "Vercel Key", "vc_fake_token_12345");
        _db.SetSetting(ModelDiscoveryService.LastCatalogRefreshSettingKey, DateTime.UtcNow.ToString("o"));

        var skipped = await discovery.RefreshAllAsync(onlyIfStale: true);
        Assert.Empty(skipped);

        // Simulate 25 hours elapsed
        _db.SetSetting(ModelDiscoveryService.LastCatalogRefreshSettingKey, DateTime.UtcNow.AddHours(-25).ToString("o"));
        var refreshed = await discovery.RefreshAllAsync(onlyIfStale: true);

        Assert.Single(refreshed);
        Assert.True(refreshed[0].Success);
        var models = _db.GetAvailableModels(provider: "vercel");
        Assert.Single(models);
        Assert.True(models[0].IsFree);
        Assert.True(models[0].SupportsTools);
        Assert.True(models[0].SupportsVision);
    }

    [Fact]
    public async Task RemoveCredential_LastKeyDeleted_ClearsProviderModels()
    {
        using var handler = new FakeUpstreamHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"mistral-large-latest\"}]}", Encoding.UTF8, "application/json")
            });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);

        var added = await discovery.AddAndVerifyCredentialAsync("mistral", "Mistral", "mistral-key-123");
        Assert.Single(_db.GetModels("mistral"));

        discovery.RemoveCredential(added.CredentialId, "mistral");
        Assert.Empty(_db.GetModels("mistral"));
        Assert.Empty(_db.GetAvailableModels(provider: "mistral"));
    }

    public void Dispose()
    {
        _db?.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }
}
