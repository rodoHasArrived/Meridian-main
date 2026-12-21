using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

/// <summary>
/// Deterministic, hypothetical stress of one brokerage account baseline: linear price shocks,
/// a simplified maintenance model, financing at an assumed rate over a horizon, and the
/// closed-form uniform move and financing rate at which modeled headroom reaches zero.
/// </summary>
/// <remarks>
/// <para>
/// Equity is the provider-reported equity plus the change in value of the positions the model
/// revalues. Everything else in reported equity (cash, the margin loan, accruals and positions
/// the model cannot revalue) is held at its reported value. The margin loan is a liability and
/// is never reduced by an asset loss.
/// </para>
/// <para>
/// Modeled maintenance is <c>sum(|market value| x rate)</c> with the regime's long and short
/// rates, or the scenario's overrides. Headroom is equity less modeled maintenance. Under a
/// uniform relative move <c>m</c> of every linear position, headroom is linear in <c>m</c>:
/// <c>H(m) = H0 + m (S - A)</c> where <c>S</c> is the net and <c>A</c> the rate-weighted
/// absolute linear market value. The zero of that line is exact within the model.
/// </para>
/// <para>
/// This is not a broker margin calculation, not a liquidation level and not a forecast.
/// </para>
/// </remarks>
public static partial class LinearAccountStressModel
{
    public const string ModelId = "meridian-linear-account-stress";
    public const string ModelVersion = "3";

    public const int MaxScenarios = 8;
    public const int MaxSymbolShocks = 200;

    private const int MoneyDecimals = 2;
    private const int PercentDecimals = 6;

    public static IReadOnlyList<string> Methodology { get; } =
    [
        "Baseline: the most recent retained provider account snapshot and position rows for each account. Reported equity is the starting point; nothing is recomputed from trades.",
        "Price shock: each linear position's market value is multiplied by (1 + change). A symbol override replaces the uniform change for that symbol. Shorts gain when prices fall.",
        "Stressed equity = reported equity + sum of linear value changes. Cash, the margin loan and positions the model does not revalue stay at their reported values.",
        "Modeled maintenance = sum of |market value| x rate. Default rates: Reg T 25% long and 130% short; portfolio margin 12%; cash accounts 0%. Scenario overrides replace them.",
        "Modeled headroom = equity - modeled maintenance. A breach means modeled headroom below zero.",
        "Financing: margin loan x annual simple rate x horizon days / day-count basis, at the base and the stressed rate. Loan principal is held constant and prices stay at the stressed level for the horizon.",
        "Reverse stress: the uniform price change m with H0 + m(S - A) = 0, where S is the net and A the rate-weighted absolute linear market value. Exact within this linear model; per-symbol overrides do not apply to it.",
        "Maximum financing rate: the annual rate at which stressed headroom less horizon financing reaches zero.",
        "Totals are formed only within one reporting currency.",
        "Minimum cure (model v3): the basis is headroom after horizon financing when the loan and stressed rate are known, otherwise headroom before financing. A cash deposit D repays the loan first: D = (L f - H) / (1 + f) while D <= L, else D = -H, where H is stressed headroom, L the loan and f the stressed rate x horizon / basis.",
        "Pro-rata long reduction (model v3): selling fraction k of every revalued long beforehand, at its reported value with proceeds repaying the loan, changes stressed headroom by -k G with G = sum over longs of v c - v (1 + c) r, and lowers the loan by k V. k is solved exactly on the piece where the loan is or is not fully repaid; shorts, options and unvalued rows are unchanged.",
        "Proposals (model v3): hypothetical deposits, withdrawals, reductions and additions are applied to a copy of the baseline and evaluated under the same scenarios. Trades happen at reported value with no costs, taxes or slippage; deposits and long-sale proceeds repay the loan first; withdrawals and purchases use positive reported cash first and are otherwise assumed borrowed."
    ];

