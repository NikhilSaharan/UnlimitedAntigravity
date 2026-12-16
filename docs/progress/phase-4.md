# Phase 4: Dynamic Model Discovery Catalog - Progress Report

## Completed

### Core Discovery Models & Filtering (`src/ModelHub.Core/ModelDiscovery.cs`, `ModelHub.Core.cs`)
- Added `ModelCatalogFilter`:
  - `IsSupportedChatModel` excludes embeddings (`embed`, `bge-`, `e5-`, `gte-`), audio/TTS/STT (`whisper`, `tts`, `stt`, `audio`, `speech`, `kokoro`, `playai-tts`), image generation (`dall-e`, `imagen`, `flux`, `stable-diffusion`, `sdxl`), moderation (`moderation`, `llama-guard`), and video (`veo-`, `sora`) models.
  - `NormalizeDefaults` fills missing `ContextLength` / `MaxOutputTokens` (4096 fallback), infers `SupportsTools` for major tool-capable model families when omitted by upstream `/models`, and computes initial intelligence rank (`1-100`).
- Added `IModelDiscoveryService`, `CredentialAddResult`, `ModelRefreshResult`, and `ProviderException` base class for cross-layer typed HTTP/provider error handling.

### Provider Metadata Parsing (`src/ModelHub.Providers/OpenAiCompatibleProviderBase.cs`)
- Enhanced `ParseOpenAiModelsResponse` to extract:
  - `SupportsTools` from `supported_parameters`, `supports_tools`, `capabilities.function_calling`, `capabilities.tools`, and `tags` (`"tool-use"`).
  - `SupportsVision` from `supports_vision`, `capabilities.vision`, `architecture.input_modalities`, `architecture.modality`, and `tags` (`"vision"`).
  - `IsFree` from `:free` suffix and zero-cost `pricing` objects (`prompt`/`input` == `0` and `completion`/`output` == `0`).
  - `ContextLength` and `MaxOutputTokens` across OpenRouter/Mistral/OpenAI/Vercel schema variants.

### Catalog Persistence (`src/ModelHub.Infrastructure/ModelHubDbContext.cs`)
- Added thread-safe `Lock _sync` and catalog operations:
  - `UpsertDiscoveredModels` (`ON CONFLICT(provider, model_id) DO UPDATE`) — updates metadata and `last_seen` while **preserving** user-configured `enabled` and `rank`, and prunes stale models no longer returned by upstream.
  - `SetModelEnabled`, `SetModelRank` (clamped `1..100`), `MarkModelUnavailable`, `DeleteModelsForProvider`.
  - `GetAvailableModels` returns enabled models filtered by active non-invalid provider credentials, tool support, and free status.

### Discovery Service & Daily Scheduler (`src/ModelHub.Infrastructure/ModelDiscoveryService.cs`, `DailyModelRefreshScheduler.cs`)
- Implemented `ModelDiscoveryService`:
  - `AddAndVerifyCredentialAsync`: DPAPI-encrypts and stores key, validates against provider endpoint, and immediately populates catalog on `KeyStatus.Valid` without requiring app restart.
  - `RefreshProviderAsync`: tries active provider keys, marks `401`/`403` keys as `Invalid`, filters non-chat models, normalizes defaults, and upserts atomically.
  - `RefreshAllAsync(onlyIfStale)`: refreshes all active providers, skipping if refreshed within 24 hours when `onlyIfStale = true`.
  - `RemoveCredential`: deletes key and cleans up models when the last credential for a provider is removed.
- Implemented `DailyModelRefreshScheduler` using `PeriodicTimer` for startup staleness check and 24-hour periodic refresh.

### Tests Added
- `tests/ModelHub.UnitTests/ModelDiscoveryTests.cs`: Unit tests for chat-model filtering (12 cases), normalization/tool inference, preference preservation & stale pruning across refreshes, and availability queries.
- `tests/ModelHub.IntegrationTests/ModelDiscoveryIntegrationTests.cs`: Contract tests for immediate catalog population on valid key add, 401 key rejection, 24h staleness skipping/refreshing, and cleanup on key removal.

## Verification
- Verified via `dotnet build src\ModelHub.sln` (0 errors) and `XunitRunner` across `ModelHub.UnitTests` + `ModelHub.IntegrationTests`.
