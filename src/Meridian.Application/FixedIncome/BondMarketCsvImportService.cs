using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Application.FixedIncome;

/// <summary>
/// Strict CSV import for bond market inputs from a source that delivers files: a pricing vendor's evaluated prices,
/// a custodian's factors, an agency's ratings. Every row passes the same rules as a typed import. A unit, basis or
/// date that could be read two ways is refused rather than guessed, a blank value is never zero, and any error
/// refuses the whole file. A preview retains nothing; a commit goes through the same append-only store.
/// </summary>
/// <remarks>
/// Importing never selects a valuation price and posts no journal. The file's SHA-256 (of its text as UTF-8) is
/// each row's source evidence, so every retained observation leads back to the file it came from.
/// </remarks>
public sealed partial class BondMarketCsvImportService(IBondMarketDataService data, TimeProvider? clock = null)
{
    public const int MaxCharacters = 4_000_000;
    public const int MaxRows = 10_000;
    public const int MaxPreviewRows = 50;
    private const int MaxLineBytes = 16_384;
    private const int MaxReportedErrors = 50;
    private const string ColumnList =
        "kind, seriesKey, economicDate, unit, value, securityId, currency, rating, ratingAgency, observationKey, revision, publishedAtUtc, "
        + "sourceVintageDate, quoteCategory, priceBasis, settlementDate, availableFace, providerYield, providerYieldConvention, "
        + "pricingSourceId, observedAtUtc, expiresAtUtc and settlementBasis";

    private static readonly string[] TimestampFormats = ["yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", "yyyy-MM-ddTHH:mmZ"];