    public static IReadOnlyList<string> Limitations { get; } =
    [
        "Hypothetical analysis. Results are not balances, not broker requirements and not predictions of broker action.",
        "Options are not revalued (no delta, gamma or vega); they are held at their reported value and listed as not modeled.",
        "Positions reported in a currency other than the account's are held at their reported value; no FX rate is assumed, so the account's modeled maintenance, headroom and leverage are unavailable. A position row with no currency is taken to be in the account's currency.",
        "A position with quantity but no reported market value is unvalued: its value is unknown, modeled maintenance and headroom are unavailable for that account.",
        "Asset class is not retained on statement position rows; futures and other contracts with multipliers are treated as linear at their reported value.",
        "Broker house requirements, concentration add-ons and borrow availability under stress are not modeled.",
        "Financing uses simple interest on a constant loan; fees, compounding and changes in borrowing capacity are excluded.",
        "Cure amounts and proposals are hypothetical. They are not recommendations, not broker cure requirements, and Meridian does not confirm that borrowing assumed by a proposal is available."
    ];

    /// <summary>Returns problems with a scenario; empty when it can be evaluated.</summary>
    public static IReadOnlyList<string> Validate(MarginStressScenarioDto scenario)
    {
        var errors = new List<string>();
        if (scenario is null)
        {
            errors.Add("A scenario is required.");
            return errors;
        }

        var label = string.IsNullOrWhiteSpace(scenario.Name) ? "Scenario" : $"Scenario '{scenario.Name.Trim()}'";
        if (string.IsNullOrWhiteSpace(scenario.Name))
            errors.Add("Each scenario needs a name.");
        else if (scenario.Name.Trim().Length > 120)
            errors.Add($"{label}: the name must be 120 characters or fewer.");
        ValidatePriceChange(errors, label, "uniform price change", scenario.EquityPriceChangePercent);

        var shocks = scenario.SymbolShocks ?? [];
        if (shocks.Count > MaxSymbolShocks)
            errors.Add($"{label}: at most {MaxSymbolShocks} symbol overrides are allowed.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var shock in shocks)
        {
            if (shock is null || string.IsNullOrWhiteSpace(shock.Symbol))
            {
                errors.Add($"{label}: a symbol override has no symbol.");
                continue;
            }

            if (!seen.Add(shock.Symbol.Trim()))
                errors.Add($"{label}: symbol {shock.Symbol.Trim()} is overridden twice.");
            ValidatePriceChange(errors, label, $"price change for {shock.Symbol.Trim()}", shock.PriceChangePercent);
        }

        ValidateRate(errors, label, "long maintenance rate", scenario.LongMaintenanceRatePercent, 0m, 500m);
        ValidateRate(errors, label, "short maintenance rate", scenario.ShortMaintenanceRatePercent, 0m, 500m);
        ValidateRate(errors, label, "base financing rate", scenario.BaseFinancingRatePercent, -10m, 100m);
        ValidateRate(errors, label, "stressed financing rate", scenario.StressedFinancingRatePercent, -10m, 100m);
        if (scenario.HorizonDays is < 1 or > 3660)
            errors.Add($"{label}: the horizon must be between 1 and 3660 days.");
        if (scenario.DayCountBasis is not (360 or 365))
            errors.Add($"{label}: the day-count basis must be 360 or 365.");
        return errors;
    }

    /// <summary>Classifies one baseline position.</summary>
    public static string ClassifyPosition(string symbol, decimal quantity, decimal marketValue, string? positionCurrency, string accountCurrency)
    {
        // Missing first: an option or foreign row without a value is unknown, not worth zero.
        if (marketValue == 0m && quantity != 0m)
            return MarginStressPositionTreatments.Unvalued;
        if (IsOtherCurrency(positionCurrency, accountCurrency))
            return MarginStressPositionTreatments.ForeignCurrencyNotModeled;
        if (IsOccOptionSymbol(symbol))
            return MarginStressPositionTreatments.OptionNotModeled;

        return MarginStressPositionTreatments.Linear;
    }

    private static bool IsOtherCurrency(string? positionCurrency, string accountCurrency)
        => !string.IsNullOrWhiteSpace(positionCurrency)
           && !string.Equals(positionCurrency.Trim(), accountCurrency?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SHA-256 over exactly the baseline fields the model reads, in a fixed order and invariant
    /// format, so equal inputs give equal fingerprints across runs and hosts.
    /// </summary>
    public static string ComputeFingerprint(MarginStressBaselineDto baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        var text = new StringBuilder();
        Append(text, baseline.ProviderId);
        Append(text, baseline.AccountId);
        Append(text, baseline.Currency);
        Append(text, baseline.AsOf.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        Append(text, baseline.MarginRegime);
        Append(text, baseline.ReportedEquity);
        Append(text, baseline.ReportedCash);
        Append(text, baseline.ProviderMarginLoan);
        Append(text, baseline.ProviderMaintenanceMargin);
        Append(text, baseline.ProviderExcessLiquidity);
        foreach (var position in (baseline.Positions ?? [])
                     .OrderBy(static p => p.Symbol, StringComparer.Ordinal)
                     .ThenBy(static p => p.Currency, StringComparer.Ordinal))
        {
            Append(text, position.Symbol);
            Append(text, position.Quantity);
            Append(text, position.MarketValue);
            Append(text, position.Currency);
            Append(text, position.Treatment);
        }

        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <summary>Evaluates one scenario against one account baseline.</summary>
    public static MarginStressAccountResultDto Evaluate(MarginStressBaselineDto baseline, MarginStressScenarioDto scenario)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(scenario);
        var errors = Validate(scenario);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(scenario));

        var warnings = new List<string>();
        var overrides = (scenario.SymbolShocks ?? [])
            .ToDictionary(static s => s.Symbol.Trim(), static s => s.PriceChangePercent, StringComparer.OrdinalIgnoreCase);
        var rates = ResolveRates(baseline.MarginRegime, scenario, warnings);

        decimal linearChange = 0m;
        decimal netLinear = 0m;
        decimal weightedLinear = 0m;
        decimal grossBaseline = 0m;
        decimal grossStressed = 0m;
        decimal longLinearValue = 0m;
        decimal longHeadroomSensitivity = 0m;
        decimal? maintenanceBaseline = rates is null ? null : 0m;
        decimal? maintenanceStressed = rates is null ? null : 0m;
        decimal notModeledValue = 0m;
        var notModeledCount = 0;
        var unvaluedCount = 0;
        var foreignCount = 0;
        var linearCount = 0;
        var positions = new List<MarginStressPositionResultDto>();

        foreach (var position in (baseline.Positions ?? []).OrderBy(static p => p.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            var value = position.MarketValue;
            if (position.Treatment == MarginStressPositionTreatments.Unvalued || value is null)
            {
                unvaluedCount++;
                maintenanceBaseline = null;
                maintenanceStressed = null;
                positions.Add(new MarginStressPositionResultDto(position.Symbol, MarginStressPositionTreatments.Unvalued));
                continue;
            }

            // Retained v1 baselines can classify a foreign option as OptionNotModeled.
            // Check its units before including any value in account-currency arithmetic.
            if (position.Treatment == MarginStressPositionTreatments.ForeignCurrencyNotModeled ||
                IsOtherCurrency(position.Currency, baseline.Currency))
            {
                foreignCount++;
                maintenanceBaseline = null;
                maintenanceStressed = null;
                var reportedValue = string.Equals(position.Currency, "MIXED", StringComparison.OrdinalIgnoreCase) ? null : value;
                positions.Add(new MarginStressPositionResultDto(position.Symbol, MarginStressPositionTreatments.ForeignCurrencyNotModeled, reportedValue));
                continue;
            }

            var rate = rates is null ? (decimal?)null : value.Value < 0m ? rates.Value.Short : rates.Value.Long;
            if (position.Treatment == MarginStressPositionTreatments.Linear)
            {
                linearCount++;
                var change = overrides.TryGetValue(position.Symbol.Trim(), out var symbolChange)
                    ? symbolChange
                    : scenario.EquityPriceChangePercent;
                var stressed = value.Value * (1m + change / 100m);
                var delta = stressed - value.Value;
                linearChange += delta;
                netLinear += value.Value;
                grossBaseline += Math.Abs(value.Value);
                grossStressed += Math.Abs(stressed);
                decimal? positionMaintenance = null;
                if (value.Value > 0m && rate.HasValue)
                {
                    // Headroom this long contributes under the scenario: its value change less its stressed maintenance.
                    longLinearValue += value.Value;
                    longHeadroomSensitivity += delta - stressed * rate.Value;
                }

                if (rate.HasValue)
                {
                    weightedLinear += Math.Abs(value.Value) * rate.Value;
                    maintenanceBaseline += Math.Abs(value.Value) * rate.Value;
                    positionMaintenance = Math.Abs(stressed) * rate.Value;
                    maintenanceStressed += positionMaintenance;
                }

                positions.Add(new MarginStressPositionResultDto(
                    position.Symbol, position.Treatment, value.Value, change,
                    Money(stressed), Money(delta), Money(positionMaintenance)));
            }
            else
            {
                notModeledCount++;
                notModeledValue += value.Value;
                grossBaseline += Math.Abs(value.Value);
                grossStressed += Math.Abs(value.Value);
                decimal? heldMaintenance = rate.HasValue ? Math.Abs(value.Value) * rate.Value : null;
                if (heldMaintenance.HasValue)
                {
                    maintenanceBaseline += heldMaintenance;
                    maintenanceStressed += heldMaintenance;
                }

                positions.Add(new MarginStressPositionResultDto(
                    position.Symbol, position.Treatment, value.Value, null, null, null, Money(heldMaintenance)));
            }
        }

        if (notModeledCount > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"{notModeledCount} option position(s) worth {Money(notModeledValue):0.00} {baseline.Currency} are not revalued and stay at their reported value."));
        }

        if (foreignCount > 0)
        {
            warnings.Add($"{foreignCount} position(s) are reported in another currency; they stay at their reported value, and modeled maintenance, headroom and leverage are unavailable without an FX assumption.");
        }

        if (unvaluedCount > 0)
        {
            warnings.Add($"{unvaluedCount} position(s) have no reported market value; modeled maintenance and headroom are unavailable.");
        }

        var baselineEquity = baseline.ReportedEquity;
        var stressedEquity = baselineEquity + linearChange;
        var headroomBaseline = maintenanceBaseline.HasValue ? baselineEquity - maintenanceBaseline.Value : (decimal?)null;
        var headroomStressed = maintenanceStressed.HasValue ? stressedEquity - maintenanceStressed.Value : (decimal?)null;

        var financing = EvaluateFinancing(baseline, scenario, headroomStressed, warnings);
        var reverse = SolveUniformMove(headroomBaseline, netLinear, weightedLinear, linearCount);
        var cure = SolveCure(headroomStressed, financing, scenario, longLinearValue, longHeadroomSensitivity);
        if (overrides.Count > 0 && linearCount > 0)
            warnings.Add("The reverse-stress move is uniform across linear positions and ignores this scenario's symbol overrides.");
        if (baselineEquity <= 0m)
            warnings.Add("Reported equity is zero or negative; percentage loss and leverage are not meaningful.");

        var coverage = baseline.Positions is null || baseline.Positions.Count == 0
            ? "NoPositions"
            : notModeledCount + unvaluedCount + foreignCount == 0 ? "Complete" : "Partial";

        return new MarginStressAccountResultDto(
            ProviderId: baseline.ProviderId,
            AccountId: baseline.AccountId,
            Currency: baseline.Currency,
            Coverage: coverage,
            BaselineEquity: baselineEquity,
            StressedEquity: Money(stressedEquity)!.Value,
            EquityChange: Money(linearChange)!.Value,
            EquityChangePercent: baselineEquity > 0m ? Percent(linearChange / baselineEquity) : null,
            BaselineGrossLeverage: unvaluedCount + foreignCount == 0 && baselineEquity > 0m ? Ratio(grossBaseline / baselineEquity) : null,
            StressedGrossLeverage: unvaluedCount + foreignCount == 0 && stressedEquity > 0m ? Ratio(grossStressed / stressedEquity) : null,
            BaselineModeledMaintenance: Money(maintenanceBaseline),
            StressedModeledMaintenance: Money(maintenanceStressed),
            BaselineModeledHeadroom: Money(headroomBaseline),
            StressedModeledHeadroom: Money(headroomStressed),
            ModeledBreach: headroomStressed.HasValue ? headroomStressed.Value < 0m : null,
            MarginLoan: financing.Loan,
            HorizonFinancingCostAtBaseRate: Money(financing.BaseCost),
            HorizonFinancingCostAtStressedRate: Money(financing.StressedCost),
            IncrementalFinancingCost: financing.BaseCost.HasValue && financing.StressedCost.HasValue
                ? Money(financing.StressedCost.Value - financing.BaseCost.Value)
                : null,
            StressedHeadroomAfterFinancing: headroomStressed.HasValue && financing.StressedCost.HasValue
                ? Money(headroomStressed.Value - financing.StressedCost.Value)
                : null,
            ReverseStressStatus: reverse.Status,
            UniformPriceChangeToZeroHeadroomPercent: reverse.Change.HasValue ? Percent(reverse.Change.Value) : null,
            MaximumFinancingRatePercentBeforeZeroHeadroom: financing.MaximumRate.HasValue ? Percent(financing.MaximumRate.Value) : null,
            NotModeledMarketValue: Money(notModeledValue)!.Value,
            NotModeledPositionCount: notModeledCount + unvaluedCount + foreignCount,
            Positions: positions,
            Warnings: warnings,
            Cure: cure);
    }

    /// <summary>Totals accounts within each reporting currency; never across currencies.</summary>
    public static IReadOnlyList<MarginStressCurrencyTotalDto> TotalByCurrency(IEnumerable<MarginStressAccountResultDto> accounts)
        => accounts
            .GroupBy(static account => account.Currency?.Trim().ToUpperInvariant() ?? string.Empty, StringComparer.Ordinal)
            .Where(static group => group.Key.Length > 0)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new MarginStressCurrencyTotalDto(
                Currency: group.Key,
                AccountCount: group.Count(),
                CompleteCoverageAccountCount: group.Count(static a => a.Coverage == "Complete"),
                BaselineEquity: group.Sum(static a => a.BaselineEquity),
                StressedEquity: group.Sum(static a => a.StressedEquity),
                EquityChange: group.Sum(static a => a.EquityChange),
                ModeledBreachCount: group.Count(static a => a.ModeledBreach == true),
                HeadroomUnavailableCount: group.Count(static a => a.StressedModeledHeadroom is null)))
            .ToArray();

