using System.Globalization;
using System.Text;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Closed-form ALM measures kept separate so they can be checked against independent arithmetic.
/// Every measure is economic and modeled; none is accounting equity, statutory surplus or capital.
/// </summary>
public static class AlmEconomics
{
    /// <summary>
    /// First-order (DV01) approximation of the economic surplus change for a parallel shift of
    /// <paramref name="shiftBps"/>. DV01 is the value lost per +1bp, so a liability DV01 larger than
    /// the asset DV01 makes surplus rise when rates rise. Not a full revaluation.
    /// </summary>
    public static decimal FirstOrderSurplusChange(decimal assetDv01, decimal liabilityDv01, decimal shiftBps)
        => -(assetDv01 - liabilityDv01) * shiftBps;

    /// <summary>Assets over liabilities; null when the liability value is not positive.</summary>
    public static decimal? FundingRatio(decimal assetValue, decimal liabilityValue)
        => liabilityValue > 0m ? assetValue / liabilityValue : null;

    /// <summary>Effective duration implied by a DV01 and a value; null for a zero value.</summary>
    public static decimal? Duration(decimal dv01, decimal value)
        => value == 0m ? null : dv01 / (0.0001m * value);

    /// <summary>Leverage-adjusted duration gap D_A − (L/A)·D_L; null when assets are zero.</summary>
    public static decimal? DurationGap(decimal assetDuration, decimal liabilityDuration, decimal assetValue, decimal liabilityValue)
        => assetValue == 0m ? null : assetDuration - liabilityValue / assetValue * liabilityDuration;

    /// <summary>
    /// Effective convexity from equal up and down revaluations by <paramref name="shiftBps"/>;
    /// null for a zero value or shift.
    /// </summary>
    public static decimal? Convexity(decimal value, decimal up, decimal down, decimal shiftBps)
        => value == 0m || shiftBps == 0m ? null : (up + down - 2m * value) / value / (shiftBps / 10_000m) / (shiftBps / 10_000m);

    /// <summary>The factor of a flat annual-effective rate over ACT/365 days; 1 on or before the valuation date.</summary>
    public static decimal FlatDiscountFactor(decimal annualEffectiveRate, DateOnly valuationDate, DateOnly paymentDate)
        => paymentDate <= valuationDate ? 1m
            : (decimal)Math.Pow((double)(1m + annualEffectiveRate), -(paymentDate.DayNumber - valuationDate.DayNumber) / 365d);

    /// <summary>
    /// The scenario discount multiplier shared with the bond model: a continuously compounded
    /// zero-rate shift over ACT/365 years from the valuation date.
    /// </summary>
    public static decimal ShiftMultiplier(decimal shift, DateOnly valuationDate, DateOnly paymentDate)
    {
        var years = Math.Max(0, paymentDate.DayNumber - valuationDate.DayNumber) / 365m;
        var value = Math.Exp(-(double)(shift * years));
        if (!double.IsFinite(value) || value <= 0d || value > (double)decimal.MaxValue)
            throw new ArgumentException("Scenario discount factor exceeds supported bounds.");
        return (decimal)value;
    }

    /// <summary>Pillar-interpolated shift in basis points; flat before the first and after the last pillar.</summary>
    public static decimal PillarShiftBps(IReadOnlyList<BondWorkflowRatePillar> pillars, DateOnly date)
    {
        if (pillars.Count == 0)
            return 0m;
        var ordered = pillars.OrderBy(p => p.Date).ToArray();
        if (date <= ordered[0].Date)
            return ordered[0].ShiftBps;
        for (var i = 1; i < ordered.Length; i++)
            if (date <= ordered[i].Date)
            {
                var span = ordered[i].Date.DayNumber - ordered[i - 1].Date.DayNumber;
                if (span == 0)
                    return ordered[i].ShiftBps;
                var weight = (decimal)(date.DayNumber - ordered[i - 1].Date.DayNumber) / span;
                return ordered[i - 1].ShiftBps + (ordered[i].ShiftBps - ordered[i - 1].ShiftBps) * weight;
            }
        return ordered[^1].ShiftBps;
    }

    /// <summary>
    /// Key-rate vertices at whole-year tenors from <paramref name="start"/>. Tenors must be distinct and positive.
    /// </summary>
    public static IReadOnlyList<AlmKeyRateDto> KeyRates(DateOnly start, IReadOnlyList<int> tenorsYears)
        => tenorsYears.Order().Select(years => new AlmKeyRateDto(
            years.ToString(CultureInfo.InvariantCulture) + "Y",
            // One anchored step of the shared schedule kernel: the same month-end clamping as every schedule.
            ScheduleGenerator.RollDates(start, ScheduleTenor.Months(12 * years), ScheduleAnchorMode.Anchored).Skip(1).First())).ToArray();

    /// <summary>
    /// Triangular pillars that bump key rate <paramref name="index"/> by <paramref name="bumpBps"/>, falling
    /// linearly to zero at the neighbouring vertices. The first and last bumps stay flat beyond the outer
    /// vertices, so the bumps of all vertices sum to a parallel shift at every date.
    /// </summary>
    public static IReadOnlyList<BondWorkflowRatePillar> KeyRatePillars(IReadOnlyList<AlmKeyRateDto> keyRates, int index, decimal bumpBps)
    {
        ArgumentNullException.ThrowIfNull(keyRates);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, keyRates.Count);
        var pillars = new List<BondWorkflowRatePillar>(3);
        if (index > 0)
            pillars.Add(new(keyRates[index - 1].Date, 0m));
        pillars.Add(new(keyRates[index].Date, bumpBps));
        if (index < keyRates.Count - 1)
            pillars.Add(new(keyRates[index + 1].Date, 0m));
        return pillars;
    }

    /// <summary>
    /// Growth of a positive balance at an annual-effective rate over ACT/365 days. Non-positive
    /// balances earn and pay nothing: a deficit is neither funded nor charged by the assumption.
    /// </summary>
    public static decimal ReinvestmentIncome(decimal balance, decimal annualEffectiveRate, int days)
    {
        if (balance <= 0m || days <= 0 || annualEffectiveRate == 0m)
            return 0m;
        if (days == 365)
            return balance * annualEffectiveRate;
        var growth = Math.Pow((double)(1m + annualEffectiveRate), days / 365d) - 1d;
        if (!double.IsFinite(growth))
            throw new ArgumentException("Reinvestment growth exceeds supported bounds.");
        return balance * (decimal)growth;
    }
}

/// <summary>The resolved liability discount basis: identity plus the base discount factor to the valuation date.</summary>
public sealed record AlmResolvedDiscount(AlmDiscountBasisDto Basis, Func<DateOnly, decimal?> Factor);

