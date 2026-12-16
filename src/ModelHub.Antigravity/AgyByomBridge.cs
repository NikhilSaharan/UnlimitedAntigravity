using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    private const string ApiKeyEnvVar = "MODELHUB_LOCAL_API_KEY";

    private readonly IProcessRunner _runner;
    private readonly DesktopShortcutService _shortcuts;
    private string _agyByomExecutable;

    public AgyByomBridge(
        IProcessRunner? runner = null,
        DesktopShortcutService? shortcuts = null,
        string? agyByomExecutable = null)
    {
        _runner = runner ?? new ProcessRunner();
        _shortcuts = shortcuts ?? new DesktopShortcutService(_runner);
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
    /// Installs agy-byom using the official PowerShell installer script.
    /// </summary>
    public async Task<AntigravityBridgeStep> InstallAgyByomAsync(CancellationToken ct = default)
    {
        if (IsInstalled())
        {
            _agyByomExecutable = ResolveExecutable(null);
            return new AntigravityBridgeStep("install_agy_byom", true, "agy-byom is already installed.");
        }

        try
        {
            // Official installer command
            var installCmd = "Set-ExecutionPolicy Bypass -Scope Process -Force; [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor 3072; iex ((New-Object System.Net.WebClient).DownloadString('https://raw.githubusercontent.com/minhdevtry/agy-byom/main/install.ps1'))";
            
            var res = await _runner.RunAsync("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", installCmd], ct: ct).ConfigureAwait(false);
            if (!res.Success)
            {
                return new AntigravityBridgeStep("install_agy_byom", false, $"Installation failed: {res.StandardError}".Trim());
            }

            // Re-resolve executable after installation
            _agyByomExecutable = ResolveExecutable(null);
            
            return new AntigravityBridgeStep("install_agy_byom", true, "agy-byom installed successfully.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new AntigravityBridgeStep("install_agy_byom", false, $"Installation error: {ex.Message}");
        }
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
}
