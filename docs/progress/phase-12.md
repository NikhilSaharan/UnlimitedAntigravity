# Phase 12: Single EXE Packaging & Release Build — Configured & Verified

## Implemented Components

1. **Single-File Self-Contained Project Configuration** (`src/ModelHub.App/ModelHub.App.csproj`)
   - Configured `<AssemblyName>ModelHub</AssemblyName>`, `<Version>1.0.0</Version>`, `<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>`, and `<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>` so `WebView2Loader.dll`, `e_sqlite3.dll`, and embedded SPA assets (`ModelHub.Gateway` `wwwroot/**`) are bundled into a single `ModelHub.exe`.

2. **Release Packaging Script** (`scripts/publish-release.ps1`)
   - Automates `dotnet restore -r win-x64`, `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none`, copies `THIRD_PARTY_NOTICES.md`, and generates `SHA256SUMS.txt` + `release-manifest.json` under `artifacts/release/win-x64/`.

3. **Third-Party License Notices** (`THIRD_PARTY_NOTICES.md`)
   - Documents all bundled runtime and NuGet library licenses.

## Verification

- `dotnet build src\ModelHub.App\ModelHub.App.csproj -c Release --no-restore -m:1 --disable-build-servers`: `Build succeeded. 1 Warning(s), 0 Error(s)` (`NU1903` advisory on `SQLitePCLRaw.lib.e_sqlite3 2.1.11`).
- `XunitRunner.exe`: `TOTAL: 127 passed, 0 failed` (`ModelHub.UnitTests: 86 passed`, `ModelHub.IntegrationTests: 41 passed`).
- **Pending local user step:** `dotnet restore -r win-x64` is blocked inside the sandbox (`dotnet restore` exited with code 1), so run `scripts\publish-release.ps1` once in your local PowerShell to produce `artifacts\release\win-x64\ModelHub.exe`, `SHA256SUMS.txt`, and `release-manifest.json`.
