using FluentAssertions;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>One bank transfer leaves a missing-ledger case on each account. Both must end in one journal.</summary>
public sealed partial class BankJournalDraftTests
{
    [Theory]
    [InlineData("case")]
    [InlineData("other")]
    public async Task Transfer_SavedFromEitherSide_IsOneJournalThatClearsBothStatements(string savedFrom)
    {
        var (s, other) = await StartTransferAsync();
        var (sending, receiving) = (s.H.Bank.AccountId, other.StatementEvidence!.Match.BankActivity!.AccountId);

        var first = await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync(null, savedFrom), "preparer");

        var draft = first.Draft;
        first.Break.BreakId.Should().Be(savedFrom);
        draft.ReconciliationBreakId.Should().Be("case", "the sending case owns the journal whichever side saves it");
        draft.Lines.Select(line => (line.Side, line.Amount, line.LedgerAccountFinancialAccountId)).Should().Equal(
            (AccountingTemplateLineSideDto.Debit, 20m, receiving.ToString("D")), (AccountingTemplateLineSideDto.Credit, 20m, sending.ToString("D")));
        var cases = new[] { await CaseAsync(s, "case"), await CaseAsync(s, "other") };
        cases.Should().OnlyContain(item => item.EvidenceLinks!.Count(link => link.StartsWith(ReconciliationBreakAdjustmentService.JournalLinkScheme)) == 1);
        foreach (var item in cases)
        {
            var repeated = await s.Adjustments.PrepareAsync(s.Scope, new(item.BreakId, item.Version, s.H.Booking, item.AccountingPeriodId!, "USD",
                "Assets:Cash", "Assets:Cash", "Again", ProposalFingerprint: draft.BankMovement!.ProposalFingerprint), "preparer");
            repeated.DraftAlreadyExisted.Should().BeTrue();
            repeated.Draft.JournalEntryId.Should().Be(draft.JournalEntryId);
            (await s.Adjustments.ReviewAsync(item))!.BlockedReason.Should().Contain("post it or reject it");
        }
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();

        await s.PostAsync(draft);

