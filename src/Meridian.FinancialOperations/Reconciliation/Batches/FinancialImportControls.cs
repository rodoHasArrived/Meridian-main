using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

internal sealed record FinancialOpening(string Currency, string? Symbol, decimal Amount);

/// <summary>
/// Reconciles signed net cash separately from signed instrument quantities. A position's
/// market value is not cash, and net cash already reflects any included commission.
/// </summary>
internal static class FinancialImportControls
{
    internal static FinancialImportControl[] Normalize(IReadOnlyList<FinancialImportControl> controls)
    {
        var seen = new HashSet<(string, string?)>();
        var normalized = new List<FinancialImportControl>();
        foreach (var control in controls)
        {
            // Read by case first: GBp is pence, and folding it would accept a total 100 times too large.
            if (control is not null && !ProviderCurrencyCodes.TryNormalizeMajorUnit(control.Currency, out _, out var refusal))
                throw new ArgumentException(refusal);
            if (control is null || !CurrencyCodeCatalog.TryNormalizeRecognized(control.Currency, out var currency)
                || string.IsNullOrWhiteSpace(control.Evidence) || control.Evidence.Length > 512 || control.Symbol?.Length > 128
                || control.Count is < 0 || control.GrossIncrease is < 0 || control.GrossDecrease is < 0)
                throw new ArgumentException("Specify a recognized currency, independent evidence reference and nonnegative count or gross totals.");
            var symbol = string.IsNullOrWhiteSpace(control.Symbol) ? null : control.Symbol.Trim().ToUpperInvariant();
            if (!seen.Add((currency, symbol)))
                throw new ArgumentException("Provide one control per currency and instrument.");
            normalized.Add(control with { Currency = currency, Symbol = symbol, Evidence = control.Evidence.Trim() });
        }
        return normalized.ToArray();
    }

    internal static FinancialImportControlResult[] Compare(FinancialPopulation population,
        IEnumerable<FinancialOpening> opening, FinancialImportControl[] controls,
        List<FinancialImportFinding> findings)
    {
        var balances = new Dictionary<(string Currency, string? Symbol), Balance>();
        Balance Get(string currency, string? symbol = null)
        {
            var key = (currency.Trim().ToUpperInvariant(), symbol?.Trim().ToUpperInvariant());
            if (!balances.TryGetValue(key, out var balance))
                balances.Add(key, balance = new());
            return balance;
        }

        foreach (var entry in opening)
            Get(entry.Currency, entry.Symbol).Opening.Add(entry.Amount);
        foreach (var selected in population.Rows)
        {
            var row = selected.Record;
            var currency = row.Currency!;
            if (row.Kind == StatementRecordKind.CashBalance)
            {
                Get(currency).Closing.Add(row.CashAmount);
                continue;
            }
            if (row.IsDividendDeclaration)
            {
                // A declaration alone still requires evidence of unchanged cash.
                Get(currency);
                continue;
            }
            if (StatementTransactionLineage.IsActivity(row.Kind))
                Get(currency).Add(row.CashAmount);
            if (row.Kind != StatementRecordKind.Position && row.Quantity == 0)
                continue;
            if (string.IsNullOrWhiteSpace(row.Symbol))
            {
                findings.Add(new("MissingSymbol", "Map the instrument before checking this quantity.",
                    SegmentId: selected.SegmentId, SourceRow: selected.Number, Incoming: row));
                continue;
            }
            var balance = Get(currency, row.Symbol);
            if (row.SecurityId.HasValue)
                balance.Instruments.Add(row.SecurityId.Value);
            if (row.Kind == StatementRecordKind.Position)
                balance.Closing.Add(row.Quantity);
            else
                balance.Add(row.Quantity);
        }

        foreach (var control in controls)
            Get(control.Currency, control.Symbol).Control = control;

        if (population.Rows.Length == 0)
            findings.Add(new("NoEvidence", "Supply statement activity or a dated period-end balance before acceptance."));
        var results = new List<FinancialImportControlResult>();
        foreach (var ((currency, symbol), balance) in balances.OrderBy(k => k.Key.Currency, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.Symbol, StringComparer.Ordinal))
        {
            var control = balance.Control;
            var openingValue = balance.Opening.Count == 1 ? balance.Opening.Single() : (decimal?)null;
            var closingValue = balance.Closing.Count == 1 ? balance.Closing.Single() : (decimal?)null;
            var residual = control == null ? null : (decimal?)Difference(control, balance);
            var issue = balance switch
            {
                { Instruments.Count: > 1 } => "The symbol maps to more than one security.",
                { Opening.Count: > 1 } or { Closing.Count: > 1 } => "Conflicting statement balance observations.",
                { Control: null } => "Provide independent opening and closing controls.",
                { Count: 0 } when closingValue == null || control!.Count != 0 =>
                    "No activity requires a dated closing observation and an explicit zero count.",
                _ when openingValue.HasValue && openingValue != control!.Opening => "Opening differs from the statement or the previous period close.",
                _ when closingValue.HasValue && closingValue != control!.Closing => "Closing balance differs from the statement.",
                _ when control!.Count is { } count && count != balance.Count => "Activity count differs from the independent control.",
                _ when control!.GrossIncrease is { } inc && inc != balance.Increase => "Gross increase differs from the independent control.",
                _ when control!.GrossDecrease is { } dec && dec != balance.Decrease => "Gross decrease differs from the independent control.",
                _ when residual != 0 => "Opening balance plus signed movement differs from closing.",
                _ => null
            };
            results.Add(new(currency, symbol, balance.Increase, balance.Decrease, balance.Count,
                closingValue, residual, issue, openingValue));
            if (issue != null)
                findings.Add(new("BalanceControl", $"{currency} {symbol ?? "cash"}. {issue}"));
        }
        return results.ToArray();
    }

