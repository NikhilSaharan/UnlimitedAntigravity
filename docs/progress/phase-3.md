# Phase 3: Provider Adapters - Progress Report

## Completed

### Core Domain Updates (`src/ModelHub.Core/ModelHub.Core.cs`, `ErrorClassifier.cs`)
- Added `KeyStatus` (`Unknown`, `Valid`, `Invalid`), `UpstreamErrorType`, `ToolCallInfo`, `ChatMessage`, `ModelInfo.Empty`, and `JsonExtensionData` support on `ChatRequest` and `ChatMessage`
- Fixed `ErrorClassifier.cs` enum usage so `ModelHub.Core` compiles cleanly

### SSE Parser & Typed Upstream Errors
- `src/ModelHub.Providers/SseParser.cs`: Async SSE parser handling split chunks across reads, SSE comments (`: keep-alive`), multi-line `data:`, `data: [DONE]`, and mid-stream JSON `{"error": ...}` objects
- `src/ModelHub.Providers/UpstreamErrorMapper.cs`: Maps HTTP status codes, `Retry-After` headers, and provider error bodies into `UpstreamErrorType` and `KeyStatus`; redacts API keys and `Bearer` tokens from error messages

### Provider Quirks Helpers
- `src/ModelHub.Providers/ThoughtSignatureCache.cs`: 30-minute TTL, 5000 max entries cache keyed by `tool_call_id` and `name + arguments`
- `src/ModelHub.Providers/JsonSchemaCleaner.cs`: Recursively strips unsupported JSON-Schema keywords (`$schema`, `additionalProperties`, `default`, `minLength`, etc.) for Google Gemini tools
- `src/ModelHub.Providers/OpenAiCompatibleProviderBase.cs`: Shared HTTP client (`AllowAutoRedirect = false`), compile-time base URLs, streaming/non-streaming dispatch, and quirk hooks

### All 9 Provider Adapters Implemented
1. `OpenRouterProvider` (`openrouter`) — validates via `GET /key`, sends `HTTP-Referer` & `X-Title: ModelHub`
2. `GoogleAiStudioProvider` (`google`) — validates via `GET /models`, 60 s timeout, strips unsupported JSON-Schema keywords, caches & re-injects `thought_signature`
3. `GroqProvider` (`groq`) — validates via `GET /models`, strips assistant `reasoning_content` from history
4. `CloudflareProvider` (`cloudflare`) — 32-hex Account ID validation, validates via `/user/tokens/verify` then `/accounts/{id}/tokens/verify`, lists via `/accounts/{id}/ai/models/search`, flattens array content (except user images), sends `""` instead of `null` on assistant tool-call messages, 60 s timeout
5. `NvidiaNimProvider` (`nvidia`) — validates via 1-token chat completion, forces `parallel_tool_calls=false` when tools exist, 180 s timeout
6. `CerebrasProvider` (`cerebras`) — validates via `GET /models`, strips assistant `reasoning_content` from history
7. `MistralProvider` (`mistral`) — validates via `GET /models`, strips assistant `reasoning_content` from history
8. `VercelAiGatewayProvider` (`vercel`) — validates via `GET /credits`
9. `HuggingFaceProvider` (`huggingface`) — validates via `GET https://huggingface.co/api/whoami-v2`
- `ProviderRegistry.CreateDefault(...)` registers all 9 providers

### Tests Written
- `tests/ModelHub.IntegrationTests/ProviderContractTests.cs`: Fake `HttpMessageHandler` contract tests for all 9 adapters (validation endpoints, 401 vs network error, model listing, OpenRouter headers, NVIDIA `parallel_tool_calls=false`, Groq/Cerebras/Mistral `reasoning_content` stripping, Cloudflare 32-hex + `/models/search`)
- `tests/ModelHub.UnitTests/SseAndQuirksTests.cs`: Split-chunk SSE parsing, comments, mid-stream error, `[DONE]`, schema keyword stripping, thought signature cache, and error redaction

## Test Output
- **Not run** in this sandbox: `dotnet build` failed with `NETSDK1004` because NuGet restore has not been run (`obj/project.assets.json` missing; sandbox has no NuGet access / `%APPDATA%\NuGet\NuGet.Config` is denied).

## Open Issues
- Run `dotnet restore src\ModelHub.sln` and `dotnet test tests\ModelHub.UnitTests\ModelHub.UnitTests.csproj` + `tests\ModelHub.IntegrationTests\ModelHub.IntegrationTests.csproj` in your local PowerShell to verify all Phase 3 tests pass.
