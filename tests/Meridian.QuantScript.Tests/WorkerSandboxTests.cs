using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Meridian.QuantScript.Api;
using Meridian.QuantScript.Plotting;
using Meridian.QuantScript.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meridian.QuantScript.Tests;

public sealed class WorkerSandboxTests
{
    [Fact]
    public void HostRegistration_RefusesTrustedDesktopMode()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["QuantScript:TrustedLocalExecution"] = "true" }).Build();
        using var provider = new ServiceCollection().AddMeridianQuantScript(config).BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<QuantScriptOptions>>().Value;
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task MissingDelegation_RefusesToStartByDefault()
    {
        var options = new QuantScriptOptions { LinuxCgroup = Guid.NewGuid().ToString("N") };
        options.RequireHardResourceLimits.Should().BeTrue();
        var result = await RunAsync(options, "Print(42);");
        result.Success.Should().BeFalse();
        result.RuntimeError.Should().Contain("containment is unavailable");
    }

    [Fact]
    public async Task LinuxSandbox_DeniesHostFilesAndNetworkEvenWithCompilerGuardOff()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
        {
            var unavailable = await RunAsync(new QuantScriptOptions { RequireHardResourceLimits = false }, "Print(42);");
            unavailable.Success.Should().BeFalse();
            unavailable.RuntimeError.Should().Contain("containment is unavailable");
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var vault = Path.Combine(root.CreateSubdirectory(".mdc").FullName, "test.txt");
            File.WriteAllText(vault, "fixture");
            File.WriteAllText(Path.Combine(root.FullName, "market.jsonl"), "selected");
            var options = new QuantScriptOptions
            {
                DefaultDataRoot = root.FullName,
                WorkerDataFiles = ["market.jsonl"],
                EnableUnsafeScripts = true,
                RequireHardResourceLimits = false,
                RunTimeoutSeconds = 30
            };
            var result = await RunAsync(options, $$"""
                try { System.IO.File.ReadAllText({{System.Text.Json.JsonSerializer.Serialize(vault)}}); }
                catch (System.IO.IOException) { Print("vault denied"); }
                Print(System.IO.File.ReadAllText("/data/market.jsonl"));
                try { System.IO.File.WriteAllText("/data/market.jsonl", "changed"); }
                catch (System.Exception) { Print("write denied"); }
                var client = new System.Net.Sockets.TcpClient();
                try { client.Connect("127.0.0.1", {{((IPEndPoint)listener.LocalEndpoint).Port}}); }
                catch (System.Net.Sockets.SocketException) { Print("network denied"); }
                """);
            result.Success.Should().BeTrue(
                $"{result.RuntimeError} {string.Join(" ", result.CompilationErrors.Select(e => e.Message))} " +
                $"diagnostics: {string.Join(" | ", result.RuntimeDiagnostics.Select(d => d.Message))}");
            result.ConsoleOutput.Should().Contain("vault denied").And.Contain("network denied");
            result.ConsoleOutput.Should().Contain("selected").And.Contain("write denied");
            File.ReadAllText(Path.Combine(root.FullName, "market.jsonl")).Should().Be("selected");
            listener.Pending().Should().BeFalse();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task SandboxLaunch_SurvivesTheExitOfTheThreadThatRequestedIt()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
            return;

        // --die-with-parent arms PR_SET_PDEATHSIG in bwrap, and Linux fires it when the thread
        // that forked bwrap exits. The requesting thread here outlives bwrap's startup and then
        // exits while the sandbox is still running, as a retiring thread-pool thread would.
        Process? sandbox = null;
        var requester = new Thread(() =>
        {
            var startInfo = new ProcessStartInfo("/usr/bin/bwrap") { UseShellExecute = false };
            foreach (var argument in new[]
                     {
                         "--unshare-user", "--unshare-all", "--die-with-parent", "--ro-bind", "/", "/",
                         "--", "/bin/sleep", "2"
                     })
                startInfo.ArgumentList.Add(argument);
            sandbox = LinuxWorkerSandbox.LaunchAsync(() => Process.Start(startInfo)!).GetAwaiter().GetResult();
            Thread.Sleep(TimeSpan.FromMilliseconds(500));
        });
        requester.Start();
        requester.Join();

        using (sandbox)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await sandbox!.WaitForExitAsync(deadline.Token);
            sandbox.ExitCode.Should().Be(0, "the sandbox must die with the host process, not with the requesting thread");
        }
    }

    private static Task<ScriptRunResult> RunAsync(QuantScriptOptions options, string source)
    {
        var runner = new ScriptRunner(Substitute.For<IQuantScriptCompiler>(), Substitute.For<IQuantDataContext>(),
            new PlotQueue(), Options.Create(options), NullLogger<ScriptRunner>.Instance);
        return runner.RunAsync(source, new Dictionary<string, object?>());
    }
}
