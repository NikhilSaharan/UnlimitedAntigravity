# Phase 6: Smart Router & Failover Engine - Progress Report

## Completed

### Full 13-Row Failover Matrix (`src/ModelHub.Core/FailoverAndStickyRouting.cs`, `ErrorClassifier.cs`)
- Added `FailoverPolicy.Evaluate(UpstreamResponse response, int priorStrikes)` implementing all matrix rows:
  - `Cancelled` -> `ReturnToClient` (no retry)
  - `400 BadRequest` -> `ReturnToClient` (no retry)
  - `400 ModelSpecificBadRequest` -> `TryDifferentModel` (60s model cooldown)
  - `401 InvalidKey` -> `MarkKeyInvalid` (credential invalid)
  - `402 PaymentRequired` -> `CoolDownModel` (whole-credential 24h cooldown)
  - `403 ModelNotAllowed` -> `CoolDownModel` (24h model cooldown) / unclassified `403` -> `MarkKeyInvalid`
  - `404` / `410 ModelUnavailable` -> `MarkModelUnavailable` + background catalog refresh
  - `413` / `422 PayloadTooLarge` -> `TryDifferentModel`
  - `408` / `409` / `5xx TimeoutOrServerError` -> `CoolDownModel` (90s)
  - `429 Retry-After` -> honor header seconds
  - `429 RateLimitMinute` -> escalated cooldown ladder (`120s -> 600s -> 3600s -> 86400s`)
  - `429 DailyQuotaExhausted` -> 24h cooldown (`86400s`)
  - `NetworkError` / `Unknown` -> 60s cooldown, try next candidate
- Updated `ErrorClassifier.Classify` to delegate directly to `FailoverPolicy.Evaluate`.

### Persistent SQLite Cooldown Escalation & Credential Cooldowns (`src/ModelHub.Infrastructure/ModelHubDbContext.cs`)
- Updated `IsOnCooldown` to check both `(credential_id, model_id)` and whole-credential `'*'` cooldowns.
- Added `GetCooldownStrikes`, `SetCredentialCooldown`, and `ClearCooldown` (resetting strikes after successful completions).

### Sticky Session Manager (`src/ModelHub.Core/FailoverAndStickyRouting.cs`, `src/ModelHub.Gateway/ChatCompletionService.cs`)
- Implemented `StickySessionManager` (30m TTL, max 2000 entries) resolving sessions by `X-Session-Id`, linked `tool_call_id`, or hashed conversation root (never storing raw prompt text).
- Wired sticky session promotion, strike-based escalation, and whole-credential cooldowns into `ChatCompletionService`.

### Tests Added
- `tests/ModelHub.UnitTests/FailoverMatrixAndRouterTests.cs`: Verifies all failover matrix rows, 429 escalation ladder, `Retry-After`, SQLite strike tracking/reset, virtual router mode differentiation (`auto:fast` vs `auto:smart`), and sticky tool-loop binding.
- `tests/ModelHub.IntegrationTests/FailoverAndStreamingIntegrationTests.cs`: Proves **no failover post-TTFB** (mid-stream error after first SSE token forwards error frame + `[DONE]` without invoking backup provider), pre-TTFB silent failover on SSE error frames, and sticky multi-turn tool-loop pinning across rank shifts.
