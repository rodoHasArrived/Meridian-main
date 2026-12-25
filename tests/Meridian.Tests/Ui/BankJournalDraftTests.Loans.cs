using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Loan cash the loan book already posted moves to the bank account that paid or received it.</summary>
public sealed partial class BankJournalDraftTests
{
    [Theory]
    [InlineData("Payment", "-40", "loan.drawdown-booked")]
    [InlineData("Payment", "-40", "loan.unapplied-cash-refunded")]
    [InlineData("Deposit", "40", "loan.principal-payment-applied")]
    [InlineData("Deposit", "40", "loan.mixed-payment-applied")]
    public async Task LoanCash_LinkedToARecordedActivity_OnlyMovesItsCashToThisBankAccount(string category, string signed, string activity)
    {
        var s = await StartAsync(category, signed, category.ToLowerInvariant(), valueDays: 1);
        var amount = decimal.Parse(signed, System.Globalization.CultureInfo.InvariantCulture);
        var (loan, recorded) = RecordLoan(s, Math.Sign(amount) * 100m, activity);
        var option = (await DepositProposalAsync(s)).Settlements!.Should().ContainSingle().Subject;
        (option.Kind, option.Reference, option.Party, option.OpenAmount, option.DueDate).Should()
            .Be(("Loan", "Loan activity", "LOAN-A", "100", s.H.Booking.AddDays(-2)));

        var request = await PaymentRequestAsync(s, option.Id);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;

        draft.ValidationIssues.Should().BeEmpty();
        draft.Memo.Should().StartWith("Bank cash for Loan activity on LOAN-A");
        draft.BankMovement!.LoanCash!.LoanJournalEntryId.Should().Be(recorded);
        // Both lines use the one shared chart account. Each keeps its own account identity.
        var bank = s.H.Bank.AccountId.ToString("D");
        draft.Lines.Select(line => (line.Side, line.Amount, line.AccountPath, line.LedgerAccountFinancialAccountId)).Should().Equal(
            (AccountingTemplateLineSideDto.Debit, 40m, "Assets:Cash", amount > 0m ? bank : loan),
            (AccountingTemplateLineSideDto.Credit, 40m, "Assets:Cash", amount > 0m ? loan : bank));
        (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).DraftAlreadyExisted.Should().BeTrue();

        var posted = await s.PostAsync(draft);
        Open(s).Should().Be(Math.Sign(amount) * 60m);
        s.Posted[^1].Entry.Lines.Should().OnlyContain(line => line.Account.Name == "Cash", "no loan balance is touched");
        (await new Meridian.Application.Reconciliation.LedgerJournalInternalTransactionSource(s.Journals).GetTransactionsAsync(
            new("bank", [bank], new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "USD"))).Should().ContainSingle().Which.NetAmount.Should().Be(amount);

        await s.PostAsync(await s.ReverseAsync(posted), "reviewer", "controller");
        Open(s).Should().Be(Math.Sign(amount) * 100m);

        static decimal Open(Scenario s) => LoanCashSettlements.FindOpen(s.Posted).Should().ContainSingle().Subject.OpenAmount;
    }

    [Theory]
    [InlineData("none", "record it in the loan book first")]
    [InlineData("too small", "record it in the loan book first")]
    [InlineData("drawdown", "record it in the loan book first")]
    [InlineData("later", "record it in the loan book first")]
    [InlineData("long ago", "record it in the loan book first")]
    [InlineData("other currency", "record it in the loan book first")]
    [InlineData("already moved by hand", "record it in the loan book first")]
    [InlineData("same cash moved by hand", "may already record this cash")]
    [InlineData("same cash booked against the loan by hand", "may already record this cash")]
    [InlineData("several activities placed by hand", "without naming the loan")]
    [InlineData("other entity's book", "another legal entity")]
    [InlineData("no account", "one for the loan's cash")]
    public async Task LoanCash_ThatNoRecordedActivityExplains_StaysBlockedWithTheReason(string problem, string reason)
    {
        var s = await StartAsync("Deposit", "40", "deposit");
        switch (problem)
        {
            case "too small":
                RecordLoan(s, 39.99m);
                break;
            case "drawdown":
                RecordLoan(s, -100m, "loan.drawdown-booked");
                break;
            case "later":
                RecordLoan(s, 100m, daysBefore: -1);
                break;
            case "long ago":
                RecordLoan(s, 100m, daysBefore: 91);
                break;
            case "other currency":
                RecordLoan(s, 100m, currency: "EUR");
                break;
            case "already moved by hand":
                MoveByHand(s, RecordLoan(s, 100m).Loan, -61m);
                break;
            case "same cash moved by hand":
                // It used the first activity's cash. The bank line must not take the second's.
                MoveByHand(s, RecordLoan(s, 40m).Loan, -40m, daysBefore: 12);
                RecordLoan(s, 40m);
                break;
            case "same cash booked against the loan by hand":
                RecordLoan(s, 40m, daysBefore: 20);
                MoveByHand(s, null, -40m, daysBefore: 12, name: "Loan Principal");
                break;
            case "several activities placed by hand":
                RecordLoan(s, 40m);
                RecordLoan(s, 60m);
                MoveByHand(s, null, -100m);
                break;
            case "other entity's book":
                s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();
                s.H.Chart = s.H.Chart with
                { LedgerBooks = [s.H.Chart.LedgerBooks[0] with { FundStructureNodeId = Guid.NewGuid(), FundStructureNodeKind = FundStructureNodeKindDto.Entity }] };
                RecordLoan(s, 100m);
                break;
            case "no account":
                RecordLoan(s, 100m, account: "Cash held for loans");
                break;
        }

        var review = await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default);

