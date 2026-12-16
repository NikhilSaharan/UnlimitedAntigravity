using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ModelHub.Core;

/// <summary>
/// Filters out non-chat models (embeddings, audio/TTS/STT, image generation, moderation, video)
/// and applies normalized catalog defaults during discovery.
/// </summary>
public static class ModelCatalogFilter
{
    private static readonly string[] ExcludedIdTokens =
    [
        "embed",
        "embedding",
        "bge-",
        "e5-",
        "gte-",
        "rerank",
        "whisper",
        "tts",
        "stt",
        "audio",
        "speech",
        "transcrib",
        "kokoro",
        "playai-tts",
        "melotts",
        "parakeet",
        "canary",
        "dall-e",
        "imagen",
        "flux",
        "stable-diffusion",
        "sdxl",
        "midjourney",
        "ideogram",
        "dreamshaper",
        "inpainting",
        "lucid-origin",
        "moderation",
        "llama-guard",
        "shieldgemma",
        "veo-",
        "sora",
        "imagen-",
        "-image",
        "nano-banana",
        "lyria",
        "computer-use",
        "robotics",
        "-live",
        "deep-research",
        "/aqa",
        "-reward",
        "paddleocr",
        "nemoretriever",
        "decision",
        "genie-",
        "gemini-omni",
        "prompt-guard",
        "safeguard",
        "gliner"
    ];

    /// <summary>
    /// Classifies a model ID into "chat", "image", "audio", or "embeddings" for UI categorization.
    /// </summary>
    public static string ClassifyCategory(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return "chat";
        }
        if (modelId.Contains("embed", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("bge-", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("rerank", StringComparison.OrdinalIgnoreCase))
        {
            return "embeddings";
        }
        if (modelId.Contains("tts", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("stt", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("audio", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("speech", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("transcrib", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("lyria", StringComparison.OrdinalIgnoreCase))
        {
            return "audio";
        }
        if (modelId.Contains("imagen", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("-image", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("nano-banana", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("dall-e", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("flux", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("sdxl", StringComparison.OrdinalIgnoreCase))
        {
            return "image";
        }
        return "chat";
    }

    /// <summary>
    /// Returns true if the discovered model is a text/chat LLM suitable for chat completions,
    /// and false for embeddings, audio, image generation, moderation, or video models.
    /// </summary>
    public static bool IsSupportedChatModel(ModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(model.ModelId))
        {
            return false;
        }

        var id = model.ModelId;
        foreach (var token in ExcludedIdTokens)
        {
            if (id.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Catch standalone "/sd-" or "-sd-" image model prefixes without false-matching words like "usd"
        if (id.Contains("/sd-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("sd-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes missing context/output defaults and assigns a sensible initial intelligence rank (1-100).
    /// </summary>
    public static ModelInfo NormalizeDefaults(ModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var ctx = model.ContextLength > 0 ? model.ContextLength : 0;
        var maxOut = model.MaxOutputTokens > 0 ? model.MaxOutputTokens : 0;
        var rank = model.Rank is > 0 and <= 100 && model.Rank != 50
            ? model.Rank
            : EstimateInitialRank(model.ModelId, model.SupportsTools, ctx);
        var supportsTools = model.SupportsTools || InferToolSupport(model.ModelId);

        return model with
        {
            DisplayName = string.IsNullOrWhiteSpace(model.DisplayName) ? model.ModelId : model.DisplayName,
            ContextLength = ctx,
            MaxOutputTokens = maxOut,
            SupportsTools = supportsTools,
            Rank = rank
        };
    }

    /// <summary>
    /// Infers tool-calling capability when a provider's /models endpoint omits supported_parameters.
    /// </summary>
    public static bool InferToolSupport(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        // Known non-tool reasoning/legacy small models
        if (modelId.Contains("gemma-2", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("gemma-3-1b", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return modelId.Contains("gemini-", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("gpt-4", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("gpt-5", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("o3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("o4", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("claude-3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("claude-4", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("claude-sonnet", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("claude-opus", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("claude-haiku", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("llama-3.1", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("llama-3.3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("llama-4", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("mistral-large", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("mistral-small", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("ministral", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("codestral", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("qwen-2.5", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("qwen2.5", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("qwen3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("qwen-3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("deepseek-v3", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("deepseek-chat", StringComparison.OrdinalIgnoreCase) ||
               modelId.Contains("kimi-k2", StringComparison.OrdinalIgnoreCase);
    }

    private static int EstimateInitialRank(string modelId, bool supportsTools, int contextLength)
    {
        var score = 50;
        if (modelId.Contains("405b", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("opus", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("pro", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("large", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
        {
            score = 80;
        }
        else if (modelId.Contains("70b", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("72b", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("deepseek-r1", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("deepseek-v3", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("235b", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("480b", StringComparison.OrdinalIgnoreCase))
        {
            score = 72;
        }
        else if (modelId.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("small", StringComparison.OrdinalIgnoreCase))
        {
            score = 60;
        }
        else if (modelId.Contains("8b", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("7b", StringComparison.OrdinalIgnoreCase) ||
                 modelId.Contains("3b", StringComparison.OrdinalIgnoreCase))
        {
            score = 40;
        }

        if (supportsTools)
        {
            score = Math.Min(100, score + 5);
        }
        if (contextLength >= 128_000)
        {
            score = Math.Min(100, score + 5);
        }

        return Math.Clamp(score, 1, 100);
    }
}

/// <summary>
/// Result of adding and validating a provider credential.
/// </summary>
public sealed record CredentialAddResult
{
    public string CredentialId { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public KeyStatus KeyStatus { get; init; } = KeyStatus.Unknown;
    public int? StatusCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int DiscoveredModelsCount { get; init; }
    public bool CatalogRefreshed { get; init; }
}

/// <summary>
/// Result of refreshing a single provider's discovered model catalog.
/// </summary>
public sealed record ModelRefreshResult
{
    public string ProviderId { get; init; } = string.Empty;
    public bool Success { get; init; }
    public int TotalFetched { get; init; }
    public int StoredCount { get; init; }
    public int ExcludedCount { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTime RefreshedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Service responsible for validating credentials and dynamically discovering models.
/// </summary>
public interface IModelDiscoveryService
{
    Task<CredentialAddResult> AddAndVerifyCredentialAsync(
        string providerId,
        string label,
        string plaintextApiKey,
        string? accountId = null,
        CancellationToken ct = default);

    Task<ModelRefreshResult> RefreshProviderAsync(string providerId, CancellationToken ct = default);

    Task<IReadOnlyList<ModelRefreshResult>> RefreshAllAsync(bool onlyIfStale = false, CancellationToken ct = default);
}
