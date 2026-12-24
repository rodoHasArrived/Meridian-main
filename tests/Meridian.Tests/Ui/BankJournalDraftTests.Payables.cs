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
    [InlineData("other entity", "another legal entity")]
    [InlineData("other entity's book", "another legal entity")]
    [InlineData("paid by hand earlier", "may already record this payment")]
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
            case "other entity":
                s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();
                Accrue(s, 100m, entity: Guid.NewGuid());
                break;
            case "other entity's book":
                s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();
                s.H.Chart = s.H.Chart with
                {
                    LedgerBooks = [s.H.Chart.LedgerBooks[0] with
                    { FundStructureNodeId = Guid.NewGuid(), FundStructureNodeKind = Meridian.Contracts.FundStructure.FundStructureNodeKindDto.Entity }]
                };
                Accrue(s, 100m);
                break;
            case "paid by hand earlier":
                // Two equal invoices. A check written for one of them clears eleven days later.
                Accrue(s, 40m);
                Accrue(s, 40m, daysBefore: 30);
                PayByHand(s, 40m, daysBefore: 11, reference: "settlement:fund:management-fee:20260520");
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
    public async Task Payment_WithHandEntriesThatAreDifferentCash_IsStillOffered()
    {
        var s = await StartPaymentAsync();
        var entity = Guid.NewGuid();
        s.H.Entities[s.H.Bank.AccountId] = entity;
        Accrue(s, 40m, daysBefore: 60);
        var open = Accrue(s, 40m, daysBefore: 20, entity: entity);
        Accrue(s, 40m, account: LedgerAccounts.ManagementFeePayableFor("fund"));
        PayByHand(s, 40m, daysBefore: 31);
        PayByHand(s, 40m, daysBefore: 3, entity: Guid.NewGuid());

        var option = (await DepositProposalAsync(s)).Settlements!.Should().ContainSingle("the fee has no chart account, which does not hold up the rest").Subject;
        option.Id.Should().Contain(open.ToString("D"));
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await PaymentRequestAsync(s, option.Id), "preparer")).Draft;
        draft.EntityId.Should().Be(entity.ToString("D"));
        draft.ValidationIssues.Should().BeEmpty();

        PayByHand(s, 40m, daysBefore: -2);
        var validated = await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId));
        validated.ValidationIssues.Should().Contain(issue => issue.Message.Contains("may already record this payment"));
    }

    [Fact]
    public async Task PaymentDraft_WhenTheBankAccountMovesToAnotherEntity_CannotBeSubmitted()
    {
        var s = await StartPaymentAsync();
        var entity = Guid.NewGuid();
        s.H.Entities[s.H.Bank.AccountId] = entity;
        Accrue(s, 100m, entity: entity);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope,
            await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id), "preparer")).Draft;
        s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();

        (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId))).ValidationIssues
            .Should().Contain(issue => issue.Code == "manual-je.bank-payable-entity");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PaymentDraft_ThatCanNoLongerSettleItsAccrual_CanBeRejectedWhereItStands(bool approved, bool entityChanged)
    {
        var s = await StartPaymentAsync();
        var entity = Guid.NewGuid();
        s.H.Entities[s.H.Bank.AccountId] = entity;
        Accrue(s, 100m, entity: entity);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope,
            await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id), "preparer")).Draft;
        if (approved)
            draft = await s.ApproveAsync(await s.SubmitAsync(draft, "preparer"));
        if (entityChanged)
            s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();
        else
            Accrue(s, -61m);

        (await s.RejectAsStandsAsync(draft)).Status.Should().Be(ManualJournalEntryStatusDto.Rejected);
    }

    [Fact]
    public async Task Payment_LinkedToTheWrongAccrual_IsLinkedAgainOnlyAfterThatJournalIsRejected()
    {
        var s = await StartPaymentAsync();
        var (wrong, right) = (Accrue(s, 100m), Accrue(s, 70m, daysBefore: 20));
        var options = (await DepositProposalAsync(s)).Settlements!;
        var request = await PaymentRequestAsync(s, options[0].Id);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;
        draft.BankMovement!.Payable!.AccrualJournalEntryId.Should().Be(wrong);
        request = request with { SettlementId = options[1].Id };
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already links this case to another open item*");
        await s.RejectAsync(draft);

        var again = (await s.Adjustments.PrepareAsync(s.Scope, request with { ExpectedVersion = (await CaseAsync(s, "case")).Version }, "preparer")).Draft;

        (again.JournalEntryId, again.Status).Should().Be((draft.JournalEntryId, ManualJournalEntryStatusDto.Draft));
        again.BankMovement!.Payable!.AccrualJournalEntryId.Should().Be(right);
        again.ValidationIssues.Should().BeEmpty();
        await s.PostAsync(again);
        PayableSettlements.FindOpen(s.Posted).Select(payable => payable.OpenAmount).Should().Equal(100m, 30m);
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
    private static Guid Accrue(Scenario s, decimal amount, int daysBefore = 40, LedgerAccount? account = null, Guid? entity = null)
    {
        var id = Guid.NewGuid();
        var date = s.H.Booking.AddDays(-daysBefore);
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        s.Posted.Add(new(new JournalEntry(id, at, "Audit fee April",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.FundOperatingExpenseFor("fund"), Math.Max(amount, 0m), Math.Max(-amount, 0m), "Audit fee April"),
            new LedgerEntry(Guid.NewGuid(), id, at, account ?? LedgerAccounts.AccruedExpensesPayableFor("fund"), Math.Max(-amount, 0m), Math.Max(amount, 0m), "Audit fee April",
                entity is { } id2 ? new LedgerLineDimensionSet(EntityId: id2.ToString("D")) : null)
        ], new JournalEntryMetadata(EffectiveDate: date)), s.H.Item.LedgerBookId!.Value, Guid.NewGuid(), Guid.NewGuid(), null, 1, at));
        return id;
    }

    /// <summary>Posts a cash payment the way a person enters it: no accrual, no bank account and no fund on the payable.</summary>
    private static void PayByHand(Scenario s, decimal amount, int daysBefore, string? reference = null, Guid? entity = null)
    {
        var id = Guid.NewGuid();
        var date = s.H.Booking.AddDays(-daysBefore);
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        s.Posted.Add(new(new JournalEntry(id, at, "Check",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Accrued Expenses Payable", LedgerAccountType.Liability), amount, 0m, "Check",
                entity is { } id2 ? new LedgerLineDimensionSet(EntityId: id2.ToString("D")) : null),
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset), 0m, amount, "Check")
        ], new JournalEntryMetadata(EffectiveDate: date, SettlementReference: reference)), s.H.Item.LedgerBookId!.Value, Guid.NewGuid(), Guid.NewGuid(), null, 1, at));
    }

    private static async Task<PrepareReconciliationBreakAdjustmentRequest> PaymentRequestAsync(Scenario s, string settlementId) =>
        (await s.RequestAsync(null)) with { SettlementId = settlementId };
}
