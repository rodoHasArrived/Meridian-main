using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record Disposal(string Id, decimal Units);

// Equal annual 30/360 periods, trade-date election, sale after last included coupon.
public sealed record Bullet(string CostBook, string FairBook, decimal? ApprovedCleanOpening,
    decimal PurchasedAccrued, decimal Units, decimal AnnualYield, decimal Coupon,
    decimal Redemption, int Term, int Elapsed, decimal BasisReduction, decimal Impairment,
    decimal Sold, decimal Proceeds, decimal SoldAccrued, decimal Fees, bool Redeemed,
    decimal? RemainingCleanMark, decimal? RecordedCost, decimal? RecordedFair, Disposal[]? Disposals = null)
{
    public void Project(Review r)
    {
        Require(!string.IsNullOrWhiteSpace(CostBook) && !string.IsNullOrWhiteSpace(FairBook) && CostBook != FairBook && Units > 0 && Sold >= 0 && Sold <= Units &&
            Term is > 0 and <= 100 && Elapsed >= 0 && Elapsed <= Term && AnnualYield > -1 &&
            Proceeds >= 0 && SoldAccrued >= 0 && Coupon >= 0 && Redemption > 0 && PurchasedAccrued >= 0 && Fees >= 0 &&
            BasisReduction >= 0 && Impairment >= 0 && RemainingCleanMark is not < 0 &&
            (!Redeemed || Elapsed == Term) && (Sold > 0 || (Proceeds == 0 && Fees == 0 && SoldAccrued == 0)));
        r.Add("Approved opening", ApprovedCleanOpening);
        r.Add("Purchased accrued", PurchasedAccrued);
        r.Add("Acquisition cash out", ApprovedCleanOpening + PurchasedAccrued);
        r.Add("Recorded cost", RecordedCost, source: CostBook);
        r.Add("Recorded fair", RecordedFair, source: FairBook);
        r.Add("Clean mark", RemainingCleanMark, source: FairBook);
        if (ApprovedCleanOpening is not decimal cost)
            return;

        decimal present = Redemption;
        for (int i = 0; i < Term; i++)
            present = (present + Coupon) / (1 + AnnualYield);
        Require(cost > 0 && Money(present) == cost);
        for (int i = 1; i <= Elapsed; i++)
        {
            var income = i == Term ? Redemption + Coupon - cost : Money(cost * AnnualYield);
            r.Add("Effective income", income, source: $"Period {i}");
            r.Add("Coupon", -Coupon, source: $"Period {i}");
            r.Add("Accretion", income - Coupon, source: $"Period {i}");
            cost += income - Coupon;
        }
        r.Add("Return of basis", -BasisReduction);
        r.Add("Approved impairment", -Impairment);
        cost -= BasisReduction + Impairment;
        Require(cost >= 0);
        var disposed = Disposals == null
            ? Sold == Units ? cost : Money(cost * Sold / Units)
            : AllocateSales(Disposals, cost, r);
        r.Add("Disposed basis", -disposed);
        r.Add("Sold accrued", SoldAccrued);
        r.Add("Clean proceeds", Proceeds);
        r.Add("Fees", -Fees);
        r.Add("Realized sale", Proceeds - disposed - Fees);
        cost -= disposed;
        r.Add("Before redemption", cost);
        if (Redeemed)
        {
            r.Add("Redemption basis", -cost);
            r.Add("Realized redemption", Redemption * (Units - Sold) / Units - cost);
            cost = 0;
        }
        var fair = Redeemed || Sold == Units ? 0m : RemainingCleanMark;
        Require(!(Redeemed || Sold == Units) || RemainingCleanMark is null or 0);
        r.Add("Closing cost", cost, source: CostBook);
        r.Add("Closing fair", fair, source: FairBook);
        r.Add("Policy overlay", fair - cost, source: FairBook);
        r.Add("Cost unexplained", RecordedCost - cost, source: CostBook);
        r.Add("Fair unexplained", RecordedFair - fair, source: FairBook);
        r.Add("Observed spread", RecordedFair - RecordedCost);
        r.Add("Spread unexplained", RecordedFair - RecordedCost - (fair - cost));
        r.Add("Gross breaks", (RecordedCost.HasValue && RecordedCost != cost ? 1 : 0) +
            (RecordedFair.HasValue && fair.HasValue && RecordedFair != fair ? 1 : 0), "observed exceptions");
        r.Add("Comparable books", (RecordedCost.HasValue ? 1 : 0) +
            (RecordedFair.HasValue && fair.HasValue ? 1 : 0), "of 2");
    }

    private decimal AllocateSales(Disposal[] sales, decimal cost, Review report)
    {
        decimal disposed = 0, remaining = Units;
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sale in sales)
        {
            Require(!string.IsNullOrWhiteSpace(sale.Id) && identities.Add(sale.Id) &&
                sale.Units > 0 && sale.Units <= remaining);
            var slice = sale.Units == remaining ? cost - disposed : Money((cost - disposed) * sale.Units / remaining);
            disposed += slice;
            remaining -= sale.Units;
            report.Add("Lot relief", -slice, source: sale.Id);
        }
        Require(Units - remaining == Sold);
        return disposed;
    }
}
