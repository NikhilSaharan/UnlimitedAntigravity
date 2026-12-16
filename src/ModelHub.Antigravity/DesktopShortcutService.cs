using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ModelHub.Antigravity;

/// <summary>
/// Creates and removes the "Unlimited Antigravity" desktop shortcut (.lnk)
/// pointing to the Antigravity executable with its original icon.
/// </summary>
public sealed class DesktopShortcutService
{
    public const string ShortcutFileName = "Unlimited Antigravity.lnk";
    private readonly IProcessRunner _runner;

    public DesktopShortcutService(IProcessRunner? runner = null)
    {
        _runner = runner ?? new ProcessRunner();
    }

    public static string? ResolveAntigravityExecutable(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string[] candidates =
        [
            Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe"),
            Path.Combine(programFiles, "Antigravity", "Antigravity.exe"),
            Path.Combine(localAppData, "Antigravity", "Antigravity.exe")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    public static string? ResolveByomHookLauncher(string? appDataOverride = null)
    {
        var appData = string.IsNullOrWhiteSpace(appDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : appDataOverride;
        var hookCmd = Path.Combine(appData, "agy-byom", "launch-antigravity.cmd");
        return File.Exists(hookCmd) ? hookCmd : null;
    }

    public async Task<string> CreateUnlimitedAntigravityShortcutAsync(
        string? outputDirectory = null,
        string? targetExeOverride = null,
        CancellationToken ct = default)
    {
        var dir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : outputDirectory;

        Directory.CreateDirectory(dir);
        var shortcutPath = Path.Combine(dir, ShortcutFileName);
        var antigravityExe = ResolveAntigravityExecutable(targetExeOverride)
            ?? Environment.ProcessPath
            ?? "Antigravity.exe";

        var targetLauncher = string.IsNullOrWhiteSpace(targetExeOverride)
            ? ResolveByomHookLauncher() ?? antigravityExe
            : antigravityExe;

        var workingDir = Path.GetDirectoryName(targetLauncher) ?? dir;

        // Pass paths via environment variables to avoid shell-quoting injection
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MH_SHORTCUT_PATH"] = shortcutPath,
            ["MH_TARGET_PATH"] = targetLauncher,
            ["MH_ICON_PATH"] = antigravityExe,
            ["MH_WORK_DIR"] = workingDir
        };

        const string psScript =
            "$ws = New-Object -ComObject WScript.Shell; " +
            "$sc = $ws.CreateShortcut($env:MH_SHORTCUT_PATH); " +
            "$sc.TargetPath = $env:MH_TARGET_PATH; " +
            "$sc.WorkingDirectory = $env:MH_WORK_DIR; " +
            "$sc.IconLocation = \"$env:MH_ICON_PATH,0\"; " +
            "$sc.Description = 'Unlimited Antigravity via ModelHub'; " +
            "$sc.Save()";

        var result = await _runner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", psScript],
            env,
            ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Shortcut creation failed (exit {result.ExitCode}): {result.StandardError}".Trim());
        }

        return shortcutPath;
    }
}