        review.Proposal.Should().BeNull();
        review.BlockedReason.Should().Contain(reason);
    }

    [Fact]
    public async Task Deposit_ThatACallOrALoanCouldExplain_ListsBothAndSavesTheOneChosen()
    {
        var s = await StartDepositAsync();
        var far = RecordLoan(s, 100m).Journal;
        var exact = RecordLoan(s, 40m, daysBefore: 10).Journal;

        var options = (await DepositProposalAsync(s)).Settlements!;

        options.Select(option => option.Kind).Should().Equal("Capital call", "Capital call", "Loan", "Loan");
        options.Skip(2).Select(option => option.Id).Should().Equal([$"loan:{exact:D}", $"loan:{far:D}"], "the equal amount is listed first");
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await LoanRequestAsync(s, exact), "preparer")).Draft;
        (draft.BankMovement!.LoanCash!.LoanJournalEntryId, draft.PrivateCapitalAuthorityJson).Should().Be((exact, null));
        draft.EntityId.Should().Be(s.H.Entities[s.H.Bank.AccountId]!.Value.ToString("D"), "the loan line names the borrower's entity, not the lender's");
        s.H.RetainedCash.Should().BeEmpty();
    }

    [Fact]
    public async Task Deposit_AlreadyBookedAsLoanCashByHand_IsNotOfferedAsACapitalCallEither()
    {
        var s = await StartDepositAsync();
        RecordLoan(s, 100m);
        MoveByHand(s, null, -40m, daysBefore: 9);
        (await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default)).BlockedReason.Should().Contain("may already record this cash");
    }

    [Theory]
    [InlineData(-40, "manual-je.bank-movement-duplicate")]
    [InlineData(-90, "manual-je.bank-loan-changed")]
    public async Task LoanCashDraft_WhoseCashIsThenPlacedByHand_CannotBeApproved(int amount, string code)
    {
        var s = await StartAsync("Deposit", "40", "deposit");
        RecordLoan(s, 100m);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope,
            await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id), "preparer")).Draft;
        MoveByHand(s, null, amount);
        (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId))).ValidationIssues
            .Should().Contain(issue => issue.Code == code);
    }

    [Fact]
    public async Task LoanCashDraft_WhenAnObservationOfTheSameDepositFundsACallFirst_CannotBeApproved()
    {
        var s = await StartDepositAsync();
        var book = (await s.Journals.GetLedgerBookAsync(s.H.Item.LedgerBookId!.Value))!;
        s.Journals.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book with
        { FundStructureNodeId = s.H.Entities[s.H.Bank.AccountId]!.Value, FundStructureNodeKind = FundStructureNodeKindDto.Entity });
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await LoanRequestAsync(s, RecordLoan(s, 40m).Journal), "preparer")).Draft;
        draft.ValidationIssues.Should().BeEmpty();
        PostObservation(s, 40m, s.H.Booking);
        (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId))).ValidationIssues
            .Should().Contain(issue => issue.Code == "manual-je.bank-movement-duplicate" && issue.Message.Contains("may already be recorded"));
    }

    [Fact]
    public async Task Payment_ThatMayAlreadyBeRecorded_IsNotOfferedAsLoanCashEither()
    {
        var s = await StartPaymentAsync();
        RecordLoan(s, -100m, "loan.drawdown-booked");
        PayByHand(s, 40m, daysBefore: 3);
        (await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default)).BlockedReason.Should().Contain("may already record this payment");
    }

    [Fact]
    public async Task LoanCash_ChangedBeforeTheSaveOrTheApproval_CannotBePlacedTwice()
    {
        var s = await StartAsync("Deposit", "40", "deposit");
        var (loan, _) = RecordLoan(s, 100m);
        var request = await PaymentRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id);
        foreach (var settlement in new[] { null, "loan:unknown", $"loan:{Guid.NewGuid():D}" })
            await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request with { SettlementId = settlement }, "preparer"))
                .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*Select one of the open items*");
        MoveByHand(s, loan, -1m);
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed after this proposal*");
        (await s.Drafts.ListAsync("fund")).Should().BeEmpty();

        request = await PaymentRequestAsync(s, request.SettlementId!);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;
        foreach (var changed in new Func<ManualJournalEntryLineDto, ManualJournalEntryLineDto>[]
                 {
                     line => line with { AccountPath = "Income:Interest" }, line => line with { LedgerAccountFinancialAccountId = Guid.NewGuid().ToString("D") },
                     line => line with { LedgerAccountFinancialAccountId = null }
                 })
            (await s.Workbench.ValidateDraftAsync(new(draft with
            {
                Lines = draft.Lines.Select(line => line.Side == AccountingTemplateLineSideDto.Credit ? changed(line) : line).ToArray()
            }, "preparer", LedgerBookId: draft.LedgerBookId))).ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-changed");

        var submitted = await s.SubmitAsync(draft, "preparer");
        MoveByHand(s, loan, -60m);
        await s.Awaiting(x => x.ApproveAsync(submitted)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoanCashDraft_ThatCanNoLongerBePosted_CanBeRejectedAndLinkedToAnotherActivity(bool approved)
    {
        var s = await StartAsync("Deposit", "40", "deposit");
        var (first, wrong) = RecordLoan(s, 40m);
        var right = RecordLoan(s, 70m).Journal;
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await PaymentRequestAsync(s, $"loan:{wrong:D}"), "preparer")).Draft;
        if (approved)
            draft = await s.ApproveAsync(await s.SubmitAsync(draft, "preparer"));
        MoveByHand(s, first, -39m);
        (await s.RejectAsStandsAsync(draft)).Status.Should().Be(ManualJournalEntryStatusDto.Rejected);

        var again = (await s.Adjustments.PrepareAsync(s.Scope, await LoanRequestAsync(s, right), "preparer")).Draft;

        again.JournalEntryId.Should().Be(draft.JournalEntryId);
        again.BankMovement!.LoanCash!.LoanJournalEntryId.Should().Be(right);
        again.ValidationIssues.Should().BeEmpty();
    }

    private static async Task<PrepareReconciliationBreakAdjustmentRequest> LoanRequestAsync(Scenario s, Guid loanJournal)
    {
        var item = await CaseAsync(s, "case");
        var proposal = (await s.H.Service.ReviewAsync(ReconciliationBreakAdjustmentService.WithoutJournalLink(item), default)).Proposal!;
        var option = proposal.Settlements!.Single(option => option.Id == $"loan:{loanJournal:D}");
        return new(item.BreakId, item.Version, proposal.AccountingDate, item.AccountingPeriodId!, proposal.Currency, proposal.CashAccountPath,
            option.OffsetAccountPath, "Loan notice checked.", EntityId: "entity", ProposalFingerprint: proposal.Fingerprint, SettlementId: option.Id);
    }

    /// <summary>Posts a loan event the way the loan book does: in full, with its cash under the loan.</summary>
    private static (string Loan, Guid Journal) RecordLoan(Scenario s, decimal amount, string activity = "loan.principal-payment-applied",
        int daysBefore = 2, string currency = "USD", string account = "Cash")
    {
        var (id, loan) = (Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        var date = s.H.Booking.AddDays(-daysBefore);
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var dimensions = new LedgerLineDimensionSet(EntityId: Guid.NewGuid().ToString("D"), CounterpartyId: "borrower", AccountId: loan);
        LedgerEntry Line(string name, decimal debit) => new(Guid.NewGuid(), id, at, new LedgerAccount(name, LedgerAccountType.Asset, FinancialAccountId: loan),
            Math.Max(debit, 0m), Math.Max(-debit, 0m), "Loan activity", dimensions,
            new LedgerEntryCurrency(currency, currency, Math.Max(debit, 0m), Math.Max(-debit, 0m), 1m));
        s.Posted.Add(new(new JournalEntry(id, at, "Loan activity", [Line(account, amount), Line("Loan Principal", -amount)],
            new JournalEntryMetadata(ActivityType: activity, Symbol: "LOAN-A", FinancialAccountId: loan, EffectiveDate: date,
                Tags: new Dictionary<string, string> { ["loanId"] = loan })), Guid.Parse(loan), Guid.NewGuid(), Guid.NewGuid(), null, 1, at, RuleId: activity));
        return (loan, id);
    }

    /// <summary>Moves loan cash with an ordinary journal that names no loan activity, and usually not the loan either.</summary>
    private static void MoveByHand(Scenario s, string? loan, decimal amount, int daysBefore = 1, string name = "Cash")
    {
        var id = Guid.NewGuid();
        var date = s.H.Booking.AddDays(-daysBefore);
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        LedgerEntry Line(string? account, decimal debit, string name) => new(Guid.NewGuid(), id, at,
            new LedgerAccount(name, LedgerAccountType.Asset, FinancialAccountId: account), Math.Max(debit, 0m), Math.Max(-debit, 0m), "Sweep");
        s.Posted.Add(new(new JournalEntry(id, at, "Sweep", [Line(loan, amount, name), Line("another-bank", -amount, "Cash")],
            new JournalEntryMetadata(EffectiveDate: date)), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, 2, at));
    }
}