public sealed record AlmEngineInputs(string RunId, AccountCashForecastScopeDto Scope, BondCalculationContext Context,
    DateOnly AnalysisStart, DateOnly HorizonEnd, Guid? HoldingsBatchId, string? HoldingsContentHash,
    AlmLiabilityProfileDto Profile, AlmResolvedDiscount? Discount, IReadOnlyList<AlmAssetPositionDto> Assets,
    IReadOnlyList<AlmOpeningLiquidityDto> OpeningLiquidity, AlmBucketFrequency Frequency, decimal ParallelShiftBps,
    IReadOnlyList<BondWorkflowRatePillar> SteepeningPillars, decimal Dv01MatchTolerancePercent,
    IReadOnlyList<string> Issues, DateTimeOffset GeneratedAt)
{
    public bool HoldingsPopulationIncomplete { get; init; }

    /// <summary>Key-rate vertices; empty skips the key-rate profile.</summary>
    public IReadOnlyList<AlmKeyRateDto> KeyRates { get; init; } = [];

    /// <summary>Declared reinvestment rates, at most one per currency.</summary>
    public IReadOnlyList<AlmReinvestmentAssumptionDto> Reinvestment { get; init; } = [];

    /// <summary>Named funding stresses re-run on the contractual ladder; empty skips them.</summary>
    public IReadOnlyList<AlmFundingStressDto> FundingStresses { get; init; } = [];

    /// <summary>Asset spread widening carried by the assets' spread scenario; null skips it.</summary>
    public decimal? AssetSpreadWideningBps { get; init; }

    /// <summary>Resolved bases for further liability currencies; no currency appears twice.</summary>
    public IReadOnlyList<AlmResolvedDiscount> AdditionalDiscounts { get; init; } = [];

    /// <summary>The basis for one liability currency; null when none was resolved.</summary>
    public AlmResolvedDiscount? DiscountFor(string currency)
        => (Discount is { } primary ? [primary, .. AdditionalDiscounts] : AdditionalDiscounts)
            .FirstOrDefault(d => string.Equals(d.Basis.Currency, currency, StringComparison.Ordinal));
}

/// <summary>
/// Pure asset-liability analysis: a native-currency funding ladder, economic liability valuation on
/// an explicit discount basis, surplus and DV01 comparison, full-revaluation rate scenarios and an
/// immunization checklist. Currencies are never netted; unavailable inputs stay unavailable.
/// </summary>
public static class AssetLiabilityEngine
{
    public const string MethodologyVersion = "alm-analysis-v5";

    /// <summary>The key-rate bump in basis points; DV01s are central differences of ±1bp.</summary>
    public const decimal KeyRateBumpBps = 1m;
    public const int MaxLiabilityFlows = 5000;

    /// <summary>The bond risk model's scenario that widens calibrated credit spreads and holds rates.</summary>
    public const string SpreadScenario = "spread-widening";

    private static readonly string[] ParallelScenarios = ["parallel-up", "parallel-down"];

