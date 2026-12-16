using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
