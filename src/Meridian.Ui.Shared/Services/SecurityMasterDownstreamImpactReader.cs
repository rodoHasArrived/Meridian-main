using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using static Meridian.Application.SecurityMaster.SecurityMasterFieldValues;

namespace Meridian.Ui.Shared.Services;

/// <summary>Loads downstream evidence only for the current request's permitted fund scope.</summary>
public sealed class SecurityMasterDownstreamImpactReader : ISecurityMasterImpactReader
{
    private readonly IStrategyRepository _strategyRepository;
    private readonly PortfolioReadService _portfolioReadService;
    private readonly LedgerReadService _ledgerReadService;
    private readonly ReportGenerationService _reportGenerationService;
    private readonly IReconciliationRunService? _reconciliationRunService;
    private readonly IFundProfileTenancyRegistry? _tenancyRegistry;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly TimeProvider _timeProvider;

    public SecurityMasterDownstreamImpactReader(
        IStrategyRepository strategyRepository,
        PortfolioReadService portfolioReadService,
        LedgerReadService ledgerReadService,
        ReportGenerationService reportGenerationService,
        IReconciliationRunService? reconciliationRunService = null,
        IFundProfileTenancyRegistry? tenancyRegistry = null,
        IHttpContextAccessor? httpContextAccessor = null,
        TimeProvider? timeProvider = null)
    {
        _strategyRepository = strategyRepository ?? throw new ArgumentNullException(nameof(strategyRepository));
        _portfolioReadService = portfolioReadService ?? throw new ArgumentNullException(nameof(portfolioReadService));
        _ledgerReadService = ledgerReadService ?? throw new ArgumentNullException(nameof(ledgerReadService));
        _reportGenerationService = reportGenerationService ?? throw new ArgumentNullException(nameof(reportGenerationService));
        _reconciliationRunService = reconciliationRunService;
        _tenancyRegistry = tenancyRegistry;
        _httpContextAccessor = httpContextAccessor;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<SecurityMasterDownstreamImpactDto> ReadAsync(
        SecurityDetailDto detail,
        string? fundProfileId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(fundProfileId))
        {
            return new SecurityMasterDownstreamImpactDto(
                FundProfileId: null,
                IsScoped: false,
                Severity: SecurityMasterImpactSeverity.Unknown,
                Summary: "Not scoped to a fund profile. Downstream impact is unknown.",
                PortfolioExposureSummary: "Portfolio impact is not scoped.",
                LedgerExposureSummary: "Ledger impact is not scoped.",
                ReconciliationExposureSummary: "Reconciliation impact is not scoped.",
                ReportPackExposureSummary: "Report-pack impact is not scoped.",
                MatchedRunCount: 0,
                PortfolioExposureCount: 0,
                LedgerExposureCount: 0,
                ReconciliationExposureCount: 0,
                ReportPackExposureCount: 0,
                Links: []);
        }

        var normalizedFundProfileId = fundProfileId.Trim();

        // A scope with no confirmed access must never look like a verified fund with no exposure.
        if (!await IsFundAccessibleToCurrentTenantAsync(normalizedFundProfileId, ct).ConfigureAwait(false))
        {
            return BuildWithheldFundImpact(normalizedFundProfileId);
        }

        var relatedRuns = await LoadFundRunsAsync(normalizedFundProfileId, ct).ConfigureAwait(false);
        if (relatedRuns.Count == 0)
        {
            return new SecurityMasterDownstreamImpactDto(
                FundProfileId: normalizedFundProfileId,
                IsScoped: true,
                Severity: SecurityMasterImpactSeverity.None,
                Summary: $"Fund profile {normalizedFundProfileId} has no recorded runs in the workstation store.",
                PortfolioExposureSummary: "No scoped portfolio exposure detected.",
                LedgerExposureSummary: "No scoped ledger exposure detected.",
                ReconciliationExposureSummary: "No scoped reconciliation exposure detected.",
                ReportPackExposureSummary: "No scoped report-pack exposure detected.",
                MatchedRunCount: 0,
                PortfolioExposureCount: 0,
                LedgerExposureCount: 0,
                ReconciliationExposureCount: 0,
                ReportPackExposureCount: 0,
                Links: []);
        }

        var portfolioTasks = relatedRuns
            .Select(run => _portfolioReadService.BuildSummaryAsync(run, ct))
            .ToArray();
        var ledgerTasks = relatedRuns
            .Select(run => _ledgerReadService.BuildSummaryAsync(run, ct))
            .ToArray();

        var combinedTasks = portfolioTasks
            .Cast<Task>()
            .Concat(ledgerTasks)
            .ToArray();

        await Task.WhenAll(combinedTasks).ConfigureAwait(false);

        var portfolios = new List<PortfolioSummary?>(portfolioTasks.Length);
        foreach (var task in portfolioTasks)
        {
            portfolios.Add(await task.ConfigureAwait(false));
        }

        var ledgers = new List<LedgerSummary?>(ledgerTasks.Length);
        foreach (var task in ledgerTasks)
        {
            ledgers.Add(await task.ConfigureAwait(false));
        }

        var normalizedIdentifiers = BuildNormalizedIdentifierSet(detail);
        var portfolioRunCount = 0;
        var portfolioExposureCount = 0;

        foreach (var portfolio in portfolios.Where(static portfolio => portfolio is not null))
        {
            var matches = portfolio!.Positions.Count(position => MatchesSecurity(position.Symbol, position.Security?.SecurityId, detail, normalizedIdentifiers));
            if (matches == 0)
            {
                continue;
            }

            portfolioRunCount++;
            portfolioExposureCount += matches;
        }

        var ledgerRunCount = 0;
        var ledgerExposureCount = 0;
        foreach (var ledger in ledgers.Where(static ledger => ledger is not null))
        {
            var matches = ledger!.TrialBalance.Count(line => MatchesSecurity(line.Symbol, line.Security?.SecurityId, detail, normalizedIdentifiers));
            if (matches == 0)
            {
                continue;
            }

            ledgerRunCount++;
            ledgerExposureCount += matches;
        }

        var reconciliationRunCount = 0;
        var reconciliationExposureCount = 0;
        var reconciliationUnavailableRunCount = _reconciliationRunService is null ? relatedRuns.Count : 0;
        if (_reconciliationRunService is not null)
        {
            foreach (var run in relatedRuns)
            {
                ct.ThrowIfCancellationRequested();

                var detailResult = await _reconciliationRunService
                    .GetLatestForRunAsync(run.RunId, ct)
                    .ConfigureAwait(false);
                if (detailResult is null)
                {
                    reconciliationUnavailableRunCount++;
                    continue;
                }

                if (detailResult?.SecurityCoverageIssues is null)
                {
                    continue;
                }

                var issueMatches = detailResult.SecurityCoverageIssues.Count(issue =>
                    MatchesSecurity(issue.Symbol, securityId: null, detail, normalizedIdentifiers));
                if (issueMatches == 0)
                {
                    continue;
                }

                reconciliationRunCount++;
                reconciliationExposureCount += issueMatches;
            }
        }

        var reportPackExposureCount = 0;
        if (relatedRuns.Any(run => run.Metrics?.Ledger is not null))
        {
            var report = await _reportGenerationService
                .GenerateAsync(
                    new ReportRequest(
                        FundId: normalizedFundProfileId,
                        AsOf: _timeProvider.GetUtcNow(),
                        FundLedger: BuildFundLedgerBook(normalizedFundProfileId, relatedRuns)),
                    ct)
                .ConfigureAwait(false);

            reportPackExposureCount = report.TrialBalance.Count(row =>
                MatchesSecurity(row.Symbol, securityId: null, detail, normalizedIdentifiers));
        }

        var missingPortfolios = portfolios.Count(static summary => summary is null);
        var missingLedgers = ledgers.Count(static summary => summary is null);
        var incomplete = missingPortfolios > 0 || missingLedgers > 0;
        var severity = DetermineImpactSeverity(
            portfolioExposureCount,
            ledgerExposureCount,
            reconciliationExposureCount,
            reportPackExposureCount,
            incomplete || reconciliationUnavailableRunCount > 0);

        var overallSummary = BuildImpactSummary(
            relatedRuns.Count,
            portfolioExposureCount,
            ledgerExposureCount,
            reconciliationExposureCount,
            reportPackExposureCount,
            reconciliationUnavailableRunCount);
        if (incomplete)
        {
            overallSummary = $"Downstream evidence is incomplete. Missing {missingPortfolios} portfolio and {missingLedgers} ledger summaries across {relatedRuns.Count} scoped run(s)."
                + (reconciliationUnavailableRunCount > 0
                    ? $" Reconciliation impact has not been materialized for {reconciliationUnavailableRunCount} scoped run(s)."
                    : string.Empty);
        }

        var reconciliationExposureSummary = reconciliationExposureCount == 0
            ? reconciliationUnavailableRunCount == 0
                ? "No scoped reconciliation exposure detected."
                : $"Reconciliation impact has not been materialized for {reconciliationUnavailableRunCount} scoped run(s)."
            : reconciliationUnavailableRunCount == 0
                ? $"{reconciliationExposureCount} reconciliation issue(s) across {reconciliationRunCount} run(s) reference this security."
                : $"{reconciliationExposureCount} reconciliation issue(s) across {reconciliationRunCount} run(s) reference this security. Reconciliation impact is still unavailable for {reconciliationUnavailableRunCount} scoped run(s).";

        var links = new List<SecurityMasterImpactLinkDto>(4);
        if (portfolioExposureCount > 0)
        {
            links.Add(new SecurityMasterImpactLinkDto(
                Target: "portfolio",
                Label: "Open Portfolio Impact",
                Summary: $"{portfolioExposureCount} position(s) across {portfolioRunCount} run(s) reference this security.",
                Severity: SecurityMasterImpactSeverity.Low,
                IsActive: true));
        }

        if (ledgerExposureCount > 0)
        {
            links.Add(new SecurityMasterImpactLinkDto(
                Target: "ledger",
                Label: "Open Ledger Impact",
                Summary: $"{ledgerExposureCount} ledger line(s) across {ledgerRunCount} run(s) reference this security.",
                Severity: SecurityMasterImpactSeverity.Medium,
                IsActive: true));
        }

        if (reconciliationExposureCount > 0)
        {
            links.Add(new SecurityMasterImpactLinkDto(
                Target: "reconciliation",
                Label: "Open Reconciliation Impact",
                Summary: $"{reconciliationExposureCount} reconciliation issue(s) across {reconciliationRunCount} run(s) reference this security.",
                Severity: SecurityMasterImpactSeverity.High,
                IsActive: true));
        }

        if (reportPackExposureCount > 0)
        {
            links.Add(new SecurityMasterImpactLinkDto(
                Target: "reportPack",
                Label: "Open Report Pack Impact",
                Summary: $"{reportPackExposureCount} report-pack row(s) reference this security in the current fund scope.",
                Severity: SecurityMasterImpactSeverity.High,
                IsActive: true));
        }

        return new SecurityMasterDownstreamImpactDto(
            FundProfileId: normalizedFundProfileId,
            IsScoped: true,
            Severity: severity,
            Summary: overallSummary,
            PortfolioExposureSummary: missingPortfolios > 0 ? $"Portfolio evidence unavailable for {missingPortfolios} scoped run(s)." : portfolioExposureCount == 0
                ? "No scoped portfolio exposure detected."
                : $"{portfolioExposureCount} position(s) across {portfolioRunCount} run(s) reference this security.",
            LedgerExposureSummary: missingLedgers > 0 ? $"Ledger evidence unavailable for {missingLedgers} scoped run(s)." : ledgerExposureCount == 0
                ? "No scoped ledger exposure detected."
                : $"{ledgerExposureCount} ledger line(s) across {ledgerRunCount} run(s) reference this security.",
            ReconciliationExposureSummary: reconciliationExposureSummary,
            ReportPackExposureSummary: reportPackExposureCount == 0
                ? "No scoped report-pack exposure detected."
                : $"{reportPackExposureCount} report-pack row(s) reference this security.",
            MatchedRunCount: relatedRuns.Count,
            PortfolioExposureCount: portfolioExposureCount,
            LedgerExposureCount: ledgerExposureCount,
            ReconciliationExposureCount: reconciliationExposureCount,
            ReportPackExposureCount: reportPackExposureCount,
            Links: links);
    }

