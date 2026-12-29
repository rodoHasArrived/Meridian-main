using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record Receipt(string Id, DateOnly Day, decimal Cash, decimal Fee, decimal Interest,
    decimal Principal, decimal Escrow, decimal Suspense);

public sealed record Mortgage(string Property, bool SoleFirstLien, DateOnly FirstDue, decimal Original,
    decimal Nominal, int InterestOnly, int Amortization, int Maturity, Receipt[] Receipts,
    decimal OpeningEscrow, decimal Tax, decimal Insurance, decimal? Appraisal, DateOnly? Valued,
    int ValidDays, decimal MaxLtv, decimal? NormalizedNoi, DateOnly YearEnd, decimal MinimumCoverage,
    decimal? PenaltyRate, decimal Accrued, decimal Fees, decimal? Refund)
{
    public readonly record struct Installment(DateOnly Day, decimal Payment, decimal Interest, decimal Principal, decimal Balloon);

    public IEnumerable<Installment> Schedule(CancellationToken ct)
    {
        Require(SoleFirstLien && Original > 0 && Nominal is >= 0 and <= 1 && InterestOnly >= 0 &&
            Amortization is > 0 and <= 600 && Maturity is > 0 and <= 600 && Maturity <= InterestOnly + Amortization &&
            Tax >= 0 && Insurance >= 0 && PenaltyRate is not < 0 && ValidDays >= 0);
        var rate = Nominal / 12;
        decimal discount = 1;
        for (int i = 0; i < Amortization; i++)
            discount /= 1 + rate;
        var payment = rate == 0 ? Original / Amortization : Original * rate / (1 - discount);
        var balance = Original;
        for (int i = 1; i <= Maturity; i++)
        {
            ct.ThrowIfCancellationRequested();
            var day = FirstDue.AddMonths(i - 1);
            var interest = Money(balance * rate);
            var principal = i <= InterestOnly ? 0 : i == InterestOnly + Amortization
                ? balance : Math.Min(balance, Money(payment) - interest);
            Require(principal >= 0);
            balance -= principal;
            yield return new(day, payment, interest, principal, i == Maturity ? balance : 0);
        }
    }

    public void Project(Review r, DateOnly date, CancellationToken ct)
    {
        decimal regular = 0, balloon = 0, service = 0, inclusive = 0;
        var due = new List<(DateOnly Day, decimal Total)>();
        foreach (var (day, payment, interest, principal, residual) in Schedule(ct))
        {
            if (day == FirstDue)
                r.Add("Unrounded payment", payment);
            var source = $"{Property} {day:yyyy-MM-dd}";
            regular += principal;
            balloon = residual;
            r.Add("Scheduled interest", interest, source: source);
            r.Add("Scheduled principal", principal, source: source);
            if (day <= date)
                due.Add((day, principal + interest + balloon));
            if (day > YearEnd.AddYears(-1) && day <= YearEnd)
            {
                service += principal + interest;
                inclusive += principal + interest + balloon;
            }
        }
        Require(regular + balloon == Original);
        r.Add("Regular principal total", regular);
        r.Add("Contract balloon", balloon, source: FirstDue.AddMonths(Maturity - 1).ToString("yyyy-MM-dd"));
        var actual = Original;
        var escrow = OpeningEscrow - Tax - Insurance;
        decimal applied = 0, cash = 0;
        foreach (var x in Receipts.Distinct().OrderBy(x => x.Day).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            Require(x.Day <= date && x.Cash == x.Fee + x.Interest + x.Principal + x.Escrow + x.Suspense &&
                x.Fee >= 0 && x.Interest >= 0 && x.Principal >= 0 && x.Escrow >= 0 && x.Suspense >= 0);
            actual -= x.Principal;
            escrow += x.Escrow;
            applied += x.Interest + x.Principal;
            cash += x.Cash;
            r.Add("Receipt", x.Cash, source: x.Id);
            r.Add("Applied interest", x.Interest, source: x.Id);
            r.Add("Applied principal", x.Principal, source: x.Id);
            r.Add("Escrow deposit", x.Escrow, source: x.Id);
            r.Add("Applied fee", x.Fee, source: x.Id);
            r.Add("Suspense", x.Suspense, source: x.Id);
        }
        Require(Receipts.Distinct().Count() == Receipts.Select(x => x.Id).Distinct().Count() && actual >= 0);
        r.Add("Received", cash);
        r.Add("Principal", actual);
        r.Add("Property tax", -Tax);
        r.Add("Insurance", -Insurance);
        r.Add("Escrow", escrow);
        foreach (var row in due)
        {
            applied -= row.Total;
            if (applied < 0)
            {
                r.Add("Oldest shortfall age", date.DayNumber - row.Day.DayNumber, "days");
                break;
            }
        }
        var stale = Valued != null && (date.DayNumber - Valued.Value.DayNumber > ValidDays);
        decimal? ltv = Appraisal > 0 && Valued <= date && !stale ? actual / Appraisal : null;
        r.Add("LTV", ltv, "ratio", Property, stale ? "Stale appraisal" : "Missing appraisal");
        if (ltv.HasValue)
            r.State("Modeled leverage", ltv <= MaxLtv ? "Pass" : "Breach", Property);
        var noi = YearEnd <= date ? NormalizedNoi : null;
        decimal? coverage = service > 0 ? noi / service : null;
        r.Add("Recurring DSCR", coverage, "x", Property, service == 0 ? "Zero service" : "Incomplete NOI");
        r.Add("Inclusive DSCR", inclusive > 0 ? noi / inclusive : null, "x", Property);
        if (coverage.HasValue)
            r.State("Modeled coverage", coverage >= MinimumCoverage ? "Pass" : "Breach", Property);
        var penalty = PenaltyRate.HasValue ? Money(actual * PenaltyRate.Value) : (decimal?)null;
        r.Add("Accrued at payoff", Accrued);
        r.Add("Payoff fees", Fees);
        r.Add("Penalty", penalty);
        r.Add("Payoff", actual + penalty + Accrued + Fees);
        r.Add("Separate refund", Refund);
    }
}
