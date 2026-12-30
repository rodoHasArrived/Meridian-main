using System.Globalization;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FamilyOfficeReadService
{
    /// <summary>The part of an account's securities value that its listed positions do not explain.</summary>
    internal const string UnmatchedValueClass = "UnmatchedValue";

    /// <summary>
    /// Returns the positions reported together with <paramref name="snapshot"/>, or none. Positions from
    /// another statement or a later sync would describe a different balance, so they are not used.
    /// </summary>
    private async Task<IReadOnlyList<HeldPosition>> ReadHeldPositionsAsync(
        AccountSummaryDto account, AccountBalanceSnapshotDto? snapshot, BrokerageCoverage brokerage, CancellationToken ct)
    {
        if (snapshot is null || _fundAccountService is null)
            return [];

        if (StatementBalanceSource.IsStatement(snapshot.Source))
        {
            var statement = await _fundAccountService.GetCustodianSnapshotAsync(account.AccountId, snapshot.AsOfDate, ct: ct).ConfigureAwait(false);
            return statement?.Batch is { } batch && batch.AsOfDate == snapshot.AsOfDate
                && batch.Authority?.SourceEvidenceId == StatementBalanceSource.EvidenceFor(snapshot.ExternalReference)
                    ? [.. statement.Lines.Select(static line => new HeldPosition(line.Identifier, line.Identifier,
                        line.SecurityName ?? line.Identifier, line.AssetClass, line.Currency, line.Quantity, line.MarketValue,
                        line.CostBasis is { } cost ? line.MarketValue - cost : null, line.Bond?.AccruedInterest ?? line.AccruedInterest))]
                    : [];
        }

        if (ObservedBalanceSource.IsObserved(snapshot.Source))
        {
            var observed = _observedPositions is null ? null : await _observedPositions(account.AccountId, snapshot, ct).ConfigureAwait(false);
            return observed is null ? [] : [.. observed.Positions.Select(static row => new HeldPosition(
                row.PositionId ?? row.Symbol, row.Symbol, row.Name ?? row.Symbol, row.AssetClass, row.Currency,
                row.Quantity, row.MarketValue, row.UnrealizedGain, null))];
        }

        return brokerage.Accounts[account.AccountId].Any(row => ReportedTogether(row, snapshot))
            ? [.. brokerage.Positions[account.AccountId].Where(static row => row.ComparisonAsOf is null).Select(static row => new HeldPosition(
                row.PositionId ?? row.Symbol, row.Symbol, row.Security?.DisplayName ?? row.Description ?? row.Symbol,
                row.Security?.AssetClass ?? BrokeragePortfolioSyncService.CatalogAssetClass(row.ProviderId, row.AssetClass),
                row.Currency, row.Quantity, Amount(row.MarketValueAmount), Amount(row.UnrealizedPnlValue), row.AccruedInterest))]
            : [];
    }

    private static bool ReportedTogether(BrokerageHouseholdAccountDto synced, AccountBalanceSnapshotDto snapshot)
        => synced.ComparisonAsOf is null
            && synced.ExternalAccountId == snapshot.ExternalReference
            && TreasuryCashBasis.NormalizeCurrency(synced.Currency) == TreasuryCashBasis.NormalizeCurrency(snapshot.Currency)
            && synced.Cash == snapshot.CashBalance
            && synced.Equity == snapshot.CashBalance + snapshot.SecuritiesMarketValue + (snapshot.AccruedInterest ?? 0m);

    // The brokerage service withholds an amount it cannot tell apart from an omitted one.
    private static decimal? Amount(WorkstationFinancialValueDto? value)
        => value?.ExactValue is { } text ? decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// One line per position, plus one for whatever the positions leave unexplained, so the lines always
    /// add up to the account's securities value.
    /// </summary>
    private static IEnumerable<FamilyAssetSummaryDto> BuildHeldAssets(AccountContext account, Func<decimal, string, decimal?> share)
    {
        var summary = account.Summary;
        var currency = TreasuryCashBasis.NormalizeCurrency(summary.Currency);
        var explained = 0m;
        var allValued = true;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var held in account.Holdings)
        {
            var heldCurrency = TreasuryCashBasis.NormalizeCurrency(held.Currency);
            if (held.MarketValue is { } value && heldCurrency == currency)
                explained += value;
            else
                allValued = false;

            var id = $"holding:{summary.AccountId}:{held.Id}";
            for (var copy = 2; !ids.Add(id); copy++)
                id = $"holding:{summary.AccountId}:{held.Id}#{copy}";
            yield return Line(id, held.Name, held.AssetClass ?? "PublicSecurity", held.Symbol, heldCurrency, held.Quantity,
                held.MarketValue, held.UnrealizedGainLoss,
                held.MarketValue is null && summary.EvidenceCompleteness == "Complete" ? "Partial" : summary.EvidenceCompleteness) with
            {
                // Listed only when the balance keeps it apart; otherwise it is already inside the securities value.
                AccruedInterest = account.Snapshot?.AccruedInterest is null ? null : held.AccruedInterest
            };
        }

        // Institutions round each position, so a cent per line is rounding rather than a difference.
        var difference = summary.MarketValue - explained;
        if (Math.Abs(difference) > (allValued ? 0.01m * account.Holdings.Count : 0m))
            yield return Line($"account-difference:{summary.AccountId}", $"{summary.DisplayName}: value not matched to positions",
                UnmatchedValueClass, null, currency, 1m, difference, null, "Partial");

        FamilyAssetSummaryDto Line(string id, string name, string assetClass, string? symbol, string lineCurrency, decimal quantity,
            decimal? marketValue, decimal? gain, string evidence)
            => new(id, summary.EntityId, summary.AccountId, name, assetClass, symbol, lineCurrency, quantity, marketValue,
                CostBasis: marketValue - gain,
                UnrealizedGainLoss: gain,
                PercentOfNetWorth: marketValue is { } amount ? share(amount, lineCurrency) : null,
                SourceSystem: summary.SourceSystem,
                SourceDocumentId: summary.SourceDocumentId,
                AsOfDate: summary.AsOfDate,
                ValuationDate: summary.ValuationDate,
                EvidenceCompleteness: evidence,
                ReconciliationStatus: summary.ReconciliationStatus,
                LastReviewedBy: null,
                LastReviewedAtUtc: null);
    }

    private sealed record HeldPosition(string Id, string Symbol, string Name, string? AssetClass, string? Currency,
        decimal Quantity, decimal? MarketValue, decimal? UnrealizedGainLoss, decimal? AccruedInterest);
}