    /// <summary>
    /// Enumerates the process-wide run store for a single fund. Callers MUST first gate access with
    /// <see cref="IsFundAccessibleToCurrentTenantAsync"/> (tenant isolation, SEC-005): the run store carries
    /// no tenant key, so a foreign fund's runs are withheld at the impact/open-lot boundaries — a foreign
    /// scope yields a withheld/Unknown impact and empty lots, never a misleading empty "no runs" result.
    /// </summary>
    internal async Task<IReadOnlyList<StrategyRunEntry>> LoadFundRunsAsync(string fundProfileId, CancellationToken ct)
    {
        var runs = new List<StrategyRunEntry>();
        await foreach (var run in _strategyRepository.GetAllRunsAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (string.Equals(run.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            {
                runs.Add(run);
            }
        }

        return runs
            .OrderByDescending(static run => run.StartedAt)
            .ThenBy(static run => run.RunId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// A deployment without a tenancy registry retains its single-deployment scope. Once a
    /// registry is configured, absent caller identity and indeterminate ownership withhold data.
    /// </summary>
    internal async Task<bool> IsFundAccessibleToCurrentTenantAsync(string fundProfileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_tenancyRegistry is null)
        {
            return true;
        }

        if (_httpContextAccessor?.HttpContext is not { } context)
        {
            return false;
        }

        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!tenant.HasTenantScope)
        {
            return false;
        }

        try
        {
            // IsAccessibleAsync alone also allows unbound funds. Never infer zero exposure
            // from an unknown fund and never claim an owner as a side effect of a read.
            var fund = fundProfileId.Trim();
            var owner = await _tenancyRegistry.ResolveAsync(fund, ct).ConfigureAwait(false);
            return owner is not null
                && string.Equals(owner.FundProfileId, fund, StringComparison.OrdinalIgnoreCase)
                && owner.IsHeldBy(tenant.TenantId)
                && (string.IsNullOrWhiteSpace(owner.CompanyId)
                    || string.Equals(owner.CompanyId.Trim(), tenant.CompanyId?.Trim(), StringComparison.OrdinalIgnoreCase))
                && await _tenancyRegistry.IsAccessibleAsync(fund, tenant.TenantId!, tenant.CompanyId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    internal async Task<string?> SanitizeFundScopeAsync(string? fundProfileId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fundProfileId))
        {
            return fundProfileId;
        }

        return await IsFundAccessibleToCurrentTenantAsync(fundProfileId, ct).ConfigureAwait(false)
            ? fundProfileId
            : null;
    }

    /// <summary>
    /// Downstream-impact result for a fund with unconfirmed access: scoped but
    /// withheld with <see cref="SecurityMasterImpactSeverity.Unknown"/> (SEC-005). Unknown — not None —
    /// keeps the foreign scope out of low-risk gates such as bulk conflict resolution while disclosing no
    /// runs or exposures.
    /// </summary>
    private static SecurityMasterDownstreamImpactDto BuildWithheldFundImpact(string fundProfileId)
        => new(
            FundProfileId: fundProfileId,
            IsScoped: true,
            Severity: SecurityMasterImpactSeverity.Unknown,
            Summary: $"Fund profile {fundProfileId} has no confirmed access. Downstream impact is withheld.",
            PortfolioExposureSummary: "Portfolio impact is withheld until fund access is confirmed.",
            LedgerExposureSummary: "Ledger impact is withheld until fund access is confirmed.",
            ReconciliationExposureSummary: "Reconciliation impact is withheld until fund access is confirmed.",
            ReportPackExposureSummary: "Report-pack impact is withheld until fund access is confirmed.",
            MatchedRunCount: 0,
            PortfolioExposureCount: 0,
            LedgerExposureCount: 0,
            ReconciliationExposureCount: 0,
            ReportPackExposureCount: 0,
            Links: []);

    private static FundLedgerBook BuildFundLedgerBook(string fundProfileId, IReadOnlyList<StrategyRunEntry> runs)
    {
        var ledgerBook = new FundLedgerBook(fundProfileId);
        foreach (var run in runs)
        {
            foreach (var journalEntry in run.Metrics?.Ledger?.Journal ?? [])
            {
                ledgerBook.FundLedger.Post(journalEntry);
            }
        }

        return ledgerBook;
    }

    internal static int GetImpactLinkOrder(SecurityMasterImpactLinkDto link)
        => link.Target switch
        {
            "reconciliation" => 0,
            "ledger" => 1,
            "reportPack" => 2,
            "portfolio" => 3,
            _ => 4
        };

    private static SecurityMasterImpactSeverity DetermineImpactSeverity(
        int portfolioExposureCount,
        int ledgerExposureCount,
        int reconciliationExposureCount,
        int reportPackExposureCount,
        bool incomplete)
    {
        if (reconciliationExposureCount > 0 || reportPackExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.High;
        }

        if (ledgerExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.Medium;
        }

        if (incomplete)
        {
            return SecurityMasterImpactSeverity.Unknown;
        }

        if (portfolioExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.Low;
        }

        return SecurityMasterImpactSeverity.None;
    }

    private static string BuildImpactSummary(
        int matchedRunCount,
        int portfolioExposureCount,
        int ledgerExposureCount,
        int reconciliationExposureCount,
        int reportPackExposureCount,
        int reconciliationUnavailableRunCount)
    {
        if (portfolioExposureCount == 0 &&
            ledgerExposureCount == 0 &&
            reconciliationExposureCount == 0 &&
            reportPackExposureCount == 0)
        {
            if (reconciliationUnavailableRunCount > 0)
            {
                return $"Reconciliation impact has not been materialized for {reconciliationUnavailableRunCount} of {matchedRunCount} scoped run(s).";
            }

            return $"No downstream exposure detected across {matchedRunCount} scoped run(s).";
        }

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{matchedRunCount} scoped run(s) checked • " +
            $"portfolio {portfolioExposureCount}, ledger {ledgerExposureCount}, reconciliation {reconciliationExposureCount}, report pack {reportPackExposureCount}.");

        if (reconciliationUnavailableRunCount > 0)
        {
            summary += string.Create(
                CultureInfo.InvariantCulture,
                $" Reconciliation impact still needs refresh for {reconciliationUnavailableRunCount} scoped run(s).");
        }

        return summary;
    }

    internal static HashSet<string> BuildNormalizedIdentifierSet(SecurityDetailDto detail)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identifier in detail.Identifiers)
        {
            identifiers.Add(NormalizeComparableString(SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(identifier)));
        }

        foreach (var alias in detail.Aliases.Where(static alias => alias.IsEnabled))
        {
            identifiers.Add(NormalizeComparableString(SecurityIdentifierNormalizer.NormalizeAliasValue(alias.AliasKind, alias.AliasValue)));
        }

        identifiers.Add(NormalizeComparableString(detail.DisplayName));
        return identifiers;
    }

    internal static bool MatchesSecurity(
        string? symbol,
        Guid? securityId,
        SecurityDetailDto detail,
        ISet<string> normalizedIdentifiers)
    {
        if (securityId.HasValue)
        {
            return securityId.Value == detail.SecurityId;
        }

        if (string.IsNullOrWhiteSpace(symbol))
        {
            return false;
        }

        return normalizedIdentifiers.Contains(NormalizeComparableString(symbol));
    }
}
