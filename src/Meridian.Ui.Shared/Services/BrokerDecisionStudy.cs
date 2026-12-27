using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Strategies.DecisionAnalysis;

namespace Meridian.Ui.Shared.Services;

// Deliberately no provider identifiers, account balances, positions, evidence times or order
// instructions in this input. The account binding and the observation supply those values.
internal sealed record ShortThesis(string Symbol, decimal Target, int Days, int Basis,
    decimal DividendPerShare, decimal IncrementalExitCost, decimal? AssumedAnnualRate = null);
internal sealed record RunWithdrawal(string RunId, decimal PriceChange, decimal MarginFraction,
    decimal AnnualShortRate, int Days, decimal ExitCost);
internal sealed record LoanChange(string Id, decimal CashFloor, decimal OfferedUpfrontFee, AmendmentStep[] Steps);
internal sealed record Outage(string Id, decimal Probability, decimal Due, decimal AccessibleFraction,
    decimal BackupFunds, decimal OtherLoss, decimal OtherLossWithBackup);
internal sealed record BackupTerms(decimal AnnualBackupPrice, decimal CostPerUnfundedUnit, Outage[] States, decimal? AssumedSettledCash = null);
internal sealed record StudyAssumptions(ShortThesis? Short = null, RunWithdrawal? Withdrawal = null,
    DataQuestion[]? Questions = null, LoanChange? Amendment = null, BackupTerms? Dependency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EconomicInputs? Economics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ReceiptId = null);

internal sealed record StudyHolding(string Symbol, string AssetClass, decimal Quantity, decimal Mark,
    decimal MarketValue, decimal? BorrowRate);
internal sealed record StudyPortfolio(StudyScope Scope, string Provider, bool Reconciled,
    decimal Cash, decimal Equity, decimal GrossExposure, decimal NetExposure, StudyHolding[] Holdings,
    string? RateSource, decimal? AnnualRate, string? LiquiditySource, decimal? UsableCash, StudyResult? Result,
    EconomicReport? Economics = null);

internal static class BrokerDecisionStudy
{
    private static readonly JsonSerializerOptions InputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static StudyAssumptions Parse(JsonElement input)
    {
        var study = input.Deserialize<StudyAssumptions>(InputOptions) ?? throw new JsonException("Supply an assumptions object.");
        if ((study.Economics != null || study.ReceiptId != null) && input.EnumerateObject().Count() != 1)
            throw new JsonException("A connected comparison cannot be combined with other studies.");
        return study;
    }

