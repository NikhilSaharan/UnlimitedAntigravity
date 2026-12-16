using System;
using System.Collections.Generic;
using System.Linq;
using ModelHub.Core;

namespace ModelHub.Core;

/// <summary>
/// Smart router that scores available models and selects the best one
/// based on the virtual model weights (reliability, speed, intelligence).
/// Implements the router logic from the build spec.
/// </summary>
public static class SmartRouter
{
    /// <summary>
    /// Scores a model based on reliability, speed, and intelligence weights.
    /// Weights vary by virtual model type:
    /// - auto / auto:balanced: 0.50 reliability, 0.25 speed, 0.25 intelligence
    /// - auto:smart: 0.35 reliability, 0.10 speed, 0.55 intelligence
    /// - auto:fast: 0.35 reliability, 0.55 speed, 0.10 intelligence
    /// - auto:reliable: 0.70 reliability, 0.15 speed, 0.15 intelligence
    /// </summary>
    public static double ScoreModel(
        double reliability,
        double speed,
        double intelligenceRank,
        string routerType)
    {
        // Normalize intelligence rank to 0-1 scale (assuming 1-100)
        var normalizedIntelligence = intelligenceRank / 100.0;

        return routerType switch
        {
            "auto" => 0.50 * reliability + 0.25 * speed + 0.25 * normalizedIntelligence,
            "auto:balanced" => 0.50 * reliability + 0.25 * speed + 0.25 * normalizedIntelligence,
            "auto:smart" => 0.35 * reliability + 0.10 * speed + 0.55 * normalizedIntelligence,
            "auto:fast" => 0.35 * reliability + 0.55 * speed + 0.10 * normalizedIntelligence,
            "auto:reliable" => 0.70 * reliability + 0.15 * speed + 0.15 * normalizedIntelligence,
            _ => 0.50 * reliability + 0.25 * speed + 0.25 * normalizedIntelligence
        };
    }

    /// <summary>
    /// Get the weight configuration for a given router type.
    /// </summary>
    public static (double reliability, double speed, double intelligence) GetWeights(string routerType)
    {
        return routerType switch
        {
            "auto" or "auto:balanced" => (0.50, 0.25, 0.25),
            "auto:smart" => (0.35, 0.10, 0.55),
            "auto:fast" => (0.35, 0.55, 0.10),
            "auto:reliable" => (0.70, 0.15, 0.15),
            _ => (0.50, 0.25, 0.25)
        };
    }

    /// <summary>
    /// Filter models based on hard criteria from the spec:
    /// - enabled, key healthy, not cooling down, supports tools/vision if needed,
    /// - context large enough
    /// </summary>
    public static bool IsModelAvailable(
        ModelInfo model,
        bool isKeyValid,
        bool isModelEnabled,
        bool isNotCooling,
        bool? requiresTools,
        bool? requiresVision,
        int minContextLength)
    {
        ArgumentNullException.ThrowIfNull(model);
        // Hard filters first (as per spec section 5)
        if (!isModelEnabled) return false;
        if (!isKeyValid) return false;
        if (!isNotCooling) return false;

        // Check tool support if required
        if (requiresTools.HasValue && requiresTools.Value && !model.SupportsTools) return false;

        // Check vision support if required
        if (requiresVision.HasValue && requiresVision.Value && !model.SupportsVision) return false;

        // Check context length (0 = unlimited / unspecified by provider)
        if (model.ContextLength > 0 && model.ContextLength < minContextLength) return false;

        return true;
    }

    /// <summary>
    /// Select the best model from available options using the router strategy.
    /// </summary>
    public static ModelInfo SelectBestModel(
        IReadOnlyList<ModelInfo> availableModels,
        string routerType,
        Func<ModelInfo, double>? getReliability,
        Func<ModelInfo, double>? getSpeed,
        Func<ModelInfo, double>? getIntelligence,
        bool? requiresTools,
        bool? requiresVision,
        int minContextLength = 0)
    {
        // First, filter models by hard criteria
        var filtered = availableModels.Where(m =>
            IsModelAvailable(m, true, true, true, requiresTools, requiresVision, minContextLength)
        ).ToList();

        if (filtered.Count == 0) return ModelInfo.Empty;

        // Score each model
        var scored = filtered.Select(m => new ScoredModel
        {
            Model = m,
            Score = ScoreModel(
                getReliability?.Invoke(m) ?? 0.8,  // default reliability
                getSpeed?.Invoke(m) ?? 0.8,        // default speed
                getIntelligence?.Invoke(m) ?? m.Rank,  // fall back to model rank
                routerType
            )
        }).ToList();

        // Sort by score descending
        var sorted = scored.OrderByDescending(s => s.Score).ToList();

        return sorted.First().Model;
    }

    /// <summary>
    /// Returns realistic initial (Reliability, Speed) priors based on provider hosting speed
    /// and model size/tier before live request telemetry has been recorded.
    /// </summary>
    public static (double Reliability, double Speed) GetDefaultMetrics(string? provider, string? modelId)
    {
        var p = (provider ?? string.Empty).Trim().ToUpperInvariant();
        var id = modelId ?? string.Empty;

        var reliability = p switch
        {
            "GOOGLE" => 0.91,
            "GROQ" => 0.91,
            "CEREBRAS" => 0.90,
            "MISTRAL" => 0.90,
            "OPENROUTER" => 0.90,
            "VERCEL" => 0.90,
            "NVIDIA" => 0.88,
            "CLOUDFLARE" => 0.87,
            "HUGGINGFACE" => 0.85,
            _ => 0.90
        };

        var speed = p switch
        {
            "CEREBRAS" => 0.88,
            "GROQ" => 0.86,
            "GOOGLE" => 0.84,
            "MISTRAL" => 0.81,
            "VERCEL" => 0.80,
            "OPENROUTER" => 0.79,
            "NVIDIA" => 0.77,
            "CLOUDFLARE" => 0.76,
            "HUGGINGFACE" => 0.74,
            _ => 0.80
        };

        if (id.Contains("flash-lite", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("lightning", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("-nano", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("-mini", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("8b", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("7b", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("3b", StringComparison.OrdinalIgnoreCase))
        {
            speed += 0.03;
        }
        else if (id.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("haiku", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("27b", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("32b", StringComparison.OrdinalIgnoreCase))
        {
            speed += 0.02;
        }
        else if (id.Contains("pro", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("opus", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("ultra", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("max", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("405b", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("480b", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("550b", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("deepseek-r1", StringComparison.OrdinalIgnoreCase))
        {
            speed -= 0.04;
        }

        return (Math.Clamp(reliability, 0.2, 0.99), Math.Clamp(speed, 0.35, 0.99));
    }

    private sealed class ScoredModel
    {
        public ModelInfo Model { get; set; } = ModelInfo.Empty;
        public double Score { get; set; }
    }
}