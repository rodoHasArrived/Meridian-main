using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Storage.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed partial class MeridianReviewSource
{
    private async Task<OwnerRead> HoldingAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        var scope = grant.Scope;
        var accountId = Guid.Parse(scope.Account);
        var securityId = Guid.Parse(grant.OwnerId);
        var entityId = Guid.Parse(scope.Entity);
        Require(accountId != Guid.Empty && entityId != Guid.Empty && securityId != Guid.Empty);
        var access = await services.GetRequiredService<IReconciliationApiService>()
            .GetAuthorizedFundAccountAsync(accountId, new(scope.Tenant, scope.Company), ct).ConfigureAwait(false);
        if (access?.FundAccountId != accountId || !Guid.TryParse(access.FundProfileId, out var fundId) || fundId == Guid.Empty)
            throw new UnauthorizedAccessException();
        var store = services.GetRequiredService<IFundAccountStore>();
        var account = await store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account?.EntityId != entityId || account.AccountId != accountId || !account.IsActive || account.FundId != fundId)
            throw new UnauthorizedAccessException();
        Require(DateOnly.FromDateTime(account.EffectiveFrom.UtcDateTime) <= date &&
            !(account.EffectiveTo is { } end && DateOnly.FromDateTime(end.UtcDateTime) < date));
        var statement = await store.GetCustodianSnapshotAsync(accountId, date, cutoff.ToUniversalTime(), ct)
            .ConfigureAwait(false) ?? throw new InvalidDataException();
        var batch = statement.Batch;
        var authority = batch.Authority ?? throw new InvalidDataException();
        Require(authority.IsAccepted && authority.IsFullSnapshot && batch.AccountId == accountId &&
            batch.AsOfDate == date && batch.IngestedAt <= cutoff && batch.LineCount == statement.Lines.Count &&
            !string.IsNullOrWhiteSpace(batch.ContentSha256) && !string.IsNullOrWhiteSpace(authority.SourceEvidenceId));
        // Only a single homogeneous line can be bound to this population. Never add fungible-looking rows.
        var line = statement.Lines.Single(x => x.SecurityId == securityId);
        Require(line.BatchId == batch.BatchId && line.AccountId == accountId && line.AsOfDate == date &&
            line.Currency == scope.Currency && !line.IsShort && line.Quantity >= 0 && line.LineId != Guid.Empty);
        var id = batch.BatchId.ToString("D");
        var report = new Review();
        report.Add("Custodian quantity", line.Quantity, "units", id);
        report.Add("Statement market value", line.MarketValue, source: id);
        decimal? mark = null;
        if (scope.Family == "F" && line.Bond is { } bond)
        {
            mark = BondHoldingNormalization.Calculate(bond, line.Currency).Clean;
            report.Add("Statement clean value", mark, source: id);
            report.Add("Statement accrued", bond.AccruedInterest, source: id);
        }
        var evidence = JsonSerializer.SerializeToElement(new
        {
            fundId,
            batch.BatchId,
            batch.ContentSha256,
            authority.Revision,
            authority.SourceEvidenceId,
            authority.SupersedesBatchId,
            line.LineId,
            line.SecurityId,
            line.Quantity,
            line.MarketValue,
            Clean = mark,
            Accrued = line.Bond?.AccruedInterest
        });
        return new(id, authority.Revision, batch.IngestedAt, evidence, report, facts =>
        {
            switch (scope.Family)
            {
                case "F":
                    var lot = facts.Deserialize<Bullet>(Json)!;
                    Require(!lot.Redeemed && lot.Units - lot.Sold == line.Quantity &&
                        (lot.RemainingCleanMark == null || lot.RemainingCleanMark == mark));
                    return JsonSerializer.SerializeToElement(lot with { RemainingCleanMark = mark });
                case "E":
                    var series = facts.Deserialize<Preferred>(Json)!;
                    Require(series.Units == line.Quantity && line.Bond == null);
                    return JsonSerializer.SerializeToElement(series with { Units = line.Quantity });
                case "K":
                    // An accepted quantity is not proof of settlement. The separately reviewed
                    // gross pool assertion must name the owner, account and exact settled amount.
                    var pool = facts.Deserialize<Inventory>(Json)!;
                    Require(pool.Custody == scope.Account && pool.Owner == scope.Entity &&
                        pool.Pool == scope.Population && !string.IsNullOrWhiteSpace(pool.Location) &&
                        pool.Settled == line.Quantity && line.Bond == null);
                    return JsonSerializer.SerializeToElement(pool with { Settled = checked((long)line.Quantity) });
                default:
                    throw new InvalidDataException();
            }
        });
    }
}
