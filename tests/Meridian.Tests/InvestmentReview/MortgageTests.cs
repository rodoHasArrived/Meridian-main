using FluentAssertions;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static Mortgage Loan => new("property", true, Date.AddMonths(-11), 1200000, .06m, 12, 120, 60,
        [], 0, 0, 0, null, null, 30, .75m, null, Date, 1.25m, null, 0, 0, null);

    [Fact]
    public void G1() => Check(Run(Loan, "G"), ("Scheduled interest", "6000"), ("Principal", "1200000"));

    [Fact]
    public void G2() => Check(Run(Loan with { Original = 120000, Nominal = 0, InterestOnly = 0 }, "G"),
        ("Scheduled principal", "1000"), ("Contract balloon", "60000"));

    [Fact]
    public void G3()
    {
        var r = Run(Loan with { Original = 100000, Nominal = .12m, InterestOnly = 0, Amortization = 2, Maturity = 2 }, "G");
        r.Lines.First().Value.Should().StartWith("50751.243781");
        Check(r, ("Regular principal total", "100000"), ("Contract balloon", "0"));
    }

    [Fact]
    public void G4()
    {
        var secured = Loan with { Original = 750000, Appraisal = 1000000, Valued = Date };
        Check(Run(secured, "G"), ("LTV", "0.75"));
        Check(Run(secured with { Valued = Date.AddDays(-31) }, "G"), ("LTV", "Stale appraisal"));
    }

    [Fact]
    public void G5() => Check(Run(Loan with { Nominal = .1m, NormalizedNoi = 150000 }, "G"),
        ("Recurring DSCR", "1.25"), ("Modeled coverage", "Pass"));

    [Fact]
    public void G6() => Check(Run(Loan with
    {
        OpeningEscrow = 2000,
        Tax = 800,
        Receipts = [new("deposit", Date, 500, 0, 0, 0, 500, 0)]
    }, "G"), ("Escrow", "1700"), ("Principal", "1200000"));

    [Fact]
    public void G7() => Check(Run(Loan with { Original = 500000, Accrued = 1250, PenaltyRate = .02m }, "G"), ("Payoff", "511250"));

    [Fact]
    public void G8()
    {
        var x = new Receipt("receipt", Date, 700, 0, 0, 700, 0, 0);
        var first = Snapshot(Loan, "G");
        var fix = Snapshot(Loan with { Receipts = [x, x] }, "G", 2);
        Check(Replay(fix.Known, first, fix, fix), ("Principal", "1199300"));
        Check(Replay(Known, fix, first), ("Principal", "1200000"));
    }
}
