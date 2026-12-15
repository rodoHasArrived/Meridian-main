using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Interprets one untrusted holdings file through one profile revision into a read-only stage.
/// Pure and deterministic: identical bytes and profile revision always produce the same rows,
/// diagnostics, control totals and stage hash. Nothing here mutates financial state.
/// </summary>
public static class HoldingsSnapshotStager
{
    public const int MaxSourceBytes = 16 * 1024 * 1024;
    public const int MaxRows = 200_000;
    public const int MaxFieldLength = 256;

    /// <summary>Asset classes the governed opening projector accepts (unit-priced equities).</summary>
    public static readonly IReadOnlySet<string> OpeningEquityAssetClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        AlpacaAssetClassCodes.UsEquity, "equity", "stock", "stocks", "stk", "etf", "etfs"
    };

    public static HoldingsMigrationStage Stage(
        byte[] content, string fileName, HoldingsMigrationProfileRecord profileRecord,
        string tenantId, string companyId, string actor, DateTimeOffset stagedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(profileRecord);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (content.Length > MaxSourceBytes)
            throw new ArgumentException($"Holdings files are limited to {MaxSourceBytes} bytes.");
        var profile = profileRecord.Profile;
        var sourceHash = Sha256Digest.Compute(content);
        var stageHash = Sha256Digest.ComputeUtf8(string.Join('\n', HoldingsSnapshotSchema.SchemaId,
            HoldingsSnapshotSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), sourceHash, profile.ProfileId,
            profileRecord.Revision.ToString(CultureInfo.InvariantCulture), profileRecord.ProfileHash));
        var stageId = Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId + "\n" + stageHash)[..32];
        var safeName = SafeFileName(fileName);

        var diagnostics = new List<HoldingsDiagnostic>();
        var rows = new List<StagedHoldingRow>();
        var headers = new List<string>();
        var unmapped = new List<string>();
        var constants = (profile.Constants ?? new Dictionary<string, string>()).Keys.Order(StringComparer.Ordinal).ToArray();

        HoldingsMigrationStage Finish()
        {
            ApplyDuplicateRules(rows, diagnostics);
            var accepted = rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted).ToArray();
            var accounts = rows.Where(r => r.Disposition != HoldingsRowDisposition.Rejected && r.AccountId is not null)
                .Select(r => r.AccountId!).Distinct(StringComparer.Ordinal).ToArray();
            var dates = rows.Where(r => r.Disposition != HoldingsRowDisposition.Rejected && r.AsOfDate is not null)
                .Select(r => r.AsOfDate!.Value).Distinct().ToArray();
            if (accounts.Length > 1)
                diagnostics.Add(new(null, HoldingsSnapshotSchema.AccountId, "MultipleAccounts", HoldingsDiagnosticSeverity.Blocking,
                    $"The file holds {accounts.Length} external accounts; stage one account per file."));
            if (dates.Length > 1)
                diagnostics.Add(new(null, HoldingsSnapshotSchema.AsOfDate, "MultipleAsOfDates", HoldingsDiagnosticSeverity.Blocking,
                    $"The file holds {dates.Length} as-of dates; a holdings snapshot has exactly one observation date."));
            if (accepted.Length == 0 && !diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking))
                diagnostics.Add(new(null, null, "EmptyPopulation", HoldingsDiagnosticSeverity.Blocking,
                    "The file holds no position or cash rows."));
            var totals = ComputeControlTotals(accepted);
            var status = diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking)
                ? HoldingsStageStatus.Blocked : HoldingsStageStatus.Ready;
            return new HoldingsMigrationStage(
                stageId, stageHash, tenantId, companyId, HoldingsSnapshotSchema.SchemaId, HoldingsSnapshotSchema.SchemaVersion,
                profile.ProfileId, profileRecord.Revision, profileRecord.ProfileHash, profile.SourceSystem,
                safeName, sourceHash, content.Length,
                accounts.Length == 1 ? accounts[0] : null, dates.Length == 1 ? dates[0] : null,
                actor, stagedAtUtc, status, HoldingsSnapshotSchema.HistoryClaim,
                headers, unmapped, constants, rows,
                diagnostics.OrderBy(d => d.RowNumber ?? 0).ThenBy(d => d.Field, StringComparer.Ordinal).ThenBy(d => d.Code, StringComparer.Ordinal).ToArray(),
                totals, OpeningBlockers(status, accepted, totals));
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            diagnostics.Add(new(null, null, "InvalidEncoding", HoldingsDiagnosticSeverity.Blocking, "Holdings files must be UTF-8 text."));
            return Finish();
        }
        if (text.Length > 0 && text[0] == '﻿')
            text = text[1..];

        var lines = text.Split('\n');
        var lineIndex = 0;
        while (lineIndex < lines.Length && string.IsNullOrWhiteSpace(lines[lineIndex]))
            lineIndex++;
        if (lineIndex >= lines.Length)
        {
            diagnostics.Add(new(null, null, "EmptyFile", HoldingsDiagnosticSeverity.Blocking, "The file has no header row."));
            return Finish();
        }

        try
        {
            headers.AddRange(CsvLineSplitter.Split(lines[lineIndex].TrimEnd('\r'), profile.Delimiter).Select(h => h.Trim()));
        }
        catch (FormatException ex)
        {
            diagnostics.Add(new(lineIndex + 1, null, "MalformedHeader", HoldingsDiagnosticSeverity.Blocking, ex.Message));
            return Finish();
        }
        foreach (var duplicate in headers.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            diagnostics.Add(new(lineIndex + 1, duplicate.Key, "DuplicateColumn", HoldingsDiagnosticSeverity.Blocking,
                $"Column '{duplicate.Key}' appears {duplicate.Count()} times; its meaning is ambiguous."));

        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (field, header) in profile.Columns)
        {
            var index = headers.FindIndex(h => string.Equals(h, header.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                diagnostics.Add(new(lineIndex + 1, field, "MissingMappedColumn", HoldingsDiagnosticSeverity.Blocking,
                    $"Profile {profile.ProfileId} revision {profileRecord.Revision} maps '{field}' to column '{header}', which the file does not contain. The source schema no longer matches this profile."));
            else
                indexes[field] = index;
        }
        var mappedHeaders = new HashSet<string>(profile.Columns.Values.Select(v => v.Trim()), StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers.Where(h => !mappedHeaders.Contains(h)))
        {
            unmapped.Add(header);
            diagnostics.Add(new(lineIndex + 1, header, "UnmappedColumn", HoldingsDiagnosticSeverity.Warning,
                $"Column '{header}' is not mapped and is not imported; it is retained only in the source evidence."));
        }
        if (diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking))
            return Finish();

        var dataRows = 0;
        for (var i = lineIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var rowNumber = i + 1;
            if (++dataRows > MaxRows)
            {
                diagnostics.Add(new(rowNumber, null, "RowLimitExceeded", HoldingsDiagnosticSeverity.Blocking,
                    $"Holdings files are limited to {MaxRows} data rows; no rows beyond the limit were interpreted."));
                break;
            }
            IReadOnlyList<string> values;
            try
            {
                values = CsvLineSplitter.Split(line, profile.Delimiter);
            }
            catch (FormatException ex)
            {
                diagnostics.Add(new(rowNumber, null, "MalformedRow", HoldingsDiagnosticSeverity.Blocking, ex.Message));
                rows.Add(RejectedRow(rowNumber, [line.Length > MaxFieldLength * 4 ? line[..(MaxFieldLength * 4)] : line]));
                continue;
            }
            if (values.Count != headers.Count)
            {
                diagnostics.Add(new(rowNumber, null, "FieldCountMismatch", HoldingsDiagnosticSeverity.Blocking,
                    $"Row has {values.Count} fields; the header has {headers.Count}."));
                rows.Add(RejectedRow(rowNumber, values));
                continue;
            }
            rows.Add(InterpretRow(rowNumber, values, indexes, profile, diagnostics));
        }
        return Finish();
    }

    private static StagedHoldingRow RejectedRow(int rowNumber, IReadOnlyList<string> values)
        => new(rowNumber, HoldingsRowDisposition.Rejected, null, null, null, null, null, null, null, null, null, null, null, null, values.ToArray());

    private static StagedHoldingRow InterpretRow(
        int rowNumber, IReadOnlyList<string> values, IReadOnlyDictionary<string, int> indexes,
        HoldingsMigrationProfile profile, List<HoldingsDiagnostic> diagnostics)
    {
        var rowDiagnostics = new List<HoldingsDiagnostic>();
        void Block(string field, string code, string message) =>
            rowDiagnostics.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Blocking, message));
        void Warn(string field, string code, string message) =>
            rowDiagnostics.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Warning, message));

        string? FromColumn(string field)
        {
            if (!indexes.TryGetValue(field, out var index))
                return null;
            var value = values[index].Trim();
            return value.Length == 0 ? null : value;
        }
        string? Raw(string field)
        {
            var value = FromColumn(field);
            if (value is null && profile.Constants is not null && profile.Constants.TryGetValue(field, out var constant))
                value = string.IsNullOrWhiteSpace(constant) ? null : constant.Trim();
            return value;
        }
        string? Text(string field, bool required)
        {
            var value = Raw(field);
            if (value is null)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required.");
                return null;
            }
            if (value.Length > MaxFieldLength)
            {
                Block(field, "FieldTooLong", $"'{field}' exceeds {MaxFieldLength} characters.");
                return null;
            }
            if (LooksLikeFormula(value))
            {
                Block(field, "UntrustedFormulaText", $"'{field}' looks like spreadsheet formula text and is not imported.");
                return null;
            }
            return value;
        }
        decimal? Number(string field, bool required)
        {
            var value = Raw(field);
            if (value is null)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required; a missing value is not treated as zero.");
                return null;
            }
            if (TryParseDecimal(value, profile.DecimalConvention, out var number))
                return number;
            Block(field, "InvalidNumber",
                $"'{field}' value is not a plain {(profile.DecimalConvention == HoldingsDecimalConvention.Point ? "point" : "comma")}-decimal number; grouping separators, currency symbols, percent signs and parentheses are not interpreted.");
            return null;
        }

        var version = FromColumn(HoldingsSnapshotSchema.SchemaVersionField);
        if (version is not null && version != HoldingsSnapshotSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture))
            Block(HoldingsSnapshotSchema.SchemaVersionField, "UnsupportedSchemaVersion",
                $"Row declares {HoldingsSnapshotSchema.SchemaId} version '{version}'; only version {HoldingsSnapshotSchema.SchemaVersion} is supported and other versions are not reinterpreted.");

        HoldingsRecordType? recordType = null;
        var rawType = Text(HoldingsSnapshotSchema.RecordType, required: true);
        if (rawType is not null)
        {
            var mapped = profile.RecordTypeValues is { Count: > 0 }
                ? profile.RecordTypeValues.FirstOrDefault(p => string.Equals(p.Key, rawType, StringComparison.OrdinalIgnoreCase)).Value
                : rawType.ToLowerInvariant();
            recordType = mapped switch
            {
                "position" => HoldingsRecordType.Position,
                "cash" => HoldingsRecordType.Cash,
                _ => null
            };
            if (recordType is null)
                Block(HoldingsSnapshotSchema.RecordType, "UnsupportedRecordType",
                    $"Record type '{rawType}' is not mapped to a position or cash balance.");
        }

        var accountId = Text(HoldingsSnapshotSchema.AccountId, required: true);
        DateOnly? asOf = null;
        var rawDate = Text(HoldingsSnapshotSchema.AsOfDate, required: true);
        if (rawDate is not null)
        {
            if (DateOnly.TryParseExact(rawDate, profile.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                asOf = parsed;
            else
                Block(HoldingsSnapshotSchema.AsOfDate, "InvalidDate", $"'{rawDate}' does not match the profile date format '{profile.DateFormat}'.");
        }
        string? currency = null;
        var rawCurrency = Text(HoldingsSnapshotSchema.Currency, required: true);
        if (rawCurrency is not null)
        {
            var upper = rawCurrency.ToUpperInvariant();
            if (upper.Length == 3 && upper.All(c => c is >= 'A' and <= 'Z'))
                currency = upper;
            else
                Block(HoldingsSnapshotSchema.Currency, "InvalidCurrency", $"'{rawCurrency}' is not an ISO 4217 alphabetic currency code.");
        }
        var sourceRecordId = Text(HoldingsSnapshotSchema.SourceRecordId, required: false);

        string? idType = null, instrumentId = null, assetClass = null;
        decimal? quantity = null, cost = null, marketValue = null, amount = null;
        if (recordType == HoldingsRecordType.Position)
        {
            idType = Text(HoldingsSnapshotSchema.InstrumentIdType, required: true)?.ToUpperInvariant();
            instrumentId = Text(HoldingsSnapshotSchema.InstrumentId, required: true)?.ToUpperInvariant();
            assetClass = Text(HoldingsSnapshotSchema.AssetClass, required: true)?.ToLowerInvariant();
            quantity = Number(HoldingsSnapshotSchema.Quantity, required: true);
            cost = Number(HoldingsSnapshotSchema.CostBasisPerUnit, required: false);
            marketValue = Number(HoldingsSnapshotSchema.MarketValue, required: false);
            if (FromColumn(HoldingsSnapshotSchema.Amount) is not null)
                Block(HoldingsSnapshotSchema.Amount, "FieldNotApplicable", "A position row carries a cash amount; its meaning is ambiguous.");

            var rawSide = Text(HoldingsSnapshotSchema.Side, required: profile.QuantityConvention == HoldingsQuantityConvention.UnsignedWithSide);
            string? side = null;
            if (rawSide is not null)
            {
                side = profile.SideValues is { Count: > 0 }
                    ? profile.SideValues.FirstOrDefault(p => string.Equals(p.Key, rawSide, StringComparison.OrdinalIgnoreCase)).Value
                    : rawSide.ToLowerInvariant();
                if (side is not ("long" or "short"))
                {
                    Block(HoldingsSnapshotSchema.Side, "UnsupportedSide", $"Side '{rawSide}' is not mapped to long or short.");
                    side = null;
                }
            }
            if (quantity is { } q)
            {
                if (profile.QuantityConvention == HoldingsQuantityConvention.UnsignedWithSide)
                {
                    if (q < 0m)
                        Block(HoldingsSnapshotSchema.Quantity, "NegativeUnsignedQuantity",
                            "This profile states quantities are unsigned with a side column, but the quantity is negative.");
                    else if (side == "short")
                        quantity = -q;
                }
                else if (side is not null && ((q < 0m && side == "long") || (q > 0m && side == "short")))
                {
                    Block(HoldingsSnapshotSchema.Side, "QuantitySideConflict", $"Signed quantity {q.ToString(CultureInfo.InvariantCulture)} disagrees with side '{side}'.");
                }
                if (q == 0m)
                    Warn(HoldingsSnapshotSchema.Quantity, "ZeroQuantity", "A flat position is retained with zero quantity.");
            }
            if (cost is < 0m)
                Block(HoldingsSnapshotSchema.CostBasisPerUnit, "InvalidCostBasis", "Cost basis per unit cannot be negative.");
            if (cost is null && !rowDiagnostics.Any(d => d.Field == HoldingsSnapshotSchema.CostBasisPerUnit))
                Warn(HoldingsSnapshotSchema.CostBasisPerUnit, "MissingCostBasis", "Cost basis is unknown; it is retained as missing, not zero.");
        }
        else if (recordType == HoldingsRecordType.Cash)
        {
            amount = Number(HoldingsSnapshotSchema.Amount, required: true);
            foreach (var field in new[] { HoldingsSnapshotSchema.InstrumentId, HoldingsSnapshotSchema.Quantity, HoldingsSnapshotSchema.CostBasisPerUnit, HoldingsSnapshotSchema.MarketValue })
            {
                if (FromColumn(field) is not null)
                    Block(field, "FieldNotApplicable", $"A cash row carries '{field}'; its meaning is ambiguous.");
            }
        }

        diagnostics.AddRange(rowDiagnostics);
        var disposition = rowDiagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking)
            ? HoldingsRowDisposition.Rejected : HoldingsRowDisposition.Accepted;
        return new StagedHoldingRow(rowNumber, disposition, recordType, accountId, asOf, idType, instrumentId, assetClass,
            quantity, currency, cost, marketValue, amount, sourceRecordId, values.ToArray());
    }

    private static void ApplyDuplicateRules(List<StagedHoldingRow> rows, List<HoldingsDiagnostic> diagnostics)
    {
        var duplicateRows = new HashSet<int>();
        void Mark(IEnumerable<IGrouping<string, StagedHoldingRow>> groups, string code, Func<string, int, string> message, string field)
        {
            foreach (var group in groups.Where(g => g.Count() > 1))
            {
                foreach (var row in group)
                {
                    duplicateRows.Add(row.RowNumber);
                    diagnostics.Add(new(row.RowNumber, field, code, HoldingsDiagnosticSeverity.Blocking, message(group.Key, group.Count())));
                }
            }
        }
        var accepted = rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted).ToArray();
        Mark(accepted.Where(r => r.RecordType == HoldingsRecordType.Position).GroupBy(InstrumentKey, StringComparer.Ordinal),
            "DuplicatePositionIdentity",
            (key, count) => $"{count} rows describe position {key}; lot-level or repeated rows are not summed because population completeness would be ambiguous.",
            HoldingsSnapshotSchema.InstrumentId);
        Mark(accepted.Where(r => r.RecordType == HoldingsRecordType.Cash).GroupBy(r => r.Currency!, StringComparer.Ordinal),
            "DuplicateCashBalance",
            (key, count) => $"{count} rows state the {key} cash balance; balances are not summed.",
            HoldingsSnapshotSchema.Currency);
        Mark(accepted.Where(r => r.SourceRecordId is not null).GroupBy(r => r.SourceRecordId!, StringComparer.Ordinal),
            "DuplicateSourceRecordId",
            (key, count) => $"Source record id '{key}' is reused by {count} rows.",
            HoldingsSnapshotSchema.SourceRecordId);
        for (var i = 0; i < rows.Count; i++)
        {
            if (duplicateRows.Contains(rows[i].RowNumber))
                rows[i] = rows[i] with { Disposition = HoldingsRowDisposition.Duplicate };
        }
    }

    public static string InstrumentKey(StagedHoldingRow row) => $"{row.InstrumentIdType}:{row.InstrumentId}:{row.Currency}";

    public static HoldingsControlTotals ComputeControlTotals(IReadOnlyCollection<StagedHoldingRow> accepted)
    {
        var positions = accepted.Where(r => r.RecordType == HoldingsRecordType.Position).ToArray();
        var cash = accepted.Where(r => r.RecordType == HoldingsRecordType.Cash).ToArray();
        var currencies = positions.Select(p => p.Currency!).Concat(cash.Select(c => c.Currency!))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(currency =>
            {
                var cashRows = cash.Where(c => c.Currency == currency).ToArray();
                var held = positions.Where(p => p.Currency == currency).ToArray();
                return new HoldingsCurrencyTotals(
                    currency,
                    cashRows.Length,
                    cashRows.Length == 0 ? null : cashRows.Sum(c => c.Amount!.Value),
                    held.Length,
                    held.Where(p => p.CostBasisPerUnit is not null).Sum(p => p.Quantity!.Value * p.CostBasisPerUnit!.Value),
                    held.Count(p => p.CostBasisPerUnit is null),
                    held.Where(p => p.MarketValue is not null).Sum(p => p.MarketValue!.Value),
                    held.Count(p => p.MarketValue is null));
            }).ToArray();
        var instruments = positions
            .Select(p => new HoldingsInstrumentTotal(InstrumentKey(p), p.InstrumentIdType!, p.InstrumentId!, p.Currency!,
                p.Quantity!.Value, p.CostBasisPerUnit is { } c ? p.Quantity!.Value * c : null, p.MarketValue))
            .OrderBy(i => i.InstrumentKey, StringComparer.Ordinal).ToArray();
        return new HoldingsControlTotals(positions.Length, cash.Length, currencies, instruments);
    }

    private static IReadOnlyList<string> OpeningBlockers(HoldingsStageStatus status, IReadOnlyCollection<StagedHoldingRow> accepted, HoldingsControlTotals totals)
    {
        var blockers = new List<string>();
        if (status == HoldingsStageStatus.Blocked)
            blockers.Add("Resolve every blocking diagnostic; an opening requires the complete account population.");
        var cashCurrencies = totals.Currencies.Where(c => c.CashRecords > 0).Select(c => c.Currency).ToArray();
        if (cashCurrencies.Length == 0)
            blockers.Add("No cash balance was supplied; an opening requires explicit cash evidence (state 0 if the account holds none).");
        else if (cashCurrencies.Length > 1)
            blockers.Add($"Cash is held in {cashCurrencies.Length} currencies ({string.Join(", ", cashCurrencies)}); a single-currency opening needs retained FX evidence, which this import does not infer.");
        foreach (var position in accepted.Where(r => r.RecordType == HoldingsRecordType.Position))
        {
            var key = InstrumentKey(position);
            if (cashCurrencies.Length == 1 && position.Currency != cashCurrencies[0])
                blockers.Add($"Position {key} is in {position.Currency}; the account's book currency is {cashCurrencies[0]} and no FX evidence is retained.");
            if (position.InstrumentIdType != "TICKER")
                blockers.Add($"Position {key} is identified by {position.InstrumentIdType}; opening instruments resolve through Security Master by ticker.");
            if (position.AssetClass is null || !OpeningEquityAssetClasses.Contains(position.AssetClass))
                blockers.Add($"Position {key} has asset class '{position.AssetClass}'; only unit-priced equities open without price-basis and multiplier evidence.");
            if (position.CostBasisPerUnit is null)
                blockers.Add($"Position {key} has no cost basis; missing cost is not treated as zero.");
            else if (position.Quantity != 0m && position.CostBasisPerUnit == 0m)
                blockers.Add($"Position {key} states a zero cost basis for a non-zero quantity.");
        }
        if (totals.PositionRecords == 0 && totals.Currencies.All(c => c.CashBalance is null or 0m))
            blockers.Add("A zero-balance account has no opening journal.");
        return blockers;
    }

    public static bool TryParseDecimal(string value, HoldingsDecimalConvention convention, out decimal result)
    {
        result = 0m;
        var text = value.Trim();
        if (convention == HoldingsDecimalConvention.Comma)
        {
            if (text.Contains('.', StringComparison.Ordinal))
                return false;
            text = text.Replace(',', '.');
        }
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result);
    }

    /// <summary>Formula-looking text, including apostrophe-escaped formulas written by spreadsheet guards.</summary>
    public static bool LooksLikeFormula(string value)
    {
        if (value.Length == 0)
            return false;
        var first = value[0];
        if (first == '\'' && value.Length > 1)
            return value[1] is '=' or '+' or '@' or '-' or '\t';
        if (first is '=' or '+' or '@' or '\t' or '\r')
            return !(first == '+' && decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _));
        if (first == '-')
            return !decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                && !decimal.TryParse(value.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);
        return false;
    }

    internal static string SafeFileName(string? fileName, string fallback = "holdings.csv")
    {
        var name = Path.GetFileName(fileName ?? string.Empty).Trim();
        if (name.Length == 0)
            return fallback;
        var safe = new string(name.Where(c => !char.IsControl(c)).ToArray());
        return safe.Length > 128 ? safe[..128] : safe;
    }
}
