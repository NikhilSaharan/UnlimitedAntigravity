using System;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using ModelHub.Antigravity;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Serilog;
using Forms = System.Windows.Forms;

namespace ModelHub.App;

/// <summary>
/// WPF composition root managing SQLite vault, provider registry, local gateway,
/// background catalog refresh, startup registration, and Windows system tray.
/// </summary>
internal sealed partial class App : System.Windows.Application, IDisposable
{
    private const string StartupRunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "ModelHub";

    private SingleInstanceGuard? _singleInstance;
    private ModelHubDbContext? _db;
    private OpenRouterBenchmarkService? _benchmarks;
    private GatewayHost? _gateway;
    private DailyModelRefreshScheduler? _scheduler;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _minimizeToTray = true;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.IsPrimaryInstance)
        {
            _singleInstance.SignalPrimaryInstance();
            _isExiting = true;
            Shutdown();
            return;
        }

        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ModelHub",
            "logs",
            "modelhub-.log");
        Log.Logger = LoggingConfig.CreateLogger(logPath);

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _db = new ModelHubDbContext();
        if (!AppPasswordGate.EnsureUnlocked(_db))
        {
            _isExiting = true;
            Shutdown();
            return;
        }

        _db.EnsureLocalApiKey();

        var settings = UiManagementEndpoints.ReadSettings(_db, fallbackPort: 3101);
        _minimizeToTray = settings.MinimizeToTray;
        ApplyRunOnStartup(settings.RunOnStartup);

        var registry = ProviderRegistry.CreateDefault();
        _benchmarks = new OpenRouterBenchmarkService();
        var discovery = new ModelDiscoveryService(_db, registry.All, _benchmarks, probeModelsOnRefresh: true);

        var bridge = new AgyByomBridge();
        var callbacks = new UiBridgeCallbacks
        {
            OnSettingsChanged = updated =>
            {
                _minimizeToTray = updated.MinimizeToTray;
                ApplyRunOnStartup(updated.RunOnStartup);
            },
            OnConnectAntigravity = async ct =>
            {
                var pinned = _db.GetAvailableModels()
                    .Where(m => string.Equals(ModelHub.Core.ModelCatalogFilter.ClassifyCategory(m.ModelId), "chat", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => m.Rank)
                    .Select(m => FormatAntigravityModelName(m.DisplayName, m.ModelId))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var res = await bridge.ConnectAsync(
                    _gateway!.BaseUri,
                    _db.EnsureLocalApiKey(),
                    pinned,
                    ct: ct).ConfigureAwait(false);
                if (res.Ok)
                {
                    _db.SetSetting("antigravity_connected", "true");
                }
                return res;
            },
            OnDisconnectAntigravity = async ct =>
            {
                var res = await bridge.DisconnectAsync(ct: ct).ConfigureAwait(false);
                if (res.Ok)
                {
                    _db.SetSetting("antigravity_connected", "false");
                }
                return res;
            },
            IsAgyByomInstalled = () => bridge.IsInstalled()
        };

        _gateway = new GatewayHost(
            _db,
            registry.All,
            discovery,
            new GatewayOptions { Port = settings.Port },
            callbacks);

        await _gateway.StartAsync().ConfigureAwait(true);

        if (string.Equals(_db.GetSetting("antigravity_connected"), "true", StringComparison.OrdinalIgnoreCase) &&
            bridge.IsInstalled())
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await bridge.EnsureGatewayRunningAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warning(ex, "Failed to auto-start agy-byom gateway on startup.");
                }
            });
        }

        _scheduler = new DailyModelRefreshScheduler(discovery);
        _scheduler.Start();

        InitializeTrayIcon();

        _mainWindow = new MainWindow(_gateway.BaseUri);
        _mainWindow.Closing += OnMainWindowClosing;
        MainWindow = _mainWindow;
        _mainWindow.Show();

        _singleInstance.StartActivationListener(RestoreMainWindow);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1303:Do not pass literals as localized parameters", Justification = "Tray UI labels")]
    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open ModelHub", null, (_, _) => RestoreMainWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "ModelHub — Local AI Gateway",
            Icon = SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreMainWindow();
    }

    private void RestoreMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }
        Dispatcher.Invoke(() =>
        {
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        });
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting && _minimizeToTray && _mainWindow is not null)
        {
            e.Cancel = true;
            _mainWindow.Hide();
        }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        _scheduler?.Dispose();
        _scheduler = null;
        if (_gateway is not null)
        {
            _gateway.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _gateway = null;
        }
        _db?.Dispose();
        _db = null;
        _benchmarks?.Dispose();
        _benchmarks = null;
        _singleInstance?.Dispose();
        _singleInstance = null;
        Log.CloseAndFlush();
    }

    private static void ApplyRunOnStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunRegistryPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, string.Create(CultureInfo.InvariantCulture, $"\"{exePath}\""));
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Ignore registry access failures in restricted environments
        }
    }

    private static string FormatAntigravityModelName(string? displayName, string modelId)
    {
        var raw = !string.IsNullOrWhiteSpace(displayName) ? displayName : modelId;
        if (string.Equals(raw, modelId, StringComparison.OrdinalIgnoreCase))
        {
            if (raw.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw["models/".Length..];
            }
            var slashIdx = raw.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx < raw.Length - 1)
            {
                raw = raw[(slashIdx + 1)..];
            }
        }
        return raw.Replace(",", " ", StringComparison.Ordinal).Trim();
    }
}
