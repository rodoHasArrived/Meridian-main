using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// Presents one declarative provider instance's interest-rate fixings through the shared
/// <see cref="ISecurityRateObservationProvider"/> contract, so the loan index review, bond reset
/// evidence and curve ingestion consume a configuration-only publisher without provider-specific code.
/// </summary>
/// <remarks>
/// <para>
/// The instance is activated by its first request: registering a publisher reads no secret and opens
/// no connection. A missing secret is reported on each request instead of looking like a publisher
/// with no rates.
/// </para>
/// <para>
/// Fixings are read to set accrual rates, so the operator must have entitled the instance for
/// <c>valuation</c>. That is checked before the secret is read or anything is sent. Whether a fixing
/// may be recorded as contractual is a separate statement: <see cref="IsPublisherOfRecord"/>.
/// </para>
/// </remarks>
public sealed class DeclarativeReferenceRateSource
    : ISecurityRateObservationProvider, IReferenceRateSourceDescriptor, IRateFixingAuthorityDeclaration, IDisposable
{
    private readonly DeclarativeConnectorInstanceDescriptor _descriptor;
    private readonly DeclarativeConnectorRuntime _runtime;
    private readonly DeclarativeRateFixingsSpec _spec;
    private readonly TimeProvider _clock;
    private readonly ILogger? _log;
    private readonly Lock _gate = new();
    private DeclarativeHistoricalDataProvider? _instance;
    private bool _disposed;

    /// <param name="descriptor">A discovered instance whose definition declares interest-rate fixings.</param>
    /// <param name="runtime">Host runtime that owns the shared handler, budgets, gate and evidence store.</param>
    /// <param name="log">Logger for the activated instance.</param>
    /// <param name="clock">Clock for the default window.</param>
    public DeclarativeReferenceRateSource(
        DeclarativeConnectorInstanceDescriptor descriptor, DeclarativeConnectorRuntime runtime, ILogger? log = null, TimeProvider? clock = null)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _spec = descriptor.Spec.RateFixings
            ?? throw new ArgumentException("The instance does not declare interest-rate fixings.", nameof(descriptor));
        _clock = clock ?? TimeProvider.System;
        _log = log;
    }

    /// <inheritdoc />
    public string Name => _descriptor.Provenance.InstanceId;

    /// <inheritdoc />
    /// <remarks>A non-production instance says so: its numbers could otherwise be mistaken for the publisher's real fixings.</remarks>
    public string DisplayName => _descriptor.Provenance.Environment == "production"
        ? $"{_descriptor.Spec.DisplayName} ({Name})"
        : $"{_descriptor.Spec.DisplayName} ({Name}, {_descriptor.Provenance.Environment})";

    /// <inheritdoc />
    public bool RequiresCredential => _descriptor.Spec.AuthenticationType != DeclarativeAuthenticationType.None;

    /// <inheritdoc />
    public bool IsPublisherOfRecord => _spec.Authority == DeclarativeRateAuthority.Administrator;

    /// <summary>Whether the operator entitled this instance to supply rates used in valuation and accrual.</summary>
    public bool IsEntitledForValuation => _descriptor.PermittedUses?.Contains(HistoricalDataUse.Valuation) == true;

    /// <inheritdoc />
    public IReadOnlyList<ReferenceRateSeriesDto> Series => _spec.Series.Values
        .OrderBy(static series => series.SeriesId, StringComparer.Ordinal)
        .Select(static series => new ReferenceRateSeriesDto(series.SeriesId, series.Description, UnitName(series.Unit), series.Currency))
        .ToArray();

    /// <inheritdoc />
    public string Notes
    {
        get
        {
            var authority = IsPublisherOfRecord
                ? "Declared as the publisher of record."
                : "Declared as a distributor of another publisher's rate: fixings can be compared but not recorded as contractual.";
            var lag = _spec.PublicationLagBusinessDays switch
            {
                null => string.Empty,
                0 => " Published on the day the rate applies to.",
                1 => " Published one business day after the date the rate applies to.",
                var days => $" Published {days} business days after the date the rate applies to."
            };
            var entitlement = IsEntitledForValuation ? string.Empty : " Not usable yet: the instance's permittedUses do not include valuation.";
            return $"{_spec.Description}. From a configured connector; each rate is dated by the day it applies to. {authority}{lag} Dates the publisher did not fix are absent, not carried forward.{entitlement}";
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityRateObservationDto>> GetRateObservationsAsync(
        string seriesId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(seriesId) || !_spec.Series.ContainsKey(seriesId.Trim()))
            throw new ArgumentException(
                $"{Name} declares no series named '{seriesId}'. Declared series: {string.Join(", ", _spec.Series.Keys.Order(StringComparer.Ordinal))}.");
        if (!IsEntitledForValuation)
            throw new InvalidOperationException(
                $"{Name} is not entitled for valuation. Confirm the publisher's terms and add valuation to the instance's permittedUses. Nothing was requested.");
        var end = to ?? DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var start = from ?? end.AddDays(-Math.Min(31, _spec.MaxWindowDays));
        return (await Activate().GetRateFixingsAsync(seriesId, start, end, ct).ConfigureAwait(false)).Observations;
    }

    private static string UnitName(DeclarativeRateUnit unit) => unit switch
    {
        DeclarativeRateUnit.Fraction => "Fraction",
        DeclarativeRateUnit.BasisPoints => "Basis points",
        _ => "Percent"
    };

    private DeclarativeHistoricalDataProvider Activate()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _instance ??= _runtime.Activate(_descriptor, out var failure, _log)
                ?? throw new InvalidOperationException($"{Name} is not active: {failure?.Diagnostics.FirstOrDefault()?.Message}");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _instance?.Dispose();
        }
    }
}
