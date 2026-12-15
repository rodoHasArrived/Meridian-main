namespace Meridian.Strategies.DecisionAnalysis;

/// <summary>One single-currency, advisory study. Times describe the caller's evidence at the decision cutoff.</summary>
public sealed record StudyScope(string ScopeId, string Currency, string EvidenceVersion,
    DateTimeOffset AsOf, DateTimeOffset LatestKnowledge, DateTimeOffset ValidThrough);

public sealed record DataQuestion(string Id, decimal ProbabilityA, decimal ActNetA, decimal ActNetB,
    decimal HoldNetA, decimal HoldNetB, decimal ResolutionCost, decimal DelayCost);
public sealed record InformationValue(string Id, bool ChangesDecision, decimal PerfectInformationValue,
    decimal NetResolutionValue);

/// <summary>Incremental period P&amp;L and cash movement. Margin and exposure are closing levels.</summary>
public sealed record PortfolioStep(DateOnly End, decimal GrossPnl, decimal Financing,
    decimal TradingCost, decimal OtherCashMovement, decimal ReservedMargin, decimal NetExposure);
public sealed record WithdrawalCase(string Strategy, decimal OpeningCash,
    PortfolioStep[] Full, PortfolioStep[] Without);
public sealed record PortfolioPath(decimal NetPnl, decimal MaxDrawdownAmount, decimal MinimumFreeCash,
    decimal PeakAbsoluteNetExposure);
public sealed record WithdrawalResult(string Strategy, PortfolioPath Full, PortfolioPath Without,
    decimal PnlChange, decimal FreeCashChange);

public sealed record ShortCase(string Id, decimal Shares, decimal Mark, decimal Target, int Days,
    int Basis, decimal AnnualBorrowRate, decimal DividendPerShare, decimal IncrementalExitCost);
public sealed record ShortResult(string Id, decimal RemainingGross, decimal BorrowCost, decimal DividendCost,
    decimal RemainingNet, decimal BreakEvenAnnualRate, decimal BreakEvenCoverPrice);

/// <summary>Incremental cash versus unchanged terms. Include funding expense once in the supplied flows.</summary>
public sealed record AmendmentStep(DateOnly End, decimal ExistingCash, decimal ProposedCash,
    decimal OtherNetCash, decimal DiscountFactor);
public sealed record AmendmentCase(string Id, decimal OpeningCash, decimal CashFloor,
    decimal OfferedUpfrontFee, AmendmentStep[] Steps);
public sealed record AmendmentResult(string Id, decimal IncrementalPvBeforeFee,
    decimal FeeForValue, decimal FeeForLiquidity, decimal MinimumUpfrontFee, decimal AdditionalFeeNeeded,
    decimal ExistingLiquidityGap, decimal IncrementalLiquidityGap);

/// <summary>Mutually exclusive annual scenarios. Verified capacities must be usable by the deadline.</summary>
public sealed record Disruption(string Id, decimal Probability, decimal Due, decimal Available,
    decimal AvailableWithBackup, decimal OtherLoss, decimal OtherLossWithBackup);
public sealed record DependencyCase(decimal AnnualBackupPrice, decimal CostPerUnfundedUnit,
    Disruption[] States);
public sealed record DisruptionResult(string Id, decimal Shortfall, decimal ShortfallWithBackup,
    decimal LossAvoided);
public sealed record DependencyResult(decimal BreakEvenAnnualPrice, decimal AnnualNetBenefit,
    DisruptionResult[] States);

/// <summary>Supply at least one complete case. An omitted case produces no result.</summary>
public sealed record DecisionStudy(StudyScope Scope, DataQuestion[]? Questions = null,
    WithdrawalCase? Withdrawal = null, ShortCase? Short = null, AmendmentCase? Amendment = null,
    DependencyCase? Dependency = null);

public sealed record StudyResult(StudyScope Scope, InformationValue[]? Information,
    WithdrawalResult? Withdrawal, ShortResult? Short, AmendmentResult? Amendment, DependencyResult? Dependency)
{
    public string Model => "decision-study-v1";
    public bool AdvisoryOnly => true;
}

