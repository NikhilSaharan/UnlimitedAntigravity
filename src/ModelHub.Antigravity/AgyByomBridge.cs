using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ModelHub.Antigravity;

public sealed record AntigravityBridgeStep(string Name, bool Success, string Message);

public sealed record AntigravityBridgeResult(
    bool Ok,
    string Status,
    string Message,
    string? ShortcutPath,
    IReadOnlyList<AntigravityBridgeStep> Steps);

/// <summary>
/// Orchestrates agy-byom CLI registration, Antigravity orchestrator sync,
/// diagnostics (doctor/test-tools), desktop shortcut creation, and clean disconnect.
/// </summary>
public sealed class AgyByomBridge
{
    public const string AutoProviderId = "modelhub-auto";
    public const string PinnedProviderId = "modelhub-pinned";
    public const int ByomGatewayPort = 24180;
    private const string ApiKeyEnvVar = "MODELHUB_LOCAL_API_KEY";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/minhdevtry/agy-byom/releases/latest";
    private const long MaxReleaseDownloadBytes = 150 * 1024 * 1024;

    private readonly IProcessRunner _runner;
    private readonly DesktopShortcutService _shortcuts;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly string? _installDirectoryOverride;
    private string _agyByomExecutable;

    public AgyByomBridge(
        IProcessRunner? runner = null,
        DesktopShortcutService? shortcuts = null,
        string? agyByomExecutable = null,
        HttpMessageHandler? httpHandler = null,
        string? installDirectoryOverride = null)
    {
        _runner = runner ?? new ProcessRunner();
        _shortcuts = shortcuts ?? new DesktopShortcutService(_runner);
        _httpHandler = httpHandler;
        _installDirectoryOverride = installDirectoryOverride;
        _agyByomExecutable = ResolveExecutable(agyByomExecutable);
    }

    private static string ResolveExecutable(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(localAppData, "agy-byom", "bin", "agy-byom.exe"),
            Path.Combine(localAppData, "Programs", "agy-byom", "agy-byom.exe"),
            Path.Combine(userProfile, ".local", "bin", "agy-byom.exe")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return "agy-byom";
    }

