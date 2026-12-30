namespace Meridian.FSharp.Ledger

[<RequireQualifiedAccess>]
module FixedIncomeAmortization =
    /// The Security Master schedule uses two-decimal cash targets, independent
    /// of the precision used for retained lot basis or fund distributions.
    let RoundCash amount = FundEconomics.roundTo 2 amount

    [<Struct>]
    type PeriodAmount =
        { Target: decimal
          SignedPremium: decimal }

    /// Prior allocations are already rounded. Taking differences from the
    /// cumulative target prevents repeated rounding from reversing a posting.
    let Period (cumulative: decimal, allocated: decimal) =
        let target = RoundCash cumulative
        { Target = target; SignedPremium = target - allocated }

    /// Round cumulative targets separately so adjacent windows telescope.
    let WindowAmount (through: decimal, before: decimal) =
        RoundCash through - RoundCash before

    [<Struct>]
    type Movement =
        { DiscountAccretion: decimal
          PremiumAmortization: decimal }

    let Split (signedPremium: decimal) =
        { DiscountAccretion = if signedPremium < 0m then -signedPremium else 0m
          PremiumAmortization = if signedPremium > 0m then signedPremium else 0m }

    /// Each component posts separately, in schedule order. Do not net discount
    /// against premium or round amounts supplied directly by ledger callers.
    let JournalLines (receivable: 'Account, income: 'Account, carrying: 'Account,
                      coupon: decimal, discount: decimal, premium: decimal) =
        [| if coupon > 0m then
               yield struct (receivable, coupon, 0m)
               yield struct (income, 0m, coupon)
           if discount > 0m then
               yield struct (carrying, discount, 0m)
               yield struct (income, 0m, discount)
           if premium > 0m then
               yield struct (income, premium, 0m)
               yield struct (carrying, 0m, premium) |]
