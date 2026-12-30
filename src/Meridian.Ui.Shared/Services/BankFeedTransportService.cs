using System.Globalization;
using Meridian.Application.Integrations;
using System.Text;
using Meridian.Contracts.Etl;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using System.Text.Json;

namespace Meridian.Ui.Shared.Services;

public enum BankFeedTransportKind
{
    LocalFile = 0,
    Sftp = 1,
    PlaidApi = 2
}

public sealed record BankFeedScheduleDefinition(
    string ScheduleId,
    BankFeedTransportKind TransportKind,
    TimeSpan Interval,
    DateTimeOffset? LastRunAtUtc,
    Guid? AccountId = null,
    string? BankName = null,
    EtlSourceDefinition? Source = null,
    string? PlaidItemId = null,
    DateOnly? StatementDate = null,
    string? Notes = null,
    bool IsBackfill = false,
    string RequestedBy = "bank-feed-scheduler",
    string? TenantId = null, string? CompanyId = null, string? MappingProfileId = null, int? ProfileVersion = null);

public sealed record BankFeedTransportRunResult(
    string ScheduleId,
    BankFeedTransportKind TransportKind,
    bool Ran,
    bool Success,
    DateTimeOffset EvaluatedAtUtc,
    int FilesProcessed,
    int BankStatementLinesImported,
    int ApiItemsSynced,
    IReadOnlyList<Guid> ImportedBatchIds,
    IReadOnlyList<string> Errors)
{
    public static BankFeedTransportRunResult Skipped(
        BankFeedScheduleDefinition schedule,
        DateTimeOffset evaluatedAtUtc,
        string reason)
        => new(
            schedule.ScheduleId,
            schedule.TransportKind,
            Ran: false,
            Success: true,
            EvaluatedAtUtc: evaluatedAtUtc,
            FilesProcessed: 0,
            BankStatementLinesImported: 0,
            ApiItemsSynced: 0,
            ImportedBatchIds: [],
            Errors: [reason]);
}

/// <summary>
/// Runs scheduled bank-feed transport and parses received statements into import batches.
/// </summary>
public sealed partial class BankFeedTransportService
{
    private readonly IFundAccountService _fundAccountService;
    private readonly IReadOnlyList<IEtlSourceReader> _sourceReaders;
    private readonly IPlaidIngestionService? _plaidIngestionService;
    private readonly StatementPublicationCoordinator? _statements;
    private readonly StatementMappingProfileCatalog? _profiles;
    private readonly IFundProfileTenancyRegistry? _tenancy;

    public BankFeedTransportService(
        IFundAccountService fundAccountService,
        IEnumerable<IEtlSourceReader> sourceReaders,
        IPlaidIngestionService? plaidIngestionService = null,
        StatementPublicationCoordinator? statements = null, StatementMappingProfileCatalog? profiles = null,
        IFundProfileTenancyRegistry? tenancy = null)
    {
        _fundAccountService = fundAccountService;
        _sourceReaders = sourceReaders.ToArray();
        _plaidIngestionService = plaidIngestionService;
        _statements = statements;
        _profiles = profiles;
        _tenancy = tenancy;
    }

    public bool IsDue(BankFeedScheduleDefinition schedule, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.Interval <= TimeSpan.Zero)
        {
            return true;
        }

