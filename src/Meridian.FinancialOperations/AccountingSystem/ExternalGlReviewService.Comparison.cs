using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    private static string DimensionKey(IReadOnlyDictionary<string, string>? dimensions)
        => Digest((dimensions ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new { Key = pair.Key.ToLowerInvariant(), pair.Value }));

    private sealed class Account(string id, string name)
    {
        internal readonly HashSet<string> LocalAccounts = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<Guid> JournalIds = [];
        internal readonly HashSet<string> ProviderIds = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Issues = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, (decimal Debit, decimal Credit)> Dimensions = new(StringComparer.Ordinal);
        internal Contributions? Components;
        internal decimal Opening, Debit, Credit, ProviderOpening, ProviderDebit, ProviderCredit, ProviderClosing;

        internal void Dimension(IReadOnlyDictionary<string, string>? dimensions, decimal debit, decimal credit)
        {
            var key = DimensionKey(dimensions);
            var totals = Dimensions.GetValueOrDefault(key);
            Dimensions[key] = (totals.Debit + debit, totals.Credit + credit);
        }

        internal ExternalGlAccountVarianceDto Row(bool openingKnown)
        {
            var provider = new ExternalGlBalanceBridgeDto(openingKnown ? ProviderOpening : null,
                ProviderDebit, ProviderCredit, ProviderClosing);
            var local = new ExternalGlBalanceBridgeDto(Opening, Debit, Credit, Opening + Debit - Credit);
            if (!openingKnown)
                Issues.Add("OpeningUnavailable");
            if (provider.Unexplained is { } residual && residual != 0m)
                Issues.Add("ProviderRollForwardResidual");
            if (provider.Debit == local.Debit && provider.Credit == local.Credit &&
                Dimensions.Values.Any(pair => pair.Debit != 0m || pair.Credit != 0m))
                Issues.Add("DimensionMismatch");
            if (provider.Debit != local.Debit && provider.Debit - local.Debit == provider.Credit - local.Credit)
                Issues.Add("OffsettingGrossActivity");
            var details = Components?.Finish(this);
            return new(id, name, LocalAccounts.Order(StringComparer.Ordinal).ToArray(), local, provider,
                ProviderIds.Order(StringComparer.Ordinal).ToArray(), JournalIds.Order().ToArray(),
                Issues.Order(StringComparer.Ordinal).ToArray(), Group: details);
        }
    }

    private sealed record ComparisonResult(string LedgerRevision, ExternalGlPeriodComparisonDto Comparison);

    private async Task<ComparisonResult> CompareAsync(ExternalGlReviewScope scope, LedgerBookRecord book,
        IReadOnlyList<LedgerAccountingPeriod> periods, LedgerAccountingPeriod period, ExternalGlPolicyDto policy,
        AccountingSystemImportDetailDto current, AccountingSystemImportDetailDto? prior, CancellationToken ct)
    {
        var basis = current.Summary.TrialBalanceBasis;
        var cumulative = basis is not null || scope.ProviderId.ToLowerInvariant() is TrialBalanceFileSchema.ProviderId or "quickbooks" || prior is not null;
        var issues = new HashSet<string>(StringComparer.Ordinal);
        var currency = book.BaseCurrency;
        var chart = current.ChartAccounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
        var rules = new Dictionary<string, string>(policy.Profile.AccountMappings, StringComparer.OrdinalIgnoreCase);
        var mapped = rules.Values.ToHashSet(StringComparer.Ordinal);
        var groups = new SortedDictionary<string, Account>(StringComparer.Ordinal);
        var activity = new List<ExternalGlReviewLineDto>();
        var openingKnown = !cumulative || prior is not null;
        if (!openingKnown)
            issues.Add("OpeningUnavailable");
        if (prior is not null && ChartHash(prior) != policy.ChartHash)
            issues.Add("OpeningChartChanged");
        if (!integration.HasJournalCoverage(scope, current, currency))
            issues.Add("JournalPopulationUnavailable");
        if (prior is not null && !integration.HasJournalCoverage(scope, prior, currency))
            issues.Add("OpeningPopulationUnavailable");
        if (!SupportsAccrual(book))
            issues.Add("IncompatibleAccountingBasis");
        if (basis is not null && basis.IncomeStatementPeriodStart > period.StartDate)
            issues.Add("FiscalYearBoundaryInsidePeriod");
        if ((current.Summary.ReviewWarnings ?? current.Summary.Warnings).Count != 0
            || prior is not null && (prior.Summary.ReviewWarnings ?? prior.Summary.Warnings).Count != 0)
            issues.Add("ProviderWarnings");
        if (current.Summary.ChartAccountCount != chart.Count || current.Summary.JournalEntryCount != current.JournalEntries.Count
            || current.Summary.TrialBalanceLineCount != current.TrialBalance.Count
            || prior is not null && prior.Summary.TrialBalanceLineCount != prior.TrialBalance.Count)
            issues.Add("IncompleteProviderPopulation");
        if (current.TrialBalance.Count == 0)
            issues.Add("TrialBalanceUnavailable");

        Account Group(string id)
        {
            if (!groups.TryGetValue(id, out var group))
                groups[id] = group = new(id, chart.GetValueOrDefault(id)?.DisplayName ?? id);
            return group;
        }

        foreach (var definition in policy.Groups ?? [])
            Group(definition.ExternalAccountId).Components = new(definition);

        string RollForward(string externalId, DateOnly date)
        {
            if (basis is null || date >= basis.IncomeStatementPeriodStart || !chart.TryGetValue(externalId, out var account)
                || !basis.IncomeStatementAccountCodes.Contains(account.AccountCode, StringComparer.OrdinalIgnoreCase))
                return externalId;
            var retained = chart.Values.Where(a => a.AccountCode == basis.RetainedEarningsAccountCode).Take(2).ToArray();
            if (retained.Length == 1)
                return retained[0].ExternalAccountId;
            issues.Add("RetainedEarningsMappingUnavailable");
            return externalId;
        }

        void Trial(AccountingSystemImportDetailDto source, bool opening)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in source.TrialBalance)
            {
                if (!seen.Add(line.ExternalAccountId))
                    issues.Add("DuplicateTrialBalanceAccount");
                if (line.AsOfDate != source.Summary.PeriodEnd || line.Credit < 0 || line.Debit < 0 || line.Credit > 0 && line.Debit > 0)
                    issues.Add("InvalidTrialBalanceRow");
                if (line.Currency != currency)
                {
                    issues.Add("CurrencyConversionRequired");
                    if (groups.TryGetValue(line.ExternalAccountId, out var affected) && affected.Components != null)
                        affected.Issues.Add("CurrencyConversionRequired");
                    continue;
                }
                var target = opening ? RollForward(line.ExternalAccountId, line.AsOfDate) : line.ExternalAccountId;
                var group = Group(target);
                if (!chart.TryGetValue(line.ExternalAccountId, out var account) || account.AccountCode != line.AccountCode)
                    group.Issues.Add("ChartIdentityMismatch");
                if (group.Components != null && account?.AccountType != line.AccountType)
                    group.Issues.Add("IncompatibleTrialBalanceClassification");
                if (!mapped.Contains(target) && (line.Debit != 0 || line.Credit != 0))
                    group.Issues.Add("UnmappedExternalAccount");
                if (opening)
                    group.ProviderOpening += line.Debit - line.Credit;
                else
                    group.ProviderClosing += line.Debit - line.Credit;
            }
            foreach (var definition in policy.Groups ?? [])
            {
                var id = definition.ExternalAccountId;
                if (!seen.Contains(id) && (!opening || RollForward(id, source.Summary.PeriodEnd) == id))
                    Group(id).Issues.Add(opening ? "MissingGroupOpeningBalance" : "MissingGroupTrialBalance");
            }
            if (source.TrialBalance.Count == 0 || source.TrialBalance.Sum(l => l.Debit) != source.TrialBalance.Sum(l => l.Credit))
                issues.Add(opening ? "InvalidOpeningTrialBalance" : "UnbalancedTrialBalance");
        }
        if (prior is not null)
            Trial(prior, true);
        Trial(current, false);
        var externalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in current.JournalEntries)
        {
            if (!externalIds.Add(entry.ExternalJournalEntryId) || string.IsNullOrWhiteSpace(entry.ExternalJournalEntryId))
                issues.Add("DuplicateOrMissingExternalJournalId");
            if (entry.AccountingDate < period.StartDate || entry.AccountingDate > period.EndDate)
                issues.Add("OutOfPeriodJournal");
            if (entry.Lines.Count < 2 || entry.TotalDebits != entry.TotalCredits || entry.TotalDebits != entry.Lines.Sum(l => l.Debit)
                || entry.TotalCredits != entry.Lines.Sum(l => l.Credit))
                issues.Add("UnbalancedProviderJournal");
            var lineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in entry.Lines)
            {
                if (!lineIds.Add(line.ExternalLineId) || string.IsNullOrWhiteSpace(line.ExternalLineId))
                    issues.Add("DuplicateOrMissingExternalLineId");
                if (line.Currency != currency || entry.Currency != currency)
                {
                    issues.Add("CurrencyConversionRequired");
                    continue;
                }
                var group = Group(line.ExternalAccountId);
                if (!chart.TryGetValue(line.ExternalAccountId, out var account) || account.AccountCode != line.AccountCode)
                    group.Issues.Add("ChartIdentityMismatch");
                if (!mapped.Contains(line.ExternalAccountId))
                    group.Issues.Add("UnmappedExternalAccount");
                if (line.Debit < 0m || line.Credit < 0m || (line.Credit > 0m) == (line.Debit > 0m))
                    group.Issues.Add("InvalidJournalSide");
                group.ProviderDebit += line.Debit;
                group.ProviderCredit += line.Credit;
                group.ProviderIds.Add(entry.ExternalJournalEntryId);
                group.Dimension(line.ProviderDimensions, -line.Debit, -line.Credit);
            }
        }

        var records = await ReadLedgerAsync(periods, period, cumulative, ct).ConfigureAwait(false);
        foreach (var record in records)
        {
            var entry = record.Entry;
            var date = entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
            if (record.AccountingBasis != book.AccountingBasis || record.AccountingPolicyId != book.AccountingPolicyId
                || record.AccountingPolicyVersion != book.AccountingPolicyVersion)
            {
                issues.Add("BookPolicyChanged");
                if (policy.Groups is { Count: > 0 })
                    continue;
            }
            if (basis is not null && string.Equals(entry.Metadata.ActivityType, "period-close", StringComparison.OrdinalIgnoreCase))
                continue;
            var opening = date < period.StartDate;
            foreach (var line in entry.Lines)
            {
                if (line.Currency is { } leg && (leg.FunctionalCurrency != currency || leg.TransactionCurrency != currency ||
                    leg.FxRateToFunctional != 1m || leg.TransactionDebit != line.Debit || leg.TransactionCredit != line.Credit))
                {
                    issues.Add("CurrencyConversionRequired");
                    continue;
                }
                var code = line.Account.Name;
                var target = rules.GetValueOrDefault(code);
                var group = Group(target is null ? "unmapped:" + code : RollForward(target, date));
                if (target is null)
                    group.Issues.Add("UnmappedMeridianAccount");
                group.Components?.Add(group, line.Account, opening, line.Debit, line.Credit);
                group.LocalAccounts.Add(code);
                group.JournalIds.Add(entry.JournalEntryId);
                if (opening)
                {
                    group.Opening += line.Debit - line.Credit;
                    continue;
                }

                var dimensions = ExternalGlPostingService.ReadDimensions(line.Dimensions);
                var source = dimensions with { FundId = dimensions.FundId ?? scope.FundProfileId, BookId = dimensions.BookId ?? scope.LedgerBookId.ToString("D") };
                IReadOnlyDictionary<string, string> providerDimensions = new Dictionary<string, string>();
                if (source.FundId != scope.FundProfileId || !Guid.TryParse(source.BookId, out var lineBook) || lineBook != scope.LedgerBookId)
                    group.Issues.Add("LineScopeMismatch");
                if (policy.Profile.DimensionMappings.Count > 0)
                {
                    try
                    { providerDimensions = ExternalGlPostingService.ResolveDimensions(policy.Profile, source, line.EntryId); }
                    catch (InvalidOperationException) { group.Issues.Add("UnresolvedDimension"); }
                }
                else if (dimensions.ExternalGlDimensions.Count > 0)
                    group.Issues.Add("UnresolvedDimension");
                group.Dimension(providerDimensions, line.Debit, line.Credit);
                group.Debit += line.Debit;
                group.Credit += line.Credit;
                activity.Add(new(entry.JournalEntryId, line.EntryId, date, code, target, line.Debit, line.Credit, providerDimensions));
            }
        }
        if (activity.Sum(l => l.Debit) != activity.Sum(l => l.Credit))
            issues.Add("UnbalancedLedgerActivity");
        var accountRows = groups.Values.Select(g => g.Row(openingKnown)).ToArray();
        var result = new ExternalGlPeriodComparisonDto(currency, cumulative ? "Cumulative" : "PeriodActivity",
            issues.Order(StringComparer.Ordinal).ToArray(), accountRows, activity);
        return new(LedgerRevision(book, period, records), result);
    }

    private async Task<LedgerJournalEntryRecord[]> ReadLedgerAsync(IReadOnlyList<LedgerAccountingPeriod> periods,
        LedgerAccountingPeriod period, bool cumulative, CancellationToken ct)
    {
        var records = new List<LedgerJournalEntryRecord>();
        var entries = new HashSet<Guid>();
        var lines = new HashSet<Guid>();
        foreach (var selected in periods.Where(p => p.PeriodId == period.PeriodId || cumulative && p.EndDate < period.StartDate))
        {
            foreach (var record in await Ledger.GetByPeriodAsync(selected.PeriodId, ct).ConfigureAwait(false))
            {
                var entry = record.Entry;
                var date = entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
                if (record.PeriodId != selected.PeriodId || date < selected.StartDate || date > selected.EndDate
                    || entry.JournalEntryId == Guid.Empty || !entries.Add(entry.JournalEntryId) || entry.Lines.Count < 2
                    || entry.Lines.Any(line => line.JournalEntryId != entry.JournalEntryId || line.EntryId == Guid.Empty || !lines.Add(line.EntryId)
                        || line.Debit < 0 || line.Credit < 0 || (line.Debit > 0) == (line.Credit > 0))
                    || entry.Lines.Sum(line => line.Debit) != entry.Lines.Sum(line => line.Credit))
                    throw new InvalidOperationException("The retained ledger contains an out-of-period, duplicate or unbalanced journal.");
                records.Add(record);
            }
        }
        return records.OrderBy(record => record.GlobalSequence).ThenBy(record => record.Entry.JournalEntryId).ToArray();
    }

    private static string LedgerRevision(LedgerBookRecord book, LedgerAccountingPeriod period, LedgerJournalEntryRecord[] records)
        => Digest(new
        {
            book.LedgerBookId,
            book.AccountingBasis,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            book.BaseCurrency,
            period.PeriodId,
            period.StartDate,
            period.EndDate,
            records
        });

    private static ExternalGlPeriodComparisonDto WithFirstObservation(ExternalGlPeriodComparisonDto result, DateOnly date,
        IReadOnlyList<ExternalGlPeriodReviewDto> reviewed) => result with
        {
            Accounts = result.Accounts.Select(row => row.IsMatched ? row : row with
            {
                FirstObserved = reviewed.Where(p => p.PeriodStart < date
                    && p.Comparison?.Accounts.Any(a => !a.IsMatched && a.ExternalAccountId == row.ExternalAccountId) == true)
                    .Select(p => p.PeriodStart).DefaultIfEmpty(date).Min()
            }).ToArray()
        };
}
