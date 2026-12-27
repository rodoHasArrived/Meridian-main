using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Ui;

/// <summary>A deposit becomes a journal only when the reviewer names the posted capital call it funds.</summary>
public sealed partial class BankJournalDraftTests
{
    [Fact]
    public async Task Deposit_LinkedToACapitalCall_IsTheGovernedFundingJournalOnThisBankAccount()
    {
        var s = await StartDepositAsync();
        var proposal = await DepositProposalAsync(s);
        proposal.CashSide.Should().Be(AccountingTemplateLineSideDto.Debit);
        proposal.Settlements!.Select(option => (option.Reference, option.Party, option.OpenAmount)).Should().Equal(
            ("call-1", "investor-a", "100"), ("call-1", "investor-b", "60"));

        var request = await DepositRequestAsync(s, proposal.Settlements![1].Id);
        var result = await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");

        var draft = result.Draft;
        draft.BankMovement!.SettlementId.Should().Be(request.SettlementId);
        draft.ValidationIssues.Should().BeEmpty();
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        draft.EntryType.Should().Be(ManualJournalEntryTypeDto.CapitalCall);
        draft.ReconciliationBreakId.Should().Be("case");
        draft.Lines.Select(line => (line.Side, line.Amount, line.AccountPath, line.LedgerAccountFinancialAccountId)).Should().Equal(
            (AccountingTemplateLineSideDto.Debit, 40m, "Assets:Cash", s.H.Bank.AccountId.ToString("D")),
            (AccountingTemplateLineSideDto.Credit, 40m, "Assets:Capital calls", "investor-b"));
        var cash = s.H.RetainedCash.Should().ContainSingle().Subject;
        var authority = PrivateCapitalPostingAuthority.Deserialize(draft.PrivateCapitalAuthorityJson!);
        (authority.CallId, authority.CommitmentId, authority.CashFinancialAccountId).Should().Be(("call-1", "b", s.H.Bank.AccountId));
        PrivateCapitalPostingAuthority.MatchesBankTransaction(authority, cash).Should().BeTrue();
        PrivateCapitalPostingAuthority.MatchesBankTransaction(authority with { CashFinancialAccountId = null }, cash)
            .Should().BeFalse("cash from a statement line cannot post to the fund-level account");
        PrivateCapitalPostingAuthority.MatchesBankTransaction(authority with { CashFinancialAccountId = Guid.NewGuid() }, cash).Should().BeFalse();

        var again = await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");
        again.DraftAlreadyExisted.Should().BeTrue();
        s.H.RetainedCash.Should().ContainSingle();
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();
    }

