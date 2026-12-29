using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed partial class MeridianReviewSource
{
    private async Task<OwnerRead> CapitalAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        var scope = grant.Scope;
        Require(!string.IsNullOrWhiteSpace(grant.FamilyOfficeId));
        var owner = services.GetRequiredService<IPrivateCapitalLifecycleSource>();
        var read = await owner.ReadAsync(grant.FamilyOfficeId!, new HashSet<string>(StringComparer.Ordinal) { scope.Entity },
            date, cutoff, ct).ConfigureAwait(false);
        Require(read.IsAvailable);
        var row = read.Commitments.Single(c => c.CommitmentId == grant.OwnerId);
        Require(row.EntityId == scope.Entity && row.Currency == scope.Currency && row.AsOfDate <= date && !(row.ValuationDate > date) &&
            row.BalancesAvailable && row.SourceRevision > 0 && row.RecordedAtUtc <= cutoff &&
            !string.IsNullOrWhiteSpace(row.SnapshotId) && !string.IsNullOrWhiteSpace(row.SourceContentSha256));
        var id = row.SnapshotId!;
        var report = new Review();
        report.Add("Retained commitment", row.CommitmentAmount, source: id);
        report.Add("Retained called", row.CalledAmount, source: id);
        report.Add("Retained unfunded", row.UnfundedAmount, source: id);
        report.Add("Retained distributions", row.DistributedAmount, source: id);
        report.Add("Retained NAV", row.CurrentNav, source: id);
        report.Add("Valuation age", row.ValuationDate.HasValue ? date.DayNumber - row.ValuationDate.Value.DayNumber : null, "days", id);
        var activity = read.Activities.Where(a => a.CommitmentId == grant.OwnerId)
            .OrderBy(a => a.EffectiveDate).ThenBy(a => a.ActivityId, StringComparer.Ordinal).ToArray();
        Require(activity.Length <= 10000);
        foreach (var a in activity)
        {
            Require(a.EntityId == scope.Entity && a.Currency == scope.Currency && a.EffectiveDate <= date && a.AsOfDate <= date);
            report.Add($"{a.EffectiveDate:yyyy-MM-dd} {a.ActivityType} ({a.Status})", a.Amount, source: a.ActivityId);
        }
        var evidence = JsonSerializer.SerializeToElement(new
        {
            row.CommitmentId,
            row.SourceContentSha256,
            row.AsOfDate,
            row.ValuationDate,
            row.CommitmentAmount,
            row.CalledAmount,
            row.UnfundedAmount,
            row.DistributedAmount,
            row.CurrentNav,
            Activity = activity.Select(a => new { a.ActivityId, a.ActivityType, a.EffectiveDate, a.Amount, a.Status, a.DueDate })
        });
        return new(id, row.SourceRevision!.Value, row.RecordedAtUtc!.Value, evidence, report, facts =>
        {
            var fund = facts.Deserialize<Interest>(Json)!;
            Require(fund.Investor == scope.Entity && fund.Agreement == row.CommitmentId &&
                fund.Vintage == row.VintageYear && fund.AmendedCommitment == row.CommitmentAmount &&
                fund.StatementDate == row.ValuationDate && fund.Nav == row.CurrentNav);
            return JsonSerializer.SerializeToElement(fund with { AmendedCommitment = row.CommitmentAmount, Nav = row.CurrentNav });
        });
    }
}
