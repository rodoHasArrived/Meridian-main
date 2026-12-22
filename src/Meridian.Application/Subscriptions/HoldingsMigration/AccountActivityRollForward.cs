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
        HoldingsMigrationStage closing, ActivityCashDateBasis cashDateBasis)
    {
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
            "Instruments are matched by identifier type, identifier and currency; no cross-identifier crosswalk is applied.",
            "A position absent from a complete (Ready) snapshot is flat. A cash currency absent from a snapshot is unknown, not zero.",
            "Cost basis and market value are not rolled forward: lot relief and valuation are outside this contract."
        };

        var positionRows = activity.Where(r => r.PositionDelta is not null).ToArray();
        var windowPositions = positionRows.Where(r => InWindow(r.TradeDate)).ToArray();
        var openingQuantities = opening.ControlTotals.Instruments.ToDictionary(i => i.InstrumentKey, i => i.Quantity, StringComparer.Ordinal);
        var closingQuantities = closing.ControlTotals.Instruments.ToDictionary(i => i.InstrumentKey, i => i.Quantity, StringComparer.Ordinal);
        var deltas = windowPositions.GroupBy(AccountActivityStager.InstrumentKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.PositionDelta!.Value), StringComparer.Ordinal);
        var instruments = openingQuantities.Keys.Union(closingQuantities.Keys, StringComparer.Ordinal).Union(deltas.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key =>
            {
                var start = openingQuantities.GetValueOrDefault(key);
                var delta = deltas.GetValueOrDefault(key);
                var actual = closingQuantities.GetValueOrDefault(key);
                var expected = start + delta;
                return new RollForwardInstrumentLine(key, start, delta, expected, actual, actual - expected,
                    actual == expected ? RollForwardLineStatus.Matched : RollForwardLineStatus.Break);
            }).ToArray();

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
        var lines = instruments.Select(i => i.Status).Concat(cash.Select(c => c.Status)).ToArray();
        var status = lines.Contains(RollForwardLineStatus.Break) ? HoldingsReconciliationStatus.Breaks
            : lines.Contains(RollForwardLineStatus.NotComparable) ? HoldingsReconciliationStatus.NotComparable
            : HoldingsReconciliationStatus.Reconciled;
        return new AccountActivityRollForwardReport(
            HoldingsReconciler.FromStage(opening).Label, activityLabel, HoldingsReconciler.FromStage(closing).Label,
            opening.AccountId!, open, close, cashDateBasis, status, inWindow, outside, instruments, cash, notes, HistoryClaim);
    }
}

/// <summary>Writes the canonical v1 activity CSV (inflow-positive net cash, unsigned quantities) with an explicit loss report.</summary>
public static class AccountActivityCsvWriter
{
    public static HoldingsExportResult FromStage(AccountActivityStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var omitted = new List<string>();
        var excluded = stage.Rows.Count(r => r.Disposition is ActivityRowDisposition.Rejected or ActivityRowDisposition.Duplicate
            || r.Classification is ActivityRegisterClassification.Conflict or ActivityRegisterClassification.Stale);
        if (excluded > 0)
            omitted.Add($"{excluded} rejected, duplicate, conflicting or stale source rows (export them with the rejection report)");
        var superseded = stage.Rows.Count(r => r.Disposition == ActivityRowDisposition.Superseded);
        if (superseded > 0)
            omitted.Add($"{superseded} superseded earlier revisions (retained in the stage evidence)");
        if (stage.UnmappedColumns.Count > 0)
            omitted.Add($"unmapped source columns: {string.Join(", ", stage.UnmappedColumns)}");
        return Build(stage.Rows.Where(r => r.Disposition == ActivityRowDisposition.Accepted
            && r.Classification is not (ActivityRegisterClassification.Conflict or ActivityRegisterClassification.Stale)), omitted);
    }

    /// <summary>The latest retained revision of every transaction; earlier revisions stay in the register.</summary>
    public static HoldingsExportResult FromRegister(AccountActivityRegisterSnapshot register)
    {
        ArgumentNullException.ThrowIfNull(register);
        var latest = register.Latest().Values.Select(e => e.Row).ToArray();
        var earlier = register.Entries.Count - latest.Length;
        var omitted = new List<string> { "source provenance (stage, profile revision and source file hash per observation; retained in the register)" };
        if (earlier > 0)
            omitted.Add($"{earlier} earlier revisions of corrected transactions (retained in the register)");
        return Build(latest, omitted);
    }

    /// <summary>Rejected, duplicate, conflicting and stale rows with their diagnostics and original values, for correction and resubmission.</summary>
    public static string Rejections(AccountActivityStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var byRow = stage.Diagnostics.Where(d => d.RowNumber is not null).ToLookup(d => d.RowNumber!.Value);
        var builder = new StringBuilder();
        builder.Append(string.Join(',', new[] { "row_number", "disposition", "classification", "codes", "messages" }
            .Concat(stage.SourceHeaders).Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        foreach (var row in stage.Rows.Where(r => r.Disposition is ActivityRowDisposition.Rejected or ActivityRowDisposition.Duplicate
                     || r.Classification is ActivityRegisterClassification.Conflict or ActivityRegisterClassification.Stale))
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
        builder.Append(string.Join(',', AccountActivitySchema.CanonicalColumns.Concat(fields.Select(pair => pair.Key)))).Append('\n');
        foreach (var r in ordered)
        {
            string[] cells =
            [
                AccountActivitySchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), AccountActivitySchema.Code(r.ActivityType!.Value),
                r.AccountId!, D(r.TradeDate), D(r.SettlementDate), r.InstrumentIdType ?? string.Empty, r.InstrumentId ?? string.Empty,
                N(r.Quantity), N(r.Price), N(r.GrossAmount), N(r.Fees), N(r.NetCashAmount), r.Currency!, r.SourceTransactionId!,
                r.SourceRevision.ToString(CultureInfo.InvariantCulture),
                .. fields.Select(pair => N(r.JournalPreview?.Components.FirstOrDefault(c => c.ComponentId == pair.Value)?.Amount))
            ];
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        var csv = builder.ToString();
        return new HoldingsExportResult(AccountActivitySchema.SchemaId, AccountActivitySchema.SchemaVersion, csv,
            Sha256Digest.ComputeUtf8(csv), ordered.Length, omitted);
    }
}
