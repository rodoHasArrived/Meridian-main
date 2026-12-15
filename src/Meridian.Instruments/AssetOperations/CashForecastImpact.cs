using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.Instruments.AssetOperations;

public sealed record ForecastDependency(
    string SnapshotId, string RunId, AccountCashFlowDto Expectation,
    IReadOnlyList<LedgerPeriodDto> Periods, string Reason);

public sealed record ProposedForecastReplacement(string OriginalVersionId, ForecastDependency RetainedRevision);

/// <summary>Read-only investigation over one account's replay-verified forecast history.</summary>
public sealed record CashForecastImpact(
    AccountCashForecastScopeDto Scope, string VersionId,
    IReadOnlyList<ForecastDependency> Confirmed, IReadOnlyList<ForecastDependency> Possible,
    IReadOnlyList<ProposedForecastReplacement> ProposedReplacements,
    LedgerPeriodDto? FirstAffectedPeriod, int CompleteDependencies)
{
    public bool RequiresAccountingReview => true;
    public bool CanPost => false;
    public bool CanRecalculate => false;

    public static CashForecastImpact Investigate(AccountCashForecastScopeDto scope,
        IReadOnlyList<AccountCashForecastSnapshotDto> history, IReadOnlyList<LedgerPeriodDto> periods,
        string snapshotId, string versionId)
    {
        if (history.Any(s => s.Inputs.Scope != scope))
            throw new InvalidDataException("Mixed forecast scopes.");
        var rows = history.SelectMany(s => s.Inputs.Flows
            .Where(f => f.Status == AccountCashFlowStatus.Expected && f.AccountId == scope.AccountId && f.BookId == scope.BookId)
            .Select(f => (Snapshot: s, Flow: f))).ToArray();
        var anchors = rows.Where(r => r.Snapshot.SnapshotId == snapshotId && r.Flow.VersionId == versionId).ToArray();
        if (anchors.Length == 0)
            throw new KeyNotFoundException();
        var anchor = anchors[0].Flow;
        if (anchors.Length != 1 || string.IsNullOrWhiteSpace(versionId) || anchor.EconomicDate is null or { DayNumber: 0 } ||
            anchor.SecurityId.GetValueOrDefault() == Guid.Empty ||
            (anchor.FlowType == "FactorPaydown" ? !HasFactorIdentity(anchor) : anchor.TermsVersionId.GetValueOrDefault() == Guid.Empty))
            throw new ArgumentException("Select one unambiguous instrument revision or factor observation.");

        var calendar = periods.Where(p => p.LedgerBookId.ToString("D") == scope.BookId)
            .OrderBy(p => p.StartDate).ThenBy(p => p.PeriodId).ToArray();
        var confirmed = new List<ForecastDependency>();
        var possible = new List<ForecastDependency>();
        var replacements = new List<ProposedForecastReplacement>();
        var candidates = rows.Where(r => r.Flow.SecurityId == anchor.SecurityId).ToArray();
        // Flow versions are unique only within a retained forecast window.
        var matches = candidates.Where(r => SameInput(anchor, r.Flow))
            .Select(r => (r.Snapshot.Inputs.PeriodStart, r.Snapshot.Inputs.PeriodEnd, r.Flow.FlowId, r.Flow.VersionId)).ToHashSet();
        var proposed = new HashSet<(DateOnly, DateOnly, string, string)>();
        foreach (var (snapshot, flow) in candidates)
        {
            ForecastDependency Link(string reason) => new(snapshot.SnapshotId, snapshot.Inputs.RunId, flow,
                calendar.Where(p => p.StartDate <= flow.EconomicDate && flow.EconomicDate <= p.EndDate).ToArray(), reason);

            if (SameInput(anchor, flow))
                confirmed.Add(Link(anchor.FlowType == "FactorPaydown" ? "Same factor source, date and digest" : "Same instrument revision"));
            else if (flow.SupersedesVersionId is { } prior &&
                matches.Contains((snapshot.Inputs.PeriodStart, snapshot.Inputs.PeriodEnd, flow.FlowId, prior)))
            {
                if (proposed.Add((snapshot.Inputs.PeriodStart, snapshot.Inputs.PeriodEnd, flow.FlowId, flow.VersionId)))
                    replacements.Add(new(prior, Link("Explicitly supersedes the retained expectation")));
            }
            else if (flow.EconomicDate >= anchor.EconomicDate &&
                (anchor.FlowType == "FactorPaydown"
                    ? flow.FlowType != "FactorPaydown" || flow.EconomicDate > anchor.EconomicDate || !HasFactorIdentity(flow)
                    : flow.TermsVersionId.GetValueOrDefault() == Guid.Empty || flow.TermsVersionId == anchor.TermsVersionId))
                possible.Add(Link("Same security on or after the effective date. Input linkage is unverified."));
        }

        var firstDate = confirmed.Min(d => d.Expectation.EconomicDate);
        var first = confirmed.SelectMany(d => d.Periods).FirstOrDefault(p => p.StartDate <= firstDate && firstDate <= p.EndDate);
        var complete = confirmed.Count(d => d.Periods.Count != 0 &&
            d.Expectation.ProjectionRunId.GetValueOrDefault() != Guid.Empty &&
            !string.IsNullOrWhiteSpace(d.Expectation.ProjectionEngineVersion) &&
            RetainedEvidenceIdentityValidator.IsComplete(d.Expectation.Provenance.Evidence) &&
            d.Expectation.FactorReceipt is { PositionVersion: > 0 } receipt && receipt.PositionId != Guid.Empty);
        return new(scope, versionId, confirmed, possible, replacements, first, complete);
    }

    private static bool HasFactorIdentity(AccountCashFlowDto flow) =>
        flow.Provenance.Role == AccountCashEvidenceRole.Projection &&
        flow.Provenance.Evidence.SourceSystem == flow.Provenance.SourceDomain &&
        flow.Provenance.Evidence.SourceReference == flow.Provenance.SourceEntityId &&
        !string.IsNullOrWhiteSpace(flow.Provenance.SourceDomain) &&
        !string.IsNullOrWhiteSpace(flow.Provenance.SourceEntityId) &&
        Sha256Digest.IsCanonical(flow.Provenance.SourceContentHash) &&
        flow.Provenance.SourceContentHash.Any(ch => ch != '0') &&
        Sha256Digest.FixedEquals(flow.Provenance.SourceContentHash, flow.Provenance.Evidence.ContentHashSha256) &&
        flow.Provenance.Evidence.EffectiveDate == flow.EconomicDate;

    private static bool SameInput(AccountCashFlowDto anchor, AccountCashFlowDto flow) =>
        anchor.FlowType == "FactorPaydown"
            ? flow.FlowType == anchor.FlowType && HasFactorIdentity(flow) && flow.EconomicDate == anchor.EconomicDate &&
              flow.Provenance.SourceDomain == anchor.Provenance.SourceDomain &&
              flow.Provenance.SourceEntityId == anchor.Provenance.SourceEntityId &&
              flow.Provenance.SourceContentHash == anchor.Provenance.SourceContentHash
            : flow.TermsVersionId == anchor.TermsVersionId &&
              flow.TermsHash == anchor.TermsHash;
}
