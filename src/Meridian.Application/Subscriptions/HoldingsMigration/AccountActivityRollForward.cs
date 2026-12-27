using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Export;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Hybrid-migration check: opening holdings + supplied activity = expected closing holdings,
/// compared with an independently observed closing snapshot. Quantities roll forward on trade date;
/// cash rolls forward on the caller's stated date basis, per native currency, at zero tolerance.
/// Differences are reported and never adjusted.
/// </summary>
public static class AccountActivityRollForward
{
    public const string HistoryClaim = "ActivityBetweenSnapshots";

    public static AccountActivityRollForwardReport Reconcile(
        HoldingsMigrationStage opening, string activityLabel, IReadOnlyCollection<StagedActivityRow> activity,
        HoldingsMigrationStage closing, ActivityCashDateBasis cashDateBasis, ExchangeIdentityMap? identities = null)
    {
        identities ??= ExchangeIdentityMap.SourceOnly;
        ArgumentNullException.ThrowIfNull(opening);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(closing);
        if (!Enum.IsDefined(cashDateBasis))
            throw new ArgumentException("State the cash date basis (TradeDate or SettlementDate); it is never assumed.");
        foreach (var (stage, name) in new[] { (opening, "opening"), (closing, "closing") })
        {
            if (stage.Status != HoldingsStageStatus.Ready || stage.AccountId is null || stage.AsOfDate is null)
                throw new ArgumentException($"The {name} holdings stage must be Ready with one account and as-of date; a roll-forward needs complete populations.");
        }
        if (!string.Equals(opening.AccountId, closing.AccountId, StringComparison.Ordinal))
            throw new ArgumentException($"The opening ('{opening.AccountId}') and closing ('{closing.AccountId}') snapshots describe different external accounts.");
        if (opening.AsOfDate >= closing.AsOfDate)
            throw new ArgumentException("The opening snapshot must be observed before the closing snapshot.");
        if (activity.FirstOrDefault(r => !string.Equals(r.AccountId, opening.AccountId, StringComparison.Ordinal)) is { } foreign)
            throw new ArgumentException($"Activity row {foreign.RowNumber} belongs to account '{foreign.AccountId}', not '{opening.AccountId}'.");

        var open = opening.AsOfDate!.Value;
        var close = closing.AsOfDate!.Value;
        bool InWindow(DateOnly? date) => date is { } d && d > open && d <= close;

        var notes = new List<string>
        {
            "A reconciled roll-forward shows that the supplied activity explains the change between the two snapshots. It does not establish any history before the opening snapshot.",
            $"Quantities roll forward on trade date; cash rolls forward on {(cashDateBasis == ActivityCashDateBasis.TradeDate ? "trade" : "settlement")} date, per native currency, at zero tolerance. No FX conversion is applied.",
            "A position absent from a complete (Ready) snapshot is flat. A cash currency absent from a snapshot is unknown, not zero.",
            "Cost basis and market value are not rolled forward: lot relief and valuation are outside this contract."
        };
        notes.InsertRange(2, identities.Notes());

        var positionRows = activity.Where(r => r.PositionDelta is not null).ToArray();
        var windowPositions = positionRows.Where(r => InWindow(r.TradeDate)).ToArray();
        var openingPositions = ExchangePosition.Group(opening.ControlTotals, identities, open);
        var closingPositions = ExchangePosition.Group(closing.ControlTotals, identities, close);
        var movements = windowPositions.GroupBy(r => identities.Key(r.InstrumentIdType, r.InstrumentId, r.Currency, r.TradeDate!.Value), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var instruments = openingPositions.Keys.Union(closingPositions.Keys, StringComparer.Ordinal).Union(movements.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key =>
            {
                var before = openingPositions.GetValueOrDefault(key);
                var after = closingPositions.GetValueOrDefault(key);
                var moved = movements.GetValueOrDefault(key) ?? [];
                var start = before?.Quantity ?? 0m;
                var delta = moved.Sum(r => r.PositionDelta!.Value);
                var actual = after?.Quantity ?? 0m;
                var expected = start + delta;
                var repeated = ExchangePosition.RepeatNote(("opening snapshot", before), ("closing snapshot", after));
                var line = repeated is not null
                    ? new RollForwardInstrumentLine(key, start, delta, expected, actual, null, RollForwardLineStatus.NotComparable) { Note = repeated }
                    : new RollForwardInstrumentLine(key, start, delta, expected, actual, actual - expected,
                        actual == expected ? RollForwardLineStatus.Matched : RollForwardLineStatus.Break);
                return !identities.UsesSecurityMaster ? line : line with
                {
                    SourceKeys = (before?.SourceKeys ?? []).Concat(after?.SourceKeys ?? []).Concat(moved.Select(AccountActivityStager.InstrumentKey))
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                };
            }).ToArray();
        var corporateActions = instruments.SelectMany(line => CheckRatios(line, movements.GetValueOrDefault(line.InstrumentKey) ?? [])).ToArray();
        var unstated = windowPositions.Count(r => r.ActivityType == AccountActivityType.CorporateAction && r.SplitFrom is null);
        if (unstated > 0)
            notes.Add($"{unstated} corporate actions state no ratio; their change in units is applied as stated and not checked.");
        if (corporateActions.Length > 0)
            notes.Add("A stated ratio is applied to the units held before the action's trade date. Trades on that date count as made after it.");

        var cashRows = activity.Where(r => r.NetCashAmount is not null).ToArray();
        DateOnly? CashDate(StagedActivityRow row) => cashDateBasis == ActivityCashDateBasis.TradeDate ? row.TradeDate : row.SettlementDate;
        var openingCash = opening.ControlTotals.Currencies.Where(c => c.CashBalance is not null).ToDictionary(c => c.Currency, c => c.CashBalance!.Value, StringComparer.Ordinal);
        var closingCash = closing.ControlTotals.Currencies.Where(c => c.CashBalance is not null).ToDictionary(c => c.Currency, c => c.CashBalance!.Value, StringComparer.Ordinal);
        var windowCash = cashRows.Where(r => InWindow(CashDate(r))).ToArray();
        // Under settlement basis, a row with no settlement date that traded by the closing date may belong in the window.
        var undated = cashDateBasis == ActivityCashDateBasis.SettlementDate
            ? cashRows.Where(r => r.SettlementDate is null && r.TradeDate <= close).ToArray()
            : [];
        var cash = openingCash.Keys.Union(closingCash.Keys, StringComparer.Ordinal)
            .Union(windowCash.Select(r => r.Currency!), StringComparer.Ordinal).Union(undated.Select(r => r.Currency!), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency =>
            {
                var rows = windowCash.Where(r => r.Currency == currency).ToArray();
                var net = rows.Sum(r => r.NetCashAmount!.Value);
                var start = openingCash.TryGetValue(currency, out var s) ? s : (decimal?)null;
                var actual = closingCash.TryGetValue(currency, out var a) ? a : (decimal?)null;
                var expected = start + net;
                var missingSettlement = undated.Count(r => r.Currency == currency);
                if (missingSettlement > 0)
                    return new RollForwardCashLine(currency, start, net, rows.Length, expected, actual, null, RollForwardLineStatus.NotComparable,
                        $"{missingSettlement} {currency} activity rows have no settlement date, so their place in a settlement-date window is unknown.");
                if (start is null || actual is null)
                    return new RollForwardCashLine(currency, start, net, rows.Length, expected, actual, null, RollForwardLineStatus.NotComparable,
                        $"The {currency} cash balance is stated in {(start is null && actual is null ? "neither snapshot" : start is null ? "the closing snapshot only" : "the opening snapshot only")}; a missing balance is not treated as zero.");
                var difference = actual - expected;
                return new RollForwardCashLine(currency, start, net, rows.Length, expected, actual, difference,
                    difference == 0m ? RollForwardLineStatus.Matched : RollForwardLineStatus.Break,
                    difference == 0m ? null : $"{currency} cash differs by {difference!.Value.ToString(CultureInfo.InvariantCulture)} after the supplied activity; the difference is unexplained and is not adjusted.");
            }).ToArray();

        var inWindow = activity.Count(r => InWindow(r.TradeDate) || InWindow(CashDate(r)));
        var outside = activity.Count - inWindow;
        if (outside > 0)
            notes.Add($"{outside} activity rows fall outside ({open:yyyy-MM-dd}, {close:yyyy-MM-dd}] and are not applied.");
        var lines = instruments.Select(i => i.Status).Concat(cash.Select(c => c.Status)).Concat(corporateActions.Select(c => c.Status)).ToArray();
        var status = lines.Contains(RollForwardLineStatus.Break) ? HoldingsReconciliationStatus.Breaks
            : lines.Contains(RollForwardLineStatus.NotComparable) ? HoldingsReconciliationStatus.NotComparable
            : HoldingsReconciliationStatus.Reconciled;
        return new AccountActivityRollForwardReport(
            HoldingsReconciler.FromStage(opening).Label, activityLabel, HoldingsReconciler.FromStage(closing).Label,
            opening.AccountId!, open, close, cashDateBasis, status, inWindow, outside, instruments, cash, notes, HistoryClaim)
        {
            IdentityBasis = identities.Basis,
            Identities = identities.Lines,
            CorporateActions = corporateActions
        };
    }

    /// <summary>
    /// Compares each stated change in units with its stated ratio. A result still agrees when it is the exact one
    /// cut to the decimals the account holds: whole units for a whole-unit account, never a whole unit short.
    /// </summary>
    private static IEnumerable<RollForwardCorporateActionLine> CheckRatios(RollForwardInstrumentLine line, IReadOnlyCollection<StagedActivityRow> moved)
    {
        foreach (var row in moved.Where(r => r.SplitFrom is not null && r.Quantity is not null).OrderBy(r => r.TradeDate).ThenBy(r => r.SourceTransactionId, StringComparer.Ordinal))
        {
            var (from, to, date, stated) = (row.SplitFrom!.Value, row.SplitTo!.Value, row.TradeDate!.Value, row.Quantity!.Value);
            var before = line.Opening + moved.Where(r => r.TradeDate < date).Sum(r => r.PositionDelta!.Value);
            RollForwardCorporateActionLine Result(decimal? change, RollForwardLineStatus status, string? note)
                => new(line.InstrumentKey, row.SourceTransactionId!, date, before, from, to, stated, change, status, note);
            if (line.Status == RollForwardLineStatus.NotComparable)
            {
                yield return Result(null, RollForwardLineStatus.NotComparable, "The units held before this action are not known for certain; see the instrument's own line.");
                continue;
            }
            if (moved.Any(r => r.TradeDate == date && r.ActivityType == AccountActivityType.CorporateAction && !ReferenceEquals(r, row) && (r.SplitFrom is not null || r.Quantity is not (null or 0m))))
            {
                yield return Result(null, RollForwardLineStatus.NotComparable, "Another corporate action changes this instrument on the same date, and their order is not stated.");
                continue;
            }
            yield return Compare();

            RollForwardCorporateActionLine Compare()
            {
                decimal exact, after = before + stated;
                bool equal;
                try
                {
                    exact = before * to / from;
                    // Cross-multiplied, so a ratio such as 3:1 is never judged on a rounded quotient.
                    equal = after * from == before * to;
                }
                catch (OverflowException)
                {
                    return Result(null, RollForwardLineStatus.NotComparable, "The quantities are too large to apply the ratio exactly.");
                }
                var change = Math.Round(exact - before, 12, MidpointRounding.ToEven);
                if (equal)
                    return Result(change, RollForwardLineStatus.Matched, null);
                // A source keeps units to some number of decimals (none for whole-unit accounts) and drops the rest.
                var decimals = Math.Min(Math.Max(Decimals(before), Decimals(after)), 12);
                if (after == Math.Round(exact, decimals, MidpointRounding.ToZero))
                    return Result(change, RollForwardLineStatus.Matched,
                        $"{F(Math.Round(Math.Abs(exact - after), 12))} of a unit was not delivered. Sources usually pay for a fraction in cash; check that the cash is stated.");
                if (decimals > 0 && after == Math.Round(exact, decimals, MidpointRounding.AwayFromZero))
                    return Result(change, RollForwardLineStatus.Matched, $"The source rounds units to {decimals} decimals.");
                return Result(change, RollForwardLineStatus.Break,
                    $"{F(from)} to {F(to)} on {F(before)} units changes them by {F(change)}, but the source states {F(stated)}. Activity before {date:yyyy-MM-dd} may be missing.");
            }
        }

        static int Decimals(decimal value)
        {
            var text = AccountActivityStager.Canonical(value);
            var point = text.IndexOf('.', StringComparison.Ordinal);
            return point < 0 ? 0 : text.Length - point - 1;
        }

        static string F(decimal value) => AccountActivityStager.Canonical(value);
    }
}

/// <summary>Writes the canonical v1 activity CSV (inflow-positive net cash, unsigned quantities) with an explicit loss report.</summary>
public static class AccountActivityCsvWriter
{
    public static HoldingsExportResult FromStage(AccountActivityStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var omitted = new List<string>();
        var excluded = stage.Rows.Count(r => r.IsExcluded);
        if (excluded > 0)
            omitted.Add($"{excluded} rejected, duplicate, conflicting, stale or cancelled source rows (export them with the rejection report)");
        var superseded = stage.Rows.Count(r => r.Disposition == ActivityRowDisposition.Superseded);
        if (superseded > 0)
            omitted.Add($"{superseded} superseded earlier revisions (retained in the stage evidence)");
        if (stage.UnmappedColumns.Count > 0)
            omitted.Add($"unmapped source columns: {string.Join(", ", stage.UnmappedColumns)}");
        return Build(stage.Rows.Where(r => r.IsEffective), omitted);
    }

