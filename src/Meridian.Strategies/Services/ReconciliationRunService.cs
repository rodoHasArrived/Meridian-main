using System.Globalization;
using System.Text;
using Meridian.Contracts.Banking;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Strategies.Services;

/// <summary>Assembles strategy reconciliation sources, computes checks, and retains verified run results.</summary>
public sealed class ReconciliationRunService : IReconciliationRunService
{
    private readonly StrategyRunReadService _runReadService;
    private readonly ReconciliationProjectionService _projectionService;
    private readonly IReconciliationRunRepository _repository;
    private readonly IStrategyLedgerReconciliationSourceAdapter _ledgerAdapter;
    private readonly IStrategyPortfolioReconciliationSourceAdapter _portfolioAdapter;
    private readonly IInternalCashReconciliationSourceAdapter _internalCashAdapter;
    private readonly IExternalStatementReconciliationSourceAdapter _externalStatementAdapter;
    private readonly ISecurityValidationGateService? _securityValidationGate;
    private readonly ISecurityMasterAccountingEventService? _securityMasterAccountingEventService;
    private readonly ISecurityMasterAccountingEventSourceAdapter? _securityMasterAccountingEventSourceAdapter;
    private readonly TimeProvider _timeProvider;

    public ReconciliationRunService(
        StrategyRunReadService runReadService,
        ReconciliationProjectionService projectionService,
        IReconciliationRunRepository repository,
        IBankTransactionSource? bankTransactionSource = null,
        IStrategyLedgerReconciliationSourceAdapter? ledgerAdapter = null,
        IStrategyPortfolioReconciliationSourceAdapter? portfolioAdapter = null,
        IInternalCashReconciliationSourceAdapter? internalCashAdapter = null,
        IExternalStatementReconciliationSourceAdapter? externalStatementAdapter = null,
        ISecurityValidationGateService? securityValidationGate = null,
        ISecurityMasterAccountingEventService? securityMasterAccountingEventService = null,
        ISecurityMasterAccountingEventSourceAdapter? securityMasterAccountingEventSourceAdapter = null)
        : this(
            runReadService,
            projectionService,
            repository,
            bankTransactionSource,
            ledgerAdapter,
            portfolioAdapter,
            internalCashAdapter,
            externalStatementAdapter,
            securityValidationGate,
            securityMasterAccountingEventService,
            securityMasterAccountingEventSourceAdapter,
            TimeProvider.System)
    {
    }