    private static readonly Dictionary<string, string> Headers = new(StringComparer.Ordinal)
    {
        ["kind"] = "kind",
        ["serieskey"] = "seriesKey",
        ["series"] = "seriesKey",
        ["economicdate"] = "economicDate",
        ["date"] = "economicDate",
        ["unit"] = "unit",
        ["value"] = "value",
        ["securityid"] = "securityId",
        ["currency"] = "currency",
        ["rating"] = "rating",
        ["ratingagency"] = "ratingAgency",
        ["agency"] = "ratingAgency",
        ["observationkey"] = "observationKey",
        ["revision"] = "revision",
        ["publishedatutc"] = "publishedAtUtc",
        ["sourcevintagedate"] = "sourceVintageDate",
        ["quotecategory"] = "quoteCategory",
        ["pricebasis"] = "priceBasis",
        ["settlementdate"] = "settlementDate",
        ["availableface"] = "availableFace",
        ["provideryield"] = "providerYield",
        ["provideryieldconvention"] = "providerYieldConvention",
        ["pricingsourceid"] = "pricingSourceId",
        ["observedatutc"] = "observedAtUtc",
        ["expiresatutc"] = "expiresAtUtc",
        ["settlementbasis"] = "settlementBasis"
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Reads the file, compares it with what is retained for the tenant, and stores it when asked to and nothing is refused.</summary>
    public async Task<BondMarketCsvImportResult> ImportAsync(string tenantId, string actor, BondMarketCsvImportRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentNullException.ThrowIfNull(request);
        var read = Read(request, _clock.GetUtcNow());
        if (read.Errors.Count > 0)
            return Refused(read.RowCount, read.FileSha256, read.Errors);
        // A store that names the file it checked stores that file or nothing.
        if (request.ExpectedFileSha256 is { } expected && !string.Equals(expected.Trim(), read.FileSha256, StringComparison.OrdinalIgnoreCase))
            return Refused(read.RowCount, read.FileSha256,
                [new(null, "This is not the file that was checked. Check it again before storing it.")]);

        var provider = read.Rows[0].Input.ProviderId;
        var retained = (await data.QueryAsync(tenantId, new BondMarketDataQuery(ProviderId: provider, IncludeSuperseded: true), ct).ConfigureAwait(false))
            .GroupBy(static row => BondMarketDataRules.SourceKey(row.Input), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.OrderBy(static row => row.Input.Revision).ToArray(), StringComparer.Ordinal);

        var errors = new List<BondMarketCsvIssueDto>();
        var planned = new List<BondMarketCsvRowDto>(read.Rows.Count);
        var toStore = new List<BondMarketObservationInput>();
        var superseded = new List<BondMarketCsvIssueDto>();
        foreach (var (row, input) in read.Rows)
        {
            var status = BondMarketCsvRowStatus.New;
            if (retained.TryGetValue(BondMarketDataRules.SourceKey(input), out var history))
            {
                var latest = history[^1].Input;
                if (history.FirstOrDefault(existing => existing.Input.Revision == input.Revision) is { } same)
                {
                    // The same facts delivered again in another file are not a new observation.
                    if (!SameFacts(same.Input, input))
                    {
                        errors.Add(new(row, $"Observation '{input.ObservationKey}' revision {input.Revision} is already retained with different facts "
                            + $"({Describe(same.Input)}). To correct it, give revision {latest.Revision + 1}."));
                        continue;
                    }

                    status = BondMarketCsvRowStatus.AlreadyRetained;
                    if (same.Input.Revision < latest.Revision)
                        superseded.Add(new(row, $"Observation '{input.ObservationKey}' revision {input.Revision} is stored, and has since been corrected by revision {latest.Revision} "
                            + $"({Describe(latest)}). The correction stays in force."));
                }
                else if (input.Revision < latest.Revision)
                {
                    errors.Add(new(row, $"Observation '{input.ObservationKey}' is already retained at revision {latest.Revision}. A correction needs revision {latest.Revision + 1} or higher."));
                    continue;
                }
                else if (latest.Kind != input.Kind || latest.EconomicDate != input.EconomicDate || latest.SecurityId != input.SecurityId
                    || !string.Equals(latest.SeriesKey, input.SeriesKey, StringComparison.Ordinal))
                {
                    errors.Add(new(row, $"Observation '{input.ObservationKey}' is retained as {Describe(latest)}. A correction keeps its kind, series, security and date; "
                        + "use another observationKey for a different observation."));
                    continue;
                }
                else
                {
                    status = BondMarketCsvRowStatus.Correction;
                }
            }

            if (status != BondMarketCsvRowStatus.AlreadyRetained)
                toStore.Add(input);
            planned.Add(new(row, status, input.Kind, input.SeriesKey, input.EconomicDate, input.Unit, input.Value, input.Rating,
                input.SecurityId, input.Currency, input.ObservationKey, input.Revision));
        }

        if (errors.Count > 0)
            return Refused(read.RowCount, read.FileSha256, errors);

        var warnings = new List<BondMarketCsvIssueDto>([.. read.Warnings, .. superseded.Take(MaxReportedErrors)]);
        var already = planned.Count(static row => row.Status == BondMarketCsvRowStatus.AlreadyRetained);
        if (already > 0)
            warnings.Add(new(null, $"{already} row(s) repeat observations already retained with the same facts. Nothing is stored again for them."));
        var appended = 0;
        var committed = false;
        if (request.Commit)
        {
            if (toStore.Count > 0)
                appended = (await data.ImportAsync(tenantId, actor, new BondMarketImportRequest(toStore), ct).ConfigureAwait(false)).AppendedCount;
            committed = true;
        }

        return new(true, committed, read.RowCount,
            planned.Count(static row => row.Status == BondMarketCsvRowStatus.New),
            planned.Count(static row => row.Status == BondMarketCsvRowStatus.Correction),
            already, appended, read.FileSha256, [], warnings,
            planned.Take(MaxPreviewRows).ToArray(), Math.Max(0, planned.Count - MaxPreviewRows));
    }

    /// <summary>What the file says, before anything retained is consulted. Pure: no store is read and nothing is written.</summary>
    public static BondMarketCsvRead Read(BondMarketCsvImportRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        static BondMarketCsvRead Fail(int rows, string? digest, params BondMarketCsvIssueDto[] errors) => new([], errors, [], rows, digest);

        var sourceErrors = new List<BondMarketCsvIssueDto>();
        var providerId = request.ProviderId?.Trim() ?? "";
        if (!ProviderPattern().IsMatch(providerId))
            sourceErrors.Add(new(null, "State the source's identifier: 2 to 48 lower-case letters, digits or hyphens, such as acme-pricing."));
        if (string.IsNullOrWhiteSpace(request.SourceName) || request.SourceName.Length > 200)
            sourceErrors.Add(new(null, "State the source's name (at most 200 characters)."));
        if (string.IsNullOrWhiteSpace(request.EvidenceReference) || request.EvidenceReference.Length > 300)
            sourceErrors.Add(new(null, "State where the file came from, such as its file name or delivery reference (at most 300 characters)."));
        if (string.IsNullOrWhiteSpace(request.Csv))
            sourceErrors.Add(new(null, "The file is empty."));
        else if (request.Csv.Length > MaxCharacters)
            sourceErrors.Add(new(null, $"The file is larger than {MaxCharacters:N0} characters."));
        else if (request.Csv.Contains('\uFFFD', StringComparison.Ordinal))
            sourceErrors.Add(new(null, "The file contains unreadable characters. Save it as UTF-8 CSV and try again."));
        if (sourceErrors.Count > 0)
            return Fail(0, null, [.. sourceErrors]);

        var digest = Sha256Digest.ComputeUtf8(request.Csv);
        // Blank lines count toward the bound. A file cut off at the bound must be refused, never read as its first part.
        const int maxLines = MaxRows * 2 + 2;
        var lines = CsvLineSplitter.SplitLines(request.Csv, maxLines, MaxLineBytes, out var tooLong);
        if (tooLong)
            return Fail(0, digest, new BondMarketCsvIssueDto(lines.Count + 1, "This row is too long. Check for a missing closing quote."));
        if (lines.Count > maxLines)
            return Fail(0, digest, new BondMarketCsvIssueDto(null, $"The file has more lines than one import can read ({MaxRows:N0} observations). Split it, and remove blank lines."));
        var records = lines.Select(static (text, index) => (Row: index + 1, Text: text)).Where(static l => !string.IsNullOrWhiteSpace(l.Text)).ToArray();
        if (records.Length == 0)
            return Fail(0, digest, new BondMarketCsvIssueDto(null, "The file is empty."));
        if (records.Length - 1 > MaxRows)
            return Fail(records.Length - 1, digest, new BondMarketCsvIssueDto(null, $"The file has more than the {MaxRows:N0} observations one import can hold. Split it."));

        var errors = new List<BondMarketCsvIssueDto>();
        if (Cells(records[0], errors) is not { } header)
            return Fail(0, digest, [.. errors]);
        if (header.Count == 1 && header[0].Contains(';', StringComparison.Ordinal))
            return Fail(0, digest, new BondMarketCsvIssueDto(records[0].Row, "The file is separated by semicolons. Save it as a comma-separated file."));
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < header.Count; i++)
        {
            var key = new string(header[i].Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (!Headers.TryGetValue(key, out var name))
                errors.Add(new(records[0].Row, $"Column '{header[i].Trim()}' is not recognized. Use {ColumnList}."));
            else if (!columns.TryAdd(name, i))
                errors.Add(new(records[0].Row, $"Column {name} appears more than once."));
        }

        foreach (var required in new[] { "kind", "seriesKey", "economicDate", "unit" }.Where(c => !columns.ContainsKey(c)))
            errors.Add(new(records[0].Row, $"Column {required} is required."));
        if (errors.Count > 0)
            return Fail(records.Length - 1, digest, [.. errors]);
        if (records.Length == 1)
            return Fail(0, digest, new BondMarketCsvIssueDto(null, "The file has a header and no observations."));

        var rows = new List<(int Row, BondMarketObservationInput Input)>(records.Length - 1);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in records.Skip(1))
        {
            if (Cells(record, errors) is not { } cells)
                continue;
            if (cells.Count != header.Count)
            {
                errors.Add(new(record.Row, $"This row has {cells.Count} fields but the header has {header.Count}."));
                continue;
            }

            var before = errors.Count;
            string Cell(string name) => columns.TryGetValue(name, out var index) ? cells[index].Trim() : "";
            string? Text(string name) => Cell(name) is { Length: > 0 } text ? text : null;
            void Bad(string message) => errors.Add(new(record.Row, message));
            T? Named<T>(string name, string label) where T : struct, Enum
            {
                var text = Cell(name);
                if (text.Length == 0)
                    return null;
                // Matched against the names themselves: Enum.TryParse would also read "+1" or "Clean, Dirty".
                if (Enum.GetNames<T>().FirstOrDefault(candidate => string.Equals(candidate, text, StringComparison.OrdinalIgnoreCase)) is { } match)
                    return Enum.Parse<T>(match);
                Bad($"{label} '{text}' is not one of {string.Join(", ", Enum.GetNames<T>())}.");
                return null;
            }

            DateOnly? Date(string name, string label)
            {
                var text = Cell(name);
                if (text.Length == 0)
                    return null;
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return date;
                Bad($"{label} '{text}' must be written as YYYY-MM-DD.");
                return null;
            }

            decimal? Number(string name, string label)
            {
                var text = Cell(name);
                if (text.Length == 0)
                    return null;
                if (NumberPattern().IsMatch(text) && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                    return number;
                Bad($"{label} '{text}' is not a plain number such as 99.875 or -0.25. Thousands separators and decimal commas are not read.");
                return null;
            }

            DateTimeOffset? Instant(string name, string label)
            {
                var text = Cell(name);
                if (text.Length == 0)
                    return null;
                if (DateTimeOffset.TryParseExact(text, TimestampFormats, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant))
                    return instant;
                Bad($"{label} '{text}' must be a UTC time written as 2026-11-30T16:00:00Z.");
                return null;
            }

            var kind = Named<BondMarketObservationKind>("kind", "Kind");
            var unit = Named<BondMarketValueUnit>("unit", "Unit");
            if (Cell("kind").Length == 0)
                Bad("Kind is blank.");
            if (Cell("unit").Length == 0)
                Bad("Unit is blank. Meridian does not infer a unit from the size of a number.");
            var economicDate = Date("economicDate", "Economic date");
            if (Cell("economicDate").Length == 0)
                Bad("Economic date is blank.");
            var seriesKey = Cell("seriesKey");
            if (seriesKey.Length == 0)
                Bad("Series key is blank.");
            var value = Number("value", "Value");
            if (kind is not null and not BondMarketObservationKind.CreditRating && Cell("value").Length == 0)
                Bad("Value is blank. A missing value is not zero; leave the row out if the source gave none.");
            Guid? securityId = null;
            if (Cell("securityId") is { Length: > 0 } securityText)
            {
                if (Guid.TryParseExact(securityText, "D", out var parsed) && parsed != Guid.Empty)
                    securityId = parsed;
                else
                    Bad($"Security id '{securityText}' is not a Security Master identifier.");
            }

            long revision = 1;
            if (Cell("revision") is { Length: > 0 } revisionText
                && (!long.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out revision) || revision < 1))
                Bad($"Revision '{revisionText}' must be a whole number from 1.");

            var category = Named<BondQuoteCategory>("quoteCategory", "Quote category");
            var priceBasis = Named<BondQuotePriceBasis>("priceBasis", "Price basis");
            var settlement = Date("settlementDate", "Settlement date");
            var face = Number("availableFace", "Available face");
            var providerYield = Number("providerYield", "Provider yield");
            var observedAt = Instant("observedAtUtc", "Observed time");
            var expiresAt = Instant("expiresAtUtc", "Expiry time");
            var publishedAt = Instant("publishedAtUtc", "Published time");
            var vintage = Date("sourceVintageDate", "Source vintage date");
            BondMarketQuoteDetails? quote = null;
            if (kind == BondMarketObservationKind.Quote)
            {
                if (category is null && Cell("quoteCategory").Length == 0)
                    Bad("A quote needs quoteCategory: EvaluatedValuation, ReportedTrade, IndicativeQuote or ExecutableQuote.");
                if (priceBasis is null && Cell("priceBasis").Length == 0)
                    Bad("A quote needs priceBasis: Clean or Dirty. A price is never assumed to be clean.");
                if (settlement is null && Cell("settlementDate").Length == 0)
                    Bad("A quote needs settlementDate.");
                if (category is not null && priceBasis is not null && settlement is not null)
                    quote = new BondMarketQuoteDetails(category.Value, priceBasis.Value, settlement.Value, face, providerYield,
                        Text("providerYieldConvention"), expiresAt)
                    {
                        PricingSourceId = Text("pricingSourceId"),
                        ObservedAtUtc = observedAt,
                        SettlementBasis = Text("settlementBasis")
                    };
            }
            else if (new[] { "quoteCategory", "priceBasis", "settlementDate", "availableFace", "providerYield", "providerYieldConvention",
                         "pricingSourceId", "observedAtUtc", "expiresAtUtc", "settlementBasis" }.FirstOrDefault(c => Cell(c).Length > 0) is { } quoteColumn)
            {
                Bad($"Column {quoteColumn} describes a quote and must be blank for a {Cell("kind")} row.");
            }

            if (errors.Count > before)
                continue;

            var key = Text("observationKey") ?? DefaultKey(kind!.Value, seriesKey, securityId, economicDate!.Value, quote);
            var input = new BondMarketObservationInput(key, revision, kind!.Value, providerId, seriesKey, economicDate!.Value, unit!.Value, value,
                request.SourceName, digest, request.EvidenceReference, publishedAt, securityId, Text("currency"), Text("rating"), Text("ratingAgency"), quote, vintage);
            try
            {
                input = BondMarketDataService.PrepareForImport(input, now);
            }
            catch (ArgumentException ex)
            {
                Bad(ex.Message);
                continue;
            }

            if (!seen.TryAdd(BondMarketDataRules.SourceKey(input), record.Row))
            {
                Bad($"Observation '{input.ObservationKey}' is already stated on row {seen[BondMarketDataRules.SourceKey(input)]}. State one revision of an observation per file.");
                continue;
            }

            rows.Add((record.Row, input));
        }

        if (errors.Count > 0)
            return Fail(records.Length - 1, digest, [.. errors]);

        var warnings = new List<BondMarketCsvIssueDto>();
        if (!columns.ContainsKey("observationKey"))
            warnings.Add(new(null, "The file has no observationKey column, so each observation is identified by its kind, series, security and date "
                + "(and, for a quote, its category and price basis). Add the source's own record key if it can deliver two such observations."));
        return new(rows, [], warnings, records.Length - 1, digest);
    }

