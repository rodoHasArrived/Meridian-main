using System.Diagnostics;
using System.Text;
using Meridian.ProcessIsolation;

namespace Meridian.Backtesting.Interop;

/// <summary>What happened when a worker process was launched.</summary>
/// <param name="Started">False when the executable could not be started at all.</param>
/// <param name="ExitCode">Exit code, or null when the process did not exit on its own.</param>
/// <param name="Stdout">Everything the process wrote to standard output.</param>
/// <param name="Stderr">Everything the process wrote to standard error.</param>
/// <param name="TimedOut">True when the process was stopped for exceeding its time limit.</param>
/// <param name="StartError">Why the process could not start, when <paramref name="Started"/> is false.</param>
public sealed record WorkerProcessOutcome(
    bool Started,
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    string? StartError);

/// <summary>Launches a worker, sends it one document on stdin, and collects its output.</summary>
public interface IWorkerProcessRunner
{
    Task<WorkerProcessOutcome> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string standardInput,
        TimeSpan timeout,
        CancellationToken ct);
}

/// <summary>
/// Runs workers inside Meridian's <see cref="ContainedProcess"/> lifecycle boundary: the whole
/// process tree is terminated on timeout, cancellation or disposal. Only allowlisted runtime
/// variables and fixed Python settings reach the worker environment.
/// </summary>
public sealed class ContainedWorkerProcessRunner : IWorkerProcessRunner
{
    private const long MaxOutputChars = 16 * 1024 * 1024;
    private readonly Func<ProcessStartInfo, ContainedProcess> _start;

    public ContainedWorkerProcessRunner() : this(static info => ContainedProcess.Start(info, ContainedProcessLimits.None))
    {
    }

    internal ContainedWorkerProcessRunner(Func<ProcessStartInfo, ContainedProcess> start) => _start = start;

    public async Task<WorkerProcessOutcome> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string standardInput,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        WorkerProcessLauncher.ApplyEnvironmentAllowlist(startInfo);
        // Keep the Python worker from importing modules from the working directory or user site.
        startInfo.Environment["PYTHONNOUSERSITE"] = "1";
        startInfo.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

        ContainedProcess contained;
        try
        {
            contained = _start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return new WorkerProcessOutcome(false, null, string.Empty, string.Empty, false, ex.Message);
        }

        await using (contained.ConfigureAwait(false))
        {
            var process = contained.Process;
            var stdoutTask = ReadBoundedAsync(process.StandardOutput);
            var stderrTask = ReadBoundedAsync(process.StandardError);
            try
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The worker exited before reading its input; its output explains why.
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await contained.TerminateAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new WorkerProcessOutcome(true, null, await stdoutTask.ConfigureAwait(false),
                    await stderrTask.ConfigureAwait(false), true, null);
            }

            return new WorkerProcessOutcome(true, process.ExitCode, await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false), false, null);
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var buffer = new StringBuilder();
        var chunk = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(chunk.AsMemory()).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read <= MaxOutputChars)
                buffer.Append(chunk, 0, read);
        }

        return buffer.ToString();
    }
}
