using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Api;

namespace Meridian.Wpf.ViewModels;

public sealed partial class BackfillViewModel
{
    private long _providerRead;
    private string _providerListStatus = "Reading providers from the host…";
    private IReadOnlyList<ProviderChoice> _providers = [];
    private ProviderChoice? _selectedProvider;

    public sealed record ProviderChoice(string Name, string Label, string[] Intervals)
    {
        public string Guidance => Intervals.Length == 0
            ? "Intervals unavailable. Check the estimate before starting."
            : "Host intervals · " + string.Join(", ", Intervals.Select(GetGranularityDisplay));

        public bool Supports(string interval) =>
            Intervals.Length == 0 || Intervals.Contains(interval, StringComparer.OrdinalIgnoreCase);
    }

    // Persist the requested provider separately. A temporary host failure or a
    // missing provider must not overwrite the user's selection with another source.
    public string PreferredProvider { get; set; } = "composite";

    public IReadOnlyList<ProviderChoice> Providers
    {
        get => _providers;
        private set => SetProperty(ref _providers, value);
    }

    public ProviderChoice? SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (value is not null)
                PreferredProvider = value.Name;
            if (SetProperty(ref _selectedProvider, value))
                RaisePropertyChanged(nameof(ProviderGuidance));
        }
    }

    public string ProviderGuidance => SelectedProvider?.Guidance ?? _providerListStatus;

    private void ResetProviders(string status)
    {
        _providerListStatus = status;
        SelectedProvider = null;
        Providers = [];
        RaisePropertyChanged(nameof(ProviderGuidance));
    }

    public async Task LoadProvidersAsync(CancellationToken ct)
    {
        var read = ++_providerRead;
        var revision = _backfillApiService.EndpointRevision;
        var response = await _backfillApiService.GetRequestProvidersAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (read != _providerRead || revision != _backfillApiService.EndpointRevision)
            return;
        if (!response.Success || response.Data is null)
        {
            ResetProviders(response.StatusCode is 401 or 403
                ? "Sign in and check access to historical data."
                : "Providers unavailable. Check the service and refresh.");
            return;
        }

        var choices = ProviderChoices(response.Data);
        if (choices.Count == 0)
        {
            ResetProviders(response.Data.Count == 0
                ? "No providers listed for this scope. Check provider configuration."
                : "No unambiguous providers available. Review host configuration.");
            return;
        }

        _providerListStatus = $"The host did not list {PreferredProvider}. Choose a provider for this request.";
        Providers = choices;
        SelectedProvider = choices.SingleOrDefault(p => string.Equals(p.Name, PreferredProvider, StringComparison.OrdinalIgnoreCase));
        RaisePropertyChanged(nameof(ProviderGuidance));
    }

    internal static IReadOnlyList<ProviderChoice> ProviderChoices(IEnumerable<BackfillProviderInfo> providers) =>
        providers.Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Name) && p.Name == p.Name.Trim())
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1 && group.First().IsAvailable)
            .Select(group => group.Single())
            .Select(p => new ProviderChoice(p.Name,
                string.IsNullOrWhiteSpace(p.DisplayName) || p.DisplayName.Equals(p.Name, StringComparison.OrdinalIgnoreCase)
                    ? p.Name : $"{p.DisplayName} ({p.Name})",
                (p.SupportedGranularities ?? []).Where(g => !string.IsNullOrWhiteSpace(g))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
}
