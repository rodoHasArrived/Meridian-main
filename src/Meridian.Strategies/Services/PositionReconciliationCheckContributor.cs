using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;
using static Meridian.Strategies.Services.ReconciliationCheckInputs;

namespace Meridian.Strategies.Services;

internal sealed class PositionReconciliationCheckContributor : IReconciliationCheckContributor
{
    public string ContributorId => "positions";
    public int Order => 200;

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs)
    {
        var checks = new List<PortfolioLedgerCheckDto>();
        var portfolio = inputs.Portfolio;
        var ledger = inputs.Ledger;

        var portfolioPositions = portfolio is not null && (portfolio.HasRetainedAccountingPositionPopulation || portfolio.AccountingPositions.Count > 0)
            ? portfolio.AccountingPositions.Where(static row => row.Quantity != 0m).Select(static row => new ReconciliationPositionInput(row.Symbol, row.IsShort)).ToArray()
            : portfolio?.Positions ?? [];
        var longSymbols = new HashSet<string>(
            portfolioPositions.Where(static position => !position.IsShort).Select(static position => position.Symbol),
            StringComparer.OrdinalIgnoreCase);
        var shortSymbols = new HashSet<string>(
            portfolioPositions.Where(static position => position.IsShort).Select(static position => position.Symbol),
            StringComparer.OrdinalIgnoreCase);

        var ledgerTrialBalance = ledger?.TrialBalance ?? [];
        var knownClosed = (ledger?.AccountingPositions ?? []).GroupBy(static row => (row.Symbol.ToUpperInvariant(), row.IsShort))
            .Where(static group => group.All(static row => row.Quantity == 0m && row.MonetaryBasis == 0m && row.CoverageFailure is null))
            .Select(static group => group.Key).ToHashSet();
        var ledgerLongSymbols = new HashSet<string>(
            ledger?.AccountingPositions is { Count: > 0 } longEvidence
                ? longEvidence.Where(row => !row.IsShort && !knownClosed.Contains((row.Symbol.ToUpperInvariant(), false)))
                    .Select(static row => row.Symbol)
                : ledgerTrialBalance
                .Where(line => string.Equals(line.AccountName, "Securities", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(line.Symbol)
                    && !knownClosed.Contains((line.Symbol.ToUpperInvariant(), false)))
                .Select(static line => line.Symbol!),
            StringComparer.OrdinalIgnoreCase);
        var ledgerShortSymbols = new HashSet<string>(
            ledger?.AccountingPositions is { Count: > 0 } shortEvidence
                ? shortEvidence.Where(row => row.IsShort && !knownClosed.Contains((row.Symbol.ToUpperInvariant(), true)))
                    .Select(static row => row.Symbol)
                : ledgerTrialBalance
                .Where(line => string.Equals(line.AccountName, "Short Securities Payable", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(line.Symbol)
                    && !knownClosed.Contains((line.Symbol.ToUpperInvariant(), true)))
                .Select(static line => line.Symbol!),
            StringComparer.OrdinalIgnoreCase);

        foreach (var symbol in longSymbols.Order(StringComparer.OrdinalIgnoreCase))
        {
            checks.Add(CreateCoverageCheck($"long-{symbol}", $"Long position coverage for {symbol}", true, ledgerLongSymbols.Contains(symbol), portfolio?.AsOf, ledger?.AsOf, "long", "ledger", ledgerShortSymbols.Contains(symbol) ? "short" : "long"));
        }

        foreach (var symbol in shortSymbols.Order(StringComparer.OrdinalIgnoreCase))
        {
            checks.Add(CreateCoverageCheck($"short-{symbol}", $"Short position coverage for {symbol}", true, ledgerShortSymbols.Contains(symbol), portfolio?.AsOf, ledger?.AsOf, "short", "ledger", ledgerLongSymbols.Contains(symbol) ? "long" : "short"));
        }

        foreach (var symbol in ledgerLongSymbols.Except(longSymbols, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            checks.Add(CreateCoverageCheck($"ledger-long-{symbol}", $"Ledger long coverage without portfolio position for {symbol}", false, true, portfolio?.AsOf, ledger?.AsOf, "long", "portfolio", "long"));
        }

        foreach (var symbol in ledgerShortSymbols.Except(shortSymbols, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            checks.Add(CreateCoverageCheck($"ledger-short-{symbol}", $"Ledger short coverage without portfolio position for {symbol}", false, true, portfolio?.AsOf, ledger?.AsOf, "short", "portfolio", "short"));
        }

        if (portfolio is not null && ledger is null)
        {
            checks.Add(CreateCoverageCheck("ledger-summary-missing", "Ledger summary coverage", true, false, portfolio.AsOf, null, "summary", "ledger", string.Empty));
        }

        if (portfolio is null && ledger is not null)
        {
            checks.Add(CreateCoverageCheck("portfolio-summary-missing", "Portfolio summary coverage", false, true, null, ledger.AsOf, "summary", "portfolio", "summary"));
        }

        return DescribeRetainedChecks(checks);
    }

    public IReadOnlyList<StrategyPositionAccountingCheck> BuildPositionChecks(
        ReconciliationNormalizedInputs inputs, ReconciliationRunRequest request)
    {
        var expected = inputs.Portfolio?.AccountingPositions ?? [];
        var actual = inputs.Ledger?.AccountingPositions ?? [];
        var results = new List<StrategyPositionAccountingCheck>();
        // Group each side's rows by scope key once, in input order. The first spelling of a key
        // seen (expected rows first) names the check, and keys are compared case-insensitively,
        // as the per-key scans of both populations this replaces did.
        var scopes = new Dictionary<string, PositionScopeRows>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in expected)
            ScopeRows(item).Expected.Add(item);
        foreach (var item in actual)
            ScopeRows(item).Actual.Add(item);

        foreach (var (key, rows) in scopes.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var expectedRows = rows.Expected;
            var actualRows = rows.Actual;
            var e = expectedRows.Count == 1 ? expectedRows[0] : null;
            var a = actualRows.Count == 1 ? actualRows[0] : null;
            if (expectedRows.Count == 0 && a is { Quantity: 0m, MonetaryBasis: 0m, CoverageFailure: null })
                continue;
            // Cardinality failures still need a label; neither unique counterpart may exist.
            var representative = expectedRows.FirstOrDefault() ?? actualRows[0];
            var problem = expectedRows.Count > 1 || actualRows.Count > 1
                ? "Position scope has multiple rows without aggregation authority."
                : e is null || a is null ? "An exact account and position counterpart is unavailable."
                : string.IsNullOrWhiteSpace(e.FinancialAccountId) || string.IsNullOrWhiteSpace(a.FinancialAccountId)
                    ? "Exact financial-account scope is unavailable."
                : e.SecurityId is null || e.SecurityId == Guid.Empty || a.SecurityId is null || a.SecurityId == Guid.Empty || e.SecurityId != a.SecurityId ? "Canonical security identities are missing or disagree."
                : e.Currency is null || a.Currency is null || !string.Equals(e.Currency, a.Currency, StringComparison.OrdinalIgnoreCase)
                    ? "Functional currencies are missing or disagree; no FX translation was requested."
                : inputs.Portfolio is not null && inputs.Ledger is not null
                    && Math.Abs((inputs.Portfolio.AsOf - inputs.Ledger.AsOf).TotalMinutes) > Math.Max(0, request.MaxAsOfDriftMinutes)
                    ? "Position populations have incompatible economic cutoffs." : null;
            var unitProblem = problem ?? (e?.QuantityUnit is null || a?.QuantityUnit is null || e.Multiplier is null || a.Multiplier is null
                ? "Native unit or multiplier evidence is unavailable."
                : e.QuantityUnit != a.QuantityUnit || e.Multiplier != a.Multiplier ? "Native units or multipliers disagree." : null);
            Add(ReconciliationBreakMeasureKindDto.Quantity, e?.Quantity, a?.Quantity, Math.Abs(request.QuantityTolerance),
                e?.QuantityUnit is { } unit ? $"{unit} (multiplier {e.Multiplier})" : a?.QuantityUnit ?? "unknown",
                unitProblem ?? (e?.Quantity is null ? e?.CoverageFailure : null)
                    ?? (a?.Quantity is null ? a?.CoverageFailure : null), unitProblem is not null);
            Add(ReconciliationBreakMeasureKindDto.CostBasis, e?.MonetaryBasis, a?.MonetaryBasis,
                Math.Abs(request.BasisAmountTolerance), e?.Currency ?? a?.Currency ?? "unknown",
                unitProblem ?? (e?.MonetaryBasis is null ? e?.CoverageFailure : null)
                    ?? (a?.MonetaryBasis is null ? a?.CoverageFailure : null), unitProblem is not null);

            void Add(ReconciliationBreakMeasureKindDto kind, decimal? expectedValue, decimal? actualValue,
                decimal tolerance, string unit, string? unavailable, bool incomparable)
            {
                unavailable ??= expectedValue is null || actualValue is null ? "The exact retained measurement is unavailable." : null;
                // The shared measure has one unit. Different scopes, currencies or cutoffs cannot
                // honestly be rendered as two amounts in that unit, even with a warning attached.
                if (incomparable)
                    expectedValue = actualValue = null;
                var variance = expectedValue.HasValue && actualValue.HasValue ? actualValue.Value - expectedValue.Value : (decimal?)null;
                results.Add(new($"position-{kind}:{Uri.EscapeDataString(key)}", $"{representative.Symbol} {kind} [{representative.FinancialAccountId ?? "unscoped"}]",
                    representative.FinancialAccountId, new(kind, expectedValue, actualValue, variance, tolerance, unit, unavailable),
                    unavailable is null && Math.Abs(variance!.Value) <= tolerance));
            }
        }
        return results;

        PositionScopeRows ScopeRows(StrategyPositionAccountingEvidence item)
        {
            var key = Key(item);
            if (!scopes.TryGetValue(key, out var rows))
                scopes.Add(key, rows = new PositionScopeRows());
            return rows;
        }
    }

    private sealed class PositionScopeRows
    {
        public List<StrategyPositionAccountingEvidence> Expected { get; } = [];
        public List<StrategyPositionAccountingEvidence> Actual { get; } = [];
    }

    private static string Key(StrategyPositionAccountingEvidence position) =>
        $"{position.FinancialAccountId?.Trim().ToUpperInvariant() ?? "<unscoped>"}|{position.Symbol.Trim().ToUpperInvariant()}|{(position.IsShort ? "short" : "long")}";
}

public sealed record StrategyPositionAccountingCheck(string CheckId, string Label, string? SourceScope,
    ReconciliationBreakMeasureDto Measure, bool IsMatch);