    public ReconciliationRunService(
        StrategyRunReadService runReadService,
        ReconciliationProjectionService projectionService,
        IReconciliationRunRepository repository,
        IBankTransactionSource? bankTransactionSource,
        IStrategyLedgerReconciliationSourceAdapter? ledgerAdapter,
        IStrategyPortfolioReconciliationSourceAdapter? portfolioAdapter,
        IInternalCashReconciliationSourceAdapter? internalCashAdapter,
        IExternalStatementReconciliationSourceAdapter? externalStatementAdapter,
        ISecurityValidationGateService? securityValidationGate,
        ISecurityMasterAccountingEventService? securityMasterAccountingEventService,
        ISecurityMasterAccountingEventSourceAdapter? securityMasterAccountingEventSourceAdapter,
        TimeProvider timeProvider)
    {
        _runReadService = runReadService ?? throw new ArgumentNullException(nameof(runReadService));
        _projectionService = projectionService ?? throw new ArgumentNullException(nameof(projectionService));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _ledgerAdapter = ledgerAdapter ?? new StrategyLedgerReconciliationSourceAdapter();
        _portfolioAdapter = portfolioAdapter ?? new StrategyPortfolioReconciliationSourceAdapter();
        _internalCashAdapter = internalCashAdapter ?? new BankInternalCashReconciliationSourceAdapter(bankTransactionSource);
        _externalStatementAdapter = externalStatementAdapter ?? new ExternalStatementReconciliationSourceAdapter(new NullExternalStatementSource());
        _securityValidationGate = securityValidationGate;
        _securityMasterAccountingEventService = securityMasterAccountingEventService;
        _securityMasterAccountingEventSourceAdapter = securityMasterAccountingEventSourceAdapter;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public Task<ReconciliationRunDetail?> RunAsync(ReconciliationRunRequest request, CancellationToken ct = default)
        => RunCoreAsync(request, scope: null, ct);

    public Task<ReconciliationRunDetail?> RunAsync(ReconciliationRunRequest request, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return RunCoreAsync(request, scope, ct);
    }

    private async Task<ReconciliationRunDetail?> RunCoreAsync(ReconciliationRunRequest request, StrategyRunReadScope? scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var runDetail = scope is null
            ? await _runReadService.GetRunDetailAsync(request.RunId, ct).ConfigureAwait(false)
            : await _runReadService.GetRunDetailAsync(request.RunId, scope, ct).ConfigureAwait(false);
        if (runDetail is null)
        {
            return null;
        }

        // Ask the existing retained-ledger reader for the portfolio's economic cut. A process
        // completion timestamp and the last posting time are not independent snapshot clocks.
        if (runDetail.Portfolio is { } portfolioCut)
            runDetail = runDetail with
            {
                Ledger = scope is null
                    ? await _runReadService.GetLedgerSummaryAsync(request.RunId, portfolioCut.AsOf, ct).ConfigureAwait(false)
                    : await _runReadService.GetLedgerSummaryAsync(request.RunId, portfolioCut.AsOf, scope, ct).ConfigureAwait(false)
            };

        var normalizedInputs = new ReconciliationNormalizedInputs(
            Portfolio: _portfolioAdapter.Adapt(runDetail),
            Ledger: _ledgerAdapter.Adapt(runDetail),
            InternalCashMovements: await _internalCashAdapter.GetCashMovementsAsync(request, ct).ConfigureAwait(false),
            ExternalStatementRows: await _externalStatementAdapter.GetStatementRowsAsync(request, ct).ConfigureAwait(false));

        // ReconciliationProjectionService now operates on normalized inputs from adapter seams,
        // keeping run-model traversal out of the hot-path check projection logic.
        var allChecks = _projectionService.BuildChecks(normalizedInputs);

        var results = LedgerInterop.ReconcilePortfolioLedgerChecks(
            request.AmountTolerance, request.MaxAsOfDriftMinutes, allChecks);
        var observedAt = _timeProvider.GetUtcNow();
        var correlationKeys = new OperationsContinuityCorrelationKeysDto(RunId: request.RunId);

        // Track which check IDs originated from the banking/cash layer.
        var bankCheckIds = new HashSet<string>(
            ["bank-net-vs-ledger-cash", "bank-ledger-coverage-missing", "bank-coverage-missing"],
            StringComparer.Ordinal);

        var matches = new List<ReconciliationMatchDto>(results.Length);
        var breaks = new List<ReconciliationBreakDto>();
        foreach (var result in results)
        {
            var (bankEntityId, sourceScope) = ResolveLogicalBreakScope(
                result.CheckId,
                request,
                normalizedInputs);
            var logicalBreakIdentity = ReconciliationLogicalBreakIdentity.Create(
                result.CheckId,
                bankEntityId,
                sourceScope,
                correlationKeys);

            if (result.IsMatch)
            {
                matches.Add(new ReconciliationMatchDto(
                    result.CheckId,
                    result.Label,
                    result.ExpectedSource,
                    result.ActualSource,
                    result.HasExpectedAmount ? result.ExpectedAmount : null,
                    result.HasActualAmount ? result.ActualAmount : null,
                    result.Variance,
                    result.HasExpectedAsOf ? result.ExpectedAsOf : null,
                    result.HasActualAsOf ? result.ActualAsOf : null)
                {
                    LogicalBreakIdentity = logicalBreakIdentity,
                    BankEntityId = bankEntityId,
                    SourceScope = sourceScope,
                    CorrelationKeys = correlationKeys
                });
                continue;
            }

            var balancePopulationReason = result.CheckId is "cash-balance" or "net-equity" or "bank-net-vs-ledger-cash"
                ? normalizedInputs.Ledger?.BalanceComparisonUnavailableReason : null;
            breaks.Add(new ReconciliationBreakDto(
                result.CheckId,
                result.Label,
                balancePopulationReason is null
                    ? MapCategory(result.Category, result.MissingSource, result.CheckId, result.ExpectedSource, result.ActualSource)
                    : ReconciliationBreakCategory.ClassificationGap,
                MapStatus(result.Status, result.Category),
                balancePopulationReason is null ? result.MissingSource : "account-stock-population",
                result.HasExpectedAmount ? result.ExpectedAmount : null,
                result.HasActualAmount ? result.ActualAmount : null,
                result.Variance,
                MapSeverity(result.Severity),
                balancePopulationReason ?? result.Reason,
                result.HasExpectedAsOf ? result.ExpectedAsOf : null,
                result.HasActualAsOf ? result.ActualAsOf : null,
                Measures: balancePopulationReason is null ? null :
                    [new(ReconciliationBreakMeasureKindDto.Value, null, null, null, null, "unknown", balancePopulationReason)])
            {
                FirstObservedAt = observedAt,
                LogicalBreakIdentity = logicalBreakIdentity,
                BankEntityId = bankEntityId,
                SourceScope = sourceScope,
                CorrelationKeys = correlationKeys
            });
        }

        foreach (var check in _projectionService.BuildPositionChecks(normalizedInputs, request))
        {
            var measure = check.Measure;
            var identity = ReconciliationLogicalBreakIdentity.Create(check.CheckId, null, check.SourceScope, correlationKeys);
            if (check.IsMatch)
                matches.Add(new ReconciliationMatchDto(check.CheckId, check.Label, "portfolio", "ledger",
                    measure.Expected, measure.Actual, measure.Variance ?? 0m, normalizedInputs.Portfolio?.AsOf, normalizedInputs.Ledger?.AsOf)
                { Measures = [measure], SourceScope = check.SourceScope, LogicalBreakIdentity = identity, CorrelationKeys = correlationKeys });
            else
                breaks.Add(new ReconciliationBreakDto(check.CheckId, check.Label,
                    measure.UnavailableReason is not null ? ReconciliationBreakCategory.ClassificationGap : ReconciliationBreakCategory.AmountMismatch,
                    ReconciliationBreakStatus.Open, measure.UnavailableReason is not null ? "position-evidence" : string.Empty,
                    measure.Expected, measure.Actual, measure.Variance ?? 0m, ReconciliationBreakSeverity.High,
                    measure.UnavailableReason ?? $"{measure.Kind} differs beyond absolute tolerance {measure.Tolerance} {measure.Unit}.",
                    normalizedInputs.Portfolio?.AsOf, normalizedInputs.Ledger?.AsOf, Measures: [measure])
                { FirstObservedAt = observedAt, SourceScope = check.SourceScope, LogicalBreakIdentity = identity, CorrelationKeys = correlationKeys });
        }

        var securityCoverageIssues = await BuildSecurityCoverageIssuesAsync(runDetail, request.RunId, ct).ConfigureAwait(false);
        var bankBreakCount = breaks.Count(b => bankCheckIds.Contains(b.CheckId));
        var bankTransactionCount = normalizedInputs.InternalCashMovements.Count + normalizedInputs.ExternalStatementRows.Count;

        // Build Security Master classification map from already-resolved security references
        // in the portfolio and ledger read models (populated by PortfolioReadService /
        // LedgerReadService when ISecurityReferenceLookup is wired into those services).
        var securityClassifications = BuildSecurityClassifications(runDetail);
        var securityMasterAccountingResult = await GenerateSecurityMasterAccountingEventsAsync(runDetail, request, ct)
            .ConfigureAwait(false);

        var summary = new ReconciliationRunSummary(
            Guid.NewGuid().ToString("N"),
            request.RunId,
            observedAt,
            runDetail.Portfolio?.AsOf,
            runDetail.Ledger?.AsOf,
            matches.Count,
            breaks.Count,
            breaks.Count(static item => IsUnresolvedStatus(item.Status)),
            breaks.Any(static item => item.Category == ReconciliationBreakCategory.TimingMismatch),
            request.AmountTolerance,
            request.MaxAsOfDriftMinutes,
            securityCoverageIssues.Count,
            securityCoverageIssues.Count > 0,
            bankTransactionCount,
            bankBreakCount,
            securityMasterAccountingResult?.ExpectedEvents.Count ?? 0,
            securityMasterAccountingResult?.JournalPreviews.Count ?? 0,
            securityMasterAccountingResult?.Issues.Count ?? 0,
            securityMasterAccountingResult?.Issues.Count > 0)
        {
            BankEntityId = request.BankEntityId,
            StrictHistoricalPreview = request.StrictHistoricalPreview,
            UnsupportedHistoricalPreviewCount = securityMasterAccountingResult?.UnsupportedHistoricalPreviewCount ?? 0
        };

        var detail = new ReconciliationRunDetail(summary, matches, breaks, securityCoverageIssues,
            securityClassifications.Count > 0 ? securityClassifications : null,
            securityMasterAccountingResult?.ExpectedEvents.Count > 0 ? securityMasterAccountingResult.ExpectedEvents : null,
            securityMasterAccountingResult?.AccrualCalculations.Count > 0 ? securityMasterAccountingResult.AccrualCalculations : null,
            securityMasterAccountingResult?.JournalPreviews.Count > 0 ? securityMasterAccountingResult.JournalPreviews : null,
            securityMasterAccountingResult?.Issues.Count > 0 ? securityMasterAccountingResult.Issues : null)
        {
            TermsCoverage = securityMasterAccountingResult?.TermsCoverage ?? [],
            AccrualComparisons = securityMasterAccountingResult?.AccrualComparisons is { Count: > 0 } comparisons
                ? comparisons : null
        };
        return await _repository.SaveWithFirstObservationContinuityAsync(detail, ct).ConfigureAwait(false);
    }

    public Task<ReconciliationRunDetail?> GetByIdAsync(string reconciliationRunId, CancellationToken ct = default) =>
        _repository.GetByIdAsync(reconciliationRunId, ct);

    public async Task<ReconciliationRunDetail?> GetByIdAsync(string reconciliationRunId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var detail = await _repository.GetByIdAsync(reconciliationRunId, ct).ConfigureAwait(false);
        return detail is not null && await _runReadService.IsRunAccessibleAsync(detail.Summary.RunId, scope, ct).ConfigureAwait(false)
            ? detail : null;
    }

    public Task<ReconciliationRunDetail?> GetLatestForRunAsync(string runId, CancellationToken ct = default) =>
        _repository.GetLatestForRunAsync(runId, ct);

    public async Task<ReconciliationRunDetail?> GetLatestForRunAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await _runReadService.IsRunAccessibleAsync(runId, scope, ct).ConfigureAwait(false)
            ? await _repository.GetLatestForRunAsync(runId, ct).ConfigureAwait(false) : null;
    }