    // Reconcile every interim observation to the independently controlled opening. The selected
    // population already resolves overlaps, so never sum raw (possibly repeated) statement rows.
    internal static void CompareInterim(FinancialImportSubject subject, StagedFinancialSegment[] segments,
        FinancialPopulation population, FinancialImportControl[] controls, List<FinancialImportFinding> findings)
    {
        var observations = segments.SelectMany(s => s.Evidence.Parse.Records
            .Where(r => r.Kind is StatementRecordKind.CashBalance or StatementRecordKind.Position && r.TradeDate < subject.End)
            .Select(r => (Day: r.TradeDate, Segment: s.Segment.Id, Row: r)))
            .Concat(segments.Where(s => s.Segment.Start > subject.Start)
                .SelectMany(s => (s.Evidence.OpeningBalances ?? [])
                    .Select(r => (Day: s.Segment.Start.AddDays(-1), Segment: s.Segment.Id, Row: r))))
            .OrderBy(o => o.Day).ToArray();
        if (observations.Length == 0)
            return;

        var running = controls.ToDictionary(c => (c.Currency, c.Symbol), c => c.Opening);
        var activities = population.Rows.Where(r => StatementTransactionLineage.IsActivity(r.Record.Kind))
            .OrderBy(r => r.Record.TradeDate).ToArray();
        var next = 0;
        foreach (var (day, segment, row) in observations)
        {
            while (next < activities.Length && activities[next].Record.TradeDate <= day)
            {
                var movement = activities[next++].Record;
                var code = movement.Currency!.Trim().ToUpperInvariant();
                if (running.TryGetValue((code, null), out var cash))
                    running[(code, null)] = Sum(cash, movement.CashMovement);
                if (movement.Quantity != 0 && !movement.IsDividendDeclaration && !string.IsNullOrWhiteSpace(movement.Symbol))
                {
                    var key = (code, movement.Symbol.Trim().ToUpperInvariant());
                    if (running.TryGetValue(key, out var quantity))
                        running[key] = Sum(quantity, movement.Quantity);
                }
            }
            var currency = row.Currency!.Trim().ToUpperInvariant();
            var symbol = row.Kind == StatementRecordKind.Position ? row.Symbol.Trim().ToUpperInvariant() : null;
            var reported = symbol is null ? row.CashAmount : row.Quantity;
            if (!running.TryGetValue((currency, symbol), out var expected) || reported != expected)
                findings.Add(new("SegmentBalance",
                    FormattableString.Invariant($"Verify {currency} {symbol ?? "cash"} through {day:yyyy-MM-dd}. The observation must match the controlled opening plus selected activity."),
                    SegmentId: segment, Incoming: row));
        }
    }

    private sealed class Balance
    {
        public HashSet<Guid> Instruments { get; } = [];
        public HashSet<decimal> Opening { get; } = [];
        public HashSet<decimal> Closing { get; } = [];
        public decimal Increase { get; private set; }
        public decimal Decrease { get; private set; }
        public int Count { get; private set; }
        public FinancialImportControl? Control { get; set; }

        public void Add(decimal amount)
        {
            if (amount < 0)
                Decrease = Sum(Decrease, -amount);
            else
                Increase = Sum(Increase, amount);
            Count++;
        }
    }

    private static decimal Difference(FinancialImportControl control, Balance balance) =>
        Sum(control.Closing, -Sum(Sum(control.Opening, balance.Increase), -balance.Decrease));

    // Decimal addition can drop a small operand without throwing on overflow. Never
    // silently round away a residual or let an unrepresentable gross total pass.
    private static decimal Sum(decimal left, decimal right)
    {
        var result = left + right;
        if (result - left != right || result - right != left)
            throw new InvalidDataException("The control total exceeds the exact decimal precision supported by the ledger.");
        return result;
    }
}
