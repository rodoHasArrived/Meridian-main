using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <summary>
/// Builds investor capital-account subledger views from private-capital activity.
/// </summary>
public static class PrivateCapitalCapitalAccountSubledgerBuilder
{
    public static IReadOnlyList<PrivateCapitalCapitalAccountSubledgerDto> Build(
        string fundProfileId,
        Guid? ledgerBookId,
        DateTimeOffset projectedAtUtc,
        IReadOnlyList<PrivateCapitalCapitalAccountActivityDto> capitalAccounts,
        IReadOnlyList<PrivateCapitalFundEventLedgerRecordDto> fundEventRecords,
        IReadOnlyList<PrivateCapitalCapitalAccountSubledgerEntryDto> subledgerEntries,
        IReadOnlyList<PrivateCapitalLedgerImpactDto> ledgerImpacts,
        IReadOnlyList<PrivateCapitalReportOutputDto> reportOutputs,
        IReadOnlyList<AccountingConfigurationValidationIssueDto> projectionValidationIssues)
    {
        var index = new SubledgerIndex(
            capitalAccounts,
            fundEventRecords,
            subledgerEntries,
            ledgerImpacts,
            reportOutputs,
            projectionValidationIssues);
        return BuildKeys(capitalAccounts, fundEventRecords, subledgerEntries)
            .Select(key => BuildOne(fundProfileId, ledgerBookId, projectedAtUtc, key, index))
            .OrderBy(static item => item.CapitalAccountId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.InvestorId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Currency, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static PrivateCapitalCapitalAccountSubledgerDto BuildOne(
        string fundProfileId,
        Guid? ledgerBookId,
        DateTimeOffset projectedAtUtc,
        CapitalAccountSubledgerKey key,
        SubledgerIndex index)
    {
        var matchKey = new MatchKey(key.CapitalAccountId, key.InvestorId, key.Currency);
        var account = index.Accounts[matchKey].FirstOrDefault();
        var records = index.Records[matchKey]
            .OrderByDescending(static item => item.EffectiveDate)
            .ThenBy(static item => item.FundEventId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var entries = index.Entries[matchKey]
            // Use the chronology that BuildCapitalAccountSubledgerEntries used for RunningNetActivity.
            .OrderBy(static item => item.EffectiveDate)
            .ThenBy(static item => item.UpdatedAtUtc)
            .ThenBy(static item => item.FundEventId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.JournalEntryId)
            .ToArray();
        var impacts = index.Impacts[matchKey]
            .OrderBy(static item => item.EffectiveDate)
            .ThenBy(static item => item.LedgerImpactId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var outputs = InSourceOrder(index.Outputs[matchKey]
                .Concat(entries.SelectMany(entry => index.EventLevelOutputs[entry.FundEventId])))
            .OrderByDescending(static item => item.IsPublished)
            .ThenByDescending(static item => item.IsReportReady)
            .ThenBy(static item => item.EffectiveDate)
            .ThenBy(static item => item.ReportOutputId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var fundEventIds = records
            .Select(static item => item.FundEventId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var journalEntryIds = records
            .Select(static item => item.JournalEntryId.ToString("D"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validationIssues = records.SelectMany(static item => item.ValidationIssues)
            .Concat(entries.SelectMany(static item => item.ValidationIssues))
            .Concat(impacts.SelectMany(static item => item.ValidationIssues))
            .Concat(outputs.SelectMany(static item => item.ValidationIssues))
            .Concat(InSourceOrder(fundEventIds.Concat(journalEntryIds).Append(key.CapitalAccountId)
                .SelectMany(targetId => index.IssuesByTarget[targetId])))
            .DistinctBy(static item => $"{item.Severity}|{item.Code}|{item.TargetId}|{item.Message}|{item.SuggestedAction}")
            .OrderByDescending(static item => item.Severity)
            .ThenBy(static item => item.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.TargetId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evidenceLinks = records.SelectMany(static item => item.EvidenceLinks)
            .Concat(entries.SelectMany(static item => item.EvidenceLinks))
            .Concat(impacts.SelectMany(static item => item.EvidenceLinks))
            .Concat(outputs.SelectMany(static item => item.EvidenceLinks))
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var openingNetActivity = entries.Length == 0 ? 0m : entries[0].RunningNetActivity - entries[0].NetCapitalActivity;
        var endingNetActivity = entries.Length == 0
            ? account?.NetActivity ?? records.Sum(static item => item.NetCapitalActivity)
            : entries[^1].RunningNetActivity;
        var firstEffectiveDate = entries.Select(static item => (DateOnly?)item.EffectiveDate)
            .Concat(records.Select(static item => (DateOnly?)item.EffectiveDate))
            .Where(static item => item.HasValue)
            .Min();
        var lastRecord = records
            .OrderByDescending(static item => item.EffectiveDate)
            .ThenBy(static item => item.FundEventId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var activityRoute = PrivateCapitalActivityRoutes.BuildCapitalAccountSubledgerRoute(
            fundProfileId,
            ledgerBookId,
            key.CapitalAccountId,
            key.InvestorId,
            key.Currency);
        var paymentIntentEvidence = PrivateCapitalPaymentIntentEvidenceBuilder.BuildForSubledger(
            records,
            evidenceLinks,
            key.Currency,
            lastRecord?.EffectiveDate ?? account?.LastEffectiveDate,
            account?.NetActivity ?? records.Sum(static item => item.NetCapitalActivity),
            activityRoute);
        var evidenceCategories = PrivateCapitalEvidenceCategoryBuilder.BuildForCapitalAccountSubledger(
            records,
            entries,
            impacts,
            outputs,
            paymentIntentEvidence);
        var readiness = BuildReadiness(
            records,
            evidenceCategories,
            validationIssues,
            activityRoute);

        return new PrivateCapitalCapitalAccountSubledgerDto(
            $"capital-account-subledger:{key.CapitalAccountId}:{key.InvestorId ?? "unassigned"}:{key.Currency}".ToLowerInvariant(),
            fundProfileId,
            ledgerBookId,
            projectedAtUtc,
            key.CapitalAccountId,
            key.InvestorId,
            key.Currency,
            activityRoute,
            account?.Contributions ?? SumByType(records, ManualJournalEntryTypeDto.CapitalCall),
            account?.Distributions ?? SumByType(records, ManualJournalEntryTypeDto.Distribution),
            account?.Subscriptions ?? SumByType(records, ManualJournalEntryTypeDto.Subscription),
            account?.Redemptions ?? SumByType(records, ManualJournalEntryTypeDto.Redemption),
            account?.ManagementFees ?? SumByType(records, ManualJournalEntryTypeDto.ManagementFee),
            openingNetActivity,
            endingNetActivity,
            account?.NetActivity ?? records.Sum(static item => item.NetCapitalActivity),
            records.Length,
            records.Count(static item => item.ApprovalState == ManualJournalEntryStatusDto.Submitted),
            records.Count(static item => item.IsPosted),
            outputs.Count(static item => item.IsPublished),
            evidenceLinks.Length,
            validationIssues.Length,
            firstEffectiveDate,
            lastRecord?.EffectiveDate ?? account?.LastEffectiveDate,
            lastRecord?.FundEventType ?? account?.LastFundEventType,
            evidenceLinks,
            account,
            records,
            entries,
            impacts,
            outputs,
            validationIssues,
            readiness.Readiness,
            readiness.Label,
            readiness.Reason,
            readiness.NextAction,
            readiness.NextActionRoute,
            EvidenceCategories: evidenceCategories,
            PaymentIntentEvidence: paymentIntentEvidence);
    }

    private static PrivateCapitalFundEventLedgerReadinessProjection BuildReadiness(
        IReadOnlyList<PrivateCapitalFundEventLedgerRecordDto> records,
        IReadOnlyList<PrivateCapitalEvidenceCategoryDto> evidenceCategories,
        IReadOnlyList<AccountingConfigurationValidationIssueDto> validationIssues,
        string activityRoute)
    {
        if (validationIssues.Any(static item => item.Severity == AccountingConfigurationValidationSeverityDto.Critical) ||
            records.Any(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.Blocked))
        {
            var blockedRecord = records.FirstOrDefault(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.Blocked);
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.Blocked,
                "Blocked",
                "A critical validation issue or blocked fund event prevents capital-account subledger reliance.",
                "Repair capital-account subledger",
                blockedRecord?.NextActionRoute ?? activityRoute);
        }

        if (records.Count == 0 ||
            evidenceCategories.Any(static item =>
                !item.IsReady &&
                string.Equals(item.CategoryId, "source-support", StringComparison.OrdinalIgnoreCase)))
        {
            var evidenceRecord = records.FirstOrDefault(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.EvidenceMissing);
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.EvidenceMissing,
                records.Count == 0 ? "No fund events" : "Evidence missing",
                records.Count == 0
                    ? "No fund-event ledger records are linked to this capital-account subledger."
                    : "Retained source evidence is missing for one or more fund events in this capital-account subledger.",
                records.Count == 0 ? "Add fund event" : "Attach retained evidence",
                evidenceRecord?.NextActionRoute ?? activityRoute);
        }

        if (records.Any(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.ApprovalPending))
        {
            var approvalRecord = records.First(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.ApprovalPending);
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.ApprovalPending,
                "Approval pending",
                "One or more fund events require approval before the capital-account subledger can be treated as posting ready.",
                "Submit or review approval",
                approvalRecord.NextActionRoute ?? activityRoute);
        }

        if (records.Any(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.PostingReview))
        {
            var postingRecord = records.First(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.PostingReview);
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.PostingReview,
                "Posting review",
                "One or more fund events have approval and evidence but are not posting ready in the ledger.",
                "Review ledger impact",
                postingRecord.NextActionRoute ?? activityRoute);
        }

        if (records.Any(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.ReportReview))
        {
            var reportRecord = records.First(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.ReportReview);
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.ReportReview,
                "Report review",
                "Ledger impact is ready, but one or more retained report outputs are not ready for stakeholder use.",
                "Prepare report output",
                reportRecord.NextActionRoute ?? activityRoute);
        }

        if (evidenceCategories.Any(static item =>
                !item.IsReady &&
                string.Equals(item.CategoryId, "report-output", StringComparison.OrdinalIgnoreCase)))
        {
            var reportRecord = records.FirstOrDefault(static item => !string.IsNullOrWhiteSpace(item.PrimaryReportRoute));
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.ReportReview,
                "Report review",
                "Ledger impact is ready, but capital-account report-output evidence is not complete.",
                "Prepare report output",
                reportRecord?.PrimaryReportRoute ?? reportRecord?.NextActionRoute ?? activityRoute);
        }

        if (records.All(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.Published))
        {
            var publishedRecord = records.First();
            return new(
                PrivateCapitalFundEventLedgerReadinessDto.Published,
                "Published",
                "All fund events in this capital-account subledger have retained evidence, posting-ready ledger impact, capital-account movement, and published report output.",
                "Open published report",
                publishedRecord.NextActionRoute ?? activityRoute);
        }

        var readyRecord = records.FirstOrDefault(static item => item.Readiness == PrivateCapitalFundEventLedgerReadinessDto.Ready) ?? records.First();
        return new(
            PrivateCapitalFundEventLedgerReadinessDto.Ready,
            "Ready",
            "The capital-account subledger has retained evidence, posting-ready ledger impact, capital-account movement, and report output ready for publication.",
            "Review report output",
            readyRecord.NextActionRoute ?? activityRoute);
    }

    private static IReadOnlyList<CapitalAccountSubledgerKey> BuildKeys(
        IReadOnlyList<PrivateCapitalCapitalAccountActivityDto> capitalAccounts,
        IReadOnlyList<PrivateCapitalFundEventLedgerRecordDto> fundEventRecords,
        IReadOnlyList<PrivateCapitalCapitalAccountSubledgerEntryDto> subledgerEntries)
        => capitalAccounts
            .Select(static item => new CapitalAccountSubledgerKey(item.CapitalAccountId, item.InvestorId, item.Currency))
            .Concat(fundEventRecords.Select(static item => new CapitalAccountSubledgerKey(item.CapitalAccountId, item.InvestorId, item.Currency)))
            .Concat(subledgerEntries.Select(static item => new CapitalAccountSubledgerKey(item.CapitalAccountId, item.InvestorId, item.Currency)))
            .Where(static item => !string.IsNullOrWhiteSpace(item.CapitalAccountId))
            .GroupBy(static item => $"{item.CapitalAccountId.Trim().ToUpperInvariant()}|{(item.InvestorId ?? string.Empty).Trim().ToUpperInvariant()}|{item.Currency.Trim().ToUpperInvariant()}")
            .Select(static group => group.First() with
            {
                CapitalAccountId = group.First().CapitalAccountId.Trim(),
                InvestorId = string.IsNullOrWhiteSpace(group.First().InvestorId) ? null : group.First().InvestorId!.Trim(),
                Currency = group.First().Currency.Trim()
            })
            .ToArray();

    private static bool IsEventLevelReportOutput(PrivateCapitalReportOutputDto output)
        => string.Equals(output.CapitalAccountId, "capital-account:unassigned", StringComparison.OrdinalIgnoreCase);

    /// <summary>Restores source order and drops repeats when one item was reached through several keys.</summary>
    private static IEnumerable<T> InSourceOrder<T>(IEnumerable<(int Position, T Item)> matches)
        => matches
            .DistinctBy(static match => match.Position)
            .OrderBy(static match => match.Position)
            .Select(static match => match.Item);

    private static decimal SumByType(
        IReadOnlyList<PrivateCapitalFundEventLedgerRecordDto> records,
        ManualJournalEntryTypeDto entryType)
        => records
            .Where(item => item.FundEvent.EntryType == entryType)
            .Sum(static item => Math.Abs(item.NetCapitalActivity));

    private sealed record CapitalAccountSubledgerKey(
        string CapitalAccountId,
        string? InvestorId,
        string Currency);

    /// <summary>Account identity as stored, compared ignoring case. A missing investor equals an empty one.</summary>
    private readonly struct MatchKey(string? capitalAccountId, string? investorId, string? currency) : IEquatable<MatchKey>
    {
        private readonly string? _capitalAccountId = capitalAccountId;
        private readonly string _investorId = investorId ?? string.Empty;
        private readonly string? _currency = currency;

        public bool Equals(MatchKey other)
            => string.Equals(_capitalAccountId, other._capitalAccountId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(_investorId, other._investorId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(_currency, other._currency, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is MatchKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_capitalAccountId, StringComparer.OrdinalIgnoreCase);
            hash.Add(_investorId, StringComparer.OrdinalIgnoreCase);
            hash.Add(_currency, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    /// <summary>Groups every input once, so building one account does not rescan the whole fund.</summary>
    private sealed class SubledgerIndex(
        IReadOnlyList<PrivateCapitalCapitalAccountActivityDto> capitalAccounts,
        IReadOnlyList<PrivateCapitalFundEventLedgerRecordDto> fundEventRecords,
        IReadOnlyList<PrivateCapitalCapitalAccountSubledgerEntryDto> subledgerEntries,
        IReadOnlyList<PrivateCapitalLedgerImpactDto> ledgerImpacts,
        IReadOnlyList<PrivateCapitalReportOutputDto> reportOutputs,
        IReadOnlyList<AccountingConfigurationValidationIssueDto> projectionValidationIssues)
    {
        public ILookup<MatchKey, PrivateCapitalCapitalAccountActivityDto> Accounts { get; } = capitalAccounts
            .ToLookup(static item => new MatchKey(item.CapitalAccountId, item.InvestorId, item.Currency));

        // A record belongs to its own account and to every account its subledger entries name.
        public ILookup<MatchKey, PrivateCapitalFundEventLedgerRecordDto> Records { get; } = fundEventRecords
            .SelectMany(static item => item.CapitalAccountSubledgerEntries
                .Select(static entry => new MatchKey(entry.CapitalAccountId, entry.InvestorId, entry.Currency))
                .Prepend(new MatchKey(item.CapitalAccountId, item.InvestorId, item.Currency))
                .Distinct()
                .Select(key => (Key: key, Item: item)))
            .ToLookup(static match => match.Key, static match => match.Item);

        public ILookup<MatchKey, PrivateCapitalCapitalAccountSubledgerEntryDto> Entries { get; } = subledgerEntries
            .ToLookup(static item => new MatchKey(item.CapitalAccountId, item.InvestorId, item.Currency));

        public ILookup<MatchKey, PrivateCapitalLedgerImpactDto> Impacts { get; } = ledgerImpacts
            .ToLookup(static item => new MatchKey(item.CapitalAccountId, item.InvestorId, item.Currency));

        public ILookup<MatchKey, (int Position, PrivateCapitalReportOutputDto Item)> Outputs { get; } = reportOutputs
            .Select(static (item, position) => (Position: position, Item: item))
            .ToLookup(static match => new MatchKey(match.Item.CapitalAccountId, match.Item.InvestorId, match.Item.Currency));

        public ILookup<string, (int Position, PrivateCapitalReportOutputDto Item)> EventLevelOutputs { get; } = reportOutputs
            .Select(static (item, position) => (Position: position, Item: item))
            .Where(static match => IsEventLevelReportOutput(match.Item))
            .ToLookup(static match => match.Item.FundEventId, StringComparer.OrdinalIgnoreCase);

        public ILookup<string, (int Position, AccountingConfigurationValidationIssueDto Item)> IssuesByTarget { get; } = projectionValidationIssues
            .Select(static (item, position) => (Position: position, Item: item))
            .Where(static match => match.Item.TargetId is not null)
            .ToLookup(static match => match.Item.TargetId!, StringComparer.OrdinalIgnoreCase);
    }
}
