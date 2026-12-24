using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Ui;

/// <summary>A payment becomes a journal only when the reviewer names the posted accrual it pays.</summary>
public sealed partial class BankJournalDraftTests
{
    [Fact]
    public async Task Payment_LinkedToAnAccrual_ClearsTheLiabilityOnceAndLeavesTheRestOpen()
    {
        var s = await StartPaymentAsync();
        var accrual = Accrue(s, 100m);
        var proposal = await DepositProposalAsync(s);
        proposal.CashSide.Should().Be(AccountingTemplateLineSideDto.Credit);
        var option = proposal.Settlements!.Should().ContainSingle().Subject;
        (option.Kind, option.Party, option.OpenAmount, option.DueDate).Should().Be(("Payable", "Accrued Expenses Payable", "100", s.H.Booking.AddDays(-40)));

        var request = await PaymentRequestAsync(s, option.Id);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;

        draft.ValidationIssues.Should().BeEmpty();
        draft.EntryType.Should().Be(ManualJournalEntryTypeDto.General);
        draft.Memo.Should().StartWith($"Payment of Audit fee April (accrued {s.H.Booking.AddDays(-40):yyyy-MM-dd}). ");
        draft.BankMovement!.Payable!.AccrualJournalEntryId.Should().Be(accrual);
        draft.Lines.Select(line => (line.Side, line.Amount, line.AccountPath, line.LedgerAccountFinancialAccountId)).Should().Equal(
            (AccountingTemplateLineSideDto.Debit, 40m, "Liabilities:Accrued expenses", "fund"),
            (AccountingTemplateLineSideDto.Credit, 40m, "Assets:Cash", s.H.Bank.AccountId.ToString("D")));
        (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).DraftAlreadyExisted.Should().BeTrue();
        s.H.RetainedCash.Should().BeEmpty("the journal itself keeps the bank line");

        var posted = await s.PostAsync(draft);
        PayableSettlements.FindOpen(s.Posted).Should().ContainSingle().Which.OpenAmount.Should().Be(60m);
        // A posted payment keeps its status when the accrual changes later.
        (await s.Workbench.ValidateDraftAsync(new(posted, "preparer", LedgerBookId: posted.LedgerBookId))).ValidationIssues
            .Should().NotContain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);

        await s.PostAsync(await s.ReverseAsync(posted), "reviewer", "controller");
        PayableSettlements.FindOpen(s.Posted).Should().ContainSingle().Which.OpenAmount.Should().Be(100m);
    }

    [Theory]
    [InlineData("none", "No posted fee or expense accrual")]
    [InlineData("too small", "No posted fee or expense accrual")]
    [InlineData("paid without a link", "No posted fee or expense accrual")]
    [InlineData("later", "No posted fee or expense accrual")]
    [InlineData("redemption", "No posted fee or expense accrual")]
    [InlineData("no account", "one account for each payable")]
    public async Task Payment_ThatNoOpenAccrualExplains_StaysBlockedWithTheReason(string problem, string reason)
    {
        var s = await StartPaymentAsync();
        switch (problem)
        {
            case "too small":
                Accrue(s, 39.99m);
                break;
            case "paid without a link":
                Accrue(s, 100m);
                Accrue(s, -61m);
                break;
            case "later":
                Accrue(s, 100m, daysBefore: -1);
                break;
            case "redemption":
                Accrue(s, 100m, account: LedgerAccounts.RedemptionPayableFor("investor"));
                break;
            case "no account":
                Accrue(s, 100m, account: LedgerAccounts.ManagementFeePayableFor("fund"));
                break;
        }

        var review = await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default);

        review.Proposal.Should().BeNull();
        review.BlockedReason.Should().Contain(reason);
    }

    [Fact]
    public async Task Payment_WithoutAChosenAccrualOrAfterAnotherPayment_SavesNothing()
    {
        var s = await StartPaymentAsync();
        Accrue(s, 100m);
        var request = await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id);
        foreach (var settlement in new[] { null, "payable:unknown", "capital-call:call-1:a" })
            await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request with { SettlementId = settlement }, "preparer"))
                .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*Select one of the open items*");

        Accrue(s, -10m);
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed after this proposal*");
        (await s.Drafts.ListAsync("fund")).Should().BeEmpty();
    }

    [Fact]
    public async Task PaymentDraft_EditedToAnotherAccountOrOverpaid_CannotBeApproved()
    {
        var s = await StartPaymentAsync();
        Accrue(s, 100m);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope,
            await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id), "preparer")).Draft;
        foreach (var lines in new[]
                 {
                     draft.Lines.Select(line => line.Side == AccountingTemplateLineSideDto.Debit ? line with { AccountPath = "Expenses:Bank fees" } : line).ToArray(),
                     draft.Lines.Select(line => line.Side == AccountingTemplateLineSideDto.Debit ? line with { LedgerAccountFinancialAccountId = "other" } : line).ToArray()
                 })
            (await s.Workbench.ValidateDraftAsync(new(draft with { Lines = lines }, "preparer", LedgerBookId: draft.LedgerBookId)))
                .ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-changed");

        var submitted = await s.SubmitAsync(draft, "preparer");
        Accrue(s, -61m);
        await s.Awaiting(x => x.ApproveAsync(submitted)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");
    }

    private async Task<Scenario> StartPaymentAsync()
    {
        var s = await StartAsync("Payment", "-40", "payment", valueDays: 1);
        s.H.Chart = s.H.Chart with
        {
            ChartOfAccounts = [.. s.H.Chart.ChartOfAccounts, new("accrued", "Liabilities:Accrued expenses", "Accrued Expenses Payable", "Liability")]
        };
        return s;
    }

    /// <summary>Posts an accrual, or with a negative amount a payment that names none.</summary>
    private static Guid Accrue(Scenario s, decimal amount, int daysBefore = 40, LedgerAccount? account = null)
    {
        var id = Guid.NewGuid();
        var date = s.H.Booking.AddDays(-daysBefore);
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        s.Posted.Add(new(new JournalEntry(id, at, "Audit fee April",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.FundOperatingExpenseFor("fund"), Math.Max(amount, 0m), Math.Max(-amount, 0m), "Audit fee April"),
            new LedgerEntry(Guid.NewGuid(), id, at, account ?? LedgerAccounts.AccruedExpensesPayableFor("fund"), Math.Max(-amount, 0m), Math.Max(amount, 0m), "Audit fee April")
        ], new JournalEntryMetadata(EffectiveDate: date)), s.H.Item.LedgerBookId!.Value, Guid.NewGuid(), Guid.NewGuid(), null, 1, at));
        return id;
    }

    private static async Task<PrepareReconciliationBreakAdjustmentRequest> PaymentRequestAsync(Scenario s, string settlementId) =>
        (await s.RequestAsync(null)) with { SettlementId = settlementId };
}
