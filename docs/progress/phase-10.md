# Phase 10: Security Audit & Hardening — Complete

## Implemented Controls & Fixes

1. **Single-Instance Mutex (`src/ModelHub.Infrastructure/SingleInstanceGuard.cs`, `src/ModelHub.App/App.xaml.cs`)**
   - Enforces a single instance per Windows user SID via `Local\ModelHub.SingleInstance.<UserSID>` named `Mutex` + `EventWaitHandle` window activation signaling.
   - Wired `LoggingConfig.CreateLogger(...)` into `App.OnStartup` and `Log.CloseAndFlush()` into `App.Dispose`.

2. **SID-Based Directory ACLs (`src/ModelHub.Infrastructure/ModelHubDbContext.cs`)**
   - Upgraded data directory ACL enforcement to disable inherited permissions (`SetAccessRuleProtection(true, false)`) and grant `FullControl` exclusively to `WindowsIdentity.GetCurrent().User` (`SecurityIdentifier`) with `ContainerInherit | ObjectInherit`.

3. **Secret Redaction Expansion (`src/ModelHub.Infrastructure/LoggingConfig.cs`)**
   - Fixed regex character classes (`[a-zA-Z0-9_-]{20,}`) so `sk-proj-...`, `gsk_...`, `hf_...`, `nvapi-...`, `xai-...`, `AIza...`, `csk-...`, JWTs, `Authorization: Bearer ...`, `x-goog-api-key: ...`, and URL query parameters (`?key=`, `?token=`, `?api_key=`) are always redacted to `[REDACTED]`.

4. **Security Audit Documentation (`docs/security.md`)**
   - Documented DPAPI encryption, zero-log policy, ACLs, loopback/origin guards, CLI `ArgumentList` isolation, and NuGet `NU1903` (`SQLitePCLRaw.lib.e_sqlite3 2.1.11` / `GHSA-2m69-gcr7-jv3q`) mitigation analysis.

## Verification

- `ModelHub.App` (full solution graph): `Build succeeded. 1 Warning(s), 0 Error(s)` (`NU1903` advisory on `SQLitePCLRaw.lib.e_sqlite3 2.1.11`)
- `XunitRunner.exe` (`Build succeeded. 0 Warning(s), 0 Error(s)`):
  - `ModelHub.UnitTests`: `86 passed, 0 failed` (including `SecurityAuditTests`)
  - `ModelHub.IntegrationTests`: `36 passed, 0 failed`
  - **TOTAL**: `122 passed, 0 failed`
