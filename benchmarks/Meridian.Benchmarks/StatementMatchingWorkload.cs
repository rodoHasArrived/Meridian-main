using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Benchmarks;

/// <summary>
/// Deterministic synthetic statement-reconciliation population for <see cref="StatementMatchingEngine"/>.
/// One side mirrors the other with the mix a custodian statement usually produces: mostly exact
/// rows, some inside tolerance, nearby-date candidates, settlement splits in both directions,
/// external-id pairs, ambiguous duplicates, rows outside the statement window and one-sided breaks.
/// Identity text varies in case and surrounding whitespace, and some transactions carry a blank
/// security or currency, so the engine's case-insensitive, trimmed identity rules are exercised.
/// </summary>
public static class StatementMatchingWorkload
{
    public static readonly DateOnly PeriodStart = new(2026, 10, 1);
    public static readonly DateOnly PeriodEnd = new(2026, 10, 31);

    public static StatementMatchingRequest Create(int rowsPerSide, int seed = 20261207, bool configuredRules = false)
    {
        var random = new Random(seed);
        var accounts = Enumerable.Range(0, Math.Max(4, rowsPerSide / 500))
            .Select(index => $"ACCT-{index:D4}")
            .ToArray();

        var statementPositions = new List<NormalizedStatementPosition>(rowsPerSide);
        var internalPositions = new List<InternalPortfolioPosition>(rowsPerSide);
        for (var i = 0; i < rowsPerSide; i++)
        {
            var account = accounts[random.Next(accounts.Length)];
            var security = $"SEC{i:D6}";
            var quantity = random.Next(1, 10_000);
            var price = Math.Round((decimal)(random.NextDouble() * 500 + 1), 2);
            decimal? marketValue = random.Next(10) == 0 ? null : quantity * price;
            var asOf = PeriodEnd;
            statementPositions.Add(new NormalizedStatementPosition(
                $"sp-{i:D6}", account, security, asOf, quantity, marketValue, $"stmt:position:{i:D6}"));

            var roll = random.Next(100);
            if (roll < 3)
            {
                continue; // statement-only break
            }

            var internalAccount = Vary(random, account);
            var internalSecurity = Vary(random, security);
            var internalQuantity = (decimal)quantity;
            var internalAsOf = asOf;
            var internalMarketValue = marketValue;
            if (roll < 9)
            {
                internalQuantity += 0.5m; // inside quantity tolerance
                internalMarketValue = marketValue is null ? null : marketValue + 0.5m * price;
            }
            else if (roll < 13)
            {
                internalAsOf = asOf.AddDays(-1); // candidate: date variance
            }
            else if (roll < 17)
            {
                internalQuantity += 250m; // candidate: amount variance
                internalMarketValue = marketValue is null ? null : marketValue + 250m * price;
            }
            else if (roll < 20)
            {
                internalSecurity = $"OTHER{i:D6}"; // internal-only break and statement-only break
            }

            internalPositions.Add(new InternalPortfolioPosition(
                $"ip-{i:D6}", internalAccount, internalSecurity, internalAsOf, internalQuantity, internalMarketValue, $"ledger:position:{i:D6}"));
        }

        var currencies = new[] { "USD", "EUR", "GBP", "JPY", "CHF" };
        var statementCash = new List<NormalizedStatementCashBalance>();
        var internalCash = new List<InternalCashBalance>();
        var cashIndex = 0;
        foreach (var account in accounts)
        {
            foreach (var currency in currencies)
            {
                var balance = Math.Round((decimal)(random.NextDouble() * 1_000_000), 2);
                statementCash.Add(new NormalizedStatementCashBalance(
                    $"sc-{cashIndex:D6}", account, currency, balance, $"stmt:cash:{cashIndex:D6}", PeriodEnd,
                    IsForStatementPeriodEnd: random.Next(20) != 0));
                var roll = random.Next(100);
                if (roll >= 5)
                {
                    var internalBalance = roll switch
                    {
                        < 15 => balance + 0.01m,
                        < 25 => balance + 1_250m,
                        _ => balance
                    };
                    internalCash.Add(new InternalCashBalance(
                        $"ic-{cashIndex:D6}", Vary(random, account), Vary(random, currency), internalBalance,
                        $"ledger:cash:{cashIndex:D6}", roll < 30 && roll >= 25 ? PeriodEnd.AddDays(-1) : PeriodEnd));
                }

                cashIndex++;
            }
        }

        var types = new[] { "BUY", "SELL", "DIVIDEND", "INTEREST", "FEE" };
        var statementTransactions = new List<NormalizedStatementTransaction>(rowsPerSide);
        var internalTransactions = new List<InternalLedgerTransaction>(rowsPerSide);
        var internalIndex = 0;
        for (var i = 0; i < rowsPerSide; i++)
        {
            var account = accounts[random.Next(accounts.Length)];
            var type = types[random.Next(types.Length)];
            var cashOnly = type is "INTEREST" or "FEE";
            string? security = cashOnly ? (random.Next(2) == 0 ? null : " ") : $"SEC{random.Next(rowsPerSide):D6}";
            string? currency = random.Next(25) == 0 ? null : currencies[random.Next(currencies.Length)];
            var tradeDate = PeriodStart.AddDays(random.Next(-2, 33));
            var settlementDate = tradeDate.AddDays(cashOnly ? 0 : 2);
            var quantity = cashOnly ? 0m : random.Next(1, 5_000);
            var price = cashOnly ? (decimal?)null : Math.Round((decimal)(random.NextDouble() * 500 + 1), 2);
            var netAmount = cashOnly
                ? Math.Round((decimal)(random.NextDouble() * 10_000 + 1), 2)
                : Math.Round(quantity * price!.Value, 2);
            var roll = random.Next(100);
            string? externalId = roll is >= 70 and < 78 ? $"EXT-{i:D6}" : null;

            statementTransactions.Add(new NormalizedStatementTransaction(
                $"st-{i:D6}", externalId, account, security, currency, tradeDate, settlementDate, type,
                quantity, netAmount, $"stmt:txn:{i:D6}")
            { Price = price });

            InternalLedgerTransaction Internal(decimal q, decimal amount, DateOnly trade, DateOnly settle, string? ext = null) =>
                new($"lt-{internalIndex:D6}", ext, Vary(random, account), VaryOptional(random, security), VaryOptional(random, currency),
                    trade, settle, Vary(random, type), q, amount, $"ledger:txn:{internalIndex++:D6}")
                { Price = price };

            switch (roll)
            {
                case < 70:
                    internalTransactions.Add(Internal(quantity, netAmount, tradeDate, settlementDate));
                    break;
                case < 78:
                    internalTransactions.Add(Internal(quantity, roll < 76 ? netAmount : netAmount + 3m, tradeDate, settlementDate, externalId));
                    break;
                case < 84:
                    internalTransactions.Add(Internal(quantity, netAmount + 0.01m, tradeDate, settlementDate));
                    break;
                case < 89 when quantity > 1m && netAmount > 1m:
                    {
                        // One statement movement settled internally as two ledger legs.
                        var firstQuantity = Math.Floor(quantity / 2m);
                        var firstAmount = Math.Round(netAmount * 0.4m, 2);
                        internalTransactions.Add(Internal(firstQuantity, firstAmount, tradeDate, settlementDate));
                        internalTransactions.Add(Internal(quantity - firstQuantity, netAmount - firstAmount, tradeDate, settlementDate));
                        break;
                    }
                case < 92:
                    internalTransactions.Add(Internal(quantity, netAmount + 900m, tradeDate.AddDays(1), settlementDate.AddDays(1)));
                    break;
                case < 94:
                    // Two identical ledger rows: an ambiguity an operator must resolve.
                    internalTransactions.Add(Internal(quantity, netAmount, tradeDate, settlementDate));
                    internalTransactions.Add(Internal(quantity, netAmount, tradeDate, settlementDate));
                    break;
                case < 97:
                    break; // statement-only break
                default:
                    internalTransactions.Add(Internal(quantity + 7m, netAmount * 3m + 11m, tradeDate.AddDays(9), settlementDate.AddDays(9)));
                    break;
            }
        }

        // Internal-anchored splits: one ledger posting the custodian reports as two rows.
        var splitCount = rowsPerSide / 50;
        for (var i = 0; i < splitCount; i++)
        {
            var account = accounts[random.Next(accounts.Length)];
            var tradeDate = PeriodStart.AddDays(random.Next(0, 31));
            var settlementDate = tradeDate.AddDays(2);
            var security = $"SEC{random.Next(rowsPerSide):D6}";
            var price = Math.Round((decimal)(random.NextDouble() * 500 + 1), 2);
            var quantity = (decimal)random.Next(2, 5_000);
            var netAmount = Math.Round(quantity * price, 2);
            var firstQuantity = Math.Floor(quantity / 2m);
            var firstAmount = Math.Round(netAmount * 0.3m, 2);
            var baseId = rowsPerSide + (i * 2);
            statementTransactions.Add(new NormalizedStatementTransaction(
                $"st-{baseId:D6}", null, account, security, "USD", tradeDate, settlementDate, "SELL",
                firstQuantity, firstAmount, $"stmt:txn:{baseId:D6}")
            { Price = price });
            statementTransactions.Add(new NormalizedStatementTransaction(
                $"st-{baseId + 1:D6}", null, account, security, "USD", tradeDate, settlementDate, "SELL",
                quantity - firstQuantity, netAmount - firstAmount, $"stmt:txn:{baseId + 1:D6}")
            { Price = price });
            internalTransactions.Add(new InternalLedgerTransaction(
                $"lt-{internalIndex:D6}", null, account, security, "USD", tradeDate, settlementDate, "SELL",
                quantity, netAmount, $"ledger:txn:{internalIndex++:D6}")
            { Price = price });
        }

        // Internal rows arrive in provider enumeration order, not statement order.
        Shuffle(random, internalPositions);
        Shuffle(random, internalCash);
        Shuffle(random, internalTransactions);

        var tolerance = configuredRules
            ? StatementMatchingToleranceProfile.FromProfile(new StatementToleranceProfile(
                "benchmark-rules",
                1,
                [new CashToleranceRule("cash-cents", 0.05m, null, TimeSpan.Zero), new CashToleranceRule("cash-wide", 5m, 1m, TimeSpan.FromDays(1))],
                [new PositionToleranceRule("position-half-share", 1m, 1_000m, 0.01m)],
                [new TransactionToleranceRule("txn-cents", 0.05m, TimeSpan.Zero, 0.01m), new TransactionToleranceRule("txn-settle", 5m, TimeSpan.FromDays(2), 0.01m)]))
            : new StatementMatchingToleranceProfile(1m, 1_000m, 0.05m, 1m, 0.05m);

        return new StatementMatchingRequest(
            statementPositions,
            statementCash,
            statementTransactions,
            internalPositions,
            internalCash,
            internalTransactions,
            tolerance)
        {
            StatementPeriodStart = PeriodStart,
            StatementPeriodEnd = PeriodEnd
        };
    }

