using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.Accounts;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.PortfolioRecords.FundAccounts;

internal static class AccountReadinessAssembler
{
    internal static AccountReadinessSnapshotDto BuildReadinessSnapshot(
        AccountSummaryDto account,
        AccountSyncHistoryEntryDto? latestSync,
        IReadOnlyCollection<MarginSnapshotDto> marginSnapshots,
        AccountSyncHistoryEntryDto? lastSuccessfulSync,
        int openBreakCount,
        DateTimeOffset now)
    {
        var providerLinkStatus = latestSync?.ProviderLinkStatus ?? InferProviderLinkStatus(account);
        var issues = AccountReadinessChecks.BuildStatusIssues(account, latestSync).ToList();

        if (providerLinkStatus == AccountProviderLinkStatusDto.NotLinked)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.provider_link.missing",
                AccountReadinessSeverityDto.Critical,
                "Provider link missing",
                "Account is not linked to a provider, custodian, bank, or broker identity.",
                account.AccountId,
                Capability: latestSync?.Capability,
                SuggestedAction: "Link the Meridian account to the external provider account before accepting sync readiness."));
        }
        else if (providerLinkStatus is AccountProviderLinkStatusDto.Unauthorized
                 or AccountProviderLinkStatusDto.Revoked
                 or AccountProviderLinkStatusDto.Expired
                 or AccountProviderLinkStatusDto.Unsupported)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.provider_link.unavailable",
                AccountReadinessSeverityDto.Critical,
                "Provider link unavailable",
                $"Provider link status is {providerLinkStatus}.",
                account.AccountId,
                latestSync?.ProviderId,
                latestSync?.ExternalAccountId,
                latestSync?.Capability,
                "Repair or verify the provider link before running account sync.",
                ResolveEvidenceLink(latestSync)));
        }

        if (latestSync is null)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.sync.never_run",
                AccountReadinessSeverityDto.Warning,
                "Account sync has not run",
                "No durable account sync history exists for this account.",
                account.AccountId,
                SuggestedAction: "Run the account sync or import account evidence before using account data for downstream workflows."));
        }
        else
        {
            if (latestSync.Status == AccountSyncStatusDto.Failed)
            {
                issues.Add(new AccountReadinessIssueDto(
                    "account.sync.failed",
                    AccountReadinessSeverityDto.Critical,
                    "Latest account sync failed",
                    latestSync.FailureMessage ?? $"Latest {latestSync.Capability} sync failed with {latestSync.FailureKind}.",
                    account.AccountId,
                    latestSync.ProviderId,
                    latestSync.ExternalAccountId,
                    latestSync.Capability,
                    "Review provider connectivity, credentials, and the sync evidence before retrying.",
                    ResolveEvidenceLink(latestSync)));
            }

            if (latestSync.FreshUntil is { } freshUntil && freshUntil < now)
            {
                issues.Add(new AccountReadinessIssueDto(
                    "account.sync.stale",
                    AccountReadinessSeverityDto.Warning,
                    "Account sync is stale",
                    $"Latest {latestSync.Capability} sync was fresh until {freshUntil:O}.",
                    account.AccountId,
                    latestSync.ProviderId,
                    latestSync.ExternalAccountId,
                    latestSync.Capability,
                    "Run account sync again before relying on balances, positions, activity, or margin state.",
                    ResolveEvidenceLink(latestSync)));
            }

            if (latestSync.SecurityMissingCount > 0)
            {
                issues.Add(new AccountReadinessIssueDto(
                    "account.security_master.coverage_missing",
                    AccountReadinessSeverityDto.Warning,
                    "Security Master coverage gap",
                    $"{latestSync.SecurityMissingCount} synced position(s) are missing Security Master coverage.",
                    account.AccountId,
                    latestSync.ProviderId,
                    latestSync.ExternalAccountId,
                    latestSync.Capability,
                    "Map missing securities before posting security-linked activity or accepting reconciliation.",
                    ResolveEvidenceLink(latestSync)));
            }
        }

        if (RequiresMarginReadiness(account, latestSync, marginSnapshots.Count > 0))
            AddMarginReadinessIssues(account, latestSync, MarginSnapshotSelection.LatestEffective(marginSnapshots, now), now, issues);

        if (string.IsNullOrWhiteSpace(account.LedgerReference))
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.ledger_mapping.missing",
                AccountReadinessSeverityDto.Critical,
                "Ledger mapping missing",
                "Account does not have a ledger reference.",
                account.AccountId,
                latestSync?.ProviderId,
                latestSync?.ExternalAccountId,
                latestSync?.Capability,
                "Map the account to a ledger reference before posting account activity."));
        }

        if (openBreakCount > 0)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.reconciliation.breaks_open",
                AccountReadinessSeverityDto.Warning,
                "Unresolved reconciliation breaks",
                $"{openBreakCount} account reconciliation break(s) remain open.",
                account.AccountId,
                latestSync?.ProviderId,
                latestSync?.ExternalAccountId,
                latestSync?.Capability,
                "Review and resolve reconciliation breaks before accepting account readiness."));
        }

        return new AccountReadinessSnapshotDto(
            account.AccountId,
            now,
            providerLinkStatus,
            latestSync?.Status,
            lastSuccessfulSync?.CompletedAt ?? lastSuccessfulSync?.AttemptedAt,
            latestSync?.FreshUntil,
            IsReady: issues.Count == 0,
            Issues: issues);
    }

    private static bool RequiresMarginReadiness(
        AccountSummaryDto account,
        AccountSyncHistoryEntryDto? latestSync,
        bool hasMarginHistory)
        => account.AccountType == AccountTypeDto.Margin
           || hasMarginHistory
           || string.Equals(latestSync?.Capability, "margin-sync", StringComparison.OrdinalIgnoreCase)
           || string.Equals(latestSync?.Capability, "brokerage-margin", StringComparison.OrdinalIgnoreCase);

    private static void AddMarginReadinessIssues(
        AccountSummaryDto account,
        AccountSyncHistoryEntryDto? latestSync,
        MarginSnapshotDto? latestMargin,
        DateTimeOffset now,
        List<AccountReadinessIssueDto> issues)
    {
        if (latestMargin is null)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.snapshot.missing",
                AccountReadinessSeverityDto.Critical,
                "Margin snapshot missing",
                "No recorded margin snapshot is in effect yet.",
                account.AccountId,
                latestSync?.ProviderId,
                latestSync?.ExternalAccountId,
                latestSync?.Capability,
                "Import or sync margin requirements before accepting account readiness.",
                ResolveEvidenceLink(latestSync)));
            return;
        }

        var evidenceLink = ResolveMarginEvidenceLink(latestMargin) ?? ResolveEvidenceLink(latestSync);

        if (latestMargin.MarginType == MarginModelTypeDto.Unsupported)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.model.unsupported",
                AccountReadinessSeverityDto.Critical,
                "Unsupported margin model",
                "Latest margin snapshot uses an unsupported margin model.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Map the provider margin model to a supported Reg T, portfolio margin, or house margin policy.",
                evidenceLink));
        }

        if (latestMargin.FreshUntil is { } freshUntil && freshUntil < now)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.snapshot.stale",
                AccountReadinessSeverityDto.Warning,
                "Margin snapshot is stale",
                $"Latest margin snapshot was fresh until {freshUntil:O}.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Refresh margin state before relying on buying power, excess liquidity, or margin-call status.",
                evidenceLink));
        }

        if (latestMargin.MissingRequirementCount > 0
            || (latestMargin.Requirements.Count == 0 && latestMargin.MaintenanceMargin.GetValueOrDefault() > 0m))
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.requirements.missing",
                AccountReadinessSeverityDto.Critical,
                "Margin requirement data missing",
                latestMargin.MissingRequirementCount > 0
                    ? $"{latestMargin.MissingRequirementCount} position-level margin requirement(s) are missing."
                    : "Account-level maintenance margin exists without position-level margin requirements.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Sync or import provider position-level margin requirements before accepting readiness.",
                evidenceLink));
        }

        if (latestMargin.ExcessLiquidity is < 0m)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.excess_liquidity.negative",
                AccountReadinessSeverityDto.Critical,
                "Negative excess liquidity",
                $"Excess liquidity is {latestMargin.ExcessLiquidity.Value} {latestMargin.Currency}.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Review margin utilization and provider margin-call state before trading.",
                evidenceLink));
        }

        if (latestMargin.MarginCallStatus is MarginCallStatusDto.Active or MarginCallStatusDto.Potential)
        {
            issues.Add(new AccountReadinessIssueDto(
                latestMargin.MarginCallStatus == MarginCallStatusDto.Active
                    ? "account.margin.call.active"
                    : "account.margin.call.potential",
                latestMargin.MarginCallStatus == MarginCallStatusDto.Active
                    ? AccountReadinessSeverityDto.Critical
                    : AccountReadinessSeverityDto.Warning,
                latestMargin.MarginCallStatus == MarginCallStatusDto.Active
                    ? "Margin call active"
                    : "Potential margin call",
                $"Latest margin snapshot reports {latestMargin.MarginCallStatus} margin-call status.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Resolve or approve the margin exception before accepting account readiness.",
                evidenceLink));
        }

        if (latestMargin.MissingCollateralClassificationCount > 0)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.collateral_classification.missing",
                AccountReadinessSeverityDto.Warning,
                "Collateral classification missing",
                $"{latestMargin.MissingCollateralClassificationCount} collateral or position classification(s) are missing.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Classify collateral eligibility and haircuts before relying on margin availability.",
                evidenceLink));
        }

        if (latestMargin.ConcentrationLimitBreachCount > 0)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.concentration_limit.breached",
                AccountReadinessSeverityDto.Warning,
                $"{latestMargin.ConcentrationLimitBreachCount} concentration limit breach(es)",
                "Latest margin snapshot reports concentration-limit pressure.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Review concentration limits and margin exception approval before accepting readiness.",
                evidenceLink));
        }

        if (latestMargin.IsLiveAccount && !latestMargin.ApprovedForLiveMargin)
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.live_approval.missing",
                AccountReadinessSeverityDto.Critical,
                "Live margin approval missing",
                "Live margin account has not been explicitly approved for governed live-account use.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Capture governance approval before using this live margin account for trading or posting.",
                evidenceLink));
        }

        if (!string.IsNullOrWhiteSpace(latestSync?.ProviderId)
            && !string.IsNullOrWhiteSpace(latestMargin.ProviderId)
            && !string.Equals(latestSync.ProviderId, latestMargin.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new AccountReadinessIssueDto(
                "account.margin.provider_mismatch",
                AccountReadinessSeverityDto.Warning,
                "Margin provider mismatch",
                $"Latest sync provider is {latestSync.ProviderId}, but latest margin snapshot provider is {latestMargin.ProviderId}.",
                account.AccountId,
                latestMargin.ProviderId,
                latestMargin.ExternalAccountId,
                "margin",
                "Verify provider account mapping before accepting margin readiness.",
                evidenceLink));
        }
    }

    private static AccountProviderLinkStatusDto InferProviderLinkStatus(AccountSummaryDto account)
    {
        if (!string.IsNullOrWhiteSpace(account.Institution))
            return AccountProviderLinkStatusDto.Linked;
        if (account.AccountType == AccountTypeDto.Bank && !string.IsNullOrWhiteSpace(account.BankDetails?.BankName))
            return AccountProviderLinkStatusDto.Linked;
        return AccountProviderLinkStatusDto.NotLinked;
    }

    private static string? ResolveEvidenceLink(AccountSyncHistoryEntryDto? latestSync)
        => NormalizeOptional(latestSync?.RawEvidencePath) ?? NormalizeOptional(latestSync?.ProjectionEvidencePath);

    private static string? ResolveMarginEvidenceLink(MarginSnapshotDto? latestMargin)
        => NormalizeOptional(latestMargin?.SnapshotEvidencePath) ?? NormalizeOptional(latestMargin?.AgreementEvidencePath);

}
