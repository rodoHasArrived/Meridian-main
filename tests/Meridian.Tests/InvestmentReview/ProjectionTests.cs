using System.Text.Json;
using FluentAssertions;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static readonly DateOnly Date = new(2024, 2, 29);
    private static readonly DateTimeOffset Known = new(2024, 2, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly ReviewScope Scope = new("tenant", "company", "entity", "A", "asset-r1", "lot1", "USD", "F");
    private static readonly Bullet Lot = new("effective", "overlay", 960, 0, 100, .05m, 40, 968,
        1, 1, 0, 0, 0, 0, 0, 0, false, 950, 965, 950);

    private static ReviewSnapshot Snapshot(object facts, string family = "F", int revision = 1) =>
        new(Scope with { Family = family }, Date, Known.AddHours(revision - 1), "attestation", revision,
            revision == 1 ? null : revision - 1, "illustrative-v1", JsonSerializer.SerializeToElement(facts));

    private static Review Run(object facts, string family = "F") => Review.Calculate(Snapshot(facts, family), default);

    private static void Check(Review r, params (string Label, string Expected)[] expected)
    {
        foreach (var (label, value) in expected)
            r.Lines.Should().Contain(x => x.Label == label && x.Value == value);
    }

    [Fact]
    public void F1() => Check(Run(Lot with { Redeemed = true, RemainingCleanMark = null }),
        ("Effective income", "48"), ("Accretion", "8"), ("Before redemption", "968"), ("Closing cost", "0"));

    [Fact]
    public void F2() => Check(Run(Lot with { ApprovedCleanOpening = 1040, Coupon = 60, Redemption = 1032 }),
        ("Effective income", "52"), ("Accretion", "-8"));

    [Fact]
    public void F3() => Check(Run(Lot), ("Policy overlay", "-18"), ("Closing cost", "968"), ("Closing fair", "950"));

    [Fact]
    public void F4() => Check(Run(Lot with { Sold = 25, Proceeds = 250, RemainingCleanMark = null }),
        ("Disposed basis", "-242"), ("Realized sale", "8"), ("Closing cost", "726"));

    [Fact]
    public void F5() => Check(Run(Lot with { ApprovedCleanOpening = 980, PurchasedAccrued = 12, Redemption = 989 }),
        ("Acquisition cash out", "992"), ("Approved opening", "980"), ("Purchased accrued", "12"));

    [Fact]
    public void F6() => Check(Run(Lot), ("Cost unexplained", "-3"));

    [Fact]
    public void F7()
    {
        Check(Run(Lot with { RemainingCleanMark = null }), ("Closing cost", "968"), ("Fair unexplained", "Missing evidence"));
        Run(Lot with { ApprovedCleanOpening = null }).Lines.Should().NotContain(x => x.Label == "Cost unexplained");
    }

    private static Review Replay(DateTimeOffset cutoff, params ReviewSnapshot[] history) =>
        Review.Calculate(Review.Select(history, history[0].Scope, Date, cutoff), default);

    [Fact]
    public void F8()
    {
        var fix = Snapshot(Lot with { RemainingCleanMark = 953 }, revision: 2);
        Check(Replay(Known.AddDays(1), fix, Snapshot(Lot), fix), ("Policy overlay", "-15"));
        Check(Replay(Known, fix, Snapshot(Lot)), ("Policy overlay", "-18"));
    }
}
