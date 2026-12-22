using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Tests.FinancialOperations.PrivateCapital;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Unit register capital carried through the real journal workbench into a posted ledger. Figures are
/// worked by hand: 1,000,000 and 200,000 subscribed at 10; a 120,000 gain makes 120,000 units worth 11;
/// 10,000 units redeemed for 110,000; 11,000 distributed over 90,000 and 20,000 units as 9,000 and 2,000.
/// </summary>
public sealed partial class AccountingConfigurationServiceTests
{
    private const string UnitEvidence = "evidence://evidence-vault/ev-0123456789abcdef01234567";
    private static readonly DateOnly UnitOpening = new(2026, 6, 1);
    private static readonly DateOnly UnitSecondDealing = new(2026, 6, 10);
    private static readonly DateOnly UnitRedemption = new(2026, 6, 20);
    private static readonly DateOnly UnitRecordDate = new(2026, 6, 25);

    [Fact]
    public async Task FundUnitJournals_FromApprovedActivityToSettledPayables_TieAtEveryStep()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var view = await fund.DealEverythingAsync();

        var before = await fund.TieAsync();
        before.RegisterNetCapital.Should().Be(1_079_000m); // 1,000,000 + 200,000 − 110,000 − 11,000
        before.LedgerNetCapital.Should().Be(0m);
        before.OutstandingPayables.Should().Be(121_000m);
        before.Rows.Should().OnlyContain(row => row.Status == FundUnitLedgerTieStatus.NotPosted);

        foreach (var activity in view.Activities)
            await fund.PrepareAndPostAsync(activity.ActivityId);

        // Drafting changed nothing by itself; only posting moved capital, and once.
        fund.Journals.Appended.Should().HaveCount(5);
        var posted = await fund.TieAsync();
        posted.IsTied.Should().BeTrue();
        posted.LedgerNetCapital.Should().Be(1_079_000m);
        posted.OutstandingPayables.Should().Be(121_000m, "a posted payable is owed, not paid");
        fund.Journals.Appended.SelectMany(write => write.Entry.Lines).Should()
            .NotContain(line => line.Account.AccountType == LedgerAccountType.Revenue || line.Account.AccountType == LedgerAccountType.Expense,
                "money paid in or out is never investment performance");
        Balance(fund, "Redemption Payable").Should().Be(-110_000m);
        Balance(fund, "Fund Distribution Payable").Should().Be(-11_000m);
        Balance(fund, "Cash").Should().Be(1_200_000m);

        var redemption = posted.Rows.Single(row => row.Kind == ManualJournalEntryTypeDto.Redemption);
        await fund.PayAndPostAsync(redemption, 60_000m, new DateOnly(2026, 6, 26), "wire-1");
        var partial = (await fund.TieAsync()).Rows.Single(row => row.FundEventId == "red-a");
        (partial.Status, partial.Paid, partial.Outstanding).Should().Be((FundUnitLedgerTieStatus.Matched, 60_000m, 50_000m));
        await fund.PayAndPostAsync(redemption, 50_000m, new DateOnly(2026, 6, 29), "wire-2");

        var final = await fund.TieAsync();
        final.IsTied.Should().BeTrue();
        final.LedgerNetCapital.Should().Be(1_079_000m, "a payment settles a payable and moves no capital");
        final.OutstandingPayables.Should().Be(11_000m);
        final.Rows.Where(row => row.Kind == ManualJournalEntryTypeDto.Distribution).Select(row => (row.InvestorId, row.RegisterAmount, row.CapitalAccountId))
            .Should().BeEquivalentTo([("investor-a", -9_000m, "capital-a"), ("investor-b", -2_000m, "capital-b")]);
        Balance(fund, "Redemption Payable").Should().Be(0m);
        Balance(fund, "Cash").Should().Be(1_090_000m);

