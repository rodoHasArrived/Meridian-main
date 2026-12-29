using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;

namespace Meridian.Ui.Shared.Services;

internal static partial class TreasuryOverview
{
    private sealed record Figure(ConfirmInstitutionRequest Institution, string Measure, string Currency,
        decimal? Amount, DateOnly? AsOf);

    internal static TreasuryOverviewDto Build(ExternalLiabilityListDto liabilities, TreasuryRegister register,
        IReadOnlyList<TreasuryAccountReview> accounts, List<string> notes)
    {
        var prior = register.Institutions.Select(e => e.Observation.Supersedes).OfType<Guid>().ToHashSet();
        var confirmations = register.Institutions.Select(e => e.Observation).Where(c => !prior.Contains(c.ObservationId)).ToArray();
        var figures = new List<Figure>();
        var dates = new List<TreasuryCalendarDate>();
        var subjects = new List<TreasuryFacilityReview>();
        var byAccount = new Dictionary<Guid, ConfirmInstitutionRequest?>();
        var unmatched = 0;
        var missingCurrency = 0;
        void Add(ConfirmInstitutionRequest? institution, string measure, string? currency, decimal? amount, DateOnly? date)
        {
            if (institution is null)
                return;
            if (Currency(currency) is not { } code)
            {
                missingCurrency++;
                return;
            }
            figures.Add(new(institution, measure, code, amount, date));
        }
        foreach (var account in accounts)
        {
            var confirmed = confirmations.SingleOrDefault(c => c.AccountId == account.AccountId &&
                c.SubjectVersion == account.SubjectVersion);
            if (confirmed is null)
                unmatched++;
            byAccount.Add(account.AccountId, confirmed);
            if (account.CashExcluded is null)
                Add(confirmed, "Reported cash", account.Balance is null ? account.BaseCurrency : account.Balance.Currency,
                    Parse(account.Balance?.Cash), account.Balance?.AsOf);
            if (account.MarginExcluded is null)
                Add(confirmed, "Broker margin", account.MarginCurrency, Parse(account.Margin),
                    account.ReportedAt is { } reported ? DateOnly.FromDateTime(reported.UtcDateTime) : null);
        }
        foreach (var facility in liabilities.Facilities)
        {
            var observed = facility.Current;
            var version = FacilityVersion(observed);
            subjects.Add(new(facility.FacilityId, version));
            var confirmed = confirmations.SingleOrDefault(c => c.FacilityId == facility.FacilityId && c.SubjectVersion == version);
            if (confirmed is null)
                unmatched++;
            Add(confirmed, "Outside principal", observed.Currency, observed.PrincipalOutstanding, observed.AsOfDate);
            if (observed.NextRateResetDate is { } reset)
                dates.Add(new("reset-" + observed.ObservationId, reset, "Rate reset", observed.LenderName, confirmed?.LegalName,
                    null, observed.Currency, observed.EvidenceReference));
            if (observed.MaturityDate is { } maturity)
                dates.Add(new("maturity-" + observed.ObservationId, maturity, "Maturity", observed.LenderName, confirmed?.LegalName,
                    null, observed.Currency, observed.EvidenceReference));
        }
        var replaced = register.Funding.Select(e => e.Observation.Supersedes).OfType<Guid>().ToHashSet();
        foreach (var flow in register.Funding.Select(e => e.Observation).Where(f => !f.Closed && !replaced.Contains(f.ObservationId)))
        {
            var account = accounts.Single(a => a.AccountId == flow.AccountId);
            var unchanged = account.SubjectVersion == flow.AccountVersion;
            if (!unchanged)
                notes.Add($"The account for {flow.Description} on {flow.Due:yyyy-MM-dd} changed. Review the original funding date.");
            dates.Add(new(flow.ObservationId.ToString("D"), flow.Due, flow.Description, account.Name,
                unchanged ? byAccount[flow.AccountId]?.LegalName : null, Number(flow.Amount), flow.Currency, flow.Reference));
        }

        if (unmatched > 0)
            notes.Add($"{unmatched} account or facility records need an institution match before they can enter institution totals.");
        if (missingCurrency > 0)
            notes.Add($"{missingCurrency} observations have no verified currency and were left out of totals.");
        var total = figures.GroupBy(row => new { row.Institution.InstitutionId, row.Institution.LegalName, row.Measure, row.Currency })
            .Select(group =>
            {
                var known = group.Select(row => row.Amount).OfType<decimal>().ToArray();
                var amount = TreasuryAmount.SumExact(known);
                if (amount is null && known.Length != 0)
                    notes.Add($"The {group.Key.Currency} total for {group.Key.LegalName} ({group.Key.Measure}) cannot be displayed exactly.");
                return new TreasuryInstitutionTotal(group.Key.InstitutionId, group.Key.LegalName, group.Key.Measure,
                    group.Key.Currency, Number(amount), group.Count(),
                    group.Count() - known.Length, group.Min(r => r.AsOf), group.Max(r => r.AsOf));
            }).OrderBy(row => row.LegalName).ThenBy(row => row.Currency).ThenBy(row => row.Measure).ToArray();
        var orphaned = CurrentPledges(register).Count(p => p.Quantity > 0m &&
            !accounts.Any(a => a.AccountId == p.AccountId && a.Holdings.Any(h => h.LinkId == p.LinkId && h.HoldingId == p.HoldingId)));
        if (orphaned > 0)
            notes.Add($"{orphaned} active pledges have no verified current holding. Review the original links and quantities.");

        var totals = ExternalLiabilityService.TotalByCurrency(liabilities.Facilities);
        if (totals.Any(t => t.TotalUnavailable))
            notes.Add("Some outside borrowing totals exceed exact decimal precision. Review the individual facilities.");
        return new(liabilities.FundProfileId, liabilities.GeneratedAt, liabilities,
            totals, register, accounts, subjects,
            total, dates.OrderBy(e => e.Due).ThenBy(e => e.EntryId).ToArray(), notes);
    }
}
