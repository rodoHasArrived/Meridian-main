using FluentAssertions;
using Meridian.Execution.Sdk;
using QuickFix.Fields;
using Xunit;
using static Meridian.Connectivity.Fix.Tests.FixTestMessages;

namespace Meridian.Connectivity.Fix.Tests;

public sealed class FixExecutionReportAdmissionTests
{
    private static readonly DateTimeOffset Received = new(BaseTime.AddSeconds(1));
    private readonly FixExecutionReportAdmission _admission = new(Options());

    [Fact]
    public void Trade_IsAdmittedWithExactDecimalEconomicsAndProvenance()
    {
        var result = _admission.Admit(Trade("E1", lastQty: 0.0001m, lastPx: 123456.78901234m), Received);

        result.IsAdmitted.Should().BeTrue(result.RejectionReason);
        var r = result.Record!;
        r.Kind.Should().Be(FixExecutionKind.Trade);
        r.LastQty.Should().Be(0.0001m);
        r.LastPx.Should().Be(123456.78901234m);
        r.Side.Should().Be(OrderSide.Buy);
        r.Currency.Should().Be("USD");
        r.Commission.Should().Be(1.25m);
        r.Venue.Should().Be("XNAS");
        r.TransactTimeUtc.Should().Be(new DateTimeOffset(BaseTime));
        r.SenderCompId.Should().Be("BROKER");
        r.MsgSeqNum.Should().Be(2UL);
    }

    [Fact]
    public void SellShort_IsSellWithShortFlag()
    {
        var r = _admission.Admit(Trade("E1", side: Side.SELL_SHORT), Received).Record!;
        r.Side.Should().Be(OrderSide.Sell);
        r.IsShortSale.Should().BeTrue();
    }

    public static TheoryData<string, Func<QuickFix.FIX44.ExecutionReport>, string> Rejections => new()
    {
        { "missing account", () => Trade("E1", account: null), "Account (1) is absent" },
        { "other account", () => Trade("E1", account: "SOMEONE-ELSE"), "is not the configured account" },
        { "missing currency", () => Trade("E1", currency: null), "Currency (15) is absent" },
        { "other currency", () => Trade("E1", currency: "EUR"), "no FX conversion" },
        { "zero quantity", () => Trade("E1", lastQty: 0m), "LastQty (32)" },
        { "negative price", () => Trade("E1", lastPx: -1m), "LastPx (31)" },
        { "cross side", () => Trade("E1", side: Side.CROSS), "no unambiguous buy/sell" },
        { "future timestamp", () => Trade("E1", transactTime: BaseTime.AddHours(1)), "clock-skew" },
        { "negative commission", () => Trade("E1", commission: -0.01m), "Commission (12)" },
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public void AmbiguousOrIncompatibleReports_AreRejectedWithAReason(string caseName, Func<QuickFix.FIX44.ExecutionReport> build, string expected)
    {
        var result = _admission.Admit(build(), Received);

        result.IsAdmitted.Should().BeFalse(caseName);
        result.RejectionReason.Should().Contain(expected);
    }

    [Fact]
    public void Fix42FillExecType_IsRejectedRatherThanGuessed()
    {
        var report = Trade("E1");
        report.Set(new ExecType('2'));
        _admission.Admit(report, Received).RejectionReason.Should().Contain("FIX 4.2");
    }

    [Fact]
    public void MissingTransactTime_IsRejected()
    {
        var report = Trade("E1");
        report.RemoveField(Tags.TransactTime);
        _admission.Admit(report, Received).RejectionReason.Should().Contain("60");
    }

    [Fact]
    public void CorrectionOrBustWithoutExecRefId_IsRejected()
    {
        var bust = Bust("E2", "E1");
        bust.RemoveField(Tags.ExecRefID);
        _admission.Admit(bust, Received).RejectionReason.Should().Contain("ExecRefID");
    }

    [Theory]
    [InlineData(CommType.PER_UNIT)]
    [InlineData(CommType.PERCENT)]
    public void NonAbsoluteCommission_IsReportedAsUnknownNotConverted(char commType)
    {
        var r = _admission.Admit(Trade("E1", commission: 0.005m, commType: commType), Received).Record!;
        r.Commission.Should().BeNull();
        r.CommissionNote.Should().Contain("not absolute");
    }

    [Fact]
    public void ForeignCommissionCurrency_IsNotReportedInTradeCurrency()
    {
        var report = Trade("E1");
        report.Set(new CommCurrency("EUR"));
        var record = _admission.Admit(report, Received).Record!;
        record.Commission.Should().BeNull();
        record.CommissionNote.Should().Contain("EUR").And.Contain("USD");
    }

    [Fact]
    public void AbsentCommission_IsUnknownNotZero()
    {
        var r = _admission.Admit(Trade("E1", commission: null, commType: null), Received).Record!;
        r.Commission.Should().BeNull();
        r.CommissionNote.Should().Contain("not reported");
    }

    [Fact]
    public void OrderStatusReport_CarriesNoEconomics()
    {
        var r = _admission.Admit(Status("E0", ExecType.NEW, OrdStatus.NEW), Received).Record!;
        r.Kind.Should().Be(FixExecutionKind.OrderStatus);
        r.LastQty.Should().BeNull();
        r.LastPx.Should().BeNull();
    }

    [Fact]
    public void NonExecutionReport_IsRejected()
    {
        var msg = new QuickFix.FIX44.OrderCancelReject();
        Stamp(msg, 9);
        _admission.Admit(msg, Received).RejectionReason.Should().Contain("not an ExecutionReport");
    }
}
