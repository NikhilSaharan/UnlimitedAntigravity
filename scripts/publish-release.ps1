param(
    [string]$OutputDir = "artifacts\release\win-x64",
    [switch]$Offline
)

$ErrorActionPreference = "Stop"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:MSBUILDDISABLENODEREUSE = "1"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $csproj = "src\ModelHub.App\ModelHub.App.csproj"

    if ($Offline) {
        dotnet restore $csproj -r win-x64 --source "$env:USERPROFILE\.nuget\packages" --source "packages" --ignore-failed-sources -p:NuGetAudit=false
    } else {
        dotnet restore $csproj -r win-x64
    }
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }

    if (Test-Path $OutputDir) {
        Remove-Item -Recurse -Force $OutputDir
    }
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

    dotnet publish $csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        --no-restore `
        -m:1 `
        --disable-build-servers `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $OutputDir

    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    Copy-Item -Force "THIRD_PARTY_NOTICES.md" (Join-Path $OutputDir "THIRD_PARTY_NOTICES.md")

    $exePath = Join-Path $OutputDir "ModelHub.exe"
    if (-not (Test-Path $exePath)) {
        throw "Expected single-file executable not found at $exePath"
    }

    $exeHash = (Get-FileHash $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $noticesHash = (Get-FileHash (Join-Path $OutputDir "THIRD_PARTY_NOTICES.md") -Algorithm SHA256).Hash.ToLowerInvariant()

    @(
        "$exeHash  ModelHub.exe"
        "$noticesHash  THIRD_PARTY_NOTICES.md"
    ) | Set-Content -Path (Join-Path $OutputDir "SHA256SUMS.txt") -Encoding UTF8

    $exeInfo = Get-Item $exePath
    $manifest = [ordered]@{
        name = "ModelHub"
        version = "1.0.0"
        runtime = "win-x64"
        selfContained = $true
        singleFile = $true
        builtAtUtc = (Get-Date).ToUniversalTime().ToString("o")
        executable = [ordered]@{
            file = "ModelHub.exe"
            sizeBytes = $exeInfo.Length
            sha256 = $exeHash
        }
        files = @(
            "ModelHub.exe",
            "THIRD_PARTY_NOTICES.md",
            "SHA256SUMS.txt"
        )
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $OutputDir "release-manifest.json") -Encoding UTF8

    Write-Host "Release published to $OutputDir"
    Write-Host "ModelHub.exe size: $([math]::Round($exeInfo.Length / 1MB, 2)) MB, SHA256: $exeHash"
}
finally {
    Pop-Location
}
