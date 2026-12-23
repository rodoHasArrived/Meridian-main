using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// A share class's retained unit register folded from its events: which dealings and distributions
/// are in effect, the units they produced and what later corrections call into question.
/// </summary>
/// <remarks>
/// <para>Method: each dealing is struck by <see cref="FundDealingStrikeCalculator"/> over the units
/// the register held before its dealing date, and each distribution is allocated by
/// <see cref="FundUnitDistributionCalculator"/>; this type adds no pricing of its own. New activity
/// is recorded in date order. The past is changed only by a correction at the same date, which
/// supersedes the original without altering it.</para>
/// <para>A correction never reprices later activity, because those orders were dealt at the price
/// struck then. Each later activity whose own inputs would now give different figures carries a
/// <see cref="FundUnitActivityReview"/> until it is corrected in turn.</para>
/// </remarks>
public sealed class FundUnitRegisterState
{
    private readonly PrivateCapitalScopeDto _scope;
    private readonly List<FundUnitActivity> _activities = [];
    private readonly List<FundUnitRegisterEvent> _statements = [];
    private IReadOnlyList<FundUnitMovement>? _movements;

    private FundUnitRegisterState(FundUnitRegisterEvent opened)
    {
        _scope = opened.Scope;
        ShareClassId = opened.ShareClassId;
        Terms = opened.Terms ?? throw new InvalidDataException("A unit register's opening event has no terms.");
    }

    public string ShareClassId { get; }
    public FundUnitRegisterTerms Terms { get; }
    public int Revision { get; private set; }
    public IReadOnlyList<FundUnitRegisterEvent> StatementEvents => _statements;
    public FundUnitActivity? OpenProposal => _activities.SingleOrDefault(static item => item.Status == FundUnitActivityStatus.Proposed);

