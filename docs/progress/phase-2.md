# Phase 2: Secure Storage Hardening - Progress Report

## Completed

### Database Schema & DPAPI Encryption
- SQLite database auto-creates at `%LOCALAPPDATA%\ModelHub\modelhub.db`
- Tables: `credentials`, `models`, `cooldowns`, `request_logs`, `settings`
- Windows DPAPI (CurrentUser scope) with app-specific entropy (`ModelHub-DPAPI-Entropy-v1`)
- Schema versioning with migration support

### Local API Key Management
- 32 cryptographically random bytes, Base64-encoded
- Constant-time verification via `CryptographicOperations.FixedTimeEquals`
- Regeneration support with immediate invalidation of old key

### Credential Operations
- `UpsertCredential` - stores DPAPI-encrypted secret blob
- `GetCredentials` - returns metadata only (no decryption)
- `GetCredentialWithSecret` - **NEW**: decrypts on-demand for provider adapters
- `TryGetDecryptedSecret` - **NEW**: safe decryption returning null on corrupt blob
- `UpdateCredentialStatus` - tracks validation state (Valid/Invalid/Unknown)
- `SetCredentialEnabled` / `DeleteCredential`

### Model Catalog
- Full CRUD for model records with all spec fields
- Persists across app restarts (verified in tests)

### Cooldowns & Rate Limits
- Per credential+model cooldown tracking in SQLite
- `IsOnCooldown` / `SetCooldown` with strike counting

### Request Logging (Zero-Content Policy)
- Logs metadata only: timestamps, provider, model, status codes, latency, token counts, failover reasons
- **Never** logs prompt/response content (verified in tests)

### Directory ACL Hardening
- Constructor attempts to restrict `%LOCALAPPDATA%\ModelHub\` to current user only

### Secret Redaction in Logs
- Serilog sink with regex patterns for all 9 provider key formats
- Redacts: `sk-...`, `sk-or-...`, `gsk_...`, `nvapi-...`, `hf_...`, JWTs, `Authorization: Bearer`, `x-goog-api-key`

## Hardening Tests Added (`SecureStorageHardeningTests.cs`)

| Test | Verifies |
|------|----------|
| `NoPlaintextSecrets_InDatabaseFile` | Raw DB file contains no plaintext API keys |
| `CorruptBlob_ThrowsOrReturnsNull_NotCrash` | Corrupt DPAPI blob handled gracefully |
| `DPAPI_RoundTrip_OnWindows` | Protect/Unprotect works on Windows |
| `Credential_Status_Updated_AfterValidation` | Status transitions work |
| `MultipleCredentials_SameProvider_AllStored` | Multiple keys per provider supported |
| `Model_Catalog_Persists_AcrossContext` | Data survives app restart |
| `RequestLogs_NoPromptOrResponseContent` | Zero-content logging enforced |
| `LocalApiKey_ConstantTimeVerification` | Timing-safe comparison used |
| `Database_ACL_RestrictedToCurrentUser` | Directory permissions set |

## Exit Gate Status

| Requirement | Status |
|-------------|--------|
| Tests prove round-trip encryption | ✅ Unit test written |
| No plaintext key bytes in any file | ✅ Test verifies |
| Corrupt blob handling | ✅ TryGetDecryptedSecret returns null |
| Constant-time API key comparison | ✅ CryptographicOperations.FixedTimeEquals |
| Settings + local key generation | ✅ EnsureLocalApiKey / RegenerateLocalApiKey |

## Files Modified
- `src/ModelHub.Infrastructure/ModelHubDbContext.cs` - Added `TryGetDecryptedSecret`, `GetCredentialWithSecret`
- `tests/ModelHub.UnitTests/SecureStorageHardeningTests.cs` - 9 hardening tests

## Next Phase (Phase 3): Provider Adapters
Ready to scaffold all 9 provider adapters with:
- Provider-specific validation endpoints
- Quirks handling (Cloudflare account ID, Google thought signatures, NVIDIA parallel_tool_calls=false, etc.)
- SSE parser for streaming responses