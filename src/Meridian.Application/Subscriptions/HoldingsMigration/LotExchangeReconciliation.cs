using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Export;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Compares open lots with a holdings snapshot, and with the open lots of another system. Units agree
/// exactly or not at all; costs agree exactly, or within the rounding of a cost the source stated per
/// unit. Differences are reported and never adjusted.
/// </summary>
public static class LotReconciler
{
    public static LotTieOutReport TieOut(LotExchangeStage lots, HoldingsMigrationStage holdings, ExchangeIdentityMap? identities = null)
    {
        ArgumentNullException.ThrowIfNull(lots);
        ArgumentNullException.ThrowIfNull(holdings);
        identities ??= ExchangeIdentityMap.SourceOnly;
        var date = RequireReady(lots, "lot stage");
        if (holdings.Status != HoldingsStageStatus.Ready || holdings.AccountId is null || holdings.AsOfDate is null)
            throw new ArgumentException("The holdings stage must be Ready with one account and as-of date; a tie-out needs complete populations.");
        if (holdings.AccountId != lots.AccountId)
            throw new ArgumentException($"The lots ('{lots.AccountId}') and the holdings ('{holdings.AccountId}') describe different external accounts.");
        if (holdings.AsOfDate != date)
            throw new ArgumentException($"The lots are stated for {date:yyyy-MM-dd} and the holdings for {holdings.AsOfDate:yyyy-MM-dd}; only the same date can be tied out.");

        var byInstrument = lots.AcceptedLots.GroupBy(l => identities.Key(l.InstrumentIdType, l.InstrumentId, l.Currency, date), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var positions = holdings.Rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted && r.RecordType == HoldingsRecordType.Position)
            .GroupBy(r => identities.Key(r.InstrumentIdType, r.InstrumentId, r.Currency, date), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var lines = byInstrument.Keys.Union(positions.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(key =>
        {
            var held = byInstrument.GetValueOrDefault(key) ?? [];
            var stated = positions.GetValueOrDefault(key) ?? [];
            var lotSide = Side(held);
            var holdingSide = stated.Length == 0 ? null
                : new ExchangePosition(stated.Sum(r => r.Quantity!.Value), stated.Select(HoldingsSnapshotStager.InstrumentKey).Order(StringComparer.Ordinal).ToArray());
            var (lotQuantity, holdingQuantity) = (lotSide?.Quantity ?? 0m, holdingSide?.Quantity ?? 0m);
            LotTieOutLine Line(decimal? difference, RollForwardLineStatus quantityStatus, decimal? lotCost, decimal? holdingCost, decimal? costDifference,
                RollForwardLineStatus costStatus, string? note)
                => new(key, held.Length, lotQuantity, holdingQuantity, difference, quantityStatus, lotCost, holdingCost, costDifference, costStatus,
                    held.Count(l => l.AcquisitionDate is null), note)
                { SourceKeys = SourceKeys(identities, lotSide, holdingSide) };

            if (ExchangePosition.RepeatNote(("lot file", lotSide), ("holdings snapshot", holdingSide)) is { } repeated)
                return Line(null, RollForwardLineStatus.NotComparable, null, null, null, RollForwardLineStatus.NotComparable, repeated);
            var difference = holdingQuantity - lotQuantity;
            if (difference != 0m)
                return Line(difference, RollForwardLineStatus.Break, null, null, null, RollForwardLineStatus.NotComparable,
                    held.Length == 0 ? "The holdings state this position, but the file has no lot for it."
                    : stated.Length == 0 ? "The file has open lots, but the holdings do not state this position."
                    : "The open lots do not add up to the position, so their costs are not compared.");
            if (held.Length == 0 || stated.Length == 0)
                return Line(0m, RollForwardLineStatus.Matched, null, null, null,
                    held.Length == 0 ? RollForwardLineStatus.Matched : RollForwardLineStatus.NotComparable,
                    held.Length == 0 ? null : "Long and short lots offset each other, and the holdings state no position to compare their costs with.");
            if (held.Any(l => l.Quantity > 0m) && held.Any(l => l.Quantity < 0m))
                return Line(0m, RollForwardLineStatus.Matched, null, null, null, RollForwardLineStatus.NotComparable,
                    "The instrument has long and short lots at once; one net cost does not describe both.");
            var lotCost = Total(held);
            LotCost? holdingCost = stated[0].CostBasisPerUnit is { } unit ? LotCost.OfUnits(holdingQuantity, unit) : null;
            if (lotCost is null || holdingCost is null)
                return Line(0m, RollForwardLineStatus.Matched, lotCost?.Amount, holdingCost?.Amount, null, RollForwardLineStatus.NotComparable,
                    lotCost is null ? $"{held.Count(l => LotCost.Of(l) is null)} of {held.Length} lots state no cost." : "The holdings state no cost for this position.");
            var (status, note) = CompareCost(lotCost.Value, holdingCost.Value);
            return Line(0m, RollForwardLineStatus.Matched, lotCost.Value.Amount, holdingCost.Value.Amount, holdingCost.Value.Amount - lotCost.Value.Amount, status, note);
        }).ToArray();

        var notes = new List<string>
        {
            "Tied-out lots add up to the stated position on one date. That does not show that their acquisition dates or costs are correct, or that every closed lot was closed properly.",
            CostRule
        };
        notes.AddRange(identities.Notes());
        if (lines.Sum(l => l.UnknownDateLots) is > 0 and var unknown)
            notes.Add($"{unknown} lots have no acquisition date. They count in the totals, but nothing about their holding period can be concluded.");
        return new LotTieOutReport(Label(lots), HoldingsReconciler.FromStage(holdings).Label, lots.AccountId!, date,
            Overall(lines.SelectMany(l => new[] { l.QuantityStatus, l.CostStatus })), lines, notes, identities.Basis, identities.Lines)
        {
            LotStageId = lots.StageId,
            HoldingsStageId = holdings.StageId
        };
    }

    public static LotComparisonReport Compare(LotExchangeStage source, LotExchangeStage destination, LotMatchBasis basis, ExchangeIdentityMap? identities = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!Enum.IsDefined(basis))
            throw new ArgumentException("State how lots are paired (LotId or AcquisitionDate); it is never assumed.");
        identities ??= ExchangeIdentityMap.SourceOnly;
        var date = RequireReady(source, "source lot stage");
        if (RequireReady(destination, "destination lot stage") != date)
            throw new ArgumentException($"The lots are stated for {date:yyyy-MM-dd} and {destination.AsOfDate:yyyy-MM-dd}; only the same date can be compared.");
        if (basis == LotMatchBasis.LotId && source.AcceptedLots.Concat(destination.AcceptedLots).Count(l => l.LotId is null) is > 0 and var unnamed)
            throw new ArgumentException($"{unnamed} lots have no lot id. Compare by acquisition date instead.");

        Dictionary<(string Instrument, string Lot), StagedLot[]> Group(LotExchangeStage stage)
            => stage.AcceptedLots.GroupBy(l => (identities.Key(l.InstrumentIdType, l.InstrumentId, l.Currency, date), LotKey(l, basis)))
                .ToDictionary(g => g.Key, g => g.ToArray());
        // A security one file lists under two identifiers may be held twice or listed twice; summing it would hide which.
        Dictionary<string, ExchangePosition?> Instruments(LotExchangeStage stage)
            => stage.AcceptedLots.GroupBy(l => identities.Key(l.InstrumentIdType, l.InstrumentId, l.Currency, date), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => Side(g.ToArray()), StringComparer.Ordinal);
        var (sourceInstruments, destinationInstruments) = (Instruments(source), Instruments(destination));
        var left = Group(source);
        var right = Group(destination);
        var lines = left.Keys.Union(right.Keys).OrderBy(k => k.Item1, StringComparer.Ordinal).ThenBy(k => k.Item2, StringComparer.Ordinal).Select(key =>
        {
            var from = left.GetValueOrDefault(key) ?? [];
            var to = right.GetValueOrDefault(key) ?? [];
            var (fromSide, toSide) = (Side(from), Side(to));
            var (fromCost, toCost) = (Total(from), Total(to));
            LotComparisonLine Line(RollForwardLineStatus status, string? note, bool differences = true)
                => new(key.Item1, key.Item2, from.Length, to.Length, fromSide?.Quantity, toSide?.Quantity,
                    differences ? toSide?.Quantity - fromSide?.Quantity : null, fromCost?.Amount, toCost?.Amount,
                    differences ? toCost?.Amount - fromCost?.Amount : null, status, note)
                { SourceKeys = SourceKeys(identities, fromSide, toSide) };

            if (basis == LotMatchBasis.AcquisitionDate && ExchangePosition.RepeatNote(("source", sourceInstruments.GetValueOrDefault(key.Item1)), ("destination", destinationInstruments.GetValueOrDefault(key.Item1))) is { } repeated)
                return Line(RollForwardLineStatus.NotComparable, repeated, differences: false);
            if (from.Length == 0 || to.Length == 0)
                return Line(RollForwardLineStatus.Break, from.Length == 0 ? "Only the destination lists this." : "Only the source lists this.");
            if (basis == LotMatchBasis.LotId && (from.Length > 1 || to.Length > 1))
                return Line(RollForwardLineStatus.NotComparable, "One file lists this lot id under two identifiers of the same security.", differences: false);
            var problems = new List<string>();
            if (fromSide!.Quantity != toSide!.Quantity)
                problems.Add("Open units differ.");
            if (!Dates(from, l => l.AcquisitionDate).SequenceEqual(Dates(to, l => l.AcquisitionDate)))
                problems.Add($"Acquired {Describe(from, l => l.AcquisitionDate)} in the source and {Describe(to, l => l.AcquisitionDate)} in the destination.");
            else if (!Dates(from, l => l.EffectiveHoldingStart).SequenceEqual(Dates(to, l => l.EffectiveHoldingStart)))
                problems.Add($"The holding period starts {Describe(from, l => l.EffectiveHoldingStart)} in the source and {Describe(to, l => l.EffectiveHoldingStart)} in the destination.");
            string? costNote = null, coarse = null;
            if (fromCost is { } a && toCost is { } b)
            {
                var (status, note) = CompareCost(a, b);
                if (status == RollForwardLineStatus.Break)
                    problems.Add(note!);
                else if (status == RollForwardLineStatus.NotComparable)
                    coarse = note;
                else
                    costNote = note;
            }
            if (problems.Count > 0)
                return Line(RollForwardLineStatus.Break, string.Join(" ", problems));
            if (from.Concat(to).Any(l => l.AcquisitionDate is null))
                return Line(RollForwardLineStatus.NotComparable, "Units agree, but an acquisition date is not stated.");
            if (fromCost is null || toCost is null)
                return Line(RollForwardLineStatus.NotComparable, $"Units and dates agree, but the {(fromCost is null && toCost is null ? "files do" : fromCost is null ? "source does" : "destination does")} not state every cost.");
            return coarse is null ? Line(RollForwardLineStatus.Matched, costNote) : Line(RollForwardLineStatus.NotComparable, coarse);
        }).ToArray();

        var notes = new List<string>
        {
            basis == LotMatchBasis.LotId
                ? "Lots are paired by lot id within one instrument and currency."
                : "Lots with the same acquisition date and holding-period start are compared together, so this cannot tell apart two such lots whose differences cancel.",
            CostRule
        };
        notes.AddRange(identities.Notes());
        if (source.AccountId != destination.AccountId)
            notes.Add($"External account ids differ ('{source.AccountId}' and '{destination.AccountId}'); confirm both denote the same account.");
        return new LotComparisonReport(Label(source), Label(destination), date, basis, Overall(lines.Select(l => l.Status)),
            lines.Count(l => l.Status == RollForwardLineStatus.Matched), lines, notes, identities.Basis, identities.Lines)
        {
            SourceStageId = source.StageId,
            DestinationStageId = destination.StageId
        };
    }

    private const string CostRule =
        "Units must agree exactly. Costs must too, except that a cost stated per unit may differ by half its last decimal on every unit; such a difference is shown.";

    private static DateOnly RequireReady(LotExchangeStage stage, string name)
        => stage is { Status: HoldingsStageStatus.Ready, AccountId: not null, AsOfDate: { } date } ? date
            : throw new ArgumentException($"The {name} must be Ready with one account and as-of date; correct the file and restage.");

    private static string Label(LotExchangeStage stage) => $"lots:{stage.StageId} ({stage.SourceSystem}/{stage.SourceFileName})";

    private static string LotKey(StagedLot lot, LotMatchBasis basis)
        => basis == LotMatchBasis.LotId ? lot.LotId!
            : $"{lot.AcquisitionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "date unknown"}{(lot.HoldingPeriodStart is { } start && start != lot.AcquisitionDate ? $", held from {start:yyyy-MM-dd}" : string.Empty)}{(lot.Quantity < 0m ? " (short)" : string.Empty)}";

    private static ExchangePosition? Side(IReadOnlyCollection<StagedLot> lots)
        => lots.Count == 0 ? null : new ExchangePosition(lots.Sum(l => l.Quantity!.Value),
            lots.Select(l => l.InstrumentKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

    private static IReadOnlyList<string>? SourceKeys(ExchangeIdentityMap identities, params ExchangePosition?[] sides)
        => !identities.UsesSecurityMaster ? null : sides.OfType<ExchangePosition>().SelectMany(s => s.SourceKeys)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The cost of all lots, or null when any one of them is unknown: a partial total is not the cost.</summary>
    private static LotCost? Total(IReadOnlyCollection<StagedLot> lots)
    {
        var costs = lots.Select(LotCost.Of).ToArray();
        return costs.Length == 0 || costs.Any(c => c is null) ? null : new LotCost(costs.Sum(c => c!.Value.Amount), costs.Sum(c => c!.Value.Room));
    }

    private static (RollForwardLineStatus Status, string? Note) CompareCost(LotCost left, LotCost right)
    {
        var difference = Math.Abs(left.Amount - right.Amount);
        if (difference == 0m)
            return (RollForwardLineStatus.Matched, null);
        var room = left.Room + right.Room;
        // On a very cheap unit the rounding is a large part of the cost, so agreement within it shows nothing.
        return difference <= room
            ? room <= Math.Max(left.Amount, right.Amount) / 100m
                ? (RollForwardLineStatus.Matched, "Costs agree within the rounding of the stated cost per unit.")
                : (RollForwardLineStatus.NotComparable, "The stated cost per unit is rounded too coarsely to confirm this cost.")
            : (RollForwardLineStatus.Break, "Costs differ by more than the rounding of a stated cost per unit.");
    }

    private static DateOnly?[] Dates(IEnumerable<StagedLot> lots, Func<StagedLot, DateOnly?> date) => lots.Select(date).Distinct().Order().ToArray();

    private static string Describe(IEnumerable<StagedLot> lots, Func<StagedLot, DateOnly?> date)
        => string.Join(", ", Dates(lots, date).Select(d => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "on an unknown date"));

    private static HoldingsReconciliationStatus Overall(IEnumerable<RollForwardLineStatus> statuses)
    {
        var all = statuses.ToHashSet();
        return all.Contains(RollForwardLineStatus.Break) ? HoldingsReconciliationStatus.Breaks
            : all.Contains(RollForwardLineStatus.NotComparable) ? HoldingsReconciliationStatus.NotComparable
            : HoldingsReconciliationStatus.Reconciled;
    }
}

/// <summary>Writes the canonical v1 lot CSV with an explicit report of what it leaves out.</summary>
public static class LotExchangeCsvWriter
{
    public static HoldingsExportResult FromStage(LotExchangeStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        // Part of a population, exported, would stage again as a complete one.
        if (stage.Status != HoldingsStageStatus.Ready)
            throw new InvalidOperationException("Only a Ready lot file can be exported. Export its rejected rows, correct them and stage the whole file again.");
        var omitted = new List<string>();
        if (stage.UnmappedColumns.Count > 0)
            omitted.Add($"unmapped source columns: {string.Join(", ", stage.UnmappedColumns)}");
        static string N(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        static string D(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        var builder = new StringBuilder();
        builder.Append(string.Join(',', LotExchangeSchema.CanonicalColumns)).Append('\n');
        var rows = stage.AcceptedLots.OrderBy(l => l.InstrumentKey, StringComparer.Ordinal).ThenBy(l => l.AcquisitionDate)
            .ThenBy(l => l.LotId, StringComparer.Ordinal).ThenBy(l => l.RowNumber).ToArray();
        foreach (var l in rows)
        {
            string[] cells =
            [
                LotExchangeSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), l.AccountId!, D(l.AsOfDate), l.InstrumentIdType!, l.InstrumentId!,
                l.LotId ?? string.Empty, D(l.AcquisitionDate), D(l.HoldingPeriodStart), N(l.Quantity), N(l.CostPerUnit), N(l.CostTotal), l.Currency!
            ];
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        var csv = builder.ToString();
        return new HoldingsExportResult(LotExchangeSchema.SchemaId, LotExchangeSchema.SchemaVersion, csv, Sha256Digest.ComputeUtf8(csv), rows.Length, omitted);
    }

    /// <summary>Rejected and duplicate rows with their diagnostics and original values, for correction and restaging.</summary>
    public static string Rejections(LotExchangeStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var blocking = stage.Diagnostics.Where(d => d.RowNumber is not null && d.Severity == HoldingsDiagnosticSeverity.Blocking).ToLookup(d => d.RowNumber!.Value);
        var builder = new StringBuilder();
        builder.Append(string.Join(',', new[] { "row_number", "disposition", "codes", "messages" }
            .Concat(stage.SourceHeaders).Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        foreach (var row in stage.Rows.Where(r => r.Disposition != HoldingsRowDisposition.Accepted))
        {
            var cells = new[]
            {
                row.RowNumber.ToString(CultureInfo.InvariantCulture), row.Disposition.ToString(),
                string.Join(" | ", blocking[row.RowNumber].Select(d => d.Code)), string.Join(" | ", blocking[row.RowNumber].Select(d => d.Message))
            }.Concat(row.SourceValues);
            builder.Append(string.Join(',', cells.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append('\n');
        }
        return builder.ToString();
    }
}
