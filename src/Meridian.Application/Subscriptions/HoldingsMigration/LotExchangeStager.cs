using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.FileExchange;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>Validation, identity and the built-in canonical profile for lot mapping profiles.</summary>
public static class LotExchangeProfiles
{
    /// <summary>Identity mapping for files written by the canonical v1 export.</summary>
    public static readonly LotExchangeProfile Canonical = new(
        LotExchangeSchema.CanonicalProfileId, "meridian",
        LotExchangeSchema.CanonicalColumns.ToDictionary(column => column, column => column, StringComparer.Ordinal));

    public static LotExchangeProfileRecord CanonicalRecord { get; } = new(Canonical, 1, Hash(Canonical), "system", DateTimeOffset.UnixEpoch);

    /// <summary>Returns every structural problem; an empty list means the profile may be saved.</summary>
    public static IReadOnlyList<string> Validate(LotExchangeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var errors = new List<string>();
        if (!HoldingsMigrationProfiles.IsValidProfileId(profile.ProfileId))
            errors.Add("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        if (profile.ProfileId == LotExchangeSchema.CanonicalProfileId)
            errors.Add("The canonical v1 profile is built in and cannot be redefined.");
        if (string.IsNullOrWhiteSpace(profile.SourceSystem) || profile.SourceSystem.Length > 64)
            errors.Add("A source-system namespace (1-64 characters) is required.");
        if (!Enum.IsDefined(profile.DecimalConvention))
            errors.Add("State the decimal convention (Point or Comma).");
        if (profile.Delimiter is '"' or '\r' or '\n' or '\0')
            errors.Add("The delimiter cannot be a quote, line break or null character.");
        if (profile.DecimalConvention == HoldingsDecimalConvention.Comma && profile.Delimiter == ',')
            errors.Add("A comma decimal cannot be read from a comma-delimited file.");
        if (ExchangeDateFormat.Problem(profile.DateFormat) is { } dateProblem)
            errors.Add(dateProblem);

        var columns = profile.Columns ?? new Dictionary<string, string>();
        var constants = profile.Constants ?? new Dictionary<string, string>();
        foreach (var field in columns.Keys.Concat(constants.Keys).Where(field => !LotExchangeSchema.CanonicalColumns.Contains(field)))
            errors.Add($"'{field}' is not a {LotExchangeSchema.SchemaId} v{LotExchangeSchema.SchemaVersion} field.");
        foreach (var (field, header) in columns.Where(pair => string.IsNullOrWhiteSpace(pair.Value)))
            errors.Add($"Field '{field}' is mapped to an empty column name.");
        foreach (var duplicate in columns.Values.Where(v => !string.IsNullOrWhiteSpace(v))
                     .GroupBy(v => v.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Column '{duplicate.Key}' is mapped to more than one field.");
        foreach (var field in constants.Keys)
        {
            if (!LotExchangeSchema.ConstantFields.Contains(field))
                errors.Add($"'{field}' cannot be a constant; lot identities, acquisition dates, quantities and costs must come from the source.");
            else if (columns.ContainsKey(field))
                errors.Add($"'{field}' is mapped to a column and also declared constant.");
        }
        foreach (var field in LotExchangeSchema.RequiredFields.Where(field => !columns.ContainsKey(field) && !constants.ContainsKey(field)))
            errors.Add($"Required field '{field}' is neither mapped to a column nor declared constant.");
        if (!columns.ContainsKey(LotExchangeSchema.CostPerUnit) && !columns.ContainsKey(LotExchangeSchema.CostTotal))
            errors.Add("Map cost_per_unit, cost_total or both. The two are never told apart by their size.");
        return errors;
    }

    /// <summary>Order-independent content hash; equivalent profiles hash identically.</summary>
    public static string Hash(LotExchangeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var builder = new StringBuilder();
        void Line(string key, string? value) => builder.Append(key).Append('=')
            .Append(JsonSerializer.Serialize(value ?? string.Empty, HoldingsMigrationJsonContext.Default.String)).Append('\n');
        void Map(string name, IReadOnlyDictionary<string, string>? map)
        {
            foreach (var (key, value) in (map ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                Line($"{name}[{key}]", value);
        }
        Line("schema", $"{LotExchangeSchema.SchemaId}/{LotExchangeSchema.SchemaVersion}");
        Line("profileId", profile.ProfileId);
        Line("sourceSystem", profile.SourceSystem);
        Line("dateFormat", profile.DateFormat);
        Line("decimal", profile.DecimalConvention.ToString());
        Line("delimiter", profile.Delimiter.ToString());
        Map("columns", profile.Columns);
        Map("constants", profile.Constants);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}

/// <summary>
/// Interprets one untrusted lot file through one profile revision into a read-only stage. Pure and
/// deterministic: identical bytes and profile revision always produce the same lots, diagnostics and hash.
/// </summary>
public static class LotExchangeStager
{
    public static LotExchangeStage Stage(
        byte[] content, string fileName, LotExchangeProfileRecord profileRecord,
        string tenantId, string companyId, string actor, DateTimeOffset stagedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(profileRecord);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (content.Length > HoldingsSnapshotStager.MaxSourceBytes)
            throw new ArgumentException($"Lot files are limited to {HoldingsSnapshotStager.MaxSourceBytes} bytes.");
        var profile = profileRecord.Profile;
        var sourceHash = Sha256Digest.Compute(content);
        var stageHash = Sha256Digest.ComputeUtf8(string.Join('\n', LotExchangeSchema.SchemaId,
            LotExchangeSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), sourceHash, profile.ProfileId,
            profileRecord.Revision.ToString(CultureInfo.InvariantCulture), profileRecord.ProfileHash));
        var diagnostics = new List<HoldingsDiagnostic>();
        var rows = new List<StagedLot>();
        var unmapped = new List<string>();

        var table = ExchangeTableReader.Read(content, profile.Delimiter,
            new ExchangeCellConventions(profile.DateFormat, profile.DecimalConvention == HoldingsDecimalConvention.Comma)
                .WithWholeNumberColumns(profile.Columns, LotExchangeSchema.SchemaVersionField),
            HoldingsSnapshotStager.MaxRows, "Lot files");
        ExchangeTableReader.AddNotes(table, diagnostics);
        if (table.FileIssue is { } issue)
        {
            diagnostics.Add(new(issue.RowNumber, issue.Column, issue.Code, HoldingsDiagnosticSeverity.Blocking, issue.Message));
        }
        else
        {
            var indexes = ExchangeTableReader.BindColumns(table, profile.Columns, profile.ProfileId, profileRecord.Revision, diagnostics, unmapped);
            if (!diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking))
            {
                foreach (var row in table.Rows)
                {
                    rows.Add(ExchangeTableReader.TryRejectUnreadableRow(row, table.Headers.Count, diagnostics)
                        ? new StagedLot(row.RowNumber, HoldingsRowDisposition.Rejected, null, null, null, null, null, null, null, null, null, null, null, row.Values.ToArray())
                        : Interpret(row.RowNumber, row.Values, indexes, profile, diagnostics));
                }
                if (table.RowLimitExceededAtRow is { } limitRow)
                    diagnostics.Add(new(limitRow, null, "RowLimitExceeded", HoldingsDiagnosticSeverity.Blocking,
                        $"Lot files are limited to {HoldingsSnapshotStager.MaxRows} data rows; no rows beyond the limit were interpreted."));
                CheckPopulation(rows, diagnostics);
            }
        }

        var accounts = rows.Select(r => r.AccountId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var dates = rows.Select(r => r.AsOfDate).OfType<DateOnly>().Distinct().ToArray();
        return new LotExchangeStage(
            Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId + "\n" + stageHash)[..32], stageHash, tenantId, companyId,
            LotExchangeSchema.SchemaId, LotExchangeSchema.SchemaVersion, profile.ProfileId, profileRecord.Revision, profileRecord.ProfileHash,
            profile.SourceSystem, HoldingsSnapshotStager.SafeFileName(fileName, "lots.csv"), sourceHash, content.Length,
            accounts.Length == 1 ? accounts[0] : null, dates.Length == 1 ? dates[0] : null, actor, stagedAtUtc,
            diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking) ? HoldingsStageStatus.Blocked : HoldingsStageStatus.Ready,
            LotExchangeSchema.HistoryClaim, table.Headers.ToArray(), unmapped, rows,
            diagnostics.OrderBy(d => d.RowNumber ?? 0).ThenBy(d => d.Field, StringComparer.Ordinal).ThenBy(d => d.Code, StringComparer.Ordinal).ToArray(),
            ComputeControlTotals(rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted).ToArray()));
    }

    private static StagedLot Interpret(
        int rowNumber, IReadOnlyList<string> values, IReadOnlyDictionary<string, int> indexes, LotExchangeProfile profile, List<HoldingsDiagnostic> diagnostics)
    {
        var row = new List<HoldingsDiagnostic>();
        void Block(string field, string code, string message) => row.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Blocking, message));
        void Warn(string field, string code, string message) => row.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Warning, message));
        string? Raw(string field)
        {
            var value = indexes.TryGetValue(field, out var index) ? values[index].Trim() : string.Empty;
            if (value.Length == 0 && profile.Constants?.GetValueOrDefault(field) is { } constant)
                value = constant.Trim();
            return value.Length == 0 ? null : value;
        }
        string? Text(string field, bool required = true)
        {
            if (Raw(field) is not { } value)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required.");
                return null;
            }
            if (value.Length > HoldingsSnapshotStager.MaxFieldLength)
                Block(field, "FieldTooLong", $"'{field}' exceeds {HoldingsSnapshotStager.MaxFieldLength} characters.");
            else if (HoldingsSnapshotStager.LooksLikeFormula(value) || !AccountActivityStager.SurvivesCsvExport(value))
                Block(field, "UntrustedFormulaText", $"'{field}' looks like spreadsheet formula text and is not imported.");
            else if (value.Any(char.IsControl))
                Block(field, "ControlCharacter", $"'{field}' holds a line break or another control character, which a CSV export could not carry back unchanged.");
            else
                return value;
            return null;
        }
        decimal? Number(string field, bool required = false)
        {
            if (Raw(field) is not { } value)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required; a missing value is not treated as zero.");
                return null;
            }
            if (!HoldingsSnapshotStager.TryParseDecimal(value, profile.DecimalConvention, out var number))
                Block(field, "InvalidNumber",
                    $"'{field}' value is not a plain {(profile.DecimalConvention == HoldingsDecimalConvention.Point ? "point" : "comma")}-decimal number; grouping separators, currency symbols, percent signs and parentheses are not interpreted.");
            else if (value.TrimStart('-', '+', '0').Count(char.IsAsciiDigit) > 28)
                Block(field, "InexactNumber", $"'{field}' has more than 28 digits, so it cannot be held exactly. Meridian does not round financial values.");
            else if (Math.Abs(number) > AccountActivityStager.MaxMagnitude)
                Block(field, "NumberOutOfRange", $"'{field}' is too large to be checked or totalled safely.");
            else
                return number;
            return null;
        }
        DateOnly? Date(string field, bool required = true)
        {
            if (Text(field, required) is not { } raw)
                return null;
            if (DateOnly.TryParseExact(raw, profile.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return parsed;
            Block(field, "InvalidDate", $"'{raw}' does not match the profile date format '{profile.DateFormat}'.");
            return null;
        }

        if (Raw(LotExchangeSchema.SchemaVersionField) is { } version && version != LotExchangeSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture))
            Block(LotExchangeSchema.SchemaVersionField, "UnsupportedSchemaVersion",
                $"Row declares {LotExchangeSchema.SchemaId} version '{version}'; only version {LotExchangeSchema.SchemaVersion} is supported and other versions are not reinterpreted.");
        var account = Text(LotExchangeSchema.AccountId);
        var asOf = Date(LotExchangeSchema.AsOfDate);
        var idType = Text(LotExchangeSchema.InstrumentIdType)?.ToUpperInvariant();
        var instrument = Text(LotExchangeSchema.InstrumentId)?.ToUpperInvariant();
        var lotId = Text(LotExchangeSchema.LotId, required: false);
        if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(Text(LotExchangeSchema.Currency), out var currency, out var refusal))
            Block(LotExchangeSchema.Currency, "MinorUnitCurrency", refusal!);
        else if (currency is not null && !(currency.Length == 3 && currency.All(char.IsAsciiLetterUpper)))
        {
            Block(LotExchangeSchema.Currency, "InvalidCurrency", $"'{currency}' is not an ISO 4217 alphabetic currency code.");
            currency = null;
        }

        var acquired = Date(LotExchangeSchema.AcquisitionDate, required: false);
        var started = Date(LotExchangeSchema.HoldingPeriodStart, required: false);
        if (Raw(LotExchangeSchema.AcquisitionDate) is null)
            Warn(LotExchangeSchema.AcquisitionDate, "UnknownAcquisitionDate", "The acquisition date is not stated. It is kept as unknown.");
        if (acquired > asOf)
            Block(LotExchangeSchema.AcquisitionDate, "AcquiredAfterAsOf", "The lot was acquired after the date it is said to be open.");
        if (started is not null && acquired is null)
            Block(LotExchangeSchema.HoldingPeriodStart, "HoldingStartWithoutAcquisition", "A holding-period start needs the acquisition date it adjusts.");
        else if (started > acquired)
            Block(LotExchangeSchema.HoldingPeriodStart, "HoldingStartAfterAcquisition", "A holding period can start before the lot was acquired, never after it.");

        var quantity = Number(LotExchangeSchema.Quantity, required: true);
        if (quantity == 0m)
            Block(LotExchangeSchema.Quantity, "ZeroQuantity", "An open lot holds units; a closed lot does not belong in this file.");
        var unit = Number(LotExchangeSchema.CostPerUnit);
        var total = Number(LotExchangeSchema.CostTotal);
        if (unit < 0m)
            Block(LotExchangeSchema.CostPerUnit, "NegativeCost", "Cost per unit cannot be negative.");
        if (total < 0m)
        {
            // Some systems sign the proceeds of a short lot with its quantity.
            if (quantity < 0m)
                total = -total;
            else
                Block(LotExchangeSchema.CostTotal, "NegativeCost", "The cost of a long lot cannot be negative.");
        }
        if (unit is { } u && quantity is { } q && Math.Abs(q) * u > AccountActivityStager.MaxMagnitude)
            Block(LotExchangeSchema.CostPerUnit, "NumberOutOfRange", "Quantity times cost per unit is too large to be totalled safely.");
        var lot = new StagedLot(rowNumber, HoldingsRowDisposition.Accepted, account, asOf, idType, instrument, lotId, acquired, started,
            quantity, unit, total, currency, values.ToArray());
        if (!row.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking))
        {
            if (LotCost.Of(lot) is not { } cost)
                Warn(LotExchangeSchema.CostTotal, "UnknownCost", "No cost is stated. It is kept as unknown, not zero.");
            else if (cost.Amount == 0m)
                Warn(LotExchangeSchema.CostTotal, "ZeroCost", "The source states a cost of zero for units it holds.");
            if (unit is { } perUnit && total is { } stated && Math.Abs(Math.Abs(quantity!.Value) * perUnit - stated) > LotCost.Rounding(quantity.Value, perUnit) + 0.005m)
                Warn(LotExchangeSchema.CostTotal, "CostTotalDifference",
                    $"Quantity x cost per unit is {AccountActivityStager.Canonical(Math.Abs(quantity.Value) * perUnit)}, not the stated total {AccountActivityStager.Canonical(stated)}. This can reflect a contract multiplier or a price per 100; the stated total is used.");
        }
        diagnostics.AddRange(row);
        return row.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking) ? lot with { Disposition = HoldingsRowDisposition.Rejected } : lot;
    }

    private static void CheckPopulation(List<StagedLot> rows, List<HoldingsDiagnostic> diagnostics)
    {
        var accepted = rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted).ToArray();
        void File(string field, string code, string message) => diagnostics.Add(new(null, field, code, HoldingsDiagnosticSeverity.Blocking, message));
        if (rows.Count == 0)
            File(LotExchangeSchema.Quantity, "EmptyPopulation", "The file holds no lots.");
        var accounts = rows.Select(r => r.AccountId).OfType<string>().Distinct(StringComparer.Ordinal).Count();
        if (accounts > 1)
            File(LotExchangeSchema.AccountId, "MultipleAccounts", $"The file holds {accounts} external accounts; stage one account per file.");
        var dates = rows.Select(r => r.AsOfDate).OfType<DateOnly>().Distinct().Count();
        if (dates > 1)
            File(LotExchangeSchema.AsOfDate, "MultipleAsOfDates", $"The file holds {dates} as-of dates; open lots are stated for exactly one date.");

        var repeated = new HashSet<int>();
        foreach (var group in accepted.Where(r => r.LotId is not null).GroupBy(r => (r.InstrumentKey, r.LotId)).Where(g => g.Count() > 1))
        {
            foreach (var row in group)
            {
                repeated.Add(row.RowNumber);
                diagnostics.Add(new(row.RowNumber, LotExchangeSchema.LotId, "DuplicateLotId", HoldingsDiagnosticSeverity.Blocking,
                    $"Lot '{group.Key.LotId}' of {group.Key.InstrumentKey} appears {group.Count()} times. The rows are not summed and none is chosen."));
            }
        }
        // Two equal purchases on one day are legitimate, so identical rows without an identity are kept and pointed out.
        foreach (var group in accepted.Where(r => r.LotId is null)
                     .GroupBy(r => (r.InstrumentKey, r.AcquisitionDate, r.HoldingPeriodStart, r.Quantity, r.CostPerUnit, r.CostTotal)).Where(g => g.Count() > 1))
            diagnostics.Add(new(group.First().RowNumber, LotExchangeSchema.LotId, "IdenticalLots", HoldingsDiagnosticSeverity.Warning,
                $"{group.Count()} rows without a lot id are identical (rows {string.Join(", ", group.Take(5).Select(r => r.RowNumber))}{(group.Count() > 5 ? ", ..." : string.Empty)}). All are kept; tie the file to holdings to find a repeated row."));
        for (var i = 0; i < rows.Count; i++)
        {
            if (repeated.Contains(rows[i].RowNumber))
                rows[i] = rows[i] with { Disposition = HoldingsRowDisposition.Duplicate };
        }
    }

    private static LotControlTotals ComputeControlTotals(IReadOnlyCollection<StagedLot> lots)
    {
        static decimal Known(IEnumerable<StagedLot> group) => group.Sum(l => LotCost.Of(l)?.Amount ?? 0m);
        static int Unknown(IEnumerable<StagedLot> group) => group.Count(l => LotCost.Of(l) is null);
        return new LotControlTotals(lots.Count,
            lots.GroupBy(l => l.InstrumentKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new LotInstrumentTotal(g.Key, g.Count(), g.Sum(l => l.Quantity!.Value),
                    Known(g.Where(l => l.Quantity > 0m)), Known(g.Where(l => l.Quantity < 0m)), Unknown(g),
                    g.Count(l => l.AcquisitionDate is null), g.Min(l => l.AcquisitionDate), g.Max(l => l.AcquisitionDate))).ToArray(),
            lots.GroupBy(l => l.Currency!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new LotCurrencyTotal(g.Key, g.Count(), Known(g.Where(l => l.Quantity > 0m)), Known(g.Where(l => l.Quantity < 0m)), Unknown(g))).ToArray());
    }
}

