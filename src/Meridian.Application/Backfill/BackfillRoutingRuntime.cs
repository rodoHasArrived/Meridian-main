using Meridian.Application.UI;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.Core.IO;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Application.Backfill;

/// <summary>Publishes historical routing settings over boot-built adapters for the next job.</summary>
public sealed class BackfillRoutingRuntime(ConfigStore store, IServiceProvider services)
    : IHostedService, IConfigurationRuntimeApplier, IDisposable
{
    private static readonly Dictionary<string, string> EditableProviders = BackfillProviderCatalog.Providers
        .Where(provider => provider.Id != "openfigi")
        .Select(provider => provider.Id)
        .Append(SyntheticMarketDataConfig.ProviderId)
        .ToDictionary(id => ProviderIdentity.NormalizeId(id), id => id, StringComparer.Ordinal);

    private static readonly string SyntheticId = ProviderIdentity.NormalizeId(SyntheticMarketDataConfig.ProviderId);

    private readonly object _gate = new();
    private BackfillRoutingSnapshot? _current;
    private BackfillConfig? _applied;
    private IHistoricalDataProvider[] _available = [];
    private IHistoricalDataProvider[] _owned = [];
    private BackfillRoutingAdmission? _admission;
    private IDisposable? _attachment;
    private bool _disposed;
    private bool _syntheticSetOutsideFile;

    public string Name => "Historical backfill routing";
    public bool ReconcilePendingPaths => true;
    public BackfillRoutingSnapshot? Current => Volatile.Read(ref _current);
    public BackfillRoutingAdmission? Admission => _admission;

    /// <summary>
    /// True when an environment variable or overlay file turns generated prices on for this host.
    /// The saved switch cannot turn them off then, so they stay in every routing snapshot.
    /// </summary>
    public bool SyntheticSetOutsideFile => Volatile.Read(ref _syntheticSetOutsideFile);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var factory = services.GetService<ProviderFactory>();
        if (factory is null)
            return;

        var config = store.Load();
        var backfill = config.Backfill ?? new BackfillConfig();
        var prepared = await factory.PrepareCredentialsAsync(cancellationToken).ConfigureAwait(false);
        using (prepared.Activate())
        {
            var registry = services.GetService<ProviderRegistry>();
            var active = registry?.GetBackfillProviders();
            var owned = factory.CreateStandbyBackfillProviders();
            if (active is null)
            {
                active = factory.CreateBackfillProviders();
                owned = [.. owned, .. active];
            }

            // The registry holds what the host's prepared configuration enabled, not just the saved file.
            _syntheticSetOutsideFile = active.Any(provider => ProviderId(provider) == SyntheticId)
                && IsSyntheticSetOutsideFile(config);
            _owned = owned.ToArray();
            _available = active.Concat(_owned).DistinctBy(ProviderId).ToArray();
        }

        var writer = services.GetService<IAtomicFileWriter>();
        var history = writer is null ? null : ProviderRateLimitHistory.ForDataRoot(store.GetDataRoot(config), writer);
        _admission = new BackfillRoutingAdmission(_available, backfill.Jobs?.MaxConcurrentPerProvider ?? 2, history);
        _applied = backfill;
        Volatile.Write(ref _current, BuildSnapshot(backfill, _admission));
        _attachment = ConfigurationRuntimeAppliers.Attach(store.ConfigPath, this);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _attachment, null)?.Dispose();
        return Task.CompletedTask;
    }

    public bool Handles(string path)
    {
        var parts = path.Split('.');
        if (!string.Equals(parts[0], "Backfill", StringComparison.OrdinalIgnoreCase))
            return false;
        if (parts.Length >= 2 && parts[1].Equals("OperationalBudgets", StringComparison.OrdinalIgnoreCase))
            return true;
        if (parts.Length == 2)
        {
            return parts[1].ToUpperInvariant() is "PROVIDER" or "ENABLEFALLBACK" or
                "ENABLERATELIMITROTATION" or "RATELIMITROTATIONTHRESHOLD";
        }
        return parts.Length == 4 && string.Equals(parts[1], "Providers", StringComparison.OrdinalIgnoreCase) &&
            EditableProviders.ContainsKey(ProviderIdentity.NormalizeId(parts[2])) &&
            (string.Equals(parts[3], "Enabled", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parts[3], "Priority", StringComparison.OrdinalIgnoreCase));
    }

    public Task<IReadOnlyList<ConfigurationApplyEntry>> ApplyAsync(
        AppConfig previous,
        AppConfig next,
        IReadOnlyList<string> changedPaths,
        CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || _applied is null || _admission is null)
                return Task.FromResult(Outcomes(ConfigurationApplyKind.Deferred, "The historical routing runtime is unavailable."));

            var settings = next.Backfill ?? new BackfillConfig();
            var previousOptions = _applied.Providers ?? new BackfillProvidersConfig();
            var options = settings.Providers ?? new BackfillProvidersConfig();
            var unavailable = EditableProviders.OrderBy(pair => pair.Key, StringComparer.Ordinal).FirstOrDefault(pair =>
                !ReadRoute(previousOptions, pair.Value).Enabled &&
                ReadRoute(options, pair.Value).Enabled &&
                !_available.Any(provider => ProviderId(provider) == pair.Key)).Key;
            if (unavailable is not null)
            {
                return Task.FromResult(Outcomes(ConfigurationApplyKind.Deferred,
                    $"{unavailable} has no adapter built with the host's active credentials. The previous routing order is still in effect."));
            }

            var routingSettings = _applied with
            {
                OperationalBudgets = settings.OperationalBudgets,
                Providers = settings.Providers,
                Provider = settings.Provider,
                EnableFallback = settings.EnableFallback,
                EnableRateLimitRotation = settings.EnableRateLimitRotation,
                RateLimitRotationThreshold = settings.RateLimitRotationThreshold
            };
            foreach (var provider in settings.OperationalBudgets?.Keys.AsEnumerable() ?? [])
                BackfillQuotaPlanner.GetPolicy(settings, provider);
            var snapshot = BuildSnapshot(routingSettings, _admission);
            Volatile.Write(ref _current, snapshot);
            _applied = routingSettings;
            return Task.FromResult(Outcomes(ConfigurationApplyKind.AppliedLive, "Applies to the next job."));
        }

        IReadOnlyList<ConfigurationApplyEntry> Outcomes(ConfigurationApplyKind kind, string detail)
            => changedPaths.Select(path => new ConfigurationApplyEntry(path, kind, detail)).ToArray();
    }

    private BackfillRoutingSnapshot BuildSnapshot(BackfillConfig settings, BackfillRoutingAdmission admission)
    {
        var options = settings.Providers ?? new BackfillProvidersConfig();
        var providers = new List<BackfillRoutingProvider>();
        foreach (var provider in _available)
        {
            if (!EditableProviders.TryGetValue(ProviderId(provider), out var catalogId))
            {
                providers.Add(new BackfillRoutingProvider(provider, provider.Priority));
                continue;
            }
            var option = _syntheticSetOutsideFile && ProviderId(provider) == SyntheticId
                ? (Enabled: true, provider.Priority)
                : ReadRoute(options, catalogId);
            if (option.Enabled)
                providers.Add(new BackfillRoutingProvider(provider, option.Priority));
        }
        return new BackfillRoutingSnapshot(providers, settings, admission, DateTimeOffset.UtcNow);
    }

    private bool IsSyntheticSetOutsideFile(AppConfig saved)
    {
        if (saved.Backfill?.Providers?.Synthetic is not { Enabled: true } synthetic)
            return true;

        // The file also turns it on. Ask what the other layers would do if it did not.
        var switchedOff = saved with
        {
            Backfill = saved.Backfill with { Providers = saved.Backfill.Providers with { Synthetic = synthetic with { Enabled = false } } }
        };
        return EffectiveConfigurationResolver.Resolve(switchedOff, store.ConfigPath, new ConfigEnvironmentOverride())
            .Effective.Backfill?.Providers?.Synthetic?.Enabled == true;
    }

    /// <summary>
    /// Generated prices are opt-in and stay outside <see cref="BackfillProviderCatalog"/>, whose
    /// entries count as observed vendors. Only their switch and priority are routed here.
    /// </summary>
    private static (bool Enabled, int Priority) ReadRoute(BackfillProvidersConfig options, string id)
    {
        if (id == SyntheticMarketDataConfig.ProviderId)
        {
            var synthetic = options.Synthetic ?? new SyntheticMarketDataConfig();
            return (synthetic.Enabled, Math.Max(0, synthetic.Priority));
        }

        var option = BackfillProviderCatalog.Read(options, id);
        return (option.Enabled, option.Priority);
    }

    private static string ProviderId(IHistoricalDataProvider provider) => ProviderIdentity.NormalizeId(provider.Name);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Interlocked.Exchange(ref _attachment, null)?.Dispose();
            Volatile.Write(ref _current, null);
            _admission?.Dispose();
            foreach (var provider in _owned)
                provider.Dispose();
        }
    }
}
