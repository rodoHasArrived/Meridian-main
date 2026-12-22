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

    private const string DrawdownLimitation =
        "Delayed draws are planned advances under a non-revolving commitment: repayment never restores it and undrawn commitment lapses at the availability end date. "
        + "They need bullet, explicit or interest-only-then-amortizing repayment and are not combined with calls, puts, prepayment, payment-in-kind interest or opening-balance fees.";

    public static IReadOnlyList<FinancialArrangementTemplateDescriptor> All { get; } =
    [
        new(FixedRateBullet, "Fixed-rate bullet (bond or loan)",
            "Periodic fixed interest on the full principal; principal repaid at maturity. Optional issuer call schedule, holder put schedule and fees.",
            FloatingRate: false,
            [ArrangementRepaymentKind.Bullet],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.Commitment],
            AllowsCalls: true,
            [.. CommonLimitations, "A call provision is retained and its eligible dates reported; the projection runs to maturity and never assumes exercise. Call scenarios project each eligible date separately as a hypothetical redemption. Option value is not calculated.",
                "A holder put is retained the same way: never assumed, and put scenarios project each eligible date separately as a hypothetical redemption at the put price.",
                CapitalizedInterestLimitation, DrawdownLimitation]) { AllowsPrepayment = true, AllowsPuts = true, AllowsCapitalizedInterest = true, AllowsDrawdowns = true },
        new(FixedRateAmortizingLoan, "Fixed-rate amortizing loan",
            "Fixed interest on the opening balance of each period with equal-principal, level-payment or explicit principal repayments (any explicit residual is a balloon at maturity).",
            FloatingRate: false,
            [ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.LevelPayment, ArrangementRepaymentKind.ExplicitSchedule],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeKind.Commitment],
            AllowsCalls: false,
            [.. CommonLimitations, "Revolving balances are not modeled; principal only decreases except for planned draws.", DrawdownLimitation]) { AllowsPrepayment = true, AllowsDrawdowns = true },
        new(InterestOnlyThenAmortizingLoan, "Interest-only then amortizing loan",
            "Fixed interest only for a stated number of leading periods, then equal principal repayments over the remaining periods.",
            FloatingRate: false,
            [ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeKind.Commitment],
            AllowsCalls: false,
            [.. CommonLimitations, "Repayment dates are the generated payment dates; the final repayment absorbs cent rounding.", DrawdownLimitation]) { AllowsPrepayment = true, AllowsDrawdowns = true },
        new(FloatingRateLoan, "Floating-rate loan",
            "Reference rate plus a contractual spread with optional dated spread steps, and an optional floor and cap on either the all-in rate or the reference rate. Each reset uses an observed fixing with provenance or, after the as-of date, a pinned governed forward curve.",
            FloatingRate: true,
            [ArrangementRepaymentKind.Bullet, ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.ExplicitSchedule],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.Commitment],
            AllowsCalls: false,
            [.. CommonLimitations,
                "A floor and cap share one stated basis: the all-in rate (reference plus spread) or the reference rate alone. Separate bounds on both bases are not modeled.",
                "Spread steps take effect only on an accrual period start; a mid-period spread change is refused.",
                "A missing fixing or missing forward curve blocks the calculation; zero is never substituted.",
                CapitalizedInterestLimitation, DrawdownLimitation]) { AllowsPrepayment = true, AllowsCapitalizedInterest = true, AllowsDrawdowns = true }
    ];

    public static FinancialArrangementTemplateDescriptor? Find(string? templateId)
        => All.FirstOrDefault(t => string.Equals(t.TemplateId, templateId, StringComparison.Ordinal));
}
