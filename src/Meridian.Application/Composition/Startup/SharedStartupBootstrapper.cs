using System.Diagnostics;
using Meridian.Application.Commands;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Platform.Results;
using Meridian.Application.Services;
using Serilog;
using DeploymentContext = Meridian.Platform.Runtime.DeploymentContext;

namespace Meridian.Application.Composition.Startup;

/// <summary>
/// Factory delegate for creating the host-specific dashboard server implementation.
/// </summary>
public delegate IHostDashboardServer DashboardServerFactory(
    string configPath,
    int port,
    IApplicationLifecycleCoordinator lifecycle);

/// <summary>
/// Host-agnostic abstraction over the dashboard server used by shared startup orchestration.
/// </summary>
public interface IHostDashboardServer : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

/// <summary>
/// Shared bootstrap entry point for the console host.
/// Keeps <c>Program.cs</c> thin while reusing the same startup flow as the shared composition layer.
/// </summary>
public static class SharedStartupBootstrapper
{
    private static int _faultHandlersRegistered;

    public static async Task<int> RunAsync(string[] args, DashboardServerFactory dashboardServerFactory, CancellationToken ct = default)
    {
        // A standalone catalog query needs neither prepared configuration nor host logging.
        // In particular, stdout must contain just the requested document in JSON mode.
        if (ProviderCapabilitiesCommand.IsStandaloneQuery(args))
        {
            ct.ThrowIfCancellationRequested();
            var result = await new ProviderCapabilitiesCommand().ExecuteAsync(args, ct);
            return result.ExitCode;
        }

        // The setup readiness assessment must observe the installation as it is: preparing the
        // configuration, logging under the data root, or self-healing would change what it reports
        // and write files it promises not to write. It also keeps stdout to the one document.
        if (SetupReadinessCommand.IsStandaloneQuery(args))
        {
            ct.ThrowIfCancellationRequested();
            var configPath = SharedStartupHelpers.ResolveConfigPath(CliArguments.Parse(args));
            var result = await new SetupReadinessCommand(configPath).ExecuteAsync(args, ct);
            return result.ExitCode;
        }

        // Same reasoning: the feature switch report reads configuration as it stands and writes nothing.
        if (FeatureCapabilitiesCommand.IsStandaloneQuery(args))
        {
            ct.ThrowIfCancellationRequested();
            var configPath = SharedStartupHelpers.ResolveConfigPath(CliArguments.Parse(args));
            var result = await new FeatureCapabilitiesCommand(configPath).ExecuteAsync(args, ct);
            return result.ExitCode;
        }

        var bootstrapStopwatch = Stopwatch.StartNew();
        var cliArgs = CliArguments.Parse(args);
        var cfgPath = SharedStartupHelpers.ResolveConfigPath(cliArgs);
        var configProbeStopwatch = Stopwatch.StartNew();
        var initialCfg = SharedStartupHelpers.LoadConfigMinimal(cfgPath);
        configProbeStopwatch.Stop();

        // Levels and the JSON sink switch come from the Serilog section of the same config file.
        LoggingSetup.Initialize(LoggingOptions.FromJsonFile(cfgPath), initialCfg.DataRoot);
        RegisterFaultHandlers();
        var log = LoggingSetup.ForContext("Program");
        var deploymentContext = SharedStartupHelpers.ResolveDeployment(args, cfgPath);

        if (!string.IsNullOrWhiteSpace(deploymentContext.ModeResolutionError))
        {
            Console.Error.WriteLine(deploymentContext.ModeResolutionError);
            log.Error("Invalid deployment mode request: {ModeResolutionError}", deploymentContext.ModeResolutionError);
            LoggingSetup.CloseAndFlush();
            return 1;
        }

        log.Information(
            "Meridian bootstrap prepared in {ElapsedMs} ms (ConfigProbeMs={ConfigProbeMs}, Mode={Mode}, Command={Command}, Docker={IsDocker})",
            bootstrapStopwatch.ElapsedMilliseconds,
            configProbeStopwatch.ElapsedMilliseconds,
            deploymentContext.Mode,
            deploymentContext.Command,
            deploymentContext.IsDocker);

        return await RunCoreAsync(cliArgs, cfgPath, log, deploymentContext, dashboardServerFactory, ct);
    }

    /// <summary>
    /// Logs faults that no caller can catch, so a crash leaves its exception in the host log.
    /// </summary>
    private static void RegisterFaultHandlers()
    {
        if (Interlocked.Exchange(ref _faultHandlersRegistered, 1) != 0)
            return;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        LoggingSetup.ForContext("Program").Fatal(
            e.ExceptionObject as Exception,
            "Meridian host is terminating on an unhandled exception (IsTerminating={IsTerminating})",
            e.IsTerminating);
        LoggingSetup.CloseAndFlush();
    }

    /// <remarks>
    /// Does not close the logger: .NET keeps the process running after an unobserved task exception,
    /// and closing would silence the host's log until restart. The sinks write each event through.
    /// </remarks>
    internal static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        => LoggingSetup.ForContext("Program").Fatal(
            e.Exception,
            "A background task failed and nothing observed its exception; the host continues");

    private static async Task<int> RunCoreAsync(
        CliArguments cliArgs,
        string cfgPath,
        ILogger log,
        DeploymentContext deploymentContext,
        DashboardServerFactory dashboardServerFactory,
        CancellationToken ct)
    {
        var configStopwatch = Stopwatch.StartNew();
        using var lifecycle = ApplicationLifecycleCoordinator.Create(log, ct);
        await using var configService = new ConfigurationService(log);
        var cfg = configService.LoadAndPrepareConfig(cfgPath);
        configStopwatch.Stop();

        try
        {
            var orchestrator = new HostModeOrchestrator(log, dashboardServerFactory);
            log.Information("Meridian startup beginning (Mode={Mode}, Port={Port}, ConfigPath={ConfigPath}, ConfigLoadMs={ConfigLoadMs})",
                deploymentContext.Mode,
                deploymentContext.HttpPort,
                cfgPath,
                configStopwatch.ElapsedMilliseconds);
            var exitCode = await orchestrator.RunAsync(
                cliArgs,
                cfg,
                cfgPath,
                configService,
                deploymentContext,
                lifecycle.ShutdownToken,
                lifecycle);
            log.Information("Meridian host stopped with exit code {ExitCode}", exitCode);
            return exitCode;
        }
        catch (OperationCanceledException) when (lifecycle.ShutdownToken.IsCancellationRequested)
        {
            log.Information("Meridian shutdown completed after cancellation request ({Reason})", lifecycle.ShutdownReason);
            return 0;
        }
        catch (Exception ex)
        {
            var errorCode = ErrorCodeExtensions.FromException(ex);
            var friendlyError = FriendlyErrorFormatter.Format(ex);

            FriendlyErrorFormatter.DisplayError(friendlyError);
            log.Fatal(ex, "Meridian terminated unexpectedly (ErrorCode={ErrorCode}, ExitCode={ExitCode})",
                errorCode, errorCode.ToExitCode());

            return errorCode.ToExitCode();
        }
        finally
        {
            log.Information("Flushing Meridian logging pipeline");
            LoggingSetup.CloseAndFlush();
        }
    }
}
