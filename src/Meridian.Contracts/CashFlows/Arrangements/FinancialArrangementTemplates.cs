namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The supported arrangement templates. A template is a bounded set of component combinations the
/// shared <see cref="ContractualCashFlowEngine"/> calculates; it is not a generic form. Anything a
/// template does not list is refused with a diagnostic rather than approximated.
/// </summary>
public static class FinancialArrangementTemplates
{
    public const string FixedRateBullet = "fixed-rate-bullet";
    public const string FixedRateAmortizingLoan = "fixed-rate-amortizing-loan";
    public const string InterestOnlyThenAmortizingLoan = "interest-only-then-amortizing-loan";
    public const string FloatingRateLoan = "floating-rate-loan";
    public const string FixedRateDelayedDrawLoan = "fixed-rate-delayed-draw-loan";
    public const string FloatingRateDelayedDrawLoan = "floating-rate-delayed-draw-loan";

    private static readonly string[] CommonLimitations =
    [
        "Hypothetical only: calculating an arrangement never creates a security, loan, order, cash movement or journal.",
        "No accounting treatment is attached: fees are not capitalized or amortized and interest is not accrued to a ledger.",
        "No fair value: cash flows are contractual; the comparison's discounted value uses a single user-supplied rate.",
        "Single currency, single stream: multi-currency or multi-leg arrangements are not built here.",
        "A voluntary prepayment right is retained and never assumed: the projection runs on the contractual schedule. Prepayment scenarios apply stated amounts on scheduled payment dates only; behavioural prepayment speeds are not modeled."
    ];

    private const string CapitalizedInterestLimitation =
        "Payment-in-kind interest capitalizes a fixed share of every period's interest and is repaid with principal at maturity (bullet only). "
        + "It cannot be combined with calls, holder puts or a prepayment right, a floating PIK needs a floor that keeps the all-in rate at or above zero, and a borrower PIK toggle is not modeled.";

    private static readonly string[] FloatingLimitations =
    [
        "A floor and cap share one stated basis: the all-in rate (reference plus spread) or the reference rate alone. Separate bounds on both bases are not modeled.",
        "Spread steps take effect only on an accrual period start; a mid-period spread change is refused.",
        "A missing fixing or missing forward curve blocks the calculation; zero is never substituted."
    ];

    private static readonly string[] DelayedDrawLimitations =
    [
        "Principal is the total commitment. Only the stated draws are advanced; a draw is the borrower's election and is an assumption, not an obligation or a forecast.",
        "Non-revolving: repaid principal cannot be drawn again, and the undrawn commitment expires on the commitment termination date. A stated reduction permanently cancels undrawn commitment before then; it never repays drawn principal. Incremental facilities are not modeled.",
        "Repayment is a bullet, an explicit dated schedule, or interest-only periods followed by equal principal. Equal principal starts only after the commitment terminates, because the amount to repay is not settled before then. Level-payment amortization, prepayment rights, calls, puts and payment-in-kind interest are not combined with delayed draws.",
        "Draw conditions, notice periods and minimum draw amounts are not modeled. A fee on each draw or cancellation is due on that date and is never netted from the advance or charged on commitment that expires."
    ];

    private static readonly ArrangementRepaymentKind[] DelayedDrawRepayments =
        [ArrangementRepaymentKind.Bullet, ArrangementRepaymentKind.ExplicitSchedule, ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal];

    private static readonly ArrangementFeeKind[] DelayedDrawFees =
        [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.Commitment,
            ArrangementFeeKind.PerDraw, ArrangementFeeKind.PerCancellation];

    public static IReadOnlyList<FinancialArrangementTemplateDescriptor> All { get; } =
    [
        new(FixedRateBullet, "Fixed-rate bullet (bond or loan)",
            "Periodic fixed interest on the full principal; principal repaid at maturity. Optional issuer call schedule, holder put schedule and fees.",
            FloatingRate: false,
            [ArrangementRepaymentKind.Bullet],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit],
            AllowsCalls: true,
            [.. CommonLimitations, "A call provision is retained and its eligible dates reported; the projection runs to maturity and never assumes exercise. Call scenarios project each eligible date separately as a hypothetical redemption. Option value is not calculated.",
                "A holder put is retained the same way: never assumed, and put scenarios project each eligible date separately as a hypothetical redemption at the put price.",
                CapitalizedInterestLimitation]) { AllowsPrepayment = true, AllowsPuts = true, AllowsCapitalizedInterest = true },
        new(FixedRateAmortizingLoan, "Fixed-rate amortizing loan",
            "Fixed interest on the opening balance of each period with equal-principal, level-payment or explicit principal repayments (any explicit residual is a balloon at maturity).",
            FloatingRate: false,
            [ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.LevelPayment, ArrangementRepaymentKind.ExplicitSchedule],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance],
            AllowsCalls: false,
            [.. CommonLimitations, "Revolving balances and drawdowns are not modeled here; principal only decreases. Use a delayed-draw template for a commitment advanced over time."]) { AllowsPrepayment = true },
        new(InterestOnlyThenAmortizingLoan, "Interest-only then amortizing loan",
            "Fixed interest only for a stated number of leading periods, then equal principal repayments over the remaining periods.",
            FloatingRate: false,
            [ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance],
            AllowsCalls: false,
            [.. CommonLimitations, "Repayment dates are the generated payment dates; the final repayment absorbs cent rounding."]) { AllowsPrepayment = true },
        new(FloatingRateLoan, "Floating-rate loan",
            "Reference rate plus a contractual spread with optional dated spread steps, repaid as a bullet, in equal principal, after interest-only periods or on an explicit schedule, and an optional floor and cap on either the all-in rate or the reference rate. Each reset uses an observed fixing with provenance or, after the as-of date, a pinned governed forward curve.",
            FloatingRate: true,
            [ArrangementRepaymentKind.Bullet, ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.ExplicitSchedule, ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit],
            AllowsCalls: false,
            [.. CommonLimitations, .. FloatingLimitations, CapitalizedInterestLimitation]) { AllowsPrepayment = true, AllowsCapitalizedInterest = true },
        new(FixedRateDelayedDrawLoan, "Fixed-rate delayed-draw loan",
            "A commitment advanced on stated draw dates. Fixed interest accrues on each draw from its date, with an optional annual fee on the undrawn commitment, optional commitment reductions, and bullet, explicit or interest-only-then-equal-principal repayment.",
            FloatingRate: false,
            DelayedDrawRepayments,
            DelayedDrawFees,
            AllowsCalls: false,
            [.. CommonLimitations.Take(CommonLimitations.Length - 1), .. DelayedDrawLimitations]) { UsesDelayedDraw = true },
        new(FloatingRateDelayedDrawLoan, "Floating-rate delayed-draw loan",
            "The delayed-draw commitment with reference-plus-spread interest: the same fixings, forward curves, spread steps, floor and cap as the floating-rate loan. A draw inside a period accrues at that period's rate.",
            FloatingRate: true,
            DelayedDrawRepayments,
            DelayedDrawFees,
            AllowsCalls: false,
            [.. CommonLimitations.Take(CommonLimitations.Length - 1), .. FloatingLimitations, .. DelayedDrawLimitations]) { UsesDelayedDraw = true }
    ];

    public static FinancialArrangementTemplateDescriptor? Find(string? templateId)
        => All.FirstOrDefault(t => string.Equals(t.TemplateId, templateId, StringComparison.Ordinal));
}
