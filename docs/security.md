# ModelHub Security Architecture & Audit Checklist (Phase 10)

## 1. Secret Storage & Encryption
- **DPAPI Vault (`ModelHubDbContext`):** All provider API keys are encrypted at rest with Windows `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` using app-specific entropy (`ModelHub-DPAPI-Entropy-v1`). Plaintext keys are never persisted to SQLite or configuration files.
- **Local Gateway API Key:** Generated via `RandomNumberGenerator.GetBytes(32)` and verified with constant-time `CryptographicOperations.FixedTimeEquals`.
- **Backup Exports:** `/api/ui/backup` excludes `local_api_key` and never exports provider `secret_blob` values.

## 2. Zero-Log Policy & Secret Redaction
- **Metadata-Only Telemetry (`request_logs`):** Records only `id`, `timestamp`, `provider`, `model`, `status_code`, `latency_ms`, `ttfb_ms`, `prompt_tokens`, `completion_tokens`, `attempts`, and `failover_reason`. Prompt and response bodies are never written to SQLite or log files.
- **Log & Error Redaction (`LoggingConfig`, `UpstreamErrorMapper`):** Redacts `sk-...`, `sk-or-...`, `xai-...`, `gsk_...`, `nvapi-...`, `hf_...`, `AIza...`, `csk-...`, JWTs (`eyJ...`), `Authorization: Bearer ...`, `x-goog-api-key: ...`, and URL query parameters (`?key=`, `?token=`, `?api_key=`) before any sink or error response is emitted.

## 3. Data Directory ACL & Single-Instance Hardening
- **SID-Based Directory ACL (`ModelHubDbContext`):** Disables inherited permissions (`SetAccessRuleProtection(true, false)`) on `%LOCALAPPDATA%\ModelHub`, grants `FullControl` exclusively to `WindowsIdentity.GetCurrent().User` with `ContainerInherit | ObjectInherit`, and re-reads/verifies the applied ACL. In default production mode (`dataPath == null` or `requireStrictAcl: true`), failing to enforce or verify strict user-only ACLs logs a security error and fails closed (`UnauthorizedAccessException`); explicit custom/test paths record `IsDirectoryAclHardened` and `DirectoryAclWarning` when degraded.
- **WAL/SHM-Safe Corruption Recovery (`ModelHubDbContext`):** On `SQLITE_CORRUPT`/`SQLITE_NOTADB`, quarantines `.db`, `-wal`, and `-shm` files with collision-safe timestamps before initializing a clean vault.
- **Single-Instance Mutex (`SingleInstanceGuard`):** Enforces one running desktop instance per Windows user via `Local\ModelHub.SingleInstance.<UserSID>` and activates the primary window on secondary launch.

## 4. Loopback Gateway & CLI Isolation
- **Loopback Only:** Kestrel binds strictly to `127.0.0.1`.
- **DNS Rebinding Protection:** Rejects non-loopback `Host` headers (`403 forbidden_host`).
- **CORS & Origin Isolation:** Rejects all `Origin` headers on `/v1/*` (`403 forbidden_origin`). UI management routes (`/api/ui/*`) allow only exact same-origin loopback and require per-boot `X-ModelHub-Ui-Token` or Bearer authentication.
- **Safe CLI & Verified Installer Execution (`ProcessRunner`, `AgyByomBridge`):** CLI commands execute via `ProcessStartInfo.ArgumentList` with timeout + process-tree termination on cancellation and pass local API keys via transient environment variables (`--api-key-env MODELHUB_LOCAL_API_KEY`). Automatic `agy-byom` installation downloads immutable tagged release archives over HTTPS, verifies exact SHA-256 checksums using `CryptographicOperations.FixedTimeEquals`, and enforces Zip-Slip path checks (no remote script `iex` execution).

## 5. NuGet Dependency Audit
- Direct NuGet packages across `src/*.csproj`:
  - `Microsoft.Data.Sqlite` `10.0.0`
  - `Microsoft.Web.WebView2` `1.0.2420.47`
  - `CommunityToolkit.Mvvm` `8.4.0`
  - `Serilog` `4.2.0`, `Serilog.Sinks.Console` `6.0.0`, `Serilog.Sinks.File` `6.0.0`, `Serilog.Enrichers.*`, `Serilog.Settings.Configuration` `8.0.0`
  - `System.Security.Cryptography.ProtectedData` `10.0.0`
- **Known Advisory Note (`NU1903`):** `Microsoft.Data.Sqlite` `10.0.0` pulls transitive `SQLitePCLRaw.lib.e_sqlite3` `2.1.11` (`GHSA-2m69-gcr7-jv3q`). Risk is mitigated in ModelHub because SQLite opens only the local user-ACL-protected `modelhub.db` created by the application itself (never untrusted external `.db` files or FTS3 queries). Suppressing `NU1903` from `WarningsAsErrors` is explicitly scoped in `.csproj` until `Microsoft.Data.Sqlite` updates its transitive `SQLitePCLRaw` pin.
