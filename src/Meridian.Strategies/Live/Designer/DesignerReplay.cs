using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Strategies.Live.Designer;

/// <summary>
/// Research-only replay of the live plan. Full fills on the following observation,
/// no borrowing, partial fills, costs, corporate actions or promotion evidence.
/// </summary>
public static class DesignerReplay
{
    public static DesignerReplayResult Run(StrategyDesignService service, DesignerReplayRequest request, CancellationToken ct = default)
    {
        static DesignerReplayResult Fail(string error) => new(null, null, error, []);

        if (request.Document is not { } raw || string.IsNullOrWhiteSpace(raw.DocumentId)
            || raw.Cells is not { Count: > 0 and <= 64 } || raw.Cells.Any(c => c is null || string.IsNullOrWhiteSpace(c.CellId))
            || raw.Cells.DistinctBy(c => c.CellId).Count() != raw.Cells.Count
            || raw.Transitions?.Any(t => t is null || string.IsNullOrWhiteSpace(t.TransitionId)) == true)
        {
            return Fail("Provide a stable document ID, unique cell IDs (1–64 cells) and stable transition IDs.");
        }

        if (request.InitialCash is <= 0 or > 1_000_000_000_000m || request.Sessions is not { Count: > 0 and <= 5000 }
            || raw.Universe is not { Count: > 0 and <= 100 }
            || (long)raw.Universe.Count * request.Sessions.Count * raw.Cells.Count > 100_000)
        {
            return Fail("Supply positive cash up to 1 trillion, 1–100 symbols and 1–5000 sessions within 100000 symbol-session-cell evaluations.");
        }

        try
        {
            var document = service.Normalize(raw);
            if (document.Universe.Count != raw.Universe.Count || document.Cells.Any(c => c.DisabledReason != null))
            {
                return Fail("Remove duplicate or blank symbols and disabled cells before replay.");
            }

            foreach (var cell in document.Cells)
            {
                string[] allowed = cell.Kind switch
                {
                    "trade" => ["instrument", "direction", "sizingMethod", "sizingValue"],
                    "universe-builder" => ["assetClass", "includeRules", "excludeRules", "minSize", "maxSize"],
                    "concurrent" => ["branchIds", "semantics"],
                    _ => []
                };
                if (cell.Parameters?.Any(p => !allowed.Contains(p.Key, StringComparer.OrdinalIgnoreCase) || p.Value.Length > 4096) == true)
                {
                    return Fail($"Unsupported or oversized parameter on cell '{cell.CellId}'.");
                }
            }

            if (!DesignerStrategyPlan.TryCompile(document, service.Validate(document), out var plan, out var reason))
            {
                return Fail(reason!);
            }

            if ((long)(plan!.EntryGates.Count + plan.RiskGuards.Count) * plan.Universe.Count * request.Sessions.Count > 100_000)
            {
                return Fail("Expanded gate count exceeds the replay budget.");
            }

            if (plan.Trade.Side != DesignerTradeSide.Long)
            {
                return Fail("Cash replay cannot model short financing.");
            }

            var revision = DesignerDocumentRevision.ComputeHash(document);
            var input = new StringBuilder("designer-next-mark-v1|").Append(revision)
                .Append('|').Append(request.InitialCash.ToString("G29", CultureInfo.InvariantCulture));
            var book = new ReplayBook(plan.Universe, request.InitialCash);
            var strategy = new DesignerDocumentStrategy(plan)
            {
                Trace = (symbol, cell, outcome) => book.Decisions.Add(new(symbol, cell, outcome))
            };
            strategy.Initialize(book);
            var rows = new List<DesignerReplayRow>();
            foreach (var session in request.Sessions)
            {
                ct.ThrowIfCancellationRequested();
                if (session?.Marks is null || session.Date <= book.CurrentDate || session.Marks.Count != plan.Universe.Count)
                {
                    return Fail("Sessions must be strictly increasing with exactly one mark per symbol.");
                }

                input.Append('|').Append(session.Date.ToString("O", CultureInfo.InvariantCulture));
                var marks = new Dictionary<string, decimal>(session.Marks, StringComparer.Ordinal);
                foreach (var symbol in plan.Universe)
                {
                    if (!marks.TryGetValue(symbol, out var price) || price is < 0.000001m or > 1_000_000_000m)
                    {
                        return Fail($"Missing or invalid mark for {symbol} on {session.Date:yyyy-MM-dd} (0.000001–1000000000).");
                    }

                    input.Append('|').Append(price.ToString("G29", CultureInfo.InvariantCulture));
                }

                book.Advance(session.Date, marks, strategy);
                strategy.ObserveSession(session.Date, marks, book);
                rows.Add(book.Snapshot());
            }

            strategy.OnFinished(book);
            return new(revision, Sha256Digest.ComputeUtf8(input.ToString()), null, rows);
        }
        catch (ArgumentException ex)
        {
            return Fail($"Invalid design or observations: {ex.Message}");
        }
        catch (OverflowException)
        {
            return Fail("Replay exceeded the supported numeric range.");
        }
    }

