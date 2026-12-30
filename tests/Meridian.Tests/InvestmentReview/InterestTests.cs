using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static Notice Call(decimal amount = 120) => new("call", Date, Date.AddDays(1), "investment", true, amount, false);
    private static CapitalMovement Payment(decimal amount) => new("wire", Date, "fund", "call", amount, 0, amount, 0, null);
    private static CapitalMovement Return => new("dist", Date, "return", null, 40, 0, -40, 40, Date.AddYears(1));

    private static Interest Fund(params CapitalMovement[] extra) => new("lp", "vehicle", 2020, "A", "contract", "1",
        1000, 100, [Call(300) with { Id = "initial", Issued = Date.AddDays(-2) }, Call()],
        [Payment(300) with { Id = "prior", NoticeId = "initial", Day = Date.AddDays(-1) }, .. extra],
        Date.AddDays(-1), 500, null, true);

    [Fact]
    public void H1() => Check(Run(Fund() with { Notices = [Fund().Notices[0]] }, "H"), ("Unfunded", "700"));

    [Fact]
    public void H2() => Check(Run(Fund(), "H"), ("Open", "120"), ("Uncalled", "580"), ("Unfunded", "700"));

    [Fact]
    public void H3() => Check(Run(Fund(Payment(70)), "H"), ("Open", "50"), ("Uncalled", "580"), ("Unfunded", "630"));

    [Fact]
    public void H4() => Check(Run(Fund(Payment(10)) with
    {
        Notices = [Fund().Notices[0], Call(10) with { Consumes = false, Component = "fee" }]
    }, "H"), ("Cash out", "10"), ("Unfunded", "700"));

    [Fact]
    public void H5() => Check(Run(Fund(Payment(70), Return, Return), "H"), ("Unfunded", "670"), ("Uncalled", "620"));

    [Fact]
    public void H6() => Check(Run(Fund(Payment(70), Return, new("mark", Date, "valuation", null, 0, 0, 5, 0, null))
        with
    { NextStatementAtReview = 532 }, "H"), ("Provisional NAV", "535"), ("NAV unexplained", "-3"));

    [Fact]
    public void H7()
    {
        Check(Run(Fund(Payment(100), Return with { Gross = 100, NavChange = -100 }), "H"),
            ("DPI", "0.25"), ("RVPI", "1.25"), ("TVPI", "1.5"));
        Check(Run(Fund() with { Movements = [] }, "H"), ("DPI", "Missing evidence"));
    }

    private static Interest OpenCall(decimal amount, bool cancelled = false) => Fund() with
    {
        Notices = [Call(amount) with { Cancelled = cancelled }],
        Movements = []
    };

    [Fact]
    public void H8()
    {
        var a = Snapshot(OpenCall(50), "H");
        var b = Snapshot(OpenCall(30), "H", 2);
        var c = Snapshot(OpenCall(30, true), "H", 3);
        Check(Replay(Known, c, a, b), ("Open", "50"));
        Check(Replay(b.Known, c, a, b), ("Open", "30"));
        Check(Replay(c.Known, c, a, b), ("Open", "0"));
    }
}
