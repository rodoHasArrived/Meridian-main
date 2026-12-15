using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Optional capability of a <see cref="IHistoricalDataProvider"/>: daily bars returned together with
/// the evidence of the acquisition that produced them (completeness, refused rows, requested
/// windows never asked for, and the retained receipt identity). The evidence belongs to the call,
/// so concurrent acquisitions from one provider never see each other's evidence.
/// </summary>
/// <remarks>
/// <see cref="IHistoricalDataProvider.GetDailyBarsAsync"/> must return the same bars as
/// <see cref="AcquireDailyBarsAsync"/>. Providers that do not implement this interface are
/// classified <see cref="HistoricalAcquisitionCompleteness.Unattested"/> by
/// <see cref="HistoricalAcquisitionEvidence.AcquireAsync"/>.
/// </remarks>
public interface IHistoricalAcquisitionEvidenceProvider : IHistoricalDataProvider
{
    /// <summary>Acquires daily bars and returns them with this acquisition's evidence.</summary>
    Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default);
}

/// <summary>Uniform evidence-bearing acquisition over evidence-capable and legacy providers.</summary>
public static class HistoricalAcquisitionEvidence
{
    /// <summary>
    /// Acquires daily bars from <paramref name="provider"/>. A provider without evidence capability
    /// is asked through <see cref="IHistoricalDataProvider.GetDailyBarsAsync"/> and its acquisition
    /// is explicitly classified unattested rather than assumed complete.
    /// </summary>
    public static async Task<HistoricalDailyBarAcquisition> AcquireAsync(
        IHistoricalDataProvider provider, string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider is IHistoricalAcquisitionEvidenceProvider evidence)
            return await evidence.AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);

        var bars = await provider.GetDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return new(bars, HistoricalAcquisitionAttestation.Unattested(provider.Name, bars.Count));
    }
}
