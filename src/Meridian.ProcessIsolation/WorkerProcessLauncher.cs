using System.Diagnostics;

namespace Meridian.ProcessIsolation;

/// <summary>
/// Starts script workers with only the runtime and OS variables they need. Apply the policy
/// immediately before launch so neither inherited nor caller-supplied credentials cross over.
/// </summary>
public static class WorkerProcessLauncher
{
    private static readonly string[] RetainedVariables =
    [
        "DOTNET_ROOT", "DOTNET_ROOT(x86)", "SystemRoot", "WINDIR",
        "TEMP", "TMP", "TMPDIR", "HOME"
    ];

    public static Process? Start(ProcessStartInfo startInfo) => Start(startInfo, Process.Start);

    internal static Process? Start(ProcessStartInfo startInfo, Func<ProcessStartInfo, Process?> start)
    {
        ApplyEnvironmentAllowlist(startInfo);
        using (ContainedProcess.EnterSpawnScope())
            return start(startInfo);
    }

    public static void ApplyEnvironmentAllowlist(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (startInfo.UseShellExecute)
            throw new ArgumentException("Workers cannot use shell execution.", nameof(startInfo));

        var environment = startInfo.Environment;
        environment.Clear();
        foreach (var name in RetainedVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                environment[name] = value;
        }

        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";
    }
}
