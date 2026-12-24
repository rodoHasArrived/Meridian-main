using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Lifecycle;
using Xunit;

namespace Meridian.LifecycleSupervisor.Tests;

/// <summary>
/// Runs the real supervisor loop against a real child process that ends after the supervisor has
/// seen exact Ready status. The child is a script that waits for a file and exits with code 3; the
/// test itself answers <c>/readyz</c> on the configured port.
/// </summary>
public sealed class HostCrashEvidenceTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "meridian-host-crash-tests", Guid.NewGuid().ToString("N"));
    private readonly string _databaseVariable = $"MERIDIAN_CRASH_TEST_{Guid.NewGuid():N}";
    private readonly TcpListener _readiness = new(IPAddress.Loopback, 0);

    public HostCrashEvidenceTests()
    {
        Environment.SetEnvironmentVariable(_databaseVariable, "Host=unused");
        _readiness.Start();
        _ = ServeReadyAsync();
    }

    private string ExitTrigger => Path.Combine(_root, "exit-now");

    [Fact]
    public async Task HostExitsAfterReady_ReceiptLogAndMetricsCarryTheExitCode()
    {
        var configuration = CreateConfiguration();

        var exitCode = await RunUntilHostEndsAsync(configuration, () => File.WriteAllText(ExitTrigger, ""));

        exitCode.Should().Be(1);
        var receipt = ReadReceipts(configuration).Should().ContainSingle().Subject;
        receipt.HostExitCode.Should().Be(3);
        receipt.HostExitDescription.Should().BeNull();
        receipt.HostForced.Should().BeFalse();
        receipt.Outcome.Should().Be(LifecycleShutdownOutcome.Failed);
        receipt.Message.Should().StartWith("Meridian host exited unexpectedly with exit code 3 after ")
            .And.Contain("Last reported readiness: Ready (state Ready)");
        File.ReadAllLines(configuration.SupervisorLogPath)
            .Where(line => line.Contains("exit code", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().EndWith(receipt.Message);
        Directory.EnumerateFiles(configuration.ReceiptRoot).Should().OnlyContain(
            path => path.EndsWith(".json", StringComparison.Ordinal), "the receipt write stays atomic");
    }

    [Fact]
    public async Task HostKilledAfterReady_ReceiptNamesTheSignal()
    {
        var configuration = CreateConfiguration();

        await RunUntilHostEndsAsync(configuration, () =>
        {
            var status = JsonSerializer.Deserialize(
                File.ReadAllText(Path.Combine(configuration.RuntimeRoot, "supervisor-session.json")),
                LifecycleContractsJsonContext.Default.LifecycleSupervisorStatusDto);
            using var host = Process.GetProcessById(status!.Host!.ProcessId);
            host.Kill();
        });

        var receipt = ReadReceipts(configuration).Should().ContainSingle().Subject;
        receipt.HostExitCode.Should().NotBeNull().And.NotBe(0);
        receipt.Message.Should().Contain($"exit code {receipt.HostExitCode}");
        if (!OperatingSystem.IsWindows())
        {
            receipt.HostExitCode.Should().Be(137);
            receipt.HostExitDescription.Should().Be("SIGKILL");
            receipt.Message.Should().Contain("exit code 137 (SIGKILL)");
        }
    }

    [Fact]
    public async Task ThreeCrashesAcrossSupervisorProcesses_AccumulateInTheMetricsFile()
    {
        var configuration = CreateConfiguration();

        for (var crash = 1; crash <= 3; crash++)
        {
            File.Delete(ExitTrigger);
            // A new runtime per crash: the real supervisor exits with its host.
            await RunUntilHostEndsAsync(configuration, () => File.WriteAllText(ExitTrigger, ""));
        }

        File.ReadAllLines(configuration.MetricsPath).Where(line => !line.StartsWith('#')).Should().Equal(
            "mdc_supervisor_session_starts_total 3",
            "mdc_supervisor_host_unexpected_exits_total 3",
            "mdc_supervisor_host_forced_kills_total 0",
            "mdc_supervisor_database_forced_stops_total 0");
    }

    [Theory]
    [InlineData(3, null)]
    [InlineData(-1, null)]
    [InlineData(unchecked((int)0xC0000005), "0xC0000005 access violation")]
    [InlineData(unchecked((int)0xE0434352), "0xE0434352 unhandled .NET exception")]
    [InlineData(unchecked((int)0xC0000022), "0xC0000022")]
    public void WindowsExitCodes_AreNamedWhenKnown(int exitCode, string? expected)
        => HostExitDescription.ForWindows(exitCode).Should().Be(expected);

    [Theory]
    [InlineData(0, null)]
    [InlineData(3, null)]
    [InlineData(255, null)]
    [InlineData(134, "SIGABRT")]
    [InlineData(139, "SIGSEGV")]
    [InlineData(162, "signal 34")]
    public void UnixExitCodes_AreNamedWhenTheyEncodeASignal(int exitCode, string? expected)
        => HostExitDescription.ForUnix(exitCode).Should().Be(expected);

    private static async Task<int> RunUntilHostEndsAsync(
        LifecycleSupervisorConfiguration configuration, Action endHost)
    {
        // DPAPI exists only on Windows; the stored token plays no part in an unexpected exit.
        await using var runtime = OperatingSystem.IsWindows()
            ? new LifecycleSupervisorRuntime(configuration)
            : new LifecycleSupervisorRuntime(configuration) { WriteProtectedSecret = static (_, _) => { } };
        var readyBefore = CountReady(configuration);
        var run = runtime.RunAsync(openBrowser: false, requestId: null, CancellationToken.None);
        using var deadline = new CancellationTokenSource(Timeout);
        while (CountReady(configuration) == readyBefore)
        {
            run.IsCompleted.Should().BeFalse("the supervisor must reach Ready before the host ends");
            await Task.Delay(50, deadline.Token);
        }
        endHost();
        return await run.WaitAsync(Timeout);
    }

    private static int CountReady(LifecycleSupervisorConfiguration configuration)
    {
        if (!File.Exists(configuration.SupervisorLogPath))
            return 0;
        using var stream = new FileStream(
            configuration.SupervisorLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        // The startup receipt is the last thing StartSessionAsync retains without a browser.
        return reader.ReadToEnd().Split("Verified startup outcome Succeeded retained").Length - 1;
    }

    private static LifecycleSessionReceiptDto[] ReadReceipts(LifecycleSupervisorConfiguration configuration)
        => Directory.EnumerateFiles(configuration.ReceiptRoot, "session-*.json")
            .Select(path => JsonSerializer.Deserialize(
                File.ReadAllText(path), LifecycleContractsJsonContext.Default.LifecycleSessionReceiptDto)!)
            .ToArray();

    private LifecycleSupervisorConfiguration CreateConfiguration()
    {
        var configuration = LifecycleSupervisorConfiguration.Load(_root);
        var evidence = Path.Combine(_root, "evidence");
        var data = Path.Combine(_root, "data");
        var runtime = Path.Combine(data, "runtime");
        return configuration with
        {
            DataRoot = data,
            RuntimeRoot = runtime,
            ReceiptRoot = Path.Combine(runtime, "receipts"),
            MetricsPath = Path.Combine(runtime, "metrics", "meridian_supervisor.prom"),
            StartupOutcomeReceiptRoot = Path.Combine(evidence, "receipts"),
            SupervisorLogPath = Path.Combine(evidence, "supervisor.log"),
            SecretPath = Path.Combine(evidence, "token.dpapi"),
            HostPath = CreateHostScript(),
            Manifest = configuration.Manifest with
            {
                DatabaseMode = LifecycleDatabaseManagementMode.External,
                ExternalConnectionStringEnvironmentVariable = _databaseVariable,
                HttpPort = ((IPEndPoint)_readiness.LocalEndpoint).Port,
                StartupTimeoutSeconds = 30
            }
        };
    }

    private string CreateHostScript()
    {
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(_root, "host.cmd");
            // Leaves _root first: a ping that outlives a killed host would otherwise keep Dispose from deleting it.
            File.WriteAllText(batch,
                $"@echo off\r\ncd /d \"%SystemRoot%\"\r\n:wait\r\nif exist \"{ExitTrigger}\" exit 3\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n");
            return batch;
        }

        var script = Path.Combine(_root, "host.sh");
        File.WriteAllText(script, $"#!/bin/sh\nwhile [ ! -e '{ExitTrigger}' ]; do sleep 0.1; done\nexit 3\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private async Task ServeReadyAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new RuntimeLifecycleSnapshotDto
            {
                SessionId = "crash-test-host",
                State = RuntimeLifecycleState.Ready,
                Readiness = RuntimeReadinessStatus.Ready,
                StartedAtUtc = now,
                StateChangedAtUtc = now,
                ActivePhase = "Serving",
                AcceptingWork = true,
                ShutdownRequested = false
            },
            LifecycleContractsJsonContext.Default.RuntimeLifecycleSnapshotDto);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        try
        {
            while (true)
            {
                using var client = await _readiness.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096]);
                await stream.WriteAsync(header);
                await stream.WriteAsync(body);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The listener was stopped by Dispose.
        }
    }

    public void Dispose()
    {
        _readiness.Stop();
        Environment.SetEnvironmentVariable(_databaseVariable, null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