/// <summary>Pure calculations. No database access, order routing, booking, or approval.</summary>
public static class DecisionStudyCalculator
{
    private static void Require(bool valid, string message)
    {
        if (!valid)
            throw new ArgumentException(message);
    }

    private static void CheckId(string id) =>
        Require(!string.IsNullOrWhiteSpace(id), "A nonempty identifier is required.");

    private static void CheckRows<T>(T[] rows, string field) where T : class =>
        Require(rows is { Length: > 0 and <= 10000 } && rows.All(x => x is not null),
            $"Provide 1 to 10000 non-null rows for {field}.");

    public static StudyResult Evaluate(DecisionStudy input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var scope = input.Scope;
        ArgumentNullException.ThrowIfNull(scope);
        CheckId(scope.ScopeId);
        CheckId(scope.EvidenceVersion);
        Require(scope.Currency is { Length: 3 } && scope.Currency.All(char.IsAsciiLetterUpper),
            "Use one uppercase three-letter currency code.");
        Require(scope.LatestKnowledge != default && scope.LatestKnowledge <= scope.AsOf &&
            scope.AsOf <= scope.ValidThrough, "Missing, future or expired evidence.");
        Require(input.Questions is not null || input.Withdrawal is not null || input.Short is not null ||
            input.Amendment is not null || input.Dependency is not null, "Supply at least one study.");
        var start = DateOnly.FromDateTime(scope.AsOf.UtcDateTime);
        try
        {
            return new StudyResult(scope,
                input.Questions is null ? null : Rank(input.Questions),
                input.Withdrawal is null ? null : Remove(input.Withdrawal, start),
                input.Short is null ? null : Carry(input.Short),
                input.Amendment is null ? null : Negotiate(input.Amendment, start),
                input.Dependency is null ? null : Resilience(input.Dependency));
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Study exceeds the supported decimal range.", nameof(input), ex);
        }
    }

    private static InformationValue[] Rank(DataQuestion[] questions)
    {
        CheckRows(questions, nameof(questions));
        Require(questions.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == questions.Length,
            "Duplicate question.");
        return questions.Select(Value).OrderByDescending(x => x.NetResolutionValue)
            .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
    }

    private static InformationValue Value(DataQuestion q)
    {
        CheckId(q.Id);
        Require(q.ProbabilityA is >= 0 and <= 1 && q.ResolutionCost >= 0 && q.DelayCost >= 0,
            "Invalid probability or investigation cost.");
        decimal Mean(decimal a, decimal b) => q.ProbabilityA * a + (1m - q.ProbabilityA) * b;
        var before = Math.Max(Mean(q.ActNetA, q.ActNetB), Mean(q.HoldNetA, q.HoldNetB));
        var after = Mean(Math.Max(q.ActNetA, q.HoldNetA), Math.Max(q.ActNetB, q.HoldNetB));
        var gain = after - before;
        var changes = q.ProbabilityA is > 0 and < 1 && (q.ActNetA > q.HoldNetA) != (q.ActNetB > q.HoldNetB);
        return new(q.Id, changes, gain,
            gain - q.ResolutionCost - q.DelayCost);
    }

    private static WithdrawalResult Remove(WithdrawalCase w, DateOnly start)
    {
        ArgumentNullException.ThrowIfNull(w);
        CheckId(w.Strategy);
        CheckRows(w.Full, nameof(w.Full));
        CheckRows(w.Without, nameof(w.Without));
        Require(w.Full.Select(x => x.End).SequenceEqual(w.Without.Select(x => x.End)),
            "Replay dates differ.");
        PortfolioPath PathFor(PortfolioStep[] steps)
        {
            var last = start;
            decimal net = 0, peak = 0, drawdown = 0, cash = w.OpeningCash, exposure = 0;
            var minimum = decimal.MaxValue;
            foreach (var step in steps)
            {
                Require(step.End > last && step.ReservedMargin >= 0 && step.TradingCost >= 0,
                    "Invalid portfolio step.");
                last = step.End;
                var costs = step.Financing + step.TradingCost;
                net += step.GrossPnl - costs;
                cash += step.OtherCashMovement - costs;
                peak = Math.Max(peak, net);
                drawdown = Math.Max(drawdown, peak - net);
                minimum = Math.Min(minimum, cash - step.ReservedMargin);
                exposure = Math.Max(exposure, Math.Abs(step.NetExposure));
            }
            return new(net, drawdown, minimum, exposure);
        }
        var full = PathFor(w.Full);
        var alternative = PathFor(w.Without);
        return new(w.Strategy, full, alternative, alternative.NetPnl - full.NetPnl,
            alternative.MinimumFreeCash - full.MinimumFreeCash);
    }