    public Task<IReadOnlyList<ReconciliationRunSummary>> GetHistoryForRunAsync(string runId, CancellationToken ct = default) =>
        _repository.GetHistoryForRunAsync(runId, ct);

    public async Task<IReadOnlyList<ReconciliationRunSummary>> GetHistoryForRunAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await _runReadService.IsRunAccessibleAsync(runId, scope, ct).ConfigureAwait(false)
            ? await _repository.GetHistoryForRunAsync(runId, ct).ConfigureAwait(false) : [];
    }

    private static ReconciliationBreakCategory MapCategory(
        string category,
        string missingSource = "",
        string checkId = "",
        string expectedSource = "",
        string actualSource = "") => category switch
        {
            "amount_mismatch" when IsCashCheck(checkId)
                => ReconciliationBreakCategory.CashMismatch,
            "amount_mismatch" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.ExternalStatementMismatch,
            "amount_mismatch" => ReconciliationBreakCategory.AmountMismatch,
            "missing_ledger_coverage" when IsCashCheck(checkId)
                => ReconciliationBreakCategory.MissingCashCoverage,
            "missing_ledger_coverage" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.MissingExternalStatementCoverage,
            "missing_ledger_coverage" => ReconciliationBreakCategory.MissingLedgerCoverage,
            "missing_portfolio_coverage" when string.Equals(missingSource, "bank", StringComparison.OrdinalIgnoreCase)
                => ReconciliationBreakCategory.MissingBankCoverage,
            "missing_portfolio_coverage" when IsExternalStatementSource(expectedSource) || IsExternalStatementSource(actualSource)
                => ReconciliationBreakCategory.MissingExternalStatementCoverage,
            "missing_portfolio_coverage" when IsCashCheck(checkId)
                => ReconciliationBreakCategory.MissingCashCoverage,
            "missing_portfolio_coverage" => ReconciliationBreakCategory.MissingPortfolioCoverage,
            "classification_gap" => ReconciliationBreakCategory.ClassificationGap,
            "timing_mismatch" => ReconciliationBreakCategory.TimingMismatch,
            "partial_match" => ReconciliationBreakCategory.PartialMatch,
            _ => ReconciliationBreakCategory.ClassificationGap
        };

    private static bool IsCashCheck(string checkId) =>
        checkId.Contains("cash", StringComparison.OrdinalIgnoreCase);

    private static bool IsExternalStatementSource(string source) =>
        string.Equals(source, "bank", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "external_statement", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "statement", StringComparison.OrdinalIgnoreCase);

    private static ReconciliationBreakStatus MapStatus(string status, string category = "")
    {
        if (string.Equals(status, "partial_match", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(category, "partial_match", StringComparison.OrdinalIgnoreCase))
        {
            return ReconciliationBreakStatus.PartialMatch;
        }

        return status switch
        {
            "matched" => ReconciliationBreakStatus.Matched,
            "investigating" => ReconciliationBreakStatus.Investigating,
            "resolved" => ReconciliationBreakStatus.Resolved,
            _ => ReconciliationBreakStatus.Open
        };
    }

    private static ReconciliationBreakSeverity MapSeverity(string severity) => severity switch
    {
        "Critical" => ReconciliationBreakSeverity.Critical,
        "High" => ReconciliationBreakSeverity.High,
        "Medium" => ReconciliationBreakSeverity.Medium,
        "Low" => ReconciliationBreakSeverity.Low,
        "Info" => ReconciliationBreakSeverity.Info,
        _ => ReconciliationBreakSeverity.Medium
    };

    private static bool IsUnresolvedStatus(ReconciliationBreakStatus status) =>
        status is not ReconciliationBreakStatus.Matched and not ReconciliationBreakStatus.Resolved;

    private static (Guid? BankEntityId, string? SourceScope) ResolveLogicalBreakScope(
        string checkId,
        ReconciliationRunRequest request,
        ReconciliationNormalizedInputs inputs)
    {
        if (checkId.StartsWith("bank-", StringComparison.OrdinalIgnoreCase))
        {
            return (request.BankEntityId, "bank");
        }

        if (checkId.StartsWith("external-statement-", StringComparison.OrdinalIgnoreCase))
        {
            var sources = inputs.ExternalStatementRows
                .Select(static row => row.Source)
                .Where(static source => !string.IsNullOrWhiteSpace(source))
                .Select(static source => source.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            return (null, BuildExternalStatementSourceScope(sources));
        }

        return (null, null);
    }

    private static string BuildExternalStatementSourceScope(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0)
        {
            return "external-statement";
        }

        var builder = new StringBuilder("external-statement:");
        foreach (var source in sources)
        {
            // Length-prefix each provider name before adding a visual separator. Distinct source
            // sets such as ["a,b", "c"] and ["a", "b,c"] must never collapse to one identity.
            builder
                .Append('|')
                .Append(source.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(source);
        }

        return builder.ToString();
    }

    private async Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>> BuildSecurityCoverageIssuesAsync(
        StrategyRunDetail detail,
        string runId,
        CancellationToken ct)
    {
        var issues = new List<ReconciliationSecurityCoverageIssueDto>();

        if (detail.Portfolio is not null)
        {
            issues.AddRange(
                EnumeratePortfolioSecurityPositions(detail.Portfolio)
                    .Where(static position =>
                        !string.IsNullOrWhiteSpace(position.Symbol) &&
                        position.Security is null)
                    .Select(static position => new ReconciliationSecurityCoverageIssueDto(
                        Source: "portfolio",
                        Symbol: position.Symbol,
                        AccountName: null,
                        Reason: $"Portfolio position '{position.Symbol}' is missing a Security Master match.",
                        Code: "SM_RECON_SECURITY_UNRESOLVED",
                        Severity: ReconciliationBreakSeverity.High,
                        EvidenceLink: "/workstation/data/security-master")));
        }

        if (detail.Ledger is not null)
        {
            issues.AddRange(
                detail.Ledger.TrialBalance
                    .Where(static line =>
                        !string.IsNullOrWhiteSpace(line.Symbol) &&
                        line.Security is null)
                    .Select(static line => new ReconciliationSecurityCoverageIssueDto(
                        Source: "ledger",
                        Symbol: line.Symbol!,
                        AccountName: line.AccountName,
                        Reason: $"Ledger coverage for '{line.Symbol}' in '{line.AccountName}' is missing a Security Master match.",
                        Code: "SM_RECON_SECURITY_UNRESOLVED",
                        Severity: ReconciliationBreakSeverity.High,
                        EvidenceLink: "/workstation/data/security-master")));
        }

        if (_securityValidationGate is not null)
        {
            foreach (var scope in EnumerateSecurityScopes(detail))
            {
                ct.ThrowIfCancellationRequested();
                if (scope.HasRetainedIdentityAuthority && (scope.SecurityId is null || scope.SecurityId == Guid.Empty))
                    continue;
                var validation = scope.HasRetainedIdentityAuthority
                    ? await _securityValidationGate.ValidateSecurityAsync(scope.SecurityId!.Value,
                        SecurityValidationWorkflowDto.ReconciliationBreakIntake, workflowReference: runId,
                        actor: "reconciliation-run-service", persistSnapshot: false, symbol: scope.Symbol, ct: ct).ConfigureAwait(false)
                    : await _securityValidationGate.ValidateSymbolAsync(
                        scope.Symbol,
                        SecurityValidationWorkflowDto.ReconciliationBreakIntake,
                        workflowReference: runId,
                        actor: "reconciliation-run-service",
                        persistSnapshot: false,
                        ct)
                    .ConfigureAwait(false);

                foreach (var issue in validation.Report.Issues)
                {
                    issues.Add(new ReconciliationSecurityCoverageIssueDto(
                        Source: scope.Source,
                        Symbol: validation.Symbol ?? scope.Symbol,
                        AccountName: scope.AccountName,
                        Reason: $"Security Master validation {issue.Code}: {issue.Message}",
                        Code: issue.Code,
                        Severity: MapSecurityValidationSeverity(issue.Severity),
                        EvidenceLink: issue.EvidenceLinks.FirstOrDefault()?.Route ?? "/workstation/data/security-master"));
                }
            }
        }

        return issues
            .DistinctBy(static issue => $"{issue.Source}|{issue.Symbol}|{issue.AccountName}|{issue.Code}", StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<PortfolioPositionSummary> EnumeratePortfolioSecurityPositions(PortfolioSummary portfolio)
        => portfolio.HasRetainedAccountingPositionPopulation
            ? portfolio.Positions.Where(position => portfolio.AccountingPositions.Any(row =>
                string.Equals(row.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase)))
            : portfolio.Positions;

    private static IEnumerable<(string Source, string Symbol, string? AccountName, Guid? SecurityId, bool HasRetainedIdentityAuthority)> EnumerateSecurityScopes(StrategyRunDetail detail)
    {
        if (detail.Portfolio is not null)
        {
            if (detail.Portfolio.HasRetainedAccountingPositionPopulation)
            {
                foreach (var position in detail.Portfolio.AccountingPositions.Where(static position => !string.IsNullOrWhiteSpace(position.Symbol)))
                    yield return ("portfolio", position.Symbol.Trim().ToUpperInvariant(), null, position.SecurityId, true);
            }
            else
            {
                foreach (var position in detail.Portfolio.Positions)
                {
                    if (!string.IsNullOrWhiteSpace(position.Symbol))
                        yield return ("portfolio", position.Symbol.Trim().ToUpperInvariant(), null, null, false);
                }
            }
        }

        if (detail.Ledger is not null)
        {
            foreach (var line in detail.Ledger.TrialBalance)
            {
                if (!string.IsNullOrWhiteSpace(line.Symbol))
                {
                    var native = detail.Ledger.AccountingPositions.Where(position =>
                        (position.QuantityUnit is not null || position.Multiplier is not null)
                        && string.Equals(position.Symbol, line.Symbol, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(position.FinancialAccountId, line.FinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var ids = native.Select(static position => position.SecurityId).Distinct().ToArray();
                    yield return ("ledger", line.Symbol!.Trim().ToUpperInvariant(), line.AccountName,
                        ids.Length == 1 ? ids[0] : null, native.Length > 0);
                }
            }
        }
    }

    private static ReconciliationBreakSeverity MapSecurityValidationSeverity(SecurityValidationSeverityDto severity)
        => severity switch
        {
            SecurityValidationSeverityDto.Critical => ReconciliationBreakSeverity.Critical,
            SecurityValidationSeverityDto.Error => ReconciliationBreakSeverity.High,
            SecurityValidationSeverityDto.Warning => ReconciliationBreakSeverity.Medium,
            SecurityValidationSeverityDto.Info => ReconciliationBreakSeverity.Info,
            _ => ReconciliationBreakSeverity.Medium
        };

    private async Task<SecurityMasterAccountingEventResult?> GenerateSecurityMasterAccountingEventsAsync(
        StrategyRunDetail detail,
        ReconciliationRunRequest request,
        CancellationToken ct)
    {
        if (_securityMasterAccountingEventService is null || _securityMasterAccountingEventSourceAdapter is null)
        {
            return null;
        }

        var accountingRequest = await _securityMasterAccountingEventSourceAdapter
            .BuildRequestAsync(detail, request, ct)
            .ConfigureAwait(false);
        if (accountingRequest is null)
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();
        return _securityMasterAccountingEventService.Generate(accountingRequest with
        {
            StrictHistoricalPreview = request.StrictHistoricalPreview || accountingRequest.StrictHistoricalPreview
        });
    }

    /// <summary>
    /// Builds a symbol-keyed authoritative Security Master map from security references that were
    /// already resolved by <see cref="PortfolioReadService"/> and <see cref="LedgerReadService"/>.
    /// Only symbols with a non-null <c>Security</c> property are included.
    /// </summary>
    private static IReadOnlyDictionary<string, SecurityClassificationSummaryDto> BuildSecurityClassifications(
        StrategyRunDetail detail)
    {
        var map = new Dictionary<string, SecurityClassificationSummaryDto>(StringComparer.OrdinalIgnoreCase);

        if (detail.Portfolio is not null)
        {
            foreach (var position in EnumeratePortfolioSecurityPositions(detail.Portfolio))
            {
                if (position.Security is not null &&
                    !string.IsNullOrWhiteSpace(position.Symbol) &&
                    !map.ContainsKey(position.Symbol))
                {
                    map[position.Symbol] = new SecurityClassificationSummaryDto(
                        AssetClass: position.Security.AssetClass,
                        SubType: position.Security.SubType,
                        PrimaryIdentifierKind: "Ticker",
                        PrimaryIdentifierValue: position.Security.PrimaryIdentifier ?? position.Symbol,
                        MatchedIdentifierKind: position.Security.MatchedIdentifierKind,
                        MatchedIdentifierValue: position.Security.MatchedIdentifierValue,
                        MatchedProvider: position.Security.MatchedProvider);
                }
            }
        }

        if (detail.Ledger is not null)
        {
            foreach (var line in detail.Ledger.TrialBalance)
            {
                if (line.Security is not null &&
                    !string.IsNullOrWhiteSpace(line.Symbol) &&
                    !map.ContainsKey(line.Symbol))
                {
                    map[line.Symbol] = new SecurityClassificationSummaryDto(
                        AssetClass: line.Security.AssetClass,
                        SubType: line.Security.SubType,
                        PrimaryIdentifierKind: "Ticker",
                        PrimaryIdentifierValue: line.Security.PrimaryIdentifier ?? line.Symbol,
                        MatchedIdentifierKind: line.Security.MatchedIdentifierKind,
                        MatchedIdentifierValue: line.Security.MatchedIdentifierValue,
                        MatchedProvider: line.Security.MatchedProvider);
                }
            }
        }

        return map;
    }
}
