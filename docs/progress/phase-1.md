# Phase 1: Skeleton - Progress Report

## Completed

### Solution Structure
- Created `ModelHub.sln` (MSBuild Format 12.0) and `ModelHub.slnx` (lightweight)
- 6 core projects created and referenced correctly:
  1. **ModelHub.Core** - Domain interfaces, routing, failover, error classification
  2. **ModelHub.Providers** - Provider adapter interfaces and base classes
  3. **ModelHub.Gateway** - ASP.NET Core Minimal API (Kestrel) on 127.0.0.1:3101
  4. **ModelHub.Infrastructure** - SQLite + DPAPI secure storage, logging with redaction
  5. **ModelHub.Antigravity** - agy-byom CLI automation wrapper
  6. **ModelHub.App** - WPF host with React WebView2 UI, tray icon

### Core Logic Implemented
- `ILlmProvider` interface with 4 methods (Descriptor, ValidateKeyAsync, ListModelsAsync, SendChatAsync)
- `ErrorClassifier` with full 13-row failover matrix from spec
- `FallbackLoop` with attempt tracking and cooldown logic
- `RateLimitService` with exponential backoff and daily quota handling
- `SmartRouter` with 5 virtual router weight configurations:
  - `auto` / `auto:balanced`: 0.50 reliability, 0.25 speed, 0.25 intelligence
  - `auto:smart`: 0.35 reliability, 0.10 speed, 0.55 intelligence
  - `auto:fast`: 0.35 reliability, 0.55 speed, 0.10 intelligence
  - `auto:reliable`: 0.70 reliability, 0.15 speed, 0.15 intelligence

### Secure Storage (ModelHubDbContext)
- SQLite database at `%LOCALAPPDATA%\ModelHub\modelhub.db`
- Windows DPAPI encryption with app-specific entropy for credentials
- Tables: credentials, models, cooldowns, request_logs, settings
- Local API key generation (32 random bytes, Base64, constant-time verification)
- Schema versioning with migration support

### Logging with Secret Redaction
- Serilog configured with regex-based redaction for:
  - OpenAI-style keys (`sk-...`)
  - OpenRouter (`sk-or-...`)
  - Groq (`gsk_...`)
  - NVIDIA (`nvapi-...`)
  - Hugging Face (`hf_...`)
  - JWT tokens
  - `Authorization: Bearer ...` headers
  - `x-goog-api-key` headers

### Unit Tests
- DatabaseTests: Round-trip credential encryption/decryption, model CRUD, local API key, cooldowns, request logging
- CoreLogicTests: Router scoring for all 5 virtual models, model availability filters, error classification, fallback logic

## Test Output
**Cannot run `dotnet test` in current environment** due to:
- .NET CLI telemetry registry access blocked (SecurityException)
- NuGet.Config permissions denied in `%APPDATA%`

## Open Issues
1. Build system environment needs fixing (registry/permissions) before CI can run
2. Provider adapters (Phase 3) not yet implemented - only interfaces exist
3. Gateway endpoints (Phase 5) not yet implemented
4. React UI (Phase 8) not yet scaffolded

## Next Phase (Phase 2) - Secure Storage
Already substantially complete in ModelHubDbContext. Need to:
- Add integration tests with real DPAPI (requires Windows)
- Verify no plaintext keys in database files
- Add corrupt blob handling tests

## Files Created in This Phase
```
src/
├── ModelHub.sln
├── ModelHub.slnx
├── NuGet.config
├── global.json
├── ModelHub.Core/
│   ├── ModelHub.Core.csproj
│   ├── ModelHub.Core.cs
│   ├── ErrorClassifier.cs
│   ├── RateLimitService.cs
│   └── SmartRouter.cs
├── ModelHub.Providers/
│   └── ModelHub.Providers.csproj
├── ModelHub.Gateway/
│   └── ModelHub.Gateway.csproj
├── ModelHub.Infrastructure/
│   ├── ModelHub.Infrastructure.csproj
│   ├── ModelHubDbContext.cs
│   └── LoggingConfig.cs
├── ModelHub.Antigravity/
│   └── ModelHub.Antigravity.csproj
└── ModelHub.App/
    └── ModelHub.App.csproj
tests/
├── ModelHub.UnitTests/
│   ├── ModelHub.UnitTests.csproj
│   ├── DatabaseTests.cs
│   └── CoreLogicTests.cs
└── ModelHub.IntegrationTests/
    └── ModelHub.IntegrationTests.csproj
```