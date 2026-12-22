using System.Diagnostics;
using System.IO.Pipes;
using Meridian.ProcessIsolation;
using Meridian.QuantScript.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meridian.QuantScript.Tests;

/// <summary>
/// Launch hygiene and failure diagnostics of <see cref="QuantScriptWorkerClient"/>: every early
/// return after the protocol pipes exist must close the inheritable client handles, and a run that
/// does not complete must name the worker's exit status and output.
/// </summary>
public sealed class QuantScriptWorkerClientLaunchTests
{
    private const string Shell = "/bin/sh";

    [Fact]
    public void StartWorker_WhenProcessStartFails_ClosesClientHandlesBeforeReturning()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var options = TrustedShellOptions();
        using var cgroup = new WorkerCgroup(NullLogger.Instance);
        var launch = QuantScriptWorkerClient.StartWorker(
            options,
            sandboxed: false,
            options.MaxWorkerProcessCount,
            cgroup,
            NullLogger.Instance,
            static (_, _) => throw new InvalidOperationException("simulated start failure"));

        AssertOnlyServerEndsRemainOpen(launch);
        launch.Failure.Should().NotBeNull();
        launch.Failure!.Kind.Should().Be(WorkerCompletionKind.WorkerUnavailable);
        launch.Failure.Detail.Should().Contain("simulated start failure");
        launch.Contained.Should().BeNull();
    }

    [Fact]
    public void StartWorker_WhenSandboxWrapFails_ClosesClientHandlesBeforeReturning()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // Sandboxed launches refuse a custom dotnet host, so Wrap fails after the pipes exist.
        var options = TrustedShellOptions(workerDotNetHostPath: Shell);
        using var cgroup = new WorkerCgroup(NullLogger.Instance);
        var started = false;
        var launch = QuantScriptWorkerClient.StartWorker(
            options,
            sandboxed: true,
            options.MaxWorkerProcessCount + 1,
            cgroup,
            NullLogger.Instance,
            (startInfo, limits) =>
            {
                started = true;
                return ContainedProcess.Start(startInfo, limits);
            });

        AssertOnlyServerEndsRemainOpen(launch);
        started.Should().BeFalse();
        launch.Failure.Should().NotBeNull();
        launch.Failure!.Kind.Should().Be(WorkerCompletionKind.WorkerUnavailable);
    }

    [Fact]
    public async Task RunAsync_WorkerExitsBeforeProtocol_DiagnosticNamesExitCodeAndStderr()
    {
        if (OperatingSystem.IsWindows())
            return;

        // /bin/sh rejects the worker's "--isolated-worker" argument, writes a usage error to stderr,
        // and exits with status 2 without speaking the protocol.
        var runner = new ScriptRunner(
            Substitute.For<IQuantScriptCompiler>(),
            Substitute.For<IQuantDataContext>(),
            new PlotQueue(),
            Options.Create(TrustedShellOptions()),
            NullLogger<ScriptRunner>.Instance);

        var result = await runner.RunAsync("Print(1);", new Dictionary<string, object?>());

        result.Success.Should().BeFalse();
        var diagnostic = result.RuntimeDiagnostics.Should()
            .ContainSingle(item => item.Severity == "RuntimeIsolation").Subject;
        diagnostic.Message.Should().Contain("exit code 2");
        diagnostic.Message.Should().Contain("first observer:");
        diagnostic.Message.Should().Contain("stderr:");
    }

    [Fact]
    public void BuildFailureDetail_KeepsEveryFactInsteadOfLettingOneHideAnother()
    {
        var detail = QuantScriptWorkerClient.BuildFailureDetail(
            limitDetail: null,
            protocolFailure: "Worker failed closed: boom",
            exitCodeBeforeTermination: 70,
            exitCodeAfterTermination: 70,
            observer: "exit-first",
            graceOutcome: "the response stream failed or ended without a result",
            stderr: "bwrap: setting up uid map: Permission denied\n",
            stdout: "partial output");

        detail.Should().Contain("Worker failed closed: boom")
            .And.Contain("worker exit code 70")
            .And.Contain("first observer: exit-first")
            .And.Contain("exit grace: the response stream failed or ended without a result")
            .And.Contain("stderr: bwrap: setting up uid map: Permission denied")
            .And.Contain("stdout: partial output");
    }

    [Fact]
    public void BuildFailureDetail_DistinguishesHostTerminationFromWorkerExit()
    {
        var detail = QuantScriptWorkerClient.BuildFailureDetail(
            null, null, exitCodeBeforeTermination: null, exitCodeAfterTermination: 137,
            "TimedOut-first", null, string.Empty, string.Empty);

        detail.Should().Contain("still running and was terminated by the host");
        detail.Should().Contain("first observer: TimedOut-first");
        detail.Should().NotContain("stderr:").And.NotContain("stdout:");
    }

    [Fact]
    public void BuildFailureDetail_BoundsStreamTailsToTheirEnd()
    {
        var stderr = new string('a', 5_000) + "LAST-LINE";

        var detail = QuantScriptWorkerClient.BuildFailureDetail(
            null, null, 1, 1, "exit-first", null, stderr, null);

        detail.Should().Contain("LAST-LINE");
        detail.Length.Should().BeLessThan(2_300);
    }

    [Fact]
    public void DescribeExitCode_DecodesUnixSignalExits()
    {
        var killed = QuantScriptWorkerClient.DescribeExitCode(137);
        var plain = QuantScriptWorkerClient.DescribeExitCode(70);

        plain.Should().Be("exit code 70");
        if (OperatingSystem.IsWindows())
            killed.Should().Be("exit code 137");
        else
            killed.Should().Be("exit code 137 (signal 9, SIGKILL)");
    }

    [Fact]
    public void ExitFirstDrainGrace_IsRaisedButBounded()
    {
        QuantScriptWorkerClient.GetExitFirstDrainGrace(new QuantScriptOptions())
            .Should().Be(TimeSpan.FromSeconds(5));
        QuantScriptWorkerClient.GetExitFirstDrainGrace(new QuantScriptOptions { WorkerExitGraceMilliseconds = 8_000 })
            .Should().Be(TimeSpan.FromSeconds(8));
    }

    private static QuantScriptOptions TrustedShellOptions(string? workerDotNetHostPath = null) => new()
    {
        TrustedLocalExecution = true,
        RequireHardResourceLimits = false,
        RunTimeoutSeconds = 20,
        WorkerExecutablePath = Shell,
        WorkerDotNetHostPath = workerDotNetHostPath
    };

    /// <summary>
    /// Asserts that, when <see cref="QuantScriptWorkerClient.StartWorker"/> returns, the only
    /// descriptors left on each protocol pipe are the server ends it hands to the caller: the
    /// inheritable client ends must already be closed, so no later child can inherit them. A pipe's
    /// server and client ends share one pipefs inode, so an open client end shows up as a second
    /// /proc/self/fd entry with the same target. Disposing the server ends must then leave none.
    /// </summary>
    private static void AssertOnlyServerEndsRemainOpen(QuantScriptWorkerClient.WorkerLaunch launch)
    {
        var pipes = new[] { PipeTarget(launch.ParentToWorker), PipeTarget(launch.WorkerToParent) };
        pipes.Should().OnlyContain(target => target.StartsWith("pipe:[", StringComparison.Ordinal));

        var openOnReturn = OpenDescriptorTargets().Where(target => pipes.Contains(target, StringComparer.Ordinal)).ToList();
        openOnReturn.Should().HaveCount(
            2,
            "only the two server ends may remain open; the inheritable client ends must be closed before StartWorker returns");

        launch.ParentToWorker.Dispose();
        launch.WorkerToParent.Dispose();

        var openAfterDispose = OpenDescriptorTargets().Where(target => pipes.Contains(target, StringComparer.Ordinal)).ToList();
        openAfterDispose.Should().BeEmpty();
    }

    private static string PipeTarget(AnonymousPipeServerStream pipe)
    {
        var descriptor = pipe.SafePipeHandle.DangerousGetHandle().ToInt32();
        return new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget
            ?? throw new InvalidOperationException($"Descriptor {descriptor} has no link target.");
    }

    private static IEnumerable<string> OpenDescriptorTargets()
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            string? target;
            try
            {
                target = new FileInfo(entry).LinkTarget;
            }
            catch (IOException)
            {
                continue;
            }

            if (target is not null)
                yield return target;
        }
    }
}
