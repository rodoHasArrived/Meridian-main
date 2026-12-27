using FluentAssertions;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Saves a reviewed bank proposal as a linked draft through the real queue and journal workbench,
/// then follows it through approval and posting to the population the next comparison reads.
/// </summary>
public sealed partial class BankJournalDraftTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-bank-draft-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("Bank fee", "fee", "-20.05", "Expenses:Bank fees")]
    [InlineData("Interest expense", "interest", "-3.01", "Expenses:Bank fees")]
    [InlineData("Interest income", "interest", "4.10", "Income:Interest")]
    public async Task SavedProposal_PostsWithTheBankIdentityTheNextComparisonMatchesAndThenAllowsResolution(
        string category, string statementType, string signed, string offset)
    {
        var s = await StartAsync(category, signed, statementType, valueDays: 1);
        var request = await s.RequestAsync(offset);

        var result = await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");

        var draft = result.Draft;
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        draft.ReconciliationBreakId.Should().Be("case");
        draft.AccountingDate.Should().Be(s.H.Booking, "the entry is dated when the bank booked it, not at the statement date");
        draft.Lines.Should().OnlyContain(line => line.Amount == Math.Abs(decimal.Parse(signed, System.Globalization.CultureInfo.InvariantCulture)));
        draft.BankMovement!.StatementLineId.Should().Be(s.H.Bank.StatementLineIds.Single());
        draft.BankMovement.BankLineId.Should().Be(s.H.Bank.Feed.Single().LineId);
        result.Break.AsOfDate.Should().NotBe(draft.AccountingDate);
        var review = (await s.Adjustments.ReviewAsync(result.Break))!;
        review.ProjectedCashResidual.Should().Be("0");
        review.BlockedReason.Should().Contain("post it or reject it");

        await s.PostAsync(draft);

        (await s.Adjustments.ReviewAsync(result.Break, requirePosting: true))!.BlockedReason.Should().BeNull();
        var projected = (await new LedgerJournalInternalTransactionSource(s.Journals).GetTransactionsAsync(
            new InternalLedgerTransactionQuery("bank", [s.H.Bank.AccountId.ToString("D")], new DateOnly(2026, 5, 1),
                new DateOnly(2026, 5, 31), "USD"))).Should().ContainSingle().Subject;
        var statement = s.H.Match.SourceAllocations.Single();
        projected.ExternalTransactionId.Should().Be(statement.ExternalTransactionId);
        projected.TransactionType.Should().Be(statementType, "an identity match with another type would raise a new conflict");
        projected.TradeDate.Should().Be(s.H.Booking);
        projected.SettlementDate.Should().Be(s.H.Booking.AddDays(1));
        projected.NetAmount.Should().Be(decimal.Parse(signed, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ChangedEvidenceOrTerms_RefuseTheSaveAndLeaveNoDraftOrLink()
    {
        var s = await StartAsync();
        var request = await s.RequestAsync("Expenses:Bank fees");
        foreach (var altered in new[]
        {
            request with { DebitAccountPath = "Income:Interest" }, request with { DebitAccountPath = "Assets:Cash", CreditAccountPath = "Expenses:Bank fees" },
            request with { Amount = 19m }, request with { Currency = "EUR" }, request with { AccountingDate = new DateOnly(2026, 5, 31) },
            request with { PeriodId = Guid.NewGuid().ToString("D") }, request with { ProposalFingerprint = "other" },
            request with { ProposalFingerprint = null, Amount = 20m }, request with { ExpectedVersion = request.ExpectedVersion + 1 }
        })
            await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, altered, "preparer"))
                .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>();

        s.H.Chart = s.H.Chart with { ConfigurationVersion = "active-v2" };
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed after this proposal*");
        s.H.Run = s.H.Run with { BankReview = s.H.Run.BankReview! with { Current = false } };
        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*Resume*");

        (await s.Drafts.ListAsync("fund")).Should().BeEmpty();
        (await s.Queue.GetByIdAsync(s.Scope, "case"))!.EvidenceLinks.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task RepeatedSave_ReturnsTheSameDraftEvenAfterTheProposalIsNoLongerOffered()
    {
        var s = await StartAsync();
        var request = await s.RequestAsync("Expenses:Bank fees");
        var first = await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");
        s.H.Chart = s.H.Chart with { ConfigurationVersion = "active-v2" };

        var second = await s.Adjustments.PrepareAsync(s.Scope, request, "preparer");

        second.DraftAlreadyExisted.Should().BeTrue();
        second.Draft.JournalEntryId.Should().Be(first.Draft.JournalEntryId);
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();
        second.Break.EvidenceLinks.Should().ContainSingle(link => link.StartsWith(ReconciliationBreakAdjustmentService.JournalLinkScheme));
    }

    [Fact]
    public async Task LaterCaseForTheSameMovement_CannotRecordItAgainUntilTheFirstJournalIsRejected()
    {
        var s = await StartAsync();
        var first = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft;
        // A renewed comparison opens its own case for a movement that is still missing.
        (await s.Queue.CreateIfMissingAsync(s.Scope, s.H.Item with { BreakId = "later-case" })).Should().BeTrue();
        var request = await s.RequestAsync("Expenses:Bank fees", "later-case");

        await s.Adjustments.Awaiting(a => a.PrepareAsync(s.Scope, request, "preparer"))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already records bank transaction movement-1*");
        (await s.Drafts.ListAsync("fund")).Should().ContainSingle();
        (await s.Queue.GetByIdAsync(s.Scope, "later-case"))!.EvidenceLinks.Should().BeNullOrEmpty();

        var rejected = await s.RejectAsync(first);
        var second = (await s.Adjustments.PrepareAsync(s.Scope, request, "preparer")).Draft;
        second.JournalEntryId.Should().NotBe(first.JournalEntryId);

        var revived = await s.SaveAsync(rejected);
        revived.Status.Should().Be(ManualJournalEntryStatusDto.NeedsFix);
        revived.ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-duplicate");
        await s.PostAsync(second);
        await s.Awaiting(x => x.PostAsync(revived)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("same id", true)]
    [InlineData("same cash", true)]
    [InlineData("same id by ledger reference", true)]
    [InlineData("same cash by ledger reference", true)]
    [InlineData("same id by statement account", true)]
    [InlineData("same cash by statement account", true)]
    [InlineData("no account", false)]
    [InlineData("other amount", null)]
    [InlineData("other day", null)]
    [InlineData("other bank line", null)]
    [InlineData("other account", null)]
    public async Task CashPostedElsewhereAfterTheSave_IsRefusedOrShownAtEveryLaterStep(string kind, bool? refused)
    {
        var s = await StartAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft;
        var submitted = await s.SubmitAsync(draft, "preparer");
        await s.AppendCashAsync(kind);

        var codes = (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId)))
            .ValidationIssues.Select(issue => issue.Code).ToArray();
        codes.Contains("manual-je.bank-movement-duplicate").Should().Be(refused == true);
        codes.Contains("manual-je.bank-movement-possible-duplicate").Should().Be(refused == false);

        if (refused == true)
            await s.Awaiting(x => x.ApproveAsync(submitted)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");
        else
            (await s.ApproveAsync(submitted)).Status.Should().Be(ManualJournalEntryStatusDto.Approved);
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft)]
    [InlineData(ManualJournalEntryStatusDto.NeedsFix)]
    [InlineData(ManualJournalEntryStatusDto.Approved)]
    public async Task DraftOvertakenByAPosting_CanBeRejectedWhereItStandsAndFreesItsCase(ManualJournalEntryStatusDto from)
    {
        var s = await StartAsync();
        var prepared = await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer");
        var draft = prepared.Draft;
        if (from != ManualJournalEntryStatusDto.Approved)
            await s.Awaiting(x => x.RejectAsStandsAsync(draft)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires status 'Submitted'*");
        if (from == ManualJournalEntryStatusDto.Approved)
            draft = await s.ApproveAsync(await s.SubmitAsync(draft, "preparer"));
        await s.AppendCashAsync("same id");
        if (from == ManualJournalEntryStatusDto.NeedsFix)
            draft = await s.SaveAsync(draft);
        draft.Status.Should().Be(from);
        await s.Awaiting(x => x.PostAsync(draft)).Should().ThrowAsync<InvalidOperationException>();
        (await s.Adjustments.GetResolutionBlockerAsync(prepared.Break)).Should().NotBeNull();

        (await s.RejectAsStandsAsync(draft)).Status.Should().Be(ManualJournalEntryStatusDto.Rejected);

        (await s.Adjustments.GetResolutionBlockerAsync(prepared.Break)).Should().BeNull();
    }

    [Fact]
    public async Task PostedEntryLaterReversed_NoLongerBlocksAndAPostedDraftIsNotDemoted()
    {
        var s = await StartAsync();
        var first = await s.PostAsync((await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft);
        await s.PostAsync(await s.ReverseAsync(first), preparer: "reviewer", reviewer: "second-reviewer");
        (await s.Queue.CreateIfMissingAsync(s.Scope, s.H.Item with { BreakId = "later-case" })).Should().BeTrue();

        var second = await s.PostAsync((await s.Adjustments.PrepareAsync(s.Scope,
            await s.RequestAsync("Expenses:Bank fees", "later-case"), "preparer")).Draft);

        await s.AppendCashAsync("same id");
        (await s.Workbench.ValidateDraftAsync(new(second, "preparer", LedgerBookId: second.LedgerBookId)))
            .ValidationIssues.Should().NotContain(issue => issue.Code == "manual-je.bank-movement-duplicate");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JournalPostedElsewhereAndReversed_FreesTheDraftWhicheverWayItWasSigned(bool wrongSign)
    {
        var s = await StartAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft;
        await s.AppendCashAsync("same id");
        if (wrongSign)
            s.Posted[0] = s.Reversal(s.Posted[0]) with { SourceJournalEntryId = null };
        (await CodesAsync()).Should().Contain("manual-je.bank-movement-duplicate");

        s.Posted.Add(s.Reversal(s.Posted[0]));
        (await CodesAsync()).Should().NotContain(code => code.StartsWith("manual-je.bank-movement"));

        // Reversing the reversal puts the original back.
        s.Posted.Add(s.Reversal(s.Posted[1]));
        (await CodesAsync()).Should().Contain("manual-je.bank-movement-duplicate");

        async Task<string[]> CodesAsync() => (await s.Workbench.ValidateDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId)))
            .ValidationIssues.Select(issue => issue.Code).ToArray();
    }

    [Fact]
    public async Task Resave_KeepsTheRetainedMovementAllowsOffsetSplitsAndBlocksChangedBankTerms()
    {
        var s = await StartAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft;
        var retained = draft.BankMovement;
        var debit = draft.Lines.Single(line => line.Side == AccountingTemplateLineSideDto.Debit);
        var cash = draft.Lines.Single(line => line.Side == AccountingTemplateLineSideDto.Credit);

        var split = await s.SaveAsync(draft with
        {
            BankMovement = null,
            Lines = [debit with { Amount = 15m }, debit with { LineId = "second", Amount = 5m }, cash]
        });
        split.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        split.BankMovement.Should().Be(retained, "a client resave cannot clear the bank link");

        foreach (var changed in new[]
        {
            split with { Lines = [debit with { Amount = 19m }, cash with { Amount = 19m }] },
            split with { Lines = [debit with { Side = cash.Side }, cash with { Side = debit.Side }] },
            split with { Lines = [debit, cash with { LedgerAccountFinancialAccountId = null }] },
            split with { AccountingDate = s.H.Booking.AddDays(1) },
            split with { TreasuryContext = split.TreasuryContext! with { SettlementReference = "another" } }
        })
        {
            var saved = await s.SaveAsync(changed with { Version = split.Version });
            saved.Status.Should().Be(ManualJournalEntryStatusDto.NeedsFix);
            saved.ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-changed");
            (await s.Workbench.ValidateDraftAsync(new(changed with { Version = saved.Version, BankMovement = null }, "preparer",
                LedgerBookId: draft.LedgerBookId)))
                .ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-changed");
            split = saved;
        }

        var forged = await s.SaveAsync(draft with { JournalEntryId = Guid.NewGuid(), Version = 0 });
        forged.BankMovement.Should().BeNull("only governed preparation can state a bank movement");
    }

    [Fact]
    public async Task ReversedEntry_PostsUnderItsOwnIdentityAndNoLongerStandsAloneAsTheBankMovement()
    {
        var s = await StartAsync();
        var draft = (await s.Adjustments.PrepareAsync(s.Scope, await s.RequestAsync("Expenses:Bank fees"), "preparer")).Draft;
        var posted = await s.PostAsync(draft);

        var reversal = await s.ReverseAsync(posted);
        reversal.BankMovement.Should().BeNull("the reversal is not the bank's movement");
        await s.PostAsync(reversal, preparer: "reviewer", reviewer: "second-reviewer");

        (await new LedgerJournalInternalTransactionSource(s.Journals).GetTransactionsAsync(
            new InternalLedgerTransactionQuery("bank", [s.H.Bank.AccountId.ToString("D")], new DateOnly(2026, 5, 1),
                new DateOnly(2026, 5, 31), "USD"))).Sum(entry => entry.NetAmount).Should().Be(0m);
    }

    private async Task<Scenario> StartAsync(string category = "Bank fee", string signed = "-20", string type = "fee", int valueDays = 0)
    {
        var h = new BankProposalHarness(category, signed);
        var value = h.Booking.AddDays(valueDays);
        h.SetMatch(h.Match with
        {
            SourceAllocations = [h.Match.SourceAllocations[0] with { TransactionType = type, SettlementDate = value }],
            BankActivity = h.Bank with { Classifications = [h.Bank.Classifications![0] with { ValueDate = value }] }
        });
        return await Scenario.CreateAsync(h, _root);
    }

    private sealed record Scenario(BankProposalHarness H, ReconciliationBreakQueueScope Scope, FileReconciliationBreakQueueRepository Queue,
        InMemoryManualJournalEntryDraftStore Drafts, ManualJournalEntryWorkbenchService Workbench,
        ReconciliationBreakAdjustmentService Adjustments, ILedgerJournalStore Journals, List<LedgerJournalEntryRecord> Posted)
    {
        private const string LedgerReference = "operating-cash";

        public static async Task<Scenario> CreateAsync(BankProposalHarness h, string root)
        {
            var scope = new ReconciliationBreakQueueScope("tenant", "company");
            var queue = new FileReconciliationBreakQueueRepository(root, NullLogger<FileReconciliationBreakQueueRepository>.Instance);
            (await queue.CreateIfMissingAsync(scope, h.Item)).Should().BeTrue();
            var posted = new List<LedgerJournalEntryRecord>();
            var journals = JournalStore(h, posted);
            h.UseQueue(queue, journals);
            var drafts = new InMemoryManualJournalEntryDraftStore();
            var accounts = Substitute.For<IAccountQueryService>();
            accounts.GetAccountAsync(h.Bank.AccountId, Arg.Any<CancellationToken>()).Returns(_ => new AccountSummaryDto(h.Bank.AccountId,
                AccountTypeDto.Bank, h.Entities.GetValueOrDefault(h.Bank.AccountId), null, null, null, "bank", "Operating account", "USD", null, true, DateTimeOffset.UnixEpoch,
                null, null, LedgerReference, null, null));
            var workbench = new ManualJournalEntryWorkbenchService(drafts, h.Configuration,
                new InMemoryAccountingActionAuditStore(), journalStore: journals, accountQueries: accounts,
                bankTransactionSource: h.BankSource, privateCapitalStore: h.Capital);
            return new(h, scope, queue, drafts, workbench, new ReconciliationBreakAdjustmentService(queue, drafts,
                workbench.SaveAutomatedDraftAsync, reviewBank: (item, ct) => h.Service.ReviewProposalAsync(item, ct),
                prepareSettlement: (item, option, movement, actor, ct) => h.Service.PrepareSettlementAsync(item, option, movement, actor, ct)), journals, posted);
        }

        public async Task<PrepareReconciliationBreakAdjustmentRequest> RequestAsync(string? offset, string breakId = "case")
        {
            var item = (await Queue.GetByIdAsync(Scope, breakId))!;
            var review = await H.Service.ReviewAsync(item, default);
            review.BlockedReason.Should().BeNull();
            var proposal = review.Proposal!;
            offset ??= proposal.OffsetAccountPaths.Single();
            var debitsCash = proposal.CashSide == AccountingTemplateLineSideDto.Debit;
            return new(item.BreakId, item.Version, proposal.AccountingDate, item.AccountingPeriodId!, proposal.Currency,
                debitsCash ? proposal.CashAccountPath : offset, debitsCash ? offset : proposal.CashAccountPath,
                "Reviewed against the statement.", EntityId: "entity", ProposalFingerprint: proposal.Fingerprint);
        }

        public Task<ManualJournalEntryDraftDto> SaveAsync(ManualJournalEntryDraftDto draft) =>
            Workbench.SaveDraftAsync(new(draft, "preparer", LedgerBookId: draft.LedgerBookId, TenantId: "tenant", CompanyId: "company"));

        public async Task<ManualJournalEntryDraftDto> ReverseAsync(ManualJournalEntryDraftDto posted) =>
            (await Workbench.ApplyLifecycleActionAsync(Action(posted, JournalEntryLifecycleActionDto.Reverse, "reviewer")))
                .GeneratedJournalEntries!.Single();

        public async Task<ManualJournalEntryDraftDto> RejectAsync(ManualJournalEntryDraftDto draft) =>
            (await Workbench.ApplyLifecycleActionAsync(Action(await SubmitAsync(draft, "preparer"), JournalEntryLifecycleActionDto.Reject, "reviewer"))).JournalEntry;

        public async Task<ManualJournalEntryDraftDto> RejectAsStandsAsync(ManualJournalEntryDraftDto draft) =>
            (await Workbench.ApplyLifecycleActionAsync(Action(draft, JournalEntryLifecycleActionDto.Reject, "reviewer"))).JournalEntry;

        public async Task<ManualJournalEntryDraftDto> ApproveAsync(ManualJournalEntryDraftDto submitted) =>
            (await Workbench.ApplyLifecycleActionAsync(Action(submitted, JournalEntryLifecycleActionDto.Approve, "reviewer"))).JournalEntry;

        /// <summary>The opposite entry as the workbench posts it: same bank reference, linked only by its source.</summary>
        public LedgerJournalEntryRecord Reversal(LedgerJournalEntryRecord original)
        {
            var id = Guid.NewGuid();
            var entry = original.Entry;
            return original with
            {
                SourceJournalEntryId = entry.JournalEntryId,
                Entry = new JournalEntry(id, entry.Timestamp, entry.Description, entry.Lines.Select(line => new LedgerEntry(
                    Guid.NewGuid(), id, line.Timestamp, line.Account, line.Credit, line.Debit, line.Description)).ToArray(), entry.Metadata)
            };
        }

        /// <summary>Posts cash the way another path would, without a workbench draft.</summary>
        public Task AppendCashAsync(string kind)
        {
            var id = Guid.NewGuid();
            var at = new DateTimeOffset(H.Booking.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            // The statement comparison accepts each of these names for the same bank account.
            var account = kind switch
            {
                "no account" => null,
                "other account" => Guid.NewGuid().ToString("D"),
                _ when kind.EndsWith("ledger reference", StringComparison.Ordinal) => LedgerReference,
                _ when kind.EndsWith("statement account", StringComparison.Ordinal) => H.Run.Import.ExternalAccountId,
                _ => H.Bank.AccountId.ToString("D")
            };
            var amount = kind == "other amount" ? 21m : 20m;
            var entry = new JournalEntry(id, at, "Posted elsewhere",
            [
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Bank fees", LedgerAccountType.Expense), amount, 0m, "Posted elsewhere"),
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: account), 0m, amount, "Posted elsewhere")
            ], new JournalEntryMetadata(EffectiveDate: kind == "other day" ? H.Booking.AddDays(-5) : H.Booking,
                SettlementReference: kind.StartsWith("same id", StringComparison.Ordinal) ? H.Match.SourceAllocations.Single().ExternalTransactionId : null,
                Tags: kind == "other bank line" ? new Dictionary<string, string> { ["bankMovement.statementLineId"] = Guid.NewGuid().ToString("D") } : null));
            Posted.Add(new(entry, H.Item.LedgerBookId!.Value, Guid.Parse(H.Item.AccountingPeriodId!), Guid.NewGuid(), null, 1, at));
            return Task.CompletedTask;
        }

        public Task<ManualJournalEntryDraftDto> SubmitAsync(ManualJournalEntryDraftDto draft, string preparer) =>
            Workbench.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, preparer, draft.Version,
                Notes: "Bank movement for review.", LedgerBookId: draft.LedgerBookId, TenantId: "tenant", CompanyId: "company"));

        public async Task<ManualJournalEntryDraftDto> PostAsync(ManualJournalEntryDraftDto draft, string preparer = "preparer", string reviewer = "reviewer")
        {
            var submitted = await SubmitAsync(draft, preparer);
            var approved = (await Workbench.ApplyLifecycleActionAsync(Action(submitted, JournalEntryLifecycleActionDto.Approve, reviewer))).JournalEntry;
            var posted = (await Workbench.ApplyLifecycleActionAsync(Action(approved, JournalEntryLifecycleActionDto.Post, reviewer))).JournalEntry;
            posted.Status.Should().Be(ManualJournalEntryStatusDto.Posted);
            return posted;
        }

        private static JournalEntryLifecycleActionRequestDto Action(ManualJournalEntryDraftDto draft, JournalEntryLifecycleActionDto action, string reviewer) =>
            new(draft.JournalEntryId, draft.FundProfileId, action, reviewer, draft.Version, Notes: "Reviewed bank evidence.",
                EvidenceLinks: [$"/api/workstation/evidence/subjects/accounting-record/{(action == JournalEntryLifecycleActionDto.Post ? "posting" : "approval")}/tenant/tenant/company/company/ledger-book/{draft.LedgerBookId:D}/{draft.PeriodId}"],
                LedgerBookId: draft.LedgerBookId, TenantId: "tenant", CompanyId: "company");

        private static ILedgerJournalStore JournalStore(BankProposalHarness h, List<LedgerJournalEntryRecord> records)
        {
            var bookId = h.Item.LedgerBookId!.Value;
            var periodId = Guid.Parse(h.Item.AccountingPeriodId!);
            var at = DateTimeOffset.UnixEpoch;
            var store = (ILedgerJournalStore)Substitute.For([typeof(ILedgerJournalStore), typeof(ILedgerPostingIdentityCollisionLookup)], []);
            store.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(bookId, "fund", Guid.NewGuid(),
                FundStructureNodeKindDto.Fund, "Main", "USD", at, at, AccountingPolicyId: "policy", AccountingPolicyVersion: "v1"));
            store.GetPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(new LedgerAccountingPeriod(periodId, bookId, 2026, 5,
                "2026-05", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "Open", at, null, 1));
            Task<IReadOnlyList<LedgerJournalEntryRecord>> All() => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(records.ToArray());
            store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(_ => All());
            store.GetByPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(_ => All());
            ((ILedgerPostingIdentityCollisionLookup)store).FindPostingIdentityCollisionsAsync(Arg.Any<LedgerPostingIdentity>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var identity = call.Arg<LedgerPostingIdentity>();
                    return Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(records.Where(r =>
                        r.Entry.JournalEntryId == identity.JournalEntryId || r.CommandId == identity.CommandId ||
                        r.SourceEventId == identity.SourceEventId || r.Entry.Metadata.IdempotencyKey == identity.IdempotencyKey).ToArray());
                });
            store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var write = AccountingPostingCommandValidator.NormalizeAndValidate(call.Arg<LedgerJournalEntryWrite>());
                records.Add(new(write.Entry, write.AggregateId, write.PeriodId, write.CommandId, write.CorrelationId, 1, at,
                    write.AccountingBasis, write.AccountingPolicyId, write.AccountingPolicyVersion, write.RuleId, write.RuleVersion,
                    write.SourceEventId, write.SourceJournalEntryId, write.PostingKind, write.AdjustmentApproval));
                return Task.CompletedTask;
            });
            return store;
        }
    }
}
