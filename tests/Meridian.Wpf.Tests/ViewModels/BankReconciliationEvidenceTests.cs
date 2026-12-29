using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Ledger;
using Meridian.Wpf.Models;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class BankReconciliationEvidenceTests
{
    [Fact]
    public void BankProposal_DescribesBothLegsAndPreservesExactNativeAmounts()
    {
        var item = new ReconciliationBreakQueueItem("case", "run", "bank", ReconciliationBreakCategory.CashMismatch,
            ReconciliationBreakQueueStatus.Open, 0, "missing", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        {
            BankProposal = new("fingerprint", "Bank fee", "bank-class-fee-v1", Guid.NewGuid(), Guid.NewGuid(),
                new DateOnly(2026, 5, 19), "9007199254740992.123456", "USD", AccountingTemplateLineSideDto.Credit,
                "Assets:Cash", ["Expenses:Bank fees"], "v1")
        };
        FundLedgerViewModel.DescribeBankProposal(item).Should().Contain("Bank fee")
            .And.Contain("Credit 9007199254740992.123456 USD · Assets:Cash")
            .And.Contain("Debit 9007199254740992.123456 USD").And.Contain("Expenses:Bank fees");
        FundLedgerViewModel.DescribeBankProposal(item with { BankProposal = null }).Should().NotContain("Assets:Cash");
    }

    [Fact]
    public void SelectedBankCase_KeepsAuthorizedActionsAndRejectsStaleOrCrossFundDetails()
    {
        var at = DateTimeOffset.UnixEpoch;
        var row = new FundReconciliationBreakQueueRow("case", "run", "Bank", "Bank fee", ReconciliationBreakQueueStatus.Open,
            "Open", "", "Cash", 0m, "unknown", "missing", "ops", at, "now", at, "now")
        { Version = 7, HasBankEvidence = true };
        var bank = new BankActivityMatchEvidence("rule", "Confirmed", 1, Guid.NewGuid(), "USD", Guid.NewGuid(),
            Guid.NewGuid(), 1, [Guid.NewGuid()], [], [], "-20", "-20", "0", "digest");
        var item = new ReconciliationBreakQueueItem("case", "run", "Bank", ReconciliationBreakCategory.CashMismatch,
            ReconciliationBreakQueueStatus.Open, 0, "missing", null, at, at)
        {
            FundProfileId = "fund",
            Version = 7,
            PermittedCommands = [new("TransitionStatus", true, null), new("Resolve", false, "Review required")],
            StatementEvidence = new("run", "digest", new("policy", 1, new(2026, 5, 31), "hash"),
                new("Unmatched", "missing", null, "Net amount", [], [], [], []) { BankActivity = bank })
        };
        var detail = FundLedgerViewModel.BankCaseDetail(row, item, "fund");
        detail!.SupportsBreakActions.Should().BeTrue();
        detail.BankCase.Should().BeSameAs(item);
        FundLedgerViewModel.AllowsBreakCommand(row, detail, "TransitionStatus").Should().BeTrue();
        FundLedgerViewModel.AllowsBreakCommand(row, detail, "Resolve").Should().BeFalse();
        FundLedgerViewModel.BankCaseDetail(row, item with { Version = 8 }, "fund").Should().BeNull();
        FundLedgerViewModel.BankCaseDetail(row, item, "foreign").Should().BeNull();
        FundLedgerViewModel.AllowsBreakCommand(row with { BreakId = "another" }, detail, "TransitionStatus").Should().BeFalse();
    }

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
