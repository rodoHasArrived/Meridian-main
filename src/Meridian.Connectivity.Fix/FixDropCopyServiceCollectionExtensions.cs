using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Connectivity.Fix;

public static class FixDropCopyServiceCollectionExtensions
{
    /// <summary>
    /// Registers the read-only FIX drop-copy session when <see cref="FixDropCopyOptions.Enabled"/>
    /// is true. Valid configuration registers the account catalog and activity sync; invalid
    /// configuration registers only the session so its status explains what is missing.
    /// Nothing is registered when disabled.
    /// </summary>
    public static IServiceCollection AddFixDropCopy(this IServiceCollection services, FixDropCopyOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
            return services;

        services.TryAddSingleton(options);
        services.TryAddSingleton(sp => new FixDropCopySession(
            options,
            sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            sp.GetService<TimeProvider>()));
        services.AddHostedService<FixDropCopyHostedService>();

        if (options.Validate().Count == 0)
        {
            services.TryAddSingleton(sp => new FixDropCopyActivitySource(
                sp.GetRequiredService<FixDropCopySession>(), sp.GetService<TimeProvider>()));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageAccountCatalog, FixDropCopyActivitySource>(
                sp => sp.GetRequiredService<FixDropCopyActivitySource>()));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageActivitySync, FixDropCopyActivitySource>(
                sp => sp.GetRequiredService<FixDropCopyActivitySource>()));
        }
        return services;
    }
}

/// <summary>Starts and stops the session with the host. Never fails host start-up.</summary>
internal sealed class FixDropCopyHostedService(FixDropCopySession session) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        session.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        session.Stop();
        return Task.CompletedTask;
    }
}
