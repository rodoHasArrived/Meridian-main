using Meridian.Application.Composition.Startup;

namespace Meridian;

/// <summary>
/// Dispatches host startup and demo-workspace commands through the shared application bootstrapper.
/// </summary>
public partial class Program
{
    public static Task<int> Main(string[] args)
    {
        if (args is ["--economic-scenarios", ..])
            return Task.FromResult(EconomicScenarioCli.Run(args));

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
