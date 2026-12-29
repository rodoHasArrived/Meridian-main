using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Commands;
using Meridian.Application.Composition.Startup;
using Meridian.Application.Composition.Startup.ModeRunners;
using Meridian.Application.Composition.Startup.StartupModels;
using Meridian.Application.Config;
using Meridian.Core.Config;
using Meridian.Application.Services;
using Meridian.Platform.Runtime;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Meridian.Tests.Application.Composition.Startup;

[Collection("Sequential")]
public sealed class SharedStartupBootstrapperTests : IDisposable
{
    private static readonly string[] StartupEnvironmentVariables =
    [
        "DOTNET_ENVIRONMENT",
        "ASPNETCORE_ENVIRONMENT",
        "MERIDIAN_USE_INMEMORY_GOVERNANCE",
        SecurityMasterStartup.ConnectionStringVariable,
        SecurityMasterStartup.SchemaVariable,
        DirectLendingStartup.ConnectionStringVariable,
        DirectLendingStartup.SchemaVariable,
        LedgerStartup.ConnectionStringVariable,
        LedgerStartup.SchemaVariable,
        FundAccountsStartup.ConnectionStringVariable,
        FundAccountsStartup.SchemaVariable,
        FundStructureStartup.ConnectionStringVariable,
        FundStructureStartup.SchemaVariable,
        BankingStartup.ConnectionStringVariable,
        BankingStartup.SchemaVariable,
        MoneyMarketStartup.ConnectionStringVariable,
        MoneyMarketStartup.SchemaVariable,
        "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING",
        "MERIDIAN_SCOPED_ACCESS_SCHEMA"
    ];

    private readonly string? _originalConfigPath = Environment.GetEnvironmentVariable("MDC_CONFIG_PATH");
    private readonly Dictionary<string, string?> _originalEnvironment = CaptureEnvironment(StartupEnvironmentVariables);
    private readonly string _originalCurrentDirectory = Environment.CurrentDirectory;
    private readonly ILogger _log = new LoggerConfiguration().CreateLogger();
    private readonly List<string> _tempDirectories = [];

    public SharedStartupBootstrapperTests()
    {
        ConfigureLocalInMemoryGovernanceFixture();
    }

    [Fact]
    public async Task StandaloneFixedIncomeQuery_WritesOneJsonDocumentBeforeHostStartup()
    {
        var original = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            var exit = await SharedStartupBootstrapper.RunAsync(
                ["--provider-capabilities", "--fixed-income-task", "Terms", "--json"],
                (_, _, _) => throw new InvalidOperationException("Unexpected dashboard startup."));
            exit.Should().Be(0);
            using var json = JsonDocument.Parse(output.ToString());
            json.RootElement.GetProperty("providers").GetArrayLength().Should().BeGreaterThan(0);
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public async Task StandaloneSetupReadiness_ReportsTheConfiguredInstallationBeforeHostStartup_WithoutEchoingTheConnectionString()
    {
        var root = CreateTempDirectory();
        var configPath = Path.Combine(root, "appsettings.json");
        await new Meridian.Application.UI.ConfigStore(configPath).SaveAsync(new AppConfig(DataRoot: root, DataSource: DataSourceKind.Synthetic));
        // Generated per run so the test carries no credential-shaped literal for secret scanners.
        var secret = "synthetic-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(LedgerStartup.ConnectionStringVariable, $"Host=db.invalid;Database=meridian;Username=meridian;Password={secret}");
        var before = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).ToArray();

        var original = Console.Out;
        using var output = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(output);
            exit = await SharedStartupBootstrapper.RunAsync(
                ["--setup-readiness", "--config", configPath, "--setup-profile", "accounting-reconciliation", "--json"],
                (_, _, _) => throw new InvalidOperationException("Unexpected dashboard startup."));
        }
        finally
        {
            Console.SetOut(original);
        }