/// <summary>
/// A cost as a magnitude, with how far rounding of a stated per-unit cost can move it. A stated total has no
/// such room: only the cost per unit was rounded by the source, never the units.
/// </summary>
public readonly record struct LotCost(decimal Amount, decimal Room)
{
    /// <summary>The lot's stated total, otherwise its units at the stated cost per unit; null when neither is stated.</summary>
    public static LotCost? Of(StagedLot lot)
    {
        ArgumentNullException.ThrowIfNull(lot);
        return lot.CostTotal is { } total ? new LotCost(total, 0m)
            : lot.CostPerUnit is { } unit && lot.Quantity is { } quantity ? OfUnits(quantity, unit) : null;
    }

    public static LotCost OfUnits(decimal quantity, decimal costPerUnit) => new(Math.Abs(quantity) * costPerUnit, Rounding(quantity, costPerUnit));

    /// <summary>
    /// Half of the last decimal the source wrote, for every unit. At least two decimals are assumed, because
    /// spreadsheets drop trailing zeros and <c>10</c> commonly stands for <c>10.00</c>. A stated zero has no
    /// room: systems write it for "no cost", so it must not pass for a small real one.
    /// </summary>
    public static decimal Rounding(decimal quantity, decimal costPerUnit)
    {
        if (costPerUnit == 0m)
            return 0m;
        var decimals = Math.Max((decimal.GetBits(costPerUnit)[3] >> 16) & 0xFF, 2);
        var half = 0.5m;
        for (var i = 0; i < decimals; i++)
            half /= 10m;
        return Math.Abs(quantity) * half;
    }
}
