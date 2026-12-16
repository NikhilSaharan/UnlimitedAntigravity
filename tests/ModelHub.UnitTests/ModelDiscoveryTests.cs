using System;
using System.IO;
using System.Linq;
using ModelHub.Core;
using ModelHub.Infrastructure;
using Xunit;

namespace ModelHub.UnitTests;

public sealed class ModelDiscoveryTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public ModelDiscoveryTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_disc_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    [Theory]
    [InlineData("anthropic/claude-3.5-sonnet", true)]
    [InlineData("gemini-2.5-flash", true)]
    [InlineData("llama-3.3-70b-versatile", true)]
    [InlineData("deepseek/deepseek-r1:free", true)]
    [InlineData("text-embedding-3-small", false)]
    [InlineData("baai/bge-large-en-v1.5", false)]
    [InlineData("whisper-large-v3", false)]
    [InlineData("playai-tts", false)]
    [InlineData("dall-e-3", false)]
    [InlineData("black-forest-labs/flux-1-schnell", false)]
    [InlineData("omni-moderation-latest", false)]
    [InlineData("meta-llama/llama-guard-3-8b", false)]
    public void ModelCatalogFilter_FiltersNonChatModels(string modelId, bool expectedSupported)
    {
        var model = new ModelInfo { Provider = "test", ModelId = modelId };
        Assert.Equal(expectedSupported, ModelCatalogFilter.IsSupportedChatModel(model));
    }

    [Fact]
    public void ModelCatalogFilter_NormalizeDefaults_FillsMissingContextAndInfersTools()
    {
        var raw = new ModelInfo
        {
            Provider = "google",
            ModelId = "gemini-2.5-flash",
            ContextLength = 0,
            MaxOutputTokens = 0,
            SupportsTools = false,
            Rank = 50
        };

        var normalized = ModelCatalogFilter.NormalizeDefaults(raw);

        Assert.Equal("gemini-2.5-flash", normalized.DisplayName);
        Assert.Equal(0, normalized.ContextLength);
        Assert.Equal(0, normalized.MaxOutputTokens);
        Assert.True(normalized.SupportsTools);
        Assert.True(SmartRouter.IsModelAvailable(normalized, true, true, true, true, false, 200_000));
        Assert.InRange(normalized.Rank, 1, 100);
    }

    [Fact]
    public void UpsertDiscoveredModels_PreservesUserEnabledAndRank_AndPrunesStale()
    {
        _db.UpsertDiscoveredModels("groq", new[]
        {
            new ModelRecord
            {
                Provider = "groq",
                ModelId = "llama-3.3-70b-versatile",
                DisplayName = "Llama 3.3 70B",
                ContextLength = 32768,
                MaxOutput = 8192,
                SupportsTools = true,
                Enabled = true,
                Rank = 75
            },
            new ModelRecord
            {
                Provider = "groq",
                ModelId = "old-deprecated-model",
                DisplayName = "Old Model",
                ContextLength = 4096,
                MaxOutput = 4096,
                Enabled = true,
                Rank = 50
            }
        });

        // User disables model and overrides rank
        _db.SetModelEnabled("groq", "llama-3.3-70b-versatile", false);
        _db.SetModelRank("groq", "llama-3.3-70b-versatile", 98);

        // Refresh returns updated context length, omits old-deprecated-model, adds new model
        _db.UpsertDiscoveredModels("groq", new[]
        {
            new ModelRecord
            {
                Provider = "groq",
                ModelId = "llama-3.3-70b-versatile",
                DisplayName = "Llama 3.3 70B Updated",
                ContextLength = 131072,
                MaxOutput = 8192,
                SupportsTools = true,
                SupportsVision = false,
                Enabled = true,
                Rank = 60
            },
            new ModelRecord
            {
                Provider = "groq",
                ModelId = "qwen-qwq-32b",
                DisplayName = "Qwen QwQ 32B",
                ContextLength = 131072,
                MaxOutput = 8192,
                SupportsTools = true,
                Enabled = true,
                Rank = 70
            }
        });

        var all = _db.GetModels("groq");
        Assert.Equal(2, all.Count);
        Assert.DoesNotContain(all, m => m.ModelId == "old-deprecated-model");

        var preserved = all.First(m => m.ModelId == "llama-3.3-70b-versatile");
        Assert.False(preserved.Enabled);
        Assert.Equal(98, preserved.Rank);
        Assert.Equal(131072, preserved.ContextLength);
        Assert.Equal("Llama 3.3 70B Updated", preserved.DisplayName);

        Assert.Contains(all, m => m.ModelId == "qwen-qwq-32b");
    }

    [Fact]
    public void GetAvailableModels_RespectsKeyStatus_Enabled_Tools_AndFree()
    {
        _db.UpsertCredential("c-valid", "openrouter", "OR Key", System.Text.Encoding.UTF8.GetBytes("sk-or-1"));
        _db.UpdateCredentialStatus("c-valid", KeyStatus.Valid.ToString());

        _db.UpsertCredential("c-invalid", "groq", "Bad Groq", System.Text.Encoding.UTF8.GetBytes("gsk-bad"));
        _db.UpdateCredentialStatus("c-invalid", KeyStatus.Invalid.ToString());

        _db.UpsertDiscoveredModels("openrouter", new[]
        {
            new ModelRecord { Provider = "openrouter", ModelId = "m-free-tools", DisplayName = "Free Tools", SupportsTools = true, IsFree = true, Enabled = true, Rank = 80 },
            new ModelRecord { Provider = "openrouter", ModelId = "m-paid-notools", DisplayName = "Paid", SupportsTools = false, IsFree = false, Enabled = true, Rank = 90 },
            new ModelRecord { Provider = "openrouter", ModelId = "m-disabled", DisplayName = "Off", SupportsTools = true, IsFree = true, Enabled = false, Rank = 99 }
        });
        _db.UpsertDiscoveredModels("groq", new[]
        {
            new ModelRecord { Provider = "groq", ModelId = "llama-3.3-70b", DisplayName = "Groq", SupportsTools = true, IsFree = false, Enabled = true, Rank = 95 }
        });

        var available = _db.GetAvailableModels();
        Assert.Equal(2, available.Count);
        Assert.DoesNotContain(available, m => m.Provider == "groq");
        Assert.DoesNotContain(available, m => m.ModelId == "m-disabled");

        var freeTools = _db.GetAvailableModels(requiresTools: true, onlyFree: true);
        Assert.Single(freeTools);
        Assert.Equal("m-free-tools", freeTools[0].ModelId);
    }

    [Fact]
    public void OpenRouterBenchmarkService_ParsesCatalog_AndEnrichesCrossProviderModels()
    {
        const string json = """
        {
          "data": [
            {
              "id": "google/gemini-4-neon",
              "supported_parameters": ["tools", "temperature"],
              "architecture": { "input_modalities": ["text", "image"] },
              "benchmarks": {
                "artificial_analysis": { "intelligence_index": 62 }
              }
            },
            {
              "id": "meta-llama/llama-3.3-70b-instruct",
              "supported_parameters": ["tools"],
              "architecture": { "input_modalities": ["text"] },
              "benchmarks": {
                "design_arena": [{ "elo": 1250 }]
              }
            }
          ]
        }
        """;

        var map = OpenRouterBenchmarkService.ParseOpenRouterCatalog(json);

        var googleModel = new ModelInfo { Provider = "google", ModelId = "models/gemini-4-neon" };
        var enrichedGoogle = OpenRouterBenchmarkService.ApplyBenchmark(googleModel, map);
        Assert.Equal(95, enrichedGoogle.Rank);
        Assert.True(enrichedGoogle.SupportsTools);
        Assert.True(enrichedGoogle.SupportsVision);

        var groqModel = new ModelInfo { Provider = "groq", ModelId = "llama-3.3-70b-versatile" };
        var enrichedGroq = OpenRouterBenchmarkService.ApplyBenchmark(groqModel, map);
        Assert.InRange(enrichedGroq.Rank, 70, 72);
        Assert.True(enrichedGroq.SupportsTools);
    }

    [Fact]
    public void SmartRouter_GetDefaultMetrics_DifferentiatesProviderSpeedsAndSizes()
    {
        var (_, cerebrasSpeed) = SmartRouter.GetDefaultMetrics("cerebras", "llama-3.3-70b");
        var (_, groqSpeed) = SmartRouter.GetDefaultMetrics("groq", "llama-3.3-70b");
        var (_, googleFlashLite) = SmartRouter.GetDefaultMetrics("google", "gemini-3.1-flash-lite");
        var (_, googlePro) = SmartRouter.GetDefaultMetrics("google", "gemini-3.1-pro");
        var (_, nvidiaUltra) = SmartRouter.GetDefaultMetrics("nvidia", "nemotron-ultra");

        Assert.True(cerebrasSpeed > groqSpeed, $"Expected cerebras {cerebrasSpeed} > groq {groqSpeed}");
        Assert.True(groqSpeed > googlePro, $"Expected groq {groqSpeed} > googlePro {googlePro}");
        Assert.True(googleFlashLite > googlePro, $"Expected flash-lite {googleFlashLite} > googlePro {googlePro}");
        Assert.True(googlePro > nvidiaUltra, $"Expected googlePro {googlePro} > nvidiaUltra {nvidiaUltra}");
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
