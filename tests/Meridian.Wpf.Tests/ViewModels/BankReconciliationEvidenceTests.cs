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
        var classified = proof with
        {
            Classifications = [new(proof.StatementLineIds.Single(), new(2026, 5, 30), new(2026, 5, 31),
                proof.StatementTotal!, "Bank fee", "bank-class-uncorroborated-v1", "Confirm the amount.", true)]
        };
        FundLedgerViewModel.DescribeBankEvidence(classified).Should().Contain("Amounts disagree")
            .And.Contain("Bank fee · Review required").And.Contain("9007199254740992.123456 USD")
            .And.Contain("Confirm the amount.").And.Contain("bank-class-uncorroborated-v1")
            .And.Contain("Difference 0.000001").And.Contain("9007199254740992.123455")
            .And.Contain(receipt.ToString()).And.Contain(ledger.ToString());
    }

    [Fact]
    public void StaleStatement_RecommendsReconciliationEvenWhenAllMovementsOriginallyMatched()
    {
        FundLedgerViewModel.DescribeBankReview(new(Guid.NewGuid(), "digest", false, 3, 3, 1, 0)
        {
            Categories = [new("Payment", 3, 3)]
        }).Should().Contain("Resume the statement report").And.Contain("3 matched to the ledger")
            .And.Contain("Payment · 3 total · 3 for classification review").And.NotContain("Current comparison");
    }
}
