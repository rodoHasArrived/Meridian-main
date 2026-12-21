using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Field = Meridian.FinancialOperations.Reconciliation.StatementCanonicalField;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Bank CSV uses only explicit column names and aliases. No guessed money or date mappings.</summary>
internal static partial class BankStatementCsv
{
    private const string Connector = CsvStatementConnector.ConnectorId;

    internal static StatementParseResult Parse(StatementSourceDocument document, StatementMappingProfileDocument profile,
        StatementIngressLimits limits, CancellationToken ct)
    {
        var csv = profile.Csv!;
        var options = csv.Bank!;
        var sourceDigest = Sha256Digest.Compute(document.Content.Span);
        var executed = StatementMappingExecutionEvidence.ForProfile(Connector, profile);
        var issues = new List<StatementParseIssue>();
        var headers = Array.Empty<string>();
        var mappings = new List<StatementColumnMapping>();
        var fingerprint = new StatementFormatFingerprint(sourceDigest, [], csv.Delimiter);
        StatementParseResult Refuse(StatementParseIssue issue) =>
            new(Connector, profile.ProfileId, headers, mappings, [], [issue], fingerprint)
            { ExecutedMappingFingerprint = executed };

        var errors = StatementMappingProfileLoader.Validate(profile);
        if (errors.Count > 0)
            return Refuse(StatementParseIssue.Error("BANK_PROFILE_INVALID", errors[0]));
        if (document.Content.Length > limits.MaxDocumentBytes)
            return Refuse(limits.DocumentTooLarge(document.Content.Length));

        var decoder = options.Encoding switch
        {
            "utf-16le" => new UnicodeEncoding(false, true, true),
            "utf-16be" => new UnicodeEncoding(true, true, true),
            "iso-8859-1" => Encoding.Latin1,
            _ => new UTF8Encoding(false, true)
        };
        string content;
        try
        { content = decoder.GetString(document.Content.Span); }
        catch (DecoderFallbackException)
        {
            return Refuse(StatementParseIssue.Error("BANK_ENCODING", "The file does not use the selected character encoding."));
        }

        var lines = CsvLineSplitter.SplitLines(content, limits.MaxDocumentLines + 1, limits.MaxLineBytes,
            out var overlong, csv.Quote[0]);
        if (overlong)
            return Refuse(limits.LineTooLong(lines.Count + 1));
        if (lines.Count > limits.MaxDocumentLines && (lines.Count > limits.MaxDocumentLines + 1 || lines[^1].Length > 0))
            return Refuse(limits.TooManyLines(limits.MaxDocumentLines));
        var first = 0;
        while (first < lines.Count && string.IsNullOrWhiteSpace(lines[first]))
            first++;
        if (first == lines.Count)
            return Refuse(StatementParseIssue.Error("EMPTY_FILE", "The bank statement contains no rows."));
        IReadOnlyList<string> Split(int i) => CsvLineSplitter.Split(lines[i], csv.Delimiter[0], csv.Quote[0]);
        try
        { headers = Split(first).Select(c => c.Trim()).ToArray(); }
        catch (FormatException)
        {
            return Refuse(StatementParseIssue.Error("CSV_INVALID_SYNTAX", "The header is malformed.", first + 1));
        }
        if (headers.Any(h => h.Length == 0 || h.Any(char.IsControl)) ||
            headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            return Refuse(StatementParseIssue.Error("BANK_HEADER_INVALID", "Bank headers must be unique and nonblank.", first + 1));
        fingerprint = fingerprint with { NormalizedColumns = headers.Select(h => h.ToLowerInvariant()).ToArray() };
        var columns = new Dictionary<Field, int>();
        var names = new Dictionary<string, (Field Field, bool Alias)>(StringComparer.OrdinalIgnoreCase);
        var required = new List<Field>();
        foreach (var field in profile.Fields)
        {
            var key = Enum.Parse<Field>(field.CanonicalField, true);
            names.Add(field.SourceColumn.Trim(), (key, false));
            foreach (var alias in field.Aliases ?? [])
                names.Add(alias.Trim(), (key, true));
            if (field.Required && key is not (Field.Debit or Field.Credit))
                required.Add(key);
        }
        for (var i = 0; i < headers.Length; i++)
        {
            if (!names.TryGetValue(headers[i], out var match))
            {
                mappings.Add(new(headers[i], null, StatementMappingConfidence.Unmapped, 0, "Unused bank column."));
                continue;
            }
            if (!columns.TryAdd(match.Field, i))
                return Refuse(StatementParseIssue.Error("BANK_AMBIGUOUS_MAPPING",
                    "Multiple source columns claim the same bank field.", first + 1, match.Field.ToString()));
            mappings.Add(new(headers[i], match.Field, match.Alias ? StatementMappingConfidence.Alias : StatementMappingConfidence.Exact,
                1, match.Alias ? "Declared alias." : "Declared source column."));
        }
        foreach (var field in profile.Fields)
        {
            var key = Enum.Parse<Field>(field.CanonicalField, true);
            if (!columns.ContainsKey(key) && (field.Required ||
                key is Field.TradeDate or Field.Currency or Field.CashAmount or Field.Debit or Field.Credit))
                return Refuse(StatementParseIssue.Error("BANK_MISSING_COLUMN", "Map the missing source column.", first + 1, field.CanonicalField));
        }

        var culture = string.IsNullOrWhiteSpace(profile.Culture) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(profile.Culture);
        var mapper = new RowMapper(profile, culture, columns, required, document.ExternalAccountId);
        var records = new List<StatementCanonicalRecord>();
        var sourceLines = new List<int>();
        var rejected = new Dictionary<int, string?>();
        var duplicates = new Dictionary<int, int>();
        var ids = new Dictionary<string, BankStatementSourceRowDto>(StringComparer.Ordinal);
        var sequences = new HashSet<int>();
        var drift = StatementMappingProfileCatalog.CheckDrift(profile, fingerprint);
        var received = 0;
        string? currency = null;
        int? revision = null;
        var date = document.BankStatementDate;
        var declaredRevision = false;
        for (var i = first + 1; i < lines.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            if (++received > limits.MaxRecords)
                return Refuse(limits.TooManyRecords());
            if (issues.Count >= limits.MaxDiagnostics)
                return Refuse(limits.TooManyDiagnostics());
            IReadOnlyList<string> values;
            try
            { values = Split(i); }
            catch (FormatException)
            {
                return Refuse(StatementParseIssue.Error("CSV_INVALID_SYNTAX", "Malformed quoting or a null character.", i + 1));
            }
            if (values.Count != headers.Length)
                return Refuse(StatementParseIssue.Error("BANK_ROW_WIDTH", "Row width differs from the header.", i + 1));
            if (mapper.Read(values, i + 1, out var row) is { } issue)
            {
                if (issue.Code == "ACCOUNT_SCOPE_MISMATCH")
                    return Refuse(issue);
                issues.Add(issue);
                rejected.Add(i + 1, columns.TryGetValue(Field.Account, out var account) ? values[account].Trim() : null);
                continue;
            }
            var source = row!.BankSource!;
            if (document.ExpectedBankCurrency is { } expectedCurrency &&
                !string.Equals(expectedCurrency, row.Currency, StringComparison.OrdinalIgnoreCase))
                return Refuse(StatementParseIssue.Error("BANK_CURRENCY_MISMATCH",
                    "The statement currency differs from the account.", i + 1, "Currency"));
            if (records.Count > 0 && !string.Equals(records[0].Account, row.Account, StringComparison.OrdinalIgnoreCase))
                return Refuse(StatementParseIssue.Error("ACCOUNT_SCOPE_MISMATCH", "Separate statements by bank account.", i + 1));
            if (source.StatementDate is { } statement && date.HasValue && date != statement ||
                revision.HasValue && source.Revision != revision || currency is not null && currency != row.Currency)
                return Refuse(StatementParseIssue.Error("BANK_SCOPE_CONFLICT",
                    "Rows must share the same statement date, revision and currency.", i + 1));
            currency = row.Currency;
            revision = source.Revision;
            date ??= source.StatementDate;
            declaredRevision |= columns.TryGetValue(Field.StatementRevision, out var column) && !string.IsNullOrWhiteSpace(values[column]);
            if (row.ExternalTransactionId is { } id && !ids.TryAdd(id, source))
            {
                var prior = ids[id];
                if (prior.RowDigest != source.RowDigest)
                    return Refuse(StatementParseIssue.Error("BANK_ID_CONFLICT",
                        "The same transaction ID has conflicting data.", i + 1, "ExternalTransactionId"));
                duplicates.Add(i + 1, prior.RowNumber);
                continue;
            }
            if (!sequences.Add(source.Sequence))
                return Refuse(StatementParseIssue.Error("BANK_SEQUENCE_CONFLICT", "Duplicate line sequence.", i + 1, "LineSequence"));
            records.Add(row);
            sourceLines.Add(i + 1);
        }

        if (received == 0)
            return Refuse(StatementParseIssue.Error("EMPTY_FILE", "A bank statement must contain activity."));
        if (declaredRevision && !date.HasValue)
            return Refuse(StatementParseIssue.Error("BANK_DATE_REQUIRED", "A revision must identify its statement date."));
        if (records.Count > 0)
            date ??= records.Max(r => r.SettlementDate > r.TradeDate ? r.SettlementDate.Value : r.TradeDate);
        if (records.Any(row => row.TradeDate > date))
            return Refuse(StatementParseIssue.Error("BANK_DATE_CONFLICT",
                "The statement cannot close before its last booking date."));

        var normalized = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            date,
            revision,
            currency,
            document.ExternalAccountId,
            rows = records.Select(r => r.BankSource),
            rejected = rejected.Keys,
            duplicates,
            diagnostics = issues.Select(issue => new { issue.RowNumber, issue.Code, issue.Field })
        }));
        var terminal = rejected.Count > 0 ? null : records.MaxBy(r => r.BankSource!.Sequence)?.BankSource?.RunningBalance;
        if (!TryTotal(records, true, out var inflows) || !TryTotal(records, false, out var outflows))
            return Refuse(StatementParseIssue.Error("BANK_TOTAL_PRECISION", "The bank total cannot be represented exactly."));
        var summary = new BankStatementPreviewDto(profile.ProfileId, options.Version, executed, sourceDigest, normalized,
            date, revision ?? 1, currency, received, records.Count, duplicates.Count, rejected.Count,
            inflows, outflows, terminal, drift is not null);
        return new(Connector, profile.ProfileId, headers, mappings, records, issues, fingerprint)
        {
            BankStatement = summary,
            BankDuplicates = duplicates,
            CsvSourceLines = sourceLines,
            CsvRejectedAccounts = rejected,
            ExecutedMappingFingerprint = executed
        };
    }

    // Each accepted movement fits numeric(24,6). A long statement can exceed decimal precision
    // even when a rounded decimal sum would still be in range.
    internal static bool TryTotal(IEnumerable<StatementCanonicalRecord> records, bool positive, out decimal result)
    {
        const int scale = 1_000_000;
        Int128 total = 0;
        foreach (var row in records)
            if ((row.CashAmount > 0) == positive)
                total += (Int128)(Math.Abs(row.CashAmount) * scale);
        var whole = (decimal)(total / scale);
        var fraction = (decimal)(total % scale) / scale;
        result = whole + fraction;
        return result - whole == fraction;
    }
}
