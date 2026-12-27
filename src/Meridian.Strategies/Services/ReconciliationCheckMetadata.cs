using System.Globalization;
using System.Text;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Strategies.Services;

/// <summary>Which source population establishes identity and contributes to the bank count.</summary>
public enum ReconciliationCheckScope
{
    PortfolioLedger,
    Bank,
    ExternalStatement
}

/// <summary>
/// Stable policy for one projected check. No amount, observation time, threshold or
/// execution identifier is part of the source scope.
/// </summary>
public sealed record ReconciliationCheckMetadata(
    ReconciliationCheckScope Scope,
    bool CashClassification = false,
    bool RequiresBalancePopulation = false)
{
    public bool CountsAsBankBreak => Scope == ReconciliationCheckScope.Bank;

    /// <summary>Compatibility for the original v1 check vocabulary and its variable symbol suffixes.</summary>
    public static ReconciliationCheckMetadata ForRetainedId(string checkId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkId);
        return RetainedPolicy(checkId) with { RetainsUnscopedIdentity = true };
    }

    private bool RetainsUnscopedIdentity { get; init; }

    private static ReconciliationCheckMetadata RetainedPolicy(string checkId)
    {
        return checkId.ToLowerInvariant() switch
        {
            "cash-balance" => new(ReconciliationCheckScope.PortfolioLedger, true, true),
            "net-equity" => new(ReconciliationCheckScope.PortfolioLedger, false, true),
            "bank-net-vs-ledger-cash" => new(ReconciliationCheckScope.Bank, true, true),
            "bank-ledger-coverage-missing" or "bank-coverage-missing" => new(ReconciliationCheckScope.Bank),
            // This retained check historically uses the cash mismatch category but
            // belongs to the statement sources and never increments the bank count.
            "external-statement-vs-internal-cash" => new(ReconciliationCheckScope.ExternalStatement, true),
            _ => LegacyFamily(checkId)
        };
    }

    private static ReconciliationCheckMetadata LegacyFamily(string checkId)
    {
        // Older retained records may predate explicit scope. Never derive a new
        // contributor's scope from this convention.
        var scope = checkId.StartsWith("bank-", StringComparison.OrdinalIgnoreCase)
            ? ReconciliationCheckScope.Bank
            : checkId.StartsWith("external-statement-", StringComparison.OrdinalIgnoreCase)
                ? ReconciliationCheckScope.ExternalStatement : ReconciliationCheckScope.PortfolioLedger;
        return new(scope, checkId.Contains("cash", StringComparison.OrdinalIgnoreCase));
    }

    internal (Guid? BankEntityId, string? SourceScope) ResolveScope(
        ReconciliationRunRequest request, ReconciliationNormalizedInputs inputs)
    {
        if (Scope == ReconciliationCheckScope.Bank)
            return (request.BankEntityId, "bank");

        if (Scope == ReconciliationCheckScope.ExternalStatement)
        {
            var sources = inputs.ExternalStatementRows
                .Select(static row => row.Source)
                .Where(static source => !string.IsNullOrWhiteSpace(source))
                .Select(static source => source.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            return (null, BuildExternalStatementSourceScope(sources));
        }

        return (null, RetainsUnscopedIdentity ? null : "portfolio-ledger");
    }

    internal ReconciliationBreakCategory MapCategory(
        string category,
        string missingSource = "",
        string expectedSource = "",
        string actualSource = "") => category switch
        {
            "amount_mismatch" when CashClassification
                => ReconciliationBreakCategory.CashMismatch,
            "amount_mismatch" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.ExternalStatementMismatch,
            "amount_mismatch" => ReconciliationBreakCategory.AmountMismatch,
            "missing_ledger_coverage" when CashClassification
                => ReconciliationBreakCategory.MissingCashCoverage,
            "missing_ledger_coverage" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.MissingExternalStatementCoverage,
            "missing_ledger_coverage" => ReconciliationBreakCategory.MissingLedgerCoverage,
            "missing_portfolio_coverage" when string.Equals(missingSource, "bank", StringComparison.OrdinalIgnoreCase)
                => ReconciliationBreakCategory.MissingBankCoverage,
            "missing_portfolio_coverage" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.MissingExternalStatementCoverage,
            "missing_portfolio_coverage" when CashClassification
                => ReconciliationBreakCategory.MissingCashCoverage,
            "missing_portfolio_coverage" => ReconciliationBreakCategory.MissingPortfolioCoverage,
            "classification_gap" => ReconciliationBreakCategory.ClassificationGap,
            "timing_mismatch" => ReconciliationBreakCategory.TimingMismatch,
            "partial_match" => ReconciliationBreakCategory.PartialMatch,
            _ => ReconciliationBreakCategory.ClassificationGap
        };

    private static bool IsExternalStatementSource(string source) =>
        string.Equals(source, "bank", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "external_statement", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "statement", StringComparison.OrdinalIgnoreCase);

    private static string BuildExternalStatementSourceScope(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0)
        {
            return "external-statement";
        }

        var builder = new StringBuilder("external-statement:");
        foreach (var source in sources)
        {
            // Length-prefix each provider name before adding a visual separator. Distinct source
            // sets such as ["a,b", "c"] and ["a", "b,c"] must never collapse to one identity.
            builder
                .Append('|')
                .Append(source.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(source);
        }

        return builder.ToString();
    }
}

/// <summary>One kernel input paired with the classification and scoped identity to apply to its result.</summary>
public sealed record ReconciliationCheck(PortfolioLedgerCheckDto Input, ReconciliationCheckMetadata Metadata);
