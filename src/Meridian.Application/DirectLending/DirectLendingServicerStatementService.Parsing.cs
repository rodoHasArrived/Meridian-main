using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    private static Task<List<ServicerStatementRowDto>> NormalizeRowsAsync(ServicerStatementImportRequestDto request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ParseStatement(request, ct));
    }

    private static List<ServicerStatementRowDto> ParseStatement(ServicerStatementImportRequestDto request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Kind) || request.StatementDate == default || string.IsNullOrWhiteSpace(request.ServicerName))
        {
            return [InvalidInput(request, "A valid statement kind, date and servicer are required.")];
        }

        if (request.SourceBindingId is { } binding && !RemittanceIdentity.IsOpaqueId(binding)
            || request.SourceAccountId is { } account && !RemittanceIdentity.IsOpaqueId(account))
        {
            return [InvalidInput(request, "Invalid source binding or source account.")];
        }

        if (request.Rows is { Count: > 0 } input)
        {
            if (request.RawPayload is not null)
            {
                return [InvalidInput(request, "Supply either rows or a raw payload, never both.")];
            }

            var result = new List<ServicerStatementRowDto>(input.Count);
            foreach (var row in input)
            {
                ct.ThrowIfCancellationRequested();
                result.Add(row is null
                    ? InvalidInput(request, "A statement row cannot be null.", result.Count + 1)
                    : NormalizeRow(request, row, result.Count + 1));
            }

            return result;
        }

        if (string.IsNullOrWhiteSpace(request.RawPayload))
        {
            return [InvalidInput(request, "The statement has no rows.")];
        }

        try
        {
            if (string.Equals(request.SourceFormat, "json", StringComparison.OrdinalIgnoreCase))
            {
                return ParseJson(request, request.RawPayload, ct);
            }

            if (string.Equals(request.SourceFormat, "csv", StringComparison.OrdinalIgnoreCase))
            {
                return ParseCsv(request, request.RawPayload, ct);
            }

            return [InvalidInput(request, "The statement format must be JSON or CSV.")];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            // JsonElement also throws InvalidOperationException on invalid UTF-16 escape sequences.
            return [InvalidInput(request, "Invalid statement JSON. Check the row field types, identifiers, dates and amounts.")];
        }
        catch (FormatException ex)
        {
            return [InvalidInput(request, ex.Message)];
        }
    }

    private static ServicerStatementRowDto InvalidInput(ServicerStatementImportRequestDto request, string error,
        int index = 1, string? rowId = null, string? field = null, string code = "servicer-statement.input-invalid")
    {
        var id = rowId ?? index.ToString(CultureInfo.InvariantCulture);
        return new ServicerStatementRowDto(id, request.Kind, index, ServicerStatementRowStatus.Rejected,
            null, null, null, null, null, null, null, null, request.StatementDate, null, null,
            null, null, null, null, null, null, null, null, null, null, null, null, "", "",
            Issues: [Issue(code, "Error", error, id, field)]);
    }

    private static List<ServicerStatementRowDto> ParseJson(ServicerStatementImportRequestDto request, string payload, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
        {
            return [InvalidInput(request, "Expected a non-empty array of statement rows.")];
        }

        var rows = new List<ServicerStatementRowDto>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var index = rows.Count + 1;
            if (element.ValueKind != JsonValueKind.Object)
            {
                rows.Add(InvalidInput(request, "A statement row must be an object.", index));
                continue;
            }

            var rowId = RemittanceIdentity.Property(element, "rowId");
            var id = rowId.ValueKind == JsonValueKind.String ? rowId.GetString() : null;
            var duplicate = element.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate is not null)
            {
                rows.Add(InvalidInput(request, $"The JSON row repeats {duplicate.Key}. Supply one property per field.",
                    index, id, duplicate.Key, "servicer-statement.identifier-property-repeated"));
                continue;
            }

            if (!RemittanceIdentity.ValidateJsonElement(element, out var error, row: true))
            {
                rows.Add(InvalidInput(request, error!, index, id));
                continue;
            }

            try
            {
                var row = element.Deserialize<ServicerStatementRowDto>(JsonOptions)!;
                if (RemittanceIdentity.Property(element, "kind").ValueKind == JsonValueKind.Undefined)
                {
                    row = row with { Kind = request.Kind };
                }

                rows.Add(NormalizeRow(request, row, index, element.GetRawText()));
            }
            catch (JsonException ex)
            {
                rows.Add(InvalidInput(request, "Invalid identifier, amount, date or field type.", index, id, ex.Path));
            }
        }

        return rows;
    }

    private static List<ServicerStatementRowDto> ParseCsv(ServicerStatementImportRequestDto request, string payload, CancellationToken ct)
    {
        // Keep untrimmed fields until the opaque source ID policy has checked them.
        var lines = payload.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (lines.Length < 2)
        {
            return [InvalidInput(request, "CSV requires a header and at least one statement row.")];
        }

        var headers = SplitCsvLine(lines[0].TrimStart('\uFEFF')).Select(h => h.Trim()).ToArray();
        if (headers.Any(string.IsNullOrWhiteSpace))
        {
            return [InvalidInput(request, "Every CSV column must have a name.")];
        }

        var duplicates = headers.GroupBy(header => header, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        var rows = new List<ServicerStatementRowDto>(lines.Length - 1);
        for (var i = 1; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var values = SplitCsvLine(lines[i]);
            if (headers.Length != values.Count)
            {
                rows.Add(InvalidInput(request, "CSV field count differs from the header.", i));
                continue;
            }

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var j = 0; j < headers.Length; j++)
            {
                fields.TryAdd(headers[j], values[j]);
            }

            // Neither occurrence is an asserted target. In particular, the first duplicate
            // must never drive authorization or loan resolution before the header error.
            foreach (var duplicate in duplicates)
                fields.Remove(duplicate);

            var rowId = Read("rowId") ?? i.ToString(CultureInfo.InvariantCulture);
            var errors = duplicates.Select(field => Issue(
                "servicer-statement.identifier-column-repeated", "Error",
                $"The CSV header repeats {field}. Supply one column per field.", rowId, field)).ToList();

            string? Read(string key) => fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value.Trim() : null;
            string? Opaque(string key) => fields.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
            void Invalid(string key, string reason, string code = "servicer-statement.field-invalid")
                => errors.Add(Issue(code, "Error", reason, rowId, key));

            string? ReadAlias(string key, string alias)
            {
                var primary = Read(key);
                var alternate = Read(alias);
                if (primary is not null && alternate is not null)
                {
                    Invalid(key, $"Supply only one of {key} and {alias}.");
                }
                return primary ?? alternate;
            }

            Guid? ReadIdentifier(string key)
            {
                if (Read(key) is not { } value)
                    return null;
                if (Guid.TryParse(value, out var id))
                    return id;
                Invalid(key, $"The supplied {key} must be a GUID.", "servicer-statement.identifier-invalid");
                return null;
            }

            DateOnly? ReadDate(string key)
            {
                if (Read(key) is not { } value)
                    return null;
                if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return date;
                Invalid(key, $"The supplied {key} must be a calendar date in yyyy-MM-dd format.");
                return null;
            }

            decimal? ReadAmount(string key, string? alias = null)
            {
                var value = alias is null ? Read(key) : ReadAlias(key, alias);
                if (value is null)
                    return null;
                if (RemittanceIdentity.TryReadAmount(value, out var amount))
                    return amount;
                Invalid(key, $"The supplied {key} must be an exact fixed-point value.", "servicer-statement.amount-invalid");
                return null;
            }

            T? ReadEnum<T>(string key, string? alias = null) where T : struct, Enum
            {
                var value = alias is null ? Read(key) : ReadAlias(key, alias);
                if (value is null)
                    return null;
                if (!value.Contains(',') && Enum.TryParse<T>(value, true, out var parsed) && Enum.IsDefined(parsed))
                    return parsed;
                Invalid(key, $"The supplied {key} is not a supported value.");
                return null;
            }

            if (Read("sourceAllocationId") is not null)
                Invalid("sourceAllocationId", "Split remittances require a supported allocation identity.");
            if (Opaque("sourceBindingId") is not null || Opaque("sourceAccountId") is not null)
                Invalid("sourceBindingId", "Source selectors belong to the statement, not an individual row.");

            var row = new ServicerStatementRowDto(
                RowId: rowId, Kind: ReadEnum<ServicerStatementKind>("kind") ?? request.Kind, RowNumber: i,
                Status: ServicerStatementRowStatus.Mapped,
                LoanId: ReadIdentifier("loanId"), SecurityId: ReadIdentifier("securityId"),
                SecuritySymbol: ReadAlias("securitySymbol", "symbol"),
                ExternalLoanReference: Read("externalLoanReference") ?? Read("externalRef"),
                ServicerLoanNumber: Read("servicerLoanNumber"), BorrowerReference: ReadAlias("borrowerReference", "borrower"),
                FundAccountId: Read("fundAccountId"), CashAccountId: Read("cashAccountId"),
                StatementDate: ReadDate("statementDate"), EffectiveDate: ReadDate("effectiveDate"), SettlementDate: ReadDate("settlementDate"),
                PrincipalOutstanding: ReadAmount("principalOutstanding"), InterestAccruedUnpaid: ReadAmount("interestAccruedUnpaid"),
                FeesAccruedUnpaid: ReadAmount("feesAccruedUnpaid"), PenaltyAccruedUnpaid: ReadAmount("penaltyAccruedUnpaid"),
                CommitmentAvailable: ReadAmount("commitmentAvailable"), GrossAmount: ReadAmount("grossAmount", "amount"),
                PrincipalAmount: ReadAmount("principalAmount"), InterestAmount: ReadAmount("interestAmount"),
                FeeAmount: ReadAmount("feeAmount"), PenaltyAmount: ReadAmount("penaltyAmount"),
                Currency: ReadEnum<CurrencyCode>("currency"), ExternalRef: ReadAlias("externalRef", "paymentRef"),
                RowHash: string.Empty, RawPayloadJson: string.Empty,
                SuggestedApplyMode: ReadEnum<ServicerStatementApplyMode>("applyMode", "suggestedApplyMode"),
                SourceEventId: Opaque("sourceEventId"), SourceRevision: Opaque("sourceRevision"),
                CorrectsSourceEventId: Opaque("correctsSourceEventId"));
            rows.Add(NormalizeRow(request, row, i, JsonSerializer.Serialize(fields, JsonOptions), ComputeHash(lines[i].Trim()), errors));
        }

        return rows;
    }

    private static ServicerStatementRowDto NormalizeRow(ServicerStatementImportRequestDto request, ServicerStatementRowDto row,
        int rowNumber, string? evidence = null, string? csvHash = null, List<ServicerStatementValidationIssueDto>? parserIssues = null)
    {
        // Preserve what the caller actually asserted, including absent facility IDs and dates.
        // Defaults and later loan resolution must never turn enriched values into supplied evidence.
        var supplied = row with
        {
            Status = ServicerStatementRowStatus.Mapped,
            RowHash = string.Empty,
            RawPayloadJson = string.Empty,
            Identity = null,
            EvidenceRoute = null,
            Issues = []
        };
        var normalized = supplied with
        {
            RowNumber = row.RowNumber > 0 ? row.RowNumber : rowNumber,
            RowId = string.IsNullOrWhiteSpace(row.RowId) ? rowNumber.ToString(CultureInfo.InvariantCulture) : row.RowId,
            StatementDate = row.StatementDate ?? request.StatementDate,
            FundAccountId = row.FundAccountId ?? request.FundAccountId,
            CashAccountId = row.CashAccountId ?? request.CashAccountId
        };

        var errors = parserIssues ?? [];
        void Invalid(string field, string message, string code = "servicer-statement.field-invalid")
            => errors.Add(Issue(code, "Error", message, normalized.RowId, field));

        var remittance = row.Kind == ServicerStatementKind.Remittance;
        var positionFacts = row.PrincipalOutstanding.HasValue || row.InterestAccruedUnpaid.HasValue || row.FeesAccruedUnpaid.HasValue
            || row.PenaltyAccruedUnpaid.HasValue || row.CommitmentAvailable.HasValue;
        var paymentFacts = row.GrossAmount.HasValue || row.PrincipalAmount.HasValue || row.InterestAmount.HasValue
            || row.FeeAmount.HasValue || row.PenaltyAmount.HasValue || row.SourceEventId is not null
            || row.CorrectsSourceEventId is not null || row.SuggestedApplyMode.HasValue;
        if (row.Kind != request.Kind || row.Kind == ServicerStatementKind.Mixed || (remittance ? positionFacts : paymentFacts))
        {
            Invalid("kind", "Supply a pure remittance or a pure position statement.", "servicer-statement.mixed-intake-blocked");
        }

        if (row.Currency is { } currency && !Enum.IsDefined(currency))
            Invalid("currency", "Unknown currency.");
        if (row.SuggestedApplyMode is { } mode && !Enum.IsDefined(mode))
            Invalid("suggestedApplyMode", "Unknown apply mode.");
        if (row.SourceEventId is { } source && !RemittanceIdentity.IsOpaqueId(source))
            Invalid("sourceEventId", "Invalid source event ID.");
        if (row.SourceRevision is { } revision && !RemittanceIdentity.IsOpaqueId(revision))
            Invalid("sourceRevision", "Invalid source revision.");
        if (row.CorrectsSourceEventId is { } prior && (!RemittanceIdentity.IsOpaqueId(prior)
            || row.SourceEventId is null || string.Equals(row.SourceEventId, prior, StringComparison.Ordinal)))
            Invalid("correctsSourceEventId", "A predecessor must identify a different source event.");
        if (remittance && (row.Currency is null || Enum.IsDefined(row.Currency.Value)))
            errors.AddRange(RemittanceIdentity.ValidateAmounts(normalized, row.Currency ?? CurrencyCode.Other));

        return normalized with
        {
            Status = errors.Count == 0 ? ServicerStatementRowStatus.Mapped : ServicerStatementRowStatus.Rejected,
            RowHash = csvHash ?? LegacyRowHash(normalized),
            RawPayloadJson = evidence ?? JsonSerializer.Serialize(supplied, JsonOptions),
            Issues = errors
        };
    }

    // Frozen v1 shape and property order. Do not serialize the evolving DTO here. Even a new
    // property whose value is null would silently defeat legacy duplicate evidence.
    private static string LegacyRowHash(ServicerStatementRowDto row)
        => ComputeHash(JsonSerializer.Serialize(new
        {
            row.RowId,
            row.Kind,
            RowNumber = 0,
            Status = ServicerStatementRowStatus.Mapped,
            LoanId = (Guid?)null,
            SecurityId = (Guid?)null,
            row.SecuritySymbol,
            row.ExternalLoanReference,
            row.ServicerLoanNumber,
            row.BorrowerReference,
            row.FundAccountId,
            row.CashAccountId,
            row.StatementDate,
            row.EffectiveDate,
            row.SettlementDate,
            row.PrincipalOutstanding,
            row.InterestAccruedUnpaid,
            row.FeesAccruedUnpaid,
            row.PenaltyAccruedUnpaid,
            row.CommitmentAvailable,
            row.GrossAmount,
            row.PrincipalAmount,
            row.InterestAmount,
            row.FeeAmount,
            row.PenaltyAmount,
            row.Currency,
            row.ExternalRef,
            RowHash = string.Empty,
            RawPayloadJson = string.Empty,
            SuggestedApplyMode = (ServicerStatementApplyMode?)null,
            Issues = Array.Empty<ServicerStatementValidationIssueDto>(),
            EvidenceRoute = (string?)null
        }, JsonOptions));

    // This format supports one physical line per row. Reject malformed quotes instead of shifting
    // the amount or source ID into a neighbouring column.
    private static List<string> SplitCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var closed = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"' && quoted && i + 1 < line.Length && line[i + 1] == '"')
            {
                current.Append('"');
                i++;
            }
            else if (ch == '"' && !closed && (quoted || current.Length == 0))
            {
                closed = quoted;
                quoted = !quoted;
            }
            else if (ch == ',' && !quoted)
            {
                values.Add(current.ToString());
                current.Clear();
                closed = false;
            }
            else if (closed || ch is '"' or '\r')
            {
                throw new FormatException("Invalid CSV quoting or line break.");
            }
            else
            {
                current.Append(ch);
            }
        }

        if (quoted)
            throw new FormatException("Unterminated quoted CSV field.");

        values.Add(current.ToString());
        return values;
    }
}