        foreach (var item in cases)
        {
            var review = (await s.Adjustments.ReviewAsync(item, requirePosting: true))!;
            review.BlockedReason.Should().BeNull();
            review.ProjectedCashResidual.Should().Be("0");
            review.TransferBreakId.Should().Be(item.BreakId == "case" ? "other" : "case");
        }
        var sent = await ProjectAsync(s, sending);
        (sent.NetAmount, sent.ExternalTransactionId, sent.TransactionType, sent.TradeDate, sent.SettlementDate)
            .Should().Be((-20m, "movement-1", "transfer", s.H.Booking, s.H.Booking));
        var received = await ProjectAsync(s, receiving);
        (received.NetAmount, received.ExternalTransactionId, received.TransactionType, received.TradeDate, received.SettlementDate)
            .Should().Be((20m, "movement-other", "xfer", s.H.Booking, s.H.Booking.AddDays(1)), "each statement reads its own bank terms");
    }

    [Fact]
    public async Task Transfer_ShowsTheOtherAccountAndTheSameTermsFromBothSides()
    {
        var (s, other) = await StartTransferAsync();
        var own = (await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default)).Proposal!;
        var theirs = (await s.H.Service.ReviewAsync(await CaseAsync(s, "other"), default)).Proposal!;

        own.CashSide.Should().Be(AccountingTemplateLineSideDto.Credit);
        own.Counterpart!.BreakId.Should().Be("other");
        own.Counterpart.FinancialAccountId.Should().Be(other.StatementEvidence!.Match.BankActivity!.AccountId);
        own.Counterpart.ExternalTransactionId.Should().Be("movement-other");
        theirs.CashSide.Should().Be(AccountingTemplateLineSideDto.Debit);
        theirs.Counterpart!.BreakId.Should().Be("case");
        theirs.Fingerprint.Should().Be(own.Fingerprint);

        s.H.OtherRuns["run-other"] = s.H.OtherRuns["run-other"] with { BankReview = s.H.OtherRuns["run-other"].BankReview! with { Digest = new string('a', 64) } };
        (await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default)).Proposal!.Fingerprint
            .Should().NotBe(own.Fingerprint, "new evidence on either side needs a new review");
    }

    [Theory]
    [InlineData("missing", "No other account")]
    [InlineData("other day", "different days")]
    [InlineData("two receivers", "More than one movement")]
    [InlineData("repeated", "More than one movement")]
    [InlineData("same account", "No other account")]
    [InlineData("other amount", "No other account")]
    [InlineData("other fund", "No other account")]
    [InlineData("resolved", "No other account")]
    [InlineData("deposit", "does not call")]
    [InlineData("other book", "different ledger books")]
    [InlineData("other entity", "legal entities")]
    [InlineData("stale", "cannot be used yet")]
    [InlineData("unconfirmed", "cannot be used yet")]
    [InlineData("own journal", "already has its own journal")]
    public async Task Transfer_WithoutOneCertainOtherSide_IsRefusedWithTheReason(string kind, string reason)
    {
        var s = await StartAsync("Transfer", type: "transfer");
        var h = s.H;
        var account = Guid.NewGuid();
        var other = h.OtherCase("other", kind == "other amount" ? "20.01" : "20", kind == "deposit" ? "Deposit" : "Transfer",
            kind == "other day" ? h.Booking.AddDays(1) : null, kind == "same account" ? h.Bank.AccountId : account);
        ReconciliationBreakQueueItem[] others = kind switch
        {
            "missing" => [],
            "two receivers" => [other, h.OtherCase("third", "20")],
            "repeated" => [other, h.OtherCase("third", "20", account: account), h.OtherCase("fourth", "-20", account: h.Bank.AccountId)],
            "other fund" => [other with { FundProfileId = "another" }],
            "resolved" => [other with { Status = ReconciliationBreakQueueStatus.Resolved }],
            "other book" => [WithBook(other, Guid.NewGuid())],
            "own journal" => [other with { EvidenceLinks = [ReconciliationBreakAdjustmentService.BuildJournalLink("fund", Guid.NewGuid())] }],
            "unconfirmed" => [WithStatus(other, "StatementOnly")],
            _ => [other]
        };
        if (kind == "other entity")
            h.Entities[account] = Guid.NewGuid();
        if (kind == "stale")
            h.OtherRuns["run-other"] = h.OtherRuns["run-other"] with { BankReview = h.OtherRuns["run-other"].BankReview! with { Current = false } };
        foreach (var item in others)
            (await s.Queue.CreateIfMissingAsync(s.Scope, item)).Should().BeTrue();

        var review = await h.Service.ReviewAsync(await CaseAsync(s, "case"), default);

        review.Proposal.Should().BeNull();
        review.BlockedReason.Should().Contain(reason);

        ReconciliationBreakQueueItem WithStatus(ReconciliationBreakQueueItem item, string status)
        {
            var match = item.StatementEvidence!.Match;
            return item with { StatementEvidence = item.StatementEvidence with { Match = match with { BankActivity = match.BankActivity! with { Status = status } } } };
        }

        ReconciliationBreakQueueItem WithBook(ReconciliationBreakQueueItem item, Guid book)
        {
            var run = h.OtherRuns["run-other"];
            var scope = run.Import.AccountingScope! with { LedgerBookId = book };
            h.OtherRuns["run-other"] = run with { Import = run.Import with { AccountingScope = scope } };
            h.Intake.ResolveAccountingScopeAsync(Arg.Is<StatementReconciliationIntakeScopeRequest>(
                q => q.RequestedScope == scope), Arg.Any<CancellationToken>()).Returns(scope);
            return item with { LedgerBookId = book };
        }
    }

    [Theory]
    [InlineData("case", "case")]
    [InlineData("case", "other")]
    [InlineData("other", "case")]
    [InlineData("other", "other")]
    public async Task Transfer_WhenLinkingOneCaseFails_CanBeFinishedFromTheCaseThatStillHasNoJournal(string savedFrom, string failing)
    {
        var (s, _) = await StartTransferAsync();
        var fail = true;
        var adjustments = new ReconciliationBreakAdjustmentService(s.Queue, s.Drafts, s.Workbench.SaveAutomatedDraftAsync,
            (scope, command, ct) => fail && command.BreakId == failing
                ? throw new IOException("queue unavailable") : s.Queue.ApplyCaseworkCommandAsync(scope, command, ct),
            (item, ct) => s.H.Service.ReviewProposalAsync(item, ct));
        var request = await s.RequestAsync(null, savedFrom);
        await adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<IOException>();
        fail = false;

        // The operator reloads. The unlinked case still offers the same proposal.
        var completed = await adjustments.PrepareAsync(s.Scope, await s.RequestAsync(null, failing), "preparer");

        completed.DraftAlreadyExisted.Should().BeTrue();
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();
        foreach (var id in new[] { "case", "other" })
            (await s.Adjustments.ReviewAsync(await CaseAsync(s, id)))!.JournalEntryId.Should().Be(completed.Draft.JournalEntryId);
    }

    [Fact]
    public async Task Transfer_EditedAwayFromEitherBanksTerms_CannotBeSubmitted()
    {
        var (s, _) = await StartTransferAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync(null), "preparer")).Draft;
        var (debit, credit) = (draft.Lines[0], draft.Lines[1]);
        foreach (var lines in new ManualJournalEntryLineDto[][]
        {
            [debit with { LedgerAccountFinancialAccountId = null }, credit],
            [debit with { LedgerAccountFinancialAccountId = credit.LedgerAccountFinancialAccountId }, credit],
            [debit with { AccountPath = "Expenses:Bank fees" }, credit],
            [debit with { Amount = 15m }, debit with { LineId = "fee", Amount = 5m, AccountPath = "Expenses:Bank fees" }, credit],
            [debit with { Side = credit.Side }, credit with { Side = debit.Side }]
        })
            (await s.Workbench.ValidateDraftAsync(new(draft with { Lines = lines }, "preparer", LedgerBookId: draft.LedgerBookId)))
                .ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-changed");
        (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId)))
            .ValidationIssues.Should().NotContain(issue => issue.Code.StartsWith("manual-je.bank-movement"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_WhenEitherSideReachesTheLedgerAnotherWay_CannotBePosted(bool receivingSide)
    {
        var (s, other) = await StartTransferAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync(null), "preparer")).Draft;
        var submitted = await s.SubmitAsync(draft, "preparer");
        var (account, transaction) = receivingSide
            ? (other.StatementEvidence!.Match.BankActivity!.AccountId, "movement-other") : (s.H.Bank.AccountId, "movement-1");
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(s.H.Booking.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        LedgerEntry Entry(LedgerAccount ledger, bool debit) => new(Guid.NewGuid(), id, at, ledger, debit ? 20m : 0m, debit ? 0m : 20m, "Posted elsewhere");
        s.Posted.Add(new(new JournalEntry(id, at, "Posted elsewhere",
            [Entry(new("Cash", LedgerAccountType.Asset, FinancialAccountId: account.ToString("D")), receivingSide),
             Entry(new("Suspense", LedgerAccountType.Asset), !receivingSide)],
            new JournalEntryMetadata(EffectiveDate: s.H.Booking, SettlementReference: transaction)),
            s.H.Item.LedgerBookId!.Value, Guid.Parse(s.H.Item.AccountingPeriodId!), Guid.NewGuid(), null, 1, at));

        await s.Awaiting(x => x.ApproveAsync(submitted)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");
    }

    [Fact]
    public async Task Transfer_LaterCasesForBothSides_CannotRecordItAgain()
    {
        var (s, other) = await StartTransferAsync();
        await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync(null), "preparer");
        // The next resume compares both statements again and opens new cases for the same two movements.
        var receiving = other.StatementEvidence!.Match.BankActivity!.AccountId;
        (await s.Queue.CreateIfMissingAsync(s.Scope, s.H.OtherCase("later", "-20", account: s.H.Bank.AccountId, transactionId: "movement-1"))).Should().BeTrue();
        (await s.Queue.CreateIfMissingAsync(s.Scope, s.H.OtherCase("later-other", "20", account: receiving, transactionId: "movement-other"))).Should().BeTrue();
        s.H.Run = s.H.Run with { BankReview = s.H.Run.BankReview! with { Current = false } };
        s.H.OtherRuns["run-other"] = s.H.OtherRuns["run-other"] with { BankReview = s.H.OtherRuns["run-other"].BankReview! with { Current = false } };
        var request = await s.RequestAsync(null, "later-other");

        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already records a side of this transfer*");
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();
    }

    private async Task<(Scenario S, ReconciliationBreakQueueItem Other)> StartTransferAsync()
    {
        var s = await StartAsync("Transfer", type: "transfer");
        var other = s.H.OtherCase("other", "20");
        (await s.Queue.CreateIfMissingAsync(s.Scope, other)).Should().BeTrue();
        return (s, other);
    }

    private static async Task<ReconciliationBreakQueueItem> CaseAsync(Scenario s, string id) => (await s.Queue.GetByIdAsync(s.Scope, id))!;

    private static async Task<Meridian.FinancialOperations.Reconciliation.InternalLedgerTransaction> ProjectAsync(Scenario s, Guid account) =>
        (await new LedgerJournalInternalTransactionSource(s.Journals).GetTransactionsAsync(new InternalLedgerTransactionQuery("bank",
            [account.ToString("D")], new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "USD"))).Should().ContainSingle().Subject;
}
