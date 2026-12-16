using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Antigravity;
using Xunit;

namespace ModelHub.UnitTests;

public sealed class AgyByomBridgeTests : IDisposable
{
    private readonly string _tempDir;

    public AgyByomBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"modelhub_p9_unit_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task ConnectAsync_ExecutesFullPipeline_PassesKeyViaEnv_AndRedactsSecrets()
    {
        const string localSecret = "super_secret_local_key_123456";
        var invocations = new List<(string File, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env)>();

        var runner = new FakeProcessRunner((file, args, env) =>
        {
            invocations.Add((file, args, env));
            if (file == "powershell.exe" && env is not null && env.TryGetValue("MH_SHORTCUT_PATH", out var lnkPath))
            {
                File.WriteAllText(lnkPath, "mock-lnk");
            }
            // Simulate tool echoing secret in stdout to verify redaction
            return new ProcessRunResult(0, $"ok {localSecret}", string.Empty);
        });

        var bridge = new AgyByomBridge(runner, new DesktopShortcutService(runner));
        var res = await bridge.ConnectAsync(
            new Uri("http://127.0.0.1:3101"),
            localSecret,
            new[] { "groq/llama-3.3-70b", "google/gemini-2.5-flash" },
            shortcutOutputDir: _tempDir);

        Assert.True(res.Ok);
        Assert.Equal("connected", res.Status);
        Assert.Equal(Path.Combine(_tempDir, DesktopShortcutService.ShortcutFileName), res.ShortcutPath);
        Assert.Equal(7, invocations.Count);

        // Verify step sequence
        Assert.Equal("--version", invocations[0].Args[0]);
        Assert.Equal("add-provider", invocations[1].Args[0]);
        Assert.Contains(AgyByomBridge.AutoProviderId, invocations[1].Args);
        Assert.Equal("add-provider", invocations[2].Args[0]);
        Assert.Contains(AgyByomBridge.PinnedProviderId, invocations[2].Args);
        Assert.Equal(["sync-antigravity", "--unlock-orchestrator"], invocations[3].Args);
        Assert.Equal(["doctor", "--json"], invocations[4].Args);
        Assert.Equal(["test-tools", "--provider", AgyByomBridge.AutoProviderId, "--json"], invocations[5].Args);
        Assert.Equal("powershell.exe", invocations[6].File);

        // Security: plaintext API key MUST NOT appear in CLI arguments, and MUST be redacted in step messages
        foreach (var inv in invocations)
        {
            Assert.DoesNotContain(inv.Args, a => a.Contains(localSecret, StringComparison.Ordinal));
        }
        Assert.All(res.Steps, s => Assert.DoesNotContain(localSecret, s.Message, StringComparison.Ordinal));
        Assert.Equal(localSecret, invocations[1].Env!["MODELHUB_LOCAL_API_KEY"]);
    }

    [Fact]
    public async Task ConnectAsync_MissingAgyByom_StopsImmediately()
    {
        var calls = 0;
        var runner = new FakeProcessRunner((_, _, _) =>
        {
            calls++;
            throw new FileNotFoundException("agy-byom not found");
        });

        var bridge = new AgyByomBridge(runner);
        var res = await bridge.ConnectAsync(new Uri("http://127.0.0.1:3101"), "local_key", shortcutOutputDir: _tempDir);

        Assert.False(res.Ok);
        Assert.Equal("missing_prerequisite", res.Status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DisconnectAsync_RunsRemoveAndDeletesShortcut()
    {
        var lnkPath = Path.Combine(_tempDir, DesktopShortcutService.ShortcutFileName);
        await File.WriteAllTextAsync(lnkPath, "mock-lnk");

        var invocations = new List<IReadOnlyList<string>>();
        var runner = new FakeProcessRunner((_, args, _) =>
        {
            invocations.Add(args);
            return new ProcessRunResult(0, "removed", string.Empty);
        });

        var bridge = new AgyByomBridge(runner);
        var res = await bridge.DisconnectAsync(shortcutOutputDir: _tempDir);

        Assert.True(res.Ok);
        Assert.Equal("disconnected", res.Status);
        Assert.False(File.Exists(lnkPath));
        Assert.Contains(invocations, args => args.SequenceEqual(["sync-antigravity", "--remove"]));
    }

    [Fact]
    public async Task InstallAgyByomAsync_VerifiesSha256AndInstallsExe()
    {
        var zipBytes = CreateZipBytes(("agy-byom.exe", Encoding.UTF8.GetBytes("fake-pe-binary")));
        var sha256Hex = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        var installDir = Path.Combine(_tempDir, "install_ok");

        using var handler = new StubHttpHandler(
            tagName: "v1.2.3",
            assetName: "agy-byom_v1.2.3_windows_amd64.zip",
            assetBytes: zipBytes,
            checksumsText: $"{sha256Hex}  agy-byom_v1.2.3_windows_amd64.zip\n");

        var bridge = new AgyByomBridge(
            new FakeProcessRunner((_, _, _) => new ProcessRunResult(0, "1.2.3", string.Empty)),
            httpHandler: handler,
            installDirectoryOverride: installDir);

        var step = await bridge.InstallAgyByomAsync();

        Assert.True(step.Success);
        Assert.Contains("SHA-256 verification", step.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(installDir, "agy-byom.exe")));
    }

    [Fact]
    public async Task InstallAgyByomAsync_RejectsSha256Mismatch()
    {
        var zipBytes = CreateZipBytes(("agy-byom.exe", Encoding.UTF8.GetBytes("tampered-binary")));
        var wrongHash = new string('0', 64);
        var installDir = Path.Combine(_tempDir, "install_bad_hash");

        using var handler = new StubHttpHandler(
            tagName: "v1.2.3",
            assetName: "agy-byom_v1.2.3_windows_amd64.zip",
            assetBytes: zipBytes,
            checksumsText: $"{wrongHash}  agy-byom_v1.2.3_windows_amd64.zip\n");

        var bridge = new AgyByomBridge(
            new FakeProcessRunner((_, _, _) => new ProcessRunResult(0, "1.2.3", string.Empty)),
            httpHandler: handler,
            installDirectoryOverride: installDir);

        var step = await bridge.InstallAgyByomAsync();

        Assert.False(step.Success);
        Assert.Contains("SHA-256 verification failed", step.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(installDir, "agy-byom.exe")));
    }