    private static ShortResult Carry(ShortCase s)
    {
        ArgumentNullException.ThrowIfNull(s);
        CheckId(s.Id);
        Require(s.Shares > 0 && s.Mark > 0 && s.Target >= 0 && s.Days > 0 && s.Basis is 360 or 365 &&
            s.AnnualBorrowRate >= 0 && s.DividendPerShare >= 0 && s.IncrementalExitCost >= 0,
            "Invalid short economics.");
        var gross = s.Shares * (s.Mark - s.Target);
        var dividends = s.Shares * s.DividendPerShare;
        var notional = s.Shares * s.Mark;
        Require(notional > 0, "Short notional is below decimal precision.");
        var borrow = notional * s.AnnualBorrowRate * s.Days / s.Basis;
        var budget = gross - dividends - s.IncrementalExitCost;
        return new(s.Id, gross, borrow, dividends, budget - borrow,
            budget * s.Basis / (notional * s.Days),
            s.Mark - (borrow + dividends + s.IncrementalExitCost) / s.Shares);
    }

    private static AmendmentResult Negotiate(AmendmentCase a, DateOnly start)
    {
        ArgumentNullException.ThrowIfNull(a);
        CheckId(a.Id);
        CheckRows(a.Steps, nameof(a.Steps));
        Require(a.OfferedUpfrontFee >= 0, "Invalid offered fee.");
        decimal pv = 0, cash = a.OpeningCash, low = cash;
        decimal existing = a.OpeningCash, existingLow = existing;
        foreach (var row in a.Steps)
        {
            Require(row.End > start && row.DiscountFactor > 0, "Invalid amendment step.");
            start = row.End;
            pv += (row.ProposedCash - row.ExistingCash) * row.DiscountFactor;
            cash += row.OtherNetCash + row.ProposedCash;
            low = Math.Min(low, cash);
            existing += row.OtherNetCash + row.ExistingCash;
            existingLow = Math.Min(existingLow, existing);
        }
        var forValue = Math.Max(0m, -pv);
        var forCash = Math.Max(0m, a.CashFloor - low);
        // One upfront receipt satisfies both constraints. Separate any gap already in the existing terms.
        var fee = Math.Max(forValue, forCash);
        var existingGap = Math.Max(0m, a.CashFloor - existingLow);
        return new(a.Id, pv, forValue, forCash, fee, Math.Max(0m, fee - a.OfferedUpfrontFee),
            existingGap, forCash - existingGap);
    }

    private static DependencyResult Resilience(DependencyCase d)
    {
        ArgumentNullException.ThrowIfNull(d);
        CheckRows(d.States, nameof(d.States));
        Require(d.AnnualBackupPrice >= 0 && d.CostPerUnfundedUnit >= 0 &&
            d.States.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == d.States.Length,
            "Invalid backup costs or duplicate states.");
        decimal total = 0, benefit = 0;
        var rows = new List<DisruptionResult>();
        foreach (var s in d.States)
        {
            CheckId(s.Id);
            total += s.Probability;
            Require(s.Probability >= 0 && total <= 1 && s.Due >= 0 && s.Available >= 0 &&
                s.AvailableWithBackup >= 0 && s.OtherLoss >= 0 && s.OtherLossWithBackup >= 0,
                "Invalid disruption economics or probabilities exceed one.");
            var gap = Math.Max(0m, s.Due - s.Available);
            var backupGap = Math.Max(0m, s.Due - s.AvailableWithBackup);
            var avoided = (gap - backupGap) * d.CostPerUnfundedUnit + s.OtherLoss - s.OtherLossWithBackup;
            benefit += s.Probability * avoided;
            rows.Add(new(s.Id, gap, backupGap, avoided));
        }
        return new(benefit, benefit - d.AnnualBackupPrice, rows.ToArray());
    }
}