    private static string DefaultKey(BondMarketObservationKind kind, string seriesKey, Guid? securityId, DateOnly date, BondMarketQuoteDetails? quote)
        => string.Create(CultureInfo.InvariantCulture,
            $"csv:{kind}:{seriesKey}:{(securityId is null ? "-" : securityId.Value.ToString("D"))}:{date:yyyy-MM-dd}{(quote is null ? "" : $":{quote.Category}:{quote.PriceBasis}")}");

    /// <summary>Equal in everything but which file delivered it.</summary>
    private static bool SameFacts(BondMarketObservationInput retained, BondMarketObservationInput read)
        => Sha256Digest.FixedEquals(
            BondMarketDataRules.ContentHash(Comparable(retained) with { SourceEvidenceSha256 = read.SourceEvidenceSha256, EvidenceReference = read.EvidenceReference, SourceName = read.SourceName }),
            BondMarketDataRules.ContentHash(Comparable(read)));

    /// <summary>The same input with trailing zeros dropped from its numbers, so 4.31 and 4.310 are one fact. Used for comparison only.</summary>
    private static BondMarketObservationInput Comparable(BondMarketObservationInput input)
    {
        static decimal? Plain(decimal? number) => number is { } value ? value / 1.0000000000000000000000000000m : null;
        return input with
        {
            Value = Plain(input.Value),
            Quote = input.Quote is { } quote ? quote with { AvailableFace = Plain(quote.AvailableFace), ProviderYield = Plain(quote.ProviderYield) } : null
        };
    }

