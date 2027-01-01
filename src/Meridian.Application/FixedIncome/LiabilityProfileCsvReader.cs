using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Application.FixedIncome;

/// <summary>
/// Strict CSV reader for liability profiles. Dates, amounts and bases that could be read two ways are refused rather
/// than guessed, a blank amount stays unavailable, and any error refuses the whole file.
/// </summary>
public static partial class LiabilityProfileCsvReader
{
    public const int MaxCharacters = 2_000_000;
    private const int MaxLineBytes = 16_384;
    private const int MaxReportedErrors = 50;

    private static readonly Dictionary<string, string> Headers = new(StringComparer.Ordinal)
    {
        ["flowid"] = "flowId",
        ["id"] = "flowId",
        ["paymentdate"] = "paymentDate",
        ["date"] = "paymentDate",
        ["duedate"] = "paymentDate",
        ["currency"] = "currency",
        ["amount"] = "amount",
        ["basis"] = "basis",
        ["category"] = "category",
        ["note"] = "note",
        ["notes"] = "note"
    };

    public static AlmLiabilityCsvImportResult Read(AlmLiabilityCsvImportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Csv))
            return Refused(0, new AlmLiabilityCsvIssueDto(null, "The file is empty."));
        if (request.Csv.Length > MaxCharacters)
            return Refused(0, new AlmLiabilityCsvIssueDto(null, $"The file is larger than {MaxCharacters:N0} characters."));
        if (request.Csv.Contains('\uFFFD', StringComparison.Ordinal))
            return Refused(0, new AlmLiabilityCsvIssueDto(null, "The file contains unreadable characters. Save it as UTF-8 CSV and try again."));

        var lines = CsvLineSplitter.SplitLines(request.Csv, AssetLiabilityEngine.MaxLiabilityFlows * 2, MaxLineBytes, out var tooLong);
        if (tooLong)
            return Refused(0, new AlmLiabilityCsvIssueDto(lines.Count + 1, "This row is too long. Check for a missing closing quote."));
        if (lines.Count > AssetLiabilityEngine.MaxLiabilityFlows * 2)
            return Refused(0, new AlmLiabilityCsvIssueDto(null, $"The file has more rows than the {AssetLiabilityEngine.MaxLiabilityFlows:N0} supported payments."));
        var records = lines.Select((text, index) => (Row: index + 1, Text: text)).Where(l => !string.IsNullOrWhiteSpace(l.Text)).ToArray();

        var errors = new List<AlmLiabilityCsvIssueDto>();
        if (records.Length == 0)
            return Refused(0, new AlmLiabilityCsvIssueDto(null, "The file is empty."));
        if (Cells(records[0], errors) is not { } header)
            return Refused(0, [.. errors]);
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < header.Count; i++)
        {
            var key = new string(header[i].Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (!Headers.TryGetValue(key, out var name))
                errors.Add(new(records[0].Row, $"Column '{header[i].Trim()}' is not recognized. Use flowId, paymentDate, currency, amount, basis, category and note."));
            else if (!columns.TryAdd(name, i))
                errors.Add(new(records[0].Row, $"Column {name} appears more than once."));
        }
        if (header.Count == 1 && header[0].Contains(';', StringComparison.Ordinal))
            return Refused(0, new AlmLiabilityCsvIssueDto(records[0].Row, "The file is separated by semicolons. Save it as a comma-separated file."));
        foreach (var required in new[] { "paymentDate", "amount", "basis" }.Where(c => !columns.ContainsKey(c)))
            errors.Add(new(records[0].Row, $"Column {required} is required."));
        var defaultCurrency = request.DefaultCurrency?.Trim();
        if (!columns.ContainsKey("currency") && string.IsNullOrEmpty(defaultCurrency))
            errors.Add(new(records[0].Row, "Add a currency column or state one currency for the whole file."));
        if (errors.Count > 0)
            return Refused(0, [.. errors]);

        var flows = new List<AlmLiabilityCashFlowDto>();
        var rows = new Dictionary<string, int>(StringComparer.Ordinal);
        var warnings = new List<AlmLiabilityCsvIssueDto>();
        foreach (var record in records.Skip(1))
        {
            if (Cells(record, errors) is not { } cells)
                continue;
            if (cells.Count != header.Count)
            {
                errors.Add(new(record.Row, $"This row has {cells.Count} fields but the header has {header.Count}."));
                continue;
            }
            string Cell(string name) => columns.TryGetValue(name, out var index) ? cells[index].Trim() : "";
            var before = errors.Count;
            if (!DateOnly.TryParseExact(Cell("paymentDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                errors.Add(new(record.Row, $"Payment date '{Cell("paymentDate")}' must be written as YYYY-MM-DD."));
            var currency = columns.ContainsKey("currency") ? Cell("currency") : defaultCurrency!;
            if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
                errors.Add(new(record.Row, $"Currency '{currency}' must be a three-letter ISO code in capitals."));
            decimal? amount = null;
            var amountText = Cell("amount");
            if (amountText.Length == 0)
                warnings.Add(new(record.Row, "The amount is blank. It is kept as unavailable, not zero, so totals that depend on it will be unavailable."));
            else if (amountText.StartsWith('-') || amountText.StartsWith('('))
                errors.Add(new(record.Row, $"Amount '{amountText}' is negative. Enter payments as positive amounts."));
            else if (!AmountPattern().IsMatch(amountText) || !decimal.TryParse(amountText, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
                         CultureInfo.InvariantCulture, out var parsed))
                errors.Add(new(record.Row, $"Amount '{amountText}' is not a plain number such as 1250.50 or 1,250.50."));
            else if (!IsExactAmount(amountText, parsed))
                errors.Add(new(record.Row, "Amount cannot be represented without rounding. Check the payment against the source schedule."));
            else
                amount = parsed;
            var basis = Cell("basis").ToLowerInvariant() switch
            {
                "contractual" => AlmLiabilityBasis.Contractual,
                "projected" => AlmLiabilityBasis.Projected,
                _ => (AlmLiabilityBasis?)null
            };
            if (basis is null)
                errors.Add(new(record.Row, $"Basis '{Cell("basis")}' must be Contractual or Projected."));
            var flowId = Cell("flowId") is { Length: > 0 } id ? id : FormattableString.Invariant($"row-{record.Row}");
            if (!rows.TryAdd(flowId, record.Row))
                errors.Add(new(record.Row, $"Flow id '{flowId}' is already used on row {rows[flowId]}."));
            if (errors.Count == before)
                flows.Add(new(flowId, date, currency, amount, basis!.Value, Cell("category") is { Length: > 0 } category ? category : "Liability payment",
                    Cell("note") is { Length: > 0 } note ? note : null));
        }
        foreach (var repeat in flows.Where(f => f.Amount is not null).GroupBy(f => (f.PaymentDate, f.Currency, f.Amount, f.Category)).Where(g => g.Count() > 1))
            warnings.Add(new(rows[repeat.Last().FlowId], $"Rows {string.Join(", ", repeat.Select(f => rows[f.FlowId]))} have the same date, currency, amount and category. Check that the payment is not entered twice."));

        var profile = new AlmLiabilityProfileDto(request.ProfileId?.Trim() ?? "", request.Name?.Trim() ?? "", request.Version?.Trim() ?? "",
            request.Source?.Trim() ?? "", (request.Assumptions ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToArray(), flows);
        if (errors.Count == 0)
            errors.AddRange(AssetLiabilityEngine.ValidateProfile(profile).Select(e => new AlmLiabilityCsvIssueDto(null, e)));
        return errors.Count > 0 ? Refused(records.Length - 1, [.. errors]) : new(profile, records.Length - 1, [], warnings, null);
    }

    // TryParse can round even when it succeeds. Compare the validated unsigned digits
    // with the stored value, ignoring only grouping and insignificant zeros.
    private static bool IsExactAmount(string text, decimal parsed)
    {
        static string Normalize(string digits)
        {
            digits = digits.TrimStart('0');
            return digits.Contains('.') ? digits.TrimEnd('0').TrimEnd('.') : digits;
        }

        return Normalize(text.Replace(",", "", StringComparison.Ordinal)) == Normalize(parsed.ToString(CultureInfo.InvariantCulture));
    }

    private static IReadOnlyList<string>? Cells((int Row, string Text) record, List<AlmLiabilityCsvIssueDto> errors)
    {
        try
        { return CsvLineSplitter.Split(record.Text); }
        catch (FormatException ex) { errors.Add(new(record.Row, ex.Message)); return null; }
    }

    private static AlmLiabilityCsvImportResult Refused(int rows, params AlmLiabilityCsvIssueDto[] errors)
        => new(null, rows, errors.Length <= MaxReportedErrors ? errors
            : [.. errors.Take(MaxReportedErrors), new(null, $"{errors.Length - MaxReportedErrors} more problem(s) are not listed.")], [], null);

    /// <summary>Digits with an optional point, or strict thousands groups, so "35,00" is refused instead of read as 3,500.</summary>
    [GeneratedRegex(@"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();
}
