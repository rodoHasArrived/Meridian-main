using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;

namespace Meridian.Strategies.Research;

/// <summary>One-slot equity experiment. Only supplied daily marks and the typed expression parser are used.</summary>
public static class DesignerReplay
{
    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRICE", "PREVIOUS_CLOSE", "HIGH_5D", "SMA_5D", "PORTFOLIO_WEIGHT"
    };

    public static StrategyDesignDocument Template()
    {
        var now = new DateTimeOffset(2026, 5, 15, 0, 0, 0, TimeSpan.Zero);
        return new("staged-rotation", "Staged equity rotation", "Completed-session breakout", "1",
            "observations/daily", ["AAA", "BBB"],
            [
                new("eligible", "Eligible shares", "universe-builder", "universe", "Listed shares", [],
                    new Dictionary<string, string> { ["assetClass"] = "Equity", ["includeRules"] = "PRICE > 5", ["maxSize"] = "1" }),
                new("enter", "Breakout", "entry-rule", "filter", "PRICE > HIGH_5D", []),
                new("retain", "Hold above mean", "hold-rule", "filter", "PRICE >= SMA_5D", []),
                new("strength", "Session return", "formula", "rank", "PRICE / PREVIOUS_CLOSE - 1", []),
                new("cap", "Exposure limit", "governance", "risk", "PORTFOLIO_WEIGHT <= 0.30", []),
                new("allocate", "Allocate", "trade", "trade", "Buy shares", [],
                    new Dictionary<string, string> { ["instrument"] = "Equity", ["direction"] = "Buy", ["sizingMethod"] = "PercentAUM", ["sizingValue"] = "0.20" })
            ], [], null, now, now);
    }

    public static DesignerReplayResult Run(DesignerReplayRequest request, CancellationToken ct = default)
    {
        static DesignerReplayResult Fail(string error) => new(null, null, error, []);

        if (request?.Document is not { } doc || doc.DocumentId != "staged-rotation" || doc.Version != "1"
            || doc.DatasetReference != "observations/daily" || doc.Transitions is not { Count: 0 }
            || doc.Cells is not { Count: 6 } || doc.Universe is not { Count: > 0 and <= 100 }
            || doc.Universe.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 32
                || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            || doc.Universe.Distinct(StringComparer.OrdinalIgnoreCase).Count() != doc.Universe.Count)
            return Fail("Use the observation template and 1–100 distinct equity symbols.");

        if (request.InitialCash is <= 0 or > 1_000_000_000_000m || request.Sessions is not { Count: > 0 and <= 5000 }
            || (long)doc.Universe.Count * request.Sessions.Count * doc.Cells.Count > 100_000)
            return Fail("Supply positive cash up to 1 trillion and 1–5000 sessions within 100000 cell evaluations.");

        var rules = new Dictionary<string, DesignerExpression>();
        var template = Template();
        decimal allocation = 0;
        foreach (var (cell, expected) in doc.Cells.Zip(template.Cells))
        {
            if (cell is null || cell.CellId != expected.CellId || cell.Kind != expected.Kind
                || cell.Purpose != expected.Purpose || cell.DisabledReason != null || cell.FieldRefs is not { Count: 0 }
                || string.IsNullOrWhiteSpace(cell.Source) || cell.Source.Length > 4096
                || (cell.Parameters?.Count ?? 0) != (expected.Parameters?.Count ?? 0))
                return Fail($"Keep the {expected.CellId} cell and its parameter schema.");

            var source = cell.Source;
            if (expected.Parameters is { } fixedParameters)
            {
                var editable = cell.CellId == "allocate" ? "sizingValue" : "includeRules";
                if (cell.Source != expected.Source || cell.Parameters is not { } parameters
                    || fixedParameters.Any(p => !parameters.TryGetValue(p.Key, out var value)
                        || string.IsNullOrWhiteSpace(value) || value.Length > 4096 || (p.Key != editable && value != p.Value)))
                    return Fail($"Unsupported parameters on {cell.CellId}.");

                source = parameters[editable];
                if (cell.CellId == "allocate")
                {
                    if (!decimal.TryParse(source, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out allocation)
                        || allocation is <= 0 or > 1)
                        return Fail("Allocation must be a fraction above zero and at most one.");
                    continue;
                }
            }

            var kind = cell.CellId == "strength" ? DesignerResultKind.Number : DesignerResultKind.Boolean;
            if (!DesignerExpression.TryParse(source, Fields, kind, out var parsed, out var error))
                return Fail($"{cell.CellId}: {error}");
            rules.Add(cell.CellId, parsed!);
        }

        var symbols = doc.Universe.Order(StringComparer.Ordinal).ToArray();
        var revision = DesignerDocumentRevision.ComputeHash(doc with { Universe = symbols });
        var input = new StringBuilder("observation-replay-v1|").Append(revision).Append('|').Append(Number(request.InitialCash));
        DateOnly previous = default;
        foreach (var session in request.Sessions)
        {
            ct.ThrowIfCancellationRequested();
            if (session?.Marks is null || session.Date <= previous || session.Marks.Count != symbols.Length)
                return Fail("Supply strictly increasing dates and one positive price per symbol.");
            previous = session.Date;
            input.Append('|').Append(session.Date.ToString("O", CultureInfo.InvariantCulture));
            foreach (var symbol in symbols)
            {
                if (!session.Marks.TryGetValue(symbol, out var price) || price is < 0.000001m or > 1_000_000_000m)
                    return Fail($"Invalid mark for {symbol} on {session.Date:yyyy-MM-dd}.");
                input.Append('|').Append(Number(price));
            }
        }

        try
        {
            var book = new Rotation(symbols, rules, allocation, request.InitialCash);
            var rows = new List<DesignerReplayRow>();
            foreach (var session in request.Sessions)
            {
                ct.ThrowIfCancellationRequested();
                rows.Add(book.Advance(session));
            }
            return new(revision, Sha256Digest.ComputeUtf8(input.ToString()), null, rows);
        }
        catch (DesignerExpressionException error)
        {
            return Fail(error.Message);
        }
        catch (OverflowException)
        {
            return Fail("Replay exceeded the supported numeric range.");
        }
    }

    private static string Number(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private sealed class Rotation(string[] symbols, Dictionary<string, DesignerExpression> rules, decimal allocation, decimal cash)
    {
        private readonly Dictionary<string, Queue<decimal>> _history = symbols.ToDictionary(s => s, _ => new Queue<decimal>());
        private readonly Dictionary<string, long> _held = new();
        private readonly List<DesignerOrder> _pending = [];

        public DesignerReplayRow Advance(DesignerSession session)
        {
            var orders = new List<DesignerOrder>();
            var decisions = new List<DesignerDecision>();
            // A rotation sells its previous lot before trying to buy. Never resize after seeing a gap.
            foreach (var order in _pending)
            {
                var price = session.Marks[order.Symbol];
                var cost = order.Quantity * price;
                if (cost > cash)
                {
                    orders.Add(order with { Status = "insufficient cash" });
                    continue;
                }
                if (cost > 0 && !rules["cap"].EvaluateCondition(Values(order.Symbol, price, cost / cash)))
                {
                    orders.Add(order with { Status = "weight limit" });
                    continue;
                }
                cash -= cost;
                if (order.Quantity < 0)
                    _held.Remove(order.Symbol);
                else
                    _held.Add(order.Symbol, order.Quantity);
                orders.Add(order with { FillPrice = price, Status = "filled" });
            }
            _pending.Clear();

            var equity = cash + _held.Sum(p => p.Value * session.Marks[p.Key]);
            string? winner = null;
            long quantity = 0;
            decimal best = 0;
            foreach (var symbol in symbols)
            {
                var price = session.Marks[symbol];
                var history = _history[symbol];
                if (history.Count < 5)
                {
                    decisions.Add(new(symbol, "enter", "Waiting for HIGH_5D and SMA_5D"));
                    continue;
                }
                var held = _held.GetValueOrDefault(symbol);
                var fields = Values(symbol, price, held * price / equity);
                bool Pass(string id, string prefix = "")
                {
                    var pass = rules[id].EvaluateCondition(fields);
                    decisions.Add(new(symbol, id, prefix + (pass ? "pass" : "fail")));
                    return pass;
                }
                if (!Pass("eligible") || !Pass(held > 0 ? "retain" : "enter"))
                    continue;

                var target = held > 0 ? held : checked((long)decimal.Floor(equity * allocation / price));
                if (target == 0)
                {
                    decisions.Add(new(symbol, "allocate", "insufficient budget for one share"));
                    continue;
                }
                var score = rules["strength"].Evaluate(fields).Number;
                decisions.Add(new(symbol, "strength", Number(score)));
                fields["PORTFOLIO_WEIGHT"] = target * price / equity;
                if (!Pass("cap", held == 0 ? "projected " : "") || (winner != null && score <= best))
                    continue;
                (winner, quantity, best) = (symbol, target, score);
            }

            foreach (var (symbol, shares) in _held)
                if (symbol != winner)
                    _pending.Add(new(symbol, -shares, null, "pending"));
            if (winner != null && !_held.ContainsKey(winner))
                _pending.Add(new(winner, quantity, null, "pending"));
            orders.AddRange(_pending);

            // Publish the current marks to the next session only after ranking the entire universe.
            foreach (var symbol in symbols)
            {
                var window = _history[symbol];
                if (window.Count == 5)
                    window.Dequeue();
                window.Enqueue(session.Marks[symbol]);
            }
            return new(session.Date, cash, equity, new Dictionary<string, long>(_held), decisions, orders);
        }

        private Dictionary<string, decimal> Values(string symbol, decimal price, decimal weight)
        {
            var prior = _history[symbol];
            return new(StringComparer.OrdinalIgnoreCase)
            {
                ["PRICE"] = price,
                ["PREVIOUS_CLOSE"] = prior.Last(),
                ["HIGH_5D"] = prior.Max(),
                ["SMA_5D"] = prior.Average(),
                ["PORTFOLIO_WEIGHT"] = weight
            };
        }
    }
}
