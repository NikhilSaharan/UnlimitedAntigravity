using System;
using System.IO;
using System.Text.Json;
using ModelHub.Core;
using ModelHub.Infrastructure;
using Xunit;

namespace ModelHub.UnitTests;

public sealed class FailoverMatrixAndRouterTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public FailoverMatrixAndRouterTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_p6_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    [Theory]
    [InlineData(400, UpstreamErrorType.BadRequest, FailoverAction.ReturnToClient, CooldownScope.None, 0)]
    [InlineData(400, UpstreamErrorType.ModelSpecificBadRequest, FailoverAction.TryDifferentModel, CooldownScope.CredentialAndModel, 60)]
    [InlineData(401, UpstreamErrorType.InvalidKey, FailoverAction.MarkKeyInvalid, CooldownScope.WholeCredential, 0)]
    [InlineData(402, UpstreamErrorType.PaymentRequired, FailoverAction.CoolDownModel, CooldownScope.WholeCredential, 86400)]
    [InlineData(403, UpstreamErrorType.ModelNotAllowed, FailoverAction.CoolDownModel, CooldownScope.CredentialAndModel, 86400)]
    [InlineData(404, UpstreamErrorType.ModelUnavailable, FailoverAction.MarkModelUnavailable, CooldownScope.GlobalModel, 0)]
    [InlineData(410, UpstreamErrorType.ModelUnavailable, FailoverAction.MarkModelUnavailable, CooldownScope.GlobalModel, 0)]
    [InlineData(413, UpstreamErrorType.PayloadTooLarge, FailoverAction.TryDifferentModel, CooldownScope.CredentialAndModel, 60)]
    [InlineData(422, UpstreamErrorType.PayloadTooLarge, FailoverAction.TryDifferentModel, CooldownScope.CredentialAndModel, 60)]
    [InlineData(408, UpstreamErrorType.TimeoutOrServerError, FailoverAction.CoolDownModel, CooldownScope.CredentialAndModel, 90)]
    [InlineData(503, UpstreamErrorType.TimeoutOrServerError, FailoverAction.CoolDownModel, CooldownScope.CredentialAndModel, 90)]
    [InlineData(429, UpstreamErrorType.DailyQuotaExhausted, FailoverAction.EscalateRateLimit, CooldownScope.CredentialAndModel, 86400)]
    [InlineData(0, UpstreamErrorType.Cancelled, FailoverAction.ReturnToClient, CooldownScope.None, 0)]
    [InlineData(0, UpstreamErrorType.NetworkError, FailoverAction.CoolDownModel, CooldownScope.CredentialAndModel, 60)]
    public void FailoverPolicy_AllMatrixRows_MatchSpec(
        int statusCode,
        UpstreamErrorType errorType,
        FailoverAction expectedAction,
        CooldownScope expectedScope,
        int expectedCooldownSeconds)
    {
        var resp = new UpstreamResponse
        {
            IsError = true,
            StatusCode = statusCode == 0 ? null : statusCode,
            UpstreamError = errorType
        };

        var decision = FailoverPolicy.Evaluate(resp);

        Assert.Equal(expectedAction, decision.Action);
        Assert.Equal(expectedScope, decision.Scope);
        Assert.Equal(expectedCooldownSeconds, decision.CooldownSeconds);
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(1, 600)]
    [InlineData(2, 3600)]
    [InlineData(3, 86400)]
    [InlineData(5, 86400)]
    public void FailoverPolicy_RateLimitEscalatesAcrossStrikes(int priorStrikes, int expectedSeconds)
    {
        var resp = new UpstreamResponse
        {
            IsError = true,
            StatusCode = 429,
            UpstreamError = UpstreamErrorType.RateLimitMinute
        };

        var decision = FailoverPolicy.Evaluate(resp, priorStrikes);

        Assert.Equal(FailoverAction.EscalateRateLimit, decision.Action);
        Assert.Equal(expectedSeconds, decision.CooldownSeconds);
    }

    [Fact]
    public void FailoverPolicy_RespectsRetryAfterHeaderOn429()
    {
        var resp = new UpstreamResponse
        {
            IsError = true,
            StatusCode = 429,
            UpstreamError = UpstreamErrorType.RateLimitMinute,
            RetryAfterSeconds = 42
        };

        var decision = FailoverPolicy.Evaluate(resp, priorStrikes: 2);
        Assert.Equal(FailoverAction.CoolDownModel, decision.Action);
        Assert.Equal(42, decision.CooldownSeconds);
    }

    [Fact]
    public void DbContext_StrikeEscalation_CredentialCooldown_AndReset()
    {
        Assert.Equal(0, _db.GetCooldownStrikes("cred-a", "m1"));

        _db.SetCooldown("cred-a", "m1", 120, "rate_limit");
        Assert.Equal(1, _db.GetCooldownStrikes("cred-a", "m1"));
        Assert.True(_db.IsOnCooldown("cred-a", "m1"));

        _db.SetCooldown("cred-a", "m1", 600, "rate_limit");
        Assert.Equal(2, _db.GetCooldownStrikes("cred-a", "m1"));

        _db.ClearCooldown("cred-a", "m1");
        Assert.Equal(0, _db.GetCooldownStrikes("cred-a", "m1"));
        Assert.False(_db.IsOnCooldown("cred-a", "m1"));

        // Whole-credential cooldown (402) blocks any model on that credential
        _db.SetCredentialCooldown("cred-b", 86400, "payment_required");
        Assert.True(_db.IsOnCooldown("cred-b", "any-model-x"));
        Assert.True(_db.IsOnCooldown("cred-b", "any-model-y"));
    }

    [Fact]
    public void SmartRouter_VirtualModes_SelectDifferentWinnersBasedOnWeights()
    {
        var fastModel = new ModelInfo { Provider = "cerebras", ModelId = "fast-small", ContextLength = 32768, SupportsTools = true, Rank = 50 };
        var smartModel = new ModelInfo { Provider = "openrouter", ModelId = "smart-large", ContextLength = 128000, SupportsTools = true, Rank = 98 };
        var models = new[] { fastModel, smartModel };

        double GetReliability(ModelInfo m) => 0.90;
        double GetSpeed(ModelInfo m) => m.ModelId == "fast-small" ? 0.99 : 0.30;

        var fastPick = SmartRouter.SelectBestModel(models, "auto:fast", GetReliability, GetSpeed, m => m.Rank, true, false);
        var smartPick = SmartRouter.SelectBestModel(models, "auto:smart", GetReliability, GetSpeed, m => m.Rank, true, false);

        Assert.Equal("fast-small", fastPick.ModelId);
        Assert.Equal("smart-large", smartPick.ModelId);
    }

    [Fact]
    public void StickySessionManager_PinsMultiTurnToolLoopByToolCallId()
    {
        var mgr = new StickySessionManager();
        var turn1Req = new ChatRequest
        {
            Model = "auto",
            Messages = new[] { new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement("read config") } }
        };

        var binding = new StickyBinding("google", "gemini-2.5-flash", "cred-g1");
        var toolCalls = new[] { new ToolCallInfo { Id = "call_abc_1", Name = "read_file", Arguments = "{}" } };
        mgr.Record(turn1Req, binding, toolCalls);

        var turn2Req = new ChatRequest
        {
            Model = "auto",
            Messages = new[]
            {
                new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement("different wrapper text") },
                new ChatMessage { Role = "tool", ToolCallId = "call_abc_1", Content = JsonSerializer.SerializeToElement("file body") }
            }
        };

        var resolved = mgr.TryResolve(turn2Req);
        Assert.NotNull(resolved);
        Assert.Equal("google", resolved.Provider);
        Assert.Equal("gemini-2.5-flash", resolved.ModelId);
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
