using System;
using System.Collections.Generic;
using Xunit;
using ModelHub.Core;

namespace ModelHub.UnitTests;

public class RouterTests
{
    [Fact]
    public void SmartRouter_ScoreModel_AutoBalanced()
    {
        // Arrange
        double reliability = 0.9;
        double speed = 0.8;
        double intelligence = 90; // rank 90

        // Act
        var score = SmartRouter.ScoreModel(reliability, speed, intelligence, "auto");

        // Assert: 0.50 * 0.9 + 0.25 * 0.8 + 0.25 * 0.9 = 0.45 + 0.20 + 0.225 = 0.875
        Assert.Equal(0.875, score, 3);
    }

    [Fact]
    public void SmartRouter_ScoreModel_AutoSmart()
    {
        // Arrange
        double reliability = 0.9;
        double speed = 0.8;
        double intelligence = 90;

        // Act
        var score = SmartRouter.ScoreModel(reliability, speed, intelligence, "auto:smart");

        // Assert: 0.35 * 0.9 + 0.10 * 0.8 + 0.55 * 0.9 = 0.315 + 0.08 + 0.495 = 0.89
        Assert.Equal(0.89, score, 3);
    }

    [Fact]
    public void SmartRouter_ScoreModel_AutoFast()
    {
        // Arrange
        double reliability = 0.9;
        double speed = 0.8;
        double intelligence = 90;

        // Act
        var score = SmartRouter.ScoreModel(reliability, speed, intelligence, "auto:fast");

        // Assert: 0.35 * 0.9 + 0.55 * 0.8 + 0.10 * 0.9 = 0.315 + 0.44 + 0.09 = 0.845
        Assert.Equal(0.845, score, 3);
    }

    [Fact]
    public void SmartRouter_ScoreModel_AutoReliable()
    {
        // Arrange
        double reliability = 0.9;
        double speed = 0.8;
        double intelligence = 90;

        // Act
        var score = SmartRouter.ScoreModel(reliability, speed, intelligence, "auto:reliable");

        // Assert: 0.70 * 0.9 + 0.15 * 0.8 + 0.15 * 0.9 = 0.63 + 0.12 + 0.135 = 0.885
        Assert.Equal(0.885, score, 3);
    }

    [Fact]
    public void SmartRouter_GetWeights_ReturnsCorrectWeights()
    {
        // Act & Assert
        Assert.Equal((0.50, 0.25, 0.25), SmartRouter.GetWeights("auto"));
        Assert.Equal((0.50, 0.25, 0.25), SmartRouter.GetWeights("auto:balanced"));
        Assert.Equal((0.35, 0.10, 0.55), SmartRouter.GetWeights("auto:smart"));
        Assert.Equal((0.35, 0.55, 0.10), SmartRouter.GetWeights("auto:fast"));
        Assert.Equal((0.70, 0.15, 0.15), SmartRouter.GetWeights("auto:reliable"));
    }

    [Fact]
    public void SmartRouter_IsModelAvailable_FiltersCorrectly()
    {
        // Arrange
        var model = new ModelInfo
        {
            ModelId = "test-model",
            DisplayName = "Test Model",
            ContextLength = 4096,
            MaxOutputTokens = 2048,
            SupportsTools = true,
            SupportsVision = false,
            IsFree = false,
            Rank = 50
        };

        // Act & Assert - All requirements met
        Assert.True(SmartRouter.IsModelAvailable(model, true, true, true, true, false, 4096));

        // Missing tool support on a model without tools
        var noToolsModel = new ModelInfo
        {
            ModelId = "no-tools",
            DisplayName = "No Tools Model",
            ContextLength = 4096,
            MaxOutputTokens = 2048,
            SupportsTools = false,
            SupportsVision = false,
            IsFree = false,
            Rank = 50
        };
        Assert.False(SmartRouter.IsModelAvailable(noToolsModel, true, true, true, true, false, 4096));

        // Model disabled
        Assert.False(SmartRouter.IsModelAvailable(model, true, false, true, true, false, 4096));

        // Key invalid
        Assert.False(SmartRouter.IsModelAvailable(model, false, true, true, true, false, 4096));

        // On cooldown
        Assert.False(SmartRouter.IsModelAvailable(model, true, true, false, true, false, 4096));

        // Context too small
        Assert.False(SmartRouter.IsModelAvailable(model, true, true, true, true, false, 8192));

        // Vision required but not supported
        Assert.False(SmartRouter.IsModelAvailable(model, true, true, true, false, true, 4096));
    }
}

public class ErrorClassifierTests
{
    [Fact]
    public void Classify_400_ReturnsReturnToClient()
    {
        var response = new UpstreamResponse { StatusCode = 400 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.ReturnToClient, action);
    }

    [Fact]
    public void Classify_401_ReturnsMarkKeyInvalid()
    {
        var response = new UpstreamResponse { StatusCode = 401 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.MarkKeyInvalid, action);
    }

    [Fact]
    public void Classify_402_ReturnsCoolDownModel()
    {
        var response = new UpstreamResponse { StatusCode = 402 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.CoolDownModel, action);
    }

    [Fact]
    public void Classify_403_ReturnsMarkKeyInvalid()
    {
        var response = new UpstreamResponse { StatusCode = 403 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.MarkKeyInvalid, action);
    }

    [Fact]
    public void Classify_404_ReturnsMarkModelUnavailable()
    {
        var response = new UpstreamResponse { StatusCode = 404 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.MarkModelUnavailable, action);
    }

    [Fact]
    public void Classify_429_ReturnsEscalateRateLimit()
    {
        var response = new UpstreamResponse { StatusCode = 429 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.EscalateRateLimit, action);
    }

    [Fact]
    public void Classify_500_ReturnsCoolDownModel()
    {
        var response = new UpstreamResponse { StatusCode = 500 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.CoolDownModel, action);
    }

    [Fact]
    public void Classify_503_ReturnsCoolDownModel()
    {
        var response = new UpstreamResponse { StatusCode = 503 };
        var action = ErrorClassifier.Classify(response);
        Assert.Equal(FailoverAction.CoolDownModel, action);
    }
}

public class FallbackLoopTests
{
    [Fact]
    public void ProcessResponse_400_ReturnsReturnToClient()
    {
        var response = new UpstreamResponse { StatusCode = 400 };
        var action = FallbackLoop.ProcessResponse(response, "model-1", 1, 8, out _);
        Assert.Equal(FailoverAction.ReturnToClient, action);
    }

    [Fact]
    public void ProcessResponse_401_ReturnsMarkKeyInvalid()
    {
        var response = new UpstreamResponse { StatusCode = 401 };
        var action = FallbackLoop.ProcessResponse(response, "model-1", 1, 8, out _);
        Assert.Equal(FailoverAction.MarkKeyInvalid, action);
    }

    [Fact]
    public void ProcessResponse_429_SetsCooldown()
    {
        var response = new UpstreamResponse { StatusCode = 429 };
        var action = FallbackLoop.ProcessResponse(response, "model-1", 1, 8, out var cooldown);
        Assert.Equal(FailoverAction.EscalateRateLimit, action);
        Assert.NotNull(cooldown);
    }
}