    [Fact]
    public async Task Deposit_WithoutAChosenCallOrWithAChangedBalance_SavesNothing()
    {
        var s = await StartDepositAsync();
        var request = await DepositRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id);
        foreach (var settlement in new[] { null, "", "capital-call:call-1:unknown" })
            await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request with { SettlementId = settlement }, "preparer"))
                .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*Select one of the open items*");

        // Another receipt posts between the review and the save.
        Fund(s, "b", 10m);
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed after this proposal*");

        s.H.RetainedCash.Should().BeEmpty();
        (await s.Drafts.ListAsync("fund")).Should().BeEmpty();
        (await s.Queue.GetByIdAsync(s.Scope, "case"))!.EvidenceLinks.Should().BeNullOrEmpty();
    }

    [Theory]
    [InlineData("not posted", "No posted capital call")]
    [InlineData("too small", "No posted capital call")]
    [InlineData("later notice", "No posted capital call")]
    [InlineData("changed plan", "No posted capital call")]
    [InlineData("other scope", "No posted capital call")]
    [InlineData("other period", "another accounting period")]
    [InlineData("fund book", "same legal entity")]
    [InlineData("other entity", "same legal entity")]
    [InlineData("no receivable", "Capital Call Receivable")]
    public async Task Deposit_ThatNoOpenCallExplains_StaysBlockedWithTheReason(string problem, string reason)
    {
        var s = await StartDepositAsync();
        var call = s.H.Calls.Single();
        static PrivateCapitalCallDto Plan(PrivateCapitalCallDto changed) => changed with { PlanHash = PrivateCapitalCallPlanHash.Compute(changed) };
        switch (problem)
        {
            case "not posted":
                s.H.Calls[0] = call with { Lines = call.Lines.Select(line => line with { IssuedAmount = 0m }).ToArray() };
                break;
            case "too small":
                Fund(s, "a", 61m);
                Fund(s, "b", 21m);
                break;
            case "later notice":
                s.H.Calls[0] = Plan(call with { NoticeDate = s.H.Booking.AddDays(1) });
                break;
            case "changed plan":
                s.H.Calls[0] = call with { Purpose = "changed" };
                break;
            case "other scope":
                s.H.Calls[0] = Plan(call with { Scope = call.Scope with { LedgerBookId = Guid.NewGuid() } });
                break;
            case "other period":
                s.H.Calls[0] = Plan(call with { PeriodId = Guid.NewGuid().ToString("D") });
                break;
            case "fund book":
                s.H.Chart = s.H.Chart with { LedgerBooks = [s.H.Chart.LedgerBooks[0] with { FundStructureNodeKind = FundStructureNodeKindDto.Fund }] };
                break;
            case "other entity":
                s.H.Entities[s.H.Bank.AccountId] = Guid.NewGuid();
                break;
            case "no receivable":
                s.H.Chart = s.H.Chart with { ChartOfAccounts = s.H.Chart.ChartOfAccounts.Where(node => node.NodeId != "calls").ToArray() };
                break;
        }

        var review = await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default);

        review.Proposal.Should().BeNull();
        review.BlockedReason.Should().Contain(reason);
    }

    [Fact]
    public async Task Deposit_AlreadyRetainedWithOtherTermsOrVoided_IsRefused()
    {
        var s = await StartDepositAsync();
        var request = await DepositRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id);
        await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");
        var retained = s.H.RetainedCash.Single();
        var item = await CaseAsync(s, "case");
        var movement = (await s.Drafts.ListAsync("fund")).Single().BankMovement!;
        var option = (await s.H.Service.ReviewAsync(item with { EvidenceLinks = null }, default)).Proposal!.Settlements![0];

        foreach (var changed in new[] { retained with { IsVoided = true }, retained with { Amount = 39m }, retained with { ExternalRef = null } })
        {
            s.H.RetainedCash[0] = changed;
            await s.H.Service.Awaiting(service => service.PrepareSettlementAsync(item, option, movement, "preparer", default))
                .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already retained*");
        }
    }

    [Fact]
    public async Task Deposit_LinkedToTheWrongCall_IsLinkedAgainOnlyAfterThatJournalIsRejected()
    {
        var s = await StartDepositAsync();
        var options = (await DepositProposalAsync(s)).Settlements!;
        var first = await DepositRequestAsync(s, options[0].Id);
        var wrong = (await s.Adjustments.PrepareAsync(s.Scope, first, "preparer")).Draft;
        var second = first with { SettlementId = options[1].Id };
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, second, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already links this case to another open item*");
        wrong = await s.Workbench.AttachEvidenceAsync(new(wrong.JournalEntryId, "fund", "preparer", wrong.Version,
            new("att-1", "Wire advice", "bank-notice", "evidence://wire-advice", "bank", DateTimeOffset.UnixEpoch, "preparer"), LedgerBookId: wrong.LedgerBookId));
        var rejected = await s.RejectAsync(wrong);

        second = second with { ExpectedVersion = (await CaseAsync(s, "case")).Version };
        var result = await s.Adjustments.PrepareAsync(s.Scope, second, "preparer");

        result.DraftAlreadyExisted.Should().BeFalse();
        var draft = result.Draft;
        (draft.JournalEntryId, draft.Status, draft.Version).Should().Be((wrong.JournalEntryId, ManualJournalEntryStatusDto.Draft, rejected.Version + 1));
        draft.ValidationIssues.Should().BeEmpty();
        PrivateCapitalPostingAuthority.Deserialize(draft.PrivateCapitalAuthorityJson!).CommitmentId.Should().Be("b");
        draft.TreasuryContext!.InvestorId.Should().Be("investor-b");
        draft.TreasuryContext.IdempotencyKey.Should().NotBe(wrong.TreasuryContext!.IdempotencyKey);
        draft.Lines.Single(line => line.Side == AccountingTemplateLineSideDto.Credit).LedgerAccountFinancialAccountId.Should().Be("investor-b");
        s.H.RetainedCash.Should().ContainSingle();
        (await CaseAsync(s, "case")).EvidenceLinks!.Should().ContainSingle(link => link.StartsWith(ReconciliationBreakAdjustmentService.JournalLinkScheme));
        (await s.Adjustments.PrepareAsync(s.Scope, second, "preparer")).DraftAlreadyExisted.Should().BeTrue();

        // The next reviewer sees the first rejection, what was attached then, and what changed.
        draft.LifecycleTransitions.Select(step => step.Action).Should().Equal(JournalEntryLifecycleActionDto.Submit,
            JournalEntryLifecycleActionDto.Reject, JournalEntryLifecycleActionDto.Relink);
        draft.LifecycleTransitions[1].Should().Be(rejected.LifecycleTransitions[1]);
        draft.LifecycleTransitions[2].Notes.Should().ContainAll(options[0].Id, options[1].Id);
        draft.EvidenceLinks.Should().Contain(rejected.EvidenceLinks);
        draft.EvidenceAttachments.Should().BeEquivalentTo(rejected.EvidenceAttachments);
        draft.EvidenceAttachments.Should().NotBeEmpty();
        (await s.Queue.GetAuditHistoryAsync(s.Scope, "case")).Should().Contain(entry => (entry.CommandId ?? "").StartsWith("break-adjustment-relink:"));

        // The same reviewer reuses a correlation ID. The earlier rejection must not answer for the new terms.
        var rejectedAgain = await s.RejectAsync(draft);
        rejectedAgain.Version.Should().Be(draft.Version + 2);
        rejectedAgain.LifecycleTransitions.Count(step => step.Action == JournalEntryLifecycleActionDto.Reject).Should().Be(2);
        // A late copy of the earlier request cannot revive it.
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, second, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed (version*");

        // A browser resave of a rejected journal still cannot change what it settles.
        (await s.SaveAsync(rejectedAgain with { BankMovement = wrong.BankMovement, PrivateCapitalAuthorityJson = wrong.PrivateCapitalAuthorityJson }))
            .BankMovement!.SettlementId.Should().Be(options[1].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DepositDraft_WhoseCallIsFundedAnotherWay_CanBeRejectedAndLinkedToAnotherCall(bool approved)
    {
        var s = await StartDepositAsync();
        var options = (await DepositProposalAsync(s)).Settlements!;
        var request = await DepositRequestAsync(s, options[0].Id);
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;
        if (approved)
            draft = await s.ApproveAsync(await s.SubmitAsync(draft, "preparer"));
        else
            await s.Awaiting(x => x.RejectAsStandsAsync(draft)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires status 'Submitted'*");
        Fund(s, "a", 100m);
        if (!approved)
            await s.Awaiting(x => x.SubmitAsync(draft, "preparer")).Should().ThrowAsync<InvalidOperationException>();

        (await s.RejectAsStandsAsync(draft)).Status.Should().Be(ManualJournalEntryStatusDto.Rejected);

        var item = await CaseAsync(s, "case");
        var proposal = (await s.H.Service.ReviewAsync(ReconciliationBreakAdjustmentService.WithoutJournalLink(item), default)).Proposal!;
        var open = proposal.Settlements!.Should().ContainSingle().Subject;
        (await s.Adjustments.PrepareAsync(s.Scope, request with
        { SettlementId = open.Id, ProposalFingerprint = proposal.Fingerprint, ExpectedVersion = item.Version }, "preparer")).Draft.ValidationIssues.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)] // the value date
    [InlineData(2, false)]
    public async Task Deposit_AlreadyFundedFromAnUploadedObservation_IsNotOfferedOrSavedAgain(int days, bool blocked)
    {
        var s = await StartDepositAsync();
        var request = await DepositRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id);
        Fund(s, "b", 40m);
        PostObservation(s, 40m, s.H.Booking.AddDays(days));

        var review = await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default);

        if (!blocked)
        {
            review.Proposal.Should().NotBeNull();
            return;
        }
        review.Proposal.Should().BeNull();
        review.BlockedReason.Should().Contain("may already be recorded");
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*may already be recorded*");
        s.H.RetainedCash.Should().ContainSingle("only the observation is retained");
    }

    [Fact]
    public async Task DepositDraft_WhenAnObservationOfTheSameCashPostsFirst_CannotBeSubmitted()
    {
        var s = await StartDepositAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope,
            await DepositRequestAsync(s, (await DepositProposalAsync(s)).Settlements![0].Id), "preparer")).Draft;
        PostObservation(s, 40m, s.H.Booking);

        var validated = await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId));

        validated.ValidationIssues.Should().Contain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical
            && issue.Message.Contains("may already be recorded"));
    }

    [Fact]
    public async Task Deposit_TheBankLaterCorrects_KeepsItsReceiptAndRetainsTheNewTerms()
    {
        var s = await StartDepositAsync();
        var option = (await DepositProposalAsync(s)).Settlements![0];
        await s.Adjustments.PrepareAsync(s.Scope, await DepositRequestAsync(s, option.Id), "preparer");
        var draft = (await s.Drafts.ListAsync("fund")).Single();

        var corrected = await s.H.Service.PrepareSettlementAsync(await CaseAsync(s, "case"), option,
            draft.BankMovement! with { SignedAmount = "39" }, "preparer", default);

        s.H.RetainedCash.Select(row => row.Amount).Should().Equal(40m, 39m);
        var first = PrivateCapitalPostingAuthority.Deserialize(draft.PrivateCapitalAuthorityJson!);
        var second = PrivateCapitalPostingAuthority.Deserialize(corrected.PrivateCapitalAuthorityJson!);
        second.Amount.Should().Be(39m);
        second.FundingReceiptId.Should().Be(first.FundingReceiptId, "the ledger accepts one funding per receipt");
        second.BankLineId.Should().NotBe(first.BankLineId);
    }

    private static void PostObservation(Scenario s, decimal amount, DateOnly date)
    {
        var scope = s.H.Calls[0].Scope;
        var row = new Meridian.Contracts.Banking.BankTransactionDto(Guid.NewGuid(), Guid.Parse(scope.EntityId), "CapitalCallFunding", date, date, date,
            amount, "USD", """{"kind":"private-capital-bank-observation-v1"}""", DateTimeOffset.UnixEpoch, false, "reviewer");
        s.H.RetainedCash.Add(row);
        s.H.Receipts.Add(new("posting", scope, "b", "call-1", "call-1:b", "Funding", amount, Guid.NewGuid(), date, "receipt", row.BankTransactionId.ToString("D")));
    }

    private async Task<Scenario> StartDepositAsync()
    {
        var s = await StartAsync("Deposit", "40", "deposit", valueDays: 1);
        s.H.UseCapitalCall();
        return s;
    }

    private static void Fund(Scenario s, string commitment, decimal amount) => s.H.Calls[0] = s.H.Calls[0] with
    {
        Lines = s.H.Calls[0].Lines.Select(line => line.CommitmentId == commitment ? line with { FundedAmount = amount } : line).ToArray()
    };

    private static async Task<Meridian.Contracts.Reconciliation.BankJournalProposal> DepositProposalAsync(Scenario s)
    {
        var review = await s.H.Service.ReviewAsync(await CaseAsync(s, "case"), default);
        review.BlockedReason.Should().BeNull();
        return review.Proposal!;
    }

    private static async Task<PrepareReconciliationBreakAdjustmentRequest> DepositRequestAsync(Scenario s, string settlementId) =>
        (await s.RequestAsync(null)) with { EntityId = null, SettlementId = settlementId };
}
