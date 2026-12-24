using System.Collections;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition.Startup;
using Meridian.Application.Pipeline;
using Meridian.Platform.Coordination;
using Meridian.Platform.Monitoring.Core;
using Meridian.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// Many services take an optional logger and fall back to <c>NullLogger</c>. A registration factory
/// that forgets to pass one compiles and runs, but the service's warnings reach nobody
/// (performance-001). This composes the real workstation host, resolves its singletons and fails on
/// any that holds a <c>NullLogger</c>, directly or through a Meridian object it built itself.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class SingletonLoggerWiringTests(ITestOutputHelper output) : IDisposable
{
    private static readonly string[] HostVariables =
        ["MERIDIAN_USE_INMEMORY_GOVERNANCE", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"];

    // Process-wide static tables with no injection point; all they log is their own entry count.
    private static readonly Type[] StaticTables = [typeof(AlertRunbookRegistry), typeof(SloDefinitionRegistry)];

    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(SingletonLoggerWiringTests));
    private readonly string?[] _originalVariables = HostVariables.Select(Environment.GetEnvironmentVariable).ToArray();

    public void Dispose()
    {
        for (var i = 0; i < HostVariables.Length; i++)
            Environment.SetEnvironmentVariable(HostVariables[i], _originalVariables[i]);
        _artifacts.Dispose();
    }

    [Fact]
    public async Task WorkstationHostSingletons_DoNotLogToNullLogger()
    {
        Environment.SetEnvironmentVariable(HostVariables[0], "true");
        Environment.SetEnvironmentVariable(HostVariables[1], Environments.Development);
        Environment.SetEnvironmentVariable(HostVariables[2], Environments.Development);
        IServiceCollection? services = null;
        await using var server = new UiServer(
            WriteConfig(), port: 0, ApplicationLifecycleCoordinator.Create(Serilog.Log.Logger), ownsLifecycle: true,
            apiHostOptions: null, configureServices: composed => services = composed);
        var provider = ((WebApplication)typeof(UiServer)
            .GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!).Services;

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var silent = new SortedSet<string>(StringComparer.Ordinal);
        var singletonTypes = services!
            .Where(static d => d is { Lifetime: ServiceLifetime.Singleton, IsKeyedService: false, ServiceType.ContainsGenericParameters: false })
            .Select(static d => d.ServiceType)
            .Distinct()
            .ToArray();
        foreach (var type in singletonTypes)
        {
            try
            {
                foreach (var instance in provider.GetServices(type).OfType<object>())
                    Inspect(instance, instance.GetType().Name, visited, silent);
            }
            catch (InvalidOperationException ex)
            {
                // Providers without credentials and stores without a database refuse to resolve here.
                output.WriteLine($"Not inspected: {type.FullName}: {ex.Message}");
            }
        }

        visited.Select(static o => o.GetType()).Should().Contain(
            [typeof(LeaseManager), typeof(EventPipeline)], "otherwise the inspection no longer reaches the services it guards");
        silent.Should().BeEmpty("the registration must pass the service a logger");
    }

    private static void Inspect(object instance, string path, HashSet<object> visited, SortedSet<string> silent)
    {
        if (StaticTables.Contains(instance.GetType()) || !visited.Add(instance))
            return;
        for (var type = instance.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType.IsValueType || field.FieldType.IsPointer || field.GetValue(instance) is not { } value)
                    continue;
                if (IsNullLogger(value))
                    silent.Add($"{type.FullName}.{field.Name} (reached through {path})");
                else if (value is object[] or IList { IsFixedSize: false })
                {
                    foreach (var item in ((IEnumerable)value).OfType<object>().Where(IsMeridian).ToArray())
                        Inspect(item, $"{path}.{field.Name}[]", visited, silent);
                }
                else if (IsMeridian(value))
                    Inspect(value, $"{path}.{field.Name}", visited, silent);
            }
        }
    }

    private static bool IsMeridian(object value)
        => value.GetType().FullName?.StartsWith("Meridian.", StringComparison.Ordinal) == true;

    private static bool IsNullLogger(object value)
        => value is NullLogger or NullLoggerFactory
            || (value.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(NullLogger<>));

    private string WriteConfig()
    {
        var configPath = Path.Combine(_artifacts.RootPath, "appsettings.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            DataRoot = Path.Combine(_artifacts.RootPath, "data"),
            Compress = false,
            DataSource = "Synthetic",
            ApiHost = new { Urls = new[] { "http://127.0.0.1:0" }, ServeWorkstationAssets = false },
            Storage = new { NamingConvention = "BySymbol", DatePartition = "Daily", IncludeProvider = false },
            Backfill = new { Enabled = false, Provider = "stooq", Symbols = new[] { "SPY" } }
        }));
        return configPath;
    }
}
