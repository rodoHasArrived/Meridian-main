using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;

namespace Meridian.Tests.Application.Reconciliation.CashTransfers;

public sealed class BrokerCashTransferTypesTests
{
    private static readonly Guid Account = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    [Theory]
    [InlineData("CSD", "CashDeposit")]
    [InlineData("csw", "CashWithdrawal")]
    [InlineData(" TRANS ", "CashTransfer")]
    [InlineData("ACATC", "AcatsCash")]
    [InlineData("JNLC", "CashJournal")]
    [InlineData("JNL", "CashJournal")]
    [InlineData("CashDeposit", "CashDeposit")]
    [InlineData("cashwithdrawal", "CashWithdrawal")]
    public void TryClassify_TransferTypes_AreRecognised(string type, string expected)
    {
        BrokerCashTransferTypes.TryClassify(type, out var label).Should().BeTrue();
        label.Should().Be(expected);
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("DIV")]
    [InlineData("FEE")]
    [InlineData("MarginInterest")]
    [InlineData("CashDividend")]
    [InlineData("SecurityTransfer")]
    [InlineData("ACATS")]
    [InlineData("4")]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void TryClassify_AnythingElse_IsNotATransfer(string? type)
    {
        // "4" is the numeric value of CashDeposit; a number is not a type name.
        BrokerCashTransferTypes.TryClassify(type, out var label).Should().BeFalse();
        label.Should().BeNull();
    }

    [Fact]
    public void FromBrokerageSync_Deposit_IsATypedMovementDatedAsTheBrokerReported()
    {
        var movement = CashMovementObservation.FromBrokerageSync(Account, new FundAccountBrokerageCashTransactionDto(
            "20260630::csd-1", "CSD", 250_000m, "USD", new DateTimeOffset(2026, 6, 30, 20, 30, 0, TimeSpan.FromHours(-4)), Description: "Wire deposit"));

        movement.Should().NotBeNull();
        movement!.DeclaredTransfer.Should().BeTrue();
        movement.Source.Should().Be(CashMovementSource.BrokerageSync);
        movement.Amount.Should().Be(250_000m);
        movement.TypeLabel.Should().Be("CashDeposit");
        movement.ExternalId.Should().Be("20260630::csd-1");
        movement.BookingDate.Should().Be(new DateOnly(2026, 6, 30), "20:30 in New York on 30 June is 30 June, though it is 1 July in UTC");
    }

    [Theory]
    [InlineData("DIV", null)]
    [InlineData("INT", null)]
    [InlineData("JNLC", "AAPL")]
    public void FromBrokerageSync_IncomeOrARowNamingASecurity_IsNotAMovement(string type, string? symbol)
    {
        CashMovementObservation.FromBrokerageSync(Account, new FundAccountBrokerageCashTransactionDto(
            "id-1", type, 12m, "USD", new DateTimeOffset(2026, 6, 30, 14, 0, 0, TimeSpan.Zero), symbol)).Should().BeNull();
    }
}
