using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;

/// <summary>The pure result of reading one trial-balance file under one declared interpretation.</summary>
public sealed record ParsedTrialBalanceFile(
    string ContentSha256,
    string InterpretationSha256,
    int SourceRowCount,
    int RejectedRowCount,
    IReadOnlyList<TrialBalanceFileRowDto> Rows,
    IReadOnlyList<TrialBalanceFileCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<TrialBalanceFileIssueDto> Issues)
{
    public bool HasErrors => Issues.Any(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Error);

    public IReadOnlyList<string> IncomeStatementAccountCodes => Rows
        .Where(static row => row.AccountType is "Revenue" or "Expense")
        .Select(static row => row.AccountCode)
        .ToArray();
}

/// <summary>
/// Reads <c>meridian.trial-balance</c> v1 CSV text. It performs no I/O and never evaluates cell
/// content: amounts are invariant decimals only, a blank amount is missing (never zero), account
/// types are stated by the source, and a trial balance is accepted whole or not at all because a
/// partial trial balance is not a trial balance.
/// </summary>
public static partial class TrialBalanceFileParser
{
    public const int MaxContentBytes = 5 * 1024 * 1024;
    public const int MaxDataRows = 50_000;
    public const int MaxLineBytes = 64 * 1024;
    public const int MaxTextLength = 256;