    internal static bool IsOccOptionSymbol(string? symbol)
        => !string.IsNullOrWhiteSpace(symbol) && OccOptionSymbol().IsMatch(symbol.Trim());

    private static (decimal Long, decimal Short)? ResolveRates(string regime, MarginStressScenarioDto scenario, List<string> warnings)
    {
        (decimal Long, decimal Short)? defaults = regime switch
        {
            "Cash" => (0m, 0m),
            "PortfolioMargin" => (0.12m, 0.12m),
            "RegulationT" => (0.25m, 1.30m),
            _ => null
        };
        var longRate = scenario.LongMaintenanceRatePercent / 100m ?? defaults?.Long;
        var shortRate = scenario.ShortMaintenanceRatePercent / 100m ?? defaults?.Short;
        if (longRate is null || shortRate is null)
        {
            warnings.Add($"Margin regime '{regime}' has no default maintenance rates; supply long and short rates to model headroom.");
            return null;
        }

        return (longRate.Value, shortRate.Value);
    }

    private static FinancingOutcome EvaluateFinancing(
        MarginStressBaselineDto baseline,
        MarginStressScenarioDto scenario,
        decimal? headroomStressed,
        List<string> warnings)
    {
        if (baseline.ProviderMarginLoan is not { } reportedLoan)
        {
            if (scenario.BaseFinancingRatePercent.HasValue || scenario.StressedFinancingRatePercent.HasValue)
                warnings.Add("The provider did not report a margin loan; financing cost is unavailable rather than zero.");
            return new FinancingOutcome(null, null, null, null);
        }

        var loan = Math.Abs(reportedLoan);
        var yearFraction = (decimal)scenario.HorizonDays / scenario.DayCountBasis;
        decimal? baseCost = scenario.BaseFinancingRatePercent is { } baseRate ? loan * baseRate / 100m * yearFraction : null;
        decimal? stressedCost = scenario.StressedFinancingRatePercent is { } stressedRate ? loan * stressedRate / 100m * yearFraction : null;
        decimal? maximumRate = null;
        if (loan > 0m && headroomStressed is { } headroom)
        {
            if (headroom >= 0m)
                maximumRate = headroom / (loan * yearFraction);
            else
                warnings.Add("Stressed modeled headroom is already below zero before any financing cost.");
        }

        return new FinancingOutcome(loan, baseCost, stressedCost, maximumRate);
    }