        return schedule.LastRunAtUtc is null || schedule.LastRunAtUtc.Value.Add(schedule.Interval) <= nowUtc;
    }

    public async Task<BankFeedTransportRunResult> RunIfDueAsync(
        BankFeedScheduleDefinition schedule,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (!IsDue(schedule, nowUtc))
        {
            return BankFeedTransportRunResult.Skipped(
                schedule,
                nowUtc,
                $"Next run is due after {schedule.LastRunAtUtc!.Value.Add(schedule.Interval):O}.");
        }

        return schedule.TransportKind switch
        {
            BankFeedTransportKind.LocalFile or BankFeedTransportKind.Sftp => await RunFileTransportAsync(schedule, nowUtc, ct).ConfigureAwait(false),
            BankFeedTransportKind.PlaidApi => await RunPlaidTransportAsync(schedule, nowUtc, ct).ConfigureAwait(false),
            _ => new BankFeedTransportRunResult(
                schedule.ScheduleId,
                schedule.TransportKind,
                Ran: true,
                Success: false,
                EvaluatedAtUtc: nowUtc,
                FilesProcessed: 0,
                BankStatementLinesImported: 0,
                ApiItemsSynced: 0,
                ImportedBatchIds: [],
                Errors: [$"Unsupported bank feed transport kind '{schedule.TransportKind}'."]
            )
        };
    }

    private async Task<BankFeedTransportRunResult> RunFileTransportAsync(
        BankFeedScheduleDefinition schedule,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        if (schedule.AccountId is not { } accountId)
        {
            return Failed(schedule, nowUtc, "File bank feed schedules require a target bank account id.");
        }

        if (schedule.Source is null)
        {
            return Failed(schedule, nowUtc, "File bank feed schedules require a source definition.");
        }

        var requiredSourceKind = schedule.TransportKind == BankFeedTransportKind.Sftp
            ? EtlSourceKind.Sftp
            : EtlSourceKind.Local;
        if (schedule.Source.Kind != requiredSourceKind)
        {
            return Failed(schedule, nowUtc, $"Schedule source kind '{schedule.Source.Kind}' does not match transport kind '{schedule.TransportKind}'.");
        }

        var account = await _fundAccountService.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null || account.AccountId != accountId)
        {
            return Failed(schedule, nowUtc, $"Bank account '{accountId:D}' was not found.");
        }

        if (account.AccountType != AccountTypeDto.Bank)
        {
            return Failed(schedule, nowUtc, "File bank feed schedules can only target bank accounts.");
        }

        if (_statements is not null && (string.IsNullOrWhiteSpace(schedule.TenantId) ||
            string.IsNullOrWhiteSpace(schedule.CompanyId) || !account.IsActive ||
            account.OperationalStatus != AccountOperationalStatusDto.Active))
            return Failed(schedule, nowUtc, "File schedules require an active account and its tenant and company.");

        if (_statements is not null)
        {
            if (_tenancy is null || account.FundId is not { } fund || fund == Guid.Empty)
                return Failed(schedule, nowUtc, "An authorized fund is required for scheduled bank files.");
            var owner = await _tenancy.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
            if (owner is null || !owner.IsHeldBy(schedule.TenantId) ||
                !string.Equals(owner.CompanyId, schedule.CompanyId, StringComparison.OrdinalIgnoreCase))
                return Failed(schedule, nowUtc, "The schedule is outside the bank account's ownership scope.");
        }

        var reader = _sourceReaders.FirstOrDefault(candidate => candidate.Kind == schedule.Source.Kind);
        if (reader is null)
        {
            return Failed(schedule, nowUtc, $"No ETL source reader is registered for bank feed source kind '{schedule.Source.Kind}'.");
        }

        var files = await reader.ListFilesAsync(schedule.Source, ct).ConfigureAwait(false);
        var filesProcessed = 0;
        var linesImported = 0;
        var importedBatchIds = new List<Guid>();
        var errors = new List<string>();
        var jobId = $"bank-feed-{schedule.ScheduleId}-{nowUtc:yyyyMMddHHmmss}";

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var staged = await reader.StageFileAsync(jobId, schedule.Source, file, ct).ConfigureAwait(false);
                if (_statements is not null && new FileInfo(staged.StagedPath).Length > StatementIngressLimits.Default.MaxDocumentBytes)
                    throw new InvalidDataException("This file exceeds the statement upload limit.");
                var fileBytes = await File.ReadAllBytesAsync(staged.StagedPath, ct).ConfigureAwait(false);
                var bankName = string.IsNullOrWhiteSpace(schedule.BankName)
                    ? account.BankDetails?.BankName ?? account.Institution ?? "Bank feed"
                    : schedule.BankName!.Trim();
                BankStatementCsvImportMappingResult mapped;
                if (_statements is null && schedule.MappingProfileId is null)
                {
                    var id = BankStatementCsvImportMapper.BuildBatchId(fileBytes, accountId, bankName, schedule.StatementDate);
                    mapped = await BankStatementCsvImportMapper.PreferRetainedAsync(_fundAccountService, accountId,
                        BankStatementCsvImportMapper.Parse(fileBytes, accountId, id, schedule.StatementDate),
                        () => Task.FromResult(BankStatementCsvImportMapper.Parse(
                            fileBytes, accountId, id, schedule.StatementDate, retainedReplay: true)), ct).ConfigureAwait(false);
                }
                else
                {
                    if (_profiles is null || _statements is null)
                        throw new InvalidOperationException("Scheduled bank mappings require the statement publication store.");
                    var review = await BankStatementCsvImportMapper.ReviewAsync(_profiles, fileBytes, account, bankName,
                        schedule.StatementDate, schedule.MappingProfileId, schedule.TenantId, schedule.CompanyId, ct).ConfigureAwait(false);
                    mapped = await BankStatementCsvImportMapper.PreferRetainedAsync(_fundAccountService, accountId, review.Mapping,
                        async () => (await BankStatementCsvImportMapper.ReviewAsync(_profiles, fileBytes, account, bankName,
                            schedule.StatementDate, schedule.MappingProfileId, schedule.TenantId, schedule.CompanyId, ct,
                            retainedReplay: true).ConfigureAwait(false)).Mapping, ct).ConfigureAwait(false);
                    if (mapped.BankStatement is { } summary && (summary.DriftDetected ||
                        summary.ProfileVersion != (schedule.ProfileVersion ?? 1)))
                        throw new InvalidDataException("Review the statement columns and approved profile version before retrying.");
                }
                var errorIssues = mapped.Issues
                    .Where(static issue => string.Equals(issue.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (errorIssues.Length > 0)
                {
                    errors.Add($"{file.Name}: {string.Join("; ", errorIssues.Select(FormatIssue))}");
                    continue;
                }

                if (mapped.Lines.Count == 0)
                {
                    errors.Add($"{file.Name}: The bank statement CSV did not contain any transaction rows.");
                    continue;
                }

                var retainedReference = $"Retained source: {staged.StagedPath}";
                var notes = string.IsNullOrWhiteSpace(schedule.Notes)
                    ? retainedReference
                    : $"{schedule.Notes.Trim()} | {retainedReference}";
                BankStatementBatchDto batch;
                if (_statements is not null)
                {
                    var request = mapped.ToRequest(account, fileBytes, bankName, schedule.TenantId,
                        schedule.CompanyId, schedule.RequestedBy, null);
                    var delivery = await _statements.ImportFileAsync(account, request, mapped.Source!,
                        schedule.TransportKind.ToString(), ct).ConfigureAwait(false);
                    batch = delivery.Batch;
                    await _profiles!.RecordAcceptedFingerprintAsync(mapped.BankStatement!.ProfileId, mapped.Fingerprint!,
                        ct, mapped.BankStatement.ProfileDigest).ConfigureAwait(false);
                }
                else
                {
                    batch = await _fundAccountService
                        .IngestBankStatementAsync(
                            new IngestBankStatementRequest(
                                mapped.Lines[0].BatchId,
                                accountId,
                                mapped.StatementDate!.Value,
                                bankName,
                                notes,
                                mapped.Lines,
                                schedule.RequestedBy,
                                schedule.IsBackfill,
                                mapped.StatementRevision),
                            ct)
                        .ConfigureAwait(false);
                }

                filesProcessed++;
                linesImported += batch.LineCount;
                importedBatchIds.Add(batch.BatchId);

                if (schedule.Source.DeleteAfterSuccess && schedule.Source.Kind == EtlSourceKind.Local && File.Exists(file.Path))
                {
                    // A later file may already have replaced the staged one while this delivery ran.
                    if (new FileInfo(file.Path).Length == fileBytes.Length &&
                        Sha256Digest.Compute(await File.ReadAllBytesAsync(file.Path, ct).ConfigureAwait(false)) == Sha256Digest.Compute(fileBytes))
                        File.Delete(file.Path);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{file.Name}: {ex.Message}");
            }
        }

        return new BankFeedTransportRunResult(
            schedule.ScheduleId,
            schedule.TransportKind,
            Ran: true,
            Success: errors.Count == 0,
            EvaluatedAtUtc: nowUtc,
            FilesProcessed: filesProcessed,
            BankStatementLinesImported: linesImported,
            ApiItemsSynced: 0,
            ImportedBatchIds: importedBatchIds,
            Errors: errors);
    }

    private async Task<BankFeedTransportRunResult> RunPlaidTransportAsync(
        BankFeedScheduleDefinition schedule,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        if (_plaidIngestionService is null)
        {
            return Failed(schedule, nowUtc, "Plaid ingestion service is not registered for API bank feed schedules.");
        }

        if (string.IsNullOrWhiteSpace(schedule.PlaidItemId))
        {
            return Failed(schedule, nowUtc, "Plaid API bank feed schedules require a Plaid item id.");
        }

        var command = new Guid(Sha256Digest.ComputeBytesUtf8(
            $"scheduled:{schedule.ScheduleId}:{schedule.PlaidItemId.Trim()}:{schedule.LastRunAtUtc?.UtcTicks ?? nowUtc.UtcTicks}")[..16]);
        var result = await _plaidIngestionService
            .SyncItemAsync(new PlaidSyncRequest(schedule.PlaidItemId.Trim(), SyncInvestments: false, SyncIdentity: false, RequestedBy: schedule.RequestedBy)
            { CommandId = command }, ct).ConfigureAwait(false);
        if (result.TransactionSync is { } sync && (sync.Status != FinancialSyncStatus.Completed || sync.ReceiptId is null))
            return Failed(schedule, nowUtc, $"Financial synchronization {sync.RunId} is {sync.Status}.");
        if (result.StreamOutcomes?.Any(pair => pair.Value != FinancialSyncStatus.Completed) == true)
            return Failed(schedule, nowUtc, "One or more requested financial streams did not complete.");

        return new BankFeedTransportRunResult(
            schedule.ScheduleId,
            schedule.TransportKind,
            Ran: true,
            Success: result.Warnings.Count == 0,
            EvaluatedAtUtc: nowUtc,
            FilesProcessed: 0,
            BankStatementLinesImported: result.BankStatementLinesIngested,
            ApiItemsSynced: 1,
            ImportedBatchIds: [],
            Errors: result.Warnings);
    }

    private static BankFeedTransportRunResult Failed(
        BankFeedScheduleDefinition schedule,
        DateTimeOffset nowUtc,
        string error)
        => new(
            schedule.ScheduleId,
            schedule.TransportKind,
            Ran: true,
            Success: false,
            EvaluatedAtUtc: nowUtc,
            FilesProcessed: 0,
            BankStatementLinesImported: 0,
            ApiItemsSynced: 0,
            ImportedBatchIds: [],
            Errors: [error]);

    private static string FormatIssue(DataUploadValidationIssueDto issue)
        => issue.RowNumber is { } row
            ? $"row {row.ToString(CultureInfo.InvariantCulture)} {issue.Field}: {issue.Message}"
            : $"{issue.Field}: {issue.Message}";
}

