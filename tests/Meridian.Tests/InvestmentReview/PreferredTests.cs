using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static Preferred Series => new(25, 1, 10000, .06m, true, Date, null,
        null, null, 0, 0, 0, [], null, "none", 0, 0, 0, 0);

    private static Preferred Omissions(bool declared = false) => Series with
    {
        Start = new(2023, 2, 28),
        History = Enumerable.Range(1, 4).Select(i =>
        {
            var day = new DateOnly(2023, 2, 28).AddMonths(i * 3);
            return new DividendPeriod($"q{i}", day, day, day, 10000, true,
                declared ? .1875m : 0, declared ? .125m : 0, $"cash{i}", day, declared ? 125 : 0, null);
        }).ToArray()
    };

    [Fact]
    public void E1() => Check(Run(Series, "E"), ("Annualized", "15000"), ("Next quarter", "3750"));

    [Fact]
    public void E2() => Check(Run(Omissions(), "E"), ("Issuer accumulation at current size", "15000"),
        ("Declared unpaid", "0"), ("Gross", "0"));

    [Fact]
    public void E3() => Check(Run(Omissions() with { Cumulative = false }, "E"), ("Issuer outstanding at current size", "0"));

    [Fact]
    public void E4() => Check(Run(Omissions(true), "E"), ("Issuer accumulation at current size", "7500"),
        ("Holder unpaid", "2500"), ("Issuer outstanding at current size", "10000"));

    [Fact]
    public void MissingAccumulationPreservesHolderCashButCannotEstablishIssuerArrears() =>
        Check(Run(Omissions(true) with { Cumulative = null }, "E"),
            ("Undeclared", "Missing evidence"), ("Issuer outstanding at current size", "Missing evidence"),
            ("Holder unpaid", "2500"), ("Gross", "5000"));

    [Fact]
    public void E5() => Check(Run(Series with { Units = 400, UnitsPerShare = 40, Preference = 1000 }, "E"),
        ("Underlying", "10"), ("Annualized", "600"));

    [Fact]
    public void E6()
    {
        var floating = Series with { Index = "index", Transition = Date, SpreadBp = 250, Cap = .06m };
        Check(Run(floating, "E"), ("Annualized", "Missing fixing"));
        Check(Run(floating with { NextFixing = .04m }, "E"), ("Annualized", "15000"));
    }

    private static Preferred Called => Series with { CallState = "approved", CalledShares = 2000, Price = 25 };

    [Fact]
    public void E7() => Check(Run(Called, "E"), ("Consideration", "50000"), ("Remaining", "8000"), ("Next quarter", "3000"));

    [Fact]
    public void E8()
    {
        var first = Snapshot(Omissions() with { Units = 0 }, "E");
        var fix = Snapshot(Omissions(true) with { Units = 0 }, "E", 2);
        Check(Replay(Known, fix, first), ("Holder unpaid", "0"));
        Check(Replay(fix.Known, fix, first), ("Holder unpaid", "2500"), ("Gross", "5000"));
    }
}