    /// <summary>
    /// Smallest hypothetical deposit and pro-rata long reduction at which the scenario's basis
    /// headroom is zero. Both are exact within the linear model; see <see cref="Methodology"/>.
    /// </summary>
    internal static MarginStressCureDto SolveCure(
        decimal? headroomStressed,
        FinancingOutcome financing,
        MarginStressScenarioDto scenario,
        decimal longValue,
        decimal longSensitivity)
    {
        if (headroomStressed is not { } h)
            return new MarginStressCureDto("Unavailable", LongReductionStatus: "Unavailable");

        // Financing joins the basis only when its cost is known; otherwise it is left out, and said so.
        var withFinancing = financing.Loan is > 0m && financing.StressedCost.HasValue;
        var loan = withFinancing ? financing.Loan!.Value : 0m;
        var f = withFinancing ? scenario.StressedFinancingRatePercent!.Value / 100m * scenario.HorizonDays / scenario.DayCountBasis : 0m;
        var basis = withFinancing ? "AfterFinancing" : "BeforeFinancing";
        var basisHeadroom = h - loan * f;
        if (basisHeadroom >= 0m)
            return new MarginStressCureDto(basis, 0m, 0m, "NoDeficit", 0m, 0m);

        // Deposit D: H + D - max(L - D, 0) f = 0.
        // While the loan is outstanding the piece has slope 1 + f; once repaid it has slope 1. Each
        // piece is solved on its own, so a factor at or below -1 still reaches the repaid piece.
        decimal? deposit = null;
        if (!withFinancing)
        {
            deposit = -h;
        }
        else
        {
            if (1m + f > 0m)
            {
                var onLoan = (loan * f - h) / (1m + f);
                if (onLoan <= loan)
                    deposit = onLoan;
            }

            if (deposit is null && -h >= loan)
                deposit = -h;
        }

        // Fraction k of longs: H - k G - max(L - k V, 0) f = 0.
        string status;
        decimal? fraction = null;
        if (longValue <= 0m)
        {
            status = "NoLinearLongs";
        }
        else
        {
            decimal? solved = null;
            var slopeWhileLoan = longValue * f - longSensitivity;
            if (withFinancing && slopeWhileLoan > 0m)
            {
                var k = (loan * f - h) / slopeWhileLoan;
                if (k >= 0m && k * longValue <= loan)
                    solved = k;
            }

            if (solved is null && longSensitivity < 0m)
            {
                var k = h / longSensitivity;
                if (k >= 0m && (!withFinancing || k * longValue >= loan))
                    solved = k;
            }

            if (solved is null)
                status = "ReductionDoesNotHelp";
            else if (solved.Value > 1m)
                status = "ExceedsLongHoldings";
            else
            {
                status = "Solved";
                fraction = solved;
            }
        }

        // Cure amounts round toward curing: applying the reported deposit or percentage must close the
        // deficit, and the sale value is the value of exactly that reported percentage.
        var percent = fraction.HasValue ? CeilingTo(fraction.Value * 100m, PercentDecimals) : (decimal?)null;

        // Rounding up can cross the point where the loan is fully repaid. Beyond it, selling longs only
        // lowers headroom when the scenario makes longs add headroom, so check the reported percentage
        // against both pieces and never report a sale that does not cure.
        if (percent is { } reported)
        {
            var k = reported / 100m;
            if (h - k * longSensitivity - Math.Max(loan - k * longValue, 0m) * f < 0m)
            {
                status = "PrecisionUnrepresentable";
                percent = null;
            }
        }
        return new MarginStressCureDto(
            Basis: basis,
            HeadroomDeficit: Money(-basisHeadroom),
            CashDepositToRestoreHeadroom: deposit.HasValue ? CeilingTo(deposit.Value, MoneyDecimals) : null,
            LongReductionStatus: status,
            ProRataLongReductionPercent: percent,
            LongValueToSell: percent.HasValue ? CeilingTo(percent.Value / 100m * longValue, MoneyDecimals) : null);
    }

