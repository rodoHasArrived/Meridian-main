using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record DividendPeriod(string Id, DateOnly RecordDate, DateOnly ExDate, DateOnly? Settlement,
    decimal EntitledShares, bool Complete, decimal DeclaredPerShare, decimal PaidPerShare,
    string? Allocation, DateOnly? Payment, decimal Withheld, decimal? Fixing);

public sealed record Preferred(decimal Preference, decimal UnitsPerShare, decimal Units, decimal FixedRate,
    bool? Cumulative, DateOnly Start, DateOnly? End, DateOnly? Transition, string? Index,
    decimal SpreadBp, decimal Floor, decimal Cap, DividendPeriod[] History, decimal? NextFixing,
    string CallState, decimal CalledShares, decimal Price, decimal IncludedArrears, decimal AdditionalArrears)
{
    public void Project(Review r, DateOnly date)
    {
        Require(Preference > 0 && UnitsPerShare > 0 && Units >= 0 && FixedRate >= 0 &&
            History.Length <= 400 && Start <= date && !(End <= Start) &&
            (Transition == null || (Transition >= Start && !string.IsNullOrWhiteSpace(Index) && Cap >= Floor && Floor >= 0)));
        decimal? Rate(DateOnly from, DateOnly to, decimal? fixing)
        {
            if (Transition is not DateOnly reset || reset >= to)
                return FixedRate;
            if (fixing == null)
                return null;
            var floating = Math.Clamp(fixing.Value + SpreadBp / 10000, Floor, Cap);
            var before = Math.Max(0, reset.DayNumber - from.DayNumber);
            return floating + (FixedRate - floating) * before / (to.DayNumber - from.DayNumber);
        }

        var shares = Units / UnitsPerShare;
        r.Add("Underlying", shares, "shares");
        decimal? undeclared = Cumulative.HasValue ? 0 : null, declared = 0, gross = 0, withheld = 0, holder = 0;
        var ids = new HashSet<string>();
        var allocations = new HashSet<string>();
        for (int i = 0; i < History.Length; i++)
        {
            var p = History[i];
            var from = Start.AddMonths(3 * i);
            var to = Start.AddMonths(3 * (i + 1));
            Require(ids.Add(p.Id) && to <= date && !(to > End) && p.RecordDate <= date &&
                p.ExDate <= p.RecordDate && p.EntitledShares >= 0 &&
                (p.EntitledShares == 0 || p.Settlement <= p.RecordDate) &&
                p.DeclaredPerShare >= p.PaidPerShare && p.PaidPerShare >= 0 &&
                (p.PaidPerShare == 0 || (p.Payment >= p.RecordDate && p.Payment <= date &&
                    p.Allocation != null && allocations.Add(p.Allocation))));
            var amount = Preference * Rate(from, to, p.Fixing) / 4;
            Require(!(p.DeclaredPerShare > amount));
            r.Add($"Quarter ending {to:yyyy-MM-dd}", amount, "per share", p.Id, "Missing fixing");
            if (!p.Complete)
            {
                undeclared = declared = holder = gross = withheld = null;
                r.State("Incomplete coverage", "Unknown declaration or payment", p.Id);
                continue;
            }
            var cash = p.PaidPerShare * p.EntitledShares;
            Require(p.Withheld >= 0 && p.Withheld <= cash);
            if (Cumulative == true)
                undeclared += amount - p.DeclaredPerShare;
            declared += p.DeclaredPerShare - p.PaidPerShare;
            holder += (p.DeclaredPerShare - p.PaidPerShare) * p.EntitledShares;
            gross += cash;
            withheld += p.Withheld;
            r.Add("Declared", p.DeclaredPerShare, "per share", p.Id);
            r.Add("Entitled shares", p.EntitledShares, "shares", p.Id);
            r.Add("Holder declaration", p.DeclaredPerShare * p.EntitledShares, source: p.Id);
            r.Add("Allocated gross", cash, source: p.Allocation ?? p.Id);
        }
        r.Add("Undeclared", undeclared, "per share");
        r.Add("Declared unpaid", declared, "per share");
        r.Add("Issuer accumulation at current size", undeclared * shares);
        r.Add("Issuer outstanding at current size", (undeclared + declared) * shares);
        r.Add("Holder unpaid", holder);
        r.Add("Gross", gross);
        r.Add("Withholding", withheld);
        r.Add("Bank cash", gross - withheld);

        Require(CallState is "none" or "optional" or "approved" or "settled" &&
            CalledShares >= 0 && Price >= IncludedArrears && IncludedArrears >= 0 && AdditionalArrears >= 0 &&
            (CallState != "none" || CalledShares == 0));
        var remaining = shares - (CallState == "approved" ? CalledShares : 0);
        Require(remaining >= 0);
        r.State("Retirement", CallState, "notice");
        r.Add("Included arrears", CalledShares * IncludedArrears);
        r.Add("Additional arrears", CalledShares * AdditionalArrears);
        r.Add("Call principal", CalledShares * (Price - IncludedArrears));
        r.Add("Consideration", CalledShares * (Price + AdditionalArrears));
        r.Add("Remaining", remaining, "shares");
        r.Add("Remaining preference", remaining * Preference);
        var next = Start.AddMonths(3 * History.Length);
        if (next.AddMonths(3) <= date || next.AddMonths(3) > End)
        {
            r.State("Next quarter", "Outside covered horizon", "schedule");
            return;
        }
        var dividend = Preference * Rate(next, next.AddMonths(3), NextFixing);
        r.Add("Annualized", remaining * dividend, reason: "Missing fixing");
        r.Add("Next quarter", remaining * dividend / 4, reason: "Missing fixing");
        r.Add("Quarterly rate", dividend / 4, "per share");
        r.Add("Quarterly rate", dividend / 4 / UnitsPerShare, "per unit");
    }
}