    /// <summary>Folds one register's events, in revision order.</summary>
    /// <exception cref="InvalidDataException">An event is missing, repeated or refers to nothing.</exception>
    public static FundUnitRegisterState Fold(IReadOnlyList<FundUnitRegisterEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0 || events[0].Kind != FundUnitRegisterEventKind.Opened)
            throw new InvalidDataException("A unit register's history must begin with its opening.");
        var state = new FundUnitRegisterState(events[0]);
        foreach (var item in events)
        {
            if (item.Revision != state.Revision + 1 || item.ShareClassId != state.ShareClassId)
                throw new InvalidDataException("A unit register's retained history has a gap.");
            state.Apply(item);
            state.Revision = item.Revision;
        }
        return state;
    }

    private void Apply(FundUnitRegisterEvent item)
    {
        _movements = null;
        switch (item.Kind)
        {
            case FundUnitRegisterEventKind.Opened when Revision == 0:
                return;
            case FundUnitRegisterEventKind.DealingProposed when item.Dealing is { } dealing:
                _activities.Add(Proposed(item, dealing.Input.DealingDate, dealing.Input.CorrectsActivityId) with { Dealing = dealing });
                return;
            case FundUnitRegisterEventKind.DistributionProposed when item.Distribution is { } distribution:
                _activities.Add(Proposed(item, distribution.Input.RecordDate, distribution.Input.CorrectsActivityId) with { Distribution = distribution });
                return;
            case FundUnitRegisterEventKind.WithdrawalProposed when item.ActivityId is { } target:
                var withdrawn = _activities.SingleOrDefault(activity => activity.ActivityId == target && activity.Status == FundUnitActivityStatus.Approved)
                    ?? throw new InvalidDataException("A retained withdrawal refers to no activity in effect.");
                _activities.Add(Proposed(item, withdrawn.EffectiveDate, target));
                return;
            case FundUnitRegisterEventKind.ActivityApproved or FundUnitRegisterEventKind.ActivityRejected:
                var index = _activities.FindIndex(activity => activity.ActivityId == item.ActivityId && activity.Status == FundUnitActivityStatus.Proposed);
                if (index < 0)
                    throw new InvalidDataException("A retained decision refers to no open proposal.");
                var approved = item.Kind == FundUnitRegisterEventKind.ActivityApproved;
                if (approved && _activities[index].CorrectsActivityId is { } corrected)
                {
                    var original = _activities.FindIndex(activity => activity.ActivityId == corrected && activity.Status == FundUnitActivityStatus.Approved);
                    if (original < 0)
                        throw new InvalidDataException("A retained correction refers to no activity in effect.");
                    _activities[original] = _activities[original] with
                    {
                        Status = FundUnitActivityStatus.Superseded,
                        SupersededByActivityId = _activities[index].ActivityId
                    };
                }
                _activities[index] = _activities[index] with
                {
                    Status = approved ? FundUnitActivityStatus.Approved : FundUnitActivityStatus.Rejected,
                    DecidedBy = item.Actor,
                    DecidedAt = item.RecordedAt,
                    DecisionRationale = item.Rationale
                };
                return;
            case FundUnitRegisterEventKind.StatementRetained when item.Statement is not null:
                _statements.Add(item);
                return;
            default:
                throw new InvalidDataException("A retained unit register event is incomplete.");
        }
    }

    private static FundUnitActivity Proposed(FundUnitRegisterEvent item, DateOnly date, Guid? corrects) =>
        new(item.CommandId, FundUnitActivityStatus.Proposed, date, item.Actor, item.RecordedAt, item.Rationale,
            null, null, null, corrects, null, null, null, null, null);

    private IEnumerable<FundUnitActivity> InEffect => _activities.Where(static item => item.Status == FundUnitActivityStatus.Approved);

    private IEnumerable<FundUnitActivity> Dealings(Guid? except = null) =>
        InEffect.Where(item => item.Dealing is not null && item.ActivityId != except).OrderBy(static item => item.EffectiveDate);

    private IEnumerable<FundUnitActivity> Distributions(Guid? except = null) =>
        InEffect.Where(item => item.Distribution is not null && item.ActivityId != except).OrderBy(static item => item.EffectiveDate);

    /// <summary>Units issued and cancelled by the dealings in effect, in date order.</summary>
    public IReadOnlyList<FundUnitMovement> Movements() => _movements ??=
        FundUnitMovementRegister.Normalize(Dealings().SelectMany(static item => MovementsOf(item.Dealing!)).ToArray(), _scope.Currency);

    /// <summary>What the activities in effect require the ledger to recognise, in date order.</summary>
    public IReadOnlyList<FundUnitCapitalEvent> CapitalEvents() =>
        InEffect.OrderBy(static item => item.EffectiveDate).ThenBy(static item => item.Dealing is null)
            .SelectMany(item => FundUnitCapitalJournals.EventsOf(ShareClassId, item)).ToArray();

    private static IEnumerable<FundDealingOrderResult> DealtOrders(FundUnitRegisterDealing dealing) =>
        dealing.Strike.Orders.Where(static order => order.Outcome == FundDealingOrderOutcome.Dealt);

    private static IEnumerable<FundUnitMovement> MovementsOf(FundUnitRegisterDealing dealing) =>
        DealtOrders(dealing)
            .Select(order => new FundUnitMovement(order.OrderId, order.InvestorId, dealing.Strike.DealingDate, order.Kind,
                dealing.Strike.NavPerUnit!.Value, order.CashAmount,
                order.Kind == FundDealingOrderKind.Subscription ? order.UnitsIssued : order.UnitsCancelled));

    /// <summary>
    /// Prices a dealing over the units held before its date and the orders already dealt. The result
    /// may be blocked or hold rejected orders; <see cref="RequireRetainable"/> decides whether it can be kept.
    /// </summary>
    public FundDealingStrikeResult Strike(FundUnitRegisterDealingInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        // Only the units before this date price it. Checking the whole register here would refuse the
        // correction of a subscription whose units were redeemed later, before its replacement is known.
        var others = Dealings(input.CorrectsActivityId).ToArray();
        var before = MovementsBefore(input.DealingDate, input.CorrectsActivityId, others);
        var unconfirmed = input.Orders.Where(static order => order.Kind == FundDealingOrderKind.Subscription
            && order.CashStatus != FundSubscriptionCashStatus.Confirmed).Select(static order => order.OrderId).ToHashSet(StringComparer.Ordinal);
        var holdings = FundUnitMovementRegister.HoldingsBefore(before, input.DealingDate)
            .Where(static pair => pair.Value > 0m).Select(static pair => new FundUnitHolding(pair.Key, pair.Value)).ToArray();
        return FundDealingStrikeCalculator.Strike(new FundDealingStrikeRequest(_scope.FundProfileId, ShareClassId, _scope.Currency,
            input.DealingDate, input.ValuationDate, Terms.InceptionNavPerUnit, input.Valuation, holdings,
            input.Orders.Select(static order => new FundDealingOrder(order.OrderId, order.InvestorId, order.Kind,
                order.CashAmount, order.Units, order.CashStatus)).ToArray(),
            others.SelectMany(item => DealtOrders(item.Dealing!).Select(static order => order.OrderId)
                // An order still waiting for cash here may have dealt later; that does not make it a duplicate.
                .Where(id => item.EffectiveDate < input.DealingDate || !unconfirmed.Contains(id))).ToArray()));
    }

    private IReadOnlyList<FundUnitMovement> MovementsBefore(DateOnly date, Guid? except, IReadOnlyList<FundUnitActivity> others)
    {
        // A correction replaces a dealing on its own date, so the units before it are those of the
        // register in effect. Only an earlier exclusion, or a register whose later history does not
        // hold together, needs the movements before the date normalized on their own.
        if (_movements is { } movements && !Dealings().Any(item => item.ActivityId == except && item.EffectiveDate < date))
            return movements;
        return FundUnitMovementRegister.Normalize(others.Where(item => item.EffectiveDate < date)
            .SelectMany(static item => MovementsOf(item.Dealing!)).ToArray(), _scope.Currency);
    }

    public FundUnitDistributionResult Allocate(FundUnitRegisterDistributionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return FundUnitDistributionCalculator.Allocate(new FundUnitDistributionRequest(_scope.FundProfileId, ShareClassId,
            input.DistributionId, _scope.Currency, input.RecordDate, input.PaymentDate, input.DeclaredAmount, Movements(),
            input.NetAssetsAtRecordDate, Distributions(input.CorrectsActivityId).Select(static item => item.Distribution!.Input.DistributionId).ToArray()));
    }

    /// <summary>Refuses a dealing the register cannot keep, before or at approval.</summary>
    /// <exception cref="InvalidOperationException">The dealing is out of order, unpriced or inconsistent with later activity.</exception>
    public void RequireRetainable(FundUnitRegisterDealingInput input, FundDealingStrikeResult strike)
    {
        RequireDateOrder(input.DealingDate, input.CorrectsActivityId, isDealing: true);
        if (strike.Status != FundDealingStrikeStatus.Struck)
            throw new InvalidOperationException(string.Join(" ", strike.Diagnostics.Select(static item => item.Message)));
        if (strike.Orders.FirstOrDefault(static order => order.Outcome == FundDealingOrderOutcome.Rejected) is { } rejected)
            throw new InvalidOperationException($"Order '{rejected.OrderId}' cannot be dealt. {rejected.Reason}");

        var receipts = Dealings(input.CorrectsActivityId).SelectMany(static item => item.Dealing!.Input.Orders)
            .Where(static order => order.CashStatus == FundSubscriptionCashStatus.Confirmed)
            .Select(static order => order.CashReceiptReference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var order in input.Orders.Where(static order => order.CashStatus == FundSubscriptionCashStatus.Confirmed))
            if (!receipts.Add(order.CashReceiptReference))
                throw new InvalidOperationException($"Cash receipt '{order.CashReceiptReference}' already paid for another order; one receipt cannot issue units twice.");

        RequireConsistent(Dealings(input.CorrectsActivityId).SelectMany(static item => MovementsOf(item.Dealing!))
            .Concat(MovementsOf(new FundUnitRegisterDealing(input, strike))));
    }

    // Changing the past can take units away from an investor who redeemed them later.
    private void RequireConsistent(IEnumerable<FundUnitMovement> movements)
    {
        try
        {
            FundUnitMovementRegister.Normalize(movements.ToArray(), _scope.Currency);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException($"This change contradicts later activity. {exception.Message}", exception);
        }
    }

    /// <summary>Refuses to withdraw activity that is not in effect or whose units were redeemed later.</summary>
    public void RequireWithdrawable(Guid activityId)
    {
        var target = InEffect.SingleOrDefault(item => item.ActivityId == activityId && (item.Dealing ?? (object?)item.Distribution) is not null)
            ?? throw new InvalidOperationException("Only an approved dealing or distribution that is still in effect can be withdrawn.");
        if (target.Dealing is not null)
            RequireConsistent(Dealings(activityId).SelectMany(static item => MovementsOf(item.Dealing!)));
    }

    /// <summary>Orders dealt and cash receipts used by the dealings in effect.</summary>
    public (IReadOnlySet<string> OrderIds, IReadOnlySet<string> Receipts) Used() => (
        Movements().Select(static movement => movement.MovementId).ToHashSet(StringComparer.Ordinal),
        Dealings().SelectMany(static item => item.Dealing!.Input.Orders).Select(static order => order.CashReceiptReference)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase));

    public void RequireRetainable(FundUnitRegisterDistributionInput input, FundUnitDistributionResult allocation)
    {
        RequireDateOrder(input.RecordDate, input.CorrectsActivityId, isDealing: false);
        if (input.CorrectsActivityId is { } corrected
            && Distributions().Single(item => item.ActivityId == corrected).Distribution!.Input.DistributionId != input.DistributionId)
            throw new InvalidOperationException("A corrected distribution keeps the identifier it was declared under.");
        if (allocation.Status != FundUnitDistributionStatus.Allocated)
            throw new InvalidOperationException(string.Join(" ", allocation.Diagnostics.Select(static item => item.Message)));
    }

    private void RequireDateOrder(DateOnly date, Guid? corrects, bool isDealing)
    {
        if (corrects is { } id)
        {
            var original = (isDealing ? Dealings() : Distributions()).SingleOrDefault(item => item.ActivityId == id)
                ?? throw new InvalidOperationException("A correction must name an approved activity of the same kind that is still in effect.");
            if (original.EffectiveDate != date)
                throw new InvalidOperationException($"A correction keeps the original date, {original.EffectiveDate:yyyy-MM-dd}.");
            return;
        }
        if (date < Terms.InceptionDate)
            throw new InvalidOperationException($"The class opened on {Terms.InceptionDate:yyyy-MM-dd}; earlier activity cannot be recorded.");
        var lastDealing = Dealings().Select(static item => (DateOnly?)item.EffectiveDate).LastOrDefault();
        // Holders of record include dealings on the record date, so a dealing must come after it.
        var lastDistribution = Distributions().Select(static item => (DateOnly?)item.EffectiveDate).LastOrDefault();
        if (isDealing && (date <= lastDealing || date <= lastDistribution))
            throw new InvalidOperationException($"Activity is already in effect on or after {date:yyyy-MM-dd}. Correct that activity instead of dealing before it.");
        if (!isDealing && date < lastDealing)
            throw new InvalidOperationException($"A dealing on {lastDealing:yyyy-MM-dd} was already priced without this distribution. Set the record date on or after it.");
    }

    /// <summary>Builds a statement for a period from the activity in effect.</summary>
    /// <exception cref="InvalidOperationException">A supplied price contradicts a retained one.</exception>
    public (FundInvestorUnitStatement Statement, FundUnitRegisterNavSource Opening, FundUnitRegisterNavSource Closing) BuildStatement(FundUnitRegisterStatementInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (openingNav, opening) = NavAt(input.PeriodStart, input.OpeningNavPerUnit);
        var (closingNav, closing) = NavAt(input.PeriodEnd, input.ClosingNavPerUnit);
        var entitlements = Distributions().Where(item => item.EffectiveDate > input.PeriodStart && item.EffectiveDate <= input.PeriodEnd).SelectMany(static item => item.Distribution!.Allocation.Lines
            .Where(static line => line.Amount > 0m)
            .Select(line => new FundInvestorDistributionEntitlement(item.Distribution.Input.DistributionId, line.InvestorId,
                item.Distribution.Input.RecordDate, line.Amount))).ToArray();
        var statement = FundInvestorUnitStatementBuilder.Build(new FundInvestorUnitStatementRequest(_scope.FundProfileId, ShareClassId,
            _scope.Currency, input.PeriodStart, input.PeriodEnd, openingNav, closingNav, Movements(), entitlements));
        return (statement, opening, closing);
    }

    private (decimal? Nav, FundUnitRegisterNavSource Source) NavAt(DateOnly date, decimal? supplied)
    {
        // A distribution at the record-date close is after that day's dealing, so its price is the closing one.
        var distributions = Distributions().Where(item => item.EffectiveDate == date).ToArray();
        decimal? retained = null;
        var source = FundUnitRegisterNavSource.Unavailable;
        if (distributions.Length == 1 && distributions[0].Distribution!.Allocation.NavPerUnitAfter is { } after)
            (retained, source) = (after, FundUnitRegisterNavSource.RetainedDistribution);
        else if (distributions.Length == 0 && Dealings().SingleOrDefault(item => item.EffectiveDate == date)?.Dealing!.Strike.NavPerUnit is { } struck)
            (retained, source) = (struck, FundUnitRegisterNavSource.RetainedDealing);

        if (supplied is null)
            return (retained, source);
        if (retained is { } known && known != supplied)
            throw new InvalidOperationException($"The supplied NAV per unit {supplied} for {date:yyyy-MM-dd} contradicts the retained {known}. Correct the retained activity or leave the price empty.");
        return (supplied, FundUnitRegisterNavSource.Supplied);
    }

    /// <summary>What must be settled before a statement for the period can be retained as evidence.</summary>
    public IReadOnlyList<string> StatementBlockers(FundUnitRegisterStatementInput input, FundInvestorUnitStatement statement)
    {
        var blockers = new List<string>(statement.Diagnostics.Where(_ => statement.Status == FundInvestorUnitStatementStatus.Blocked)
            .Select(static item => item.Message));
        if (OpenProposal is { } open && open.EffectiveDate <= input.PeriodEnd)
            blockers.Add($"A proposal dated {open.EffectiveDate:yyyy-MM-dd} is still undecided.");
        blockers.AddRange(Reviewed().Where(item => item.Review is not null && item.EffectiveDate <= input.PeriodEnd)
            .Select(static item => $"Activity on {item.EffectiveDate:yyyy-MM-dd} needs review after a correction. {item.Review!.Reason}"));
        return blockers;
    }

    /// <summary>Every activity with its standing against the register as it is now.</summary>
    public IReadOnlyList<FundUnitActivity> Reviewed()
    {
        var movementsSincePrior = InvestmentMovements();
        return _activities.Select(item => item.Status != FundUnitActivityStatus.Approved || item is { Dealing: null, Distribution: null } ? item : item with
        {
            InvestmentMovementSincePrior = movementsSincePrior.TryGetValue(item.ActivityId, out var movement) ? movement : null,
            Review = item.Dealing is not null ? ReviewDealing(item) : ReviewDistribution(item)
        }).ToArray();
    }

    private Dictionary<Guid, decimal> InvestmentMovements()
    {
        var result = new Dictionary<Guid, decimal>();
        FundUnitActivity? prior = null;
        foreach (var item in Dealings())
        {
            if (prior is not null)
            {
                var distributed = Distributions().Where(distribution => distribution.EffectiveDate >= prior.EffectiveDate
                    && distribution.EffectiveDate < item.EffectiveDate).Sum(static distribution => distribution.Distribution!.Allocation.AllocatedTotal!.Value);
                result[item.ActivityId] = item.Dealing!.Strike.NetAssetsBefore!.Value - prior.Dealing!.Strike.NetAssetsAfter!.Value + distributed;
            }
            prior = item;
        }
        return result;
    }

    private FundUnitActivityReview? ReviewDealing(FundUnitActivity item)
    {
        var retained = item.Dealing!.Strike;
        var now = Strike(item.Dealing.Input with { CorrectsActivityId = item.ActivityId });
        if (now.Status != FundDealingStrikeStatus.Struck)
            return new(retained.NavPerUnit, null, "Its valuation no longer prices the units now held before it.");
        if (now.NavPerUnit != retained.NavPerUnit)
            return new(retained.NavPerUnit, now.NavPerUnit,
                FormattableString.Invariant($"It dealt at {retained.NavPerUnit}; its valuation over the units now held before it gives {now.NavPerUnit}."));
        return now.Orders.SequenceEqual(retained.Orders) ? null
            : new(retained.NavPerUnit, now.NavPerUnit, "Its orders would now deal differently.");
    }

    private FundUnitActivityReview? ReviewDistribution(FundUnitActivity item)
    {
        var retained = item.Distribution!.Allocation;
        var now = Allocate(item.Distribution.Input with { CorrectsActivityId = item.ActivityId });
        if (now.Status != FundUnitDistributionStatus.Allocated)
            return new(retained.NavPerUnitAfter, null, "No holder of record remains for it.");
        var before = retained.Lines.ToDictionary(static line => line.InvestorId, static line => line.Amount, StringComparer.Ordinal);
        var after = now.Lines.ToDictionary(static line => line.InvestorId, static line => line.Amount, StringComparer.Ordinal);
        var changed = before.Keys.Union(after.Keys).Count(id => before.GetValueOrDefault(id) != after.GetValueOrDefault(id));
        return changed == 0 ? null : new(retained.NavPerUnitAfter, now.NavPerUnitAfter,
            FormattableString.Invariant($"The holders of record changed; {changed} entitlement(s) would now differ."));
    }

    public FundUnitRegisterView View(DateOnly asOf, DateTimeOffset? knownAt = null)
    {
        var movements = Movements().Where(movement => movement.DealingDate <= asOf).ToArray();
        var holdings = FundUnitMovementRegister.HoldingsAt(movements, asOf);
        var units = holdings.Values.Sum();
        var last = Dealings().LastOrDefault(item => item.EffectiveDate <= asOf)?.Dealing!.Strike;
        return new FundUnitRegisterView(_scope, ShareClassId, Revision, Terms, asOf, knownAt, units, last?.DealingDate, last?.NavPerUnit,
            holdings.Where(static pair => pair.Value > 0m).Select(pair => new FundUnitRegisterHolding(pair.Key, pair.Value,
                Math.Round(pair.Value / units, 10, MidpointRounding.ToEven),
                last?.NavPerUnit is { } price ? LedgerCurrencyRounding.RoundCurrency(pair.Value * price, _scope.Currency) : null)).ToArray(),
            movements, Pending(asOf), Reviewed(), _statements.Select(Summarize).ToArray());
    }

    private IReadOnlyList<FundUnitPendingSubscription> Pending(DateOnly asOf)
    {
        // The latest dealing that saw an order decides it: leaving it unconfirmed keeps it pending.
        var pending = new SortedDictionary<string, FundUnitPendingSubscription>(StringComparer.Ordinal);
        foreach (var dealing in Dealings().Where(item => item.EffectiveDate <= asOf).Select(static item => item.Dealing!))
            foreach (var order in dealing.Strike.Orders)
                if (order.Outcome == FundDealingOrderOutcome.PendingCash)
                    pending[order.OrderId] = new(order.OrderId, order.InvestorId,
                        dealing.Input.Orders.Single(input => input.OrderId == order.OrderId).CashAmount!.Value, dealing.Strike.DealingDate);
                else
                    pending.Remove(order.OrderId);
        return pending.Values.ToArray();
    }

    private FundUnitRegisterStatementSummary Summarize(FundUnitRegisterEvent item)
    {
        var retained = item.Statement!;
        var (current, _) = Rebuild(retained);
        return new(retained.StatementId, retained.Statement.PeriodStart, retained.Statement.PeriodEnd, item.Actor, item.RecordedAt,
            item.Revision, retained.Statement.InputDigest, current is null ? null : !Differs(retained.Statement, current));
    }

    /// <summary>Sets a retained statement beside the same period rebuilt from the register as it is now.</summary>
    public FundUnitRegisterStatementComparison? Compare(Guid statementId)
    {
        var item = _statements.SingleOrDefault(candidate => candidate.Statement!.StatementId == statementId);
        if (item is null)
            return null;
        var (current, reason) = Rebuild(item.Statement!);
        return new(item.Statement!, item.Actor, item.RecordedAt, item.Revision, current,
            current is null ? null : FundInvestorUnitStatementRestatementComparer.Compare(item.Statement!.Statement, current), reason);
    }

    private (FundInvestorUnitStatement? Statement, string? Reason) Rebuild(FundUnitRegisterStatement retained)
    {
        // Prices taken from the register are looked up again; supplied prices are what they were.
        try
        {
            return (BuildStatement(retained.Input).Statement, null);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return (null, exception.Message);
        }
    }

    private static bool Differs(FundInvestorUnitStatement retained, FundInvestorUnitStatement current) =>
        retained.Status != current.Status || FundInvestorUnitStatementRestatementComparer.Compare(retained, current).Changes.Count > 0;
}