    [GeneratedRegex(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex InvariantDecimal();

    [GeneratedRegex(@"^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyCode();

    public static ParsedTrialBalanceFile Parse(TrialBalanceFileRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var content = request.Content ?? string.Empty;
        var issues = new List<TrialBalanceFileIssueDto>();
        var contentSha = Sha256Digest.ComputeUtf8(content);
        var interpretationSha = ComputeInterpretationSha(request, contentSha);

        ParsedTrialBalanceFile Fail(params TrialBalanceFileIssueDto[] extra)
        {
            issues.AddRange(extra);
            return new(contentSha, interpretationSha, 0, 0, [], [], issues);
        }

        ValidateRequest(request, issues);
        if (Encoding.UTF8.GetByteCount(content) > MaxContentBytes)
            return Fail(Error("FILE_TOO_LARGE", $"The file exceeds the {MaxContentBytes / (1024 * 1024)} MiB trial-balance limit."));

        var lines = CsvLineSplitter.SplitLines(content, MaxDataRows + 1, MaxLineBytes, out var lineTooLong);
        if (lineTooLong)
            return Fail(Error("LINE_TOO_LONG", $"A line exceeds the {MaxLineBytes / 1024} KiB limit."));
        var nonEmpty = lines.Select(static (line, index) => (Line: line, Number: index + 1))
            .Where(static pair => !string.IsNullOrWhiteSpace(pair.Line))
            .ToArray();
        if (nonEmpty.Length == 0)
            return Fail(Error("EMPTY_FILE", "The file has no header row."));
        if (nonEmpty.Length - 1 > MaxDataRows)
            return Fail(Error("TOO_MANY_ROWS", $"The file exceeds the {MaxDataRows:N0}-row trial-balance limit."));

        IReadOnlyList<string> header;
        try
        {
            header = CsvLineSplitter.Split(nonEmpty[0].Line).Select(static cell => cell.Trim()).ToArray();
        }
        catch (FormatException ex)
        {
            return Fail(Error("CSV_INVALID_SYNTAX", ex.Message, nonEmpty[0].Number));
        }

        var columns = ResolveColumns(request, header, issues);
        if (columns is null)
            return Fail();

        var rows = new List<TrialBalanceFileRowDto>();
        var rejected = 0;
        var seenAccounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (line, number) in nonEmpty.Skip(1))
        {
            var rowIssues = new List<TrialBalanceFileIssueDto>();
            IReadOnlyList<string> cells;
            try
            {
                cells = CsvLineSplitter.Split(line);
            }
            catch (FormatException ex)
            {
                issues.Add(Error("CSV_INVALID_SYNTAX", ex.Message, number));
                rejected++;
                continue;
            }

            if (cells.Count != header.Count)
            {
                issues.Add(Error("COLUMN_COUNT_MISMATCH", $"The row has {cells.Count} cells; the header has {header.Count}.", number));
                rejected++;
                continue;
            }

            var row = ReadRow(request, columns, cells, number, rowIssues);
            if (row is not null && seenAccounts.TryGetValue(row.AccountCode, out var firstRow))
            {
                rowIssues.Add(Error("DUPLICATE_ACCOUNT",
                    $"Account '{row.AccountCode}' already appears on row {firstRow}; balances are never aggregated across rows.",
                    number, TrialBalanceFileSchema.AccountCode));
            }

            issues.AddRange(rowIssues);
            if (row is null || rowIssues.Any(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Error))
            {
                rejected++;
                continue;
            }

            seenAccounts[row.AccountCode] = number;
            rows.Add(row);
        }

        var totals = rows.GroupBy(static row => row.Currency, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group =>
            {
                var debit = group.Sum(static row => row.Debit);
                var credit = group.Sum(static row => row.Credit);
                return new TrialBalanceFileCurrencyTotalDto(group.Key, group.Count(), debit, credit, debit - credit, debit == credit);
            })
            .ToArray();
        foreach (var total in totals.Where(static total => !total.Balanced))
        {
            issues.Add(Error("UNBALANCED_CURRENCY",
                $"{total.Currency} debits {total.Debit.ToString(CultureInfo.InvariantCulture)} do not equal credits {total.Credit.ToString(CultureInfo.InvariantCulture)} (difference {total.Difference.ToString(CultureInfo.InvariantCulture)}).",
                Field: TrialBalanceFileSchema.Currency));
        }

        if (nonEmpty.Length == 1)
            issues.Add(Error("EMPTY_TRIAL_BALANCE", "The file has a header but no account rows."));

        ValidateRetainedEarnings(request, rows, issues);
        if (rejected > 0)
            issues.Add(Error("ROWS_REJECTED",
                $"{rejected} row(s) were rejected. A trial balance is accepted whole: correct the rejected rows and preview the file again."));

        return new(contentSha, interpretationSha, nonEmpty.Length - 1, rejected, rows, totals, issues);
    }

    /// <summary>
    /// Hashes the bytes together with every interpretation decision and the destination scope, so a
    /// preview of one reading can never authorize a different reading of the same file.
    /// </summary>
    public static string ComputeInterpretationSha(TrialBalanceFileRequestDto request, string contentSha)
    {
        var map = (request.ColumnMap ?? new Dictionary<string, string>())
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{pair.Key}={pair.Value}");
        var canonical = string.Join('\n',
            $"schema={TrialBalanceFileSchema.SchemaId}.v{TrialBalanceFileSchema.SchemaVersion}",
            $"content={contentSha}",
            $"fund={request.FundProfileId?.Trim()}",
            $"book={request.LedgerBookId?.ToString("D") ?? "none"}",
            $"period={request.PeriodStart:yyyy-MM-dd}..{request.PeriodEnd:yyyy-MM-dd}",
            $"scope={request.BalanceScope}",
            $"sign={request.SignConvention}",
            $"fiscal-year-start={request.FiscalYearStart?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none"}",
            $"retained-earnings={request.RetainedEarningsAccountCode?.Trim() ?? "none"}",
            $"source-system={request.SourceSystem?.Trim() ?? "none"}",
            $"tenant={request.TenantId?.Trim() ?? "none"}",
            $"company={request.CompanyId?.Trim() ?? "none"}",
            $"map={string.Join('|', map)}");
        return Sha256Digest.ComputeUtf8(canonical);
    }

    private static void ValidateRequest(TrialBalanceFileRequestDto request, List<TrialBalanceFileIssueDto> issues)
    {
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            issues.Add(Error("MISSING_SCOPE", "A fund profile is required: a trial balance always belongs to one entity scope."));
        if (request.PeriodEnd < request.PeriodStart)
            issues.Add(Error("INVALID_PERIOD", "The period ends before it starts."));
        if (request.BalanceScope == TrialBalanceFileBalanceScopeDto.CumulativeBalances)
        {
            if (request.FiscalYearStart is not { } fiscalYearStart)
                issues.Add(Error("MISSING_FISCAL_YEAR_START",
                    "Cumulative balances need the fiscal-year start so revenue and expense balances can be compared on the same basis."));
            else if (fiscalYearStart > request.PeriodEnd)
                issues.Add(Error("INVALID_FISCAL_YEAR_START", "The fiscal-year start is after the period end."));
        }
        else if (request.FiscalYearStart is not null || !string.IsNullOrWhiteSpace(request.RetainedEarningsAccountCode))
        {
            issues.Add(Error("BASIS_NOT_APPLICABLE",
                "A fiscal-year start and retained-earnings account apply to cumulative balances only, not to period activity."));
        }
    }

    private sealed record ColumnIndexes(
        int AccountCode, int AccountName, int AccountType, int Currency, int AsOfDate,
        int Debit, int Credit, int Balance, int SchemaVersion, int ExternalAccountId, int SourceRecordId);

    private static ColumnIndexes? ResolveColumns(
        TrialBalanceFileRequestDto request, IReadOnlyList<string> header, List<TrialBalanceFileIssueDto> issues)
    {
        var duplicates = header.Where(static cell => cell.Length > 0)
            .GroupBy(static cell => cell, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToArray();
        if (duplicates.Length > 0)
        {
            issues.Add(Error("DUPLICATE_HEADER", $"The header repeats column(s): {string.Join(", ", duplicates)}.", 1));
            return null;
        }

        var map = request.ColumnMap ?? new Dictionary<string, string>();
        foreach (var field in map.Keys.Where(field => !TrialBalanceFileSchema.MappableFields.Contains(field, StringComparer.Ordinal)))
            issues.Add(Error("UNKNOWN_MAPPED_FIELD", $"'{field}' is not a meridian.trial-balance v1 field.", Field: field));
        if (map.Values.Where(static value => !string.IsNullOrWhiteSpace(value))
                .GroupBy(static value => value.Trim(), StringComparer.OrdinalIgnoreCase).Any(static group => group.Count() > 1))
            issues.Add(Error("AMBIGUOUS_COLUMN_MAP", "Two fields are mapped to the same source column."));

        var failed = false;
        int Find(string field, bool required)
        {
            var mapped = map.TryGetValue(field, out var source) && !string.IsNullOrWhiteSpace(source);
            var name = mapped ? source!.Trim() : field;
            for (var index = 0; index < header.Count; index++)
            {
                if (string.Equals(header[index], name, StringComparison.OrdinalIgnoreCase))
                    return index;
            }

            if (mapped)
            {
                issues.Add(Error("MAPPED_COLUMN_MISSING",
                    $"The column map binds '{field}' to '{name}', which the file does not contain. The source layout may have changed; review the map.", 1, field));
                failed = true;
            }
            else if (required)
            {
                issues.Add(Error("MISSING_COLUMN", $"Required column '{field}' is missing and not mapped.", 1, field));
                failed = true;
            }

            return -1;
        }

        var signed = request.SignConvention != TrialBalanceFileSignConventionDto.DebitCreditColumns;
        var columns = new ColumnIndexes(
            Find(TrialBalanceFileSchema.AccountCode, true),
            Find(TrialBalanceFileSchema.AccountName, true),
            Find(TrialBalanceFileSchema.AccountType, true),
            Find(TrialBalanceFileSchema.Currency, true),
            Find(TrialBalanceFileSchema.AsOfDate, true),
            Find(TrialBalanceFileSchema.Debit, !signed),
            Find(TrialBalanceFileSchema.Credit, !signed),
            Find(TrialBalanceFileSchema.Balance, signed),
            Find(TrialBalanceFileSchema.SchemaVersionField, false),
            Find(TrialBalanceFileSchema.ExternalAccountId, false),
            Find(TrialBalanceFileSchema.SourceRecordId, false));
        if (signed && (columns.Debit >= 0 || columns.Credit >= 0))
            issues.Add(Warning("AMOUNT_COLUMNS_IGNORED",
                "The file also has debit/credit columns; under the declared signed-balance convention only 'balance' is read."));
        if (!signed && columns.Balance >= 0)
            issues.Add(Warning("AMOUNT_COLUMNS_IGNORED",
                "The file also has a balance column; under the declared debit/credit convention only 'debit' and 'credit' are read."));

        var bound = new[]
        {
            columns.AccountCode, columns.AccountName, columns.AccountType, columns.Currency, columns.AsOfDate,
            columns.Debit, columns.Credit, columns.Balance, columns.SchemaVersion, columns.ExternalAccountId, columns.SourceRecordId
        }.Where(static index => index >= 0).ToHashSet();
        var unread = header.Where((_, index) => !bound.Contains(index) && header[index].Length > 0).ToArray();
        if (unread.Length > 0)
            issues.Add(Warning("UNMAPPED_COLUMNS",
                $"Column(s) not part of the contract were not read: {string.Join(", ", unread)}."));

        return failed || issues.Any(static issue => issue.Code is "UNKNOWN_MAPPED_FIELD" or "AMBIGUOUS_COLUMN_MAP") ? null : columns;
    }

    private static TrialBalanceFileRowDto? ReadRow(
        TrialBalanceFileRequestDto request, ColumnIndexes columns, IReadOnlyList<string> cells, int number,
        List<TrialBalanceFileIssueDto> issues)
    {
        string Cell(int index) => index < 0 ? string.Empty : cells[index].Trim();

        if (columns.SchemaVersion >= 0 && Cell(columns.SchemaVersion) is { Length: > 0 } version
            && version != TrialBalanceFileSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            issues.Add(Error("UNSUPPORTED_SCHEMA_VERSION",
                $"Schema version '{version}' is not supported; this reader accepts version {TrialBalanceFileSchema.SchemaVersion} only.",
                number, TrialBalanceFileSchema.SchemaVersionField));
            return null;
        }

        var accountCode = RequiredText(Cell(columns.AccountCode), TrialBalanceFileSchema.AccountCode, number, issues);
        var accountName = RequiredText(Cell(columns.AccountName), TrialBalanceFileSchema.AccountName, number, issues);
        var typeText = Cell(columns.AccountType);
        var accountType = TrialBalanceFileSchema.AccountTypes.FirstOrDefault(type => string.Equals(type, typeText, StringComparison.OrdinalIgnoreCase));
        if (accountType is null)
            issues.Add(Error("INVALID_ACCOUNT_TYPE",
                $"Account type '{typeText}' is not one of {string.Join(", ", TrialBalanceFileSchema.AccountTypes)}; it is never inferred from the account name.",
                number, TrialBalanceFileSchema.AccountType));

        var majorUnit = ProviderCurrencyCodes.TryNormalizeMajorUnit(Cell(columns.Currency), out var stated, out var refusal);
        var currency = stated ?? string.Empty;
        if (!majorUnit)
        {
            issues.Add(Error("INVALID_CURRENCY", refusal!, number, TrialBalanceFileSchema.Currency));
        }
        else if (!CurrencyCode().IsMatch(currency))
        {
            issues.Add(Error("INVALID_CURRENCY", $"Currency '{Cell(columns.Currency)}' is not a three-letter ISO 4217 code.", number, TrialBalanceFileSchema.Currency));
        }

        var asOfText = Cell(columns.AsOfDate);
        if (!DateOnly.TryParseExact(asOfText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asOf))
            issues.Add(Error("INVALID_DATE", $"As-of date '{asOfText}' is not an ISO yyyy-MM-dd date.", number, TrialBalanceFileSchema.AsOfDate));
        else if (asOf != request.PeriodEnd)
            issues.Add(Error("AS_OF_DATE_MISMATCH",
                $"As-of date {asOf:yyyy-MM-dd} differs from the declared period end {request.PeriodEnd:yyyy-MM-dd}; balances from another date cannot be compared.",
                number, TrialBalanceFileSchema.AsOfDate));

        var (debit, credit) = ReadAmounts(request.SignConvention, columns, Cell, number, issues);
        var externalId = Cell(columns.ExternalAccountId);
        var sourceRecordId = Cell(columns.SourceRecordId);

        foreach (var (field, value) in new[] { (TrialBalanceFileSchema.AccountCode, accountCode), (TrialBalanceFileSchema.AccountName, accountName) })
        {
            if (value is { Length: > 0 } && value[0] is '=' or '+' or '@')
                issues.Add(Warning("FORMULA_LIKE_TEXT", $"'{field}' starts with '{value[0]}'. It is kept as literal text and never evaluated.", number, field));
        }

        if (accountCode is null || accountName is null || accountType is null || debit is null || credit is null
            || issues.Any(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Error))
            return null;

        return new TrialBalanceFileRowDto(
            number,
            externalId.Length > 0 ? externalId : accountCode,
            accountCode,
            accountName,
            accountType,
            currency,
            debit.Value,
            credit.Value,
            sourceRecordId.Length > 0 ? sourceRecordId : null);
    }

    private static (decimal? Debit, decimal? Credit) ReadAmounts(
        TrialBalanceFileSignConventionDto convention, ColumnIndexes columns, Func<int, string> cell, int number,
        List<TrialBalanceFileIssueDto> issues)
    {
        if (convention == TrialBalanceFileSignConventionDto.DebitCreditColumns)
        {
            var debitText = cell(columns.Debit);
            var creditText = cell(columns.Credit);
            if (debitText.Length == 0 && creditText.Length == 0)
            {
                issues.Add(Error("MISSING_AMOUNT", "Both debit and credit are blank; a missing balance is not treated as zero.", number, TrialBalanceFileSchema.Debit));
                return (null, null);
            }

            var debit = debitText.Length == 0 ? 0m : ParseAmount(debitText, TrialBalanceFileSchema.Debit, number, issues);
            var credit = creditText.Length == 0 ? 0m : ParseAmount(creditText, TrialBalanceFileSchema.Credit, number, issues);
            if (debit is null || credit is null)
                return (null, null);
            if (debit < 0m || credit < 0m)
            {
                issues.Add(Error("NEGATIVE_SIDE_AMOUNT",
                    "Debit and credit columns must be non-negative under the debit/credit convention; declare a signed-balance convention instead.",
                    number, debit < 0m ? TrialBalanceFileSchema.Debit : TrialBalanceFileSchema.Credit));
                return (null, null);
            }

            if (debit > 0m && credit > 0m)
            {
                issues.Add(Error("BOTH_SIDES",
                    "The row carries both a debit and a credit balance; a trial-balance row states one net side.",
                    number, TrialBalanceFileSchema.Debit));
                return (null, null);
            }

            return (debit, credit);
        }

        var balanceText = cell(columns.Balance);
        if (balanceText.Length == 0)
        {
            issues.Add(Error("MISSING_AMOUNT", "The balance is blank; a missing balance is not treated as zero.", number, TrialBalanceFileSchema.Balance));
            return (null, null);
        }

        var balance = ParseAmount(balanceText, TrialBalanceFileSchema.Balance, number, issues);
        if (balance is null)
            return (null, null);
        var debitPositive = convention == TrialBalanceFileSignConventionDto.SignedBalanceDebitPositive;
        var debitSide = debitPositive ? balance.Value >= 0m : balance.Value < 0m;
        var magnitude = Math.Abs(balance.Value);
        return debitSide ? (magnitude, 0m) : (0m, magnitude);
    }

    private static decimal? ParseAmount(string text, string field, int number, List<TrialBalanceFileIssueDto> issues)
    {
        if (InvariantDecimal().IsMatch(text)
            && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            return value;
        issues.Add(Error("INVALID_AMOUNT",
            $"'{text}' is not an invariant decimal (digits, optional leading '-', optional '.' fraction; no grouping, symbols, parentheses or exponents).",
            number, field));
        return null;
    }

    private static string? RequiredText(string value, string field, int number, List<TrialBalanceFileIssueDto> issues)
    {
        if (value.Length == 0)
        {
            issues.Add(Error("MISSING_VALUE", $"'{field}' is required.", number, field));
            return null;
        }

        if (value.Length > MaxTextLength)
        {
            issues.Add(Error("VALUE_TOO_LONG", $"'{field}' exceeds {MaxTextLength} characters.", number, field));
            return null;
        }

        return value;
    }

    private static void ValidateRetainedEarnings(
        TrialBalanceFileRequestDto request, IReadOnlyList<TrialBalanceFileRowDto> rows, List<TrialBalanceFileIssueDto> issues)
    {
        if (request.BalanceScope != TrialBalanceFileBalanceScopeDto.CumulativeBalances)
            return;
        var hasIncomeStatement = rows.Any(static row => row.AccountType is "Revenue" or "Expense");
        var code = request.RetainedEarningsAccountCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            if (hasIncomeStatement)
                issues.Add(Error("MISSING_RETAINED_EARNINGS",
                    "Cumulative balances with revenue or expense accounts need the retained-earnings account that prior-year results roll into."));
            return;
        }

        var account = rows.FirstOrDefault(row => string.Equals(row.AccountCode, code, StringComparison.OrdinalIgnoreCase));
        if (account is null)
            issues.Add(Error("RETAINED_EARNINGS_NOT_IN_FILE", $"Retained-earnings account '{code}' is not a row in the file."));
        else if (account.AccountType != nameof(Meridian.Ledger.LedgerAccountType.Equity))
            issues.Add(Error("RETAINED_EARNINGS_NOT_EQUITY", $"Retained-earnings account '{code}' is declared as {account.AccountType}, not Equity."));
    }

    private static TrialBalanceFileIssueDto Error(string code, string message, int? row = null, string? Field = null)
        => new(code, TrialBalanceFileIssueSeverityDto.Error, message, row, Field);

    private static TrialBalanceFileIssueDto Warning(string code, string message, int? row = null, string? Field = null)
        => new(code, TrialBalanceFileIssueSeverityDto.Warning, message, row, Field);
}