        var text = output.ToString();
        text.Should().NotContain(secret).And.NotContain("db.invalid");
        exit.Should().Be(3, "the fund-structure and fund-accounts connections the accounting goal needs are not configured");
        using var json = JsonDocument.Parse(text);
        var plan = json.RootElement.GetProperty("plan");
        plan.GetProperty("evaluatedBy").GetString().Should().Be("offline-cli");
        plan.GetProperty("environment").GetProperty("configurationPath").GetString().Should().Be(Path.GetFullPath(configPath));
        var prerequisites = plan.GetProperty("prerequisites").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("status").GetString());
        prerequisites["persistence-ledger"].Should().Be("Satisfied", "the ledger connection is configured in this process environment");
        prerequisites["schema-ledger"].Should().Be("Unverified", "only the running host attests a migrated schema");
        prerequisites["persistence-fund-structure"].Should().Be("NotConfigured");
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(before,
            "the assessment runs before bootstrap, so nothing (configuration, progress, logs) is written under the data root");
    }

    [Fact]
    public void ResolveConfigPath_PrefersCliArgumentOverEnvironmentVariable()
    {
        Environment.SetEnvironmentVariable("MDC_CONFIG_PATH", "/env/config.json");
        var cliArgs = CliArguments.Parse(["--config", "/cli/config.json"]);

        var resolved = SharedStartupHelpers.ResolveConfigPath(cliArgs);

        resolved.Should().Be("/cli/config.json");
    }

    [Fact]
    public void ResolveConfigPath_UsesEnvironmentVariableWhenCliArgumentMissing()
    {
        Environment.SetEnvironmentVariable("MDC_CONFIG_PATH", "/env/config.json");
        var cliArgs = CliArguments.Parse([]);

        var resolved = SharedStartupHelpers.ResolveConfigPath(cliArgs);

        resolved.Should().Be("/env/config.json");
    }

    [Fact]
    public void ResolveConfigPath_FindsConfigDirectoryInAncestorDirectory()
    {
        Environment.SetEnvironmentVariable("MDC_CONFIG_PATH", null);

        var repositoryRoot = CreateTempDirectory();
        var configDirectory = Path.Combine(repositoryRoot, "config");
        Directory.CreateDirectory(configDirectory);

        File.WriteAllText(Path.Combine(configDirectory, "appsettings.json"), "{}");

        var nestedWorkingDirectory = Path.Combine(repositoryRoot, "src", "Meridian.Ui");
        Directory.CreateDirectory(nestedWorkingDirectory);
        Environment.CurrentDirectory = nestedWorkingDirectory;
        var expectedPath = Path.Combine(
            Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "..", "..")),
            "config",
            "appsettings.json");

        var resolved = SharedStartupHelpers.ResolveConfigPath(CliArguments.Parse([]));

        resolved.Should().Be(expectedPath);
    }

    [Fact]
    public async Task RunAsync_DesktopModeCancellation_StillStopsDashboardServerGracefully()
    {
        var cfg = new AppConfig { DataRoot = CreateTempDirectory() };
        var configPath = CreateConfigFile(cfg);
        var cliArgs = CliArguments.Parse([]);
        var deployment = DeploymentContext.ForDesktop(configPath, port: 4321);
        using var cts = new CancellationTokenSource();
        await using var configService = new ConfigurationService(_log);

        FakeDashboardServer? server = null;
        var orchestrator = new HostModeOrchestrator(
            _log,
            (configPath, port, _) =>
            {
                server = new FakeDashboardServer(configPath, port, cts);
                return server;
            });

        Func<Task<int>> act = () => orchestrator.RunAsync(cliArgs, cfg, configPath, configService, deployment, cts.Token);

        var exitCode = await act();
        exitCode.Should().Be(0);
        server.Should().NotBeNull();
        server!.ConfigPath.Should().Be(configPath);
        server.Port.Should().Be(4321);
        server.StartCallCount.Should().Be(1);
        server.StopCallCount.Should().Be(1);
        server.DisposeCallCount.Should().Be(1);
        server.StopCancellationToken.CanBeCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_DesktopMode_RemainsAliveUntilCancellation()
    {
        var cfg = new AppConfig { DataRoot = CreateTempDirectory() };
        var configPath = CreateConfigFile(cfg);
        var cliArgs = CliArguments.Parse([]);
        var deployment = DeploymentContext.ForDesktop(configPath, port: 4321);
        using var cts = new CancellationTokenSource();
        await using var configService = new ConfigurationService(_log);

        FakeDashboardServer? server = null;
        var orchestrator = new HostModeOrchestrator(
            _log,
            (configPath, port, _) =>
            {
                server = new FakeDashboardServer(configPath, port, waitForStartCancellation: true);
                return server;
            });

        var runTask = orchestrator.RunAsync(cliArgs, cfg, configPath, configService, deployment, cts.Token);

        await Task.Delay(200);
        runTask.IsCompleted.Should().BeFalse("desktop mode should keep the collector alive until shutdown is requested");

        cts.Cancel();

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        exitCode.Should().Be(0);
        server.Should().NotBeNull();
        server!.StopCallCount.Should().Be(1);
        server.DisposeCallCount.Should().Be(1);
    }

    [Fact]
    public async Task RunAsync_WorkstationMode_RemainsAliveUntilLifecycleShutdown()
    {
        var cfg = new AppConfig { DataRoot = CreateTempDirectory() };
        var configPath = CreateConfigFile(cfg);
        var cliArgs = CliArguments.Parse(["--mode", "workstation"]);
        var deployment = DeploymentContext.ForWorkstation(configPath, port: 4321);
        await using var configService = new ConfigurationService(_log);

        FakeDashboardServer? server = null;
        var orchestrator = new HostModeOrchestrator(
            _log,
            (configPath, port, lifecycle) =>
            {
                server = new FakeDashboardServer(configPath, port, lifecycle: lifecycle);
                return server;
            });

        var runTask = orchestrator.RunAsync(cliArgs, cfg, configPath, configService, deployment);

        await Task.Delay(200);
        runTask.IsCompleted.Should().BeFalse("workstation mode should serve the browser workstation until the lifecycle requests shutdown");

        server.Should().NotBeNull();
        await server!.Lifecycle!.RequestShutdownAsync("test-shutdown");

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        exitCode.Should().Be(0);
        server.StartCallCount.Should().Be(1);
        server.StopCallCount.Should().Be(1);
        server.DisposeCallCount.Should().Be(1);
    }

    [Fact]
    public async Task WorkstationRunner_NonCooperativeStop_IsBoundedAndStillDisposesServer()
    {
        var cfg = new AppConfig { DataRoot = CreateTempDirectory() };
        var configPath = CreateConfigFile(cfg);
        await using var configService = new ConfigurationService(_log);
        using var lifecycle = ApplicationLifecycleCoordinator.Create(_log);
        var server = new NonCooperativeDashboardServer();
        var runner = new WorkstationModeRunner(
            _log,
            (_, _, _) => server,
            TimeSpan.FromMilliseconds(75));
        var context = new StartupContext
        {
            CliArgs = CliArguments.Parse(["--mode", "workstation"]),
            ConfigPath = configPath,
            Config = cfg,
            Deployment = DeploymentContext.ForWorkstation(configPath, port: 4321),
            ConfigurationService = configService,
            DashboardServerFactory = (_, _, _) => server,
            Lifecycle = lifecycle,
            Log = _log,
            CancellationToken = lifecycle.StopWorkToken
        };

        var runTask = runner.RunAsync(context);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        lifecycle.SignalTermination();

        (await runTask.WaitAsync(TimeSpan.FromSeconds(2))).Should().Be(0);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
        server.StopCallCount.Should().Be(1);
        server.DisposeCallCount.Should().Be(1);

        server.ReleaseStop();
        await server.StopCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RunAsync_ImportWithoutAConfigurationFile_DoesNotStopTheFirstHostStart()
    {
        var originalDataRoot = Environment.GetEnvironmentVariable("MDC_DATA_ROOT");
        Environment.SetEnvironmentVariable("MDC_DATA_ROOT", null);
        try
        {
            var root = CreateTempDirectory();
            var configPath = Path.Combine(root, "appsettings.json");
            var csv = Path.Combine(root, "bars.csv");
            await File.WriteAllTextAsync(csv, "Date,Open,High,Low,Close,Volume\n2024-01-02,10,11,9,10.5,1000\n");
            var dataRoot = Path.Combine(root, "data");
            await using var configService = new ConfigurationService(_log);
            var orchestrator = new HostModeOrchestrator(
                _log,
                (_, _, _) => throw new InvalidOperationException("An import should not start the dashboard server."));

            var exitCode = await orchestrator.RunAsync(
                CliArguments.Parse(["--import-bars-csv", csv, "--import-bars-symbol", "SPY", "--import-bars-price-basis", "raw"]),
                new AppConfig { DataRoot = dataRoot },
                configPath,
                configService,
                DeploymentContext.ForCommand("import-bars-csv", configPath));

            exitCode.Should().Be(0);
            Directory.EnumerateFiles(dataRoot, "*", SearchOption.AllDirectories).Should().Contain(file => file.Contains("SPY"));
            var start = () => MissingConfigurationGuard.EnsureCanStart(configPath);
            start.Should().NotThrow("the import ran on a new installation, so no file was lost");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MDC_DATA_ROOT", originalDataRoot);
        }
    }

    [Fact]
    public async Task RunAsync_EmitsCorrelatedStartupPhaseDiagnostics()
    {
        var cfg = new AppConfig { DataRoot = CreateTempDirectory() };
        var cliArgs = CliArguments.Parse(["--help"]);
        var deployment = DeploymentContext.ForCommand("help", "accountNumber=ACCT-123456-test.json");
        await using var configService = new ConfigurationService(_log);
        var sink = new CollectingSink();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        var orchestrator = new HostModeOrchestrator(
            logger,
            (_, _, _) => throw new InvalidOperationException("Command dispatch should not start the dashboard server."));

        var exitCode = await orchestrator.RunAsync(cliArgs, cfg, deployment.ConfigPath, configService, deployment)
            .WaitAsync(TimeSpan.FromSeconds(10));

        exitCode.Should().Be(0);
        var events = sink.Events;
        var startupStart = events.Should().ContainSingle(evt =>
            evt.MessageTemplate.Text.Contains("Startup sequence started for {OperationName}", StringComparison.Ordinal))
            .Subject;
        var correlationId = startupStart.Properties["CorrelationId"].ToString();

        startupStart.Properties["OperationName"].ToString().Should().Contain("runtime.startup.sequence");
        startupStart.Properties["ComponentName"].ToString().Should().Contain("StartupOrchestrator");
        startupStart.Properties["ConfigPath"].ToString().Should().Contain("[REDACTED]");
        startupStart.Properties["ConfigPath"].ToString().Should().NotContain("ACCT-123456");

        events.Should().Contain(evt =>
            evt.MessageTemplate.Text.Contains("Startup phase completed for {OperationName}", StringComparison.Ordinal)
            && evt.Properties["CorrelationId"].ToString() == correlationId
            && evt.Properties["StartupPhase"].ToString().Contains("command-dispatch", StringComparison.Ordinal));
        events.Should().Contain(evt =>
            evt.MessageTemplate.Text.Contains("Startup sequence completed for {OperationName}", StringComparison.Ordinal)
            && evt.Properties["CorrelationId"].ToString() == correlationId
            && evt.Properties["ExitCode"].ToString().Contains("0", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MDC_CONFIG_PATH", _originalConfigPath);
        RestoreEnvironment(_originalEnvironment);
        Environment.CurrentDirectory = _originalCurrentDirectory;
        (_log as IDisposable)?.Dispose();

        foreach (var path in _tempDirectories.Where(Directory.Exists))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "meridian-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _tempDirectories.Add(path);
        return path;
    }

    private string CreateConfigFile(AppConfig cfg)
    {
        var path = Path.Combine(CreateTempDirectory(), "appsettings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, AppConfigJsonOptions.Write));
        return path;
    }

    private static Dictionary<string, string?> CaptureEnvironment(IEnumerable<string> names)
        => names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.OrdinalIgnoreCase);

    private static void RestoreEnvironment(IReadOnlyDictionary<string, string?> values)
    {
        foreach (var (name, value) in values)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static void ConfigureLocalInMemoryGovernanceFixture()
    {
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
        Environment.SetEnvironmentVariable(SecurityMasterStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(SecurityMasterStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(DirectLendingStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(DirectLendingStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(LedgerStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(LedgerStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(FundAccountsStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(FundAccountsStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(FundStructureStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(FundStructureStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(BankingStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(BankingStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable(MoneyMarketStartup.ConnectionStringVariable, null);
        Environment.SetEnvironmentVariable(MoneyMarketStartup.SchemaVariable, null);
        Environment.SetEnvironmentVariable("MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING", null);
        Environment.SetEnvironmentVariable("MERIDIAN_SCOPED_ACCESS_SCHEMA", null);
    }

    private sealed class FakeDashboardServer : IHostDashboardServer
    {
        private readonly CancellationTokenSource? _cts;
        private readonly bool _waitForStartCancellation;

        public FakeDashboardServer(
            string configPath,
            int port,
            CancellationTokenSource? cts = null,
            IApplicationLifecycleCoordinator? lifecycle = null,
            bool waitForStartCancellation = false)
        {
            ConfigPath = configPath;
            Port = port;
            _cts = cts;
            Lifecycle = lifecycle;
            _waitForStartCancellation = waitForStartCancellation;
        }

        public string ConfigPath { get; }
        public int Port { get; }
        public IApplicationLifecycleCoordinator? Lifecycle { get; }
        public int StartCallCount { get; private set; }
        public int StopCallCount { get; private set; }
        public int DisposeCallCount { get; private set; }
        public CancellationToken StopCancellationToken { get; private set; }

        public async Task StartAsync(CancellationToken ct = default)
        {
            StartCallCount++;
            if (_waitForStartCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
            }

            _cts?.Cancel();
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCallCount++;
            StopCancellationToken = ct;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NonCooperativeDashboardServer : IHostDashboardServer
    {
        private readonly TaskCompletionSource _releaseStop =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCallCount { get; private set; }
        public int DisposeCallCount { get; private set; }

        public Task StartAsync(CancellationToken ct = default)
        {
            Started.TrySetResult();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            StopCallCount++;
            await _releaseStop.Task.ConfigureAwait(false);
            StopCompleted.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            return ValueTask.CompletedTask;
        }

        public void ReleaseStop() => _releaseStop.TrySetResult();
    }

    private sealed class CollectingSink : ILogEventSink
    {
        private readonly object _gate = new();
        private readonly List<LogEvent> _events = [];

        public IReadOnlyList<LogEvent> Events
        {
            get
            {
                lock (_gate)
                {
                    return _events.ToArray();
                }
            }
        }

        public void Emit(LogEvent logEvent)
        {
            lock (_gate)
            {
                _events.Add(logEvent);
            }
        }
    }
}
