using Meridian.Contracts.ReferenceRates;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// Presents one declarative provider instance's exchange-rate fixings through the shared
/// <see cref="IReferenceFxFixingSource"/> contract, so rate review and accounting rate sets consume a
/// configuration-only publisher without provider-specific code.
/// </summary>
/// <remarks>
/// <para>
/// The instance is activated by its first request: registering a publisher reads no secret and opens
/// no connection. A missing secret is reported on each request instead of looking like a publisher
/// with no rates.
/// </para>
/// <para>
/// Fixings are read to prepare accounting rates, so the operator must have entitled the instance for
/// <c>valuation</c>. That is checked before the secret is read or anything is sent.
/// </para>
/// </remarks>
public sealed class DeclarativeReferenceFxSource : IReferenceFxFixingSource, IReferenceRateSourceDescriptor, IDisposable
{
    private readonly DeclarativeConnectorInstanceDescriptor _descriptor;
    private readonly DeclarativeConnectorRuntime _runtime;
    private readonly DeclarativeFxFixingsSpec _spec;
    private readonly ILogger? _log;
    private readonly Lock _gate = new();
    private DeclarativeHistoricalDataProvider? _instance;
    private bool _disposed;

    /// <param name="descriptor">A discovered instance whose definition declares exchange-rate fixings.</param>
    /// <param name="runtime">Host runtime that owns the shared handler, budgets, gate and evidence store.</param>
    /// <param name="log">Logger for the activated instance.</param>
    public DeclarativeReferenceFxSource(
        DeclarativeConnectorInstanceDescriptor descriptor, DeclarativeConnectorRuntime runtime, ILogger? log = null)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _spec = descriptor.Spec.FxFixings
            ?? throw new ArgumentException("The instance does not declare exchange-rate fixings.", nameof(descriptor));
        _log = log;
    }

    /// <inheritdoc />
    public string Name => _descriptor.Provenance.InstanceId;

    /// <inheritdoc cref="IReferenceFxFixingSource.DisplayName" />
    /// <remarks>A non-production instance says so: its numbers could otherwise be mistaken for the publisher's real fixings.</remarks>
    public string DisplayName => _descriptor.Provenance.Environment == "production"
        ? $"{_descriptor.Spec.DisplayName} ({Name})"
        : $"{_descriptor.Spec.DisplayName} ({Name}, {_descriptor.Provenance.Environment})";

    /// <inheritdoc />
    public string BaseCurrency => _spec.BaseCurrency;

    /// <inheritdoc />
    public bool RequiresCredential => _descriptor.Spec.AuthenticationType != DeclarativeAuthenticationType.None;

    /// <summary>Whether the operator entitled this instance to prepare accounting rates.</summary>
    public bool IsEntitledForValuation => _descriptor.PermittedUses?.Contains(HistoricalDataUse.Valuation) == true;

    /// <inheritdoc />
    public IReadOnlyList<ReferenceRateSeriesDto> Series => _spec.RateColumns.Keys.Order(StringComparer.Ordinal)
        .Select(code => new ReferenceRateSeriesDto(code, _spec.Description,
            _spec.Quotation == DeclarativeFxQuotation.CurrencyPerBase ? $"{code} per {BaseCurrency}" : $"{BaseCurrency} per {code}", code))
        .ToArray();

    /// <inheritdoc />
    public string Notes
    {
        get
        {
            var direction = _spec.Quotation == DeclarativeFxQuotation.CurrencyPerBase
                ? $"units of currency per one {BaseCurrency}"
                : $"{BaseCurrency} per unit of currency";
            var entitlement = IsEntitledForValuation ? string.Empty : " Not usable yet: the instance's permittedUses do not include valuation.";
            return $"{_spec.Description}. Reference fixings quoted as {direction}, from a configured connector. Not a tradable rate.{entitlement}";
        }
    }

    /// <inheritdoc />
    public Task<ReferenceFxFixingBatch> GetFixingsAsync(
        IReadOnlyCollection<string> quoteCurrencies, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (!IsEntitledForValuation)
            throw new InvalidOperationException(
                $"{Name} is not entitled for valuation. Confirm the publisher's terms and add valuation to the instance's permittedUses. Nothing was requested.");
        return Activate().GetFxFixingsAsync(quoteCurrencies, from, to, ct);
    }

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