    internal static StudyPortfolio Build(Guid account, string provider, string externalAccount,
        BrokeragePortfolioSnapshotDto snapshot, DateTimeOffset now, TimeSpan maximumAge,
        StudyAssumptions input, IReadOnlyList<OrderState>? retainedOrders)
    {
        var reconciled = retainedOrders is not null;
        var balance = snapshot.Balance;
        if (account == Guid.Empty || !snapshot.IsComplete || snapshot.CompletenessIssues is { Count: > 0 }
            || snapshot.Account is not { } identity || balance is null || snapshot.Positions is null
            || !string.Equals(identity.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
            || identity.AccountId != externalAccount || identity.Currency != balance.Currency
            || balance.Currency is not { Length: 3 } || !balance.Currency.All(char.IsAsciiLetterUpper))
            throw new InvalidDataException("Incomplete or mismatched brokerage account evidence.");

        var stamps = new[] { snapshot.RetrievedAt, identity.RetrievedAt, snapshot.AccountSnapshot?.AsOf ?? snapshot.RetrievedAt };
        if (stamps.Max() > now || now - stamps.Min() >= maximumAge)
            throw new InvalidDataException("Refresh the brokerage connection. Its observation is stale or future dated.");
        if (snapshot.AccountSnapshot is { } detail && (detail.AccountId != externalAccount
            || !string.Equals(detail.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
            || detail.Currency != balance.Currency || detail.Cash != balance.Cash || detail.Equity != balance.Equity))
            throw new InvalidDataException("Account balances do not agree.");

        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var holdings = new List<StudyHolding>();
        foreach (var p in snapshot.Positions)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Symbol) || !symbols.Add(p.Symbol)
                || p.Quantity == 0 || p.MarketPrice <= 0 || p.Currency != balance.Currency
                || (p.AssetClass != AlpacaAssetClassCodes.UsEquity && !(reconciled && p.AssetClass == AlpacaAssetClassCodes.UsOption))
                || (p.AssetClass == AlpacaAssetClassCodes.UsEquity && Math.Abs(p.MarketValue - p.Quantity * p.MarketPrice) > 0.01m))
                throw new InvalidDataException("A holding is duplicated, unpriced, unsupported or inconsistent.");

            decimal? rate = null;
            if (p.Quantity < 0 && p.AssetClass == AlpacaAssetClassCodes.UsEquity)
            {
                var quotes = snapshot.BorrowPositions?.Where(b => b is not null &&
                    string.Equals(b.Symbol, p.Symbol, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
                if (quotes.Length > 1 || quotes is [var row] && (row.Currency != balance.Currency ||
                    row.AccountId != externalAccount || Math.Abs(row.Quantity) != -p.Quantity ||
                    row.BorrowRate < 0 || row.SourceAuthority != "ProviderReported"))
                    throw new InvalidDataException("Borrow evidence does not match the short position.");
                rate = quotes.SingleOrDefault()?.BorrowRate;
            }
            holdings.Add(new(p.Symbol, p.AssetClass, p.Quantity, p.MarketPrice, p.MarketValue, rate));
        }

        var net = holdings.Sum(p => p.MarketValue);
        if (Math.Abs(balance.Cash + net - balance.Equity) > 0.01m)
            throw new InvalidDataException("Cash plus holdings does not reconcile to broker equity.");

        var version = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                account,
                provider,
                externalAccount,
                stamps,
                balance,
                holdings,
                input,
                retainedOrders,
                snapshot.AccountSnapshot
            }));
        var scope = new StudyScope(account.ToString("D"), balance.Currency, version,
            now, stamps.Max(), stamps.Min() + maximumAge);
        if (input.Economics is { } economics)
        {
            var comparison = ConnectedEconomics.Evaluate(scope, snapshot, holdings, economics, out var available, out var origin);
            return new(scope, provider, reconciled, balance.Cash, balance.Equity, holdings.Sum(p => Math.Abs(p.MarketValue)),
                net, holdings.ToArray(), null, null, origin, available, null, comparison);
        }
        ShortCase? carry = null;
        string? source = null;
        if (input.Short is { } thesis)
        {
            var shortPosition = holdings.SingleOrDefault(p => p.AssetClass == AlpacaAssetClassCodes.UsEquity && p.Quantity < 0
                && string.Equals(p.Symbol, thesis.Symbol, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Select an open short equity position.");
            var rate = shortPosition.BorrowRate ?? thesis.AssumedAnnualRate
                ?? throw new ArgumentException("No provider borrow rate. Enter an explicit annual rate assumption.");
            source = shortPosition.BorrowRate.HasValue ? "Provider" : "Operator assumption";
            carry = new(shortPosition.Symbol, -shortPosition.Quantity, shortPosition.Mark, thesis.Target,
                thesis.Days, thesis.Basis, rate, thesis.DividendPerShare, thesis.IncrementalExitCost);
        }

        var withdrawal = input.Withdrawal is { } terms
            ? Reconstruct(terms, holdings, balance.Cash, retainedOrders, externalAccount, account, now)
            : null;
        var amendment = input.Amendment is { } loan
            ? new AmendmentCase(loan.Id, balance.Cash, loan.CashFloor, loan.OfferedUpfrontFee, loan.Steps)
            : null;
        DependencyCase? dependency = null;
        string? liquiditySource = null;
        decimal? usableCash = null;
        if (input.Dependency is { } backup)
        {
            var blocked = snapshot.AccountSnapshot is { TransfersBlocked: true } or { AccountBlocked: true };
            var settled = snapshot.AccountSnapshot?.SettledCash ?? backup.AssumedSettledCash;
            if (!blocked && settled is null)
                throw new InvalidDataException("No settled cash observation. Supply assumedSettledCash explicitly.");
            liquiditySource = blocked ? "Transfers blocked" :
                snapshot.AccountSnapshot?.SettledCash is not null ? "Provider settled cash" : "Operator assumption";
            var liquid = blocked ? 0m : Math.Max(0m, Math.Min(settled!.Value, balance.Cash));
            usableCash = liquid;
            dependency = new(backup.AnnualBackupPrice, backup.CostPerUnfundedUnit, backup.States.Select(s =>
            {
                if (s is null || s.AccessibleFraction is < 0 or > 1 || s.BackupFunds < 0)
                    throw new ArgumentException("Check accessible cash fractions and backup funding.");
                var available = liquid * s.AccessibleFraction;
                return new Disruption(s.Id, s.Probability, s.Due, available, available + s.BackupFunds,
                    s.OtherLoss, s.OtherLossWithBackup);
            }).ToArray());
        }

        var result = input == new StudyAssumptions() ? null : DecisionStudyCalculator.Evaluate(
            new(scope, input.Questions, withdrawal, carry, amendment, dependency));
        return new(scope, provider, reconciled, balance.Cash, balance.Equity, holdings.Sum(p => Math.Abs(p.MarketValue)),
            net, holdings.ToArray(), source, carry?.AnnualBorrowRate, liquiditySource, usableCash, result);
    }

    // Only a completely attributed equity book supports this one-period scenario. Never
    // treat the unassigned residual of a symbol as a holding of the selected run.
    private static WithdrawalCase Reconstruct(RunWithdrawal terms, List<StudyHolding> holdings, decimal cash,
        IReadOnlyList<OrderState>? orders, string external, Guid account, DateTimeOffset now)
    {
        if (orders is null || holdings.Any(p => p.AssetClass != AlpacaAssetClassCodes.UsEquity))
            throw new InvalidDataException("Run withdrawal needs a reconciled equity book.");
        if (string.IsNullOrWhiteSpace(terms.RunId) || terms.PriceChange < -1 || terms.MarginFraction < 0
            || terms.Days is < 1 or > 3660 || terms.AnnualShortRate < 0 || terms.ExitCost < 0)
            throw new ArgumentException("Invalid withdrawal horizon, price shock, margin or costs.");

        var fills = orders.Where(o => o.FundAccountId == account && o.FilledQuantity != 0).ToArray();
        if (fills.Any(o => o.BrokerAccountId != external || string.IsNullOrWhiteSpace(o.RunId)
            || o.FilledQuantity < 0 || o.FilledQuantity > o.Quantity || o.ContractMultiplier != 1
            || o.Legs is { Count: > 0 } || o.OptionContract is not null || o.UsesFaceValuePercentageOfPar
            || o.RoutedNotional.HasValue || o.Side is not (OrderSide.Buy or OrderSide.Sell))
            || fills.Select(o => o.OrderId).Distinct().Count() != fills.Length)
            throw new InvalidDataException("Retained fills lack unique account and run attribution.");

        var bySymbol = fills.GroupBy(o => o.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        static decimal Signed(OrderState o) => o.Side == OrderSide.Buy ? o.FilledQuantity : -o.FilledQuantity;
        if (holdings.Any(p => !bySymbol.ContainsKey(p.Symbol))
            || bySymbol.Any(pair => pair.Value.Sum(Signed) != (holdings.SingleOrDefault(
                p => p.Symbol.Equals(pair.Key, StringComparison.OrdinalIgnoreCase))?.Quantity ?? 0)))
            throw new InvalidDataException("Retained fills do not explain the broker portfolio.");

        var removed = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, rows) in bySymbol)
        {
            var quantity = rows.Where(o => o.RunId == terms.RunId).Sum(Signed);
            if (quantity == 0)
                continue;
            if (rows.Sum(Signed) == 0)
                throw new InvalidDataException("An offset position lacks a current market mark.");
            removed.Add(symbol, quantity);
        }
        if (removed.Count == 0)
            throw new InvalidDataException("No retained positions for that run.");

        PortfolioStep Project(bool unwind)
        {
            decimal net = 0, gross = 0, shorts = 0, proceeds = 0;
            foreach (var p in holdings)
            {
                var sale = unwind ? removed.GetValueOrDefault(p.Symbol) * p.Mark : 0;
                var value = p.Quantity * p.Mark - sale;
                proceeds += sale;
                net += value;
                gross += Math.Abs(value);
                shorts += Math.Max(0m, -value);
            }
            var factor = 1m + terms.PriceChange;
            return new(DateOnly.FromDateTime(now.UtcDateTime).AddDays(terms.Days), net * terms.PriceChange,
                shorts * terms.AnnualShortRate * terms.Days / 365m, unwind ? terms.ExitCost : 0m,
                proceeds, gross * factor * terms.MarginFraction, net * factor);
        }
        return new(terms.RunId, cash, [Project(false)], [Project(true)]);
    }
}