    private sealed class ReplayBook(IReadOnlyList<string> symbols, decimal cash) : IBacktestContext
    {
        private readonly Dictionary<string, Position> _positions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Guid Id, string Symbol, long Quantity)> _pending = [];
        private readonly List<DesignerOrder> _orders = [];
        private IReadOnlyDictionary<string, decimal> _marks = new Dictionary<string, decimal>();
        public List<DesignerDecision> Decisions { get; } = [];
        public IReadOnlySet<string> Universe { get; } = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        public DateOnly CurrentDate { get; private set; }
        public DateTimeOffset CurrentTime => new(CurrentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        public decimal Cash { get; private set; } = cash;
        public decimal PortfolioValue => Cash + _positions.Values.Sum(p => p.Quantity * _marks[p.Symbol]);
        public IReadOnlyDictionary<string, Position> Positions => _positions;
        public decimal? GetLastPrice(string symbol) => _marks.GetValueOrDefault(symbol);

        public void Advance(DateOnly date, IReadOnlyDictionary<string, decimal> marks, DesignerDocumentStrategy strategy)
        {
            CurrentDate = date;
            _marks = marks;
            Decisions.Clear();
            _orders.Clear();
            foreach (var (id, symbol, quantity) in _pending)
            {
                var price = marks[symbol];
                if (quantity * price > Cash)
                {
                    strategy.OnOrderTerminated(id, LiveOrderOutcome.Rejected);
                    _orders.Add(new(symbol, quantity, null, "insufficient cash"));
                    continue;
                }

                Cash -= quantity * price;
                // Designer opens flat symbols and exits the whole attributed lot.
                if (quantity < 0)
                {
                    _positions.Remove(symbol);
                }
                else
                {
                    _positions.Add(symbol, new Position(symbol, quantity, price, 0, 0));
                }

                strategy.OnOrderFill(new FillEvent(id, id, symbol, quantity, price, 0, CurrentTime), this);
                _orders.Add(new(symbol, quantity, price, "filled"));
            }

            _pending.Clear();
        }

        public DesignerReplayRow Snapshot() => new(CurrentDate, Cash, PortfolioValue,
            _positions.ToDictionary(p => p.Key, p => p.Value.Quantity), Decisions.ToArray(), _orders.ToArray());

        public Guid PlaceMarketOrder(string symbol, long quantity)
        {
            var id = Guid.NewGuid();
            _pending.Add((id, symbol, quantity));
            _orders.Add(new(symbol, quantity, null, "pending"));
            return id;
        }

        // No other facilities are available to this restricted plan.
        public IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts => throw new NotSupportedException();
        public IReadOnlyLedger Ledger => throw new NotSupportedException();
        public Guid PlaceOrder(Meridian.Backtesting.Sdk.OrderRequest request) => throw new NotSupportedException();
        public Guid PlaceBracketOrder(BracketOrderRequest request) => throw new NotSupportedException();
        public Guid PlaceMarketOrder(string symbol, long quantity, string accountId) => throw new NotSupportedException();
        public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice) => throw new NotSupportedException();
        public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice, string accountId) => throw new NotSupportedException();
        public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice) => throw new NotSupportedException();
        public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice, string accountId) => throw new NotSupportedException();
        public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice) => throw new NotSupportedException();
        public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice, string accountId) => throw new NotSupportedException();
        public void CancelOrder(Guid orderId) => throw new NotSupportedException();
        public void CancelContingentOrders(Guid parentOrderId) => throw new NotSupportedException();
    }
}