    /// <summary>
    /// Order-sensitive digest of every public field of every result, used to prove that an
    /// optimized engine returns exactly the same matches, breaks, variances and sequence.
    /// </summary>
    public static string Digest(StatementMatchingResult result)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var builder = new StringBuilder();
        foreach (var item in result.Results)
        {
            builder.Clear();
            builder.Append(item.Kind).Append('|').Append(item.MatchTier).Append('|')
                .Append(item.Confidence.ToString(CultureInfo.InvariantCulture)).Append('|')
                .AppendJoin(',', item.RuleIds).Append('|')
                .Append(item.BrokerEvidenceReference).Append('|').Append(item.InternalEvidenceReference).Append('|')
                .Append(item.Variance.Quantity?.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(item.Variance.MarketValue?.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(item.Variance.Amount?.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(item.Tolerance.Quantity?.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(item.Tolerance.Amount?.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(item.Explanation).Append('|').Append(item.BreakCode).Append('|')
                .AppendJoin(',', item.AllBrokerEvidenceReferences).Append('|')
                .AppendJoin(',', item.AllInternalEvidenceReferences).Append('\n');
            hash.AppendData(Encoding.UTF8.GetBytes(builder.ToString()));
        }

        return Convert.ToHexString(hash.GetHashAndReset())[..16];
    }

    private static string Vary(Random random, string value) => random.Next(10) switch
    {
        0 => value.ToLowerInvariant(),
        1 => $" {value} ",
        _ => value
    };

    private static string? VaryOptional(Random random, string? value) => value is null ? null : Vary(random, value);

    private static void Shuffle<T>(Random random, List<T> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}
