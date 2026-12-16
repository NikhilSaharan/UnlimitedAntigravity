using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using ModelHub.Infrastructure;
using Serilog;
using Xunit;

namespace ModelHub.UnitTests;

public sealed class SecurityAuditTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"modelhub_p10_sec_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void LoggingConfig_RedactsAllProviderKeyFormats_AndQueryTokens()
    {
        string[] secrets =
        [
            "sk-or-v1-1234567890abcdef1234567890abcdef12",
            "sk-proj-1234567890abcdef1234567890abcdef12",
            "gsk_1234567890abcdef1234567890abcdef1234",
            "nvapi-1234567890abcdef1234567890abcdef12",
            "hf_1234567890abcdef1234567890abcdef1234",
            "AIzaSyDummyKeyForRedactionTest1234567890123",
            "csk-1234567890abcdef1234567890abcdef",
            "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0In0.signaturevalue123"
        ];

        foreach (var secret in secrets)
        {
            var redacted = LoggingConfig.Redact($"Failed calling upstream with {secret} and ?key={secret}");
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
        }

        var headerRedacted = LoggingConfig.Redact("Authorization: Bearer my_secret_token_999 x-goog-api-key: goog_secret_999");
        Assert.DoesNotContain("my_secret_token_999", headerRedacted, StringComparison.Ordinal);
        Assert.DoesNotContain("goog_secret_999", headerRedacted, StringComparison.Ordinal);
    }

    [Fact]
    public void LoggingConfig_SerilogFileSink_NeverWritesPlaintextSecretsToDisk()
    {
        var logFile = Path.Combine(_tempDir, "audit.log");
        const string groqSecret = "gsk_audit_secret_value_12345678901234567890";
        const string googleSecret = "AIzaSyAuditSecretValue12345678901234567890";

        using (var logger = (IDisposable)LoggingConfig.CreateLogger(logFile))
        {
            var serilog = (ILogger)logger;
            serilog.Information("Attempted request with {Key1} and {Key2}", groqSecret, googleSecret);
        }

        var writtenFiles = Directory.GetFiles(_tempDir, "audit*.log");
        Assert.NotEmpty(writtenFiles);
        foreach (var file in writtenFiles)
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain(groqSecret, content, StringComparison.Ordinal);
            Assert.DoesNotContain(googleSecret, content, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SingleInstanceGuard_BlocksSecondInstance_AndSignalsPrimary()
    {
        var scope = $"Local\\ModelHub.Test.{Guid.NewGuid():N}";
        using var primary = new SingleInstanceGuard(scope);
        Assert.True(primary.IsPrimaryInstance);

        using var activated = new ManualResetEventSlim(false);
        primary.StartActivationListener(() => activated.Set());

        using var secondary = new SingleInstanceGuard(scope);
        Assert.False(secondary.IsPrimaryInstance);
        secondary.SignalPrimaryInstance();

        Assert.True(activated.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void DbContext_DirectoryAcl_IsProtectedAndRestrictedToCurrentUserSid()
    {
        var dbDir = Path.Combine(_tempDir, "vault");
        using var db = new ModelHubDbContext(dbDir);

        var dirInfo = new DirectoryInfo(dbDir);
        var sec = dirInfo.GetAccessControl();
        var currentSid = WindowsIdentity.GetCurrent().User;
        Assert.NotNull(currentSid);

        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var hasCurrentUserFullControl = false;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (sec.AreAccessRulesProtected)
            {
                Assert.Equal(currentSid, rule.IdentityReference);
            }
            if (currentSid.Equals(rule.IdentityReference) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl)
            {
                hasCurrentUserFullControl = true;
            }
        }
        Assert.True(hasCurrentUserFullControl);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
