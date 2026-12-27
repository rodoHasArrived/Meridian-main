using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Composition;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Storage.DirectLending;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddServicerStatements(IServiceCollection services, CompositionConfiguration configuration)
    {
        services.TryAddSingleton<IServicerStatementBatchStore>(CreateServicerStatementStore);
        services.TryAddSingleton<IServicerSourcePolicy>(sp => CreateServicerSourcePolicy(sp, configuration));
        services.TryAddSingleton<IDirectLendingServicerStatementService>(sp =>
            new DirectLendingServicerStatementService(
                sp.GetRequiredService<IDirectLendingService>(),
                sp.GetRequiredService<IServicerStatementBatchStore>(),
                sp.GetRequiredService<IServicerSourcePolicy>()));
    }

    private static IServicerStatementBatchStore CreateServicerStatementStore(IServiceProvider services)
    {
        var directory = Path.Combine(ResolveWorkstationDataDirectory(services), "direct-lending");
        if (services.GetRequiredService<IDirectLendingService>() is PostgresDirectLendingService)
        {
            // Never fall back to file claims for database-backed loan commands.
            var database = services.GetRequiredService<IDirectLendingStateStore>() as IServicerRemittanceStore
                ?? throw new InvalidOperationException("The loan database must support remittance admission and receipts.");
            return new PostgresServicerStatementBatchStore(database, directory);
        }

        return new FileServicerStatementBatchStore(directory);
    }

    internal static IServicerSourcePolicy CreateServicerSourcePolicy(
        IServiceProvider services, CompositionConfiguration configuration)
    {
        var json = configuration["MERIDIAN_DIRECT_LENDING_SERVICER_SOURCES"];
        ServicerSourceBinding[] bindings = string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize(json, ServicerSourceJsonContext.Default.ServicerSourceBindingArray)
                ?? throw new InvalidOperationException("Expected a JSON array of authorized servicer sources.");

        var accessor = services.GetRequiredService<IWorkstationTenantContextAccessor>();
        var http = services.GetRequiredService<IHttpContextAccessor>();
        var book = services.GetService<DirectLendingOptions>()?.LedgerBookId;
        // Only the accessor is shared. Resolve the current principal on every operation.
        return new ServicerSourcePolicy(bindings, () =>
            http.HttpContext is { } request && !EndpointAuthorization.IsNonSessionPrincipal(request) &&
            accessor.TryGetCurrent(out var context) && context.HasTenantScope &&
            TenantReadPredicate.IsResolvedTenant(context.CompanyId) && !string.IsNullOrWhiteSpace(context.Actor) &&
            (context.Permissions & (UserPermission.ViewDirectLending | UserPermission.ManageDirectLending)) != 0
                ? new ServicerSourceCaller(context.TenantId!, context.CompanyId!, context.Actor, book)
                : null);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ServicerSourceBinding[]))]
internal sealed partial class ServicerSourceJsonContext : JsonSerializerContext;
