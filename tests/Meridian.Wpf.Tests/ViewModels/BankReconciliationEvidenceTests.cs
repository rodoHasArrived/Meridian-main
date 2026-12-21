using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class BankReconciliationEvidenceTests
{
    [Fact]
    public void BankComparison_KeepsSignedResidualAndIndependentIdentifiers()
    {
        var receipt = Guid.NewGuid();
        var ledger = Guid.NewGuid();
        var proof = new BankActivityMatchEvidence("bank-transaction-id-v1", "AmountConflict", 1, Guid.NewGuid(),
            "USD", Guid.NewGuid(), Guid.NewGuid(), 2, [Guid.NewGuid()],
            [new(receipt, Guid.NewGuid(), Guid.NewGuid(), 3, new(2026, 5, 31), "9007199254740992.123455")],
            [ledger], "9007199254740992.123456", "9007199254740992.123455", "0.000001", "digest");
        FundLedgerViewModel.DescribeBankEvidence(proof).Should().Contain("Amounts disagree")
            .And.Contain("Difference 0.000001").And.Contain("9007199254740992.123455")
            .And.Contain(receipt.ToString()).And.Contain(ledger.ToString());
    }

    [Fact]
    public void StaleStatement_RecommendsReconciliationEvenWhenAllMovementsOriginallyMatched()
    {
        FundLedgerViewModel.DescribeBankReview(new(Guid.NewGuid(), "digest", false, 3, 3, 1, 0))
            .Should().Contain("Resume the statement report").And.Contain("3 matched to the ledger").And.NotContain("Current comparison");
    }
}