    /// <summary>
    /// Checks whether the agy-byom executable is installed in any known local path or on PATH.
    /// </summary>
    public bool IsInstalled()
    {
        var path = Path.IsPathRooted(_agyByomExecutable) ? _agyByomExecutable : ResolveExecutable(null);
        if (Path.IsPathRooted(path))
        {
            return File.Exists(path);
        }

        // Check PATH using 'where'
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "where",
                    Arguments = "agy-byom",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                }
            };
            proc.Start();
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Installs agy-byom from an immutable GitHub Release asset after verifying its
    /// SHA-256 digest against the release checksums asset (never executes mutable remote scripts).
    /// </summary>
    public async Task<AntigravityBridgeStep> InstallAgyByomAsync(CancellationToken ct = default)
    {
        if (_installDirectoryOverride is null && IsInstalled())
        {
            _agyByomExecutable = ResolveExecutable(null);
            return new AntigravityBridgeStep("install_agy_byom", true, "agy-byom is already installed.");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"modelhub-agybyom-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var http = _httpHandler is not null
                ? new HttpClient(_httpHandler, disposeHandler: false)
                : new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(60);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ModelHub/1.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            using var relResp = await http.GetAsync(new Uri(LatestReleaseApiUrl), ct).ConfigureAwait(false);
            if (!relResp.IsSuccessStatusCode)
            {
                return new AntigravityBridgeStep(
                    "install_agy_byom",
                    false,
                    $"Failed to query agy-byom release metadata (HTTP {(int)relResp.StatusCode}).");
            }

            var relJson = await relResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(relJson);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(tagName) ||
                !root.TryGetProperty("assets", out var assetsProp) ||
                assetsProp.ValueKind != JsonValueKind.Array)
            {
                return new AntigravityBridgeStep("install_agy_byom", false, "Release metadata missing immutable tag or assets.");
            }

            string? binaryAssetName = null;
            string? binaryAssetUrl = null;
            string? checksumAssetUrl = null;

            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var uProp) ? uProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                if (!Uri.TryCreate(url, UriKind.Absolute, out var assetUri) ||
                    !string.Equals(assetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (checksumAssetUrl is null &&
                    (name.Contains("checksum", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("sha256", StringComparison.OrdinalIgnoreCase)) &&
                    !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    checksumAssetUrl = url;
                }

                var isWinX64 = name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                               (name.Contains("amd64", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("x64", StringComparison.OrdinalIgnoreCase)) &&
                               (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

                if (binaryAssetUrl is null && isWinX64)
                {
                    binaryAssetName = name;
                    binaryAssetUrl = url;
                }
            }

            if (binaryAssetName is null || binaryAssetUrl is null || checksumAssetUrl is null)
            {
                return new AntigravityBridgeStep(
                    "install_agy_byom",
                    false,
                    $"Release {tagName} is missing a verified Windows x64 binary or SHA-256 checksum asset.");
            }

            var checksumsText = await DownloadBoundedStringAsync(http, new Uri(checksumAssetUrl), 1024 * 1024, ct).ConfigureAwait(false);
            var expectedHashHex = ExtractExpectedSha256(checksumsText, binaryAssetName);
            if (expectedHashHex is null)
            {
                return new AntigravityBridgeStep(
                    "install_agy_byom",
                    false,
                    $"No SHA-256 entry found for '{binaryAssetName}' in release {tagName} checksums.");
            }

            var downloadPath = Path.Combine(tempDir, Path.GetFileName(binaryAssetName));
            await DownloadBoundedFileAsync(http, new Uri(binaryAssetUrl), downloadPath, MaxReleaseDownloadBytes, ct).ConfigureAwait(false);

            var actualHashBytes = SHA256.HashData(await File.ReadAllBytesAsync(downloadPath, ct).ConfigureAwait(false));
            var expectedHashBytes = Convert.FromHexString(expectedHashHex);
            if (!CryptographicOperations.FixedTimeEquals(actualHashBytes, expectedHashBytes))
            {
                return new AntigravityBridgeStep(
                    "install_agy_byom",
                    false,
                    $"SHA-256 verification failed for '{binaryAssetName}' (expected {expectedHashHex}).");
            }

            var installDir = !string.IsNullOrWhiteSpace(_installDirectoryOverride)
                ? _installDirectoryOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy-byom", "bin");
            Directory.CreateDirectory(installDir);
            var targetExePath = Path.Combine(installDir, "agy-byom.exe");

            if (downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var foundExe = ExtractZipSafely(downloadPath, installDir, targetExePath);
                if (!foundExe)
                {
                    return new AntigravityBridgeStep(
                        "install_agy_byom",
                        false,
                        $"Verified archive '{binaryAssetName}' did not contain agy-byom.exe.");
                }
            }
            else
            {
                File.Copy(downloadPath, targetExePath, overwrite: true);
            }

            _agyByomExecutable = targetExePath;
            return new AntigravityBridgeStep(
                "install_agy_byom",
                true,
                $"agy-byom {tagName} installed after SHA-256 verification.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new AntigravityBridgeStep("install_agy_byom", false, $"Installation error: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<string> DownloadBoundedStringAsync(HttpClient http, Uri uri, int maxBytes, CancellationToken ct)
    {
        using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var rawStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var stream = rawStream.ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await rawStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Downloaded metadata exceeded {maxBytes} bytes.");
            }
            await ms.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task DownloadBoundedFileAsync(HttpClient http, Uri uri, string destinationPath, long maxBytes, CancellationToken ct)
    {
        using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var rawStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var stream = rawStream.ConfigureAwait(false);
        var rawFs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var fs = rawFs.ConfigureAwait(false);
        var buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            var read = await rawStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Downloaded release binary exceeded {maxBytes} bytes.");
            }
            await rawFs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static string? ExtractExpectedSha256(string checksumsText, string assetName)
    {
        var lines = checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            // Format: "<64-hex>  <filename>" or single-hash file "<64-hex>"
            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].Length != 64 || !IsHexString(parts[0]))
            {
                continue;
            }

            if (parts.Length == 1 ||
                string.Equals(Path.GetFileName(parts[^1].TrimStart('*')), assetName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].ToUpperInvariant();
            }
        }

        return null;
    }

    private static bool IsHexString(string value)
    {
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ExtractZipSafely(string zipPath, string installDir, string targetExePath)
    {
        var fullRoot = Path.GetFullPath(installDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var extractedExe = false;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
            if (!destinationPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes installation directory.");
            }

            if (string.Equals(entry.Name, "agy-byom.exe", StringComparison.OrdinalIgnoreCase))
            {
                entry.ExtractToFile(targetExePath, overwrite: true);
                extractedExe = true;
            }
        }

        return extractedExe;
    }

    /// <summary>
    /// Checks whether agy-byom CLI and Antigravity installation are available.
    /// </summary>
    public async Task<AntigravityBridgeStep> CheckPrerequisitesAsync(
        string? secretToRedact = null,
        CancellationToken ct = default)
    {
        try
        {
            var versionRes = await _runner.RunAsync(_agyByomExecutable, ["--version"], ct: ct).ConfigureAwait(false);
            if (!versionRes.Success)
            {
                var err = RedactSecret(versionRes.StandardError, secretToRedact);
                return new AntigravityBridgeStep(
                    "check_prerequisites",
                    false,
                    $"agy-byom exited with code {versionRes.ExitCode}: {err}".Trim());
            }

            var outText = RedactSecret(versionRes.StandardOutput, secretToRedact);
            return new AntigravityBridgeStep(
                "check_prerequisites",
                true,
                $"agy-byom available ({outText})");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new AntigravityBridgeStep(
                "check_prerequisites",
                false,
                $"agy-byom CLI not found on PATH: {RedactSecret(ex.Message, secretToRedact)}");
        }
    }

    /// <summary>
    /// Executes the full step-by-step registration pipeline:
    /// 1) Check agy-byom prerequisite
    /// 2) Register modelhub-auto and modelhub-pinned providers
    /// 3) Run agy-byom sync-antigravity --unlock-orchestrator
    /// 4) Run agy-byom doctor --json and agy-byom test-tools
    /// 5) Create "Unlimited Antigravity" desktop shortcut
    /// </summary>
    public async Task<AntigravityBridgeResult> ConnectAsync(
        Uri gatewayBaseUri,
        string localApiKey,
        IReadOnlyList<string>? pinnedModels = null,
        string? shortcutOutputDir = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(gatewayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(localApiKey);

        var steps = new List<AntigravityBridgeStep>();
        var baseV1Url = new Uri(gatewayBaseUri, "/v1").ToString().TrimEnd('/');
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ApiKeyEnvVar] = localApiKey
        };

        // 1. Prerequisites (Auto-install if missing on real host)
        var prereq = await CheckPrerequisitesAsync(localApiKey, ct).ConfigureAwait(false);
        if (!prereq.Success && _runner is ProcessRunner && !IsInstalled())
        {
            var installRes = await InstallAgyByomAsync(ct).ConfigureAwait(false);
            steps.Add(installRes);
            if (!installRes.Success)
            {
                return new AntigravityBridgeResult(false, "install_failed", installRes.Message, null, steps);
            }
            prereq = await CheckPrerequisitesAsync(localApiKey, ct).ConfigureAwait(false);
        }
        steps.Add(prereq);
        if (!prereq.Success)
        {
            return new AntigravityBridgeResult(false, "missing_prerequisite", prereq.Message, null, steps);
        }

        // 2a. Register modelhub-auto (defer sync to step 3 to avoid settings-sync.lock contention)
        var autoArgs = new List<string>
        {
            "add-provider",
            "--id", AutoProviderId,
            "--name", "ModelHub Auto",
            "--api", "openai-compatible",
            "--auth", "bearer",
            "--base-url", baseV1Url,
            "--api-key-env", ApiKeyEnvVar,
            "--model", "auto,auto:balanced,auto:smart,auto:fast,auto:reliable",
            "--json"
        };
        var autoRes = await RunRedactedStepAsync("register_auto_provider", autoArgs, env, localApiKey, ct).ConfigureAwait(false);
        steps.Add(autoRes);
        if (!autoRes.Success)
        {
            return new AntigravityBridgeResult(false, "register_auto_failed", autoRes.Message, null, steps);
        }

        // 2b. Register modelhub-pinned
        var pinnedList = (pinnedModels is { Count: > 0 }
            ? string.Join(',', pinnedModels.Where(m => !string.IsNullOrWhiteSpace(m)))
            : "auto:smart");
        var pinnedArgs = new List<string>
        {
            "add-provider",
            "--id", PinnedProviderId,
            "--name", "ModelHub Pinned",
            "--api", "openai-compatible",
            "--auth", "bearer",
            "--base-url", baseV1Url,
            "--api-key-env", ApiKeyEnvVar,
            "--model", pinnedList,
            "--json"
        };
        var pinnedRes = await RunRedactedStepAsync("register_pinned_provider", pinnedArgs, env, localApiKey, ct).ConfigureAwait(false);
        steps.Add(pinnedRes);
        if (!pinnedRes.Success)
        {
            return new AntigravityBridgeResult(false, "register_pinned_failed", pinnedRes.Message, null, steps);
        }

        // 3. Sync Antigravity & unlock orchestrator
        var syncRes = await RunRedactedStepAsync(
            "sync_antigravity",
            ["sync-antigravity", "--unlock-orchestrator"],
            env,
            localApiKey,
            ct).ConfigureAwait(false);
        steps.Add(syncRes);
        if (!syncRes.Success)
        {
            return new AntigravityBridgeResult(false, "sync_failed", syncRes.Message, null, steps);
        }

        // 3b. Ensure agy-byom gateway (127.0.0.1:24180) is running in background on real host
        if (_runner is ProcessRunner)
        {
            steps.Add(await EnsureGatewayRunningAsync(ct).ConfigureAwait(false));
        }

        // 4. Doctor & test-tools diagnostics
        var doctorRes = await RunRedactedStepAsync(
            "doctor",
            ["doctor", "--json"],
            env,
            localApiKey,
            ct).ConfigureAwait(false);
        steps.Add(doctorRes);

        var testToolsRes = await RunRedactedStepAsync(
            "test_tools",
            ["test-tools", "--provider", AutoProviderId, "--json"],
            env,
            localApiKey,
            ct).ConfigureAwait(false);
        steps.Add(testToolsRes);

        // 5. Create desktop shortcut
        string? shortcutPath = null;
        try
        {
            shortcutPath = await _shortcuts.CreateUnlimitedAntigravityShortcutAsync(shortcutOutputDir, ct: ct).ConfigureAwait(false);
            steps.Add(new AntigravityBridgeStep("create_shortcut", true, $"Shortcut ready at {shortcutPath}"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            steps.Add(new AntigravityBridgeStep("create_shortcut", false, ex.Message));
        }

        var allCoreOk = doctorRes.Success && testToolsRes.Success;
        var summary = allCoreOk
            ? "Connected to Antigravity (modelhub-auto & modelhub-pinned synced)."
            : "Synced to Antigravity with diagnostic warnings.";

        return new AntigravityBridgeResult(true, allCoreOk ? "connected" : "connected_with_warnings", summary, shortcutPath, steps);
    }

    /// <summary>
    /// Removes ModelHub integration from Antigravity via agy-byom sync-antigravity --remove.
    /// </summary>
    public async Task<AntigravityBridgeResult> DisconnectAsync(
        string? shortcutOutputDir = null,
        CancellationToken ct = default)
    {
        var steps = new List<AntigravityBridgeStep>();
        var prereq = await CheckPrerequisitesAsync(ct: ct).ConfigureAwait(false);
        steps.Add(prereq);
        if (!prereq.Success)
        {
            return new AntigravityBridgeResult(false, "missing_prerequisite", prereq.Message, null, steps);
        }

        var removeRes = await RunRedactedStepAsync(
            "disconnect_antigravity",
            ["sync-antigravity", "--remove"],
            null,
            null,
            ct).ConfigureAwait(false);
        steps.Add(removeRes);

        if (!removeRes.Success)
        {
            return new AntigravityBridgeResult(false, "disconnect_failed", removeRes.Message, null, steps);
        }

        var targetDir = shortcutOutputDir ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var shortcutFile = Path.Combine(targetDir, DesktopShortcutService.ShortcutFileName);
        if (File.Exists(shortcutFile))
        {
            try
            {
                File.Delete(shortcutFile);
                steps.Add(new AntigravityBridgeStep("remove_shortcut", true, "Desktop shortcut removed."));
            }
            catch (IOException ex)
            {
                steps.Add(new AntigravityBridgeStep("remove_shortcut", false, ex.Message));
            }
        }

        return new AntigravityBridgeResult(true, "disconnected", "Disconnected from Antigravity.", null, steps);
    }

    private async Task<AntigravityBridgeStep> RunRedactedStepAsync(
        string stepName,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env,
        string? secretToRedact,
        CancellationToken ct)
    {
        ProcessRunResult res = default!;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            res = await _runner.RunAsync(_agyByomExecutable, args, env, ct).ConfigureAwait(false);
            if (res.Success)
            {
                break;
            }

            var combined = $"{res.StandardOutput}\n{res.StandardError}";
            if (!combined.Contains("settings-sync.lock", StringComparison.OrdinalIgnoreCase) || attempt == 2)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
        }

        var raw = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
        var clean = RedactSecret(raw, secretToRedact);

        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = res.Success ? "OK" : $"Exited with code {res.ExitCode}";
        }

        return new AntigravityBridgeStep(stepName, res.Success, clean);
    }

    private static string RedactSecret(string? text, string? secretToRedact)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        return string.IsNullOrEmpty(secretToRedact)
            ? text.Trim()
            : text.Replace(secretToRedact, "[REDACTED]", StringComparison.Ordinal).Trim();
    }

    /// <summary>
    /// Ensures the local agy-byom gateway (127.0.0.1:24180) is listening; if not,
    /// launches `agy-byom serve` in the background and waits until it accepts connections.
    /// </summary>
    public async Task<AntigravityBridgeStep> EnsureGatewayRunningAsync(CancellationToken ct = default)
    {
        if (await IsGatewayListeningAsync(ct).ConfigureAwait(false))
        {
            return new AntigravityBridgeStep("start_byom_gateway", true, $"agy-byom gateway already listening on 127.0.0.1:{ByomGatewayPort}.");
        }

        try
        {
            if (!_runner.StartDetached(_agyByomExecutable, ["serve"]))
            {
                return new AntigravityBridgeStep("start_byom_gateway", false, "Failed to launch agy-byom serve.");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new AntigravityBridgeStep("start_byom_gateway", false, $"Failed to start agy-byom serve: {ex.Message}");
        }

        for (var i = 0; i < 24; i++)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            if (await IsGatewayListeningAsync(ct).ConfigureAwait(false))
            {
                return new AntigravityBridgeStep("start_byom_gateway", true, $"agy-byom gateway started on 127.0.0.1:{ByomGatewayPort}.");
            }
        }

        return new AntigravityBridgeStep("start_byom_gateway", false, $"agy-byom gateway did not listen on 127.0.0.1:{ByomGatewayPort} within timeout.");
    }

    private static async Task<bool> IsGatewayListeningAsync(CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(400);
            await client.ConnectAsync(IPAddress.Loopback, ByomGatewayPort, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }
}
