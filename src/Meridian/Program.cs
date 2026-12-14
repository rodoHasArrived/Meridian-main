using Meridian.Application.Composition.Startup;

namespace Meridian;

/// <summary>
/// Runs offline decision studies before starting a workspace or the application host.
/// </summary>
public partial class Program
{
    public static Task<int> Main(string[] args)
        => args is ["--decision-study", ..]
            ? DecisionStudyCli.RunAsync(args, Console.Out, Console.Error)
            : StartHostAsync(args);

    private static Task<int> StartHostAsync(string[] args)
        => DemoWorkspaceCli.Handles(args)
            ? DemoWorkspaceCli.RunAsync(args, DashboardServerBridge.Create)
            : ExternalEngineCli.Handles(args)
                ? ExternalEngineCli.RunAsync(args)
                : SharedStartupBootstrapper.RunAsync(args, DashboardServerBridge.Create);
}

// Partial Program class to support WebApplicationFactory in integration tests
// The main Program class remains available for test host discovery.
public partial class Program { }