    [Fact]
    public async Task InstallAgyByomAsync_MissingChecksumAsset_FailsClosed()
    {
        var zipBytes = CreateZipBytes(("agy-byom.exe", Encoding.UTF8.GetBytes("binary")));
        var installDir = Path.Combine(_tempDir, "install_no_checksum");

        using var handler = new StubHttpHandler(
            tagName: "v1.2.3",
            assetName: "agy-byom_v1.2.3_windows_amd64.zip",
            assetBytes: zipBytes,
            checksumsText: null);

        var bridge = new AgyByomBridge(
            new FakeProcessRunner((_, _, _) => new ProcessRunResult(0, "1.2.3", string.Empty)),
            httpHandler: handler,
            installDirectoryOverride: installDir);

        var step = await bridge.InstallAgyByomAsync();

        Assert.False(step.Success);
        Assert.Contains("missing a verified Windows x64 binary or SHA-256 checksum", step.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstallAgyByomAsync_ZipSlipEntry_Rejected()
    {
        var zipBytes = CreateZipBytes(("../../evil.exe", Encoding.UTF8.GetBytes("evil")));
        var sha256Hex = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        var installDir = Path.Combine(_tempDir, "install_zipslip");

        using var handler = new StubHttpHandler(
            tagName: "v1.2.3",
            assetName: "agy-byom_v1.2.3_windows_amd64.zip",
            assetBytes: zipBytes,
            checksumsText: $"{sha256Hex}  agy-byom_v1.2.3_windows_amd64.zip\n");

        var bridge = new AgyByomBridge(
            new FakeProcessRunner((_, _, _) => new ProcessRunResult(0, "1.2.3", string.Empty)),
            httpHandler: handler,
            installDirectoryOverride: installDir);

        var step = await bridge.InstallAgyByomAsync();

        Assert.False(step.Success);
        Assert.Contains("escapes installation directory", step.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_tempDir, "evil.exe")));
    }

    private static byte[] CreateZipBytes(params (string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var es = entry.Open();
                es.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly string _tagName;
        private readonly string _assetName;
        private readonly byte[] _assetBytes;
        private readonly string? _checksumsText;

        public StubHttpHandler(string tagName, string assetName, byte[] assetBytes, string? checksumsText)
        {
            _tagName = tagName;
            _assetName = assetName;
            _assetBytes = assetBytes;
            _checksumsText = checksumsText;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                var assets = new List<object>
                {
                    new
                    {
                        name = _assetName,
                        browser_download_url = $"https://github.com/minhdevtry/agy-byom/releases/download/{_tagName}/{_assetName}"
                    }
                };
                if (_checksumsText is not null)
                {
                    assets.Add(new
                    {
                        name = "checksums.txt",
                        browser_download_url = $"https://github.com/minhdevtry/agy-byom/releases/download/{_tagName}/checksums.txt"
                    });
                }

                var json = JsonSerializer.Serialize(new { tag_name = _tagName, assets });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            if (url.EndsWith("/checksums.txt", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_checksumsText ?? string.Empty, Encoding.UTF8, "text/plain")
                });
            }

            if (url.EndsWith("/" + _assetName, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_assetBytes)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, ProcessRunResult> _fn;

        public FakeProcessRunner(Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, ProcessRunResult> fn)
        {
            _fn = fn;
        }

        public Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            CancellationToken ct = default)
        {
            return Task.FromResult(_fn(fileName, arguments, environmentVariables));
        }
    }
}
