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
        + "It cannot be combined with calls or a prepayment right, a floating PIK needs an all-in floor of at least zero, and a borrower PIK toggle is not modeled.";

    public static IReadOnlyList<FinancialArrangementTemplateDescriptor> All { get; } =
    [
        new(FixedRateBullet, "Fixed-rate bullet (bond or loan)",
            "Periodic fixed interest on the full principal; principal repaid at maturity. Optional issuer call schedule and fees.",
            FloatingRate: false,
            [ArrangementRepaymentKind.Bullet],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit],
            AllowsCalls: true,
            [.. CommonLimitations, "A call provision is retained and its eligible dates reported; the projection runs to maturity and never assumes exercise. Call scenarios project each eligible date separately as a hypothetical redemption. Option value is not calculated.",
                CapitalizedInterestLimitation]) { AllowsPrepayment = true, AllowsCapitalizedInterest = true },
        new(FixedRateAmortizingLoan, "Fixed-rate amortizing loan",
            "Fixed interest on the opening balance of each period with equal-principal, level-payment or explicit principal repayments (any explicit residual is a balloon at maturity).",
            FloatingRate: false,
            [ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.LevelPayment, ArrangementRepaymentKind.ExplicitSchedule],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance],
            AllowsCalls: false,
            [.. CommonLimitations, "Revolving balances and drawdowns are not modeled; principal only decreases."]) { AllowsPrepayment = true },
        new(InterestOnlyThenAmortizingLoan, "Interest-only then amortizing loan",
            "Fixed interest only for a stated number of leading periods, then equal principal repayments over the remaining periods.",
            FloatingRate: false,
            [ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit, ArrangementFeeKind.AnnualOpeningBalance],
            AllowsCalls: false,
            [.. CommonLimitations, "Repayment dates are the generated payment dates; the final repayment absorbs cent rounding."]) { AllowsPrepayment = true },
        new(FloatingRateLoan, "Floating-rate loan",
            "Reference rate plus a contractual spread, with an optional all-in floor and cap. Each reset uses an observed fixing with provenance or, after the as-of date, a pinned governed forward curve.",
            FloatingRate: true,
            [ArrangementRepaymentKind.Bullet, ArrangementRepaymentKind.EqualPrincipal, ArrangementRepaymentKind.ExplicitSchedule],
            [ArrangementFeeKind.Upfront, ArrangementFeeKind.PeriodicFixed, ArrangementFeeKind.Exit],
            AllowsCalls: false,
            [.. CommonLimitations,
                "Floors and caps bound the all-in rate (reference plus spread); a reference-rate-only floor is refused.",
                "A missing fixing or missing forward curve blocks the calculation; zero is never substituted.",
                CapitalizedInterestLimitation]) { AllowsPrepayment = true, AllowsCapitalizedInterest = true }
    ];

    public static FinancialArrangementTemplateDescriptor? Find(string? templateId)
        => All.FirstOrDefault(t => string.Equals(t.TemplateId, templateId, StringComparison.Ordinal));
}
