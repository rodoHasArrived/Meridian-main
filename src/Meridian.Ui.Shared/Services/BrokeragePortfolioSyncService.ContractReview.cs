using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// Compares broker-reported notionals with terms known at retrieval. No positions, cases or
    /// reference data are changed. A discrepancy may reflect the broker's valuation convention.
    /// </summary>
    internal async Task<BrokerageContractReviewDto?> ReviewContractMultipliersAsync(
        Guid accountId, IRecordedIdentifierBatchReader master, ISecurityTermsValidTimeReader terms, CancellationToken ct)
    {
        var snapshot = await GetActivityForActiveLinkAsync(accountId, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.FundAccountId != accountId || snapshot.Link.FundAccountId != accountId
            || snapshot.Status.FundAccountId != accountId || !snapshot.Status.IsLinked || snapshot.Status.IsStale
            || snapshot.Status.PortfolioComplete != true || snapshot.Status.PortfolioReceived != true
            || snapshot.PortfolioRetrievedAt is not { } retrievedAt
            || SnapshotAgeStatus(_timeProvider.GetUtcNow() - retrievedAt) != "current")
            return null;

        var review = await CompareContractMultipliersAsync(snapshot, retrievedAt, master, terms, ct).ConfigureAwait(false);
        // A long history read must not return data for an account that has since been relinked.
        var current = await GetActivityForActiveLinkAsync(accountId, ct).ConfigureAwait(false);
        return current?.Link == snapshot.Link && current.SyncedAt == snapshot.SyncedAt
            && current.PortfolioRetrievedAt == retrievedAt && !current.Status.IsStale
            && SnapshotAgeStatus(_timeProvider.GetUtcNow() - retrievedAt) == "current" ? review : null;
    }

    internal static async Task<BrokerageContractReviewDto> CompareContractMultipliersAsync(
        FundAccountBrokerageSyncActivityDto snapshot, DateTimeOffset at, IRecordedIdentifierBatchReader master,
        ISecurityTermsValidTimeReader terms, CancellationToken ct)
    {
        var contracts = 0;
        var compared = 0;
        var candidates = new List<(FundAccountBrokeragePositionDto Position, string AssetClass,
            RecordedIdentifierLookup Lookup, decimal Price, decimal Value)>();
        foreach (var position in snapshot.Positions)
        {
            if (!ProviderAssetClassCodeCatalog.TryResolveCodeIgnoreCase(snapshot.Link.ProviderId, position.AssetClass, out var code)
                || code.CatalogAssetClass is not (SecurityAssetClassNames.Option or SecurityAssetClassNames.Future))
                continue;

            contracts++;
            if (position.ValuationBasis != nameof(BrokeragePositionValuationBasis.ProviderReported)
                || position.MarkFreshness is { Status: not "Current" }
                || string.IsNullOrWhiteSpace(position.Symbol) || position.Symbol.Length > 256
                || string.IsNullOrWhiteSpace(position.Currency)
                || position.MarketPrice is not { } price || price <= 0m || position.MarketValue is not { } value
                || position.Quantity == 0m || Math.Sign(position.Quantity) != Math.Sign(value))
                continue;

            var kind = code.CatalogAssetClass == SecurityAssetClassNames.Option
                ? SecurityIdentifierKind.OccOptionSymbol : SecurityIdentifierKind.Ticker;
            if (SecurityIdentifierNormalizer.NormalizeValue(kind, position.Symbol).Length != 0)
                candidates.Add((position, code.CatalogAssetClass, new(kind, position.Symbol), price, value));
        }

        var differences = new List<BrokerageContractDifferenceDto>();
        var lookups = candidates.GroupBy(row => row.Lookup);
        foreach (var chunk in lookups.Chunk(IRecordedIdentifierBatchReader.MaxBatchSize))
        {
            var batch = await master.ResolveRecordedIdentifiersAsync(
                new(at, chunk.Select(group => group.Key).ToArray(), at), ct).ConfigureAwait(false);
            if (batch.RecordedAsOfUtc != at || batch.EffectiveAsOfUtc != at || batch.Results.Count != chunk.Length)
                throw new InvalidOperationException("Security Master returned a different snapshot or lookup count.");

            foreach (var (group, match) in chunk.Zip(batch.Results))
            {
                ct.ThrowIfCancellationRequested();
                if (group.Key != match.Lookup || match.Status != RecordedIdentifierStatus.Unique
                    || match.Security is not { Status: SecurityStatusDto.Active } security)
                    continue;
                var segment = await terms.GetValidAtAsync(security.SecurityId, at, at, ct).ConfigureAwait(false);
                if (segment is null || segment.SecurityId != security.SecurityId
                    || segment.RecordedStreamVersion > security.Version || segment.Definition.Status != SecurityStatusDto.Active)
                    continue;

                var definition = segment.Definition;
                var descriptor = SecurityAssetClassCatalog.GetOrDefault(definition.LegacyAssetClass ?? definition.AssetClass);
                if (descriptor.LotMultiplierTermKey is not { } key)
                    continue;
                // Never substitute a current multiplier or a default for missing retained terms.
                var stored = definition.LegacyAssetSpecificTerms;
                if (stored is null && segment.RecordedStreamVersion == security.Version)
                    stored = security.AssetSpecificTerms;
                if (stored is null)
                    continue;
                var upgraded = SecurityAssetClassTermsUpgrader.UpgradeForRead(security.AssetClass, stored.Value);
                if (SecurityTermReader.ReadDecimal(upgraded, key) is not decimal multiplier || multiplier <= 0m)
                    continue;

                foreach (var (position, assetClass, _, price, value) in group)
                {
                    if (assetClass != security.AssetClass || assetClass != (definition.LegacyAssetClass ?? definition.AssetClass)
                        || !string.Equals(position.Currency, definition.Currency, StringComparison.OrdinalIgnoreCase)
                        || position.Security is { } bound && (bound.SecurityId != security.SecurityId
                            || bound.CoverageStatus != WorkstationSecurityCoverageStatus.Resolved))
                        continue;

                    if (!TryCompareContract(position.Quantity, price, value, definition.Currency, multiplier, out var implied))
                        continue;
                    compared++;
                    if (implied.HasValue)
                        differences.Add(new(security.SecurityId, segment.StreamVersion, position.Symbol, assetClass,
                            definition.Currency, position.Quantity, price, value, multiplier, implied.Value));
                }
            }
        }

        return new(snapshot.FundAccountId, snapshot.Link.LinkId, snapshot.Link.ProviderId, snapshot.SyncedAt,
            at, snapshot.Positions.Count, compared, contracts - compared, differences);
    }

    private static bool TryCompareContract(
        decimal quantity, decimal price, decimal value, string currency, decimal multiplier, out decimal? difference)
    {
        difference = null;
        try
        {
            var units = quantity * multiplier;
            var denominator = quantity * price;
            if (units == 0m || denominator == 0m)
                return false;
            // Allow half a currency minor unit of rounding in both the mark and the reported total.
            var halfUnit = CurrencyMinorUnits.GetPrecision(currency) switch
            {
                0 => 0.5m,
                3 => 0.0005m,
                4 => 0.00005m,
                _ => 0.005m
            };
            var tolerance = (Math.Abs(units) + 1m) * halfUnit;
            if (Math.Abs(value - units * price) > tolerance)
                difference = value / denominator;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }
}
