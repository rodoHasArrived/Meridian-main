using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static Claim Pledge => new("lien", "custody", "pledge", 0, 2000, 0, null, ["sale", "pledge", "cover"], false);
    private static Claim Cover => Pledge with { Transaction = "option", Kind = "cover", Start = 2000, Quantity = 3000 };
    private static Inventory Pool(params Claim[] claims) => new("owner", "A", "location", "lot1", 10000, 0, null,
        "gross", claims, 100, true, Enumerable.Repeat("allowed", 6).ToArray(), Known.AddDays(1));

    [Fact]
    public void K1() => Check(Run(Pool(Pledge, Cover), "K"), ("sale free", "5000"), ("Additional calls", "50"));

    [Fact]
    public void K2() => Check(Run(Pool(Pledge, Cover, Pledge with
    {
        Transaction = "order",
        Kind = "sale",
        Start = 5000,
        Quantity = 125
    }), "K"), ("sale free", "4875"), ("Additional calls", "48"), ("Remainder", "75"));

    [Fact]
    public void K3()
    {
        Check(Run(Pool(Pledge, Pledge with { Source = "broker" }), "K"), ("sale free", "8000"));
        Check(Run(Pool(Pledge with { Transaction = "" }), "K"), ("Capacity", "Unknown overlap"));
    }

    [Fact]
    public void K4() => Check(Run(Pool(Pledge with { AlreadyNetted = true }, Cover) with
    {
        ProviderAvailable = 8000,
        Basis = "net"
    }, "K"), ("sale free", "5000"));

    [Fact]
    public void K5() => Check(Run(Pool() with { Settled = 1000, Deliverable = 150 }, "K"),
        ("Additional calls", "6"), ("Remainder", "100"));

    [Fact]
    public void K6() => Check(Run(Pool(Pledge with { Quantity = 1000 }) with { Settled = 900 }, "K"),
        ("sale deficit", "100"), ("sale free", "0"));

    [Fact]
    public void K7()
    {
        Check(Run(Pool() with { Permissions = ["denied"] }, "K"), ("sale free", "10000"), ("Permission evidence", "Blocked"));
        Check(Run(Pool() with { ValidUntil = Known }, "K"), ("Permission evidence", "Unverified"));
    }

    [Fact]
    public void K8()
    {
        var a = Snapshot(Pool(Pledge with { Released = 500 }), "K");
        var b = Snapshot(Pool(Pledge with { Released = 200 }), "K", 2);
        Check(Replay(Known, a, b), ("sale free", "8500"));
        Check(Replay(b.Known, a, b), ("sale free", "8200"));
    }
}
