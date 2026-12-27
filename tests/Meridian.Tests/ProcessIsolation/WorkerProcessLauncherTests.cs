using System.Diagnostics;
using Meridian.ProcessIsolation;

namespace Meridian.Tests.ProcessIsolation;

public sealed class WorkerProcessLauncherTests
{
    [Fact]
    public void Start_OnlyPassesRuntimeVariablesToWorker()
    {
        var startInfo = new ProcessStartInfo("fake-worker") { UseShellExecute = false };
        foreach (var name in new[]
                 {
                     "MDC_API_KEY", "MDC_OTHER", "ALPACA_API_SECRET", "ALPACASECRET",
                     "POLYGON_API_KEY", "IBKR_ACCOUNT", "DOTNET_STARTUP_HOOKS", "UNKNOWN_PROVIDER"
                 })
        {
            startInfo.Environment[name] = "synthetic";
        }

        Dictionary<string, string?>? captured = null;
        WorkerProcessLauncher.Start(startInfo, info =>
        {
            captured = new Dictionary<string, string?>(info.Environment);
            return null;
        });

        Assert.NotNull(captured);
        Assert.Equal("1", captured["DOTNET_CLI_TELEMETRY_OPTOUT"]);
        Assert.Equal("1", captured["DOTNET_NOLOGO"]);
        string[] retained =
        [
            "DOTNET_ROOT", "DOTNET_ROOT(x86)", "SystemRoot", "WINDIR",
            "TEMP", "TMP", "TMPDIR", "HOME"
        ];
        Assert.Empty(captured.Keys.Except([.. retained, "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO"]));
        foreach (var name in retained)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                Assert.Equal(value, captured[name]);
        }
    }

    [Fact]
    public void Start_RejectsShellExecutionBeforeRunning()
    {
        var startInfo = new ProcessStartInfo("fake-worker") { UseShellExecute = true };
        Assert.Throws<ArgumentException>(() => WorkerProcessLauncher.Start(startInfo,
            _ => throw new InvalidOperationException("The worker should not launch.")));
    }
}
