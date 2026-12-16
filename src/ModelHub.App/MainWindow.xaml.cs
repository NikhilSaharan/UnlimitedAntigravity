using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace ModelHub.App;

/// <summary>
/// Main application window shell hosting the embedded WebView2 UI.
/// </summary>
internal sealed partial class MainWindow : Window
{
    private readonly Uri _gatewayUri;

    public MainWindow(Uri gatewayUri)
    {
        ArgumentNullException.ThrowIfNull(gatewayUri);
        _gatewayUri = gatewayUri;
        InitializeComponent();
        Loaded += OnLoadedAsync;
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        await InitializeWebViewAsync().ConfigureAwait(true);
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ModelHub",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder).ConfigureAwait(true);
            await WebView.EnsureCoreWebView2Async(env).ConfigureAwait(true);

            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            WebView.CoreWebView2.Settings.AreDevToolsEnabled = true;

            WebView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                    uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    args.Handled = true;
                    OpenExternalUrl(uri);
                }
            };

            WebView.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                    !uri.IsLoopback &&
                    uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    OpenExternalUrl(uri);
                }
            };

            FallbackStatus.Visibility = Visibility.Collapsed;
            WebView.Source = _gatewayUri;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FallbackStatus.Text = $"WebView2 initialization failed: {ex.Message}\nGateway is still running at {_gatewayUri}";
        }
    }

    private static void OpenExternalUrl(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString())
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Ignore shell launch failures when no default browser is associated
        }
    }
}
