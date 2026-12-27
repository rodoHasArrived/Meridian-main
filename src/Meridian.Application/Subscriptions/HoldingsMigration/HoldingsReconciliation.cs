using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Core.Subscriptions.Models;
using Meridian.Storage.Export;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>One side of a holdings comparison: a staged file or a retained account-import snapshot.</summary>
public sealed record HoldingsReconciliationSide(string Label, string? AccountId, DateOnly? AsOfDate, HoldingsControlTotals Totals);

/// <summary>
/// Compares holdings control totals instrument-by-instrument and currency-by-currency, at zero
/// tolerance and in native currency. Breaks are reported, never adjusted.
/// </summary>
public static class HoldingsReconciler
{
    public static HoldingsReconciliationReport Reconcile(HoldingsReconciliationSide source, HoldingsReconciliationSide destination, ExchangeIdentityMap? identities = null)
    {
        identities ??= ExchangeIdentityMap.SourceOnly;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var notes = new List<string>(identities.Notes())
        {
            "Market values are observations and are compared only when both sides state every position's value; they do not affect the status."
        };
        var datesComparable = source.AsOfDate is not null && source.AsOfDate == destination.AsOfDate;
        if (!datesComparable)
            notes.Add($"As-of dates differ ({Format(source.AsOfDate)} vs {Format(destination.AsOfDate)}); holdings observed on different dates are not comparable.");
        if (!string.Equals(source.AccountId, destination.AccountId, StringComparison.Ordinal))
            notes.Add($"External account ids differ ('{source.AccountId}' vs '{destination.AccountId}'); confirm both denote the same account.");

        var sourceInstruments = ExchangePosition.Group(source.Totals, identities, source.AsOfDate ?? default);
        var destinationInstruments = ExchangePosition.Group(destination.Totals, identities, destination.AsOfDate ?? default);
        var quantityBreaks = new List<HoldingsQuantityBreak>();
        var matched = 0;
        foreach (var key in sourceInstruments.Keys.Union(destinationInstruments.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var left = sourceInstruments.GetValueOrDefault(key);
            var right = destinationInstruments.GetValueOrDefault(key);
            var repeated = ExchangePosition.RepeatNote(("source", left), ("destination", right));
            if (repeated is null && left is not null && right is not null && left.Quantity == right.Quantity)
            {
                matched++;
                continue;
            }
            quantityBreaks.Add(new HoldingsQuantityBreak(key, left?.Quantity, right?.Quantity,
                repeated is null && left is not null && right is not null ? right.Quantity - left.Quantity : null)
            {
                Note = repeated,
                SourceKeys = !identities.UsesSecurityMaster ? null : (left?.SourceKeys ?? []).Concat(right?.SourceKeys ?? [])
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            });
        }

        var monetary = new List<HoldingsMonetaryBreak>();
        var unverified = false;
        var sourceCurrencies = source.Totals.Currencies.ToDictionary(c => c.Currency, StringComparer.Ordinal);
        var destinationCurrencies = destination.Totals.Currencies.ToDictionary(c => c.Currency, StringComparer.Ordinal);
        foreach (var currency in sourceCurrencies.Keys.Union(destinationCurrencies.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var left = sourceCurrencies.GetValueOrDefault(currency);
            var right = destinationCurrencies.GetValueOrDefault(currency);
            var leftCash = left?.CashBalance;
            var rightCash = right?.CashBalance;
            if (leftCash is not null || rightCash is not null)
            {
                if (leftCash is null || rightCash is null)
                    monetary.Add(new(currency, "Cash", leftCash, rightCash, null,
                        $"The {currency} cash balance is stated on only one side; a missing balance is not treated as zero."));
                else if (leftCash != rightCash)
                    monetary.Add(new(currency, "Cash", leftCash, rightCash, rightCash - leftCash, $"{currency} cash balances differ."));
            }

            var leftPositions = left?.PositionRecords ?? 0;
            var rightPositions = right?.PositionRecords ?? 0;
            if (leftPositions + rightPositions > 0)
            {
                var leftUnknown = left?.UnknownCostBasisCount ?? 0;
                var rightUnknown = right?.UnknownCostBasisCount ?? 0;
                if (leftUnknown > 0 || rightUnknown > 0)
                {
                    unverified = true;
                    monetary.Add(new(currency, "CostBasis", null, null, null,
                        $"Unverified: {leftUnknown} source and {rightUnknown} destination {currency} positions lack cost basis; known totals are not compared."));
                }
                else if ((left?.KnownCostBasisTotal ?? 0m) != (right?.KnownCostBasisTotal ?? 0m))
                {
                    var l = left?.KnownCostBasisTotal ?? 0m;
                    var r = right?.KnownCostBasisTotal ?? 0m;
                    monetary.Add(new(currency, "CostBasis", l, r, r - l, $"{currency} cost-basis totals differ."));
                }

                if ((left?.UnknownMarketValueCount ?? 0) == 0 && (right?.UnknownMarketValueCount ?? 0) == 0 &&
                    (left?.KnownMarketValueTotal ?? 0m) != (right?.KnownMarketValueTotal ?? 0m))
                {
                    var l = left?.KnownMarketValueTotal ?? 0m;
                    var r = right?.KnownMarketValueTotal ?? 0m;
                    notes.Add($"{currency} market values differ by {(r - l).ToString(CultureInfo.InvariantCulture)} (observation only).");
                }
            }
        }

        var countsMatch = source.Totals.PositionRecords == destination.Totals.PositionRecords
            && source.Totals.CashRecords == destination.Totals.CashRecords;
        unverified |= quantityBreaks.Any(b => b.Note is not null);
        var hasBreaks = quantityBreaks.Any(b => b.Note is null) || monetary.Any(m => m.Measure != "CostBasis" || m.Difference is not null);
        if (countsMatch && hasBreaks)
            notes.Add("Record counts match but values differ; matching counts are not evidence of a complete migration.");
        var status = !datesComparable ? HoldingsReconciliationStatus.NotComparable
            : hasBreaks ? HoldingsReconciliationStatus.Breaks
            : unverified ? HoldingsReconciliationStatus.NotComparable
            : HoldingsReconciliationStatus.Reconciled;
        return new HoldingsReconciliationReport(source.Label, destination.Label, source.AsOfDate, destination.AsOfDate,
            status, countsMatch, matched, quantityBreaks, monetary, notes)
        {
            IdentityBasis = identities.Basis,
            Identities = identities.Lines
        };
    }

    /// <summary>Control totals of an account-import snapshot (broker or file), ticker-keyed in native currency.</summary>
    public static HoldingsReconciliationSide FromSnapshot(string label, PortfolioSummary snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var rows = snapshot.Positions.Select((p, i) => new StagedHoldingRow(i + 1, HoldingsRowDisposition.Accepted,
                HoldingsRecordType.Position, snapshot.AccountId, null, "TICKER", p.Symbol.Trim().ToUpperInvariant(),
                p.AssetClass?.ToLowerInvariant(), p.Quantity, p.Currency.ToUpperInvariant(), p.AverageCost, p.MarketValue, null, null, []))
            .ToList();
        if (snapshot.CashBalance is { } cash)
            rows.Add(new StagedHoldingRow(rows.Count + 1, HoldingsRowDisposition.Accepted, HoldingsRecordType.Cash, snapshot.AccountId,
                null, null, null, null, null, snapshot.Currency.ToUpperInvariant(), null, null, cash, null, []));
        return new HoldingsReconciliationSide(label, snapshot.AccountId, DateOnly.FromDateTime(snapshot.RetrievedAt.UtcDateTime),
            HoldingsSnapshotStager.ComputeControlTotals(rows));
    }

    public static HoldingsReconciliationSide FromStage(HoldingsMigrationStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return new HoldingsReconciliationSide($"stage:{stage.StageId} ({stage.SourceSystem}/{stage.SourceFileName})",
            stage.AccountId, stage.AsOfDate, stage.ControlTotals);
    }

    private static string Format(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";
}

/// <summary>Writes the canonical v1 holdings CSV with an explicit report of fields it cannot carry.</summary>
public static class HoldingsSnapshotCsvWriter
{
    public static HoldingsExportResult FromSnapshot(PortfolioSummary snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var asOf = DateOnly.FromDateTime(snapshot.RetrievedAt.UtcDateTime);
        var omitted = new List<string>();
        if (snapshot.TotalValue is not null)
            omitted.Add("account.totalValue (derived broker metric)");
        if (snapshot.BuyingPower is not null)
            omitted.Add("account.buyingPower (broker margin metric)");
        if (snapshot.Positions.Any(p => p.UnrealizedPnL is not null))
            omitted.Add("position.unrealizedPnL (derived from cost and market value)");
        if (snapshot.Positions.Any(p => !string.IsNullOrWhiteSpace(p.Exchange)))
            omitted.Add("position.exchange (listing venue)");
        var rows = snapshot.Positions
            .OrderBy(p => p.Symbol, StringComparer.Ordinal)
            .Select(p => Row("position", snapshot.AccountId, asOf, "TICKER", p.Symbol.Trim().ToUpperInvariant(), p.AssetClass,
                p.Quantity, p.Currency, p.AverageCost, p.MarketValue, null, null))
            .ToList();
        if (snapshot.CashBalance is { } cash)
            rows.Add(Row("cash", snapshot.AccountId, asOf, null, null, null, null, snapshot.Currency, null, null, cash, null));
        return Build(rows, omitted);
    }

    public static HoldingsExportResult FromStage(HoldingsMigrationStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var omitted = new List<string>();
        var excluded = stage.Rows.Count(r => r.Disposition != HoldingsRowDisposition.Accepted);
        if (excluded > 0)
            omitted.Add($"{excluded} rejected or duplicate source rows (export them with the rejection report)");
        if (stage.UnmappedColumns.Count > 0)
            omitted.Add($"unmapped source columns: {string.Join(", ", stage.UnmappedColumns)}");
        var rows = stage.Rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted)
            .OrderBy(r => r.RecordType).ThenBy(r => r.InstrumentId, StringComparer.Ordinal).ThenBy(r => r.Currency, StringComparer.Ordinal)
            .Select(r => r.RecordType == HoldingsRecordType.Cash
                ? Row("cash", r.AccountId!, r.AsOfDate!.Value, null, null, null, null, r.Currency!, null, null, r.Amount, r.SourceRecordId)
                : Row("position", r.AccountId!, r.AsOfDate!.Value, r.InstrumentIdType, r.InstrumentId, r.AssetClass,
                    r.Quantity, r.Currency!, r.CostBasisPerUnit, r.MarketValue, null, r.SourceRecordId))
            .ToList();
        return Build(rows, omitted);
    }

    /// <summary>Rejected and duplicate rows with their diagnostics and original values, for correction and resubmission.</summary>
    public static string Rejections(HoldingsMigrationStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var builder = new StringBuilder();
        builder.Append(string.Join(',', new[] { "row_number", "disposition", "codes", "messages" }
            .Concat(stage.SourceHeaders).Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        foreach (var row in stage.Rows.Where(r => r.Disposition != HoldingsRowDisposition.Accepted))
        {
            var diagnostics = stage.Diagnostics.Where(d => d.RowNumber == row.RowNumber && d.Severity == HoldingsDiagnosticSeverity.Blocking).ToArray();
            var cells = new[]
            {
                row.RowNumber.ToString(CultureInfo.InvariantCulture),
                row.Disposition.ToString(),
                string.Join(" | ", diagnostics.Select(d => d.Code)),
                string.Join(" | ", diagnostics.Select(d => d.Message))
            }.Concat(row.SourceValues);
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        return builder.ToString();
    }

    private static string[] Row(string type, string accountId, DateOnly asOf, string? idType, string? id, string? assetClass,
        decimal? quantity, string currency, decimal? cost, decimal? marketValue, decimal? amount, string? sourceRecordId)
        =>
        [
            HoldingsSnapshotSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), type, accountId,
            asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), idType ?? string.Empty, id ?? string.Empty,
            assetClass ?? string.Empty, Number(quantity), currency.ToUpperInvariant(), Number(cost), Number(marketValue), Number(amount),
            sourceRecordId ?? string.Empty
        ];

    private static string Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static HoldingsExportResult Build(IReadOnlyList<string[]> rows, IReadOnlyList<string> omitted)
    {
        var builder = new StringBuilder();
        builder.Append(string.Join(',', HoldingsSnapshotSchema.CanonicalColumns)).Append('\n');
        foreach (var row in rows)
            builder.Append(string.Join(',', row.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        var csv = builder.ToString();
        return new HoldingsExportResult(HoldingsSnapshotSchema.SchemaId, HoldingsSnapshotSchema.SchemaVersion, csv,
            Sha256Digest.ComputeUtf8(csv), rows.Count, omitted);
    }
}
