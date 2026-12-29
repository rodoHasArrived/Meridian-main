using System.Globalization;
using Meridian.Contracts.Tenancy;
using Meridian.Strategies.Services;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Contracts.Reconciliation;
using WorkstationStatementMatchTier = Meridian.Contracts.Workstation.StatementMatchTier;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Serves authorized statement import, reconciliation-run, break, and casework operations.
/// </summary>
public class ReconciliationApiService : IReconciliationApiService
{
    private readonly IStatementRunWorkflowService _statementRunWorkflowService;
    private readonly IAccountQueryService? _accounts;
    private readonly IFundProfileTenancyRegistry? _tenancy;
    private readonly IReconciliationBreakQueueRepository? _queue;

    public ReconciliationApiService(
        IStatementRunWorkflowService statementRunWorkflowService,
        IAccountQueryService? accounts = null,
        IFundProfileTenancyRegistry? tenancy = null,
        IReconciliationBreakQueueRepository? queue = null)
    {
        _statementRunWorkflowService = statementRunWorkflowService
            ?? throw new ArgumentNullException(nameof(statementRunWorkflowService));
        _accounts = accounts;
        _tenancy = tenancy;
        _queue = queue;
    }

    public async Task<IReadOnlyList<StatementImportSummaryDto>> ListImportsAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
        => (await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false))
            .Select(static import => new StatementImportSummaryDto(
                import.ImportId,
                import.Broker,
                import.StatementDate.ToString("yyyy-MM-dd"),
                import.ImportedAtUtc.ToString("O"),
                import.RawRowCount,
                import.NormalizedRowCount))
            .ToList();

    public async Task<IReadOnlyList<StatementRunSummaryDto>> ListStatementRunsAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var imports = await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false);
        if (imports.Count == 0)
        {
            return [];
        }

        var authorizedIds = ImportIds(imports);
        var openBreaks = (await _statementRunWorkflowService.ListOpenBreaksAsync(ct).ConfigureAwait(false))
            .Where(item => IsForAuthorizedImport(item, authorizedIds))
            .ToArray();
        var openBreakCounts = openBreaks
            .GroupBy(static item => string.IsNullOrWhiteSpace(item.RunId) ? item.ImportId : item.RunId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var summaries = new List<StatementRunSummaryDto>(imports.Count);
        foreach (var import in imports)
        {
            var summary = ToSummary(import, openBreakCounts);
            if (import.AccountingScope is not null &&
                await _statementRunWorkflowService.GetBankReviewAsync(import, ct).ConfigureAwait(false) is { } bank)
            {
                summary = summary with
                {
                    BankReview = bank,
                    PositionMatches = 0,
                    CashMatches = bank.CashMatches,
                    TransactionMatches = bank.MatchedMovements,
                    Status = bank.Current ? summary.Status : StatementRunStatus.ReviewRequired,
                    CompletedAtUtc = bank.Current ? summary.CompletedAtUtc : null
                };
            }
            // A bank statement that waits for its bank evidence keeps the review status set above.
            if (summary.BankReview is not { Current: false }
                && await _statementRunWorkflowService.IsIncompleteAsync(import.ImportId, ct).ConfigureAwait(false))
                summary = summary with
                {
                    Status = StatementRunStatus.Failed,
                    CompletedAtUtc = null,
                    PositionMatches = 0,
                    CashMatches = 0,
                    TransactionMatches = 0
                };
            summaries.Add(summary);
        }
        return summaries;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Counts each run's statement rows and the rows the matcher accepted on its own, from the run's retained
    /// match evidence. Runs without retained evidence are left out and counted as unavailable, rather than guessed.
    /// </remarks>
    public async Task<ReconciliationAutoMatchMeasureDto?> MeasureAutoMatchAsync(
        ReconciliationBreakQueueScope accessScope,
        string? fundProfileId = null,
        Guid? ledgerBookId = null,
        CancellationToken ct = default)
    {
        var imports = await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false);
        var runs = 0;
        var rows = 0;
        var automatic = 0;
        var unavailable = 0;
        foreach (var import in imports)
        {
            if (!string.IsNullOrWhiteSpace(fundProfileId)
                && !string.Equals(import.AccountingScope?.FundProfileId, fundProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (ledgerBookId is { } book && import.AccountingScope?.LedgerBookId != book)
                continue;
            if (import.NormalizedRowCount <= 0)
                continue;
            StatementRunWorkflowResult? result;
            try
            {
                result = await _statementRunWorkflowService.GetAsync(import.ImportId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or InvalidOperationException
                or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                // One run whose retained files are missing or fail verification is left out of the
                // measurement and counted, rather than making the whole calibration summary fail.
                unavailable++;
                continue;
            }
            if (result?.AutoMatchedStatementCount is not { } matched)
            {
                // Runs retained before per-match evidence was kept cannot say how many rows matched.
                unavailable++;
                continue;
            }
            runs++;
            rows += import.NormalizedRowCount;
            automatic += Math.Min(matched, import.NormalizedRowCount);
        }

        return new ReconciliationAutoMatchMeasureDto(runs, rows, automatic) { UnavailableRunCount = unavailable };
    }

    public async Task<StatementRunDto?> CreateStatementRunAsync(
        StatementRunCreateDto request,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(accessScope);
        ValidateCreateRequest(request);
        if (!await IsAuthorizedFundAccountAsync(request.FundAccountId, accessScope, ct).ConfigureAwait(false))
        {
            return null;
        }

        // Without a scope the ledger population is read by date across every book in the store.
        if (request.ResolvedAccountingScope is null)
        {
            throw new InvalidOperationException(
                "A statement run requires an accounting scope resolved by the statement intake authority.");
        }

        var result = await _statementRunWorkflowService
            .CreateAsync(ToWorkflowRequest(request), ct)
            .ConfigureAwait(false);
        if (!string.Equals(
                result.Import.FundAccountId?.Trim(),
                request.FundAccountId.Trim(),
                StringComparison.OrdinalIgnoreCase)
            || !await IsAuthorizedImportAsync(result.Import, accessScope, ct).ConfigureAwait(false)
            || !HasConsistentRunMetadata(result))
        {
            return null;
        }

        var breakDtos = result.Breaks.Select(ToRunBreakDto).ToArray();
        return ToRunDto(result, breakDtos, request.Notes, await ManualCountAsync(result, accessScope, ct).ConfigureAwait(false));
    }

    public async Task<bool> OwnsStatementRunAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
        => await FindAuthorizedImportAsync(runId, accessScope, ct).ConfigureAwait(false) is not null;

    public async Task<ReconciliationFundAccountAuthorization?> GetAuthorizedFundAccountAsync(
        Guid fundAccountId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        if (fundAccountId == Guid.Empty)
        {
            return null;
        }

        var authority = await ResolveAuthorizedFundAccountAsync(
                fundAccountId.ToString("D"),
                accessScope,
                ct)
            .ConfigureAwait(false);
        return authority is null
            ? null
            : new ReconciliationFundAccountAuthorization(
                authority.Value.FundAccountId,
                authority.Value.FundProfileId);
    }

    public async Task<StatementReconciliationRunAuthorization?> GetStatementRunAuthorizationAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var result = await GetAuthorizedRunAsync(runId, accessScope, ct).ConfigureAwait(false);
        return result is null ? null : await AuthorizeRunAccountingScopeAsync(result, accessScope, ct).ConfigureAwait(false);
    }

    private async Task<StatementReconciliationRunAuthorization?> AuthorizeRunAccountingScopeAsync(
        StatementRunWorkflowResult result, ReconciliationBreakQueueScope accessScope, CancellationToken ct)
    {
        if (!Guid.TryParse(result.Import.FundAccountId, out var fundAccountId)
            || fundAccountId == Guid.Empty
            || result.Import.AccountingScope is null
            || result.Import.StatementPeriodStart == default
            || result.Import.StatementPeriodEnd == default
            || result.Import.StatementPeriodStart > result.Import.StatementPeriodEnd
            || result.Import.AccountingScope.LedgerBookId == Guid.Empty
            || result.Import.AccountingScope.AccountingPeriodId == Guid.Empty
            || result.Import.AccountingScope.AsOfDate != result.Import.StatementPeriodEnd)
        {
            return null;
        }

        var fundAuthority = await ResolveAuthorizedFundAccountAsync(
                result.Import.FundAccountId,
                accessScope,
                ct)
            .ConfigureAwait(false);
        if (fundAuthority is null
            || fundAuthority.Value.FundAccountId != fundAccountId
            || !string.Equals(
                fundAuthority.Value.FundProfileId,
                result.Import.AccountingScope.FundProfileId?.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new StatementReconciliationRunAuthorization(
            result.Import.ImportId,
            fundAccountId,
            fundAuthority.Value.FundProfileId,
            result.Import.AccountingScope.LedgerBookId,
            result.Import.AccountingScope.AccountingPeriodId,
            result.Import.AccountingScope.AsOfDate,
            result.Import.StatementPeriodStart,
            result.Import.StatementPeriodEnd);
    }

    public async Task<StatementRunDto?> GetStatementRunAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var result = await GetAuthorizedRunAsync(runId, accessScope, ct).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        var breaks = result.Breaks.Select(ToRunBreakDto).ToArray();
        return ToRunDto(
            result,
            breaks,
            manualCount: await ManualCountAsync(result, accessScope, ct).ConfigureAwait(false));
    }

    public async Task<StatementRunValidationDto?> GetStatementRunValidationAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var run = await GetStatementRunAsync(runId, accessScope, ct).ConfigureAwait(false);
        return run is null
            ? null
            : new StatementRunValidationDto(
                run.RunId ?? runId,
                run.ValidationIssues ?? [],
                run.ValidationIssues?.Any(static issue => issue.Severity is StatementValidationSeverity.Critical or StatementValidationSeverity.Error) == true);
    }

    public async Task<IReadOnlyList<StatementRunBreakDto>?> ListStatementRunBreaksAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var result = await GetAuthorizedRunAsync(runId, accessScope, ct).ConfigureAwait(false);
        return result is null ? null : result.Breaks.Select(ToRunBreakDto).ToArray();
    }

    public async Task<StatementRunDto?> ReconcileStatementRunAsync(
        string runId,
        StatementRunReconcileRequestDto request,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await GetAuthorizedRunAsync(runId, accessScope, ct).ConfigureAwait(false);
        if (result is null || await AuthorizeRunAccountingScopeAsync(result, accessScope, ct).ConfigureAwait(false) is null)
        {
            return null;
        }

        var preview = await _statementRunWorkflowService.PreviewMatchingAsync(result, ct).ConfigureAwait(false);
        var breaks = result.Breaks.Select(ToRunBreakDto).ToArray();
        return ToRunDto(
            result,
            breaks,
            manualCount: await ManualCountAsync(result, accessScope, ct).ConfigureAwait(false)) with
        { MatchingPreview = preview };
    }

    public async Task<IReadOnlyList<StatementRunExceptionDto>> ListOpenExceptionsAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var authorizedIds = ImportIds(
            await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false));
        if (authorizedIds.Count == 0)
        {
            return [];
        }

        return (await _statementRunWorkflowService.ListOpenBreaksAsync(ct).ConfigureAwait(false))
            .Where(item => IsForAuthorizedImport(item, authorizedIds))
            .Select(static item => new StatementRunExceptionDto(
                item.BreakId,
                item.RunId,
                item.ImportId,
                item.SourceReference,
                item.BreakCode,
                item.Category,
                item.Delta,
                item.Tolerance,
                item.ToleranceBreached,
                item.CreatedAtUtc.ToString("O"),
                item.Status))
            .ToList();
    }

    public async Task<IReadOnlyList<StatementBreakDto>> ListOpenStatementBreaksAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var authorizedIds = ImportIds(
            await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false));
        if (authorizedIds.Count == 0)
        {
            return [];
        }

        var breaks = (await _statementRunWorkflowService.ListOpenBreaksAsync(ct).ConfigureAwait(false))
            .Where(item => IsForAuthorizedImport(item, authorizedIds))
            .ToArray();
        var casesByBreakId = (await _statementRunWorkflowService.ListCasesAsync(ct).ConfigureAwait(false))
            .Where(item => authorizedIds.Contains(item.ImportId))
            .SelectMany(static reconciliationCase => ResolveCaseBreakIds(reconciliationCase)
                .Select(breakId => new KeyValuePair<string, ReconciliationCase>(breakId, reconciliationCase)))
            .GroupBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static item => item.Value)
                    .OrderByDescending(static item => item.LastUpdatedAtUtc)
                    .First(),
                StringComparer.OrdinalIgnoreCase);

        var evidence = new Dictionary<(string, string), BankActivityMatchEvidence>();
        if (_queue is not null && breaks.Length > 0)
        {
            var items = await _queue.GetAllAsync(accessScope, ct: ct).ConfigureAwait(false);
            foreach (var item in items)
            {
                if (item.SourceType == "statement" && item.SourceImportId is { } import && authorizedIds.Contains(import) &&
                    item.SourceBreakId is { } id && item.StatementEvidence is { } proof && proof.RunId == import &&
                    proof.Match.BankActivity is { } bank && !evidence.TryAdd((import, id), bank))
                    throw new InvalidDataException("Conflicting bank evidence exists for a retained break.");
            }
        }
        return breaks.Select(item => WithBankEvidence(ToStatementBreakDto(item, casesByBreakId),
            evidence.GetValueOrDefault((item.ImportId, item.BreakId)))).ToList();
    }

    public async Task<IReadOnlyList<ReconciliationCaseSummaryDto>> ListOpenCasesAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var authorizedIds = ImportIds(
            await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false));
        if (authorizedIds.Count == 0)
        {
            return [];
        }

        return (await _statementRunWorkflowService.ListCasesAsync(ct).ConfigureAwait(false))
            .Where(item => authorizedIds.Contains(item.ImportId))
            .Where(static item => string.Equals(item.Status, "Open", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Status, "InReview", StringComparison.OrdinalIgnoreCase))
            .Select(ToCaseSummary)
            .ToList();
    }

    public async Task<IReadOnlyList<ReconciliationQueueAccountStatusDto>> ListQueueStatusAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct = default)
    {
        var imports = await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false);
        if (imports.Count == 0)
        {
            return [];
        }

        var authorizedIds = ImportIds(imports);
        var breaks = (await _statementRunWorkflowService.ListOpenBreaksAsync(ct).ConfigureAwait(false))
            .Where(item => IsForAuthorizedImport(item, authorizedIds))
            .ToArray();
        var cases = (await _statementRunWorkflowService.ListCasesAsync(ct).ConfigureAwait(false))
            .Where(item => authorizedIds.Contains(item.ImportId))
            .ToArray();
        var importById = imports.ToDictionary(static item => item.ImportId, StringComparer.OrdinalIgnoreCase);

        return breaks
            .GroupBy(item => ResolveQueueAccountCode(item, importById), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var relatedCases = cases
                    .Where(reconciliationCase => string.Equals(
                        ResolveCaseAccountCode(reconciliationCase, importById),
                        group.Key,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var criticalCount = group.Count(static item => item.ToleranceBreached);
                return new ReconciliationQueueAccountStatusDto(
                    AccountId: Guid.TryParse(group.Key, out var accountId) ? accountId : Guid.Empty,
                    AccountCode: group.Key,
                    QueueState: criticalCount > 0 ? "Blocked" : "Review",
                    UnresolvedBreakCount: group.Count(),
                    SignOffReady: group.Count() == 0 && relatedCases.All(static c => string.Equals(c.Status, "Resolved", StringComparison.OrdinalIgnoreCase)),
                    NextBestAction: criticalCount > 0
                        ? "Assign critical reconciliation breaks and capture resolution evidence."
                        : "Review open reconciliation breaks before operator sign-off.",
                    BlockerReason: criticalCount > 0
                        ? "Tolerance-breached breaks remain unresolved."
                        : "Unresolved breaks remain in the reconciliation queue.",
                    EvidenceLinks: group.Select(item => $"/api/workstation/reconciliation/break-queue/{Uri.EscapeDataString(item.BreakId)}").ToList());
            })
            .ToList();
    }

    private async Task<IReadOnlyList<CanonicalStatementImport>> ListAuthorizedImportsAsync(
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accessScope);
        if (_accounts is null || _tenancy is null)
        {
            return [];
        }

        var imports = await _statementRunWorkflowService.ListImportsAsync(ct).ConfigureAwait(false);
        var authorized = new List<CanonicalStatementImport>(imports.Count);
        var unambiguousImports = imports
            .Where(static import => !string.IsNullOrWhiteSpace(import.ImportId))
            .GroupBy(static import => import.ImportId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() == 1)
            .Select(static group => group.Single());
        foreach (var import in unambiguousImports)
        {
            if (await IsAuthorizedImportAsync(import, accessScope, ct).ConfigureAwait(false))
            {
                authorized.Add(import);
            }
        }

        return authorized;
    }

    private async Task<CanonicalStatementImport?> FindAuthorizedImportAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var imports = await ListAuthorizedImportsAsync(accessScope, ct).ConfigureAwait(false);
        return imports.FirstOrDefault(import =>
            string.Equals(import.ImportId, runId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<StatementRunWorkflowResult?> GetAuthorizedRunAsync(
        string runId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
    {
        var authorizedImport = await FindAuthorizedImportAsync(runId, accessScope, ct).ConfigureAwait(false);
        if (authorizedImport is null)
        {
            return null;
        }

        var result = await _statementRunWorkflowService.GetAsync(runId, ct).ConfigureAwait(false);
        if (result is null
            || !string.Equals(
                result.Import.ImportId,
                authorizedImport.ImportId,
                StringComparison.OrdinalIgnoreCase)
            || !await IsAuthorizedImportAsync(result.Import, accessScope, ct).ConfigureAwait(false)
            || !HasConsistentRunMetadata(result))
        {
            return null;
        }

        return result;
    }

    private Task<bool> IsAuthorizedImportAsync(
        CanonicalStatementImport import,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
        => IsAuthorizedFundAccountAsync(import.FundAccountId, accessScope, ct);

    private async Task<bool> IsAuthorizedFundAccountAsync(
        string? fundAccountId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
        => await ResolveAuthorizedFundAccountAsync(fundAccountId, accessScope, ct)
            .ConfigureAwait(false) is not null;

    private async Task<(Guid FundAccountId, string FundProfileId)?> ResolveAuthorizedFundAccountAsync(
        string? fundAccountId,
        ReconciliationBreakQueueScope accessScope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accessScope);
        if (_accounts is null
            || _tenancy is null
            || !Guid.TryParse(fundAccountId, out var accountId)
            || accountId == Guid.Empty)
        {
            return null;
        }

        try
        {
            var account = await _accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            if (account is null
                || account.AccountId != accountId
                || !account.IsActive
                || !account.FundId.HasValue
                || account.FundId.Value == Guid.Empty)
            {
                return null;
            }

            var owner = await _tenancy
                .ResolveAsync(account.FundId.Value.ToString("D"), ct)
                .ConfigureAwait(false);
            if (owner is null
                || !string.Equals(
                    owner.FundProfileId?.Trim(),
                    account.FundId.Value.ToString("D"),
                    StringComparison.OrdinalIgnoreCase)
                || !owner.IsHeldBy(accessScope.TenantId)
                || string.IsNullOrWhiteSpace(owner.CompanyId)
                || !string.Equals(
                    owner.CompanyId.Trim(),
                    accessScope.CompanyId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return (accountId, account.FundId.Value.ToString("D"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static HashSet<string> ImportIds(IReadOnlyList<CanonicalStatementImport> imports)
        => imports
            .Select(static import => import.ImportId)
            .Where(static importId => !string.IsNullOrWhiteSpace(importId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsForAuthorizedImport(
        ReconciliationBreakRecord item,
        IReadOnlySet<string> authorizedIds)
        => authorizedIds.Contains(item.ImportId)
            && authorizedIds.Contains(item.RunId);

    private static bool IsForImport(ReconciliationBreakRecord item, string importId)
        => string.Equals(item.ImportId, importId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.RunId, importId, StringComparison.OrdinalIgnoreCase);

    private static bool HasConsistentRunMetadata(StatementRunWorkflowResult result)
        => !string.IsNullOrWhiteSpace(result.Import.ImportId)
            && result.Breaks.All(item => IsForImport(item, result.Import.ImportId))
            && result.Cases.All(item => string.Equals(
                item.ImportId,
                result.Import.ImportId,
                StringComparison.OrdinalIgnoreCase));

    private static string ResolveQueueAccountCode(
        ReconciliationBreakRecord breakRecord,
        IReadOnlyDictionary<string, CanonicalStatementImport> importById)
    {
        var import = TryGetImport(breakRecord, importById);
        return FirstNonBlank(
            import?.FundAccountId,
            import?.ExternalAccountId,
            breakRecord.ImportId,
            breakRecord.RunId,
            "unknown");
    }

    private static string ResolveCaseAccountCode(
        ReconciliationCase reconciliationCase,
        IReadOnlyDictionary<string, CanonicalStatementImport> importById)
    {
        return importById.TryGetValue(reconciliationCase.ImportId, out var import)
            ? FirstNonBlank(import.FundAccountId, import.ExternalAccountId, reconciliationCase.ImportId, "unknown")
            : FirstNonBlank(reconciliationCase.ImportId, "unknown");
    }

    private static CanonicalStatementImport? TryGetImport(
        ReconciliationBreakRecord breakRecord,
        IReadOnlyDictionary<string, CanonicalStatementImport> importById)
    {
        if (!string.IsNullOrWhiteSpace(breakRecord.ImportId) &&
            importById.TryGetValue(breakRecord.ImportId, out var importByImportId))
        {
            return importByImportId;
        }

        return !string.IsNullOrWhiteSpace(breakRecord.RunId) &&
            importById.TryGetValue(breakRecord.RunId, out var importByRunId)
            ? importByRunId
            : null;
    }

    private static string FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static IEnumerable<string> ResolveCaseBreakIds(ReconciliationCase reconciliationCase)
    {
        const string casePrefix = "case:";
        if (reconciliationCase.CaseId.StartsWith(casePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var breakId = reconciliationCase.CaseId[casePrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(breakId))
            {
                yield return breakId;
            }
        }
    }

    private static StatementBreakDto ToStatementBreakDto(
        ReconciliationBreakRecord item,
        IReadOnlyDictionary<string, ReconciliationCase> casesByBreakId)
    {
        casesByBreakId.TryGetValue(item.BreakId, out var reconciliationCase);
        var owner = FirstNonBlank(reconciliationCase?.Owner);
        var escalation = BuildStatementBreakEscalation(item, reconciliationCase, DateTimeOffset.UtcNow);
        // A break classified as "internal population unavailable" is structurally unmatched rather
        // than a measured discrepancy, so it surfaces as informational instead of an error.
        var informational = string.Equals(
            item.Classification,
            ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable,
            StringComparison.OrdinalIgnoreCase);
        return new StatementBreakDto(
            BreakId: item.BreakId,
            BreakType: item.Classification == ReconciliationBreakClassifications.SecurityMapping
                ? StatementBreakType.SecurityIdentifierMismatch
                : MapBreakType(item.BreakCode),
            Severity: informational
                ? StatementValidationSeverity.Info
                : item.ToleranceBreached ? StatementValidationSeverity.Error : StatementValidationSeverity.Warning,
            MatchTier: WorkstationStatementMatchTier.Manual,
            StatementReference: item.SourceReference,
            Description: informational
                ? $"{item.Category} break {item.BreakCode} is informational: the internal ledger-transaction population is unavailable, so statement movements cannot be matched."
                : $"{item.Category} break {item.BreakCode} requires statement reconciliation review.",
            StatementAmount: item.Delta,
            BookAmount: null,
            Delta: item.Delta,
            Tolerance: item.Tolerance,
            Currency: null,
            CreatedAtUtc: item.CreatedAtUtc,
            Status: item.Status,
            InternalReference: item.RunId,
            Owner: string.IsNullOrWhiteSpace(owner) ? null : owner,
            LastObservedAtUtc: reconciliationCase?.LastUpdatedAtUtc ?? item.CreatedAtUtc,
            RecommendedAction: FirstNonBlank(reconciliationCase?.BreakExplanation?.SuggestedNextAction, "ReviewAndResolve"),
            EvidenceLink: ResolveStatementBreakEvidenceLink(item, reconciliationCase),
            SlaDueAtUtc: reconciliationCase?.DueAtUtc,
            SlaWarningAtUtc: escalation.WarningAtUtc,
            SlaBreachedAtUtc: escalation.BreachedAtUtc,
            SlaState: escalation.SlaState,
            EscalationLabel: escalation.Label,
            EscalationReason: escalation.Reason,
            Classification: item.Classification);
    }

    private static string ResolveStatementBreakEvidenceLink(
        ReconciliationBreakRecord breakRecord,
        ReconciliationCase? reconciliationCase)
        => FirstNonBlank(
            reconciliationCase?.EvidenceReferences.FirstOrDefault(IsStatementRunEvidenceLink),
            breakRecord.EvidenceLink,
            $"/api/workstation/reconciliation/exceptions/{Uri.EscapeDataString(breakRecord.BreakId)}");

    private static bool IsStatementRunEvidenceLink(string reference)
        => reference.StartsWith("/api/workstation/reconciliation/statement-runs/", StringComparison.OrdinalIgnoreCase);

    private static StatementRunSummaryDto ToSummary(
        CanonicalStatementImport import,
        IReadOnlyDictionary<string, int> openBreakCounts)
    {
        var openExceptionCount = ResolveOpenExceptionCount(import, openBreakCounts);
        var status = openExceptionCount > 0 ? StatementRunStatus.ReviewRequired : StatementRunStatus.Completed;
        var matchedItemCount = Math.Max(0, import.NormalizedRowCount - openExceptionCount);

        return new StatementRunSummaryDto(
            import.ImportId,
            import.ImportId,
            status,
            import.ImportedAtUtc,
            status is StatementRunStatus.Completed ? import.ImportedAtUtc : null,
            matchedItemCount,
            0,
            0,
            openExceptionCount);
    }

    private static int ResolveOpenExceptionCount(
        CanonicalStatementImport import,
        IReadOnlyDictionary<string, int> openBreakCounts)
        => openBreakCounts.TryGetValue(import.ImportId, out var runCount) ? runCount : 0;

    private async Task<int> ManualCountAsync(StatementRunWorkflowResult result,
        ReconciliationBreakQueueScope scope, CancellationToken ct)
    {
        if (_queue is null || result.MatchArtifactSha256 is null)
            return 0;
        var rows = await _queue.GetAllAsync(scope, ct: ct).ConfigureAwait(false);
        var completed = rows.Where(item => item.ManualMatchGroup is not null && StatementManualMatching.BelongsToRun(item, result)
            && (item.LifecycleState is ReconciliationCaseLifecycleState.Resolved or ReconciliationCaseLifecycleState.SignedOff)
            && !StatementCaseworkHandoffObligation.HasPending(item))
            .ToDictionary(item => item.BreakId, item => item.ManualMatchGroup!);
        return completed.Values.DistinctBy(group => group.MatchGroupId)
            .Where(group => group.Members.All(member => completed.GetValueOrDefault(member.BreakId)?.MatchGroupId == group.MatchGroupId))
            .Sum(group => group.Members.Count(row => row.IsStatement));
    }

    /// <summary>
    /// What a statement run shows everywhere. A run that stopped has compared nothing it can report, so it
    /// is neither complete nor clean. One that waits for its bank evidence needs review.
    /// </summary>
    internal static StatementRunStatus StatusOf(bool isIncomplete, bool? bankActivityCurrent, bool hasOpenBreaks)
        => bankActivityCurrent == false ? StatementRunStatus.ReviewRequired
            : isIncomplete ? StatementRunStatus.Failed
            : hasOpenBreaks ? StatementRunStatus.ReviewRequired : StatementRunStatus.Completed;

    private static StatementRunDto ToRunDto(
        StatementRunWorkflowResult result,
        IReadOnlyList<StatementRunBreakDto> breaks,
        string? notes = null,
        int manualCount = 0)
    {
        var import = result.Import;
        var reviewCount = breaks.Count(item => ReconciliationBreakQueueProjection.IsOpenStatementBreak(item.Status));
        var status = StatusOf(result.IsIncomplete, result.BankActivityCurrent, reviewCount > 0);
        var automatic = result.IsIncomplete ? 0 : result.AutoMatchedStatementCount ?? Math.Max(0, import.NormalizedRowCount - breaks.Count - manualCount);
        var casesByBreakId = result.Cases
            .SelectMany(static reconciliationCase => ResolveCaseBreakIds(reconciliationCase)
                .Select(breakId => new KeyValuePair<string, ReconciliationCase>(breakId, reconciliationCase)))
            .GroupBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static item => item.Value)
                    .OrderByDescending(static item => item.LastUpdatedAtUtc)
                    .First(),
                StringComparer.OrdinalIgnoreCase);
        var source = new StatementSourceDto(
            SourceId: import.ImportId,
            SourceKind: import.Broker,
            SourceSystem: import.SourceInstitution,
            AccountId: import.FundAccountId,
            AccountName: import.ExternalAccountId,
            Currency: null,
            PeriodStart: import.StatementPeriodStart,
            PeriodEnd: import.StatementPeriodEnd,
            StatementAsOfUtc: import.ImportedAtUtc,
            CustodianId: import.SourceInstitution,
            ExternalAccountId: import.ExternalAccountId);

        return new StatementRunDto(
            RunId: import.ImportId,
            Status: status,
            Source: source,
            StartedAtUtc: import.ImportedAtUtc,
            CompletedAtUtc: status is StatementRunStatus.Completed ? import.ImportedAtUtc : null,
            SourceFileName: import.OriginalFileName,
            SourceFileHash: import.SourceFileHash,
            MappingProfileId: import.MappingProfileId,
            MappingProfileVersion: null,
            ToleranceProfileId: result.ExecutedTolerancePolicy?.ProfileId ?? import.ToleranceProfileId,
            ToleranceProfileVersion: result.ExecutedTolerancePolicy?.Version,
            ImportedBy: import.ImportedBy,
            ImportedAtUtc: import.ImportedAtUtc,
            ValidationIssues: [],
            Positions: [],
            CashBalances: [],
            Transactions: [],
            MatchSummary: new StatementMatchSummaryDto(
                StatementItemCount: import.NormalizedRowCount,
                MatchedItemCount: automatic + manualCount,
                AutoMatchedItemCount: automatic,
                ManualMatchedItemCount: manualCount,
                ReviewRequiredItemCount: reviewCount,
                BreakCount: breaks.Count,
                PositionBreakCount: breaks.Count(static item => item.BreakType is StatementBreakType.PositionMarketValueMismatch or StatementBreakType.PositionQuantityMismatch),
                CashBreakCount: breaks.Count(static item => item.BreakType is StatementBreakType.CashBalanceMismatch),
                TransactionBreakCount: breaks.Count(static item => item.BreakType is StatementBreakType.TransactionAmountMismatch))
            {
                ToleranceAbsorbedCount = result.ToleranceAbsorbed?.Count,
                ToleranceAbsorbedTotal = result.ToleranceAbsorbed?.Total,
                ToleranceAbsorbedLargest = result.ToleranceAbsorbed?.Largest,
                ToleranceAbsorbedCurrency = result.ToleranceAbsorbed?.Currency,
                ToleranceAbsorbedByCurrency = result.ToleranceAbsorbed?.ByCurrency
            },
            Breaks: breaks.Select(item => WithBankEvidence(ToStatementBreakDto(item, casesByBreakId),
                result.CaseMatchEvidence?.GetValueOrDefault(item.BreakId)?.BankActivity)).ToList(),
            Cases: result.Cases.Select(ToStatementCaseDto).ToList(),
            ImportId: import.ImportId,
            FundProfileId: import.AccountingScope?.FundProfileId,
            FundAccountId: Guid.TryParse(import.FundAccountId, out var accountId) ? accountId : null,
            Notes: notes)
        { BankReview = result.BankReview };
    }

    private static StatementRunRequest ToWorkflowRequest(StatementRunCreateDto request)
        => new(
            request.Broker.Trim(),
            request.SourceInstitution.Trim(),
            request.FundAccountId.Trim(),
            request.ExternalAccountId.Trim(),
            request.StatementPeriodStart,
            request.StatementPeriodEnd,
            request.SourcePath.Trim(),
            string.IsNullOrWhiteSpace(request.OriginalFileName) ? Path.GetFileName(request.SourcePath) : request.OriginalFileName.Trim(),
            request.MappingProfileId.Trim(),
            request.ToleranceProfileId.Trim(),
            request.ImportedBy.Trim(),
            string.IsNullOrWhiteSpace(request.SourceFileHash) ? string.Empty : request.SourceFileHash.Trim())
        {
            AccountingScope = request.ResolvedAccountingScope is { } scope
                ? new StatementAccountingScope(scope.FundProfileId, scope.LedgerBookId, scope.AccountingPeriodId, scope.AsOfDate)
                : null
        };

    private static StatementRunBreakDto ToRunBreakDto(ReconciliationBreakRecord item)
        => new(
            item.BreakId,
            item.RunId,
            item.ImportId,
            item.SourceReference,
            MapBreakType(item.BreakCode),
            item.Category,
            item.Delta,
            item.Tolerance,
            item.ToleranceBreached,
            item.CreatedAtUtc,
            item.Status);

    private static StatementBreakDto ToStatementBreakDto(
        StatementRunBreakDto item,
        IReadOnlyDictionary<string, ReconciliationCase> casesByBreakId)
    {
        casesByBreakId.TryGetValue(item.BreakId, out var reconciliationCase);
        var owner = FirstNonBlank(reconciliationCase?.Owner);
        var escalation = BuildStatementBreakEscalation(item, reconciliationCase, DateTimeOffset.UtcNow);
        return new StatementBreakDto(
            BreakId: item.BreakId,
            BreakType: item.BreakType,
            Severity: item.ToleranceBreached ? StatementValidationSeverity.Error : StatementValidationSeverity.Warning,
            MatchTier: item.ToleranceBreached ? WorkstationStatementMatchTier.Unmatched : WorkstationStatementMatchTier.WithinTolerance,
            StatementReference: item.SourceReference,
            Description: $"{item.Category} break requires statement reconciliation review.",
            StatementAmount: item.Delta,
            BookAmount: null,
            Delta: item.Delta,
            Tolerance: item.Tolerance,
            Currency: null,
            CreatedAtUtc: item.CreatedAtUtc,
            Status: item.Status,
            InternalReference: item.RunId,
            Owner: string.IsNullOrWhiteSpace(owner) ? null : owner,
            LastObservedAtUtc: reconciliationCase?.LastUpdatedAtUtc ?? item.CreatedAtUtc,
            RecommendedAction: FirstNonBlank(reconciliationCase?.BreakExplanation?.SuggestedNextAction, "ReviewAndResolve"),
            EvidenceLink: ResolveStatementBreakEvidenceLink(item, reconciliationCase),
            SlaDueAtUtc: reconciliationCase?.DueAtUtc,
            SlaWarningAtUtc: escalation.WarningAtUtc,
            SlaBreachedAtUtc: escalation.BreachedAtUtc,
            SlaState: escalation.SlaState,
            EscalationLabel: escalation.Label,
            EscalationReason: escalation.Reason);
    }

    private static string ResolveStatementBreakEvidenceLink(
        StatementRunBreakDto breakRecord,
        ReconciliationCase? reconciliationCase)
        => FirstNonBlank(
            reconciliationCase?.EvidenceReferences.FirstOrDefault(IsStatementRunEvidenceLink),
            $"/api/workstation/reconciliation/exceptions/{Uri.EscapeDataString(breakRecord.BreakId)}");

    private static (DateTimeOffset? WarningAtUtc, DateTimeOffset? BreachedAtUtc, string SlaState, string Label, string Reason)
        BuildStatementBreakEscalation(
            ReconciliationBreakRecord breakRecord,
            ReconciliationCase? reconciliationCase,
            DateTimeOffset now)
        => BuildStatementBreakEscalation(
            breakRecord.ToleranceBreached,
            breakRecord.Status,
            breakRecord.CreatedAtUtc,
            reconciliationCase,
            now);

    private static (DateTimeOffset? WarningAtUtc, DateTimeOffset? BreachedAtUtc, string SlaState, string Label, string Reason)
        BuildStatementBreakEscalation(
            StatementRunBreakDto breakRecord,
            ReconciliationCase? reconciliationCase,
            DateTimeOffset now)
        => BuildStatementBreakEscalation(
            breakRecord.ToleranceBreached,
            breakRecord.Status,
            breakRecord.CreatedAtUtc,
            reconciliationCase,
            now);

    private static (DateTimeOffset? WarningAtUtc, DateTimeOffset? BreachedAtUtc, string SlaState, string Label, string Reason)
        BuildStatementBreakEscalation(
            bool toleranceBreached,
            string status,
            DateTimeOffset createdAtUtc,
            ReconciliationCase? reconciliationCase,
            DateTimeOffset now)
    {
        if (reconciliationCase is null)
        {
            return (
                null,
                null,
                "NotStarted",
                "Owner pending",
                toleranceBreached
                    ? "Tolerance-breached statement break has no retained case assignment; assign an owner and capture resolution evidence."
                    : "Statement break has no retained case assignment; assign an owner before close sign-off.");
        }

        var dueAt = reconciliationCase.DueAtUtc;
        var warningAt = dueAt?.AddHours(-12);
        var breachedAt = reconciliationCase.SlaBreachedAtUtc ??
                         (dueAt.HasValue && dueAt.Value <= now ? dueAt : null);
        var isClosed = status.Contains("resolved", StringComparison.OrdinalIgnoreCase) ||
                       status.Contains("dismissed", StringComparison.OrdinalIgnoreCase) ||
                       reconciliationCase.Status.Contains("resolved", StringComparison.OrdinalIgnoreCase);
        var owner = FirstNonBlank(reconciliationCase.Owner);
        var ownerLabel = string.IsNullOrWhiteSpace(owner) ? "owner" : owner;

        if (isClosed)
        {
            return (
                warningAt,
                breachedAt,
                "Stopped",
                "Closed",
                "Statement break case is closed; retain sign-off evidence for audit traceability.");
        }

        if (string.IsNullOrWhiteSpace(owner) ||
            string.Equals(owner, "unassigned", StringComparison.OrdinalIgnoreCase))
        {
            return (
                warningAt,
                breachedAt,
                breachedAt.HasValue ? "Breached" : "NotStarted",
                "Owner pending",
                "Assign an accountable owner before resolving the statement reconciliation break.");
        }

        if (breachedAt.HasValue)
        {
            return (
                warningAt,
                breachedAt,
                "Breached",
                "Escalate",
                $"Statement reconciliation break breached SLA at {FormatEscalationTimestamp(breachedAt.Value)}; escalate to the fund operations lead and retain resolution evidence.");
        }

        if (warningAt.HasValue && warningAt.Value <= now)
        {
            return (
                warningAt,
                null,
                "Warning",
                "SLA warning",
                dueAt.HasValue
                    ? $"Statement reconciliation break is assigned to {ownerLabel} and due by {FormatEscalationTimestamp(dueAt.Value)}."
                    : $"Statement reconciliation break is assigned to {ownerLabel} and requires active follow-up before close sign-off.");
        }

        return (
            warningAt,
            null,
            "OnTrack",
            "Assigned",
            dueAt.HasValue
                ? $"Statement reconciliation break is assigned to {ownerLabel}; SLA due {FormatEscalationTimestamp(dueAt.Value)}."
                : $"Statement reconciliation break is assigned to {ownerLabel}; retain resolution evidence before close sign-off.");
    }

    private static string FormatEscalationTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static StatementReconciliationCaseDto ToStatementCaseDto(ReconciliationCase item)
        => new(
            CaseId: item.CaseId,
            RunId: item.ImportId,
            Status: item.Status,
            Priority: item.Priority,
            Title: item.Reason,
            Summary: item.BreakExplanation?.Summary ?? item.Rationale,
            BreakIds: item.EvidenceReferences
                .Where(static reference => reference.StartsWith("statement-row:", StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            CreatedAtUtc: item.CreatedAtUtc,
            LastUpdatedAtUtc: item.LastUpdatedAtUtc,
            LastUpdatedBy: item.LastUpdatedBy,
            Owner: item.Owner,
            DueAtUtc: item.DueAtUtc,
            ResolvedAtUtc: item.Resolution?.ResolvedAtUtc,
            ResolutionCode: item.Resolution?.ResolutionCode,
            ResolutionSummary: item.Resolution?.Summary,
            EvidenceLink: item.EvidenceReferences.FirstOrDefault(),
            Disposition: item.Disposition,
            AgingDays: item.AgingDays,
            CommentThreads: item.CommentThreads.Select(ToStatementCaseCommentThreadDto).ToArray(),
            Attachments: item.Attachments.Select(ToStatementCaseAttachmentDto).ToArray(),
            BreakExplanation: item.BreakExplanation is null ? null : ToStatementBreakExplanationDto(item.BreakExplanation),
            AuditEvents: item.AuditEvents.Select(ToStatementCaseAuditEventDto).ToArray());

    private static StatementReconciliationCaseCommentThreadDto ToStatementCaseCommentThreadDto(ReconciliationCaseCommentThread item) =>
        new(
            item.ThreadId,
            item.Subject,
            item.Comments.Select(static comment => new StatementReconciliationCaseCommentDto(
                comment.CommentId,
                comment.Body,
                comment.Actor,
                comment.CreatedAtUtc,
                comment.ParentCommentId)).ToArray());

    private static StatementReconciliationCaseAttachmentDto ToStatementCaseAttachmentDto(ReconciliationCaseAttachment item) =>
        new(
            item.AttachmentId,
            item.EvidenceKind,
            item.SourceSystem,
            item.SourceReference,
            item.ContentHash,
            item.Route,
            item.AttachedAtUtc);

    private static StatementReconciliationBreakExplanationDto ToStatementBreakExplanationDto(ReconciliationBreakExplanation item) =>
        new(
            item.Summary,
            item.SourceSystems,
            item.ProbableCause,
            item.LedgerImpact,
            item.SuggestedNextAction,
            item.RequiredSignoffRole,
            item.EvidenceLinks);

    private static StatementReconciliationCaseAuditEventDto ToStatementCaseAuditEventDto(ReconciliationCaseAuditEvent item) =>
        new(
            item.EventId,
            item.EventType,
            item.OccurredAtUtc,
            item.Actor,
            item.Detail);

    private static ReconciliationCaseSummaryDto ToCaseSummary(ReconciliationCase item)
        => new(
            item.CaseId,
            item.ImportId,
            item.Status,
            item.Reason,
            item.Confidence,
            item.Rationale,
            item.CreatedAtUtc.ToString("O"),
            Assignee: item.Owner,
            Priority: item.Priority,
            SlaDueAtUtc: item.DueAtUtc?.ToString("O"),
            SlaBreachedAtUtc: item.SlaBreachedAtUtc?.ToString("O"),
            SlaState: item.SlaBreachedAtUtc.HasValue ? "Breached" : "OnTrack",
            BusinessAgeHours: Math.Max(0, (DateTimeOffset.UtcNow - item.CreatedAtUtc).TotalHours),
            ResolutionCode: item.Resolution?.ResolutionCode,
            ResolutionNote: item.Resolution?.Summary,
            SignedOffBy: item.Resolution?.SignedOffBy,
            SignedOffAtUtc: item.Resolution?.SignedOffAtUtc?.ToString("O"),
            Version: item.History.Count + item.AuditEvents.Count);

    private static void ValidateCreateRequest(StatementRunCreateDto request)
    {
        if (request.StatementPeriodEnd < request.StatementPeriodStart)
        {
            throw new ArgumentException("Statement period end must be on or after statement period start.", nameof(request));
        }

        foreach (var (name, value) in new[]
        {
            (nameof(request.Broker), request.Broker),
            (nameof(request.SourceInstitution), request.SourceInstitution),
            (nameof(request.FundAccountId), request.FundAccountId),
            (nameof(request.ExternalAccountId), request.ExternalAccountId),
            (nameof(request.SourcePath), request.SourcePath),
            (nameof(request.MappingProfileId), request.MappingProfileId),
            (nameof(request.ToleranceProfileId), request.ToleranceProfileId),
            (nameof(request.ImportedBy), request.ImportedBy)
        })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{name} is required.", name);
            }
        }
    }

    private static StatementBreakDto WithBankEvidence(StatementBreakDto dto, BankActivityMatchEvidence? bank)
    {
        if (bank is null)
            return dto;
        return dto with
        {
            BankActivity = bank,
            MatchTier = WorkstationStatementMatchTier.Manual,
            StatementAmount = bank.StatementTotal is null ? null : decimal.Parse(bank.StatementTotal, CultureInfo.InvariantCulture),
            Currency = bank.Currency
        };
    }

    private static StatementBreakType MapBreakType(string breakCode)
    {
        if (breakCode.StartsWith("BANK_", StringComparison.Ordinal))
            return StatementBreakType.TransactionAmountMismatch;
        if (breakCode.Contains("cash", StringComparison.OrdinalIgnoreCase))
        {
            return StatementBreakType.CashBalanceMismatch;
        }

        if (breakCode.Contains("transaction", StringComparison.OrdinalIgnoreCase) || breakCode.Contains("txn", StringComparison.OrdinalIgnoreCase))
        {
            return StatementBreakType.TransactionAmountMismatch;
        }

        if (breakCode.Contains("security", StringComparison.OrdinalIgnoreCase) || breakCode.Contains("symbol", StringComparison.OrdinalIgnoreCase))
        {
            return StatementBreakType.SecurityIdentifierMismatch;
        }

        if (breakCode.Contains("quantity", StringComparison.OrdinalIgnoreCase) || breakCode.Contains("qty", StringComparison.OrdinalIgnoreCase))
        {
            return StatementBreakType.PositionQuantityMismatch;
        }

        if (breakCode.Contains("position", StringComparison.OrdinalIgnoreCase))
        {
            return StatementBreakType.PositionMarketValueMismatch;
        }

        return StatementBreakType.Unknown;
    }
}