    private static decimal CeilingTo(decimal value, int decimals)
    {
        var scale = decimals switch { 2 => 100m, 6 => 1_000_000m, _ => throw new ArgumentOutOfRangeException(nameof(decimals)) };
        return Math.Ceiling(value * scale) / scale;
    }

    private static ReverseOutcome SolveUniformMove(decimal? headroomBaseline, decimal netLinear, decimal weightedLinear, int linearCount)
    {
        if (headroomBaseline is not { } h0)
            return new ReverseOutcome("HeadroomUnavailable", null);
        if (h0 < 0m)
            return new ReverseOutcome("AlreadyBelowModeledMaintenance", null);
        if (linearCount == 0)
            return new ReverseOutcome("NoLinearExposure", null);
        if (h0 == 0m)
            return new ReverseOutcome("AtModeledMaintenance", 0m);

        var slope = netLinear - weightedLinear;
        if (slope == 0m)
            return new ReverseOutcome("NoBreachFromUniformMove", null);

        var move = -h0 / slope;
        if (move <= -1m)
            return new ReverseOutcome("NoBreachBeforePricesReachZero", null);
        return new ReverseOutcome(move < 0m ? "BreachOnUniformFall" : "BreachOnUniformRise", move);
    }

    private static void ValidatePriceChange(List<string> errors, string label, string what, decimal value)
    {
        if (value <= -100m)
            errors.Add($"{label}: the {what} must be greater than -100% (a price cannot fall below zero).");
        else if (value > 1000m)
            errors.Add($"{label}: the {what} must not exceed +1000%.");
    }

