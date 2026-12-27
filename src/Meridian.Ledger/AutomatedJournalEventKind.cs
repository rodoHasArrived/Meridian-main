namespace Meridian.Ledger;

/// <summary>
/// Supported economic events for deterministic journal draft automation.
/// </summary>
public enum AutomatedJournalEventKind
{
    /// <summary>Dividend declared but not yet received.</summary>
    DividendDeclared,

    /// <summary>Dividend cash received against an existing receivable.</summary>
    DividendReceived,

    /// <summary>Cash interest credited to the account.</summary>
    CashInterestCredited,

    /// <summary>Positive corporate-action cash distribution.</summary>
    CorporateActionIncome,

    /// <summary>Corporate-action fee or negative adjustment.</summary>
    CorporateActionExpense,

    /// <summary>Management fee incurred but not yet paid.</summary>
    ManagementFeeAccrued,

    /// <summary>Performance or incentive fee incurred but not yet paid.</summary>
    PerformanceFeeAccrued,

    /// <summary>Commission incurred but not yet paid or settled in cash.</summary>
    CommissionAccrued,

    /// <summary>Withholding tax obligation incurred but not yet remitted.</summary>
    WithholdingTaxAccrued,

    /// <summary>Daily fair-value mark-to-market adjustment for portfolio positions.</summary>
    FairValueMarkAdjustment,

    /// <summary>Period-close closing entries rolling net income into retained earnings.</summary>
    PeriodCloseClosingEntries,

    /// <summary>Periodic fixed-asset depreciation charge (debit expense, credit accumulated depreciation).</summary>
    DepreciationPosted,

    /// <summary>Capital call issued against an investor commitment (debit receivable, credit investor capital).</summary>
    CapitalCallIssued,

    /// <summary>Cash received against an outstanding capital-call receivable.</summary>
    CapitalCallFunded,

    /// <summary>Default interest accrued on an unfunded capital call past its grace period.</summary>
    CapitalCallDefaultInterestAccrued,

    /// <summary>Occurrence of a retained versioned recurring journal template.</summary>
    RecurringTemplate,

    /// <summary>A distribution to an investor, declared and split through the waterfall.</summary>
    DistributionDeclared,

    /// <summary>Complete broker-account opening balances retained for human review.</summary>
    OpeningBalanceImported,

    /// <summary>Source-linked correction prepared in a later open period for independent approval.</summary>
    PriorPeriodAdjustment,

    /// <summary>Carrying charge on an open short lot: a stock borrow fee or a payment in lieu of dividend.</summary>
    ShortCarryCharged,

    /// <summary>Period distributable profit allocated from retained earnings to partners' capital through a tiered waterfall.</summary>
    PartnershipProfitAllocated,

    /// <summary>
    /// Withholding tax retained at source on a paid dividend: the accrued payable is cleared
    /// against the receivable, so only the net amount is received in cash.
    /// </summary>
    DividendWithholdingSettled,

    /// <summary>A subscription dealt by the retained unit register (debit cash, credit investor capital).</summary>
    FundUnitsSubscribed,

    /// <summary>A redemption dealt by the retained unit register (debit investor capital, credit redemption payable).</summary>
    FundUnitsRedeemed,

    /// <summary>Payment of a redemption or unit distribution already recognised as a payable.</summary>
    FundCapitalPaid,

    /// <summary>Cash-paid commission or withholding supported by an admitted financial transaction.</summary>
    StatementCashPayment,

    /// <summary>One transfer between two verified accounts in the same ledger book.</summary>
    InternalCashTransfer,
}
