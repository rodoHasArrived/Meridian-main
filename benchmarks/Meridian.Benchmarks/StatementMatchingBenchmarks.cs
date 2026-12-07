using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Benchmarks;

/// <summary>
/// Broker statement reconciliation through <see cref="StatementMatchingEngine.Run"/>: one
/// statement period of transactions against the internal ledger transactions, and one statement
/// date of positions against the internal portfolio, under the default governed tolerance profile.
/// </summary>
/// <remarks>
/// Data is deterministic and synthetic. Transactions (seed 42): three accounts, 400 securities,
/// 28 trade dates; 80% exact pairs, 5% tolerance pairs, 5% one statement row settled as two or
/// three ledger legs, 3% one ledger posting reported as two statement rows, 7% one-sided breaks.
/// Internal rows are shuffled, as provider enumeration order is not retained. Positions (seed 7):
/// one row per security; 85% exact, 7% off by one share, 8% one-sided. Scaling the row count
/// exposes any stage that compares every row with every row on the other side.
/// </remarks>
[MemoryDiagnoser]
[ShortRunJob]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class StatementMatchingBenchmarks
{
    private static readonly DateOnly PeriodStart = new(2026, 11, 2);
    private readonly StatementMatchingEngine _engine = new();
    private StatementMatchingRequest _transactions = null!;
    private StatementMatchingRequest _positions = null!;

    [Params(2_000, 10_000)]
    public int Rows;

    [GlobalSetup]
    public void Setup()
    {
        var tolerance = StatementMatchingToleranceProfile.FromProfile(StatementToleranceProfile.Default);
        _transactions = BuildTransactions(Rows, tolerance);
        _positions = BuildPositions(Rows, tolerance);
    }

    [Benchmark]
    public int MatchTransactions() => _engine.Run(_transactions).Results.Count;

    [Benchmark]
    public int MatchPositions() => _engine.Run(_positions).Results.Count;

    internal static StatementMatchingRequest BuildTransactions(int rows, StatementMatchingToleranceProfile tolerance)
    {
        var rng = new Random(42);
        var statements = new List<NormalizedStatementTransaction>(rows);
        var internals = new List<InternalLedgerTransaction>(rows + rows / 10);
        string[] accounts = ["ACC-001", "ACC-002", "ACC-003"];
        var s = 0;
        var i = 0;
        for (var k = 0; k < rows; k++)
        {
            var account = accounts[rng.Next(accounts.Length)];
            var security = $"SEC{rng.Next(400):D4}";
            var trade = PeriodStart.AddDays(rng.Next(28));
            var settle = trade.AddDays(1);
            var type = rng.Next(2) == 0 ? "BUY" : "SELL";
            var quantity = rng.Next(1, 1000);
            var price = Math.Round((decimal)((rng.NextDouble() * 400) + 5), 4);
            var net = Math.Round(quantity * price, 2) * (type == "BUY" ? -1 : 1);
            var external = rng.Next(10) == 0 ? $"EXT-{k}" : null;

            NormalizedStatementTransaction Statement(decimal q, decimal amount)
                => new($"S-{s++:D7}", external, account, security, "USD", trade, settle, type, q, amount, $"stmt:{s}");
            InternalLedgerTransaction Internal(decimal q, decimal amount)
                => new($"I-{i++:D7}", external, account, security, "USD", trade, settle, type, q, amount, $"journal:{i}");

            var roll = rng.Next(100);
            if (roll < 80)
            {
                statements.Add(Statement(quantity, net));
                internals.Add(Internal(quantity, net));
            }
            else if (roll < 85)
            {
                statements.Add(Statement(quantity, net));
                internals.Add(Internal(quantity, net + 0.005m));
            }
            else if (roll < 90 && quantity > 2)
            {
                external = null;
                statements.Add(Statement(quantity, net));
                var legs = rng.Next(2, 4);
                var legQuantity = quantity / legs;
                var legAmount = Math.Round(net / legs, 2);
                for (var leg = 0; leg < legs - 1; leg++)
                    internals.Add(Internal(legQuantity, legAmount));
                internals.Add(Internal(quantity - (legQuantity * (legs - 1)), net - (legAmount * (legs - 1))));
            }
            else if (roll < 93 && quantity > 1)
            {
                external = null;
                var legQuantity = quantity / 2;
                var legAmount = Math.Round(net / 2, 2);
                statements.Add(Statement(legQuantity, legAmount));
                statements.Add(Statement(quantity - legQuantity, net - legAmount));
                internals.Add(Internal(quantity, net));
            }
            else if (roll < 97)
            {
                statements.Add(Statement(quantity, net));
            }
            else
            {
                internals.Add(Internal(quantity, net));
            }
        }

        var shuffled = internals.OrderBy(_ => rng.Next()).ToArray();
        return new StatementMatchingRequest([], [], statements, [], [], shuffled, tolerance)
        {
            StatementPeriodStart = PeriodStart,
            StatementPeriodEnd = PeriodStart.AddDays(30)
        };
    }

    internal static StatementMatchingRequest BuildPositions(int rows, StatementMatchingToleranceProfile tolerance)
    {
        var rng = new Random(7);
        var asOf = PeriodStart.AddDays(28);
        var statements = new List<NormalizedStatementPosition>(rows);
        var internals = new List<InternalPortfolioPosition>(rows);
        for (var k = 0; k < rows; k++)
        {
            var account = $"ACC-{k % 3:D3}";
            var security = $"SEC{k:D6}";
            var quantity = rng.Next(1, 10_000);
            var price = Math.Round((decimal)((rng.NextDouble() * 300) + 1), 4);
            var marketValue = Math.Round(quantity * price, 2);
            var roll = rng.Next(100);
            if (roll < 92)
            {
                statements.Add(new($"SP-{k}", account, security, asOf, quantity, marketValue, $"stmt:{k}"));
                internals.Add(roll < 85
                    ? new($"IP-{k}", account, security, asOf, quantity, marketValue, $"position:{k}")
                    : new($"IP-{k}", account, security, asOf, quantity + 1, marketValue + price, $"position:{k}"));
            }
            else if (roll < 96)
            {
                statements.Add(new($"SP-{k}", account, security, asOf, quantity, marketValue, $"stmt:{k}"));
            }
            else
            {
                internals.Add(new($"IP-{k}", account, security, asOf, quantity, marketValue, $"position:{k}"));
            }
        }

        return new StatementMatchingRequest(statements, [], [], internals.OrderBy(_ => rng.Next()).ToArray(), [], [], tolerance);
    }
}