    private static void ValidateRate(List<string> errors, string label, string what, decimal? value, decimal minimum, decimal maximum)
    {
        if (value is { } rate && (rate < minimum || rate > maximum))
            errors.Add($"{label}: the {what} must be between {minimum.ToString(CultureInfo.InvariantCulture)}% and {maximum.ToString(CultureInfo.InvariantCulture)}%.");
    }

    private static decimal? Money(decimal? value)
        => value.HasValue ? Math.Round(value.Value, MoneyDecimals, MidpointRounding.AwayFromZero) : null;

    private static decimal Percent(decimal fraction)
        => Math.Round(fraction * 100m, PercentDecimals, MidpointRounding.AwayFromZero);

    private static decimal Ratio(decimal value)
        => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static void Append(StringBuilder text, string? value)
        => text.Append(value ?? "∅").Append('\u001f');

    private static void Append(StringBuilder text, decimal? value)
        // Dividing by 1.000...0 drops trailing zeros, so 100 and 100.00 fingerprint the same.
        => Append(text, (value / 1.0000000000000000000000000000m)?.ToString(CultureInfo.InvariantCulture));

    // OCC option symbol: 1-6 character root (optionally space-padded), yymmdd, C or P, 8-digit strike.
    [GeneratedRegex(@"^[A-Z0-9.]{1,6}\s*\d{6}[CP]\d{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex OccOptionSymbol();

    internal sealed record FinancingOutcome(decimal? Loan, decimal? BaseCost, decimal? StressedCost, decimal? MaximumRate);

    private sealed record ReverseOutcome(string Status, decimal? Change);
}
