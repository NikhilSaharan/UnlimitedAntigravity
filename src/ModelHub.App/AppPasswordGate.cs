using System;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using ModelHub.Infrastructure;

namespace ModelHub.App;

/// <summary>
/// Enforces a one-time machine- and Windows-user-bound password lock on startup.
/// Stores only a salted PBKDF2-SHA256 hash in code and a DPAPI-encrypted unlock token in SQLite.
/// </summary>
internal static class AppPasswordGate
{
    private const string UnlockSettingKey = "app_unlock_token";
    private const string SaltBase64 = "ABvI/xAGCXCZpOV7invzsg==";
    private const string HashBase64 = "z1hbrRMpahH9S+bkPqgu2Uexw+QSixkKY+5suyfKTRQ=";
    private const int Pbkdf2Iterations = 100_000;

    public static bool EnsureUnlocked(ModelHubDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (IsMachineUnlocked(db))
        {
            return true;
        }

        var prompt = new PasswordPromptWindow(VerifyPassword);
        if (prompt.ShowDialog() == true)
        {
            MarkMachineUnlocked(db);
            return true;
        }

        return false;
    }

    internal static bool VerifyPassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        var salt = Convert.FromBase64String(SaltBase64);
        var expectedHash = Convert.FromBase64String(HashBase64);
        var actualHash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    internal static bool IsMachineUnlocked(ModelHubDbContext db)
    {
        var tokenBase64 = db.GetSetting(UnlockSettingKey);
        if (string.IsNullOrWhiteSpace(tokenBase64))
        {
            return false;
        }

        try
        {
            var encrypted = Convert.FromBase64String(tokenBase64);
            var decrypted = db.Unprotect(encrypted);
            var payload = Encoding.UTF8.GetString(decrypted);
            var expected = BuildUnlockPayload();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(payload),
                Encoding.UTF8.GetBytes(expected));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            // Different machine or different Windows user account -> require password again
            return false;
        }
    }

    internal static void MarkMachineUnlocked(ModelHubDbContext db)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(BuildUnlockPayload());
        var encrypted = db.Protect(payloadBytes);
        db.SetSetting(UnlockSettingKey, Convert.ToBase64String(encrypted));
    }

    private static string BuildUnlockPayload()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        return $"{Environment.MachineName}|{sid}|{SaltBase64}";
    }
}
