using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Pins the two order facts the OMS, the broker adapters, the live strategy session and the
/// pre-trade rules all read from <c>Meridian.Execution.Sdk</c>: whether a status is terminal, and
/// how many units of the underlying one option contract controls. Expected values are written out
/// by hand so the tests do not restate the implementation. The agreement between admission sizing
/// and the pre-trade notional rule is pinned in <c>Risk/OptionContractSizingAgreementTests</c>.
/// </summary>
public sealed class OrderLifecycleSharedFactsTests
{
    [Theory]
    [InlineData(OrderStatus.PendingNew, false)]
    [InlineData(OrderStatus.Accepted, false)]
    [InlineData(OrderStatus.PartiallyFilled, false)]
    [InlineData(OrderStatus.Filled, true)]
    [InlineData(OrderStatus.PendingCancel, false)]
    [InlineData(OrderStatus.Cancelled, true)]
    [InlineData(OrderStatus.Rejected, true)]
    [InlineData(OrderStatus.Expired, true)]
    [InlineData(OrderStatus.AwaitingApproval, false)]
    [InlineData(OrderStatus.Interrupted, true)]
    public void IsTerminal_ClassifiesEachStatus(OrderStatus status, bool expected)
    {
        Assert.Equal(expected, OrderStatusFacts.IsTerminal(status));
    }

    [Fact]
    public void IsTerminal_TableCoversEveryStatus_SoANewStatusMustBeClassifiedDeliberately()
    {
        // A status added to the enum must be added to the table above; otherwise it would be
        // treated as still working (or finished) without anyone having decided which.
        Assert.Equal(10, Enum.GetValues<OrderStatus>().Length);
    }

    [Fact]
    public void IsTerminal_KeepsAnOrderAwaitingCancelConfirmationWorking()
    {
        // The broker may still fill an order whose cancel is unconfirmed. Treating it as finished
        // would let its id be reused and its late fill be dropped.
        Assert.False(OrderStatusFacts.IsTerminal(OrderStatus.PendingCancel));
        Assert.False(OrderStatusFacts.IsTerminal(OrderStatus.PartiallyFilled));
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData("10", 10)]
    [InlineData("1,000", 1000)]
    [InlineData(" 50 ", 50)]
    [InlineData("0.5", 0.5)]
    [InlineData("0", 100)]
    [InlineData("-100", 100)]
    [InlineData("", 100)]
    [InlineData(null, 100)]
    [InlineData("abc", 100)]
    [InlineData("1e1", 100)]
    public void ResolveMultiplier_ReadsADeclaredPositiveNumber_AndOtherwiseAssumesOneHundred(
        string? declared, double expected)
    {
        var contract = new OptionContractIdentity { Multiplier = declared };

        Assert.Equal((decimal)expected, OptionContractSizing.ResolveMultiplier(contract));
    }

    [Fact]
    public void ResolveMultiplier_TreatsAnOrderWithoutOptionIdentityAsOneUnitPerUnit()
    {
        Assert.Equal(1m, OptionContractSizing.ResolveMultiplier(null));
        Assert.Equal(100m, OptionContractSizing.DefaultContractMultiplier);
    }
}