        // The close cockpit's projection reads each payment as its own event and asks no capital movement of it.
        var activityView = await fund.Workbench.GetPrivateCapitalActivityAsync("fund-alpha", ManualJournalLedgerBookId, default, WorkpaperTenant, WorkpaperCompany);
        activityView.FundEvents.Where(item => item.IsPosted).Should().HaveCount(7);
        activityView.FundEvents.Where(item => item.IsPosted).SelectMany(item => item.ValidationIssues).Select(issue => issue.Code)
            .Should().NotContain(["private-capital.capital-account-impact-missing", "private-capital.fund-event-type-conflict", "private-capital.effective-date-conflict"]);
        activityView.FundEvents.Where(item => item.IsPosted).Sum(item => item.NetCapitalActivity).Should().Be(1_079_000m);
        // The dealing workpaper reads the same journals: 1,200,000 subscribed less 110,000 redeemed.
        (await new CapitalPostingWorkpaperService(fund.Drafts, fund.Journals).GetAsync(WorkpaperScope))!.CurrencyTotals
            .Should().ContainSingle().Which.PostedLedgerAmount.Should().Be(1_090_000m);
    }

    [Fact]
    public async Task FundUnitJournals_RepeatedRequest_ReturnsTheSameDraft_AndPostsOnce()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var activity = (await fund.OpenWithFirstDealingAsync()).Activities.Single();

        var first = await fund.PrepareAsync(activity.ActivityId);
        var again = await fund.PrepareAsync(activity.ActivityId);

        again.Drafts.Single().Should().BeEquivalentTo(first.Drafts.Single() with { AlreadyPrepared = true });
        (await fund.Drafts.ListAsync("fund-alpha", ManualJournalLedgerBookId, default, WorkpaperTenant, WorkpaperCompany)).Should().ContainSingle();
        await fund.PostAsync(first.Drafts.Single().JournalEntryId);
        (await fund.PrepareAsync(activity.ActivityId)).Drafts.Single().Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        fund.Journals.Appended.Should().ContainSingle();
    }

    [Fact]
    public async Task FundUnitJournals_ActivityCorrectedWhileDraftWaits_BlocksTheStaleJournal()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var original = (await fund.OpenWithFirstDealingAsync()).Activities.Single();
        var stale = (await fund.PrepareAsync(original.ActivityId)).Drafts.Single().JournalEntryId;
        var submitted = await fund.SubmitAsync(stale);
        await fund.DealAsync(FundUnitRegisterScenario.Dealing(UnitOpening, 0m, FundUnitRegisterScenario.Subscribe("sub-a", "investor-a", 900_000m)) with { CorrectsActivityId = original.ActivityId });

        var approve = () => fund.ApproveAsync(submitted);
        await approve.Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation issues*");
        fund.Journals.Appended.Should().BeEmpty();

        // The replacement waits until the stale draft is out of the way, so both can never post.
        var corrected = (await fund.ViewAsync()).Activities.Single(item => item.Status == FundUnitActivityStatus.Approved);
        var early = () => fund.PrepareAsync(corrected.ActivityId);
        await early.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{stale:D}*");
        await fund.ActAsync(submitted, JournalEntryLifecycleActionDto.Reject, "reviewer", "approval");
        await fund.PrepareAndPostAsync(corrected.ActivityId);
        (await fund.TieAsync()).LedgerNetCapital.Should().Be(900_000m);
    }

    [Fact]
    public async Task FundUnitJournals_EditedDraft_CannotLeaveTheRegisterOrPostAnotherAmount()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var activity = (await fund.OpenWithFirstDealingAsync()).Activities.Single();
        var id = (await fund.PrepareAsync(activity.ActivityId)).Drafts.Single().JournalEntryId;
        var draft = await fund.DraftAsync(id);

        // A client can change the lines, drop the source key and claim to be a reversal; none of it frees the draft.
        var edited = await fund.Workbench.SaveDraftAsync(new(draft with
        {
            Lines = draft.Lines.Select(line => line with { Amount = 1_500_000m }).ToArray(),
            TreasuryContext = draft.TreasuryContext! with { IdempotencyKey = "manual" },
            ReversalOfJournalEntryId = Guid.NewGuid()
        }, "maker", LedgerBookId: ManualJournalLedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));

        edited.Status.Should().Be(ManualJournalEntryStatusDto.NeedsFix);
        edited.TreasuryContext!.IdempotencyKey.Should().Be(draft.TreasuryContext!.IdempotencyKey);
        edited.ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.unit-register-source-required" && issue.Message.Contains("1000000"));
        var submit = () => fund.SubmitAsync(id);
        await submit.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task FundUnitJournals_PaymentIsRefusedBeyondWhatIsOwed_CountingPaymentsStillWaiting()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var view = await fund.DealEverythingAsync();
        var row = (await fund.TieAsync()).Rows.Single(item => item.FundEventId == "red-a");
        var paidOn = new DateOnly(2026, 6, 26);

        var unposted = () => fund.PayAsync(row, 1m, paidOn, "wire-0");
        await unposted.Should().ThrowAsync<InvalidOperationException>().WithMessage("Post the payable*");
        foreach (var activity in view.Activities)
            await fund.PrepareAndPostAsync(activity.ActivityId);

        var first = await fund.PayAsync(row, 60_000m, paidOn, "wire-1");
        (await fund.PayAsync(row, 60_000m, paidOn, "WIRE-1")).Drafts.Single().AlreadyPrepared.Should().BeTrue("one bank reference is one payment");
        foreach (var (amount, reference, message) in new[] { (50_000.01m, "wire-2", "*60000 is already waiting*"), (40_000m, "wire-1", "*already recorded*") })
        {
            var refused = () => fund.PayAsync(row, amount, paidOn, reference);
            await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        }
        var stranger = () => fund.PayAsync(row with { InvestorId = "investor-b" }, 1m, paidOn, "wire-3");
        await stranger.Should().ThrowAsync<InvalidOperationException>().WithMessage("*owes this investor nothing*");
        var early = () => fund.PayAsync(row, 1m, UnitRedemption.AddDays(-1), "wire-4");
        await early.Should().ThrowAsync<ArgumentException>().WithMessage("*cannot precede*");

        await fund.PostAsync(first.Drafts.Single().JournalEntryId);
        await fund.PayAndPostAsync(row, 50_000m, paidOn, "wire-2");
        (await fund.TieAsync()).Rows.Single(item => item.FundEventId == "red-a").Outstanding.Should().Be(0m);
    }

    [Fact]
    public async Task FundUnitJournals_PostingInterruptedBeforeTheDraftIsMarked_CanBeFinishedWithoutPostingTwice()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        foreach (var activity in (await fund.DealEverythingAsync()).Activities)
            await fund.PrepareAndPostAsync(activity.ActivityId);
        var row = (await fund.TieAsync()).Rows.Single(item => item.FundEventId == "red-a");
        var id = (await fund.PayAsync(row, 110_000m, new DateOnly(2026, 6, 26), "wire-1")).Drafts.Single().JournalEntryId;
        var approved = await fund.ApproveAsync(await fund.SubmitAsync(id));
        await fund.ActAsync(approved, JournalEntryLifecycleActionDto.Post, "controller", "posting");

        // What the queue holds after a crash between the ledger append and the draft update.
        (await fund.Register.FindDraftConflictAsync(approved)).Should().BeNull();
        (await fund.Register.FindDraftConflictAsync(approved with { JournalEntryId = Guid.NewGuid() })).Should().Contain("more than the 0");
        (await fund.TieAsync()).Rows.Single(item => item.FundEventId == "red-a").Paid.Should().Be(110_000m);
    }

    [Fact]
    public async Task FundUnitJournals_ReversedJournal_ReopensTheOrder_AndAReplacementPosts()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var activity = (await fund.OpenWithFirstDealingAsync()).Activities.Single();
        var original = await fund.PrepareAndPostAsync(activity.ActivityId);

        var reversal = (await fund.ActAsync(await fund.DraftAsync(original), JournalEntryLifecycleActionDto.Reverse, "supervisor", "reversal")).GeneratedJournalEntries.Single();
        // The reversal is only a draft, so the original still stands and nothing replaces it yet.
        var early = () => fund.PrepareAsync(activity.ActivityId);
        await early.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already posted*");
        await fund.PostAsync(reversal.JournalEntryId);

        var reopened = await fund.TieAsync();
        reopened.LedgerNetCapital.Should().Be(0m);
        reopened.Rows.Single().Status.Should().Be(FundUnitLedgerTieStatus.NotPosted);
        (await fund.PrepareAndPostAsync(activity.ActivityId)).Should().NotBe(original);
        var tie = await fund.TieAsync();
        (tie.IsTied, tie.LedgerNetCapital).Should().Be((true, 1_000_000m));
    }

    [Fact]
    public async Task FundUnitJournals_CapitalAccount_IsRequiredOnceThenHeld()
    {
        await using var fund = await UnitLedgerFixture.CreateAsync();
        var view = await fund.DealEverythingAsync();
        var first = view.Activities[0].ActivityId;
        var missing = () => fund.PrepareAsync(first, accounts: []);
        await missing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Name the capital account of investor-a*");
        await fund.PrepareAndPostAsync(first);

        var redemption = view.Activities[2].ActivityId;
        var other = () => fund.PrepareAsync(redemption, accounts: [new("investor-a", "capital-z")]);
        await other.Should().ThrowAsync<InvalidOperationException>().WithMessage("*capital-a; use that account*");
        (await fund.PrepareAsync(redemption, accounts: [])).Drafts.Should().ContainSingle();
        var unknown = () => fund.PrepareAsync(Guid.NewGuid());
        await unknown.Should().ThrowAsync<InvalidOperationException>().WithMessage("*still in effect*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task FundUnitJournals_PostgresLedger_RestartFindsSettledRedemption()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var book = (await (await WorkpaperJournalStoreAsync()).GetLedgerBookAsync(ManualJournalLedgerBookId))!;
        await database.JournalStore.SaveLedgerBookAsync(book);
        await database.JournalStore.SavePeriodAsync(ManualJournalAccountingPeriod("Open") with { Version = 0, MutationActor = "controller" }, 0);
        await using var fund = await UnitLedgerFixture.CreateAsync(database.JournalStore, new PostgresManualJournalEntryDraftStore(database.Options));
        foreach (var activity in (await fund.DealEverythingAsync()).Activities)
            await fund.PrepareAndPostAsync(activity.ActivityId);
        await fund.PayAndPostAsync((await fund.TieAsync()).Rows.Single(row => row.FundEventId == "red-a"), 110_000m, new DateOnly(2026, 6, 26), "wire-1");

        var restarted = new FundUnitRegisterService(new FilePrivateCapitalRecordStore(fund.Root), new PostgresLedgerJournalStore(database.Options), fund.Time);
        var tie = await restarted.TieOutAsync(WorkpaperScope, FundUnitRegisterScenario.Class);
        (tie.IsTied, tie.LedgerNetCapital, tie.OutstandingPayables).Should().Be((true, 1_079_000m, 11_000m));
    }

    private static decimal Balance(UnitLedgerFixture fund, string account) => fund.Journals.Appended.SelectMany(write => write.Entry.Lines)
        .Where(line => line.Account.Name == account).Sum(line => line.Debit - line.Credit);

    private sealed class UnitLedgerFixture : IAsyncDisposable
    {
        private static readonly FundUnitCapitalAccount[] Accounts = [new("investor-a", "capital-a"), new("investor-b", "capital-b")];
        public required string Root { get; init; }
        public required FundUnitRegisterScenario.Clock Time { get; init; }
        public required FundUnitRegisterService Register { get; init; }
        public required ManualJournalEntryWorkbenchService Workbench { get; init; }
        public required FundUnitJournalIntakeService Intake { get; init; }
        public required IManualJournalEntryDraftStore Drafts { get; init; }
        public required WritableManualJournalLedgerJournalStore Journals { get; init; }

        public static async Task<UnitLedgerFixture> CreateAsync(ILedgerJournalStore? ledger = null, IManualJournalEntryDraftStore? drafts = null)
        {
            var configuration = await CreateWorkpaperConfigurationAsync();
            foreach (var name in new[] { "Redemption Payable", "Fund Distribution Payable" })
                await configuration.UpsertChartNodeAsync(new("fund-alpha", new ChartOfAccountsNodeDto(name, "Liabilities:" + name, name, "Liability"), "operator",
                    TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
            var memory = await WorkpaperJournalStoreAsync();
            ledger ??= memory;
            drafts ??= new InMemoryManualJournalEntryDraftStore();
            var root = Path.Combine(Path.GetTempPath(), "fund-unit-journals-" + Guid.NewGuid().ToString("N"));
            var time = new FundUnitRegisterScenario.Clock(new DateTimeOffset(2026, 6, 30, 9, 0, 0, TimeSpan.Zero));
            var register = new FundUnitRegisterService(new FilePrivateCapitalRecordStore(root), ledger, time);
            var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, new InMemoryAccountingActionAuditStore(), journalStore: ledger, unitRegister: register);
            return new()
            {
                Root = root,
                Time = time,
                Register = register,
                Workbench = workbench,
                Drafts = drafts,
                Journals = memory,
                Intake = new(register, new AutomatedJournalDraftIntakeService(workbench, drafts, configuration).AdmitCapitalDraftsAsync, drafts, time)
            };
        }

        public async Task<FundUnitRegisterView> OpenWithFirstDealingAsync()
        {
            await Register.OpenAsync(WorkpaperScope, new(Guid.NewGuid(), FundUnitRegisterScenario.Class, new("Class A", 10m, UnitOpening), "Synthetic class"), "maker");
            return await DealAsync(FundUnitRegisterScenario.Dealing(UnitOpening, 0m, FundUnitRegisterScenario.Subscribe("sub-a", "investor-a", 1_000_000m)));
        }

        public async Task<FundUnitRegisterView> DealEverythingAsync()
        {
            await OpenWithFirstDealingAsync();
            await DealAsync(FundUnitRegisterScenario.Dealing(UnitSecondDealing, 1_000_000m, FundUnitRegisterScenario.Subscribe("sub-b", "investor-b", 200_000m)));
            await DealAsync(FundUnitRegisterScenario.Dealing(UnitRedemption, 1_320_000m, FundUnitRegisterScenario.Redeem("red-a", "investor-a", 10_000m)));
            var revision = (await ViewAsync()).Revision;
            await Register.ProposeDistributionAsync(WorkpaperScope, FundUnitRegisterScenario.Class, new(Guid.NewGuid(), revision,
                new("dist-1", UnitRecordDate, new DateOnly(2026, 7, 5), 11_000m, 1_210_000m, "synthetic declaration"), "Declared"), "maker");
            return await ApproveAsync();
        }

        public async Task<FundUnitRegisterView> DealAsync(FundUnitRegisterDealingInput input)
        {
            await Register.ProposeDealingAsync(WorkpaperScope, FundUnitRegisterScenario.Class, new(Guid.NewGuid(), (await ViewAsync()).Revision, input, "Priced"), "maker");
            return await ApproveAsync();
        }

        private async Task<FundUnitRegisterView> ApproveAsync()
        {
            var view = await ViewAsync();
            return await Register.DecideAsync(WorkpaperScope, FundUnitRegisterScenario.Class, view.Activities.Single(item => item.Status == FundUnitActivityStatus.Proposed).ActivityId,
                new(Guid.NewGuid(), view.Revision, true, "Agreed"), "checker");
        }

        public Task<FundUnitRegisterView> ViewAsync() => Register.GetAsync(WorkpaperScope, FundUnitRegisterScenario.Class);
        public Task<FundUnitLedgerTieOut> TieAsync() => Register.TieOutAsync(WorkpaperScope, FundUnitRegisterScenario.Class);

        public Task<FundUnitJournalIntakeResult> PrepareAsync(Guid activityId, FundUnitCapitalAccount[]? accounts = null) =>
            Intake.PrepareAsync(WorkpaperScope, FundUnitRegisterScenario.Class, activityId,
                new(ManualJournalPeriodId.ToString("D"), accounts ?? Accounts, [UnitEvidence]), "maker");

        public Task<FundUnitJournalIntakeResult> PayAsync(FundUnitLedgerTieRow row, decimal amount, DateOnly date, string reference) =>
            Intake.PreparePaymentAsync(WorkpaperScope, FundUnitRegisterScenario.Class, new(row.ActivityId!.Value, row.FundEventId, row.InvestorId!, amount, date, reference,
                ManualJournalPeriodId.ToString("D"), [UnitEvidence]), "maker");

        /// <summary>Posts every journal the activity needs and returns the last.</summary>
        public async Task<Guid> PrepareAndPostAsync(Guid activityId)
        {
            var id = Guid.Empty;
            foreach (var draft in (await PrepareAsync(activityId)).Drafts)
            {
                draft.Issues.Should().BeEmpty();
                await PostAsync(id = draft.JournalEntryId);
            }
            return id;
        }

        public async Task PayAndPostAsync(FundUnitLedgerTieRow row, decimal amount, DateOnly date, string reference) =>
            await PostAsync((await PayAsync(row, amount, date, reference)).Drafts.Single().JournalEntryId);

        public async Task PostAsync(Guid id) =>
            await ActAsync(await ApproveAsync(await SubmitAsync(id)), JournalEntryLifecycleActionDto.Post, "controller", "posting");

        public async Task<ManualJournalEntryDraftDto> DraftAsync(Guid id) => (await Drafts.GetAsync("fund-alpha", id, default, WorkpaperTenant, WorkpaperCompany))!;

        public async Task<ManualJournalEntryDraftDto> SubmitAsync(Guid id)
        {
            var draft = await DraftAsync(id);
            return await Workbench.SubmitApprovalAsync(new(id, "fund-alpha", "maker", draft.Version, LedgerBookId: ManualJournalLedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        }

        public async Task<ManualJournalEntryDraftDto> ApproveAsync(ManualJournalEntryDraftDto draft) =>
            (await ActAsync(draft, JournalEntryLifecycleActionDto.Approve, "reviewer", "approval")).JournalEntry;

        public Task<JournalEntryLifecycleActionResultDto> ActAsync(ManualJournalEntryDraftDto draft, JournalEntryLifecycleActionDto action, string actor, string evidence) =>
            Workbench.ApplyLifecycleActionAsync(new(draft.JournalEntryId, "fund-alpha", action, actor, draft.Version, Notes: "Synthetic review.",
                EvidenceLinks: [WorkpaperLifecycleEvidence(draft, evidence)], LedgerBookId: ManualJournalLedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
