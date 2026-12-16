using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using ModelHub.Core;
using Serilog;

namespace ModelHub.Infrastructure;

/// <summary>
/// Secure database layer using SQLite + Windows DPAPI for credential encryption.
/// </summary>
public sealed class ModelHubDbContext : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly byte[] _entropy;
    private readonly Lock _sync = new();
    private bool _disposed;

    // Database schema version
    private const int SchemaVersion = 1;

    /// <summary>
    /// True if the database recovered from SQLITE_CORRUPT or SQLITE_NOTADB on open.
    /// </summary>
    public bool RecoveredFromCorruption { get; private set; }

    /// <summary>
    /// Path to the quarantined corrupt database file when recovery occurred.
    /// </summary>
    public string? LastRecoveryBackupPath { get; private set; }

    /// <summary>
    /// True if strict user-only ACL protection was verified on the data directory.
    /// </summary>
    public bool IsDirectoryAclHardened { get; private set; }

    /// <summary>
    /// Non-empty warning if strict ACL hardening could not be verified (only when requireStrictAcl is false).
    /// </summary>
    public string? DirectoryAclWarning { get; private set; }

    public ModelHubDbContext(string? dataPath = null, bool? requireStrictAcl = null)
    {
        var enforceStrictAcl = requireStrictAcl ?? string.IsNullOrWhiteSpace(dataPath);
        string dbPath;
        string dbDir;
        if (!string.IsNullOrWhiteSpace(dataPath))
        {
            if (dataPath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            {
                dbPath = Path.GetFullPath(dataPath);
                dbDir = Path.GetDirectoryName(dbPath) ?? Path.GetTempPath();
            }
            else
            {
                dbDir = Path.GetFullPath(dataPath);
                dbPath = Path.Combine(dbDir, "modelhub.db");
            }
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            dbDir = Path.Combine(appData, "ModelHub");
            dbPath = Path.Combine(dbDir, "modelhub.db");
        }

        Directory.CreateDirectory(dbDir);

        (IsDirectoryAclHardened, DirectoryAclWarning) = ApplyAndVerifyDirectoryAcl(dbDir, enforceStrictAcl);

        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate };
        _connection = new SqliteConnection(csb.ToString());

        // App-specific entropy for DPAPI (stored in app, not user-configurable)
        _entropy = Encoding.UTF8.GetBytes("ModelHub-DPAPI-Entropy-v1");

        try
        {
            OpenAndInitialize(_connection);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            // SQLITE_CORRUPT (11) or SQLITE_NOTADB (26): quarantine corrupt file + WAL/SHM companions and recover cleanly
            try { _connection.Dispose(); } catch (SqliteException) { }
            SqliteConnection.ClearAllPools();

            LastRecoveryBackupPath = QuarantineCorruptDatabaseFiles(dbPath);
            RecoveredFromCorruption = true;
            Log.Warning(
                "Detected corrupt SQLite database at {DbPath} (code {Code}); quarantined to {BackupPath} and initialized clean database.",
                dbPath,
                ex.SqliteErrorCode,
                LastRecoveryBackupPath);

            _connection = new SqliteConnection(csb.ToString());
            OpenAndInitialize(_connection);
        }
    }

    private void OpenAndInitialize(SqliteConnection conn)
    {
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }
        InitializeSchema();
        MigrateIfNeeded();
    }

    private static string? QuarantineCorruptDatabaseFiles(string dbPath)
    {
        var stamp = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..6]}";
        string? primaryBackup = null;

        if (File.Exists(dbPath))
        {
            primaryBackup = $"{dbPath}.corrupt.{stamp}.bak";
            File.Move(dbPath, primaryBackup, overwrite: false);
        }

        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var companion = dbPath + suffix;
            if (File.Exists(companion))
            {
                var companionBackup = $"{dbPath}{suffix}.corrupt.{stamp}.bak";
                File.Move(companion, companionBackup, overwrite: false);
            }
        }

        return primaryBackup;
    }

    private static (bool Hardened, string? Warning) ApplyAndVerifyDirectoryAcl(string dbDir, bool requireStrictAcl)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, "NTFS ACL hardening is only applicable on Windows.");
        }

        try
        {
            var dirInfo = new DirectoryInfo(dbDir);
            var currentUserSid = WindowsIdentity.GetCurrent().User
                ?? throw new IdentityNotMappedException("Unable to resolve current Windows user SID for directory ACL hardening.");

            var sec = dirInfo.GetAccessControl();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                currentUserSid,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow);
            sec.ResetAccessRule(rule);
            dirInfo.SetAccessControl(sec);

            // Verify the resulting ACL strictly enforces protected user-only access
            var verified = dirInfo.GetAccessControl();
            if (!verified.AreAccessRulesProtected)
            {
                throw new UnauthorizedAccessException($"Directory ACL inheritance protection failed on '{dbDir}'.");
            }

            var rules = verified.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (System.Security.AccessControl.FileSystemAccessRule applied in rules)
            {
                if (applied.IdentityReference is not SecurityIdentifier sid || !sid.Equals(currentUserSid))
                {
                    throw new UnauthorizedAccessException($"Unexpected ACL principal '{applied.IdentityReference}' remains on '{dbDir}'.");
                }
            }

            return (true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IdentityNotMappedException)
        {
            Log.Error(ex, "Failed to apply or verify strict user-only ACL on data directory {Directory}", dbDir);
            if (requireStrictAcl)
            {
                throw;
            }
            return (false, ex.Message);
        }
        catch (PlatformNotSupportedException ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Create tables if they don't exist.
    /// </summary>
    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS credentials (
                id TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                label TEXT NOT NULL,
                secret_blob BLOB NOT NULL,
                account_id TEXT NULL,
                status TEXT NOT NULL DEFAULT 'Unknown',
                enabled INTEGER NOT NULL DEFAULT 1,
                last_checked TEXT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS models (
                provider TEXT NOT NULL,
                model_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                context_length INTEGER NOT NULL DEFAULT 4096,
                max_output INTEGER NOT NULL DEFAULT 4096,
                supports_tools INTEGER NOT NULL DEFAULT 0,
                supports_vision INTEGER NOT NULL DEFAULT 0,
                is_free INTEGER NOT NULL DEFAULT 0,
                enabled INTEGER NOT NULL DEFAULT 1,
                rank INTEGER NOT NULL DEFAULT 50,
                last_seen TEXT NOT NULL,
                PRIMARY KEY (provider, model_id)
            );

            CREATE TABLE IF NOT EXISTS cooldowns (
                credential_id TEXT NOT NULL,
                model_id TEXT NOT NULL,
                until TEXT NOT NULL,
                reason TEXT NOT NULL,
                strikes INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (credential_id, model_id)
            );

            CREATE TABLE IF NOT EXISTS request_logs (
                id TEXT PRIMARY KEY,
                timestamp TEXT NOT NULL,
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                status_code INTEGER NOT NULL,
                latency_ms INTEGER NOT NULL,
                ttfb_ms INTEGER NOT NULL,
                prompt_tokens INTEGER NOT NULL DEFAULT 0,
                completion_tokens INTEGER NOT NULL DEFAULT 0,
                attempts INTEGER NOT NULL DEFAULT 1,
                failover_reason TEXT NULL
            );
        ";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Run schema migrations if needed.
    /// </summary>
    private void MigrateIfNeeded()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = 'schema_version'";
        var result = cmd.ExecuteScalar();
        var currentVersion = result is not null && int.TryParse(result.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

        if (currentVersion >= SchemaVersion)
        {
            return;
        }

        Log.Information("Migrating database from version {From} to {To}", currentVersion, SchemaVersion);
        using var tx = _connection.BeginTransaction();
        for (var nextVersion = currentVersion + 1; nextVersion <= SchemaVersion; nextVersion++)
        {
            ApplyMigrationStep(nextVersion, tx);
        }

        using var insertCmd = _connection.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText = "INSERT OR REPLACE INTO settings (key, value) VALUES ('schema_version', @v);";
        insertCmd.Parameters.AddWithValue("@v", SchemaVersion);
        insertCmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static void ApplyMigrationStep(int targetVersion, SqliteTransaction tx)
    {
        _ = tx;
        // Ordered schema migrations for targetVersion >= 2 will execute atomically inside tx.
        if (targetVersion == 1)
        {
            return;
        }
    }

    // ==================== DPAPI Helpers ====================

    /// <summary>
    /// Encrypt data using Windows DPAPI (CurrentUser scope) with app-specific entropy.
    /// </summary>
    public byte[] Protect(byte[] data)
    {
        return ProtectedData.Protect(data, _entropy, DataProtectionScope.CurrentUser);
    }

    /// <summary>
    /// Decrypt data using Windows DPAPI.
    /// </summary>
    public byte[] Unprotect(byte[] data)
    {
        return ProtectedData.Unprotect(data, _entropy, DataProtectionScope.CurrentUser);
    }

    // ==================== Credentials ====================

    /// <summary>
    /// Add or update a provider credential.
    /// </summary>
    public void UpsertCredential(string id, string provider, string label, byte[] secretBlob, string? accountId = null)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO credentials (id, provider, label, secret_blob, account_id, status, enabled, last_checked, created_at)
                VALUES (@id, @provider, @label, @blob, @accountId, 'Unknown', 1, NULL, @created);
            ";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@provider", provider);
            cmd.Parameters.AddWithValue("@label", label);
            cmd.Parameters.AddWithValue("@blob", Protect(secretBlob));
            cmd.Parameters.AddWithValue("@accountId", (object?)accountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Get all credentials for a provider (or all providers if null).
    /// </summary>
    public IReadOnlyList<CredentialRecord> GetCredentials(string? provider = null)
    {
        var list = new List<CredentialRecord>();
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            if (provider != null)
            {
                cmd.CommandText = "SELECT id, provider, label, secret_blob, account_id, status, enabled, last_checked, created_at FROM credentials WHERE provider = @p";
                cmd.Parameters.AddWithValue("@p", provider);
            }
            else
            {
                cmd.CommandText = "SELECT id, provider, label, secret_blob, account_id, status, enabled, last_checked, created_at FROM credentials";
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new CredentialRecord
                {
                    Id = reader.GetString(0),
                    Provider = reader.GetString(1),
                    Label = reader.GetString(2),
                    SecretBlob = (byte[])reader.GetValue(3),
                    AccountId = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Status = reader.GetString(5),
                    Enabled = reader.GetInt32(6) == 1,
                    LastChecked = reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    CreatedAt = DateTime.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                });
            }
        }
        return list;
    }

    /// <summary>
    /// Update credential status after validation.
    /// </summary>
    public void UpdateCredentialStatus(string id, string status)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE credentials SET status = @status, last_checked = @now WHERE id = @id";
            cmd.Parameters.AddWithValue("@status", status);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Enable/disable a credential.
    /// </summary>
    public void SetCredentialEnabled(string id, bool enabled)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE credentials SET enabled = @e WHERE id = @id";
            cmd.Parameters.AddWithValue("@e", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Delete a credential.
    /// </summary>
    public void DeleteCredential(string id)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM credentials WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // ==================== Models ====================

    /// <summary>
    /// Upsert a model record.
    /// </summary>
    public void UpsertModel(ModelRecord model)
    {
        ArgumentNullException.ThrowIfNull(model);
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO models 
                (provider, model_id, display_name, context_length, max_output, supports_tools, supports_vision, is_free, enabled, rank, last_seen)
                VALUES (@provider, @modelId, @display, @ctx, @maxOut, @tools, @vision, @free, @enabled, @rank, @seen);
            ";
            cmd.Parameters.AddWithValue("@provider", model.Provider);
            cmd.Parameters.AddWithValue("@modelId", model.ModelId);
            cmd.Parameters.AddWithValue("@display", model.DisplayName);
            cmd.Parameters.AddWithValue("@ctx", model.ContextLength);
            cmd.Parameters.AddWithValue("@maxOut", model.MaxOutput);
            cmd.Parameters.AddWithValue("@tools", model.SupportsTools ? 1 : 0);
            cmd.Parameters.AddWithValue("@vision", model.SupportsVision ? 1 : 0);
            cmd.Parameters.AddWithValue("@free", model.IsFree ? 1 : 0);
            cmd.Parameters.AddWithValue("@enabled", model.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@rank", model.Rank);
            cmd.Parameters.AddWithValue("@seen", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Get all enabled models for a provider.
    /// </summary>
    public IReadOnlyList<ModelRecord> GetModels(string? provider = null, bool? enabled = null)
    {
        var list = new List<ModelRecord>();
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT provider, model_id, display_name, context_length, max_output, supports_tools, supports_vision, is_free, enabled, rank, last_seen
                FROM models
                WHERE (@p IS NULL OR provider = @p)
                  AND (@e IS NULL OR enabled = @e)";
            cmd.Parameters.AddWithValue("@p", (object?)provider ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@e", enabled.HasValue ? (enabled.Value ? 1 : 0) : DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ModelRecord
                {
                    Provider = reader.GetString(0),
                    ModelId = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    ContextLength = reader.GetInt32(3),
                    MaxOutput = reader.GetInt32(4),
                    SupportsTools = reader.GetInt32(5) == 1,
                    SupportsVision = reader.GetInt32(6) == 1,
                    IsFree = reader.GetInt32(7) == 1,
                    Enabled = reader.GetInt32(8) == 1,
                    Rank = reader.GetInt32(9),
                    LastSeen = DateTime.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                });
            }
        }
        return list;
    }

    /// <summary>
    /// Atomically updates discovered models for a provider while preserving user-configured
    /// enabled flags and intelligence ranks on existing models, and removes stale models
    /// no longer advertised by the upstream provider.
    /// </summary>
    public void UpsertDiscoveredModels(string provider, IReadOnlyList<ModelRecord> models)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(models);

        lock (_sync)
        {
            var seenNow = DateTime.UtcNow.ToString("o");
            var activeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in models)
            {
                activeIds.Add(m.ModelId);
            }

            using var tx = _connection.BeginTransaction();

            using (var upsertCmd = _connection.CreateCommand())
            {
                upsertCmd.Transaction = tx;
                upsertCmd.CommandText = @"
                    INSERT INTO models
                    (provider, model_id, display_name, context_length, max_output, supports_tools, supports_vision, is_free, enabled, rank, last_seen)
                    VALUES (@provider, @modelId, @display, @ctx, @maxOut, @tools, @vision, @free, @enabled, @rank, @seen)
                    ON CONFLICT(provider, model_id) DO UPDATE SET
                        display_name = excluded.display_name,
                        context_length = excluded.context_length,
                        max_output = excluded.max_output,
                        supports_tools = excluded.supports_tools,
                        supports_vision = excluded.supports_vision,
                        is_free = excluded.is_free,
                        last_seen = excluded.last_seen;
                ";

                var pProvider = upsertCmd.Parameters.Add("@provider", SqliteType.Text);
                var pModelId = upsertCmd.Parameters.Add("@modelId", SqliteType.Text);
                var pDisplay = upsertCmd.Parameters.Add("@display", SqliteType.Text);
                var pCtx = upsertCmd.Parameters.Add("@ctx", SqliteType.Integer);
                var pMaxOut = upsertCmd.Parameters.Add("@maxOut", SqliteType.Integer);
                var pTools = upsertCmd.Parameters.Add("@tools", SqliteType.Integer);
                var pVision = upsertCmd.Parameters.Add("@vision", SqliteType.Integer);
                var pFree = upsertCmd.Parameters.Add("@free", SqliteType.Integer);
                var pEnabled = upsertCmd.Parameters.Add("@enabled", SqliteType.Integer);
                var pRank = upsertCmd.Parameters.Add("@rank", SqliteType.Integer);
                var pSeen = upsertCmd.Parameters.Add("@seen", SqliteType.Text);

                foreach (var model in models)
                {
                    pProvider.Value = provider;
                    pModelId.Value = model.ModelId;
                    pDisplay.Value = model.DisplayName;
                    pCtx.Value = model.ContextLength;
                    pMaxOut.Value = model.MaxOutput;
                    pTools.Value = model.SupportsTools ? 1 : 0;
                    pVision.Value = model.SupportsVision ? 1 : 0;
                    pFree.Value = model.IsFree ? 1 : 0;
                    pEnabled.Value = model.Enabled ? 1 : 0;
                    pRank.Value = model.Rank;
                    pSeen.Value = seenNow;
                    upsertCmd.ExecuteNonQuery();
                }
            }

            // Collect existing IDs and delete stale entries no longer returned by upstream
            var existingIds = new List<string>();
            using (var selectCmd = _connection.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = "SELECT model_id FROM models WHERE provider = @p";
                selectCmd.Parameters.AddWithValue("@p", provider);
                using var reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    existingIds.Add(reader.GetString(0));
                }
            }

            using (var deleteCmd = _connection.CreateCommand())
            {
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = "DELETE FROM models WHERE provider = @p AND model_id = @mid";
                var delProvider = deleteCmd.Parameters.Add("@p", SqliteType.Text);
                var delModelId = deleteCmd.Parameters.Add("@mid", SqliteType.Text);
                delProvider.Value = provider;

                foreach (var existing in existingIds)
                {
                    if (!activeIds.Contains(existing))
                    {
                        delModelId.Value = existing;
                        deleteCmd.ExecuteNonQuery();
                    }
                }
            }

            tx.Commit();
        }
    }

    /// <summary>
    /// Enable or disable a model in the catalog.
    /// </summary>
    public void SetModelEnabled(string provider, string modelId, bool enabled)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE models SET enabled = @e WHERE provider = @p AND model_id = @mid";
            cmd.Parameters.AddWithValue("@e", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@p", provider);
            cmd.Parameters.AddWithValue("@mid", modelId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Update a model's intelligence rank (clamped 1-100).
    /// </summary>
    public void SetModelRank(string provider, string modelId, int rank)
    {
        var clamped = Math.Clamp(rank, 1, 100);
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE models SET rank = @r WHERE provider = @p AND model_id = @mid";
            cmd.Parameters.AddWithValue("@r", clamped);
            cmd.Parameters.AddWithValue("@p", provider);
            cmd.Parameters.AddWithValue("@mid", modelId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Marks a model unavailable (disabled) after upstream 404/410.
    /// </summary>
    public void MarkModelUnavailable(string provider, string modelId) =>
        SetModelEnabled(provider, modelId, enabled: false);

    /// <summary>
    /// Deletes all discovered models for a provider (e.g. when all keys are removed).
    /// </summary>
    public void DeleteModelsForProvider(string provider)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM models WHERE provider = @p";
            cmd.Parameters.AddWithValue("@p", provider);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Gets enabled models whose provider currently has at least one enabled, non-invalid credential.
    /// </summary>
    public IReadOnlyList<ModelRecord> GetAvailableModels(
        bool? requiresTools = null,
        bool? onlyFree = null,
        string? provider = null)
    {
        var list = new List<ModelRecord>();
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT m.provider, m.model_id, m.display_name, m.context_length, m.max_output,
                       m.supports_tools, m.supports_vision, m.is_free, m.enabled, m.rank, m.last_seen
                FROM models m
                WHERE m.enabled = 1
                  AND (@p IS NULL OR m.provider = @p)
                  AND (@tools IS NULL OR m.supports_tools = @tools)
                  AND (@free IS NULL OR m.is_free = @free)
                  AND EXISTS (
                      SELECT 1 FROM credentials c
                      WHERE c.provider = m.provider
                        AND c.enabled = 1
                        AND c.status != 'Invalid'
                  )
                ORDER BY m.rank DESC, m.model_id ASC";
            cmd.Parameters.AddWithValue("@p", (object?)provider ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@tools", requiresTools.HasValue ? (requiresTools.Value ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("@free", onlyFree.HasValue ? (onlyFree.Value ? 1 : 0) : DBNull.Value);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ModelRecord
                {
                    Provider = reader.GetString(0),
                    ModelId = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    ContextLength = reader.GetInt32(3),
                    MaxOutput = reader.GetInt32(4),
                    SupportsTools = reader.GetInt32(5) == 1,
                    SupportsVision = reader.GetInt32(6) == 1,
                    IsFree = reader.GetInt32(7) == 1,
                    Enabled = reader.GetInt32(8) == 1,
                    Rank = reader.GetInt32(9),
                    LastSeen = DateTime.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                });
            }
        }
        return list;
    }

    // ==================== Cooldowns ====================

    /// <summary>
    /// Check if a credential+model (or the entire credential via '*') is on cooldown.
    /// </summary>
    public bool IsOnCooldown(string credentialId, string modelId)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT until FROM cooldowns WHERE credential_id = @cid AND (model_id = @mid OR model_id = '*')";
            cmd.Parameters.AddWithValue("@cid", credentialId);
            cmd.Parameters.AddWithValue("@mid", modelId);
            using var reader = cmd.ExecuteReader();
            var now = DateTime.UtcNow;
            while (reader.Read())
            {
                var until = DateTime.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                if (now < until)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Gets the recorded strike count for a credential+model cooldown.
    /// </summary>
    public int GetCooldownStrikes(string credentialId, string modelId)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT strikes FROM cooldowns WHERE credential_id = @cid AND model_id = @mid";
            cmd.Parameters.AddWithValue("@cid", credentialId);
            cmd.Parameters.AddWithValue("@mid", modelId);
            var result = cmd.ExecuteScalar();
            return result is null || result == DBNull.Value
                ? 0
                : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Set a cooldown and increment strike count.
    /// </summary>
    public void SetCooldown(string credentialId, string modelId, int seconds, string reason)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO cooldowns (credential_id, model_id, until, reason, strikes)
                VALUES (@cid, @mid, @until, @reason, 
                    COALESCE((SELECT strikes FROM cooldowns WHERE credential_id = @cid AND model_id = @mid), 0) + 1);
            ";
            cmd.Parameters.AddWithValue("@cid", credentialId);
            cmd.Parameters.AddWithValue("@mid", modelId);
            cmd.Parameters.AddWithValue("@until", DateTime.UtcNow.AddSeconds(seconds).ToString("o"));
            cmd.Parameters.AddWithValue("@reason", reason);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Applies a whole-credential cooldown (e.g. 402 Payment Required).
    /// </summary>
    public void SetCredentialCooldown(string credentialId, int seconds, string reason) =>
        SetCooldown(credentialId, "*", seconds, reason);

    /// <summary>
    /// Clears cooldown and strike history after a successful request.
    /// </summary>
    public void ClearCooldown(string credentialId, string modelId)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM cooldowns WHERE credential_id = @cid AND model_id = @mid";
            cmd.Parameters.AddWithValue("@cid", credentialId);
            cmd.Parameters.AddWithValue("@mid", modelId);
            cmd.ExecuteNonQuery();
        }
    }

    // ==================== Request Logs ====================

    /// <summary>
    /// Log a request (metadata only, no prompt/response content).
    /// </summary>
    public void LogRequest(RequestLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO request_logs (id, timestamp, provider, model, status_code, latency_ms, ttfb_ms, prompt_tokens, completion_tokens, attempts, failover_reason)
                VALUES (@id, @ts, @provider, @model, @status, @latency, @ttfb, @promptT, @completionT, @attempts, @failover);
            ";
            cmd.Parameters.AddWithValue("@id", entry.Id);
            cmd.Parameters.AddWithValue("@ts", entry.Timestamp.ToString("o"));
            cmd.Parameters.AddWithValue("@provider", entry.Provider);
            cmd.Parameters.AddWithValue("@model", entry.Model);
            cmd.Parameters.AddWithValue("@status", entry.StatusCode);
            cmd.Parameters.AddWithValue("@latency", entry.LatencyMs);
            cmd.Parameters.AddWithValue("@ttfb", entry.TtfbMs);
            cmd.Parameters.AddWithValue("@promptT", entry.PromptTokens);
            cmd.Parameters.AddWithValue("@completionT", entry.CompletionTokens);
            cmd.Parameters.AddWithValue("@attempts", entry.Attempts);
            cmd.Parameters.AddWithValue("@failover", (object?)entry.FailoverReason ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Get recent request logs.
    /// </summary>
    public IReadOnlyList<RequestLogEntry> GetRecentLogs(int limit = 500)
    {
        lock (_sync)
        {
            var list = new List<RequestLogEntry>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, timestamp, provider, model, status_code, latency_ms, ttfb_ms, prompt_tokens, completion_tokens, attempts, failover_reason FROM request_logs ORDER BY timestamp DESC LIMIT @lim";
            cmd.Parameters.AddWithValue("@lim", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new RequestLogEntry
                {
                    Id = reader.GetString(0),
                    Timestamp = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Provider = reader.GetString(2),
                    Model = reader.GetString(3),
                    StatusCode = reader.GetInt32(4),
                    LatencyMs = reader.GetInt32(5),
                    TtfbMs = reader.GetInt32(6),
                    PromptTokens = reader.GetInt32(7),
                    CompletionTokens = reader.GetInt32(8),
                    Attempts = reader.GetInt32(9),
                    FailoverReason = reader.IsDBNull(10) ? null : reader.GetString(10)
                });
            }
            return list;
        }
    }

    // ==================== Settings ====================

    /// <summary>
    /// Get a setting value.
    /// </summary>
    public string? GetSetting(string key)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = @k";
            cmd.Parameters.AddWithValue("@k", key);
            var result = cmd.ExecuteScalar();
            return result?.ToString();
        }
    }

    /// <summary>
    /// Set a setting value.
    /// </summary>
    public void SetSetting(string key, string value)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO settings (key, value) VALUES (@k, @v)";
            cmd.Parameters.AddWithValue("@k", key);
            cmd.Parameters.AddWithValue("@v", value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Returns all persisted key-value settings.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetAllSettings()
    {
        lock (_sync)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM settings";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                dict[reader.GetString(0)] = reader.GetString(1);
            }
            return dict;
        }
    }

    /// <summary>
    /// Clears all entries from the request activity log.
    /// </summary>
    public void ClearRequestLogs()
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM request_logs";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Deletes all credentials, models, cooldowns, request logs, and settings,
    /// then regenerates a fresh local API key.
    /// </summary>
    public string MasterWipe()
    {
        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                DELETE FROM credentials;
                DELETE FROM models;
                DELETE FROM cooldowns;
                DELETE FROM request_logs;
                DELETE FROM settings;
            ";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        return EnsureLocalApiKey();
    }

    /// <summary>
    /// Generate and store the local API key (32 random bytes).
    /// </summary>
    public string EnsureLocalApiKey()
    {
        const string keyName = "local_api_key";
        var existing = GetSetting(keyName);
        if (!string.IsNullOrEmpty(existing)) return existing;

        var bytes = RandomNumberGenerator.GetBytes(32);
        var base64 = Convert.ToBase64String(bytes);
        SetSetting(keyName, base64);
        return base64;
    }

    /// <summary>
    /// Regenerate the local API key.
    /// </summary>
    public string RegenerateLocalApiKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var base64 = Convert.ToBase64String(bytes);
        SetSetting("local_api_key", base64);
        return base64;
    }

    /// <summary>
    /// Verify local API key using constant-time comparison.
    /// </summary>
    public bool VerifyLocalApiKey(string providedKey)
    {
        if (string.IsNullOrEmpty(providedKey)) return false;
        var stored = GetSetting("local_api_key");
        if (string.IsNullOrEmpty(stored)) return false;

        Span<byte> storedBytes = stackalloc byte[64];
        Span<byte> providedBytes = stackalloc byte[64];
        if (!Convert.TryFromBase64String(stored, storedBytes, out var storedLen) ||
            !Convert.TryFromBase64String(providedKey, providedBytes, out var providedLen))
        {
            // Fallback to constant-time UTF-8 comparison if non-Base64 token is passed
            var storedUtf8 = Encoding.UTF8.GetBytes(stored);
            var providedUtf8 = Encoding.UTF8.GetBytes(providedKey);
            return CryptographicOperations.FixedTimeEquals(storedUtf8, providedUtf8);
        }

        return CryptographicOperations.FixedTimeEquals(storedBytes[..storedLen], providedBytes[..providedLen]);
    }

    /// <summary>
    /// Get decrypted secret for a credential. Returns null if credential not found or decryption fails.
    /// </summary>
    public byte[]? TryGetDecryptedSecret(string credentialId)
    {
        byte[] blob;
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT secret_blob FROM credentials WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", credentialId);
            var result = cmd.ExecuteScalar();
            if (result is null || result == DBNull.Value)
            {
                return null;
            }
            blob = (byte[])result;
        }

        try
        {
            return Unprotect(blob);
        }
        catch (CryptographicException)
        {
            // Corrupt or invalid DPAPI blob - return null instead of crashing
            return null;
        }
    }

    /// <summary>
    /// Get credential with decrypted secret (for provider adapters).
    /// Returns null if not found or decryption fails.
    /// </summary>
    public (CredentialRecord Record, byte[] Secret)? GetCredentialWithSecret(string credentialId)
    {
        CredentialRecord record;
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, provider, label, secret_blob, account_id, status, enabled, last_checked, created_at FROM credentials WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", credentialId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            record = new CredentialRecord
            {
                Id = reader.GetString(0),
                Provider = reader.GetString(1),
                Label = reader.GetString(2),
                SecretBlob = (byte[])reader.GetValue(3),
                AccountId = reader.IsDBNull(4) ? null : reader.GetString(4),
                Status = reader.GetString(5),
                Enabled = reader.GetInt32(6) == 1,
                LastChecked = reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                CreatedAt = DateTime.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            };
        }

        try
        {
            var secret = Unprotect(record.SecretBlob);
            return (record, secret);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                if (_connection is not null)
                {
                    SqliteConnection.ClearPool(_connection);
                    _connection.Dispose();
                }
                _disposed = true;
            }
        }
    }
}

// ==================== Data Records ====================

public sealed class CredentialRecord
{
    public string Id { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "DPAPI encrypted byte blob")]
    public byte[] SecretBlob { get; set; } = Array.Empty<byte>();
    public string? AccountId { get; set; }
    public string Status { get; set; } = "Unknown";
    public bool Enabled { get; set; }
    public DateTime? LastChecked { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class ModelRecord
{
    public string Provider { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int ContextLength { get; set; }
    public int MaxOutput { get; set; }
    public bool SupportsTools { get; set; }
    public bool SupportsVision { get; set; }
    public bool IsFree { get; set; }
    public bool Enabled { get; set; }
    public int Rank { get; set; }
    public DateTime LastSeen { get; set; }

    public static ModelRecord Empty => new();
}

public sealed class RequestLogEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public int LatencyMs { get; set; }
    public int TtfbMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int Attempts { get; set; }
    public string? FailoverReason { get; set; }
}