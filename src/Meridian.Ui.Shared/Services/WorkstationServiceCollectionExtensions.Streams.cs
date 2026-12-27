using Meridian.Application.Composition;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Collectors;
using Meridian.Ui.Shared.Streaming;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>Registers the quote and report-run stream fan-out and its host-configured options.</summary>
    private static void AddWorkstationStreams(this IServiceCollection services, CompositionConfiguration configuration)
    {
        // Quote-stream fan-out. The broadcaster is registered as the IQuoteUpdateNotifier so the
        // QuoteCollector wakes it on quote changes; SSE connections subscribe via
        // IQuoteStreamBroadcaster. The endpoint still polls until the endpoint-switch increment, so
        // wiring this in changes no observable behaviour (no subscribers = no fan-out output).
        services.TryAddSingleton(sp =>
        {
            var stream = new QuoteStreamOptions();
            (configuration.HostConfiguration ?? sp.GetService<IConfiguration>())?
                .GetSection(QuoteStreamOptions.SectionName).Bind(stream);
            return stream;
        });
        services.TryAddSingleton(sp => new StreamConnectionRegistry(
            sp.GetRequiredService<QuoteStreamOptions>().MaxConcurrentStreamsPerSession));
        services.TryAddSingleton(sp => new QuoteStreamBroadcaster(
            sp,
            sp.GetRequiredService<StreamConnectionRegistry>(),
            sp.GetRequiredService<QuoteStreamOptions>()));
        services.TryAddSingleton<IQuoteStreamBroadcaster>(sp => sp.GetRequiredService<QuoteStreamBroadcaster>());
        services.TryAddSingleton<IQuoteUpdateNotifier>(sp => sp.GetRequiredService<QuoteStreamBroadcaster>());

        // Report-run status stream (shadow until the SSE endpoint lands in D2). Shares the quote
        // stream's registry cap and options. Registered as IReportingRunNotifier so run persistence
        // wakes it (ReportingOrchestrationService resolves the notifier). No endpoint => no
        // subscribers => no observable behaviour change yet.
        services.TryAddSingleton(sp => new ReportRunStreamBroadcaster(
            sp,
            sp.GetRequiredService<StreamConnectionRegistry>(),
            sp.GetRequiredService<QuoteStreamOptions>()));
        services.TryAddSingleton<IReportingRunNotifier>(sp => sp.GetRequiredService<ReportRunStreamBroadcaster>());
    }
}
