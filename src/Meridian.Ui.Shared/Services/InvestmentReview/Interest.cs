using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record Notice(string Id, DateOnly Issued, DateOnly Due, string Component,
    bool Consumes, decimal Amount, bool Cancelled);

public sealed record CapitalMovement(string Id, DateOnly Day, string Kind, string? NoticeId,
    decimal Gross, decimal Withholding, decimal? NavChange, decimal Reinstatement, DateOnly? RecallThrough);

public sealed record Interest(string Investor, string Vehicle, int Vintage, string Class, string Agreement,
    string Tranche, decimal AmendedCommitment, decimal RecallLimit, Notice[] Notices, CapitalMovement[] Movements,
    DateOnly StatementDate, decimal Nav, decimal? NextStatementAtReview, bool CompleteSinceInception)
{
    public void Project(Review r, DateOnly date)
    {
        Require(StatementDate <= date && AmendedCommitment >= 0 && RecallLimit >= 0);
        var calls = Notices.Distinct().ToDictionary(x => x.Id);
        var paid = new Dictionary<string, decimal>();
        decimal funded = 0, recalled = 0, distributions = 0, bank = 0;
        decimal? interim = Nav;
        bool classified = true;
        var ids = new HashSet<string>();
        foreach (var m in Movements.Distinct().OrderBy(x => x.Day).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            Require(ids.Add(m.Id) && m.Day <= date && m.Gross >= 0 && m.Withholding >= 0 && m.Withholding <= m.Gross &&
                m.Reinstatement >= 0 && m.Reinstatement <= m.Gross && (m.Reinstatement == 0 ||
                (m.Kind == "return" && m.RecallThrough >= m.Day)));
            if (m.Day > StatementDate)
                interim += m.NavChange;
            if (m.Kind == "fund")
            {
                Require(m.NoticeId != null && calls.ContainsKey(m.NoticeId) && m.Withholding == 0);
                var call = calls[m.NoticeId!];
                Require(m.Day >= call.Issued);
                paid[call.Id] = paid.GetValueOrDefault(call.Id) + m.Gross;
                if (call.Consumes)
                    funded += m.Gross;
                bank -= m.Gross;
                r.Add("Cash out", m.Gross, source: m.Id);
            }
            else if (m.Kind == "valuation")
                Require(m.Gross == 0);
            else
            {
                Require(m.Kind is "return" or "income" or "gain" or "unknown");
                classified &= m.Kind != "unknown";
                distributions += m.Gross;
                bank += m.Gross - m.Withholding;
                if (m.RecallThrough >= date)
                    recalled += m.Reinstatement;
                r.Add(m.Kind == "unknown" ? "Unclassified" : m.Kind, m.Gross, source: m.Id);
                r.Add("Withheld", m.Withholding, source: m.Id);
            }
        }
        Require(recalled <= RecallLimit);
        decimal open = 0, totalDue = 0;
        foreach (var c in calls.Values.OrderBy(x => x.Due).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            var settled = paid.GetValueOrDefault(c.Id);
            Require(c.Issued <= date && c.Due >= c.Issued && c.Component is "investment" or "fee" or "expense" &&
                settled <= c.Amount);
            var outstanding = c.Cancelled ? 0 : c.Amount - settled;
            var status = c.Cancelled ? "Cancelled" : outstanding == 0 ? "Funded" : c.Due < date ? "Overdue" : "Due";
            r.Add($"{status} {c.Due:yyyy-MM-dd} {c.Component}", outstanding, source: c.Id);
            totalDue += outstanding;
            if (c.Consumes)
                open += outstanding;
        }
        r.Add("Amended commitment", AmendedCommitment, source: Agreement);
        r.Add("Distributions", distributions);
        r.Add("Bank movement", bank);
        r.Add("Open", open);
        r.Add("Due including fees", totalDue);
        r.Add("Reported NAV", Nav);
        r.Add("Statement age", date.DayNumber - StatementDate.DayNumber, "days");
        r.Add("Provisional NAV", interim);
        r.Add("NAV unexplained", NextStatementAtReview - interim);
        if (!CompleteSinceInception)
        {
            r.State("Commitment and multiples", "Incomplete history", Agreement);
            return;
        }
        var unfunded = AmendedCommitment + recalled - funded;
        r.Add("Reinstated", recalled);
        r.Add("Qualifying funded", funded);
        r.Add("Unfunded", unfunded);
        r.Add("Uncalled", unfunded - open);
        if (unfunded < open)
            r.State("Capacity", "Overcall", Agreement);
        decimal? denominator = classified && funded > 0 ? funded : null;
        var closing = NextStatementAtReview ?? interim;
        r.Add("DPI", distributions / denominator, "x");
        r.Add("RVPI", closing / denominator, "x");
        r.Add("TVPI", (distributions + closing) / denominator, "x");
    }
}
