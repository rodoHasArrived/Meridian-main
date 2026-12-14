using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

internal sealed record ReviewOwner(Guid Account, StrategyRunReadScope Scope, string Actor);
internal sealed record CoverReview(Guid Id, ReviewOwner Owner, BrokeragePortfolioSnapshotDto Snapshot,
    BrokeragePositionSnapshotDto Position, string Environment, string EvidenceVersion,
    DateTimeOffset Expires, string ClientOrderId);

// A new preview replaces the previous review for that account. Nothing is restored after restart.
// Consuming a review and invalidating sibling previews for the observation is one operation.
internal sealed class StudyReviews
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _inFlight = [];
    private readonly Dictionary<Guid, CoverReview> _pending = [];
    private readonly Dictionary<Guid, CoverReview> _consumed = [];

    public CoverReview? Issue(ReviewOwner owner, BrokeragePortfolioSnapshotDto snapshot,
        StudyPortfolio report, string? environment)
    {
        lock (_gate)
        {
            if (_pending.GetValueOrDefault(owner.Account)?.Owner == owner)
                _pending.Remove(owner.Account);
            if (environment is null || !report.Reconciled || report.Result?.Short is not { RemainingNet: <= 0 } carry
                || _inFlight.Contains(owner.Account) || ReferenceEquals(_consumed.GetValueOrDefault(owner.Account)?.Snapshot, snapshot))
                return null;
            var p = snapshot.Positions.Single(x => x.Symbol == carry.Id);
            if (p.AssetClass != AlpacaAssetClassCodes.UsEquity || p.Quantity >= 0 || p.Quantity != decimal.Truncate(p.Quantity))
                return null;

            // Approval retries keep this ID. A later review of an identical position must
            // never reuse a terminal client ID from the brokerage recovery journal.
            var id = Guid.NewGuid();
            var review = new CoverReview(id, owner, snapshot, p, environment,
                report.Scope.EvidenceVersion, report.Scope.ValidThrough, $"ds-{id:N}");
            _pending[owner.Account] = review;
            return review;
        }
    }

    public CoverReview? ReleasedReview(OrderRequest order)
    {
        lock (_gate)
        {
            if (order.FundAccountId is not { } id || !_consumed.TryGetValue(id, out var review)
                || review.ClientOrderId != order.ClientOrderId || review.Position.Symbol != order.Symbol
                || order.Side != OrderSide.Buy || order.Type != OrderType.Market
                || order.PositionIntent is not null || order.OptionContract is not null || order.Legs is { Count: > 0 }
                || order.Metadata?.GetValueOrDefault("position_intent") != "buy_to_close"
                || -review.Position.Quantity != order.Quantity
                || order.Metadata?.GetValueOrDefault("studyReview") != review.Id.ToString("N")
                || order.Metadata.GetValueOrDefault("decisionStudy") != review.EvidenceVersion)
                return null;
            return review;
        }
    }

    public void CompleteSubmission(Guid account)
    {
        lock (_gate)
            _inFlight.Remove(account);
    }

    public CoverReview? Consume(ReviewOwner owner, Guid id, string evidenceVersion, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(owner.Account, out var review) || review.Id != id ||
                review.Owner != owner || review.EvidenceVersion != evidenceVersion || now >= review.Expires)
                return null;
            _inFlight.Add(owner.Account);
            _pending.Remove(owner.Account);
            _consumed[owner.Account] = review;
            return review;
        }
    }
}
