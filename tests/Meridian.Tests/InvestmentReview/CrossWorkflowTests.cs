using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static decimal Value(Review r, string label) =>
        decimal.Parse(r.Lines.Single(x => x.Label == label).Value, CultureInfo.InvariantCulture);

    [Fact]
    public void W01()
    {
        Check(Run(Pool(Pledge), "K"), ("sale free", "8000"));
        E1();
    }

    [Fact]
    public void W02()
    {
        E7();
        Check(Run(Pool(), "K"), ("Settled", "10000"));
        Check(Run(Pool() with { Settled = 8000 }, "K"), ("sale free", "8000"));
        Check(Run(Called with { CallState = "settled", Units = 8000 }, "E"), ("Next quarter", "3000"));
    }

    [Fact]
    public void W03()
    {
        var allocation = Snapshot(Omissions(true), "E");
        Check(Replay(Known, allocation, allocation), ("Gross", "5000"), ("Withholding", "500"),
            ("Bank cash", "4500"), ("Issuer outstanding at current size", "10000"));
    }

    [Fact]
    public void W04()
    {
        F4();
        Check(Run(Pool(Pledge with { Quantity = 25, Kind = "sale" }) with { Settled = 100 }, "K"), ("sale free", "75"));
        Check(Run(Pool() with { Settled = 75 }, "K"), ("sale free", "75"));
    }

    [Fact]
    public void W05()
    {
        var loan = Run(Loan with { Receipts = [new("receipt", Date, 1500, 0, 600, 700, 200, 0)] }, "G");
        var fund = Run(OpenCall(700) with { Movements = [Payment(700)] }, "H");
        Check(loan, ("Principal", "1199300"), ("Escrow", "200"));
        Check(fund, ("Qualifying funded", "700"));
        (Value(loan, "Received") + Value(fund, "Bank movement")).Should().Be(800);
    }

    [Fact]
    public void W06()
    {
        var before = Value(Run(Fund(), "H"), "Bank movement");
        var now = Run(Fund(Payment(70)), "H");
        var balance = 1000 + Value(now, "Bank movement") - before;
        balance.Should().Be(930);
        (balance - Value(now, "Due including fees")).Should().Be(880);
        Check(now, ("Uncalled", "580"));
    }

    [Fact]
    public void W07()
    {
        var mark = Snapshot(Lot with { RemainingCleanMark = 953 }, revision: 2);
        var notice = Snapshot(OpenCall(30), "H", 2) with { Known = Known.AddHours(2) };
        foreach (var hour in new[] { 0, 1, 2, 0 })
        {
            var cutoff = Known.AddHours(hour);
            Check(Replay(cutoff, mark, Snapshot(Lot)), ("Policy overlay", hour < 1 ? "-18" : "-15"));
            Check(Replay(cutoff, notice, Snapshot(OpenCall(50), "H")), ("Open", hour < 2 ? "50" : "30"));
            E1();
            G1();
            K1();
        }
    }

    [Fact]
    public async Task W08()
    {
        var usd = Snapshot(OpenCall(100), "H");
        var cad = usd with { Scope = usd.Scope with { Account = "B", Currency = "CAD" }, Source = "private-cad" };
        var source = new ReplaySource([usd]);
        var reader = new ReviewReader([new("operator", usd.Scope, "agreement"), new("second", cad.Scope, "agreement")], source);
        var a = await reader.ReadAsync("operator", usd.Scope, Date, Known, default);
        source.History = [cad];
        var b = await reader.ReadAsync("second", cad.Scope, Date, Known, default);
        foreach (var result in new[] { a, b })
            result!.Lines.Single(x => x.Label == "Open").Value.Should().Be("100");
        JsonSerializer.Serialize(a).Should().NotContain("private-cad");
        source.AfterRead = () => throw new InvalidOperationException("Denied scope reached detail");
        (await reader.ReadAsync("operator", cad.Scope, Date, Known, default)).Should().BeNull();
        (await reader.ReadAsync("second", usd.Scope, Date, Known, default)).Should().BeNull();
        (await reader.ReadAsync("operator", usd.Scope with { Currency = "CAD" }, Date, Known, default)).Should().BeNull();
    }

    [Fact]
    public void W09()
    {
        var a = Snapshot(Lot);
        var conflict = Snapshot(Lot with { RemainingCleanMark = 1 });
        Action read = () => Replay(Known, a, conflict, a);
        read.Should().Throw<InvalidDataException>();
        var x = new Receipt("one", Date, 700, 0, 0, 700, 0, 0);
        Check(Run(Loan with { Receipts = [x, x, x with { Id = "two" }] }, "G"), ("Received", "1400"));
    }

    internal sealed class ReplaySource(ReviewSnapshot[] history) : IReviewSource
    {
        public ReviewSnapshot[] History { get; set; } = history;
        public Action? AfterRead { get; set; }

        public Task<ReviewResult> ReadAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
        {
            var snapshot = Review.Select(History, grant.Scope, date, cutoff);
            var lines = Review.Calculate(snapshot, ct, cutoff).Lines;
            AfterRead?.Invoke();
            return Task.FromResult(new ReviewResult(snapshot, cutoff, lines));
        }
    }

    [Fact]
    public async Task W10()
    {
        var a = Snapshot(Lot);
        var b = Snapshot(Lot with { RemainingCleanMark = 953 }, revision: 2);
        var source = new ReplaySource([a]);
        var reader = new ReviewReader([new("operator", Scope, "lot")], source);
        var old = await reader.ReadAsync("operator", Scope, Date, b.Known, default);
        source.AfterRead = () => source.History = [b, a];
        var mixed = () => reader.ReadAsync("operator", Scope, Date, b.Known, default);
        await mixed.Should().ThrowAsync<ReviewChangedException>();
        var latest = await reader.ReadAsync("operator", Scope, Date, b.Known, default);
        old!.Lines.Should().Contain(x => x.Label == "Policy overlay" && x.Value == "-18");
        latest!.Lines.Should().Contain(x => x.Label == "Policy overlay" && x.Value == "-15");
    }

    [Fact]
    public void W11()
    {
        E6();
        F7();
        G4();
        K7();
        Check(Run(Fund(Return with { Kind = "unknown", Reinstatement = 0 }), "H"),
            ("Unclassified", "40"), ("Bank movement", "-260"), ("DPI", "Missing evidence"));
    }

    [Fact]
    public async Task W12()
    {
        var cases = new[] { Snapshot(Series, "E"), Snapshot(Lot), Snapshot(Loan, "G"),
            Snapshot(Fund(), "H"), Snapshot(Pool(Pledge), "K") };
        foreach (var item in cases)
        {
            var before = JsonSerializer.Serialize(item);
            Action cancelled = () => Review.Calculate(item, new CancellationToken(true));
            cancelled.Should().Throw<OperationCanceledException>();
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Review.Calculate(item, default))));
            results[0].Lines.Should().Equal(results[1].Lines);
            JsonSerializer.Serialize(item).Should().Be(before);
        }
    }

    [Fact]
    public void GeneratedConservation()
    {
        for (int i = 1; i < 100; i++)
        {
            var series = Omissions();
            var transfer = series.History.Select(p => p with { DeclaredPerShare = i / 1000m }).ToArray();
            var issuer = Run(series with { History = transfer }, "E");
            Value(issuer, "Issuer outstanding at current size").Should().Be(15000);
            Value(issuer, "Issuer accumulation at current size").Should().Be(15000 - 40 * i);
            var sale = Run(Lot with { Sold = i, RemainingCleanMark = null });
            (Value(sale, "Closing cost") - Value(sale, "Disposed basis")).Should().Be(968);
            var fund = Run(Fund(Payment(i)), "H");
            (Value(fund, "Uncalled") + Value(fund, "Open")).Should().Be(Value(fund, "Unfunded"));
            var inventory = Run(Pool(Pledge with { Quantity = i }, Cover), "K");
            (Value(inventory, "sale unavailable") + Value(inventory, "sale free")).Should().Be(10000);
            var loan = Run(Loan with { Maturity = i }, "G");
            (Value(loan, "Regular principal total") + Value(loan, "Contract balloon")).Should().Be(1200000);
        }
    }

    [Fact]
    public void BoundaryProfiles()
    {
        var floating = Series with { Index = "reset", Transition = Date, SpreadBp = 250, Cap = .06m };
        foreach (var delta in new[] { -1, 0, 1 })
        {
            var quarter = Run(floating with { NextFixing = .035m + delta / 10000m }, "E");
            Value(quarter, "Next quarter").Should().Be(delta < 0 ? 3743.75m : 3750);
            var loan = Run(Loan with { Nominal = .1m, NormalizedNoi = 150000 + delta }, "G");
            Check(loan, ("Modeled coverage", delta < 0 ? "Breach" : "Pass"));
            var capital = Run(OpenCall(1000 + delta), "H");
            Value(capital, "Uncalled").Should().Be(-delta);
            var calls = Run(Pool() with { Settled = 100 + delta }, "K");
            Value(calls, "Additional calls").Should().Be(delta < 0 ? 0 : 1);
            var sold = Run(Lot with { Sold = 100, RemainingCleanMark = null, Proceeds = 968 + delta });
            Value(sold, "Realized sale").Should().Be(delta);
            Value(sold, "Closing cost").Should().Be(0);
        }
    }

    [Fact]
    public void LeapMonthEndAndFinalPrincipal()
    {
        var loan = Loan with
        {
            FirstDue = new DateOnly(2024, 1, 31),
            Original = 100,
            Nominal = 0,
            InterestOnly = 0,
            Amortization = 3,
            Maturity = 3
        };
        var schedule = loan.Schedule(default).ToArray();
        schedule.Select(x => x.Day).Should().Equal(new DateOnly(2024, 1, 31), Date, new DateOnly(2024, 3, 31));
        schedule.Select(x => x.Principal).Should().Equal(33.33m, 33.33m, 33.34m);
        foreach (var cash in new[] { 99.99m, 100m, 100.01m })
        {
            var paid = loan with { Receipts = [new("receipt", Date, cash, 0, 0, cash, 0, 0)] };
            if (cash <= 100)
                Value(Run(paid, "G"), "Principal").Should().Be(100 - cash);
            else
            {
                Action excess = () => Run(paid, "G");
                excess.Should().Throw<InvalidDataException>();
            }
        }
    }

    [Fact]
    public void RejectBrokenHistoryAndUnsupportedTerms()
    {
        Action gap = () => Replay(Known.AddDays(1), Snapshot(Lot, revision: 2));
        Action yieldMismatch = () => Run(Lot with { AnnualYield = .06m });
        Action sharedLien = () => Run(Loan with { SoleFirstLien = false }, "G");
        Action ratio = () => Run(Series with { UnitsPerShare = 0 }, "E");
        foreach (var invalid in new[] { gap, yieldMismatch, sharedLien, ratio })
            invalid.Should().Throw<InvalidDataException>();
        Check(Run(Pool() with { SingleStock = false }, "K"), ("Additional calls", "Unsupported deliverable"));
    }
}
