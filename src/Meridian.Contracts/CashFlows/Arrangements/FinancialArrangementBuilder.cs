using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Turns a template-bounded <see cref="FinancialArrangementDefinition"/> into the shared
/// <see cref="ContractualCashFlowContract"/> and calculates it with
/// <see cref="ContractualCashFlowEngine"/>. The builder owns only what the engine does not: explicit
/// rate units, template combination rules, fee obligations and the capability statement. Interest,
/// principal, schedules, calendars, fixings and curves stay with the engine. Pure: no I/O, no clock,
/// no persistence, no ledger or execution effects.
/// </summary>
public static class FinancialArrangementBuilder
{
    /// <summary>The single stream identity every builder contract uses.</summary>
    public const string StreamId = "main";

    private const int MaxRows = 1200;

    public static string Hash(FinancialArrangementDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(definition, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition));
    }

    /// <summary>A rate-like value in its declared unit as a fraction; null when no unit is declared.</summary>
    public static decimal? ToFraction(decimal? value, ArrangementRateUnit? unit) => value is not { } v || unit is not { } u
        ? null
        : u switch
        {
            ArrangementRateUnit.Fraction => v,
            ArrangementRateUnit.Percent => v / 100m,
            ArrangementRateUnit.BasisPoints => v / 10000m,
            _ => null
        };

    /// <summary>Component and relationship validation. Errors and unsupported combinations block calculation.</summary>
    public static IReadOnlyList<ArrangementDiagnostic> Validate(FinancialArrangementDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var d = definition;
        var issues = new List<ArrangementDiagnostic>();
        void Add(string code, ArrangementDiagnosticSeverity severity, string field, string message) => issues.Add(new(code, severity, field, message));
        void Error(string code, string field, string message) => Add(code, ArrangementDiagnosticSeverity.Error, field, message);
        void Unsupported(string code, string field, string message) => Add(code, ArrangementDiagnosticSeverity.Unsupported, field, message);

        if (d.SchemaVersion != FinancialArrangementVersions.Schema)
            Error("SchemaVersionUnsupported", "schemaVersion", $"Only arrangement schema version {FinancialArrangementVersions.Schema} is supported.");
        var template = FinancialArrangementTemplates.Find(d.TemplateId);
        if (template is null)
        {
            Error("TemplateUnknown", "templateId", "Choose one of the supported arrangement templates.");
            return issues;
        }
        if (d.Repayment is null)
        {
            Error("RepaymentRequired", "repayment", "A repayment structure is required.");
            return issues;
        }
        if (d.Currency is not { Length: 3 } || !d.Currency.All(char.IsAsciiLetter))
            Error("CurrencyRequired", "currency", "A three-letter currency code is required.");
        if (d.StartDate == default || d.MaturityDate == default || d.StartDate >= d.MaturityDate)
            Error("DateRangeInvalid", "maturityDate", "Maturity must fall after the start date.");
        else if (d.MaturityDate.DayNumber - d.StartDate.DayNumber > 36600)
            Error("TermTooLong", "maturityDate", "Terms longer than 100 years are not supported.");
        if (d.Principal <= 0)
            Error("PrincipalInvalid", "principal", "Principal must be positive.");
        if (d.PaymentMonths is < 0 or > 1200)
            Error("PaymentFrequencyInvalid", "paymentMonths", "Payment cadence must be between 0 (single period) and 1200 months.");
        if (!Enum.IsDefined(d.DayCount) || d.DayCount == DayCountConvention.Unknown)
            Error("DayCountRequired", "dayCount", "An explicit day-count convention is required; no default is assumed.");
        if (!Enum.IsDefined(d.Perspective))
            Error("PerspectiveInvalid", "perspective", "Perspective must be Lender or Borrower.");

        var anyRate = d.FixedRate is not null || d.Floating is not null || d.RateRevisions is { Count: > 0 }
            || (d.Fees ?? []).Any(f => f is not null && f.Basis != ArrangementFeeBasis.FixedAmount)
            || d.Prepayment?.FeeRate is not null;
        if (anyRate && d.RateUnit is null)
            Error("RateUnitRequired", "rateUnit", "State whether rates are a Fraction, Percent or BasisPoints; a bare number is not interpreted.");
        else if (d.RateUnit is { } unit && !Enum.IsDefined(unit))
            Error("RateUnitRequired", "rateUnit", "Unknown rate unit.");
        void CheckRate(decimal? raw, string field, bool allowNegative)
        {
            if (ToFraction(raw, d.RateUnit) is not { } fraction)
                return;
            if (fraction is > 1m or < -1m)
                Error("RateOutOfRange", field, $"{raw} {d.RateUnit} is {fraction:P2}; check the rate unit.");
            else if (fraction < 0 && !allowNegative)
                Error("RateNegative", field, "This value cannot be negative.");
            else if (fraction < 0)
                Add("NegativeRate", ArrangementDiagnosticSeverity.Warning, field, "A negative rate is calculated as stated.");
        }

        if (!template.FloatingRate)
        {
            if (d.Floating is not null)
                Error("ComponentNotAllowed", "floating", "Floating-rate terms are not part of this fixed-rate template.");
            if (d.FixedRate is null)
                Error("FixedRateRequired", "fixedRate", "A fixed contractual rate is required; zero is never assumed.");
            CheckRate(d.FixedRate, "fixedRate", allowNegative: true);
        }
        else
        {
            if (d.FixedRate is not null)
                Error("ComponentNotAllowed", "fixedRate", "A fixed rate is not part of the floating-rate template.");
            if (d.Floating is not { } f)
                Error("FloatingTermsRequired", "floating", "A reference index and spread are required.");
            else
            {
                if (string.IsNullOrWhiteSpace(f.IndexName))
                    Error("IndexRequired", "floating.indexName", "Name the reference rate index.");
                if (!Enum.IsDefined(f.FloorCapBasis))
                    Error("FloorCapBasisInvalid", "floating.floorCapBasis", "Unknown floor/cap basis.");
                CheckRate(f.Spread, "floating.spread", allowNegative: true);
                CheckRate(f.Floor, "floating.floor", allowNegative: true);
                CheckRate(f.Cap, "floating.cap", allowNegative: true);
                if (f.Floor is { } floor && f.Cap is { } cap && floor > cap)
                    Error("FloorAboveCap", "floating.floor", "The floor exceeds the cap.");
                var fixings = f.Fixings ?? [];
                if (fixings.Count > MaxRows)
                    Error("TooManyRows", "floating.fixings", $"At most {MaxRows} fixings are supported.");
                foreach (var fixing in fixings)
                {
                    if (fixing is null)
                    { Error("FixingInvalid", "floating.fixings", "A fixing row is empty."); continue; }
                    if (string.IsNullOrWhiteSpace(fixing.Source))
                        Error("FixingProvenanceRequired", "floating.fixings", $"The {fixing.ResetDate:yyyy-MM-dd} fixing needs its source.");
                    if (fixing.ResetDate < d.StartDate || fixing.ResetDate >= d.MaturityDate)
                        Error("FixingOutsideTerm", "floating.fixings", $"The {fixing.ResetDate:yyyy-MM-dd} fixing is outside the accrual term.");
                    CheckRate(fixing.Rate, "floating.fixings", allowNegative: true);
                }
                if (fixings.Where(x => x is not null).Select(x => x.ResetDate).Distinct().Count() != fixings.Count(x => x is not null))
                    Error("FixingDuplicate", "floating.fixings", "Each reset date may carry one fixing.");
                var steps = f.SpreadSteps;
                if (steps is { Count: 0 })
                    Error("SpreadStepsEmpty", "floating.spreadSteps", "Omit spread steps rather than sending an empty list.");
                else if (steps is { Count: > MaxRows })
                    Error("TooManyRows", "floating.spreadSteps", $"At most {MaxRows} spread steps are supported.");
                foreach (var step in steps ?? [])
                {
                    if (step is null)
                    { Error("SpreadStepInvalid", "floating.spreadSteps", "A spread step row is empty."); continue; }
                    if (step.EffectiveDate <= d.StartDate || step.EffectiveDate >= d.MaturityDate)
                        Error("SpreadStepOutsideTerm", "floating.spreadSteps", $"The {step.EffectiveDate:yyyy-MM-dd} spread step must take effect strictly inside the term.");
                    if (string.IsNullOrWhiteSpace(step.Reason))
                        Error("SpreadStepReasonRequired", "floating.spreadSteps", "Each spread step records the clause or reason it comes from.");
                    CheckRate(step.Spread, "floating.spreadSteps", allowNegative: true);
                }
                if (steps is not null && steps.Where(x => x is not null).Select(x => x.EffectiveDate).Distinct().Count() != steps.Count(x => x is not null))
                    Error("SpreadStepDuplicate", "floating.spreadSteps", "Two spread steps cannot take effect on the same date.");
            }
            if (d.RateRevisions is { Count: > 0 })
                Unsupported("RateRevisionUnsupportedForFloating", "rateRevisions", "Rate revisions apply to fixed-rate templates; amend a floating arrangement's spread as a new definition.");
        }

        var revisions = d.RateRevisions ?? [];
        foreach (var revision in revisions)
        {
            if (revision is null)
            { Error("RevisionInvalid", "rateRevisions", "A revision row is empty."); continue; }
            if (revision.EffectiveDate <= d.StartDate || revision.EffectiveDate >= d.MaturityDate)
                Error("RevisionOutsideTerm", "rateRevisions", $"The {revision.EffectiveDate:yyyy-MM-dd} revision must take effect strictly inside the term.");
            if (string.IsNullOrWhiteSpace(revision.Reason))
                Error("RevisionReasonRequired", "rateRevisions", "Each revision records its reason.");
            CheckRate(revision.Rate, "rateRevisions", allowNegative: true);
        }
        if (revisions.Where(r => r is not null).Select(r => r.EffectiveDate).Distinct().Count() != revisions.Count(r => r is not null))
            Error("RevisionDuplicate", "rateRevisions", "Two revisions cannot take effect on the same date.");

        var repayment = d.Repayment;
        if (!Enum.IsDefined(repayment.Kind) || !template.Repayments.Contains(repayment.Kind))
            Unsupported("RepaymentNotSupportedByTemplate", "repayment.kind", $"{repayment.Kind} repayment is not part of the {template.Title} template.");
        if (repayment.Kind != ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal && repayment.InterestOnlyPeriods is not null)
            Error("ComponentNotAllowed", "repayment.interestOnlyPeriods", "Interest-only periods apply only to the interest-only-then-amortizing structure.");
        if (repayment.Kind != ArrangementRepaymentKind.ExplicitSchedule && repayment.Schedule is { Count: > 0 })
            Error("ComponentNotAllowed", "repayment.schedule", "An explicit principal schedule applies only to explicit-schedule repayment.");
        if (repayment.Kind == ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal && repayment.InterestOnlyPeriods is not > 0)
            Error("InterestOnlyPeriodsRequired", "repayment.interestOnlyPeriods", "State how many leading periods are interest only (at least one).");
        if (repayment.Kind == ArrangementRepaymentKind.ExplicitSchedule)
        {
            var rows = repayment.Schedule ?? [];
            if (rows.Count == 0)
                Error("PrincipalScheduleRequired", "repayment.schedule", "List the scheduled principal repayments.");
            else if (rows.Count > MaxRows)
                Error("TooManyRows", "repayment.schedule", $"At most {MaxRows} repayments are supported.");
            else if (rows.Any(r => r is null || r.Amount <= 0 || r.PaymentDate <= d.StartDate || r.PaymentDate > d.MaturityDate))
                Error("PrincipalScheduleOutOfTerm", "repayment.schedule", "Each repayment must be positive and fall after the start date and on or before maturity.");
            else if (rows.Select(r => r.PaymentDate).Distinct().Count() != rows.Count)
                Error("PrincipalScheduleDuplicate", "repayment.schedule", "Each repayment date may appear once.");
            else if (d.Principal > 0 && d.DelayedDraw is null)
            {
                var total = rows.Sum(r => r.Amount);
                if (total > d.Principal)
                    Error("PrincipalScheduleExceedsPrincipal", "repayment.schedule",
                        $"Scheduled repayments total {total:N2} but the principal is {d.Principal:N2}; a non-revolving arrangement cannot repay more than it lent.");
                else if (total < d.Principal)
                    Add("BalloonAtMaturity", ArrangementDiagnosticSeverity.Info, "repayment.schedule",
                        $"The unscheduled {d.Principal - total:N2} is repaid as a balloon at maturity.");
            }
        }

        var fees = d.Fees ?? [];
        if (HasOpeningBalanceFee(d) && (d.FixedRate < 0 || revisions.Any(r => r?.Rate < 0)))
            Unsupported("FeeWithNegativeCouponUnsupported", "fees", "Annual opening-balance fee comparison requires nonnegative fixed and revised coupon rates.");
        if (fees.Count > 50)
            Error("TooManyRows", "fees", "At most 50 fees are supported.");
        foreach (var fee in fees)
        {
            if (fee is null)
            { Error("FeeInvalid", "fees", "A fee row is empty."); continue; }
            if (string.IsNullOrWhiteSpace(fee.FeeId))
                Error("FeeIdRequired", "fees", "Each fee needs an identifier.");
            if (!Enum.IsDefined(fee.Kind) || !Enum.IsDefined(fee.Basis))
                Error("FeeInvalid", "fees", "Unknown fee kind or basis.");
            else if (fee.Kind == ArrangementFeeKind.Commitment && !template.CalculableFees.Contains(fee.Kind))
                Unsupported("CommitmentFeeUnsupported", "fees", "A commitment fee depends on undrawn balances, which this template does not carry. Use a delayed-draw template, whose stated draws determine them.");
            else if (!template.CalculableFees.Contains(fee.Kind))
                Unsupported("FeeNotSupportedByTemplate", "fees", $"{fee.Kind} fees are not part of this template.");
            if ((fee.Kind == ArrangementFeeKind.AnnualOpeningBalance) != (fee.Basis == ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods))
                Error("FeeAccrualBasisInvalid", "fees", "An annual opening-principal fee requires the annual rate basis using the loan accrual periods, day count and payment dates.");
            if (fee.Amount < 0)
                Error("FeeNegative", "fees", "A fee amount cannot be negative.");
            FinancialArrangementDelayedDraw.ValidateFeeBasis(d, fee, issues);
            if (fee.Basis != ArrangementFeeBasis.FixedAmount)
                CheckRate(fee.Amount, "fees", allowNegative: false);
        }
        if (fees.Where(f => f is not null).Select(f => f.FeeId).Distinct(StringComparer.Ordinal).Count() != fees.Count(f => f is not null))
            Error("FeeIdDuplicate", "fees", "Fee identifiers must be unique.");

        var calls = d.Calls ?? [];
        if (calls.Count > 0 && !template.AllowsCalls)
            Unsupported("CallsNotSupportedByTemplate", "calls", "Call provisions are part of the fixed-rate bullet template only.");
        foreach (var call in calls)
        {
            if (call is null)
            { Error("CallInvalid", "calls", "A call row is empty."); continue; }
            if (call.FirstCallDate <= d.StartDate || call.FirstCallDate >= d.MaturityDate)
                Error("CallOutsideTerm", "calls", "A call date must fall strictly between the start date and maturity.");
            if (call.CleanPricePercentOfPar <= 0)
                Error("CallPriceInvalid", "calls", "A call price (percent of par) must be positive.");
        }
        if (calls.Where(c => c is not null).Select(c => c.FirstCallDate).Distinct().Count() != calls.Count(c => c is not null))
            Error("CallDuplicate", "calls", "Two call provisions cannot start on the same date.");

        var puts = d.Puts ?? [];
        if (puts.Count > 0 && !template.AllowsPuts)
            Unsupported("PutsNotSupportedByTemplate", "puts", $"Holder put provisions are not part of the {template.Title} template.");
        if (puts.Count > 50)
            Error("TooManyRows", "puts", "At most 50 put provisions are supported.");
        foreach (var put in puts)
        {
            if (put is null)
            { Error("PutInvalid", "puts", "A put row is empty."); continue; }
            if (put.FirstPutDate <= d.StartDate || put.FirstPutDate >= d.MaturityDate)
                Error("PutOutsideTerm", "puts", "A put date must fall strictly between the start date and maturity.");
            if (put.CleanPricePercentOfPar <= 0)
                Error("PutPriceInvalid", "puts", "A put price (percent of par) must be positive.");
        }
        if (puts.Where(p => p is not null).Select(p => p.FirstPutDate).Distinct().Count() != puts.Count(p => p is not null))
            Error("PutDuplicate", "puts", "Two put provisions cannot start on the same date.");

        if (d.Prepayment is { } prepayment)
        {
            if (!template.AllowsPrepayment)
                Unsupported("PrepaymentNotSupportedByTemplate", "prepayment", $"A voluntary prepayment right is not part of the {template.Title} template.");
            if (prepayment.FeeRate is null && !string.IsNullOrWhiteSpace(prepayment.FeeId))
                Error("PrepaymentFeeRateRequired", "prepayment.feeRate", "A prepayment fee identifier needs its fee rate; omit both when no early-repayment fee is charged.");
            CheckRate(prepayment.FeeRate, "prepayment.feeRate", allowNegative: false);
            if (prepayment.FeeRate is not null && fees.Any(f => f is not null && string.Equals(f.FeeId, prepayment.EffectiveFeeId, StringComparison.Ordinal)))
                Error("FeeIdDuplicate", "prepayment.feeId", $"The prepayment fee identifier {prepayment.EffectiveFeeId} is already used by another fee.");
        }
        FinancialArrangementCapitalizedInterest.Validate(d, template, issues);
        FinancialArrangementDelayedDraw.Validate(d, template, issues);
        FinancialArrangementDatedTerms.Validate(d, issues);
        return issues;
    }

    /// <summary>
    /// Validates and maps the definition to the shared engine contract. Returns no contract when any
    /// error or unsupported combination is present.
    /// </summary>
    public static (ContractualCashFlowContract? Contract, IReadOnlyList<ArrangementDiagnostic> Diagnostics) Build(
        FinancialArrangementDefinition definition, IBusinessDayCalendarSource? calendars = null)
    {
        var built = BuildEngineContract(definition, calendars);
        if (built.Contract is null || !HasOpeningBalanceFee(definition))
            return built;
        return (null, [.. built.Diagnostics, new("ArrangementFeeOverrideUnsupported", ArrangementDiagnosticSeverity.Unsupported,
            "fees", "Use the arrangement preview to include annual opening-principal fees. A standalone engine contract cannot carry them.")]);
    }

    internal static bool HasOpeningBalanceFee(FinancialArrangementDefinition definition)
        => definition.Fees?.Any(f => f?.Kind == ArrangementFeeKind.AnnualOpeningBalance) == true;

    /// <summary>The engine contract before the standalone-export gate; arrangement-layer callers only.</summary>
    internal static (ContractualCashFlowContract? Contract, IReadOnlyList<ArrangementDiagnostic> Diagnostics) BuildEngineContract(
        FinancialArrangementDefinition definition, IBusinessDayCalendarSource? calendars)
    {
        var diagnostics = Validate(definition).ToList();
        if (Blocking(diagnostics))
            return (null, diagnostics);
        var d = definition;
        var unit = d.RateUnit;
        var amortization = d.Repayment.Kind switch
        {
            ArrangementRepaymentKind.Bullet => CashFlowAmortization.Bullet,
            ArrangementRepaymentKind.EqualPrincipal => CashFlowAmortization.EqualPrincipal,
            ArrangementRepaymentKind.LevelPayment => CashFlowAmortization.LevelPayment,
            _ => CashFlowAmortization.ExplicitPrincipal
        };
        var stream = new ContractualCashFlowStream(
            StreamId, FinancialArrangementDelayedDraw.InitialPrincipal(d), d.PaymentMonths, d.DayCount,
            FixedRate: ToFraction(d.FixedRate, unit),
            Direction: d.Perspective == ArrangementPerspective.Borrower ? CashFlowLegDirection.Pay : CashFlowLegDirection.Receive,
            ExchangesPrincipal: true,
            Conventions: d.Conventions,
            PrincipalSchedule: d.Repayment.Kind == ArrangementRepaymentKind.ExplicitSchedule
                ? d.Repayment.Schedule!.OrderBy(r => r.PaymentDate).ToArray()
                : null,
            RateSteps: d.RateRevisions is { Count: > 0 } revisions
                ? revisions.OrderBy(r => r.EffectiveDate).Select(r => new StructuredStepCouponEntry(r.EffectiveDate, ToFraction(r.Rate, unit)!.Value)).ToArray()
                : null,
            IndexName: d.Floating?.IndexName.Trim(),
            SpreadBps: d.Floating is { } floating ? ToFraction(floating.Spread, unit)!.Value * 10000m : 0m,
            Resets: d.Floating?.Fixings is { Count: > 0 } fixings
                ? fixings.OrderBy(x => x.ResetDate).Select(x => new StructuredCashFlowResetFixing(x.ResetDate, ToFraction(x.Rate, unit))).ToArray()
                : null,
            // The stated basis decides which engine bound carries the floor and cap; never both.
            Floor: d.Floating?.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate ? null : ToFraction(d.Floating?.Floor, unit),
            Cap: d.Floating?.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate ? null : ToFraction(d.Floating?.Cap, unit),
            PikFraction: FinancialArrangementCapitalizedInterest.Fraction(d),
            Amortization: amortization,
            // The right and its fee are engine terms; with no selected prepayment neither changes cash.
            PrepaymentAllowed: d.Prepayment is not null,
            PrepaymentPenaltyRate: ToFraction(d.Prepayment?.FeeRate, unit) ?? 0m,
            ReferenceFloor: d.Floating?.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate ? ToFraction(d.Floating.Floor, unit) : null,
            ReferenceCap: d.Floating?.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate ? ToFraction(d.Floating.Cap, unit) : null,
            SpreadSteps: d.Floating?.SpreadSteps is { Count: > 0 } spreadSteps
                ? spreadSteps.OrderBy(x => x.EffectiveDate).Select(x => new ContractualSpreadStep(x.EffectiveDate, ToFraction(x.Spread, unit)!.Value * 10000m)).ToArray()
                : null)
        {
            Advances = FinancialArrangementDelayedDraw.LaterAdvances(d),
            BoundSteps = d.Floating?.BoundSteps?.OrderBy(s => s.EffectiveDate).Select(s => d.Floating.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate
                ? new ContractualBoundStep(s.EffectiveDate, null, null, ToFraction(s.Floor, unit), ToFraction(s.Cap, unit))
                : new ContractualBoundStep(s.EffectiveDate, ToFraction(s.Floor, unit), ToFraction(s.Cap, unit), null, null)).ToArray()
        };
        var exerciseEntries = (d.Calls ?? []).OrderBy(c => c.FirstCallDate).Select(c => new ContractualExerciseEntry(CashFlowExerciseSide.Call, c.FirstCallDate, null,
                CashFlowExerciseStyle.Bermudan, c.CleanPricePercentOfPar, StreamId))
            // Holder puts map onto the engine's existing Put side with the same Bermudan coupon-date grid.
            .Concat((d.Puts ?? []).OrderBy(p => p.FirstPutDate).Select(p => new ContractualExerciseEntry(CashFlowExerciseSide.Put, p.FirstPutDate, null,
                CashFlowExerciseStyle.Bermudan, p.CleanPricePercentOfPar, StreamId)))
            .ToArray();
        var contract = new ContractualCashFlowContract(d.StartDate, d.MaturityDate, d.Currency.ToUpperInvariant(), [stream],
            exerciseEntries.Length > 0 ? exerciseEntries : null);
        try
        {
            if (d.Repayment.Kind == ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal)
            {
                // Repayment dates come from the engine's own schedule kernel, never a parallel generator.
                var dates = ContractualCashFlowEngine.PaymentDates(contract, stream, calendars);
                var interestOnly = d.Repayment.InterestOnlyPeriods!.Value;
                if (interestOnly >= dates.Count)
                {
                    diagnostics.Add(new("InterestOnlyPeriodsExceedTerm", ArrangementDiagnosticSeverity.Error, "repayment.interestOnlyPeriods",
                        $"The schedule has {dates.Count} payment periods; at least one must remain for repayment."));
                    return (null, diagnostics);
                }
                if (FinancialArrangementDelayedDraw.RepaymentStartIssue(d, dates, interestOnly) is { } startIssue)
                {
                    diagnostics.Add(startIssue);
                    return (null, diagnostics);
                }
                var amortizing = dates.Count - interestOnly;
                // What is repaid is what was advanced: the principal, or the total drawn of a commitment.
                var advanced = FinancialArrangementDelayedDraw.TotalAdvanced(d);
                var regular = decimal.Round(advanced / amortizing, CurrencyMinorUnits.GetPrecision(d.Currency), MidpointRounding.AwayFromZero);
                var schedule = dates.Skip(interestOnly)
                    .Select((date, i) => new StructuredPrincipalScheduleEntry(date, i == amortizing - 1 ? advanced - regular * (amortizing - 1) : regular))
                    .ToArray();
                if (schedule[^1].Amount < 0)
                {
                    diagnostics.Add(new("PrincipalScheduleExceedsPrincipal", ArrangementDiagnosticSeverity.Error, "repayment", "Rounded repayments exceed the principal."));
                    return (null, diagnostics);
                }
                stream = stream with { PrincipalSchedule = schedule };
                contract = contract with { Streams = [stream] };
            }
            ContractualCashFlowEngine.Validate(contract, new ContractualCashFlowRequest(d.StartDate, Midnight(d.StartDate)));
            ContractualCashFlowEngine.ValidateScheduleShape(contract, stream);
            if (stream.SpreadSteps is { Count: > 0 } engineSteps)
            {
                // Period-boundary election: a step changes the spread from an accrual start, so no
                // period is split between two spreads without a stated split-accrual method.
                var starts = ContractualCashFlowEngine.AccrualPeriods(contract, stream, calendars).Select(p => p.AccrualStart).ToHashSet();
                var offBoundary = engineSteps.Where(x => !starts.Contains(x.EffectiveDate)).ToArray();
                if (offBoundary.Length > 0)
                {
                    diagnostics.Add(new("SpreadStepNotOnAccrualStart", ArrangementDiagnosticSeverity.Error, "floating.spreadSteps",
                        $"Spread steps must take effect on an accrual period start; {string.Join(", ", offBoundary.Select(x => x.EffectiveDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))} fall inside a period. Accrual starts: {string.Join(", ", starts.Order().Select(x => x.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))}."));
                    return (null, diagnostics);
                }
            }
            if (FinancialArrangementDatedTerms.BoundaryIssue(d, () => ContractualCashFlowEngine.AccrualPeriods(contract, stream, calendars).Select(p => p.AccrualStart).ToHashSet()) is { } boundary)
            {
                diagnostics.Add(boundary);
                return (null, diagnostics);
            }
        }
        catch (ArgumentException ex)
        {
            diagnostics.Add(new("ScheduleRejected", ArrangementDiagnosticSeverity.Error, "conventions", ex.Message));
            return (null, diagnostics);
        }
        return (contract, diagnostics);
    }

    /// <summary>
    /// Builds and calculates a hypothetical arrangement. Lines before the as-of date are excluded,
    /// exactly as the engine excludes them; a blocked calculation returns no lines at all.
    /// </summary>
    public static FinancialArrangementPreview Preview(FinancialArrangementPreviewRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        try
        {
            return CalculatePreview(request, calendars, curves, exercises: null);
        }
        catch (OverflowException) when (HasOpeningBalanceFee(request.Definition) || FinancialArrangementEventFees.HasEventFee(request.Definition))
        {
            var definition = request.Definition;
            var asOfDate = request.AsOfDate ?? definition.StartDate;
            ArrangementDiagnostic[] issues = [new("FeeNumericRangeExceeded", ArrangementDiagnosticSeverity.Error,
                "fees", "The requested arrangement exceeds the supported decimal range.")];
            return new(definition, Hash(definition), asOfDate, issues, Capabilities(definition, issues, null, null),
                [], null, null, null, Assumptions(definition, asOfDate, request));
        }
    }

    /// <summary>
    /// The shared calculation. <paramref name="exercises"/> carries hypothetical call selections for a
    /// call scenario only, and <paramref name="prepayments"/> hypothetical dated prepayments for a
    /// prepayment scenario only; the ordinary preview passes neither, so neither is ever assumed.
    /// </summary>
    internal static FinancialArrangementPreview CalculatePreview(FinancialArrangementPreviewRequest request,
        IBusinessDayCalendarSource? calendars, IReadOnlyList<CashFlowCurveSnapshot>? curves,
        IReadOnlyList<SelectedCashFlowExercise>? exercises, IReadOnlyList<CashFlowPrepaymentAssumption>? prepayments = null)
    {
        var d = request.Definition;
        var hash = Hash(d);
        var asOf = request.AsOfDate ?? d.StartDate;
        var cutoff = request.KnowledgeCutoff ?? Midnight(asOf).AddTicks(TimeSpan.TicksPerDay - 1);
        var assumptions = Assumptions(d, asOf, request);
        var (contract, built) = BuildEngineContract(d, calendars);
        var hasOpeningBalanceFee = HasOpeningBalanceFee(d);
        var exportableContract = hasOpeningBalanceFee ? null : contract;
        var diagnostics = built.ToList();
        if (asOf > d.MaturityDate && !hasOpeningBalanceFee)
            diagnostics.Add(new("AsOfAfterMaturity", ArrangementDiagnosticSeverity.Error, "asOfDate", "The as-of date is after maturity; nothing remains to project."));
        if (!Enum.IsDefined(request.RateScenario))
            diagnostics.Add(new("RateScenarioUnknown", ArrangementDiagnosticSeverity.Error, "rateScenario", "Unknown rate scenario."));
        foreach (var fixing in (d.Floating?.Fixings ?? []).Where(x => x is not null && x.ResetDate > asOf))
            diagnostics.Add(new("FixingAfterAsOfNotObserved", ArrangementDiagnosticSeverity.Warning, "floating.fixings",
                $"The {fixing.ResetDate:yyyy-MM-dd} fixing is after the as-of date, so it is not an observation and is not used; that reset needs a pinned forward curve."));
        if (request.RateScenario != StructuredCashFlowScenario.Base && d.Floating is null)
            diagnostics.Add(new("RateScenarioNotApplicable", ArrangementDiagnosticSeverity.Info, "rateScenario", "Rate scenarios shift projected floating resets only; fixed cash flows are unchanged."));
        if (contract is null || Blocking(diagnostics))
            return new(d, hash, asOf, diagnostics, Capabilities(d, diagnostics, contract, null), [], null, exportableContract, null, assumptions);

        List<ContractualAccrualPeriod>? feePeriods = hasOpeningBalanceFee ? [] : null;
        ContractualCashFlowResult result;
        try
        {
            var engineRequest = new ContractualCashFlowRequest(asOf, cutoff, RateScenario: request.RateScenario,
                Exercises: exercises is { Count: > 0 } ? exercises : null,
                Prepayments: prepayments is { Count: > 0 } ? prepayments : null,
                CurvePins: request.CurvePins is { Count: > 0 } pins ? pins : null, ContractOverride: contract);
            result = feePeriods is null
                ? ContractualCashFlowEngine.Calculate(contract, engineRequest, calendars, curves ?? [], FinancialArrangementDelayedDraw.SourceVersion(d), hash)
                : ContractualCashFlowEngine.Calculate(contract, engineRequest, calendars, curves ?? [], FinancialArrangementVersions.OpeningBalanceFee,
                    hash, ContractualCashFlowVersions.PrepaymentV1, feePeriods) with
                { ResolvedContract = null };
        }
        catch (ArgumentException ex)
        {
            diagnostics.Add(new("CalculationRejected", ArrangementDiagnosticSeverity.Error, "definition", ex.Message));
            return new(d, hash, asOf, diagnostics, Capabilities(d, diagnostics, contract, null), [], null, exportableContract, null, assumptions);
        }
        foreach (var blocker in result.Blockers)
            diagnostics.Add(new(blocker.Code, ArrangementDiagnosticSeverity.Error,
                blocker.Code == "FeeOpeningBalanceUnavailable" ? "fees" : "calculation", blocker.Message));
        if (feePeriods is not null && result.Evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded:", StringComparison.Ordinal)))
            diagnostics.Add(new("FeeCalendarCoverageMissing", ArrangementDiagnosticSeverity.Error, "fees", "The declared calendar does not cover the contractual fee schedule."));
        if (feePeriods is not null && contract.Streams[0].Amortization is CashFlowAmortization.EqualPrincipal or CashFlowAmortization.LevelPayment
            && feePeriods.Select(p => p.PaymentDate).Distinct().Count() != feePeriods.Count)
            diagnostics.Add(new("CoincidentFormulaRepaymentsUnsupported", ArrangementDiagnosticSeverity.Unsupported, "repayment",
                "Formula repayment requires distinct payment dates. Supply explicit repayments when adjusted dates coincide."));
        if (feePeriods?.Any(p => p.PaymentDate < p.End) == true)
            diagnostics.Add(new("FeePaidBeforeAccrualEnd", ArrangementDiagnosticSeverity.Unsupported, "fees", "Annual balance fees require payment on or after the accrual end."));
        if (feePeriods is not null && result.IsCalculated && asOf > d.MaturityDate && feePeriods.All(p => p.PaymentDate < asOf))
            diagnostics.Add(new("AsOfAfterMaturity", ArrangementDiagnosticSeverity.Error, "asOfDate", "No contractual payment remains on or after the as-of date."));
        if (result.IsCalculated && d.CapitalizedInterest is not null)
            FinancialArrangementCapitalizedInterest.ValidateResolvedSchedule(result, diagnostics);
        var commitment = result.IsCalculated && d.DelayedDraw is not null
            ? FinancialArrangementDelayedDraw.Utilization(d, contract, calendars, diagnostics)
            : null;
        if (!result.IsCalculated || Blocking(diagnostics))
            return new(d, hash, asOf, diagnostics, Capabilities(d, diagnostics, contract, result), [], null, exportableContract, result, assumptions);

        var sign = d.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
        var exerciseSide = exercises is { Count: > 0 } && exercises[0].Side == CashFlowExerciseSide.Put ? "Put" : "Call";
        var lines = new List<ArrangementCashFlowLine>();
        lines.AddRange(FinancialArrangementDelayedDraw.DrawdownLines(d, result, asOf, sign));
        lines.AddRange(FinancialArrangementDelayedDraw.CommitmentFeeLines(d, commitment, asOf, sign));
        lines.AddRange(FinancialArrangementEventFees.Lines(d, asOf, sign));
        foreach (var e in result.Events)
        {
            if (e.CashInterest != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.Interest, StreamId, sign * e.CashInterest, e.AccrualStart, e.AccrualEnd,
                    e.OpeningBalance, e.ClosingBalance, RateBasis(d, e, asOf, request.RateScenario)));
            if (e.CapitalizedInterest != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.CapitalizedInterest, StreamId, sign * e.CapitalizedInterest, e.AccrualStart, e.AccrualEnd,
                    e.OpeningBalance, e.ClosingBalance, "CapitalizedNotCash"));
            var principal = e.ScheduledPrincipal + e.RedeemedPrincipal;
            if (principal != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.Principal, StreamId, sign * principal, null, null,
                    e.OpeningBalance, e.ClosingBalance, e.RedeemedPrincipal != 0 ? $"Hypothetical{exerciseSide}Redemption"
                        : e.ClosingBalance == 0 && e.Date == result.Events[^1].Date && e.ForecastPrepayment == 0 ? "FinalRepayment" : "ScheduledRepayment"));
            // A selected prepayment stays its own principal line beside the scheduled repayment, and its
            // early-repayment fee its own fee line; neither is ever produced by an ordinary preview.
            if (e.ForecastPrepayment != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.Principal, StreamId, sign * e.ForecastPrepayment, null, null,
                    e.OpeningBalance, e.ClosingBalance, "HypotheticalVoluntaryPrepayment"));
            if (e.PrepaymentPenalty != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.Fee, d.Prepayment?.EffectiveFeeId ?? ArrangementPrepaymentTerms.DefaultFeeId,
                    sign * e.PrepaymentPenalty, null, null, e.OpeningBalance, e.ClosingBalance, "PrepaymentFee:PercentOfPrepaidPrincipal"));
            if (e.RedemptionPremium != 0)
                lines.Add(new(e.Date, ArrangementCashFlowComponent.RedemptionPremium, StreamId, sign * e.RedemptionPremium, null, null,
                    e.OpeningBalance, e.ClosingBalance, $"Hypothetical{exerciseSide}Premium"));
        }
        var paymentDates = feePeriods?.Select(p => p.PaymentDate).ToArray()
            ?? ContractualCashFlowEngine.PaymentDates(contract, contract.Streams[0], calendars);
        foreach (var fee in d.Fees ?? [])
        {
            if (fee.Kind == ArrangementFeeKind.Commitment || FinancialArrangementEventFees.IsEventFee(fee.Kind))
                continue;
            if (fee.Kind == ArrangementFeeKind.AnnualOpeningBalance)
            {
                foreach (var period in feePeriods!.Where(p => p.PaymentDate >= asOf))
                {
                    var stated = FinancialArrangementDatedTerms.AmountOn(fee, period.Start);
                    var annualRate = ToFraction(stated, d.RateUnit)!.Value;
                    var accrued = decimal.Round(period.OpeningBalance * annualRate * period.YearFraction, 8, MidpointRounding.AwayFromZero);
                    if (accrued == 0)
                        continue;
                    var evidence = new ArrangementFeeAccrual(period.PeriodId, stated, d.RateUnit!.Value, d.DayCount, period.YearFraction);
                    lines.Add(new(period.PaymentDate, ArrangementCashFlowComponent.Fee, fee.FeeId, sign * accrued,
                        period.Start, period.End, period.OpeningBalance, null, nameof(ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods))
                    { FeeAccrual = evidence });
                }
                continue;
            }
            // A recurring charge uses the amount in force when the period it is paid for began.
            var periodStarts = fee.Kind == ArrangementFeeKind.PeriodicFixed && fee.Steps is not null
                ? ContractualCashFlowEngine.AccrualPeriods(contract, contract.Streams[0], calendars).GroupBy(p => p.PaymentDate).ToDictionary(g => g.Key, g => g.Max(p => p.AccrualStart))
                : null;
            decimal Amount(DateOnly date)
            {
                var stated = FinancialArrangementDatedTerms.AmountOn(fee, periodStarts?.GetValueOrDefault(date, date) ?? date);
                return fee.Basis == ArrangementFeeBasis.FixedAmount ? stated : decimal.Round(d.Principal * ToFraction(stated, d.RateUnit)!.Value, 8, MidpointRounding.AwayFromZero);
            }
            IEnumerable<DateOnly> dates = fee.Kind switch
            {
                ArrangementFeeKind.Upfront => [d.StartDate],
                ArrangementFeeKind.PeriodicFixed => paymentDates,
                ArrangementFeeKind.Exit => [paymentDates[^1]],
                _ => []
            };
            foreach (var date in dates.Where(date => date >= asOf && Amount(date) != 0))
                lines.Add(new(date, ArrangementCashFlowComponent.Fee, fee.FeeId, sign * Amount(date), null, null, null, null,
                    $"{fee.Kind}:{fee.Basis}"));
        }
        var ordered = lines.OrderBy(l => l.Date).ThenBy(l => l.Component).ThenBy(l => l.ComponentId, StringComparer.Ordinal).ToArray();
        var finalBalance = result.Events.Count > 0 ? result.Events[^1].ClosingBalance : hasOpeningBalanceFee ? 0m : d.Principal;
        return new(d, hash, asOf, diagnostics, Capabilities(d, diagnostics, contract, result), ordered,
            Totals(ordered, asOf, finalBalance, d.Perspective), exportableContract, result, assumptions)
        { Commitment = commitment };
    }

    /// <summary>
    /// Per-component magnitude totals for callers without a perspective. The weighted-average life is principal-weighted Act/365F years from the
    /// as-of date; it is null when no principal is repaid in view.
    /// </summary>
    public static ArrangementCashFlowTotals Totals(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf, decimal finalBalance)
        => Totals(lines, asOf, finalBalance, Math.Abs);

    /// <summary>Net payments by component from the specified perspective.</summary>
    public static ArrangementCashFlowTotals Totals(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf,
        decimal finalBalance, ArrangementPerspective perspective)
        => Totals(lines, asOf, finalBalance, amount => perspective == ArrangementPerspective.Borrower ? -amount : amount);

    private static ArrangementCashFlowTotals Totals(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf,
        decimal finalBalance, Func<decimal, decimal> normalize)
    {
        decimal Sum(ArrangementCashFlowComponent component) => lines.Where(l => l.Component == component).Sum(l => normalize(l.Amount));
        var interest = Sum(ArrangementCashFlowComponent.Interest);
        var capitalized = Sum(ArrangementCashFlowComponent.CapitalizedInterest);
        var principal = Sum(ArrangementCashFlowComponent.Principal);
        var fees = Sum(ArrangementCashFlowComponent.Fee);
        var premium = Sum(ArrangementCashFlowComponent.RedemptionPremium);
        var principalLines = lines.Where(l => l.Component == ArrangementCashFlowComponent.Principal).ToArray();
        decimal? wal = principal == 0 ? null
            : decimal.Round(principalLines.Sum(l => normalize(l.Amount) * (l.Date.DayNumber - asOf.DayNumber) / 365m) / principal, 8, MidpointRounding.AwayFromZero);
        var drawdowns = Sum(ArrangementCashFlowComponent.Drawdown);
        var cash = lines.Where(l => l.Component is not (ArrangementCashFlowComponent.CapitalizedInterest or ArrangementCashFlowComponent.Drawdown)).ToArray();
        return new(interest, capitalized, principal, fees, interest + principal + fees + premium, finalBalance, wal,
            cash.Length == 0 ? null : cash.Min(l => l.Date), cash.Length == 0 ? null : cash.Max(l => l.Date))
        // Advances flow against payments, so their signed sum is negated to report a magnitude.
        { RedemptionPremium = premium, Drawdowns = Math.Abs(drawdowns) };
    }

    private static string RateBasis(FinancialArrangementDefinition d, ContractualCashFlowEvent e, DateOnly asOf, StructuredCashFlowScenario scenario)
    {
        if (d.Floating is not { } floating)
        {
            var revision = (d.RateRevisions ?? []).Where(r => e.AccrualEnd is { } end && r.EffectiveDate < end).OrderBy(r => r.EffectiveDate).LastOrDefault();
            return revision is null ? "FixedContractRate" : $"RevisedContractRate:{revision.EffectiveDate:yyyy-MM-dd}";
        }
        var observed = (floating.Fixings ?? [])
            .Where(x => e.AccrualStart is { } start && e.AccrualEnd is { } end && x.ResetDate >= start && x.ResetDate < end && x.ResetDate <= asOf)
            .OrderBy(x => x.ResetDate)
            .Select(x => $"Fixing:{x.ResetDate:yyyy-MM-dd}:{x.Source}")
            .ToArray();
        return observed.Length > 0
            ? string.Join("; ", observed)
            : $"ForwardCurve:{floating.IndexName}{(scenario == StructuredCashFlowScenario.Base ? "" : $":{scenario}")}";
    }

    private static IReadOnlyList<string> Assumptions(FinancialArrangementDefinition d, DateOnly asOf, FinancialArrangementPreviewRequest request)
    {
        var list = new List<string>
        {
            $"Perspective: {d.Perspective} ({(d.Perspective == ArrangementPerspective.Lender ? "amounts received are positive" : "amounts paid are negative")}).",
            $"Rate unit as stated: {d.RateUnit?.ToString() ?? "none"}.",
            $"Day count: {d.DayCount}; cadence: {(d.PaymentMonths == 0 ? "single period" : $"every {d.PaymentMonths} month(s)")}.",
            $"As-of {asOf:yyyy-MM-dd}: lines dated earlier are excluded; resets after it need a pinned forward curve.",
            d.Conventions?.PaymentCalendars is { Count: > 0 } calendars
                ? $"Business-day calendars: {string.Join("+", calendars)} under {d.Conventions.BusinessDayConvention ?? "Unadjusted"}."
                : "No business-day calendar declared: dates are unadjusted.",
            "Principal and interest are separate components; fees never change the principal balance."
        };
        if (HasOpeningBalanceFee(d))
            list.Add("Annual fees accrue on the balance after movements effective at each loan accrual start, using the loan day count and payment date. The arrangement cash flows include these fees.");
        if (d.Floating is { } f)
        {
            list.Add(f.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate
                ? $"Floating: {f.IndexName} plus spread; any floor/cap bounds the {f.IndexName} reference rate before the spread is added. Rate scenario: {request.RateScenario}."
                : $"Floating: {f.IndexName} plus spread; any floor/cap bounds the all-in rate (reference plus spread). Rate scenario: {request.RateScenario}.");
            if (f.SpreadSteps is { Count: > 0 } spreadSteps)
                list.Add($"Spread steps: {string.Join("; ", spreadSteps.Where(x => x is not null).OrderBy(x => x.EffectiveDate).Select(x => FormattableString.Invariant($"{x.Spread} {d.RateUnit} from {x.EffectiveDate:yyyy-MM-dd} ({x.Reason})")))}. Each applies from that accrual start until the next step.");
        }
        if (d.Puts is { Count: > 0 } puts)
            list.Add($"Holder put right(s) from {string.Join(", ", puts.Where(p => p is not null).OrderBy(p => p.FirstPutDate).Select(p => FormattableString.Invariant($"{p.FirstPutDate:yyyy-MM-dd} at {p.CleanPricePercentOfPar}% of par")))} retained; no put is assumed.");
        if (d.Prepayment is { } prepayment)
            list.Add(prepayment.FeeRate is { } feeRate
                ? $"Voluntary prepayment right retained, with a {feeRate} {d.RateUnit} early-repayment fee on prepaid principal; no prepayment is assumed."
                : "Voluntary prepayment right retained without an early-repayment fee; no prepayment is assumed.");
        if (d.CapitalizedInterest is { } pik)
            list.Add(FinancialArrangementCapitalizedInterest.Assumption(pik));
        if (d.DelayedDraw is { } delayed)
            list.AddRange(FinancialArrangementDelayedDraw.Assumptions(d, delayed));
        list.AddRange(FinancialArrangementDatedTerms.Assumptions(d));
        return list;
    }

    private static IReadOnlyList<ArrangementCapability> Capabilities(FinancialArrangementDefinition d,
        IReadOnlyList<ArrangementDiagnostic> diagnostics, ContractualCashFlowContract? contract, ContractualCashFlowResult? result)
    {
        var errors = diagnostics.Count(x => x.Severity == ArrangementDiagnosticSeverity.Error);
        var unsupported = diagnostics.Where(x => x.Severity == ArrangementDiagnosticSeverity.Unsupported).Select(x => x.Code).Distinct().ToArray();
        var valid = contract is not null && errors == 0 && unsupported.Length == 0;
        var calculated = valid && result is { IsCalculated: true };
        List<ArrangementCapability> list =
        [
            new("DefinitionAccepted", FinancialArrangementTemplates.Find(d.TemplateId) is null ? ArrangementSupportLevel.Unsupported : ArrangementSupportLevel.Supported,
                "The definition names a supported template and is portable as versioned JSON."),
            new("EconomicValidation", valid ? ArrangementSupportLevel.Supported : ArrangementSupportLevel.Unsupported,
                valid ? "Components and their relationships passed validation." : $"{errors} error(s); unsupported: {(unsupported.Length == 0 ? "none" : string.Join(", ", unsupported))}."),
            new("ContractualCashFlows", calculated ? ArrangementSupportLevel.Supported : ArrangementSupportLevel.Unsupported,
                calculated ? "Principal and interest come from the contractual engine. Arrangement cash flows also include applicable workbench fees."
                    : result is { Blockers.Count: > 0 } r ? $"Blocked: {string.Join(", ", r.Blockers.Select(b => b.Code).Distinct())}." : "Not calculated."),
            new("Fees", d.Fees is not { Count: > 0 } ? ArrangementSupportLevel.NotApplicable
                    : calculated ? ArrangementSupportLevel.Supported : ArrangementSupportLevel.Unsupported,
                "Fee obligations are contractual amounts only; accounting recognition (capitalization, amortization, expense) is not determined."),
            new("CallOptionality", d.Calls is not { Count: > 0 } ? ArrangementSupportLevel.NotApplicable : ArrangementSupportLevel.Partial,
                "Call rights are retained and their eligible dates reported; the projection runs to maturity and exercise is never assumed. Hypothetical call scenarios are available separately; option value is not calculated."),
            new("AnalyticalComparison", calculated ? ArrangementSupportLevel.Supported : ArrangementSupportLevel.Unsupported,
                "Totals, weighted-average life, a single-rate discounted value and effective annual cost against other arrangements."),
            new("HypotheticalOverride", contract is null || HasOpeningBalanceFee(d) ? ArrangementSupportLevel.Unsupported
                    : d.Fees is { Count: > 0 } || d.DelayedDraw is not null ? ArrangementSupportLevel.Partial : ArrangementSupportLevel.Supported,
                d.Fees is { Count: > 0 }
                    ? "Arrangement fees are calculated in the workbench. The shared engine contract covers underlying principal and interest only."
                    : d.DelayedDraw is not null
                    ? "The shared engine contract carries the draws, but projection views outside this workbench show an advance only in net cash and balances, not as its own column."
                    : "The built contract can be supplied as a hypothetical override to Security Master and direct-lending projection previews."),
            .. FinancialArrangementStatements.Current,
            new("TransactionAuthority", ArrangementSupportLevel.Unsupported, "A definition never grants authority to originate, trade, settle or move cash.")
        ];
        // Stated only when a put exists, so previews and packets without one keep their statements byte for byte.
        if (d.Puts is { Count: > 0 })
            list.Insert(list.FindIndex(c => c.Capability == "AnalyticalComparison"), new("PutOptionality", ArrangementSupportLevel.Partial,
                "Holder put rights are retained and their eligible dates reported; the projection runs to maturity and exercise is never assumed. "
                + "Hypothetical put scenarios are available separately; option value and exercise behaviour are not calculated."));
        // Stated only when a right exists: previews of definitions without one, and the evidence
        // packets that retain them, keep their capability statements byte for byte.
        if (d.Prepayment is not null)
            list.Insert(list.FindIndex(c => c.Capability == "AnalyticalComparison"), new("VoluntaryPrepayment", ArrangementSupportLevel.Partial,
                "A prepayment right and its early-repayment fee are retained; the projection runs on the contractual schedule and never assumes prepayment. "
                + "Hypothetical prepayment scenarios on scheduled payment dates are available separately; behavioural prepayment speeds and fee accounting are not."));
        if (d.CapitalizedInterest is not null)
            list.Insert(list.FindIndex(c => c.Capability == "AnalyticalComparison"), FinancialArrangementCapitalizedInterest.Capability(calculated));
        if (d.DelayedDraw is not null)
            list.Insert(list.FindIndex(c => c.Capability == "AnalyticalComparison"), FinancialArrangementDelayedDraw.Capability(d, calculated));
        return list;
    }

    private static bool Blocking(IEnumerable<ArrangementDiagnostic> diagnostics)
        => diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported);

    internal static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}

/// <summary>Stable serialization for definition hashes and portable exchange (camelCase, string enums).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(FinancialArrangementDefinition))]
public sealed partial class FinancialArrangementJsonContext : JsonSerializerContext;