    public static string ProfileContentSha256(AlmLiabilityProfileDto profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var text = new StringBuilder();
        text.Append(profile.ProfileId).Append('\n').Append(profile.Name).Append('\n').Append(profile.Version).Append('\n')
            .Append(profile.Source).Append('\n');
        foreach (var assumption in profile.Assumptions)
            text.Append("A:").Append(assumption).Append('\n');
        foreach (var flow in profile.Flows.OrderBy(f => f.FlowId, StringComparer.Ordinal))
            text.Append("F:").Append(flow.FlowId).Append('|').Append(flow.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Append('|').Append(flow.Currency).Append('|')
                .Append(flow.Amount?.ToString(CultureInfo.InvariantCulture) ?? "unavailable").Append('|').Append(flow.Basis)
                .Append('|').Append(flow.Category).Append('|').Append(flow.Note).Append('\n');
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <summary>Validates the liability profile and returns refusals; an empty list means it is usable.</summary>
    public static IReadOnlyList<string> ValidateProfile(AlmLiabilityProfileDto? profile)
    {
        var errors = new List<string>();
        if (profile is null)
            return ["A liability profile is required."];
        if (string.IsNullOrWhiteSpace(profile.ProfileId) || string.IsNullOrWhiteSpace(profile.Version)
            || string.IsNullOrWhiteSpace(profile.Source) || string.IsNullOrWhiteSpace(profile.Name))
            errors.Add("A liability profile needs an id, name, version and source.");
        if (profile.Assumptions is null || profile.Flows is null)
            return [.. errors, "Liability assumptions and flows must be supplied as lists."];
        if (profile.Flows.Count is 0 or > MaxLiabilityFlows)
            errors.Add($"A liability profile needs between 1 and {MaxLiabilityFlows} flows.");
        if (profile.Flows.Any(f => f is null))
            return [.. errors, "Liability flows cannot be null."];
        foreach (var duplicate in profile.Flows.GroupBy(f => f.FlowId, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add($"Liability flow id {duplicate.Key} is used more than once.");
        foreach (var flow in profile.Flows)
        {
            if (string.IsNullOrWhiteSpace(flow.FlowId) || string.IsNullOrWhiteSpace(flow.Category) || flow.PaymentDate == default)
                errors.Add("Every liability flow needs an id, category and payment date.");
            if (flow.Currency is not { Length: 3 } || !flow.Currency.All(char.IsAsciiLetterUpper))
                errors.Add($"Liability flow {flow.FlowId} needs an ISO currency code.");
            if (flow.Amount is < 0m)
                errors.Add($"Liability flow {flow.FlowId} is negative; record payments as positive amounts and receipts on the asset side.");
            if (!Enum.IsDefined(flow.Basis))
                errors.Add($"Liability flow {flow.FlowId} has an unsupported basis.");
        }
        if (profile.Flows.Any(f => f.Basis == AlmLiabilityBasis.Projected) && profile.Assumptions.All(string.IsNullOrWhiteSpace))
            errors.Add("Projected liability flows require the stated projection assumptions.");
        return errors;
    }

    public static AssetLiabilityAnalysisResult Build(AlmEngineInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var start = inputs.AnalysisStart;
        var issues = new List<string>(inputs.Issues);
        var profileHash = ProfileContentSha256(inputs.Profile);

        var liabilities = ValueLiabilities(inputs, 0m, null);
        var down1 = ValueLiabilities(inputs, -1m, null);
        var up1 = ValueLiabilities(inputs, 1m, null);
        var scenarioLiabilities = new Dictionary<string, IReadOnlyList<AlmLiabilityValuationFlowDto>>
        {
            ["parallel-up"] = ValueLiabilities(inputs, inputs.ParallelShiftBps, null),
            ["parallel-down"] = ValueLiabilities(inputs, -inputs.ParallelShiftBps, null),
            ["steepening"] = ValueLiabilities(inputs, 0m, inputs.SteepeningPillars)
        };
        // The liability discount basis is held fixed: this isolates spread risk that rate matching does not cover.
        if (inputs.AssetSpreadWideningBps is not null)
            scenarioLiabilities[SpreadScenario] = liabilities;
        var keyRateLiabilities = inputs.KeyRates.Select((_, index) => (
            Down: ValueLiabilities(inputs, 0m, AlmEconomics.KeyRatePillars(inputs.KeyRates, index, -KeyRateBumpBps)),
            Up: ValueLiabilities(inputs, 0m, AlmEconomics.KeyRatePillars(inputs.KeyRates, index, KeyRateBumpBps)))).ToArray();

        var currencies = inputs.Assets.Select(a => a.Currency)
            .Concat(inputs.Profile.Flows.Select(f => f.Currency))
            .Concat(inputs.OpeningLiquidity.Select(o => o.Currency))
            .Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToArray();

        var ladders = currencies.Select(c => Ladder(inputs, c)).ToArray();
        var positions = currencies.Select(c => WithKeyRates(Economic(inputs, c, liabilities, down1, up1, scenarioLiabilities),
            KeyRateProfile(inputs, c, keyRateLiabilities))).ToArray();
        var checks = currencies.SelectMany(c => Immunization(inputs, c,
            ladders.Single(l => l.Currency == c), positions.Single(p => p.Currency == c))).ToArray();

        var limitations = new List<string>
        {
            "Economic values are modeled present values; they are not book values, recognized accounting liabilities, statutory surplus or regulatory capital.",
            "Surplus, funding ratio, scenarios and duration measures count bond holdings only. Settled opening cash is added at face value, without rate sensitivity, only in the measures labelled as including cash.",
            "Liability valuation uses only the basis selected for the payment currency; asset yields are never substituted. Scenario repricing applies the bond model's continuously compounded zero-rate shift (ACT/365) to both sides.",
            "First-order surplus change is a DV01 approximation; scenario rows are full revaluations of both sides.",
            "Asset receipts are scheduled contractual flows of accepted holdings; calls, puts and prepayments are not assumed. The funding ladder and its checks exclude reinvestment income.",
            "Reserve checks use end-of-day liquidity. Same-day receipts and payments are netted; intraday settlement order is unknown. Opening settled cash precedes start-date liability payments and includes any settled start-date asset receipts.",
            "Currencies are never netted or converted; each currency is funded only by its own settled cash and receipts.",
            "Convexity comes from the full parallel up and down revaluations. It is a local second-order measure and is not option-adjusted.",
            "Meeting every immunization check does not eliminate credit, reinvestment, liquidity, basis or liability-assumption risk.",
            "This analysis is hypothetical: it creates no order, transfer, journal or mandate change."
        };
        if (inputs.KeyRates.Count > 0)
            limitations.Add($"Key-rate DV01s use ±{KeyRateBumpBps}bp triangular bumps between the {string.Join(", ", inputs.KeyRates.Select(k => k.Tenor))} vertices on both sides. They are first-order, sum approximately to the parallel DV01 and exclude spread, basis and option effects.");
        if (inputs.AssetSpreadWideningBps is { } widening)
            limitations.Add($"The spread scenario widens every holding's calibrated credit spread by {widening}bp and leaves the liability discount basis unchanged. If that basis itself carries credit spread, the liability value would also move and this scenario overstates the surplus loss.");
        if (inputs.Reinvestment.Count > 0)
            limitations.Add("Reinvestment paths are hypothetical: positive balances grow at the declared annual-effective rate (ACT/365) and deficits are neither funded nor charged. The rate is an assumption, not an available yield.");
        if (inputs.FundingStresses.Count > 0)
            limitations.Add("Funding stresses re-run only the contractual ladder; they do not reprice assets or liabilities, apply reinvestment, assume recoveries on defaulted holdings, or convert between currencies. They are hypothetical and are not forecasts.");
        limitations.Add("Funding headroom and tolerances describe the declared contractual ladder within the horizon. Each tolerance changes one input alone, so they cannot be used together; they are not probabilities, and they exclude payments after the horizon.");
        if (inputs.Profile.Flows.Any(f => f.Basis == AlmLiabilityBasis.Projected))
            limitations.Add($"Projected liability flows depend on the supplied assumptions of '{inputs.Profile.Source}' version {inputs.Profile.Version}; they are not confirmed obligations.");

        var complete = issues.Count == 0 && ladders.All(l => l.IsComplete) && positions.All(p => p.IsComplete);
        return new(inputs.RunId, MethodologyVersion, inputs.Scope, inputs.Context, start, inputs.HorizonEnd,
            inputs.HoldingsBatchId, inputs.HoldingsContentHash, inputs.Profile.ProfileId, inputs.Profile.Version, profileHash,
            inputs.Discount?.Basis, inputs.Assets, liabilities, ladders, positions, checks, limitations, issues, complete, inputs.GeneratedAt)
        {
            HoldingsPopulationIncomplete = inputs.HoldingsPopulationIncomplete,
            FundingStresses = inputs.FundingStresses.Count == 0
                ? null
                : inputs.FundingStresses.Select(stress => FundingStress(inputs, stress, currencies, ladders)).ToArray(),
            AdditionalLiabilityDiscounts = inputs.AdditionalDiscounts.Count == 0 ? null : inputs.AdditionalDiscounts.Select(d => d.Basis).ToArray(),
            FundingResilience = AssetLiabilityFundingResilience.Build(inputs, ladders)
        };
    }

    public const string FundingStressMethodologyVersion = "alm-funding-stress-v1";
    public const int MaxFundingStresses = 10;
    public const int MaxStressDays = 3660;

    /// <summary>Validates funding stress definitions and returns refusals; an empty list means they are usable.</summary>
    public static IReadOnlyList<string> ValidateFundingStresses(IReadOnlyList<AlmFundingStressDto>? stresses)
    {
        if (stresses is null)
            return [];
        var errors = new List<string>();
        if (stresses.Count > MaxFundingStresses)
            errors.Add($"At most {MaxFundingStresses} funding stresses are supported.");
        if (stresses.Any(s => s is null))
            return [.. errors, "Funding stresses cannot be null."];
        if (stresses.Any(s => string.IsNullOrWhiteSpace(s.Name)))
            errors.Add("Every funding stress needs a name.");
        foreach (var duplicate in stresses.Where(s => !string.IsNullOrWhiteSpace(s.Name))
                     .GroupBy(s => s.Name.Trim(), StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add($"Funding stress name '{duplicate.Key}' is used more than once.");
        foreach (var stress in stresses)
        {
            if (stress.ProjectedLiabilityIncreasePercent is < 0m or > 1000m)
                errors.Add($"Funding stress '{stress.Name}': the projected liability increase must be between 0% and 1000%.");
            if (stress.ProjectedLiabilityAccelerationDays is < 0 or > MaxStressDays || stress.AssetReceiptDelayDays is < 0 or > MaxStressDays)
                errors.Add($"Funding stress '{stress.Name}': acceleration and delay must be between 0 and {MaxStressDays} days.");
            if (stress.DefaultedSecurityIds is { } ids && (ids.Count > 100 || ids.Any(id => id == Guid.Empty)))
                errors.Add($"Funding stress '{stress.Name}': at most 100 non-empty defaulted security ids are supported.");
            if (stress.ProjectedLiabilityIncreasePercent == 0m && stress.ProjectedLiabilityAccelerationDays == 0
                && stress.AssetReceiptDelayDays == 0 && stress.DefaultedSecurityIds is not { Count: > 0 } && !stress.ExcludeForecastReceipts)
                errors.Add($"Funding stress '{stress.Name}' changes nothing; set at least one stress lever.");
        }
        return errors;
    }

    /// <summary>
    /// Re-runs the contractual ladder of every currency with stressed liability and asset flows. The base
    /// ladder is passed in unchanged for comparison; reinvestment is never applied to a stressed path.
    /// </summary>
    private static AlmFundingStressResultDto FundingStress(AlmEngineInputs inputs, AlmFundingStressDto stress,
        IReadOnlyList<string> currencies, IReadOnlyList<AlmCurrencyLadderDto> baseLadders)
    {
        var start = inputs.AnalysisStart;
        var horizon = inputs.HorizonEnd;
        var notes = new List<string>();
        var defaulted = new HashSet<Guid>(stress.DefaultedSecurityIds ?? []);
        foreach (var missing in defaulted.Where(id => inputs.Assets.All(a => a.SecurityId != id)).OrderBy(id => id))
            notes.Add($"Security {missing:D} is not an accepted holding; its default changes nothing.");
        var stressesLiabilities = stress.ProjectedLiabilityIncreasePercent > 0m || stress.ProjectedLiabilityAccelerationDays > 0;
        if (stressesLiabilities && inputs.Profile.Flows.All(f => f.Basis != AlmLiabilityBasis.Projected))
            notes.Add("Every liability flow is contractual; the projected liability increase and acceleration change nothing.");

        static bool InHorizon(DateOnly date, DateOnly start, DateOnly horizon) => date > start && date <= horizon;

        var evidence = new List<AlmStressMovementDto>();
        var changed = new Dictionary<string, int>(StringComparer.Ordinal);
        var flows = inputs.Profile.Flows.Select(flow =>
        {
            var projected = flow.Basis == AlmLiabilityBasis.Projected;
            var amount = projected && flow.Amount is { } value && stress.ProjectedLiabilityIncreasePercent > 0m
                ? value * (1m + stress.ProjectedLiabilityIncreasePercent / 100m)
                : flow.Amount;
            var original = flow.PaymentDate < start ? start : flow.PaymentDate;
            var date = projected && flow.PaymentDate > start && stress.ProjectedLiabilityAccelerationDays > 0
                ? DateOnly.FromDayNumber(Math.Max(start.DayNumber, flow.PaymentDate.DayNumber - stress.ProjectedLiabilityAccelerationDays))
                : flow.PaymentDate;
            var effective = date < start ? start : date;
            if (amount != flow.Amount || date != flow.PaymentDate)
                changed[flow.Currency] = changed.GetValueOrDefault(flow.Currency) + 1;
            if (effective <= horizon || amount != flow.Amount || date != flow.PaymentDate)
            {
                var reasons = new List<string>();
                if (effective > horizon)
                    reasons.Add("Outside funding horizon");
                else if (original > horizon)
                    reasons.Add("Moved into funding horizon");
                if (flow.PaymentDate < start)
                    reasons.Add("Overdue payment due at start");
                if (effective != original)
                    reasons.Add("Projected payment accelerated");
                if (amount != flow.Amount)
                    reasons.Add("Projected payment increased");
                if (amount is null)
                    reasons.Add("Payment amount unavailable");
                evidence.Add(new(stress.Name, flow.Currency, flow.FlowId, null, flow.Basis.ToString(),
                    flow.PaymentDate, original, effective, -flow.Amount, -amount,
                    reasons.Count == 0 ? "Unchanged payment" : string.Join(", ", reasons)));
            }
            return flow with { Amount = amount, PaymentDate = date };
        }).ToArray();

        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        var pushed = new Dictionary<string, int>(StringComparer.Ordinal);
        var assets = inputs.Assets.Select((asset, position) =>
        {
            var retained = new List<AlmAssetCashFlowDto>();
            for (var index = 0; index < asset.CashFlows.Count; index++)
            {
                var f = asset.CashFlows[index];
                // Delay cannot bring a settled receipt back into the funding window.
                if (asset.Currency != f.Currency || !InHorizon(f.PaymentDate, start, horizon))
                    continue;
                var defaults = f.Total > 0m && defaulted.Contains(asset.SecurityId);
                var excluded = f.Total > 0m && stress.ExcludeForecastReceipts && f.IsForecast;
                DateOnly? date = f.PaymentDate;
                var reason = "Unchanged asset flow";
                if (defaults || excluded)
                {
                    date = null;
                    removed[f.Currency] = removed.GetValueOrDefault(f.Currency) + 1;
                    reason = defaults && excluded ? "Security default and forecast exclusion"
                        : defaults ? "Security default" : "Forecast excluded";
                }
                else if (f.Total > 0m && stress.AssetReceiptDelayDays > 0)
                {
                    date = f.PaymentDate.AddDays(stress.AssetReceiptDelayDays);
                    reason = "Receipt delayed";
                    if (date > horizon)
                    {
                        pushed[f.Currency] = pushed.GetValueOrDefault(f.Currency) + 1;
                        reason = "Receipt delayed beyond horizon";
                    }
                }
                if (date is { } due)
                    retained.Add(f with { PaymentDate = due });
                evidence.Add(new(stress.Name, f.Currency, FormattableString.Invariant($"asset:{position}:{index}"),
                    f.SecurityId, f.IsForecast ? "Forecast" : "Contractual", f.PaymentDate, f.PaymentDate,
                    date, f.Total, date is null ? null : f.Total, reason));
            }
            return asset with { CashFlows = retained };
        }).ToArray();

        var stressed = inputs with
        {
            Profile = inputs.Profile with { Flows = flows },
            Assets = assets,
            Reinvestment = []
        };
        var rows = currencies.Select(currency =>
        {
            var baseLadder = baseLadders.Single(l => l.Currency == currency);
            var ladder = Ladder(stressed, currency);
            var bothComplete = ladder.IsComplete && baseLadder.IsComplete;
            return new AlmFundingStressCurrencyDto(currency, ladder.IsComplete, ladder.ClosingLiquidity, ladder.FirstShortfallDate,
                ladder.LargestShortfall, bothComplete ? ladder.ClosingLiquidity - baseLadder.ClosingLiquidity : null,
                bothComplete ? baseLadder.FirstShortfallDate is null && ladder.FirstShortfallDate is not null : null,
                removed.GetValueOrDefault(currency), pushed.GetValueOrDefault(currency), changed.GetValueOrDefault(currency), ladder.Issues)
            {
                ReserveBreachEpisodes = ladder.ReserveBreachEpisodes,
                RetainedFunding = ladder.RetainedFunding,
                Movements = evidence.Where(m => m.Currency == currency)
                    .OrderBy(m => m.StressedEffectiveDate is { } date && date < m.OriginalEffectiveDate ? date : m.OriginalEffectiveDate)
                    .ThenBy(m => m.FlowId, StringComparer.Ordinal).ToArray()
            };
        }).ToArray();
        return new(FundingStressMethodologyVersion, stress, rows, notes);
    }

    private static IReadOnlyList<AlmLiabilityValuationFlowDto> ValueLiabilities(AlmEngineInputs inputs, decimal parallelBps,
        IReadOnlyList<BondWorkflowRatePillar>? pillars)
    {
        var start = inputs.AnalysisStart;
        return inputs.Profile.Flows.OrderBy(f => f.PaymentDate).ThenBy(f => f.FlowId, StringComparer.Ordinal).Select(flow =>
        {
            string? issue = null;
            decimal? factor = null;
            var discount = inputs.DiscountFor(flow.Currency);
            if (discount is null)
                issue = inputs.AdditionalDiscounts.Count > 0
                    ? $"No {flow.Currency} liability discount basis is available; economic value is unavailable."
                    : inputs.Discount is null
                        ? "No liability discount basis was selected; economic value is unavailable."
                        : $"The selected discount basis is in {inputs.Discount.Basis.Currency}; no {flow.Currency} discount basis was selected.";
            else if (flow.PaymentDate <= start)
                factor = 1m;
            else if (discount.Factor(flow.PaymentDate) is not { } baseFactor || baseFactor <= 0m)
                issue = "The payment date lies beyond the selected discount basis coverage.";
            else
            {
                var shiftBps = parallelBps + (pillars is null ? 0m : AlmEconomics.PillarShiftBps(pillars, flow.PaymentDate));
                factor = baseFactor * AlmEconomics.ShiftMultiplier(shiftBps / 10_000m, start, flow.PaymentDate);
            }
            if (flow.Amount is null)
                issue = issue is null ? "Payment amount is unavailable." : "Payment amount is unavailable. " + issue;
            return new AlmLiabilityValuationFlowDto(flow.FlowId, flow.PaymentDate, flow.Currency, flow.Amount, flow.Basis, factor,
                flow.Amount is { } amount && factor is { } df ? amount * df : null, issue);
        }).ToArray();
    }

    private static decimal? Sum(IEnumerable<AlmLiabilityValuationFlowDto> flows, string currency)
    {
        var rows = flows.Where(f => f.Currency == currency).ToArray();
        return rows.Length == 0 ? 0m : rows.Any(f => f.PresentValue is null) ? null : rows.Sum(f => f.PresentValue!.Value);
    }

    private static AlmEconomicPositionDto Economic(AlmEngineInputs inputs, string currency,
        IReadOnlyList<AlmLiabilityValuationFlowDto> liabilities, IReadOnlyList<AlmLiabilityValuationFlowDto> down1,
        IReadOnlyList<AlmLiabilityValuationFlowDto> up1, IReadOnlyDictionary<string, IReadOnlyList<AlmLiabilityValuationFlowDto>> scenarios)
    {
        var issues = new List<string>();
        var assets = inputs.Assets.Where(a => a.Currency == currency).ToArray();
        decimal? assetValue = assets.Any(a => a.PresentValue is null) ? null : assets.Sum(a => a.PresentValue!.Value);
        decimal? assetDv01 = assets.Any(a => a.Dv01 is null) ? null : assets.Sum(a => a.Dv01!.Value);
        foreach (var asset in assets.Where(a => a.PresentValue is null || a.Dv01 is null))
            issues.Add($"Security {asset.SecurityId} has no complete model value or DV01; {currency} asset totals are unavailable.");
        var liabilityValue = Sum(liabilities, currency);
        var liabilityDv01 = Sum(down1, currency) is { } d && Sum(up1, currency) is { } u ? (d - u) / 2m : (decimal?)null;
        var currencyLiabilities = liabilities.Where(f => f.Currency == currency).ToArray();
        if (liabilityValue is null)
            issues.Add($"{currencyLiabilities.Count(f => f.PresentValue is null)} {currency} liability flow(s) have no economic value; liability totals are unavailable.");

        decimal? surplus = assetValue is { } a1 && liabilityValue is { } l1 ? a1 - l1 : null;
        decimal? ratio = assetValue is { } a2 && liabilityValue is { } l2 ? AlmEconomics.FundingRatio(a2, l2) : null;
        decimal? assetDuration = assetValue is { } a3 && assetDv01 is { } ad ? AlmEconomics.Duration(ad, a3) : null;
        decimal? liabilityDuration = liabilityValue is { } l3 && liabilityDv01 is { } ld ? AlmEconomics.Duration(ld, l3) : null;
        decimal? gap = assetDuration is { } da && liabilityDuration is { } dl && assetValue is { } a4 && liabilityValue is { } l4
            ? AlmEconomics.DurationGap(da, dl, a4, l4) : null;
        decimal? netDv01 = assetDv01 is { } x && liabilityDv01 is { } y ? x - y : null;
        decimal? firstOrder = assetDv01 is { } x2 && liabilityDv01 is { } y2
            ? AlmEconomics.FirstOrderSurplusChange(x2, y2, inputs.ParallelShiftBps) : null;

        var rows = new List<AlmScenarioDto>();
        var revalued = new Dictionary<string, (decimal? Assets, decimal? Liabilities)>(StringComparer.Ordinal);
        foreach (var (name, flows) in scenarios)
        {
            decimal? scenarioAssets = assets.Length == 0 ? 0m : assets.Select(a => a.Scenarios.FirstOrDefault(s => s.Scenario == name)?.PresentValue)
                .Aggregate((decimal?)0m, (total, value) => total is null || value is null ? null : total + value);
            var scenarioLiabilities = Sum(flows, currency);
            revalued[name] = (scenarioAssets, scenarioLiabilities);
            decimal? scenarioSurplus = scenarioAssets is { } sa && scenarioLiabilities is { } sl ? sa - sl : null;
            rows.Add(new(name, Money(scenarioAssets, currency), Money(scenarioLiabilities, currency), Money(scenarioSurplus, currency),
                Money(scenarioSurplus - surplus, currency)));
            if (scenarioAssets is null && assets.Length > 0)
                issues.Add($"{name}: at least one {currency} asset has no full-revaluation scenario value.");
        }
        if (assets.Any(a => !a.IsCurveDiscounted))
            issues.Add($"At least one {currency} asset is risk-measured on its own yield rather than a discount curve; asset and liability DV01 are not fully comparable.");

        var cashRows = inputs.OpeningLiquidity.Where(o => o.Currency == currency).ToArray();
        decimal? cash = cashRows.Length == 1 ? cashRows[0].Amount : null;
        var (up, down) = (revalued["parallel-up"], revalued["parallel-down"]);
        decimal? assetCurvature = up.Assets + down.Assets - 2m * assetValue;
        decimal? liabilityCurvature = up.Liabilities + down.Liabilities - 2m * liabilityValue;
        return new(currency, Money(assetValue, currency), Money(liabilityValue, currency), Money(surplus, currency), Round(ratio),
            Round(assetDv01), Round(liabilityDv01), Round(netDv01), Round(assetDuration), Round(liabilityDuration), Round(gap),
            Money(firstOrder, currency), rows, issues.Count == 0 && surplus is not null && netDv01 is not null, issues)
        {
            SettledCash = cash,
            SurplusIncludingCash = Money(surplus + cash, currency),
            FundingRatioIncludingCash = assetValue + cash is { } resources && liabilityValue is { } owed
                ? Round(AlmEconomics.FundingRatio(resources, owed)) : null,
            AssetConvexity = assetValue is { } av && up.Assets is { } au && down.Assets is { } dn
                ? Round(AlmEconomics.Convexity(av, au, dn, inputs.ParallelShiftBps)) : null,
            LiabilityConvexity = liabilityValue is { } lv && up.Liabilities is { } lu && down.Liabilities is { } ldn
                ? Round(AlmEconomics.Convexity(lv, lu, ldn, inputs.ParallelShiftBps)) : null,
            SymmetricShockSurplusChange = Money(assetCurvature - liabilityCurvature, currency)
        };
    }

    /// <summary>A requested key-rate profile with an unavailable vertex leaves the position incomplete.</summary>
    private static AlmEconomicPositionDto WithKeyRates(AlmEconomicPositionDto position, IReadOnlyList<AlmKeyRateExposureDto>? keyRates)
    {
        var missing = keyRates?.Where(k => k.NetDv01 is null).Select(k => k.Tenor).ToArray() ?? [];
        return missing.Length == 0
            ? position with { KeyRates = keyRates }
            : position with
            {
                KeyRates = keyRates,
                IsComplete = false,
                Issues = [.. position.Issues, $"Key-rate DV01 is unavailable at {string.Join(", ", missing)} for {position.Currency}; the key-rate profile is incomplete."]
            };
    }

    private static IReadOnlyList<AlmKeyRateExposureDto>? KeyRateProfile(AlmEngineInputs inputs, string currency,
        IReadOnlyList<(IReadOnlyList<AlmLiabilityValuationFlowDto> Down, IReadOnlyList<AlmLiabilityValuationFlowDto> Up)> liabilities)
    {
        if (inputs.KeyRates.Count == 0)
            return null;
        var assets = inputs.Assets.Where(a => a.Currency == currency).ToArray();
        return inputs.KeyRates.Select((keyRate, index) =>
        {
            decimal? assetDv01 = assets.Length == 0 ? 0m : assets
                .Select(a => a.IsCurveDiscounted ? a.KeyRateDv01s?.FirstOrDefault(v => v.Tenor == keyRate.Tenor)?.Dv01 : null)
                .Aggregate((decimal?)0m, (total, value) => total is null || value is null ? null : total + value);
            decimal? liabilityDv01 = Sum(liabilities[index].Down, currency) is { } down && Sum(liabilities[index].Up, currency) is { } up
                ? (down - up) / (2m * KeyRateBumpBps) : null;
            return new AlmKeyRateExposureDto(keyRate.Tenor, keyRate.Date, Round(assetDv01), Round(liabilityDv01),
                Round(assetDv01 - liabilityDv01));
        }).ToArray();
    }

    private static AlmCurrencyLadderDto Ladder(AlmEngineInputs inputs, string currency)
    {
        var issues = new List<string>();
        var start = inputs.AnalysisStart;
        var openings = inputs.OpeningLiquidity.Where(o => o.Currency == currency).ToArray();
        decimal? opening = openings.Length == 1 ? openings[0].Amount : null;
        var minimum = openings.Length == 1 ? openings[0].MinimumReserve : 0m;
        if (openings.Length == 0)
            issues.Add($"No settled {currency} opening liquidity was supplied; cumulative {currency} liquidity is unavailable. Supply 0 when none is held.");
        else if (openings.Length > 1)
            issues.Add($"More than one {currency} opening liquidity row was supplied.");
        var assets = inputs.Assets.Where(a => a.Currency == currency).ToArray();
        if (inputs.HoldingsPopulationIncomplete)
            issues.Add("The accepted holdings population is unavailable or contains exclusions. Complete currency funding cannot be established.");
        var missingSchedules = assets.Count(a => a.CashFlowsUnavailable);
        if (missingSchedules > 0)
            issues.Add($"{missingSchedules} {currency} asset schedule(s) are unavailable; net flows and cumulative liquidity cannot be determined.");
        var liabilityFlows = inputs.Profile.Flows.Where(f => f.Currency == currency).ToArray();
        var overdue = liabilityFlows.Count(f => f.PaymentDate < start);
        if (overdue > 0)
            issues.Add($"{overdue} {currency} liability flow(s) dated before the analysis start are treated as payable on the start date; confirm whether they were settled.");
        var beyond = liabilityFlows.Count(f => f.PaymentDate > inputs.HorizonEnd);

        // Include a start-date observation even when the first movement is much later.
        var movements = assets.SelectMany(a => a.CashFlows)
            .Where(f => f.Currency == currency && f.PaymentDate > start && f.PaymentDate <= inputs.HorizonEnd)
            .Select(f => new LadderMovement(f.PaymentDate, f.IsForecast ? 0m : f.Total, f.IsForecast ? f.Total : 0m, 0m, 0))
            .Concat(liabilityFlows.Where(f => f.PaymentDate <= inputs.HorizonEnd)
                .Select(f => new LadderMovement(f.PaymentDate < start ? start : f.PaymentDate, 0m, 0m, f.Amount ?? 0m, f.Amount is null ? 1 : 0)))
            .Append(new LadderMovement(start, 0m, 0m, 0m, 0))
            .GroupBy(m => m.Date)
            .OrderBy(g => g.Key)
            .Select(g => new LadderMovement(g.Key, g.Sum(m => m.Contractual), g.Sum(m => m.Forecast), g.Sum(m => m.KnownPayments), g.Sum(m => m.MissingPayments)))
            .ToArray();
        var movementIndex = 0;
        var buckets = new List<AlmLadderBucketDto>();
        var assetFlowsComplete = missingSchedules == 0 && !inputs.HoldingsPopulationIncomplete;
        var closing = assetFlowsComplete ? opening : null;
        var bucketStart = start;
        DateOnly? firstShortfall = null;
        DateOnly? firstShortfallBucketEnd = null;
        decimal? largest = null;
        var observed = new List<(DateOnly Date, decimal Slack)>(movements.Length);
        var episodes = new List<AlmReserveBreachEpisodeDto>();
        AlmReserveBreachEpisodeDto? active = null;

        // Keep full precision until the episode ends, including across reporting boundaries.
        void FinishEpisode(AlmReserveBreachStatus status, DateOnly? recovery = null)
        {
            if (active is null)
                return;
            episodes.Add(active with
            {
                WorstShortfall = Money(active.WorstShortfall, currency)!.Value,
                RecoveryDate = recovery,
                Status = status
            });
            active = null;
        }

        var reinvestment = inputs.Reinvestment.SingleOrDefault(r => r.Currency == currency);
        var reinvested = reinvestment is null ? null : closing;
        var reinvestedFrom = start;
        var lastMovementBalance = reinvested;
        decimal reinvestmentIncome = 0m;
        DateOnly? reinvestedFirstShortfall = null;
        decimal? reinvestedLargest = null;
        // Anchored grid from the analysis start, rolled by the shared schedule kernel so month-end
        // clamping never accumulates; each bucket ends the day before the next grid date.
        var tenor = ScheduleTenor.Months(inputs.Frequency switch { AlmBucketFrequency.Quarterly => 3, AlmBucketFrequency.Annual => 12, _ => 1 });
        using var grid = ScheduleGenerator.RollDates(start, tenor, ScheduleAnchorMode.Anchored).Skip(1).GetEnumerator();
        while (bucketStart <= inputs.HorizonEnd)
        {
            var end = grid.MoveNext() ? grid.Current.AddDays(-1) : inputs.HorizonEnd;
            if (end > inputs.HorizonEnd)
                end = inputs.HorizonEnd;
            decimal contractual = 0m, forecast = 0m, known = 0m, bucketIncome = 0m;
            var unavailable = 0;
            while (movementIndex < movements.Length && movements[movementIndex].Date <= end)
            {
                var movement = movements[movementIndex++];
                if (reinvestment is not null)
                {
                    bucketIncome += Accrue(movement.Date, beforeMovement: true);
                    reinvested = movement.MissingPayments == 0
                        ? reinvested + movement.Contractual + movement.Forecast - movement.KnownPayments : null;
                    reinvestedFrom = movement.Date;
                    lastMovementBalance = reinvested;
                    CheckReinvested(movement.Date);
                }
                contractual += movement.Contractual;
                forecast += movement.Forecast;
                known += movement.KnownPayments;
                unavailable += movement.MissingPayments;
                closing = movement.MissingPayments == 0 ? closing + movement.Contractual + movement.Forecast - movement.KnownPayments : null;
                if (closing is { } knownBalance)
                    observed.Add((movement.Date, knownBalance - minimum));
                if (closing is { } balance && balance < minimum)
                {
                    firstShortfall ??= movement.Date;
                    firstShortfallBucketEnd ??= end;
                    var gap = minimum - balance;
                    largest = Math.Max(largest ?? 0m, gap);
                    if (active is null)
                        active = new(movement.Date, gap, movement.Date, null, AlmReserveBreachStatus.Open);
                    else if (gap > active.WorstShortfall)
                        active = active with { WorstShortfall = gap, WorstShortfallDate = movement.Date };
                }
                else if (active is not null)
                {
                    if (closing is null)
                        FinishEpisode(AlmReserveBreachStatus.Indeterminate);
                    else
                        FinishEpisode(AlmReserveBreachStatus.Recovered, movement.Date);
                }
            }
            if (reinvestment is not null)
            {
                bucketIncome += Accrue(end, beforeMovement: false);
                CheckReinvested(end);
            }
            decimal? net = unavailable == 0 && assetFlowsComplete ? contractual + forecast - known : null;
            var below = closing is { } value && value < minimum;
            buckets.Add(new(bucketStart, end, Money(contractual, currency)!.Value, Money(forecast, currency)!.Value, Money(known, currency)!.Value, unavailable,
                Money(net, currency), Money(closing, currency), below)
            {
                ReinvestmentIncome = reinvestment is null || reinvested is null ? null : Money(bucketIncome, currency),
                ReinvestedClosingLiquidity = reinvestment is null ? null : Money(reinvested, currency)
            });
            if (end == inputs.HorizonEnd)
                break;
            bucketStart = end.AddDays(1);
        }
        FinishEpisode(AlmReserveBreachStatus.Open);
        var unavailableFlows = buckets.Sum(b => b.UnavailableLiabilityFlows);
        if (unavailableFlows > 0)
            issues.Add($"{unavailableFlows} {currency} liability payment(s) within the horizon have no amount; liquidity after the first is unavailable and shortfalls cover only earlier dates.");
        if (beyond > 0)
            issues.Add($"{beyond} {currency} liability flow(s) fall after the horizon and are valued but not laddered.");
        var complete = opening is not null && unavailableFlows == 0 && assetFlowsComplete;
        return new(currency, opening, buckets, firstShortfallBucketEnd, Money(largest, currency), buckets.LastOrDefault()?.ClosingLiquidity, beyond,
            complete, issues)
        {
            FirstShortfallDate = firstShortfall,
            ReserveBreachEpisodes = episodes.ToArray(),
            RetainedFunding = complete ? RetainedFunding(currency, minimum, observed, assets, start, inputs.HorizonEnd) : null,
            Reinvestment = reinvestment is null ? null : new(reinvestment.Label, reinvestment.AnnualEffectiveRate,
                reinvested is null ? null : Money(reinvestmentIncome, currency), Money(reinvested, currency),
                reinvestedFirstShortfall, Money(reinvestedLargest, currency),
                complete ? firstShortfall is not null && reinvestedFirstShortfall is null : null)
        };

        // Anchor accrual at the latest cash movement. Compounding rounded returns again at
        // reporting boundaries can turn equality with the reserve into a false breach.
        // Before a movement, the last untouched end-of-day balance is the day before that movement.
        decimal Accrue(DateOnly date, bool beforeMovement)
        {
            var from = reinvestedFrom;
            var days = date.DayNumber - from.DayNumber;
            if (lastMovementBalance is not { } balance || reinvested is not { } previous)
                return 0m;
            CheckDecay(balance, from, beforeMovement ? days - 1 : days);
            var accrued = balance + AlmEconomics.ReinvestmentIncome(balance, reinvestment!.AnnualEffectiveRate, days);
            var income = accrued - previous;
            reinvested = accrued;
            reinvestmentIncome += income;
            return income;
        }

        // A negative rate shrinks a positive balance monotonically between movements, so a reserve breach
        // can start and end between sampled dates. Find the first breached day and the lowest balance.
        void CheckDecay(decimal balance, DateOnly from, int lastDays)
        {
            var rate = reinvestment!.AnnualEffectiveRate;
            if (rate >= 0m || balance <= 0m || lastDays <= 0)
                return;
            var lowest = balance + AlmEconomics.ReinvestmentIncome(balance, rate, lastDays);
            if (lowest >= minimum)
                return;
            reinvestedLargest = Math.Max(reinvestedLargest ?? 0m, minimum - lowest);
            if (reinvestedFirstShortfall is not null)
                return;
            // Search with the same decimal balance used for the ledger comparison.
            // A day that closes exactly on the reserve is still funded.
            var firstDay = 1;
            var high = lastDays;
            while (firstDay < high)
            {
                var mid = firstDay + (high - firstDay) / 2;
                if (balance + AlmEconomics.ReinvestmentIncome(balance, rate, mid) < minimum)
                    high = mid;
                else
                    firstDay = mid + 1;
            }
            reinvestedFirstShortfall = from.AddDays(firstDay);
        }

        void CheckReinvested(DateOnly date)
        {
            if (reinvested is { } balance && balance < minimum)
            {
                reinvestedFirstShortfall ??= date;
                reinvestedLargest = Math.Max(reinvestedLargest ?? 0m, minimum - balance);
            }
        }
    }

    private static AlmRetainedFundingDto RetainedFunding(string currency, decimal reserve,
        List<(DateOnly Date, decimal Slack)> observed, AlmAssetPositionDto[] assets, DateOnly start, DateOnly horizon)
    {
        var precision = CurrencyMinorUnits.GetPrecision(currency);
        decimal Required(decimal slack) => decimal.Round(Math.Max(0m, -slack), precision, MidpointRounding.ToPositiveInfinity);

        var path = new AlmFundingObservationDto[observed.Count];
        var retained = 0m;
        for (var i = 0; i < observed.Count; i++)
        {
            var (date, slack) = observed[i];
            var next = Math.Max(retained, Required(slack));
            path[i] = new(date, slack, next - retained, next);
            retained = next;
        }

        // Omitting a receipt reduces every balance from its payment date onward.
        // A suffix minimum gives each counterfactual in constant time after one pass.
        var future = new Dictionary<DateOnly, decimal>(observed.Count);
        var low = decimal.MaxValue;
        for (var i = observed.Count - 1; i >= 0; i--)
        {
            low = Math.Min(low, observed[i].Slack);
            future.Add(observed[i].Date, low);
        }
        var receipts = assets.SelectMany(a => a.CashFlows)
            .Where(f => f.Currency == currency && f.PaymentDate > start && f.PaymentDate <= horizon && f.Total > 0m)
            .Select(f =>
            {
                var without = Math.Max(retained, Required(future[f.PaymentDate] - f.Total));
                return new AlmReceiptDependenceDto(f.SecurityId, f.PaymentDate, f.Total, f.IsForecast, without, without - retained);
            }).ToArray();
        return new(currency, reserve, retained, path, receipts);
    }

    private sealed record LadderMovement(DateOnly Date, decimal Contractual, decimal Forecast, decimal KnownPayments, int MissingPayments);

    private static IEnumerable<AlmImmunizationCheckDto> Immunization(AlmEngineInputs inputs, string currency,
        AlmCurrencyLadderDto ladder, AlmEconomicPositionDto position)
    {
        var assets = inputs.Assets.Where(a => a.Currency == currency).ToArray();
        var flows = inputs.Profile.Flows.Where(f => f.Currency == currency).ToArray();
        if (flows.Length == 0)
            yield break;

        yield return position.AssetValue is null || position.LiabilityValue is null
            ? new(currency, "Present-value coverage", AlmCheckStatus.Unavailable, "Asset or liability economic value is unavailable.")
            : new(currency, "Present-value coverage", position.AssetValue >= position.LiabilityValue ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                $"Assets {position.AssetValue} vs liabilities {position.LiabilityValue}.");

        // Bonds alone can fall short while cash already held covers the rest; report both rather than redefine the first.
        if (position.SettledCash is { } cash && cash != 0m)
            yield return position.SurplusIncludingCash is not { } total
                ? new(currency, "Present-value coverage including settled cash", AlmCheckStatus.Unavailable, "Asset or liability economic value is unavailable.")
                : new(currency, "Present-value coverage including settled cash", total >= 0m ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                    $"Assets {position.AssetValue} plus settled cash {cash} vs liabilities {position.LiabilityValue}.");

        if (position.AssetDv01 is null || position.LiabilityDv01 is null || assets.Any(a => !a.IsCurveDiscounted))
            yield return new(currency, "Dollar-duration match", AlmCheckStatus.Unavailable,
                "Comparable curve-based asset and liability DV01 are not both available.");
        else
        {
            var tolerance = Math.Abs(position.LiabilityDv01.Value) * inputs.Dv01MatchTolerancePercent / 100m;
            yield return new(currency, "Dollar-duration match",
                Math.Abs(position.NetDv01!.Value) <= tolerance ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                $"Net DV01 {position.NetDv01} against a tolerance of {Round(tolerance)} ({inputs.Dv01MatchTolerancePercent}% of liability DV01).");
        }

        if (position.KeyRates is { Count: > 0 } keyRates)
        {
            if (keyRates.Any(k => k.NetDv01 is null) || position.LiabilityDv01 is null || assets.Any(a => !a.IsCurveDiscounted))
                yield return new(currency, "Key-rate exposures matched", AlmCheckStatus.Unavailable,
                    "Comparable curve-based asset and liability key-rate DV01s are not all available.");
            else
            {
                var tolerance = Math.Abs(position.LiabilityDv01.Value) * inputs.Dv01MatchTolerancePercent / 100m;
                var worst = keyRates.MaxBy(k => Math.Abs(k.NetDv01!.Value))!;
                yield return new(currency, "Key-rate exposures matched",
                    keyRates.All(k => Math.Abs(k.NetDv01!.Value) <= tolerance) ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                    $"Largest net key-rate DV01 {worst.NetDv01} at {worst.Tenor} against a tolerance of {Round(tolerance)} ({inputs.Dv01MatchTolerancePercent}% of total liability DV01) per vertex.");
            }
        }

        yield return position.SymmetricShockSurplusChange is not { } curvature || assets.Any(a => !a.IsCurveDiscounted)
            ? new(currency, "Asset convexity covers liability convexity", AlmCheckStatus.Unavailable,
                "Comparable curve-based revaluations of both sides are not all available.")
            : new(currency, "Asset convexity covers liability convexity", curvature >= 0m ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                $"Equal ±{inputs.ParallelShiftBps}bp shocks change surplus by {curvature} in total. This second-order condition supports immunization only together with a dollar-duration match.");

        foreach (var name in ParallelScenarios.Append("steepening").Concat(inputs.AssetSpreadWideningBps is null ? [] : [SpreadScenario]))
        {
            var row = position.Scenarios.FirstOrDefault(s => s.Scenario == name);
            var label = name switch
            {
                "steepening" => "Surplus under non-parallel (steepening) shift",
                SpreadScenario => $"Surplus under asset spread widening {inputs.AssetSpreadWideningBps}bp",
                _ => $"Surplus under {name} {inputs.ParallelShiftBps}bp"
            };
            yield return row?.Surplus is null
                ? new(currency, label, AlmCheckStatus.Unavailable, "Full revaluation of both sides is unavailable.")
                : new(currency, label, row.Surplus >= 0m ? AlmCheckStatus.Met : AlmCheckStatus.NotMet,
                    $"Revalued surplus {row.Surplus} (change {row.SurplusChange}).");
        }

        yield return ladder.FirstShortfallDate is { } shortfall
            ? new(currency, "Every interim payment funded", AlmCheckStatus.NotMet,
                $"End-of-day liquidity first falls below the reserve on {shortfall:yyyy-MM-dd}; largest known shortfall {ladder.LargestShortfall}.")
            : !ladder.IsComplete
                ? new(currency, "Every interim payment funded", AlmCheckStatus.Unavailable, "The funding ladder is incomplete.")
                : new(currency, "Every interim payment funded", AlmCheckStatus.Met, "End-of-day liquidity meets the minimum reserve throughout the horizon.");

        var optional = assets.Where(a => a.HasEmbeddedOptionality).Select(a => a.SecurityId.ToString("D")).ToArray();
        if (optional.Length > 0)
            yield return new(currency, "No embedded asset optionality", AlmCheckStatus.NotMet,
                $"Securities {string.Join(", ", optional)} carry exercise rights; their scheduled flows and DV01 are not option-adjusted.");
        else if (inputs.HoldingsPopulationIncomplete || assets.Any(a => a.CashFlowsUnavailable))
            yield return new(currency, "No embedded asset optionality", AlmCheckStatus.Unavailable, "Holdings or asset schedules are incomplete.");
        else
            yield return new(currency, "No embedded asset optionality", AlmCheckStatus.Met, "Asset cash flows carry no call, put or exercise schedule.");

        var projected = flows.Count(f => f.Basis == AlmLiabilityBasis.Projected);
        yield return projected == 0
            ? new(currency, "Liability amounts are contractual", AlmCheckStatus.Met, "Every liability flow is contractual.")
            : new(currency, "Liability amounts are contractual", AlmCheckStatus.NotMet,
                $"{projected} flow(s) are projections; any result holds only under the stated assumptions.");
    }

    private static decimal? Money(decimal? value, string currency)
        => value is { } v ? LedgerCurrencyRounding.RoundCurrency(v, currency) : null;

    private static decimal? Round(decimal? value)
        => value is { } v ? decimal.Round(v, 6, MidpointRounding.AwayFromZero) : null;
}

/// <summary>History views over retained ALM runs. Retained runs are read, never recomputed or rewritten.</summary>
public static class AssetLiabilityRunHistory
{
    public static AssetLiabilityRunSummaryDto Summarize(AssetLiabilityAnalysisResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new(result.RunId, result.GeneratedAt, result.AnalysisStart, result.LiabilityProfileId, result.LiabilityProfileVersion,
            result.LiabilityProfileContentSha256, result.IsComplete, Headlines(result));
    }

    public static AssetLiabilityRunComparisonDto Compare(AssetLiabilityAnalysisResult baseline, AssetLiabilityAnalysisResult compare)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(compare);
        if (baseline.Scope != compare.Scope)
            throw new ArgumentException("Only runs of the same account scope can be compared.");
        var left = Headlines(baseline).ToDictionary(h => h.Currency, StringComparer.Ordinal);
        var right = Headlines(compare).ToDictionary(h => h.Currency, StringComparer.Ordinal);
        var deltas = left.Keys.Union(right.Keys, StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).Select(currency =>
        {
            left.TryGetValue(currency, out var l);
            right.TryGetValue(currency, out var r);
            return new AlmCurrencyDeltaDto(currency, l?.Surplus, r?.Surplus, r?.Surplus - l?.Surplus, l?.FundingRatio, r?.FundingRatio,
                l?.NetDv01, r?.NetDv01, l?.LargestShortfall, r?.LargestShortfall)
            { FundingHeadroomBase = l?.FundingHeadroom, FundingHeadroomCompare = r?.FundingHeadroom };
        }).ToArray();
        var holdingsChanged = baseline.HoldingsBatchId != compare.HoldingsBatchId || baseline.HoldingsContentHash != compare.HoldingsContentHash;
        var profileChanged = baseline.LiabilityProfileContentSha256 != compare.LiabilityProfileContentSha256;
        // Which basis was named first does not matter: each values only its own currency.
        static IEnumerable<AlmDiscountBasisDto?> Bases(AssetLiabilityAnalysisResult run)
            => (run.AdditionalLiabilityDiscounts ?? []).Prepend(run.LiabilityDiscount).OrderBy(b => b?.Currency, StringComparer.Ordinal);
        var discountChanged = !Bases(baseline).SequenceEqual(Bases(compare));
        var dateChanged = baseline.AnalysisStart != compare.AnalysisStart || baseline.Context.AsOf != compare.Context.AsOf;
        var notes = new List<string>();
        if (baseline.MethodologyVersion != compare.MethodologyVersion)
            notes.Add($"Methodology differs ({baseline.MethodologyVersion} vs {compare.MethodologyVersion}); measures may not be comparable.");
        if (profileChanged && baseline.LiabilityProfileId == compare.LiabilityProfileId)
            notes.Add($"Liability profile {baseline.LiabilityProfileId} was revised ({baseline.LiabilityProfileVersion} → {compare.LiabilityProfileVersion}); the earlier run keeps its original projection.");
        if (!holdingsChanged && !profileChanged && !discountChanged && !dateChanged)
            notes.Add("Holdings, liability profile, discount basis and economic date are identical; differences come from model, curve or scenario inputs.");
        if (!baseline.IsComplete || !compare.IsComplete)
            notes.Add("At least one run is incomplete; unavailable measures are not compared.");
        return new(baseline.RunId, compare.RunId, holdingsChanged, profileChanged, discountChanged, dateChanged, deltas, notes);
    }

    private static IReadOnlyList<AlmCurrencyHeadlineDto> Headlines(AssetLiabilityAnalysisResult result)
        => result.EconomicPositions.Select(p =>
        {
            var ladder = result.Ladders.FirstOrDefault(l => l.Currency == p.Currency);
            return new AlmCurrencyHeadlineDto(p.Currency, p.Surplus, p.FundingRatio, p.NetDv01, ladder?.FirstShortfallBucketEnd, ladder?.LargestShortfall)
            { FundingHeadroom = result.FundingResilience?.FirstOrDefault(f => f.Currency == p.Currency)?.Headroom };
        }).ToArray();
}