internal static class BankStatementCsvImportMapper
{
    internal static async Task<(BankStatementUploadPreviewDto Preview, BankStatementCsvImportMappingResult Mapping)>
        ReviewAsync(StatementMappingProfileCatalog catalog, byte[] fileBytes, AccountSummaryDto account, string bankName,
        DateOnly? statementDate, string? profileId, string? tenantId, string? companyId, CancellationToken ct,
        bool retainedReplay = false)
    {
        profileId = string.IsNullOrWhiteSpace(profileId) ? StatementBuiltInProfiles.BankCsvV1ProfileId : profileId.Trim();
        var document = new StatementSourceDocument("statement.csv", fileBytes, profileId, account.AccountCode)
        { BankStatementDate = statementDate, RetainedReplay = retainedReplay };
        var parse = await new CsvStatementConnector(catalog).ParseAsync(document, ct).ConfigureAwait(false);
        var summary = parse.BankStatement;
        var issues = parse.Issues.Select(i => new DataUploadValidationIssueDto(i.Severity, i.Field ?? i.Code, i.Message, i.RowNumber)).ToList();
        if (summary is null && !parse.HasErrors)
            issues.Add(new("Error", "mappingProfileId", "Select a bank CSV profile.", null));
        if (summary?.Currency is { } currency && !string.Equals(currency, account.BaseCurrency, StringComparison.OrdinalIgnoreCase))
            issues.Add(new("Error", "currency", "The statement currency differs from the bank account.", null));
        foreach (var row in parse.Records)
        {
            if (!BankStatementLineDto.CanRetainAmount(row.CashAmount))
                issues.Add(UnretainableAmount("amount", row.BankSource?.RowNumber));
            if (row.BankSource?.RunningBalance is { } balance && !BankStatementLineDto.CanRetainAmount(balance))
                issues.Add(UnretainableAmount("closing_balance", row.BankSource.RowNumber));
        }
        if (summary?.DriftDetected == true)
            issues.Add(new("Warning", "headers", "The bank changed its columns. Review the mappings before importing.", null));
        var previewId = summary is null || parse.Records.Count == 0 || issues.Any(i => i.Severity == "Error") ? null :
            Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                tenantId,
                companyId,
                account.AccountId,
                StatementAccountScope.From(account, tenantId ?? "", companyId ?? "").AccountBindingDigest,
                account.EntityId,
                account.AccountCode,
                account.BaseCurrency,
                bankName,
                statementDate,
                statement = summary with { DriftDetected = false }
            }));
        var implicitDate = parse.Records.Select(r => r.BankSource?.StatementDate).FirstOrDefault(d => d.HasValue)
            ?? parse.Records.Select(r => r.SettlementDate > r.TradeDate ? r.SettlementDate.Value : r.TradeDate).Cast<DateOnly?>().Max();
        var batch = statementDate is { } declared && declared != implicitDate
            ? BankStatementLineIdentity.Batch(account.AccountId, bankName, Sha256Digest.Compute(fileBytes), declared)
            : BuildBatchId(fileBytes, account.AccountId, bankName);
        var lines = summary is null ? [] : parse.Records.Select(row =>
        {
            var source = row.BankSource!;
            var reference = source.Reference;
            var lineId = BankStatementLineIdentity.Line(batch, source.RowNumber, row.TradeDate, row.SettlementDate ?? row.TradeDate,
                row.CashAmount, row.Currency!, row.ActivityType, reference, row.Description ?? row.ActivityType);
            return new BankStatementLineDto(lineId, batch, account.AccountId, row.TradeDate, row.SettlementDate ?? row.TradeDate,
                row.CashAmount, row.Currency!, row.ActivityType, row.Description ?? row.ActivityType, reference, source.RunningBalance,
                source.Sequence);
        }).ToArray();
        var sample = lines.Take(10).Select(line => line with
        {
            StatementAsOfDate = summary?.StatementDate,
            StatementRevision = summary?.Revision
        }).ToArray();
        return (new(previewId, account.AccountId, summary, sample, issues),
            new(lines, summary?.StatementDate, issues, summary?.Revision ?? 1)
            { Source = parse, BankStatement = summary, Fingerprint = parse.Fingerprint });
    }

    /// <summary>
    /// Returns <paramref name="current"/>, or the reading a file had when it was imported if current rules
    /// refuse it and every line of that reading is already retained for the account. A re-delivery of a
    /// retained <c>GBp</c> file then resolves to its batch. A new file is still refused.
    /// </summary>
    internal static async Task<BankStatementCsvImportMappingResult> PreferRetainedAsync(IFundAccountService accounts, Guid accountId,
        BankStatementCsvImportMappingResult current, Func<Task<BankStatementCsvImportMappingResult>> readAsRetained, CancellationToken ct)
    {
        if (!HasErrors(current))
            return current;
        var replay = await readAsRetained().ConfigureAwait(false);
        if (HasErrors(replay) || replay.Lines.Count == 0)
            return current;
        var retained = (await accounts.GetBankStatementLinesAsync(accountId, ct: ct).ConfigureAwait(false))
            .Select(static line => line.LineId).ToHashSet();
        if (!replay.Lines.All(line => retained.Contains(line.LineId)))
            return current;
        return replay with
        {
            Issues = [.. replay.Issues, new DataUploadValidationIssueDto("Warning", "currency",
                "This file was already imported, but it states a minor unit such as pence and its amounts were read as major units, so they may be 100 times too large. Correct the retained lines before relying on them.",
                RowNumber: null)]
        };

        static bool HasErrors(BankStatementCsvImportMappingResult result) => result.Issues.Any(static issue =>
            string.Equals(issue.Severity, "Error", StringComparison.OrdinalIgnoreCase));
    }

    private static DataUploadValidationIssueDto UnretainableAmount(string field, int? rowNumber)
        => new("Error", field, "The value is too large or has more than six decimal places.", RowNumber: rowNumber);

    private static readonly string[] RequiredFields =
    [
        "transaction_date",
        "amount",
        "currency",
        "transaction_type",
        "description"
    ];

    public static Guid BuildBatchId(byte[] fileBytes, Guid accountId, string bankName) =>
        BankStatementLineIdentity.Batch(accountId, bankName, Sha256Digest.Compute(fileBytes));

    /// <summary>
    /// Batch identity for an import whose statement date may be declared outside the file. A
    /// declared date that differs from the date the file itself implies is a different statement
    /// authority, so it gets its own batch; otherwise the legacy byte-derived identity is kept so
    /// duplicate detection against earlier imports still holds.
    /// </summary>
    public static Guid BuildBatchId(byte[] fileBytes, Guid accountId, string bankName, DateOnly? declaredStatementDate)
    {
        var legacy = BuildBatchId(fileBytes, accountId, bankName);
        if (declaredStatementDate is not { } declared)
            return legacy;
        // The earlier reading keeps rows stated in a minor unit, so a batch retained from one keeps its identity.
        var implied = Parse(fileBytes, accountId, legacy, retainedReplay: true).StatementDate;
        return implied == declared ? legacy :
            BankStatementLineIdentity.Batch(accountId, bankName, Sha256Digest.Compute(fileBytes), declared);
    }

    /// <param name="declaredStatementDate">Statement as-of date from the upload form or schedule;
    /// takes precedence over a <c>statement_date</c> column.</param>
    public static BankStatementCsvImportMappingResult Parse(
        byte[] fileBytes,
        Guid accountId,
        Guid batchId,
        DateOnly? declaredStatementDate = null,
        bool retainedReplay = false)
    {
        using var stream = new MemoryStream(fileBytes);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var issues = new List<DataUploadValidationIssueDto>();
        var lines = new List<BankStatementLineDto>();
        var acceptedSequences = new HashSet<int>();
        int? statementRevision = null;
        var revisionDeclared = false;
        DateOnly? csvStatementDate = null;
        var headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
        {
            issues.Add(new DataUploadValidationIssueDto("Error", "header", "The CSV file must include a header row.", RowNumber: 1));
            return new BankStatementCsvImportMappingResult(lines, StatementDate: null, issues);
        }

        var headers = SplitCsvLine(headerLine)
            .Select(static header => header.Trim())
            .ToArray();
        var headerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < headers.Length; index++)
        {
            if (!string.IsNullOrWhiteSpace(headers[index]))
            {
                headerIndex[headers[index]] = index;
            }
        }

        foreach (var field in RequiredFields)
        {
            if (!headerIndex.ContainsKey(field))
            {
                issues.Add(new DataUploadValidationIssueDto(
                    "Error",
                    field,
                    $"Required field '{field}' is missing from the bank statement header.",
                    RowNumber: 1));
            }
        }

        var lineNumber = 1;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var values = SplitCsvLine(line);
            if (values.Count != headers.Length)
            {
                issues.Add(new DataUploadValidationIssueDto(
                    "Error",
                    "row",
                    $"Row has {values.Count.ToString(CultureInfo.InvariantCulture)} values for {headers.Length.ToString(CultureInfo.InvariantCulture)} headers.",
                    RowNumber: lineNumber));
                continue;
            }

            if (!TryReadRequiredValue(headerIndex, values, "transaction_date", lineNumber, issues, out var transactionDateValue) ||
                !TryReadRequiredValue(headerIndex, values, "amount", lineNumber, issues, out var amountValue) ||
                !TryReadRequiredValue(headerIndex, values, "currency", lineNumber, issues, out var currencyValue) ||
                !TryReadRequiredValue(headerIndex, values, "transaction_type", lineNumber, issues, out var transactionType) ||
                !TryReadRequiredValue(headerIndex, values, "description", lineNumber, issues, out var description))
            {
                continue;
            }

            if (!TryParseDate(transactionDateValue, out var transactionDate))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "transaction_date", "Transaction date must use YYYY-MM-DD format.", RowNumber: lineNumber));
                continue;
            }

            var valueDateValue = ReadValue(headerIndex, values, "value_date");
            var valueDate = transactionDate;
            if (!string.IsNullOrWhiteSpace(valueDateValue) && !TryParseDate(valueDateValue, out valueDate))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "value_date", "Value date must use YYYY-MM-DD format.", RowNumber: lineNumber));
                continue;
            }

            if (!TryParseDecimal(amountValue, out var amount))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "amount", "Amount must be a signed decimal value.", RowNumber: lineNumber));
                continue;
            }

            if (!BankStatementLineDto.CanRetainAmount(amount))
            {
                issues.Add(UnretainableAmount("amount", lineNumber));
                continue;
            }

            decimal? closingBalance = null;
            var closingBalanceValue = ReadValue(headerIndex, values, "closing_balance");
            if (!string.IsNullOrWhiteSpace(closingBalanceValue))
            {
                if (!TryParseDecimal(closingBalanceValue, out var parsedClosingBalance))
                {
                    issues.Add(new DataUploadValidationIssueDto("Error", "closing_balance", "Closing balance must be a decimal value.", RowNumber: lineNumber));
                    continue;
                }

                if (!BankStatementLineDto.CanRetainAmount(parsedClosingBalance))
                {
                    issues.Add(UnretainableAmount("closing_balance", lineNumber));
                    continue;
                }

                closingBalance = parsedClosingBalance;
            }

            var reference = ReadValue(headerIndex, values, "reference");
            var sequenceValue = ReadValue(headerIndex, values, "line_sequence");
            var sequence = lineNumber - 1;
            if (!string.IsNullOrWhiteSpace(sequenceValue)
                && (!int.TryParse(sequenceValue, NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence <= 0))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "line_sequence", "Line sequence must be a positive integer.", RowNumber: lineNumber));
                continue;
            }
            var statementDateValue = ReadValue(headerIndex, values, "statement_date");
            if (!string.IsNullOrWhiteSpace(statementDateValue))
            {
                if (!TryParseDate(statementDateValue, out var rowStatementDate))
                {
                    issues.Add(new DataUploadValidationIssueDto("Error", "statement_date", "Statement date must use YYYY-MM-DD format.", RowNumber: lineNumber));
                    continue;
                }
                if (csvStatementDate.HasValue && csvStatementDate != rowStatementDate)
                {
                    issues.Add(new DataUploadValidationIssueDto("Error", "statement_date", "Every row in a statement must declare the same statement date.", RowNumber: lineNumber));
                    continue;
                }
                csvStatementDate = rowStatementDate;
            }
            var revisionValue = ReadValue(headerIndex, values, "statement_revision");
            revisionDeclared |= !string.IsNullOrWhiteSpace(revisionValue);
            var revision = 1;
            if (!string.IsNullOrWhiteSpace(revisionValue)
                && (!int.TryParse(revisionValue, NumberStyles.None, CultureInfo.InvariantCulture, out revision) || revision <= 0))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "statement_revision", "Statement revision must be a positive integer.", RowNumber: lineNumber));
                continue;
            }
            if (statementRevision.HasValue && statementRevision != revision)
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "statement_revision", "Every row in a statement must declare the same revision.", RowNumber: lineNumber));
                continue;
            }
            if (acceptedSequences.Contains(sequence))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "line_sequence", "Source line sequences must be unique within a statement.", RowNumber: lineNumber));
                continue;
            }
            var refusal = (string?)null;
            var stated = retainedReplay ? currencyValue.Trim().ToUpperInvariant() : null;
            if (!retainedReplay && !ProviderCurrencyCodes.TryNormalizeMajorUnit(currencyValue, out stated, out refusal))
            {
                issues.Add(new DataUploadValidationIssueDto("Error", "currency", refusal!, RowNumber: lineNumber));
                continue;
            }
            statementRevision = revision;
            var currency = stated!;
            acceptedSequences.Add(sequence);
            lines.Add(new BankStatementLineDto(
                LineId: BankStatementLineIdentity.Line(batchId, lineNumber, transactionDate, valueDate, amount, currency, transactionType, reference, description),
                BatchId: batchId,
                AccountId: accountId,
                TransactionDate: transactionDate,
                ValueDate: valueDate,
                Amount: amount,
                Currency: currency,
                TransactionType: transactionType.Trim(),
                Description: description.Trim(),
                Reference: string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
                ClosingBalance: closingBalance,
                LineSequence: sequence));
        }

        if (lines.Count == 0 && issues.Count == 0)
        {
            issues.Add(new DataUploadValidationIssueDto(
                "Error",
                "rows",
                "The bank statement CSV must contain at least one transaction row.",
                RowNumber: null));
        }

        // Revision identity is the statement date, so a revisioned statement must declare it;
        // deriving it from transaction value dates would let a re-dated correction start a new
        // statement instead of superseding the original.
        var statementDate = declaredStatementDate ?? csvStatementDate;
        if (statementDate is null && revisionDeclared && lines.Count > 0)
        {
            issues.Add(new DataUploadValidationIssueDto(
                "Error",
                "statement_date",
                "A statement that declares statement_revision must also declare its statement date (statement_date column or the upload's statement date).",
                RowNumber: null));
        }

        return new BankStatementCsvImportMappingResult(
            lines,
            statementDate ?? (lines.Count == 0 ? null : lines.Max(static bankLine => bankLine.ValueDate)),
            issues,
            statementRevision ?? 1);
    }

    private static IReadOnlyList<string> SplitCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (inQuotes && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                    continue;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (character == ',' && !inQuotes)
            {
                values.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(character);
        }

        values.Add(current.ToString());
        return values;
    }

    private static bool TryReadRequiredValue(
        IReadOnlyDictionary<string, int> headerIndex,
        IReadOnlyList<string> values,
        string field,
        int rowNumber,
        List<DataUploadValidationIssueDto> issues,
        out string value)
    {
        value = ReadValue(headerIndex, values, field);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        issues.Add(new DataUploadValidationIssueDto("Error", field, $"Required field '{field}' is blank.", RowNumber: rowNumber));
        return false;
    }

    private static string ReadValue(
        IReadOnlyDictionary<string, int> headerIndex,
        IReadOnlyList<string> values,
        string field)
        => headerIndex.TryGetValue(field, out var index) && index >= 0 && index < values.Count
            ? values[index].Trim()
            : string.Empty;

    private static bool TryParseDate(string value, out DateOnly date)
        => DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            || DateOnly.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryParseDecimal(string value, out decimal amount)
        => decimal.TryParse(
            value.Trim(),
            NumberStyles.Number | NumberStyles.AllowCurrencySymbol | NumberStyles.AllowParentheses,
            CultureInfo.InvariantCulture,
            out amount);

}

