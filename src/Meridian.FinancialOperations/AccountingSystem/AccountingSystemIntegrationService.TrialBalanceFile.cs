using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;
using Meridian.Ledger;
using Meridian.Storage.Export;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.FinancialOperations.AccountingSystem;

/// <summary>
/// File-based trial-balance exchange (<c>meridian.trial-balance</c> v1). Preview is read-only;
/// acceptance retains the file as external reconciliation evidence and never posts, adjusts or
/// restates the Meridian ledger. Export writes Meridian's posted balances in the same contract.
/// </summary>
public sealed partial class AccountingSystemIntegrationService
{
    private const string TrialBalanceReceiptsCollection = "trial-balance-file-receipts";
    private readonly ConcurrentDictionary<string, TrialBalanceFileReceiptDto> _trialBalanceReceipts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _trialBalanceAcceptGate = new(1, 1);

    /// <summary>Stages a file and reports every row-level and file-level finding. Writes nothing.</summary>
    public async Task<TrialBalanceFilePreviewDto> PreviewTrialBalanceFileAsync(
        TrialBalanceFileRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        RefreshRetainedState();
        var (preview, _) = await StageTrialBalanceFileAsync(request, ct).ConfigureAwait(false);
        return preview;
    }

    /// <summary>
    /// Accepts exactly what was previewed. A different file, interpretation, scope or retained
    /// trial balance yields a different token and is refused until previewed again.
    /// </summary>
    public async Task<TrialBalanceFileAcceptResultDto> AcceptTrialBalanceFileAsync(
        TrialBalanceFileAcceptRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.File);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PreviewToken);

        await _trialBalanceAcceptGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RefreshRetainedState();
            var (preview, parsed) = await StageTrialBalanceFileAsync(request.File, ct).ConfigureAwait(false);
            if (!string.Equals(preview.PreviewToken, request.PreviewToken.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The trial-balance preview is stale: the file, its interpretation, its scope or the retained trial balance changed since it was previewed. Preview again before accepting.");
            if (!preview.CanAccept)
                throw new InvalidOperationException("The trial-balance file has blocking issues and cannot be accepted; resolve them and preview again.");

            var tenantId = NormalizeOptional(request.File.TenantId);
            var companyId = NormalizeOptional(request.File.CompanyId);
            var fundProfileId = NormalizeFundProfileId(request.File.FundProfileId);
            var importKey = ImportKey(TrialBalanceFileSchema.ProviderId, fundProfileId, request.File.LedgerBookId, tenantId, companyId);
            if (preview.Classification == TrialBalanceFileClassificationDto.Unchanged)
            {
                var current = CurrentTrialBalanceReceipt(fundProfileId, request.File.LedgerBookId, tenantId, companyId)!;
                return new TrialBalanceFileAcceptResultDto(current, _latestImports[importKey], AlreadyAccepted: true);
            }

            var provider = _providers.First(candidate =>
                string.Equals(candidate.ProviderId, TrialBalanceFileSchema.ProviderId, StringComparison.OrdinalIgnoreCase));
            var receiptId = $"tbr-{preview.PreviewToken[..24]}";
            var acceptedAt = DateTimeOffset.UtcNow;
            var detail = BuildTrialBalanceImport(request.File, parsed, receiptId, fundProfileId, acceptedAt, tenantId, companyId);
            var normalized = NormalizeImportedDetail(
                provider,
                new AccountingSystemImportRequestDto(
                    TrialBalanceFileSchema.ProviderId,
                    fundProfileId,
                    request.File.LedgerBookId,
                    request.File.PeriodStart,
                    request.File.PeriodEnd,
                    PersistPreview: true,
                    tenantId,
                    companyId),
                detail,
                tenantId,
                companyId);
            normalized = normalized with
            {
                Summary = normalized.Summary with { SourceConnectionId = LocalSourceId(TrialBalanceFileSchema.ProviderId) }
            };
            var receipt = new TrialBalanceFileReceiptDto(
                receiptId,
                normalized.Summary.ImportId,
                fundProfileId,
                request.File.LedgerBookId,
                request.File.PeriodStart,
                request.File.PeriodEnd,
                request.File.BalanceScope,
                request.File.SignConvention,
                string.IsNullOrWhiteSpace(request.File.FileName) ? "trial-balance.csv" : request.File.FileName.Trim(),
                NormalizeOptional(request.File.SourceSystem),
                preview.ContentSha256,
                preview.InterpretationSha256,
                preview.PreviewToken,
                request.Actor.Trim(),
                acceptedAt,
                preview.Classification,
                preview.Classification == TrialBalanceFileClassificationDto.Revision ? preview.RetainedContentSha256 : null,
                parsed.Rows,
                parsed.CurrencyTotals,
                preview.Issues.Where(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Warning).ToArray(),
                tenantId,
                companyId)
            {
                FiscalYearStart = request.File.FiscalYearStart,
                RetainedEarningsAccountCode = NormalizeOptional(request.File.RetainedEarningsAccountCode),
                ColumnMap = request.File.ColumnMap ?? new Dictionary<string, string>()
            };

            // Evidence first: if the process stops before the import is published, the receipt is
            // retained, and previewing and accepting the same file again republishes it instead of losing it.
            await RetainAsync(TrialBalanceReceiptsCollection, _trialBalanceReceipts, receiptId, receipt, ct).ConfigureAwait(false);
            await RetainAsync(ImportsCollection, _latestImports, importKey, normalized, ct).ConfigureAwait(false);
            return new TrialBalanceFileAcceptResultDto(receipt, normalized, AlreadyAccepted: false);
        }
        finally
        {
            _trialBalanceAcceptGate.Release();
        }
    }

    /// <summary>Every accepted file for a scope, newest first, including superseded revisions.</summary>
    public IReadOnlyList<TrialBalanceFileReceiptDto> ListTrialBalanceFileReceipts(
        string? fundProfileId,
        Guid? ledgerBookId,
        string? tenantId = null,
        string? companyId = null)
    {
        RefreshRetainedState();
        var fund = NormalizeFundProfileId(fundProfileId);
        var tenant = NormalizeOptional(tenantId);
        var company = NormalizeOptional(companyId);
        return _trialBalanceReceipts.Values
            .Where(receipt => SameTrialBalanceScope(receipt, fund, ledgerBookId, tenant, company))
            .OrderByDescending(static receipt => receipt.AcceptedAtUtc)
            .ThenBy(static receipt => receipt.ReceiptId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Writes Meridian's posted balances for one ledger book in the v1 contract, on the same basis
    /// the external-GL reconciliation compares against. Read-only.
    /// </summary>
    public async Task<TrialBalanceFileExportDto> ExportTrialBalanceFileAsync(
        TrialBalanceFileExportRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (_ledgerJournalStore is null)
            throw new InvalidOperationException("No ledger store is configured; there are no posted balances to export.");
        if (request.PeriodEnd < request.PeriodStart)
            throw new ArgumentException("The period ends before it starts.", nameof(request));
        var cumulative = request.BalanceScope == TrialBalanceFileBalanceScopeDto.CumulativeBalances;
        if (cumulative && request.FiscalYearStart is not { } fiscalYearStart)
            throw new ArgumentException("Cumulative balances need the fiscal-year start.", nameof(request));
        if (cumulative && request.FiscalYearStart > request.PeriodEnd)
            throw new ArgumentException("The fiscal-year start is after the period end.", nameof(request));
        if (!cumulative && (request.FiscalYearStart is not null || !string.IsNullOrWhiteSpace(request.RetainedEarningsAccountCode)))
            throw new ArgumentException("A fiscal-year start and retained-earnings account apply to cumulative balances only.", nameof(request));

        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var book = await _ledgerJournalStore.GetLedgerBookAsync(request.LedgerBookId, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"Ledger book '{request.LedgerBookId:D}' was not found.", nameof(request));
        if (!string.Equals(book.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The ledger book belongs to a different fund profile.", nameof(request));

        var accountTypes = await LoadLedgerAccountTypesAsync(book, request.PeriodEnd, ct).ConfigureAwait(false);
        var retainedEarnings = NormalizeOptional(request.RetainedEarningsAccountCode);
        var incomeCodes = accountTypes.Where(static pair => pair.Value is LedgerAccountType.Revenue or LedgerAccountType.Expense)
            .Select(static pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        if (cumulative && incomeCodes.Length > 0 && retainedEarnings is null)
            throw new ArgumentException("Cumulative balances with revenue or expense accounts need the retained-earnings account.", nameof(request));
        if (retainedEarnings is not null)
        {
            if (accountTypes.TryGetValue(retainedEarnings, out var reType) && reType != LedgerAccountType.Equity)
                throw new ArgumentException($"Retained-earnings account '{retainedEarnings}' is a {reType} account, not Equity.", nameof(request));
            accountTypes.TryAdd(retainedEarnings, LedgerAccountType.Equity);
        }

        var scope = new AccountingSystemImportSummaryDto(
            "trial-balance-export", TrialBalanceFileSchema.ProviderId, TrialBalanceFileSchema.ProviderDisplayName,
            fundProfileId, book.LedgerBookId, AccountingSystemImportStateDto.Previewed, request.PeriodStart, request.PeriodEnd,
            DateTimeOffset.UtcNow, 0, 0, 0, [], [])
        {
            TrialBalanceBasis = cumulative ? new AccountingSystemTrialBalanceBasisDto(request.FiscalYearStart!.Value, incomeCodes, retainedEarnings) : null
        };
        var totals = await LoadMeridianTotalsAsync(scope, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        var neutralized = 0;
        string Text(string value)
        {
            var escaped = SpreadsheetFormulaGuard.EscapeCsvCell(value);
            if (escaped.TrimStart('"').StartsWith('\'') && !value.StartsWith('\''))
                neutralized++;
            return escaped;
        }

        var builder = new StringBuilder();
        builder.Append(string.Join(',', TrialBalanceFileSchema.CanonicalColumns)).Append('\n');
        var rows = new List<TrialBalanceFileRowDto>();
        var rowNumber = 1;
        foreach (var (code, total) in totals.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (!accountTypes.TryGetValue(code, out var type))
                throw new InvalidOperationException($"Ledger account '{code}' has no account type; the trial balance cannot state it.");
            var net = total.Debit - total.Credit;
            var debit = net > 0m ? net : 0m;
            var credit = net < 0m ? -net : 0m;
            rowNumber++;
            rows.Add(new TrialBalanceFileRowDto(rowNumber, code, code, code, type.ToString(), book.BaseCurrency, debit, credit));
            builder.Append(string.Join(',',
                TrialBalanceFileSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture),
                Text(code),
                Text(code),
                type.ToString(),
                book.BaseCurrency,
                debit.ToString(CultureInfo.InvariantCulture),
                credit.ToString(CultureInfo.InvariantCulture),
                request.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Text(code),
                string.Empty)).Append('\n');
        }

        var content = builder.ToString();
        var limitations = new List<string>
        {
            $"Balances are in the ledger book's functional currency ({book.BaseCurrency}); transaction-currency amounts are not represented in v1.",
            "Account codes and names are Meridian ledger account names; no external chart-of-accounts mapping is applied.",
            "Journal-level history, dimensions and evidence references are not part of the trial-balance contract; use general-ledger.v1 for journal detail.",
            "Each account is written as one net debit or credit balance; gross debit and credit activity is not represented."
        };
        if (cumulative)
            limitations.Add("Period-close journals are excluded and pre-fiscal-year revenue and expense are rolled into retained earnings, the same basis reconciliation uses.");
        if (neutralized > 0)
            limitations.Add($"{neutralized} text cell(s) began with a formula character and were prefixed with an apostrophe; a re-import reads them as literal text including the apostrophe.");

        var currencyTotals = rows.Count == 0
            ? Array.Empty<TrialBalanceFileCurrencyTotalDto>()
            : [new TrialBalanceFileCurrencyTotalDto(book.BaseCurrency, rows.Count, rows.Sum(static r => r.Debit), rows.Sum(static r => r.Credit),
                rows.Sum(static r => r.Debit) - rows.Sum(static r => r.Credit), rows.Sum(static r => r.Debit) == rows.Sum(static r => r.Credit))];
        var fileName = $"trial-balance_{SanitizeId(fundProfileId)}_{book.LedgerBookId:N}_{request.PeriodEnd:yyyyMMdd}";
        var parquet = request.IncludeParquet
            ? await ExactDecimalParquetTable.WriteAsync(TrialBalanceFileSchema.CanonicalColumns, rows.Select(row => (IReadOnlyList<string>)
                [
                    TrialBalanceFileSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), row.AccountCode, row.AccountCode, row.AccountType, row.Currency,
                    row.Debit.ToString(CultureInfo.InvariantCulture), row.Credit.ToString(CultureInfo.InvariantCulture),
                    request.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row.AccountCode, string.Empty
                ]).ToArray(), new HashSet<string>(StringComparer.Ordinal) { "debit", "credit" },
                new() { ["schemaId"] = TrialBalanceFileSchema.SchemaId, ["ledgerBookId"] = book.LedgerBookId.ToString("D"), ["balanceScope"] = request.BalanceScope.ToString() }, ct).ConfigureAwait(false)
            : null;
        return new TrialBalanceFileExportDto(
            TrialBalanceFileSchema.SchemaId,
            TrialBalanceFileSchema.SchemaVersion,
            fundProfileId,
            book.LedgerBookId,
            request.PeriodStart,
            request.PeriodEnd,
            request.BalanceScope,
            book.BaseCurrency,
            fileName + ".csv",
            content,
            Sha256Digest.ComputeUtf8(content),
            rows.Count,
            currencyTotals,
            limitations)
        {
            Parquet = parquet is null ? null : new(fileName + ".parquet", Convert.ToBase64String(parquet), Sha256Digest.Compute(parquet))
        };
    }

    private async Task<(TrialBalanceFilePreviewDto Preview, ParsedTrialBalanceFile Parsed)> StageTrialBalanceFileAsync(
        TrialBalanceFileRequestDto request,
        CancellationToken ct)
    {
        var parsed = TrialBalanceFileParser.Parse(request);
        var issues = parsed.Issues.ToList();
        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var tenantId = NormalizeOptional(request.TenantId);
        var companyId = NormalizeOptional(request.CompanyId);

        if (!_providers.Any(provider => string.Equals(provider.ProviderId, TrialBalanceFileSchema.ProviderId, StringComparison.OrdinalIgnoreCase)))
            issues.Add(new("PROVIDER_NOT_REGISTERED", TrialBalanceFileIssueSeverityDto.Error,
                "The trial-balance file source is not registered in this host, so an accepted file could not be reconciled."));

        if (request.LedgerBookId is { } ledgerBookId && _ledgerJournalStore is not null)
        {
            var book = await _ledgerJournalStore.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false);
            if (book is null)
                issues.Add(new("LEDGER_BOOK_NOT_FOUND", TrialBalanceFileIssueSeverityDto.Error, $"Ledger book '{ledgerBookId:D}' was not found."));
            else if (!string.Equals(book.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
                issues.Add(new("LEDGER_BOOK_SCOPE_MISMATCH", TrialBalanceFileIssueSeverityDto.Error,
                    "The ledger book belongs to a different fund profile; a trial balance cannot be attached outside its entity scope."));
            else
            {
                if (request.BalanceScope == TrialBalanceFileBalanceScopeDto.CumulativeBalances
                    && book.AccountingBasis is not (AccountingBasisKindDto.Primary or AccountingBasisKindDto.Gaap))
                    issues.Add(new("UNSUPPORTED_BOOK_BASIS", TrialBalanceFileIssueSeverityDto.Error,
                        $"Cumulative accrual balances reconcile only against a Primary or Gaap book; this book is {book.AccountingBasis}."));
                foreach (var currency in parsed.CurrencyTotals.Select(static total => total.Currency)
                             .Where(currency => !string.Equals(currency, book.BaseCurrency, StringComparison.OrdinalIgnoreCase)))
                    issues.Add(new("FOREIGN_CURRENCY_BALANCES", TrialBalanceFileIssueSeverityDto.Warning,
                        $"{currency} balances differ from the book currency {book.BaseCurrency}; reconciliation reports them as currency variances and never converts them."));
            }
        }

        var current = CurrentTrialBalanceReceipt(fundProfileId, request.LedgerBookId, tenantId, companyId);
        var samePeriod = _trialBalanceReceipts.Values
            .Where(receipt => SameTrialBalanceScope(receipt, fundProfileId, request.LedgerBookId, tenantId, companyId)
                && receipt.PeriodEnd == request.PeriodEnd)
            .OrderByDescending(static receipt => receipt.AcceptedAtUtc)
            .FirstOrDefault();
        var importKey = ImportKey(TrialBalanceFileSchema.ProviderId, fundProfileId, request.LedgerBookId, tenantId, companyId);
        var currentPublished = current is not null && _latestImports.TryGetValue(importKey, out var published)
            && string.Equals(published.Summary.ImportId, current.ImportId, StringComparison.Ordinal);
        TrialBalanceFileClassificationDto classification;
        if (current is not null && currentPublished && current.InterpretationSha256 == parsed.InterpretationSha256)
            classification = TrialBalanceFileClassificationDto.Unchanged;
        else if (samePeriod is not null && samePeriod.InterpretationSha256 != parsed.InterpretationSha256)
            classification = TrialBalanceFileClassificationDto.Revision;
        else
            classification = TrialBalanceFileClassificationDto.New;
        if (classification == TrialBalanceFileClassificationDto.Revision)
            issues.Add(new("SUPERSEDES_ACCEPTED_FILE", TrialBalanceFileIssueSeverityDto.Warning,
                $"A different file was accepted for {request.PeriodEnd:yyyy-MM-dd} on {samePeriod!.AcceptedAtUtc:yyyy-MM-dd HH:mm} UTC. Accepting replaces it for reconciliation; its receipt and rows stay retained."));

        // Binding the token to the retained destination state makes a preview stale once anyone
        // else accepts a trial balance for the same scope.
        var destination = current is null ? "none" : $"{current.ReceiptId}|{currentPublished}";
        var token = Sha256Digest.ComputeUtf8($"{parsed.InterpretationSha256}\n{destination}");
        var canAccept = !issues.Any(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Error);
        return (new TrialBalanceFilePreviewDto(
            TrialBalanceFileSchema.SchemaId,
            TrialBalanceFileSchema.SchemaVersion,
            TrialBalanceFileSchema.ProviderId,
            fundProfileId,
            request.LedgerBookId,
            request.PeriodStart,
            request.PeriodEnd,
            request.BalanceScope,
            request.SignConvention,
            parsed.ContentSha256,
            parsed.InterpretationSha256,
            token,
            canAccept,
            classification,
            classification == TrialBalanceFileClassificationDto.Revision ? samePeriod!.ContentSha256 : current?.ContentSha256,
            parsed.SourceRowCount,
            parsed.RejectedRowCount,
            parsed.Rows,
            parsed.CurrencyTotals,
            issues), parsed);
    }

    private static AccountingSystemImportDetailDto BuildTrialBalanceImport(
        TrialBalanceFileRequestDto request,
        ParsedTrialBalanceFile parsed,
        string receiptId,
        string fundProfileId,
        DateTimeOffset acceptedAt,
        string? tenantId,
        string? companyId)
    {
        string RowEvidence(TrialBalanceFileRowDto row) => $"trial-balance-file:{parsed.ContentSha256}:row:{row.RowNumber}";
        var chart = parsed.Rows.Select(row => new AccountingSystemChartAccountDto(
            row.ExternalAccountId, row.AccountCode, row.AccountName, row.AccountType, row.Currency, IsActive: true,
            EvidenceRef: RowEvidence(row))).ToArray();
        var lines = parsed.Rows.Select(row => new AccountingSystemTrialBalanceLineDto(
            row.ExternalAccountId, row.AccountCode, row.AccountName, row.AccountType, row.Debit, row.Credit, row.Currency,
            request.PeriodEnd, RowEvidence(row))).ToArray();
        AccountingSystemTrialBalanceBasisDto? basis = null;
        if (request.BalanceScope == TrialBalanceFileBalanceScopeDto.CumulativeBalances)
        {
            var income = parsed.IncomeStatementAccountCodes;
            var retained = string.IsNullOrWhiteSpace(request.RetainedEarningsAccountCode)
                ? null
                : parsed.Rows.First(row => string.Equals(row.AccountCode, request.RetainedEarningsAccountCode.Trim(), StringComparison.OrdinalIgnoreCase)).AccountCode;
            basis = new AccountingSystemTrialBalanceBasisDto(request.FiscalYearStart!.Value, income, retained);
        }

        var summary = new AccountingSystemImportSummaryDto(
            $"tb-file-{parsed.ContentSha256[..16]}-{receiptId[4..12]}",
            TrialBalanceFileSchema.ProviderId,
            TrialBalanceFileSchema.ProviderDisplayName,
            fundProfileId,
            request.LedgerBookId,
            AccountingSystemImportStateDto.Imported,
            request.PeriodStart,
            request.PeriodEnd,
            acceptedAt,
            chart.Length,
            0,
            lines.Length,
            [$"trial-balance-file:sha256:{parsed.ContentSha256}", $"trial-balance-file:receipt:{receiptId}"],
            parsed.Issues.Where(static issue => issue.Severity == TrialBalanceFileIssueSeverityDto.Warning)
                .Select(static issue => $"{issue.Code}: {issue.Message}").ToArray(),
            tenantId,
            companyId)
        {
            TrialBalanceBasis = basis
        };
        return new AccountingSystemImportDetailDto(summary, chart, [], lines);
    }

    private async Task<Dictionary<string, LedgerAccountType>> LoadLedgerAccountTypesAsync(
        Meridian.Storage.Ledger.LedgerBookRecord book, DateOnly periodEnd, CancellationToken ct)
    {
        var types = new Dictionary<string, LedgerAccountType>(StringComparer.OrdinalIgnoreCase);
        var periods = await _ledgerJournalStore!.ListPeriodsAsync(
            ledgerBookId: book.LedgerBookId, fundProfileId: book.FundProfileId, ct: ct).ConfigureAwait(false);
        foreach (var period in periods.Where(period => period.StartDate <= periodEnd))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var record in await _ledgerJournalStore.GetByPeriodAsync(period.PeriodId, ct).ConfigureAwait(false))
            {
                foreach (var line in record.Entry.Lines)
                {
                    if (types.TryGetValue(line.Account.Name, out var existing) && existing != line.Account.AccountType)
                        throw new InvalidOperationException($"Ledger account '{line.Account.Name}' is recorded as both {existing} and {line.Account.AccountType}.");
                    types[line.Account.Name] = line.Account.AccountType;
                }
            }
        }

        return types;
    }

    private TrialBalanceFileReceiptDto? CurrentTrialBalanceReceipt(
        string fundProfileId, Guid? ledgerBookId, string? tenantId, string? companyId)
        => _trialBalanceReceipts.Values
            .Where(receipt => SameTrialBalanceScope(receipt, fundProfileId, ledgerBookId, tenantId, companyId))
            .OrderByDescending(static receipt => receipt.AcceptedAtUtc)
            .FirstOrDefault();

    private static bool SameTrialBalanceScope(
        TrialBalanceFileReceiptDto receipt, string fundProfileId, Guid? ledgerBookId, string? tenantId, string? companyId)
        => string.Equals(receipt.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase)
            && receipt.LedgerBookId == ledgerBookId
            && string.Equals(receipt.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(receipt.CompanyId, companyId, StringComparison.OrdinalIgnoreCase);
}
