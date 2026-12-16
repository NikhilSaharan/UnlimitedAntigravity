using System;
using System.IO;
using System.Security.Cryptography;
using Xunit;
using ModelHub.Infrastructure;

namespace ModelHub.UnitTests;

public sealed class DatabaseTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _testDbPath;
    private readonly ModelHubDbContext _db;

    public DatabaseTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_test_{Guid.NewGuid()}");
        _testDbPath = Path.Combine(_testDir, "modelhub.db");
        _db = new ModelHubDbContext(_testDbPath);
    }

    [Fact]
    public void RoundTrip_Credential_EncryptedAndDecrypted()
    {
        // Arrange
        var id = Guid.NewGuid().ToString();
        var provider = "openrouter";
        var label = "Test Key";
        var secret = System.Text.Encoding.UTF8.GetBytes("sk-or-test123456789012345678901234");

        // Act - Upsert
        _db.UpsertCredential(id, provider, label, secret, null);

        // Act - Retrieve
        var creds = _db.GetCredentials(provider);
        var retrieved = creds.FirstOrDefault(c => c.Id == id);

        // Assert
        Assert.NotNull(retrieved);
        Assert.Equal(id, retrieved.Id);
        Assert.Equal(provider, retrieved.Provider);
        Assert.Equal(label, retrieved.Label);
        
        // Verify the secret is encrypted (not stored as plaintext)
        var storedBlob = retrieved.SecretBlob;
        var plaintext = System.Text.Encoding.UTF8.GetString(secret);
        var storedText = System.Text.Encoding.UTF8.GetString(storedBlob);
        Assert.NotEqual(plaintext, storedText); // Should be encrypted

        // Verify we can decrypt it back
        var decrypted = _db.Unprotect(storedBlob);
        Assert.Equal(secret, decrypted);
    }

    [Fact]
    public void RoundTrip_Model_StoredAndRetrieved()
    {
        // Arrange
        var model = new ModelRecord
        {
            Provider = "openrouter",
            ModelId = "anthropic/claude-3.5-sonnet",
            DisplayName = "Claude 3.5 Sonnet",
            ContextLength = 200000,
            MaxOutput = 8192,
            SupportsTools = true,
            SupportsVision = true,
            IsFree = false,
            Enabled = true,
            Rank = 90
        };

        // Act
        _db.UpsertModel(model);
        var models = _db.GetModels("openrouter", true);

        // Assert
        var retrieved = models.FirstOrDefault(m => m.ModelId == model.ModelId);
        Assert.NotNull(retrieved);
        Assert.Equal(model.Provider, retrieved.Provider);
        Assert.Equal(model.ModelId, retrieved.ModelId);
        Assert.Equal(model.DisplayName, retrieved.DisplayName);
        Assert.Equal(model.ContextLength, retrieved.ContextLength);
        Assert.Equal(model.MaxOutput, retrieved.MaxOutput);
        Assert.Equal(model.SupportsTools, retrieved.SupportsTools);
        Assert.Equal(model.SupportsVision, retrieved.SupportsVision);
        Assert.Equal(model.IsFree, retrieved.IsFree);
        Assert.Equal(model.Enabled, retrieved.Enabled);
        Assert.Equal(model.Rank, retrieved.Rank);
    }

    [Fact]
    public void LocalApiKey_GeneratedAndVerified()
    {
        // Act
        var key1 = _db.EnsureLocalApiKey();
        var key2 = _db.EnsureLocalApiKey(); // Should return same key

        // Assert
        Assert.NotNull(key1);
        Assert.Equal(key1, key2);
        Assert.True(_db.VerifyLocalApiKey(key1));
        Assert.False(_db.VerifyLocalApiKey("invalid-key"));
    }

    [Fact]
    public void LocalApiKey_Regenerated()
    {
        // Arrange
        var key1 = _db.EnsureLocalApiKey();

        // Act
        var key2 = _db.RegenerateLocalApiKey();

        // Assert
        Assert.NotEqual(key1, key2);
        Assert.True(_db.VerifyLocalApiKey(key2));
        Assert.False(_db.VerifyLocalApiKey(key1));
    }

    [Fact]
    public void Cooldown_SetAndChecked()
    {
        // Arrange
        var credId = "cred-1";
        var modelId = "model-1";

        // Act
        _db.SetCooldown(credId, modelId, 60, "rate_limit");
        var onCooldown = _db.IsOnCooldown(credId, modelId);

        // Assert
        Assert.True(onCooldown);
    }

    [Fact]
    public void RequestLog_LoggedAndRetrieved()
    {
        // Arrange
        var entry = new RequestLogEntry
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            Provider = "openrouter",
            Model = "anthropic/claude-3.5-sonnet",
            StatusCode = 200,
            LatencyMs = 150,
            TtfbMs = 50,
            PromptTokens = 100,
            CompletionTokens = 50,
            Attempts = 1,
            FailoverReason = null
        };

        // Act
        _db.LogRequest(entry);
        var logs = _db.GetRecentLogs(10);

        // Assert
        var retrieved = logs.FirstOrDefault(l => l.Id == entry.Id);
        Assert.NotNull(retrieved);
        Assert.Equal(entry.Provider, retrieved.Provider);
        Assert.Equal(entry.Model, retrieved.Model);
        Assert.Equal(entry.StatusCode, retrieved.StatusCode);
        Assert.Equal(entry.LatencyMs, retrieved.LatencyMs);
        Assert.Equal(entry.TtfbMs, retrieved.TtfbMs);
        Assert.Equal(entry.PromptTokens, retrieved.PromptTokens);
        Assert.Equal(entry.CompletionTokens, retrieved.CompletionTokens);
        Assert.Equal(entry.Attempts, retrieved.Attempts);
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