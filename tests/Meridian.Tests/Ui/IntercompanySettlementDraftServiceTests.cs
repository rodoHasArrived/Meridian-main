using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.TestSupport;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using static Meridian.Tests.TestSupport.IntercompanyBalanceConfirmationFixture;

namespace Meridian.Tests.Ui;

/// <summary>
/// After both sides approve settling 400,000 of June's confirmed 1,000,000 loan balance, each side's controller
/// pre-fills a journal that clears its intercompany account against cash (ADR-039). FinancialOperations prepares the
/// drafts and the workbench saves them, as the endpoint does. Nothing is submitted or posted here. Synthetic fixture only.
/// </summary>
public sealed class IntercompanySettlementDraftServiceTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ValueDate = new(2026, 7, 3);

    [Fact]
    public async Task AnApprovedSettlement_PrefillsOneBalancedDraftPerSide_ClearingItsIntercompanyAccountAgainstCash()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, drafts, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 400_000m);

        var (prepared, skipped) = await SaveAsync(drafter, approved);

        Assert.Empty(skipped);
        var lender = prepared.Single(item => item.Party == IntercompanyBalanceConfirmationPartyDto.PartyOne).Draft;
        var borrower = prepared.Single(item => item.Party == IntercompanyBalanceConfirmationPartyDto.PartyTwo).Draft;
        Assert.Equal([(AccountingTemplateLineSideDto.Credit, "a-recv", 400_000m), (AccountingTemplateLineSideDto.Debit, "a-cash", 400_000m)],
            lender.Lines.Select(line => (line.Side, line.Dimensions!.ChartAccountNodeId!, line.Amount)));
        Assert.Equal([(AccountingTemplateLineSideDto.Debit, "b-pay", 400_000m), (AccountingTemplateLineSideDto.Credit, "b-cash", 400_000m)],
            borrower.Lines.Select(line => (line.Side, line.Dimensions!.ChartAccountNodeId!, line.Amount)));
        Assert.Equal((LenderBook, BorrowerBook, ValueDate), (lender.LedgerBookId!.Value, borrower.LedgerBookId!.Value, lender.AccountingDate));
        Assert.Equal((Profile.ToString("D"), Borrower.ToString("D")), (lender.Lines[0].Dimensions!.AccountingArrangementId, lender.Lines[0].Dimensions!.CounterpartyId));
        Assert.Equal(IntercompanySettlementDraftService.TransactionId(approved.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyOne),
            lender.Lines[0].Dimensions!.IntercompanyTransactionId);
        Assert.Contains(lender.EvidenceLinks, link => link.StartsWith($"intercompany-settlement:{approved.InstructionId:D}/", StringComparison.Ordinal));
        Assert.Null(lender.SubmittedAtUtc);
        Assert.NotNull(await drafts.GetAsync("lender-fund", lender.JournalEntryId, default, Tenant, Company));
    }

    [Fact]
    public async Task ARetryReturnsTheRetainedDrafts_EvenAfterTheFirstSidePosts()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, _, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 400_000m);
        var first = await SaveAsync(drafter, approved, IntercompanyBalanceConfirmationPartyDto.PartyOne);
        // The lender's settlement posts on the confirmed date and lowers the lender's own receivable.
        fixture.Balances.Lender = 600_000m;

        // The borrower's side is drafted later; only the borrower's own confirmed balance is compared.
        var borrower = await SaveAsync(drafter, approved, IntercompanyBalanceConfirmationPartyDto.PartyTwo);
        var retry = await SaveAsync(drafter, approved);

        Assert.Equal(first.Drafts.Single().Draft.JournalEntryId, retry.Drafts.Single(item => item.Party == IntercompanyBalanceConfirmationPartyDto.PartyOne).Draft.JournalEntryId);
        Assert.All(retry.Drafts, item => Assert.True(item.Retained));
        Assert.Single(borrower.Drafts);
    }

    [Fact]
    public async Task ASideWhoseConfirmedBalanceMoved_IsNotDrafted_AndAnUnapprovedInstructionIsNotDraftedAtAll()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, _, settlements) = Drafting(fixture);
        var confirmed = await ConfirmedAsync(fixture);
        var proposed = await settlements.ProposeAsync(Tenant, Company, "treasury", Request(confirmed, 1_000m));
        Assert.Contains("only after both sides approve", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            drafter.Service.PrepareAsync(Tenant, Company, "treasury", proposed.InstructionId, new()))).Message);

        var approved = await settlements.ActAsync(Tenant, Company, "group-controller", proposed.InstructionId,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Approve, null, proposed.Version));
        fixture.Balances.Lender = 999_000m;
        Assert.Contains("Party one's posted balance", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            drafter.Service.PrepareAsync(Tenant, Company, "treasury", approved.InstructionId, new(IntercompanyBalanceConfirmationPartyDto.PartyOne)))).Message);
    }

    [Fact]
    public async Task AnotherCompanysSideIsSkipped_AndASideWithoutAnOffsetAccountIsLeftToTheWorkbench()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, _, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 400_000m, borrowerOffset: null);

        var (prepared, skipped) = await drafter.Service.PrepareAsync(Tenant, Company, "treasury", approved.InstructionId, new());
        Assert.Equal([IntercompanyBalanceConfirmationPartyDto.PartyOne], prepared.Select(item => item.Party));
        Assert.Contains(skipped, item => item.Contains("names no offset account", StringComparison.Ordinal));
        // Without this exact reference the hand-prepared journal would be mirrored, and cancellation would not see it.
        Assert.Contains(skipped, item => item.Contains(IntercompanySettlementDraftService.TransactionId(approved.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyTwo), StringComparison.Ordinal));

        fixture.Owners["borrower-fund"] = new("borrower-fund", Tenant, "company-b");
        var (_, other) = await drafter.Service.PrepareAsync(Tenant, Company, "treasury", approved.InstructionId, new());
        Assert.Contains(other, item => item.Contains("belongs to another company", StringComparison.Ordinal));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => drafter.Service.PrepareAsync(Tenant, Company, "treasury", approved.InstructionId,
            new(IntercompanyBalanceConfirmationPartyDto.PartyTwo)));
    }

    [Fact]
    public async Task AnApprovedSettlement_IsCancelledOnlyAfterBothDraftsAreRejected_AndThenFreesItsAmount()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, drafts, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 1_000_000m);
        var saved = await SaveAsync(drafter, approved);
        IntercompanySettlementActionRequest Cancel() => new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, approved.Version, "Paid outside the group");

        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel()));
        await drafts.SaveAsync(saved.Drafts[0].Draft with { Status = ManualJournalEntryStatusDto.Rejected });
        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel()));
        await drafts.SaveAsync(saved.Drafts[1].Draft with { Status = ManualJournalEntryStatusDto.Rejected });
        var cancelled = await drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel());

        Assert.Equal(IntercompanySettlementStatusDto.Cancelled, cancelled.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.PrepareAsync(Tenant, Company, "treasury", approved.InstructionId, new()));
        var confirmed = (await fixture.ConfirmationStore.FindAsync(Profile, MonthEnd, Company))!;
        Assert.Equal(1_000_000m, (await settlements.ProposeAsync(Tenant, Company, "treasury", Request(confirmed, 1_000_000m))).Amount);
        // The posting authority finds the cancelled instruction from the leg's transaction identity.
        Assert.Equal(approved.InstructionId, IntercompanySettlementDraftService.InstructionIdOf(
            IntercompanySettlementDraftService.TransactionId(approved.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyTwo)));
        Assert.Null(IntercompanySettlementDraftService.InstructionIdOf("fee-transaction-one"));
    }

    [Fact]
    public async Task AnApprovedSettlement_IsCancelledOnlyWhileItsPostedJournalsAndCorrectionsNetToZero()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, drafts, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 1_000_000m);
        var saved = await SaveAsync(drafter, approved);
        // The lender posted and drafted a reversal; the borrower's draft was rejected in review.
        await drafts.SaveAsync(saved.Drafts[0].Draft with { Status = ManualJournalEntryStatusDto.Reversed });
        await drafts.SaveAsync(saved.Drafts[1].Draft with { Status = ManualJournalEntryStatusDto.Rejected });
        var ledger = Ledger(fixture);
        var settled = Cleared(approved, saved.Drafts[0].Draft.JournalEntryId, null, 1_000_000m);
        ledger.Add(settled);

        await RefusedAsync(); // The draft reads Reversed, but its reversal has not reached the ledger.
        var reversal = Cleared(approved, Guid.NewGuid(), settled.Entry.JournalEntryId, -1_000_000m);
        var reinstatement = Cleared(approved, Guid.NewGuid(), reversal.Entry.JournalEntryId, 1_000_000m);
        ledger.AddRange([reversal, reinstatement]);
        await RefusedAsync(); // Reversing the reversal put the settlement back into effect.
        ledger.Add(Cleared(approved, Guid.NewGuid(), reinstatement.Entry.JournalEntryId, -1_000_000m));

        Assert.False((await CancelAsync()).IsActive);

        Task<IntercompanySettlementInstructionDto> CancelAsync() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, approved.Version, "Wrong value date"));
        Task RefusedAsync() => Assert.ThrowsAsync<InvalidOperationException>(CancelAsync);
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Posted)]
    [InlineData(ManualJournalEntryStatusDto.CloseLocked)]
    public async Task ASettlementReversedByAPriorPeriodAdjustment_IsCancelled_AlthoughItsClosedDraftKeepsItsStatus(ManualJournalEntryStatusDto status)
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, drafts, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 1_000_000m);
        var saved = await SaveAsync(drafter, approved);
        await drafts.SaveAsync(saved.Drafts[0].Draft with { Status = status });
        await drafts.SaveAsync(saved.Drafts[1].Draft with { Status = ManualJournalEntryStatusDto.Rejected });
        IntercompanySettlementActionRequest Cancel() => new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, approved.Version, "Wrong value date");
        var ledger = Ledger(fixture);
        var settled = Cleared(approved, saved.Drafts[0].Draft.JournalEntryId, null, 1_000_000m);
        ledger.Add(settled);

        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel()));
        ledger.Add(Cleared(approved, Guid.NewGuid(), settled.Entry.JournalEntryId, -1_000_000m));
        Assert.False((await drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel())).IsActive);
    }

    [Fact]
    public async Task AReversalRebookedUnderAnotherIdentity_StillBlocksCancellation()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, drafts, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 1_000_000m);
        var saved = await SaveAsync(drafter, approved);
        await drafts.SaveAsync(saved.Drafts[0].Draft with { Status = ManualJournalEntryStatusDto.Reversed });
        await drafts.SaveAsync(saved.Drafts[1].Draft with { Status = ManualJournalEntryStatusDto.Rejected });
        var settled = Cleared(approved, saved.Drafts[0].Draft.JournalEntryId, null, 1_000_000m);
        var reversal = Cleared(approved, Guid.NewGuid(), settled.Entry.JournalEntryId, -1_000_000m);
        // The settlement's own identity nets to zero, but the correction still moved the balance.
        Ledger(fixture).AddRange([settled, reversal, Cleared(approved, Guid.NewGuid(), reversal.Entry.JournalEntryId, 400_000m, "loan-repayment-one")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, approved.Version, "Wrong value date")));
    }

    [Fact]
    public async Task ASettlementJournalPreparedByHand_BlocksCancellationUntilItIsReversed()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var (drafter, _, settlements) = Drafting(fixture);
        var approved = await ApprovedAsync(fixture, settlements, 1_000_000m);
        IntercompanySettlementActionRequest Cancel() => new(Guid.NewGuid(), IntercompanySettlementActionDto.Cancel, null, approved.Version, "Wrong value date");
        var ledger = Ledger(fixture);
        var byHand = Cleared(approved, Guid.NewGuid(), null, 1_000_000m);
        ledger.Add(byHand);

        await Assert.ThrowsAsync<InvalidOperationException>(() => drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel()));
        ledger.Add(Cleared(approved, Guid.NewGuid(), byHand.Entry.JournalEntryId, -1_000_000m));
        Assert.False((await drafter.Service.CancelAsync(Tenant, Company, "group-controller", approved.InstructionId, Cancel())).IsActive);
    }

    /// <summary>The lender book's posted journals, queried the way the ledger store filters them.</summary>
    private static List<LedgerJournalEntryRecord> Ledger(IntercompanyBalanceConfirmationFixture fixture)
    {
        var posted = new List<LedgerJournalEntryRecord>();
        fixture.Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<LedgerJournalEntryQuery>();
            return (IReadOnlyList<LedgerJournalEntryRecord>)posted.Where(record => query.LedgerBookId == record.AggregateId
                && (query.JournalEntryId is null || query.JournalEntryId == record.Entry.JournalEntryId)
                && (query.SourceJournalEntryId is null || query.SourceJournalEntryId == record.SourceJournalEntryId)
                && (query.LineDimensions?.IntercompanyTransactionId is not { } transaction
                    || record.Entry.Lines.Any(line => line.Dimensions?.IntercompanyTransactionId == transaction))).ToArray();
        });
        return posted;
    }

    private static LedgerJournalEntryRecord Cleared(IntercompanySettlementInstructionDto instruction, Guid id, Guid? correctionOf, decimal amount, string? transaction = null)
    {
        var (debit, credit) = amount > 0m ? (amount, 0m) : (0m, -amount);
        return new(new JournalEntry(id, At, "Settlement",
            [new(Guid.NewGuid(), id, At, new("Cash", LedgerAccountType.Asset), debit, credit, "Settlement"),
             new(Guid.NewGuid(), id, At, new("Intercompany receivable", LedgerAccountType.Asset), credit, debit, "Settlement",
                 dimensions: new() { IntercompanyTransactionId = transaction
                     ?? IntercompanySettlementDraftService.TransactionId(instruction.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyOne) })]),
            LenderBook, Guid.NewGuid(), null, null, 1, At)
        { SourceJournalEntryId = correctionOf };
    }

    private static async Task<IntercompanyBalanceConfirmationDto> ConfirmedAsync(IntercompanyBalanceConfirmationFixture fixture)
    {
        var proposed = await fixture.Service.ProposeAsync(Tenant, Company, "accounting-operations", new(Guid.NewGuid(), Profile, MonthEnd));
        var lender = await fixture.Service.ActAsync(Tenant, Company, "lender-controller", proposed.ConfirmationId, Confirm(proposed, IntercompanyBalanceConfirmationPartyDto.PartyOne));
        return await fixture.Service.ActAsync(Tenant, Company, "borrower-controller", proposed.ConfirmationId, Confirm(lender, IntercompanyBalanceConfirmationPartyDto.PartyTwo));
    }

    private static async Task<IntercompanySettlementInstructionDto> ApprovedAsync(IntercompanyBalanceConfirmationFixture fixture,
        IntercompanySettlementService settlements, decimal amount, string? borrowerOffset = "b-cash")
    {
        var confirmed = await ConfirmedAsync(fixture);
        var proposed = await settlements.ProposeAsync(Tenant, Company, "treasury", Request(confirmed, amount) with { PartyTwoOffsetAccountNodeId = borrowerOffset });
        return await settlements.ActAsync(Tenant, Company, "group-controller", proposed.InstructionId,
            new(Guid.NewGuid(), IntercompanySettlementActionDto.Approve, null, proposed.Version));
    }

    private static ProposeIntercompanySettlementRequest Request(IntercompanyBalanceConfirmationDto confirmed, decimal amount)
        => new(Guid.NewGuid(), confirmed.ConfirmationId, confirmed.Version, confirmed.BalanceDigest, amount, "USD", ValueDate, "a-cash", "b-cash");

    private sealed record Saved(IReadOnlyList<(IntercompanyBalanceConfirmationPartyDto Party, ManualJournalEntryDraftDto Draft, bool Retained)> Drafts,
        IReadOnlyList<string> Skipped);

    /// <summary>Prepares in FinancialOperations and saves through the workbench, exactly as the endpoint adapter does.</summary>
    private static async Task<Saved> SaveAsync((IntercompanySettlementDraftService Service, ManualJournalEntryWorkbenchService Workbench) drafter,
        IntercompanySettlementInstructionDto instruction, IntercompanyBalanceConfirmationPartyDto? party = null)
    {
        var (drafts, skipped) = await drafter.Service.PrepareAsync(Tenant, Company, "treasury", instruction.InstructionId, new(party));
        var saved = new List<(IntercompanyBalanceConfirmationPartyDto, ManualJournalEntryDraftDto, bool)>();
        foreach (var (side, draft, retained) in drafts)
            saved.Add((side, retained ? draft : await drafter.Workbench.SaveAutomatedDraftAsync(new(draft, "treasury",
                IntercompanySettlementDraftService.SourcePrefix + draft.JournalEntryId.ToString("D"), LedgerBookId: draft.LedgerBookId,
                TenantId: Tenant, CompanyId: Company), default), retained));
        return new(saved, skipped);
    }

    private static ((IntercompanySettlementDraftService Service, ManualJournalEntryWorkbenchService Workbench) Drafter,
        InMemoryManualJournalEntryDraftStore Drafts, IntercompanySettlementService Settlements) Drafting(IntercompanyBalanceConfirmationFixture fixture)
    {
        var bindings = Substitute.For<IIntercompanyAccountBindingStore>();
        var configuration = Substitute.For<IAccountingConfigurationService>();
        foreach (var (book, fund, prefix) in new[] { (LenderBook, "lender-fund", "a"), (BorrowerBook, "borrower-fund", "b") })
        {
            IReadOnlyList<LedgerAccountingPeriod> periods = [new LedgerAccountingPeriod(Guid.NewGuid(), book, 2026, 7, "July", new(2026, 7, 1), new(2026, 7, 31), "Open", At, null, 1)];
            fixture.Journals.ListPeriodsAsync(book, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(periods);
            IReadOnlyList<ChartOfAccountsNodeDto> chart =
            [
                new($"{prefix}-recv", "Assets:Intercompany receivable", "Intercompany receivable", "Asset", IntercompanyRole: IntercompanyAccountRoleDto.Receivable),
                new($"{prefix}-pay", "Liabilities:Intercompany payable", "Intercompany payable", "Liability", IntercompanyRole: IntercompanyAccountRoleDto.Payable),
                new($"{prefix}-cash", "Assets:Cash", "Cash", "Asset")
            ];
            IReadOnlyList<IntercompanyAccountBindingDto> bound = chart.Where(account => account.IntercompanyRole is not null)
                .Select(account => new IntercompanyAccountBindingDto(Guid.NewGuid(), Guid.NewGuid(), 1, book, account.NodeId,
                    account.IntercompanyRole!.Value, account.Path, account.AccountName, account.AccountType, new(2026, 1, 1), null,
                    [], Tenant, Company, "reviewer", At, "Synthetic fixture")).ToArray();
            bindings.ListAsync(book, ValueDate, Arg.Any<CancellationToken>()).Returns(bound);
            configuration.GetWorkspaceAsync(fund, book, Arg.Any<CancellationToken>(), Tenant, Company)
                .Returns(new AccountingConfigurationWorkspaceDto(fund, book, default, "v1", At, [], chart, [], [], [], []));
        }
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, new InMemoryAccountingActionAuditStore());
        var settlements = new IntercompanySettlementService(fixture.Settlements!, fixture.Service, fixture.ConfirmationStore);
        return ((new IntercompanySettlementDraftService(settlements, fixture.Service, fixture.Journals, bindings, configuration, drafts), workbench),
            drafts, settlements);
    }
}
