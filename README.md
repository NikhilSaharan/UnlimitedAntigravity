# ModelHub — Unlimited Antigravity

**ModelHub** lets you use **Google Antigravity** with **9 AI providers** (free tiers & your own API keys) with automatic model discovery, smart routing, and instant failover — so if one model hits a rate limit or goes down, ModelHub automatically switches to the next working model without breaking your workflow.

---

## Part 1: Guide for Normal Users (How to Download, Set Up & Use)

### 1. Download & Run (Zero Extra Installation)
* Go to the [**Releases**](../../releases) section on the right side of this GitHub page and download **`ModelHub.exe`**.
* **Nothing extra to install:** Everything the app needs is already packed inside that single `.exe` file. Just download it anywhere on a Windows 10/11 (64-bit) PC and double-click **`ModelHub.exe`** to open it.
* *(Note: If Windows SmartScreen shows a warning on first run, click **More info → Run anyway**.)*

### 2. Step-by-Step First-Time Setup

#### Step A: Add Your API Keys (`Providers` Tab)
1. Open the **`Providers`** tab on the left sidebar.
2. Click **`+ Add Key`** on any provider you want to use (each card also has a **`Get API Key ↗`** button that takes you straight to that provider's key page).
3. Paste your API key and save. ModelHub immediately validates the key and discovers the models available on that key.
   > You can add multiple providers (e.g., Google AI Studio + OpenRouter + Groq + NVIDIA NIM) — ModelHub combines all of them into one unified pool.

#### Step B: Refresh & Verify Working Models (`Models` Tab)
1. Go to the **`Models`** tab and click the single **`Refresh`** button in the top-right corner.
2. While the spinner runs, ModelHub automatically:
   * Fetches the latest model lists from all your connected providers.
   * Filters out non-chat models (embeddings, image/video/audio-only, safety guards).
   * Sends a quick live check to prune models that have `0` quota or are unavailable on your key.
   * Updates intelligence/speed/reliability scores.
   * Syncs the exact same working list into Antigravity.
3. You can also turn any individual model **`On`** or **`Off`** in this table — Antigravity updates automatically.

#### Step C: Connect Antigravity (`Connect` Tab)
1. Go to the **`Connect`** tab and click **`Connect Antigravity`**.
2. ModelHub automatically:
   * Installs/configures the local **`agy-byom`** bridge if it is not already installed.
   * Registers both smart routes (`auto`, `auto:balanced`, `auto:smart`, `auto:fast`, `auto:reliable`) and all your enabled individual models.
   * Unlocks the Orchestrator selector in Antigravity.
   * Creates an **`Unlimited Antigravity`** shortcut right on your Windows **Desktop**.

#### Step D: Launch & Pick Models in Antigravity
1. Double-click the **`Unlimited Antigravity`** shortcut on your Desktop to open Antigravity.
2. Open the model dropdown in Antigravity. You will see:
   * **Smart Auto Modes** at the top:
     * **`auto:balanced`** — 50% Reliability, 25% Speed, 25% Intelligence.
     * **`auto:smart`** — Prioritizes highest intelligence models first.
     * **`auto:fast`** — Prioritizes fastest response speed.
     * **`auto:reliable`** — Prioritizes highest uptime and stability.
   * **All Your Verified Models** below them (if you pick a specific model directly, requests go only to that model with no cross-model fallback).
3. **Main Picker vs. Orchestrator:**
   * **Main Picker** (top dropdown): Used for normal chat, writing code, and editing files.
   * **Orchestrator** (nested menu inside the dropdown): Used when Antigravity splits a big multi-step task into sub-agents.
   * You can set them independently — for example, **Main = `auto:reliable`** (fast & reliable replies) and **Orchestrator = `auto:smart`** (smartest planning).

---

### 3. Important: Does `ModelHub.exe` Need to Stay Open in the Background?

* **Yes — `ModelHub.exe` must stay running in the background whenever you use Antigravity with these models.**
  * Antigravity does not call Google/OpenRouter/Groq directly for your BYOK models; it sends requests to ModelHub, and ModelHub picks the best model, applies failover, and forwards the request.
  * If you completely quit `ModelHub.exe`, Antigravity will fail to reach those models until you open `ModelHub.exe` again.
* **You do NOT have to keep the window on your screen:**
  * By default, clicking the **`X`** (close) button on the ModelHub window **minimizes it quietly to the Windows System Tray** (bottom-right near the clock) instead of quitting.
  * To fully quit ModelHub, right-click its icon in the System Tray and click **Exit**.
  * **Recommended:** Go to **Settings** inside ModelHub and turn ON **Run on Windows startup** so ModelHub launches automatically in the background whenever you turn on your PC.

---

### 4. Supported Providers (9 Total)

| Provider | ID | Notes |
|---|---|---|
| **OpenRouter** | `openrouter` | Automatically filters to `:free` models & syncs intelligence benchmarks |
| **Google AI Studio** | `google` | Discovers Gemini/Gemma `generateContent` models & caches Gemini `thought_signature` for tool calls |
| **Groq** | `groq` | Ultra-fast inference; excludes guard/audio/non-chat models |
| **NVIDIA NIM** | `nvidia` | Free developer API catalog with tool-calling support |
| **Cloudflare Workers AI** | `cloudflare` | Requires API Token + Account ID |
| **Cerebras** | `cerebras` | High-speed inference models |
| **Mistral** | `mistral` | Mistral chat & coding models |
| **Vercel AI Gateway** | `vercel` | Unified OpenAI-compatible endpoint |
| **Hugging Face** | `huggingface` | Hugging Face Inference chat models |

---

## Part 2: Technical & Code Architecture (For Developers)

If you clone this repository to inspect, customize, or build the project yourself, here is how everything works under the hood.

### End-to-End Request & Sync Flow

```text
┌────────────────────────┐
│   Antigravity IDE      │  User selects auto:smart / auto:reliable / pinned model
└───────────┬────────────┘
            │ (1) Desktop shortcut launches via agy-byom hook
            ▼
┌────────────────────────┐
│   agy-byom Bridge      │  Local proxy registered with two providers:
│   (127.0.0.1:24180)    │   • modelhub-auto   (auto, auto:balanced, smart, fast, reliable)
└───────────┬────────────┘   • modelhub-pinned (all enabled chat model display names)
            │ (2) OpenAI-compatible POST /v1/chat/completions
            ▼
┌────────────────────────┐
│   ModelHub.Gateway     │  ASP.NET Core Minimal API bound strictly to 127.0.0.1:3101
│   ChatCompletionService│   • LoopbackSecurityMiddleware validates local Bearer key
└───────────┬────────────┘   • ResolveCandidates() matches virtual route or pinned model
            │                • StickySessionManager keeps session affinity when healthy
            ▼
┌────────────────────────┐
│   ModelHub.Core        │  SmartRouter scores candidates by strategy weights
│   SmartRouter &        │  FailoverPolicy evaluates upstream errors (up to 8 attempts):
│   FailoverPolicy       │   • 429/5xx/408 pre-TTFB → cooldown & retry next candidate
└───────────┬────────────┘   • 401 → mark key invalid | 404/0-quota → mark model unavailable
            │
            ▼
┌────────────────────────┐
│   ModelHub.Providers   │  Provider adapters translate payloads & quirks:
│                        │   • GoogleAiStudioProvider: strips unsupported JSON schema
│                        │     keywords + injects/caches tool_call thought_signature
│                        │   • OpenRouterProvider, NvidiaNimProvider, CloudflareProvider,
│                        │     StandardProviders (Groq, Cerebras, Mistral, Vercel, HF)
└────────────────────────┘
```

### Repository Structure & Key Components

1. **`src/ModelHub.Core`**
   * `SmartRouter.cs`: Scores enabled, non-cooling models using weighted Reliability, Speed, and Intelligence scores for `auto:balanced`, `auto:smart`, `auto:fast`, and `auto:reliable`.
   * `FailoverPolicy.cs`: Classifies HTTP/upstream errors (`RateLimitMinute`, `DailyQuotaExhausted`, `ModelUnavailable`, `InvalidKey`, `TimeoutOrServerError`) and decides retry vs. cooldown vs. client return.
   * `ModelCatalogFilter.cs`: Classifies models (`chat`, `image`, `audio`, `embedding`) and excludes guard/classifier/moderation/utility models (`prompt-guard`, `safeguard`, `gliner`, `decision`, `genie-`, etc.).

2. **`src/ModelHub.Providers`**
   * `ProviderRegistry.cs` & `StandardProviders.cs`: Registers all 9 providers.
   * `OpenAiCompatibleProviderBase.cs`: Shared HTTP transport, SSE streaming passthrough, tool-call parsing, and error classification (`UpstreamErrorMapper.cs`).
   * `GoogleAiStudioProvider.cs`: Fetches `/v1beta/models` supporting `generateContent`, handles Gemini tool-schema compatibility, and manages `ThoughtSignatureCache.cs` so multi-turn Antigravity tool calls do not fail on missing `thought_signature`.
   * `OpenRouterProvider.cs`, `NvidiaNimProvider.cs`, `CloudflareProvider.cs`: Provider-specific model parsing, free-tier filtering, and account ID handling.

3. **`src/ModelHub.Infrastructure`**
   * `ModelHubDbContext.cs`: SQLite storage (`%LOCALAPPDATA%\ModelHub\modelhub.db`) with **Windows DPAPI** (`ProtectedData.Protect` / `CurrentUser`) encryption for API keys, model catalog state, cooldown tracking, and metadata-only `request_logs`.
   * `ModelDiscoveryService.cs`: Orchestrates `RefreshAllAsync` and `AddAndVerifyCredentialAsync`. Probes chat models (`FilterAvailableChatModelsAsync`) to detect and prune zero-quota (`limit: 0`) or unusable models, and calls `OpenRouterBenchmarkService.cs` to sync live intelligence rankings.
   * `DailyModelRefreshScheduler.cs`: Background daily catalog refresh.

4. **`src/ModelHub.Gateway`**
   * `GatewayHost.cs` & `LoopbackSecurityMiddleware.cs`: Hosts Kestrel strictly on `127.0.0.1` with bearer/UI session token auth.
   * `ChatCompletionService.cs`: Handles `/v1/chat/completions`, virtual route resolution, sticky sessions, pre-TTFB failover (`MaxFailoverAttempts = 8`), and SSE streaming.
   * `UiManagementEndpoints.cs`: Management REST API (`/api/ui/*`) for providers, models, settings, logs, backup/wipe, and Antigravity sync. Triggers `ResyncAntigravityIfConnectedAsync` automatically on key add/delete, model refresh, bulk toggle, and single model toggle.
   * `wwwroot/` (`index.html`, `app.js`, `styles.css`): Embedded SPA rendered inside WebView2 with global button loading spinners and disable-while-running state.

5. **`src/ModelHub.Antigravity`**
   * `AgyByomBridge.cs`: Checks/auto-installs `agy-byom`, registers `modelhub-auto` and `modelhub-pinned`, runs `sync-antigravity --unlock-orchestrator`, `doctor`, and `test-tools`.
   * `DesktopShortcutService.cs`: Creates the `Unlimited Antigravity.lnk` desktop shortcut pointing to `%APPDATA%\agy-byom\launch-antigravity.cmd` (or `Antigravity.exe`).

6. **`src/ModelHub.App`**
   * `App.xaml.cs` & `MainWindow.xaml.cs`: WPF desktop shell with WebView2 host, single-instance guard (`SingleInstanceGuard.cs`), Windows startup registry toggle, System Tray icon (`MinimizeToTray`), and clean model display-name formatting (`FormatAntigravityModelName`).

---

### Building & Publishing from Source (Fresh Clone Guide)

#### 1. Prerequisites
* **Windows 10 / 11 (x64)**
* **[Git](https://git-scm.com/downloads)**
* **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (or newer)
* *(Note: You do **not** need to install `agy-byom` manually — ModelHub automatically installs and configures it when you click **Connect Antigravity**.)*

#### 2. Clone, Restore & Run Directly
```powershell
# 1. Clone the repository
git clone https://github.com/NikhilSaharan/UnlimitedAntigravity.git
cd UnlimitedAntigravity

# 2. Restore NuGet packages (downloads dependencies into local NuGet cache)
dotnet restore

# 3. Run the desktop app directly from source
dotnet run --project src/ModelHub.App/ModelHub.App.csproj
```

#### 3. Build Release & Run Tests
```powershell
dotnet build src/ModelHub.App/ModelHub.App.csproj -c Release
dotnet test
```

#### 4. Create `ModelHub.exe` (Publish)

* **Option A — Standalone Single-File EXE (Recommended for sharing / other PCs):**
  Bundles everything into one `ModelHub.exe` (~85 MB) that runs on any Windows x64 PC without installing .NET:
  ```powershell
  dotnet publish src/ModelHub.App/ModelHub.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o artifacts/release/standalone
  ```
  Output: `artifacts/release/standalone/ModelHub.exe`

* **Option B — Lightweight Build (Requires .NET 10 Desktop Runtime on target PC):**
  ```powershell
  dotnet publish src/ModelHub.App/ModelHub.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -o artifacts/release/win-x64
  ```
  Output: `artifacts/release/win-x64/ModelHub.exe` (+ supporting `.dll` files)

---

## Security & Privacy Notes
* **Localhost Only:** The gateway binds strictly to `127.0.0.1` — it is never exposed to your local network or the internet.
* **Encrypted Keys:** All provider API keys are encrypted with Windows DPAPI tied to your Windows user account.
* **Zero Prompt Logging:** Activity logs store only timestamps, model/provider names, latency, token counts, HTTP status codes, and failover reasons.
* **Never commit personal databases:** `.gitignore` excludes `*.db`, `packages/`, `bin/`, `obj/`, and `artifacts/`.