internal sealed record BankStatementCsvImportMappingResult(
    IReadOnlyList<BankStatementLineDto> Lines,
    DateOnly? StatementDate,
    IReadOnlyList<DataUploadValidationIssueDto> Issues,
    int StatementRevision = 1)
{
    public StatementParseResult? Source { get; init; }
    public StatementImportCommitRequest ToRequest(AccountSummaryDto account, byte[] bytes, string bankName,
        string? tenant, string? company, string actor, string? reviewId)
    {
        if (Source is null || BankStatement is null || StatementDate is null || Lines.Count == 0)
            throw new InvalidDataException("A complete mapped statement is required.");
        var source = new StatementSourceDocument("statement.csv", bytes, BankStatement.ProfileId, account.AccountCode)
        {
            BankStatementDate = StatementDate,
            ExpectedBankCurrency = account.BaseCurrency
        };
        return new(source, Source.ConnectorId, "custodian", bankName, account.AccountId.ToString("D"),
            account.AccountCode, Lines.Min(line => line.TransactionDate), StatementDate.Value, null, actor)
        {
            TenantId = tenant,
            CompanyId = company,
            ReviewId = reviewId
        };
    }

    public BankStatementPreviewDto? BankStatement { get; init; }
    public StatementFormatFingerprint? Fingerprint { get; init; }
}
