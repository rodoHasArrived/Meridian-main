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
