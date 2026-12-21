using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Rules shared by every accounting migration rollout path: the canonical production dimensions a
/// certified dimensional backfill must retain, and the stable code for each migration run kind.
/// </summary>
/// <remarks>
/// The artifact store refuses to retain a certified dimensional backfill that fails the coverage
/// rule, and production readiness reports the same rule for artifacts already retained. Both must
/// name the same dimensions, so the rule lives here once. The kind codes appear in retained issue
/// codes, run identifiers and evidence references; they are persisted values, not display text.
/// </remarks>
internal static class AccountingMigrationRolloutRules
{
    /// <summary>
    /// Names each canonical production dimension the set leaves empty, in the fixed order
    /// used by retained messages. An empty result means full coverage.
    /// </summary>
    public static IEnumerable<string> MissingCanonicalProductionDimensions(LedgerDimensionSetDto dimensions)
    {
        if (string.IsNullOrWhiteSpace(dimensions.FundId))
        {
            yield return "fund";
        }

        if (string.IsNullOrWhiteSpace(dimensions.BookId))
        {
            yield return "ledger book";
        }

        if (string.IsNullOrWhiteSpace(dimensions.EntityId))
        {
            yield return "entity";
        }

        if (string.IsNullOrWhiteSpace(dimensions.SleeveId))
        {
            yield return "sleeve";
        }

        if (string.IsNullOrWhiteSpace(dimensions.StrategyId))
        {
            yield return "strategy";
        }

        if (string.IsNullOrWhiteSpace(dimensions.InvestorId))
        {
            yield return "investor";
        }

        if (string.IsNullOrWhiteSpace(dimensions.CapitalAccountId))
        {
            yield return "capital account";
        }

        if (!dimensions.InstrumentId.HasValue)
        {
            yield return "instrument";
        }

        if (string.IsNullOrWhiteSpace(dimensions.TaxLotId))
        {
            yield return "tax lot";
        }

        if (string.IsNullOrWhiteSpace(dimensions.CostCenterId))
        {
            yield return "cost center";
        }

        if (string.IsNullOrWhiteSpace(dimensions.CounterpartyId))
        {
            yield return "counterparty";
        }

        if (string.IsNullOrWhiteSpace(dimensions.OrganizationId))
        {
            yield return "organization";
        }

        if (string.IsNullOrWhiteSpace(dimensions.PortfolioId))
        {
            yield return "portfolio";
        }

        if (string.IsNullOrWhiteSpace(dimensions.AccountId))
        {
            yield return "account";
        }

        if (string.IsNullOrWhiteSpace(dimensions.CustomerId))
        {
            yield return "customer";
        }

        if (string.IsNullOrWhiteSpace(dimensions.VendorId))
        {
            yield return "vendor";
        }

        if (string.IsNullOrWhiteSpace(dimensions.ProjectId))
        {
            yield return "project";
        }

        if (dimensions.ExternalGlDimensions.Count == 0 ||
            dimensions.ExternalGlDimensions.Any(static pair =>
                string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
        {
            yield return "external GL";
        }
    }

    /// <summary>
    /// The stable code for a migration run kind, as retained in issue codes, run identifiers and
    /// evidence references.
    /// </summary>
    public static string KindCode(AccountingMigrationRunKindDto kind)
        => kind switch
        {
            AccountingMigrationRunKindDto.LedgerBookScope => "ledger-book-scope",
            AccountingMigrationRunKindDto.HistoricalJournalBackfill => "historical-journal-backfill",
            AccountingMigrationRunKindDto.DimensionalBackfill => "dimensional-backfill",
            AccountingMigrationRunKindDto.AccountingConfigurationPromotion => "configuration-promotion",
            AccountingMigrationRunKindDto.CloseReportingEvidence => "close-reporting-evidence",
            _ => kind.ToString().ToLowerInvariant()
        };
}