    /// <summary>The latest retained revision of every transaction the source has not cancelled; the rest stays in the register.</summary>
    public static HoldingsExportResult FromRegister(AccountActivityRegisterSnapshot register)
    {
        ArgumentNullException.ThrowIfNull(register);
        var latest = register.Effective().Select(e => e.Row).ToArray();
        var cancelled = register.Latest().Count - latest.Length;
        var earlier = register.Entries.Count(e => e.Cancellation is null) - latest.Length - cancelled;
        var omitted = new List<string> { "source provenance (stage, profile revision and source file hash per observation; retained in the register)" };
        if (earlier > 0)
            omitted.Add($"{earlier} earlier revisions of corrected transactions (retained in the register)");
        if (cancelled > 0)
            omitted.Add($"{cancelled} transactions the source cancelled (retained in the register with their reasons)");
        return Build(latest, omitted);
    }

    /// <summary>Rejected, duplicate, conflicting, stale and cancelled rows with their diagnostics and original values, for correction and resubmission.</summary>
    public static string Rejections(AccountActivityStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var byRow = stage.Diagnostics.Where(d => d.RowNumber is not null).ToLookup(d => d.RowNumber!.Value);
        var builder = new StringBuilder();
        builder.Append(string.Join(',', new[] { "row_number", "disposition", "classification", "codes", "messages" }
            .Concat(stage.SourceHeaders).Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        foreach (var row in stage.Rows.Where(r => r.IsExcluded))
        {
            var diagnostics = byRow[row.RowNumber].ToArray();
            var cells = new[]
            {
                row.RowNumber.ToString(CultureInfo.InvariantCulture), row.Disposition.ToString(), row.Classification?.ToString() ?? string.Empty,
                string.Join(" | ", diagnostics.Select(d => d.Code)), string.Join(" | ", diagnostics.Select(d => d.Message))
            }.Concat(row.SourceValues);
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        return builder.ToString();
    }

    private static HoldingsExportResult Build(IEnumerable<StagedActivityRow> rows, IReadOnlyList<string> omitted)
    {
        static string N(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        static string D(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        var ordered = rows.OrderBy(r => r.TradeDate).ThenBy(r => r.SourceTransactionId, StringComparer.Ordinal).ToArray();
        var builder = new StringBuilder();
        var present = ordered.SelectMany(r => r.JournalPreview?.Components ?? []).Select(c => c.ComponentId).ToHashSet();
        var fields = AccountActivitySchema.ComponentFields.Where(pair => present.Contains(pair.Value)).ToArray();
        var splits = ordered.Any(r => r.SplitFrom is not null);
        builder.Append(string.Join(',', AccountActivitySchema.CanonicalColumns.Concat(fields.Select(pair => pair.Key))
            .Concat(splits ? AccountActivitySchema.SplitFields : []))).Append('\n');
        foreach (var r in ordered)
        {
            string[] cells =
            [
                AccountActivitySchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), AccountActivitySchema.Code(r.ActivityType!.Value),
                r.AccountId!, D(r.TradeDate), D(r.SettlementDate), r.InstrumentIdType ?? string.Empty, r.InstrumentId ?? string.Empty,
                N(r.Quantity), N(r.Price), N(r.GrossAmount), N(r.Fees), N(r.NetCashAmount), r.Currency!, r.SourceTransactionId!,
                r.SourceRevision.ToString(CultureInfo.InvariantCulture),
                .. fields.Select(pair => N(r.JournalPreview?.Components.FirstOrDefault(c => c.ComponentId == pair.Value)?.Amount)),
                .. splits ? new[] { N(r.SplitFrom), N(r.SplitTo) } : []
            ];
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        var csv = builder.ToString();
        return new HoldingsExportResult(AccountActivitySchema.SchemaId, AccountActivitySchema.SchemaVersion, csv,
            Sha256Digest.ComputeUtf8(csv), ordered.Length, omitted);
    }
}
