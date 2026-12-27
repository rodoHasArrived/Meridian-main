using Meridian.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Hosting;
using EnvironmentVariableScope = Meridian.Tests.Identity.EnvironmentVariableScope;

namespace Meridian.Tests.Ui;

/// <summary>
/// Keep local UiServer fixtures on the file-backed graph even when the integration
/// runner supplies database settings. These tests compose the host without migrating
/// a database. Use only in collections that disable parallelization.
/// </summary>
internal sealed class UiServerDevelopmentEnvironmentScope : IDisposable
{
    private readonly EnvironmentVariableScope _settings = new();

    private UiServerDevelopmentEnvironmentScope()
    {
        _settings.Set("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true")
            .Set("ASPNETCORE_ENVIRONMENT", Environments.Development)
            .Set("DOTNET_ENVIRONMENT", Environments.Development)
            .Set(MeridianDatabaseEnvironment.UnifiedVariable, null)
            .Set("MERIDIAN_REPORTING_CONNECTION_STRING", null)
            .Set(ReconciliationBreakQueueServiceCollectionExtensions.ConnectionStringSetting, null)
            .Set("MERIDIAN_DIRECT_LENDING_CONNECTION_STRING", null);
        foreach (var name in MeridianDatabaseEnvironment.PropagatedConnectionStringVariables)
            _settings.Set(name, null);
    }

    public static UiServerDevelopmentEnvironmentScope Enable() => new();

    public void Dispose() => _settings.Dispose();
}