    private static string Describe(BondMarketObservationInput input)
        => string.Create(CultureInfo.InvariantCulture,
            $"{input.Kind} {input.SeriesKey} for {input.EconomicDate:yyyy-MM-dd}: {(input.Value is { } value ? $"{value} {input.Unit}" : $"{input.RatingAgency} {input.Rating}")}");

    private static IReadOnlyList<string>? Cells((int Row, string Text) record, List<BondMarketCsvIssueDto> errors)
    {
        try
        { return CsvLineSplitter.Split(record.Text); }
        catch (FormatException ex) { errors.Add(new(record.Row, ex.Message)); return null; }
    }

    private static BondMarketCsvImportResult Refused(int rows, string? digest, IReadOnlyList<BondMarketCsvIssueDto> errors)
        => new(false, false, rows, 0, 0, 0, 0, digest, errors.Count <= MaxReportedErrors ? errors
            : [.. errors.Take(MaxReportedErrors), new(null, $"{errors.Count - MaxReportedErrors} more problem(s) are not listed.")], [], [], 0);

    [GeneratedRegex(@"^-?[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,46}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderPattern();
}

/// <summary>A file as read: accepted rows with their record numbers, or the reasons it is refused.</summary>
public sealed record BondMarketCsvRead(IReadOnlyList<(int Row, BondMarketObservationInput Input)> Rows, IReadOnlyList<BondMarketCsvIssueDto> Errors,
    IReadOnlyList<BondMarketCsvIssueDto> Warnings, int RowCount, string? FileSha256);
