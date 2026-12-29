using Meridian.Application.Composition.Startup;

namespace Meridian;

/// <summary>
/// Dispatches offline studies, scenarios and the ledger audit check before workspace or host startup.
/// </summary>
public partial class Program
{
    public static Task<int> Main(string[] args)
    {
        if (args is ["--decision-study", ..])
            return DecisionStudyCli.RunAsync(args, Console.Out, Console.Error);

        if (args is ["--economic-scenarios", ..])
            return Task.FromResult(EconomicScenarioCli.Run(args));

        if (LedgerAuditCli.Handles(args))
            return LedgerAuditCli.RunAsync(args, Console.Out);

        return DemoWorkspaceCli.Handles(args)
            ? DemoWorkspaceCli.RunAsync(args, DashboardServerBridge.Create)
            : ExternalEngineCli.Handles(args)
                ? ExternalEngineCli.RunAsync(args)
                : SharedStartupBootstrapper.RunAsync(args, DashboardServerBridge.Create);
    }
}

// Partial Program class to support WebApplicationFactory in integration tests
// The main Program class remains available for test host discovery.
public partial class Program { }
