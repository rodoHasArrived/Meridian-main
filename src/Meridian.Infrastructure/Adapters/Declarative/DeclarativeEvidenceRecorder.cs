using Meridian.Execution.Logging;
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// Writes one instance's acquisition evidence to the durable store: the configuration revision in
/// force (once, before the first receipt) and a sealed receipt per acquisition.
/// </summary>
/// <remarks>
/// Evidence is written with <see cref="CancellationToken.None"/> because the acquisition it
/// describes has already happened. A store failure is logged and counted, not thrown: bars still
/// carry the instance identity as <c>Source</c>, and failing the request would only hide data the
/// provider did deliver.
/// </remarks>
public sealed class DeclarativeEvidenceRecorder
{
    private readonly IDeclarativeConnectorEvidenceStore _store;
    private readonly DeclarativeConnectorInstanceDescriptor _descriptor;
    private readonly TimeProvider _clock;
    private int _revisionRetained;
    private int _failures;

    /// <summary>Creates a recorder for one activated instance.</summary>
    public DeclarativeEvidenceRecorder(
        IDeclarativeConnectorEvidenceStore store,
        DeclarativeConnectorInstanceDescriptor descriptor,
        TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Evidence writes that failed.</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>
    /// Retains the configuration revision in force (first time only), for capabilities whose
    /// observations carry the revision as their evidence reference rather than a receipt.
    /// </summary>
    public async Task<bool> RetainRevisionAsync(ILogger log)
    {
        if (Volatile.Read(ref _revisionRetained) != 0)
            return true;
        try
        {
            await _store.RetainRevisionAsync(_descriptor.ToRevisionRecord(_clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _revisionRetained, 1);
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            log.Warning(ex, "Declarative provider {InstanceId} could not retain its configuration revision", _descriptor.Provenance.InstanceId);
            return false;
        }
    }

    /// <summary>Retains the revision (first time only) and a receipt for <paramref name="acquisition"/>.</summary>
    public async Task<bool> RetainAsync(DeclarativeBarAcquisition acquisition, string? responseDigest, ILogger log)
        => await RetainReceiptAsync(acquisition, responseDigest, log).ConfigureAwait(false) is not null;

    /// <summary>
    /// Retains the revision (first time only) and a receipt for <paramref name="acquisition"/>, and
    /// returns the sealed receipt, or null when it could not be retained.
    /// </summary>
    public async Task<DeclarativeAcquisitionReceipt?> RetainReceiptAsync(DeclarativeBarAcquisition acquisition, string? responseDigest, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(acquisition);
        try
        {
            if (Volatile.Read(ref _revisionRetained) == 0)
            {
                await _store.RetainRevisionAsync(_descriptor.ToRevisionRecord(_clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _revisionRetained, 1);
            }

            var receipt = ToReceipt(acquisition, responseDigest);
            await _store.AppendReceiptAsync(receipt, CancellationToken.None).ConfigureAwait(false);
            return receipt;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            log.Warning(ex, "Declarative provider {InstanceId} could not retain acquisition evidence for {Symbol}",
                acquisition.Provenance.InstanceId, LogSanitizer.Sanitize(acquisition.RequestedSymbol));
            return null;
        }
    }

    /// <summary>
    /// Health of this instance from its newest retained receipts. Reads the store only; nothing is
    /// contacted and no vendor quota is spent.
    /// </summary>
    public async Task<DeclarativeInstanceHealthAssessment> AssessHealthAsync(
        DeclarativeInstanceHealthOptions? options = null, CancellationToken ct = default)
    {
        options ??= DeclarativeInstanceHealthOptions.Default;
        var instanceId = _descriptor.Provenance.InstanceId;
        var page = await _store.GetReceiptsAsync(instanceId, null, options.Window, ct).ConfigureAwait(false);
        return DeclarativeInstanceHealth.Assess(instanceId, page.Receipts, _clock.GetUtcNow(), options, page.UnverifiableEntries);
    }

    /// <summary>Builds the sealed receipt for one acquisition.</summary>
    public static DeclarativeAcquisitionReceipt ToReceipt(DeclarativeBarAcquisition acquisition, string? responseDigest)
    {
        ArgumentNullException.ThrowIfNull(acquisition);
        var provenance = acquisition.Provenance;
        var byCode = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var rejection in acquisition.Rejections)
            byCode[rejection.Code] = byCode.TryGetValue(rejection.Code, out var count) ? count + 1 : 1;

        var receipt = new DeclarativeAcquisitionReceipt(
            DeclarativeConnectorEvidence.ReceiptSchemaVersion,
            string.Empty,
            provenance.InstanceId,
            provenance.ConnectorId,
            provenance.ConnectorVersion,
            provenance.DefinitionRevision,
            provenance.InstanceRevision,
            provenance.Environment,
            acquisition.RequestedSymbol,
            acquisition.ProviderSymbol,
            acquisition.From,
            acquisition.To,
            acquisition.Outcome,
            acquisition.PagesRequested,
            acquisition.RowsReceived,
            acquisition.Bars.Count,
            acquisition.DuplicateRowsCollapsed,
            acquisition.Rejections.Count,
            new Dictionary<string, int>(byCode, StringComparer.Ordinal),
            acquisition.Rejections
                .Take(DeclarativeConnectorEvidence.MaxRejectionSamples)
                .Select(static r => new DeclarativeRejectionSample(r.RowIndex, r.SessionDate, r.Code, r.Detail))
                .ToArray(),
            acquisition.Bars.Count == 0 ? null : acquisition.Bars.Min(static b => b.SessionDate),
            acquisition.Bars.Count == 0 ? null : acquisition.Bars.Max(static b => b.SessionDate),
            provenance.PriceBasis,
            provenance.Currency,
            DeclarativeConnectorEvidence.ComputeBarsDigest(acquisition.Bars),
            responseDigest,
            acquisition.ReceivedAtUtc);
        return DeclarativeConnectorEvidence.Seal(receipt);
    }
}
