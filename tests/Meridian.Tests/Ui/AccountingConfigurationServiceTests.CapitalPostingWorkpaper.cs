using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingConfigurationServiceTests
{
    private const string WorkpaperTenant = "synthetic-tenant";
    private const string WorkpaperCompany = "synthetic-company";

    private static PrivateCapitalScopeDto WorkpaperScope => new(WorkpaperTenant, WorkpaperCompany,
        "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "fund-alpha", ManualJournalLedgerBookId, "USD");

    private static string WorkpaperLifecycleEvidence(ManualJournalEntryDraftDto draft, string action)
        => $"/api/workstation/evidence/subjects/accounting-record/{action}/tenant/{draft.TenantId}/company/{draft.CompanyId}/ledger-book/{draft.LedgerBookId:D}/{draft.PeriodId}";

    [Fact]
    public async Task CapitalPostingWorkpaper_SubscriptionMovesOnceFromPendingToScopedPostedEquity()
    {
        var (lifecycle, drafts, journals) = await WorkpaperFixtureAsync();
        var paper = new CapitalPostingWorkpaperService(drafts, journals);
        var draft = WorkpaperSubscription();
        var saved = await lifecycle.SaveDraftAsync(new(draft, draft.PreparedBy, LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var submitted = await lifecycle.SubmitApprovalAsync(new(saved.JournalEntryId, saved.FundProfileId,
            "preparer", saved.Version, LedgerBookId: ManualJournalLedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));

        var pending = (await paper.GetAsync(WorkpaperScope))!;
        var pendingRow = pending.Rows.Should().ContainSingle().Subject;
        pendingRow.Status.Should().Be("Pending");
        pendingRow.DraftId.Should().Be(saved.JournalEntryId);
        pendingRow.FundEventId.Should().Be("subscription-001");
        var before = pending.CurrencyTotals.Should().ContainSingle().Subject;
        before.Currency.Should().Be("USD");
        before.PendingActivity.Should().Be(12500m);
        before.PostedActivity.Should().Be(0m);
        journals.Appended.Should().BeEmpty();

        var approved = await lifecycle.ApplyLifecycleActionAsync(new(submitted.JournalEntryId, submitted.FundProfileId,
            JournalEntryLifecycleActionDto.Approve, "reviewer", submitted.Version, Notes: "Synthetic subscription reviewed.",
            EvidenceLinks: [WorkpaperLifecycleEvidence(submitted, "approval")], LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var request = new JournalEntryLifecycleActionRequestDto(saved.JournalEntryId, saved.FundProfileId,
            JournalEntryLifecycleActionDto.Post, "controller", approved.JournalEntry.Version,
            Notes: "Post approved synthetic subscription.", CorrelationId: "synthetic-contribution-post",
            EvidenceLinks: [WorkpaperLifecycleEvidence(approved.JournalEntry, "posting")], LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany);
        var posted = await lifecycle.ApplyLifecycleActionAsync(request);
        var replay = await lifecycle.ApplyLifecycleActionAsync(request);
        replay.Transition.TransitionId.Should().Be(posted.Transition.TransitionId);
        var entry = journals.Appended.Should().ContainSingle().Subject.Entry;
        entry.IsBalanced.Should().BeTrue();
        entry.Lines.Should().ContainSingle(line => line.Credit == 12500m && line.Dimensions!.CapitalAccountId == "capital-a");
        var restart = new CapitalPostingWorkpaperService(drafts, journals.RestartFromRetainedRecords());
        var result = (await restart.GetAsync(WorkpaperScope))!;
        result.IsComplete.Should().BeTrue();
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be("Posted");
        row.JournalEntryId.Should().Be(entry.JournalEntryId);
        row.DraftId.Should().Be(pendingRow.DraftId);
        row.FundEventId.Should().Be(pendingRow.FundEventId);
        row.InvestorId.Should().Be("investor-a");
        var totals = result.CurrencyTotals.Should().ContainSingle().Subject;
        totals.PendingActivity.Should().Be(0m);
        totals.PostedActivity.Should().Be(12500m);
        totals.PostedLedgerAmount.Should().Be(12500m);
        totals.Difference.Should().Be(0m);
        // A read between journal append and draft-status persistence still contains one contribution.
        var staleDrafts = new InMemoryManualJournalEntryDraftStore();
        await staleDrafts.SaveAsync(approved.JournalEntry);
        var recovering = new CapitalPostingWorkpaperService(staleDrafts, journals);
        var recovered = (await recovering.GetAsync(WorkpaperScope))!;
        recovered.Rows.Should().ContainSingle().Which.JournalEntryId.Should().Be(entry.JournalEntryId);
        recovered.CurrencyTotals.Should().ContainSingle(total => total.PendingActivity == 0m && total.PostedLedgerAmount == 12500m);

        // Independently perturb only the retained source copy: a computed copy of the ledger amount
        // would hide this USD 500 discrepancy.
        var inconsistentSource = new InMemoryManualJournalEntryDraftStore();
        await inconsistentSource.SaveAsync(posted.JournalEntry with
        {
            Lines = posted.JournalEntry.Lines.Select(line => line with { Amount = 12000m }).ToArray()
        });
        var inconsistent = new CapitalPostingWorkpaperService(inconsistentSource, journals);
        var discrepancy = (await inconsistent.GetAsync(WorkpaperScope))!;
        discrepancy.IsComplete.Should().BeFalse();
        discrepancy.Rows.Should().ContainSingle(row => row.ActivityAmount == 12000m && row.LedgerAmount == 12500m && row.Issue != null);
        discrepancy.CurrencyTotals.Should().ContainSingle(total => total.Difference == 500m);

        var otherCompany = await restart.GetAsync(WorkpaperScope with { CompanyId = "different-company" });
        otherCompany.Should().NotBeNull();
        otherCompany!.Rows.Should().BeEmpty();

        // A damaged ledger returning the posting twice cannot support a successful tie-out.
        journals.Seed(entry);
        var duplicated = (await paper.GetAsync(WorkpaperScope))!;
        duplicated.IsComplete.Should().BeFalse();
        duplicated.Rows.Should().Contain(row => row.Issue != null);
        duplicated.CurrencyTotals.Should().BeEmpty();

        var conflicting = await WorkpaperJournalStoreAsync();
        var tags = new Dictionary<string, string>(entry.Metadata.Tags!)
        {
            ["manualJournalEntryId"] = "f0000000-0000-0000-0000-000000000002"
        };
        conflicting.Seed(new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
            entry.Metadata with { Tags = tags }));
        var conflictingResult = (await new CapitalPostingWorkpaperService(staleDrafts, conflicting).GetAsync(WorkpaperScope))!;
        conflictingResult.IsComplete.Should().BeFalse();
        conflictingResult.Rows.Should().NotContain(row => row.Status == "Pending" || row.Status == "Posted");
        conflictingResult.CurrencyTotals.Should().ContainSingle(total => total.PendingActivity == 0m
            && total.PostedActivity == 0m && total.PostedLedgerAmount == 12500m && total.Difference == 12500m);
    }

    [Fact]
    public async Task CapitalPostingWorkpaper_EurRedemptionAndUsdSubscriptionRetainSeparateOriginalCurrencyTotals()
    {
        var (lifecycle, drafts, journals) = await WorkpaperFixtureAsync();
        var subscription = WorkpaperSubscription();
        await drafts.SaveAsync(subscription with { Status = ManualJournalEntryStatusDto.Submitted });
        const string redemptionEventId = "redemption-002";
        var redemption = subscription with
        {
            JournalEntryId = Guid.Parse("e1000000-0000-0000-0000-000000000002"),
            EntryType = ManualJournalEntryTypeDto.Redemption,
            TreasuryContext = subscription.TreasuryContext! with
            {
                FundEventType = "Redemption",
                FundEventId = redemptionEventId,
                IdempotencyKey = redemptionEventId
            },
            Lines = subscription.Lines.Select(line => line with
            {
                Side = line.Side == AccountingTemplateLineSideDto.Debit ? AccountingTemplateLineSideDto.Credit : AccountingTemplateLineSideDto.Debit,
                TransactionCurrency = new("EUR", 10000m, 1.25m)
            }).ToArray()
        };
        var saved = await lifecycle.SaveDraftAsync(new(redemption, redemption.PreparedBy, LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var submitted = await lifecycle.SubmitApprovalAsync(new(saved.JournalEntryId, saved.FundProfileId,
            "preparer", saved.Version, LedgerBookId: ManualJournalLedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var paper = new CapitalPostingWorkpaperService(drafts, journals);
        var pending = (await paper.GetAsync(WorkpaperScope))!;
        pending.CurrencyTotals.Should().HaveCount(2);
        pending.CurrencyTotals.Should().ContainSingle(row => row.Currency == "EUR" && row.PendingActivity == -10000m);
        pending.CurrencyTotals.Should().ContainSingle(row => row.Currency == "USD" && row.PendingActivity == 12500m);

        var approved = (await lifecycle.ApplyLifecycleActionAsync(new(saved.JournalEntryId, saved.FundProfileId,
            JournalEntryLifecycleActionDto.Approve, "reviewer", submitted.Version, Notes: "Reviewed synthetic redemption.",
            EvidenceLinks: [WorkpaperLifecycleEvidence(submitted, "approval")], LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany))).JournalEntry;
        await lifecycle.ApplyLifecycleActionAsync(new(saved.JournalEntryId, saved.FundProfileId,
            JournalEntryLifecycleActionDto.Post, "controller", approved.Version, Notes: "Post synthetic redemption.",
            EvidenceLinks: [WorkpaperLifecycleEvidence(approved, "posting")], LedgerBookId: ManualJournalLedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));

        var final = (await paper.GetAsync(WorkpaperScope))!;
        final.IsComplete.Should().BeTrue();
        final.CurrencyTotals.Should().HaveCount(2);
        final.CurrencyTotals.Should().ContainSingle(row => row.Currency == "EUR" && row.PendingActivity == 0m
            && row.PostedActivity == -10000m && row.PostedLedgerAmount == -10000m && row.Difference == 0m);
        final.CurrencyTotals.Should().ContainSingle(row => row.Currency == "USD" && row.PendingActivity == 12500m
            && row.PostedActivity == 0m && row.PostedLedgerAmount == 0m);
        var debit = journals.Appended.Single().Entry.Lines.Single(line => line.Debit > 0m);
        debit.Debit.Should().Be(12500m);
        debit.Currency!.TransactionDebit.Should().Be(10000m);
    }

    [Theory]
    [InlineData("")]
    [InlineData("EUR")]
    public async Task CapitalPostingWorkpaper_MissingOrConflictingCurrencyDoesNotReachTotals(string lineCurrency)
    {
        var draft = WorkpaperSubscription();
        var store = new InMemoryManualJournalEntryDraftStore();
        await store.SaveAsync(draft with
        {
            Status = ManualJournalEntryStatusDto.Submitted,
            Lines = [draft.Lines[0], draft.Lines[1] with { Currency = lineCurrency }]
        });

        var workpaper = new CapitalPostingWorkpaperService(store, await WorkpaperJournalStoreAsync());
        var result = (await workpaper.GetAsync(WorkpaperScope))!;

        result.IsComplete.Should().BeFalse();
        result.Rows.Should().ContainSingle(row => row.DraftId == draft.JournalEntryId && row.Issue != null);
        result.CurrencyTotals.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 10000, 1.25)]
    [InlineData("GBP", 10000, 1.25)]
    [InlineData("EUR", 10001, 1.25)]
    [InlineData("EUR", 10000, 1.26)]
    public async Task CapitalPostingWorkpaper_InconsistentOriginalCurrencyEvidenceRemainsUnpriced(
        string? currency, int amount, double rate)
    {
        var draft = WorkpaperSubscription();
        var drafts = new InMemoryManualJournalEntryDraftStore();
        await drafts.SaveAsync(draft with
        {
            Status = ManualJournalEntryStatusDto.Approved,
            Lines =
            [
                draft.Lines[0] with { TransactionCurrency = new("EUR", 10000m, 1.25m) },
                draft.Lines[1] with { TransactionCurrency = currency is null ? null : new(currency, amount, (decimal)rate) }
            ]
        });
        var paper = new CapitalPostingWorkpaperService(drafts, await WorkpaperJournalStoreAsync());

        var result = (await paper.GetAsync(WorkpaperScope))!;

        result.IsComplete.Should().BeFalse();
        result.Rows.Should().ContainSingle(row => row.Issue != null && row.ActivityAmount == null);
        result.CurrencyTotals.Should().BeEmpty();
    }

    [Fact]
    public async Task CapitalPostingWorkpaper_DraftMarkedPostedWithoutScopedJournalCannotBecomePostedCapital()
    {
        var draft = WorkpaperSubscription();
        var drafts = new InMemoryManualJournalEntryDraftStore();
        await drafts.SaveAsync(draft with { Status = ManualJournalEntryStatusDto.Posted });
        var workpaper = new CapitalPostingWorkpaperService(drafts, await WorkpaperJournalStoreAsync());

        var result = (await workpaper.GetAsync(WorkpaperScope))!;

        result.IsComplete.Should().BeFalse();
        result.Rows.Should().ContainSingle(row => row.DraftId == draft.JournalEntryId && row.Status == "Exception");
        result.CurrencyTotals.Should().BeEmpty();
    }

    private static async Task<(ManualJournalEntryWorkbenchService, InMemoryManualJournalEntryDraftStore, WritableManualJournalLedgerJournalStore)> WorkpaperFixtureAsync()
    {
        var configuration = await CreateWorkpaperConfigurationAsync();
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var journals = await WorkpaperJournalStoreAsync();
        var lifecycle = CreateManualJournalEntryWorkbenchService(configuration, journals, draftStore: drafts);
        return (lifecycle, drafts, journals);
    }

    private static async Task<IAccountingConfigurationService> CreateWorkpaperConfigurationAsync()
    {
        var configuration = CreateService();
        foreach (var node in new[]
        {
            new ChartOfAccountsNodeDto("cash", "Assets:Cash", "Cash", "Asset"),
            new ChartOfAccountsNodeDto("investor-capital", "Equity:Investor Capital", "Investor Capital", "Equity")
        })
            await configuration.UpsertChartNodeAsync(new("fund-alpha", node, "operator",
                TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        return configuration;
    }

    private static async Task<WritableManualJournalLedgerJournalStore> WorkpaperJournalStoreAsync()
    {
        var defaults = WritableManualJournalLedgerJournalStore.Default();
        var book = (await defaults.GetLedgerBookAsync(ManualJournalLedgerBookId))!;
        return new(book with { FundStructureNodeKind = FundStructureNodeKindDto.Entity }, ManualJournalAccountingPeriod("Open"));
    }

    private static ManualJournalEntryDraftDto WorkpaperSubscription()
    {
        var template = BalancedManualJournalEntry();
        var dimensions = new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: WorkpaperScope.EntityId,
            BookId: ManualJournalLedgerBookId.ToString("D"), CapitalAccountId: "capital-a", InvestorId: "investor-a");
        return template with
        {
            JournalEntryId = Guid.Parse("a1245000-0000-0000-0000-000000000001"),
            EntityId = WorkpaperScope.EntityId,
            TenantId = WorkpaperTenant,
            CompanyId = WorkpaperCompany,
            EntryType = ManualJournalEntryTypeDto.Subscription,
            Memo = "Synthetic USD subscription",
            TreasuryContext = new(template.AccountingDate, "subscription-001", "subscription-001", "Subscription", "capital-a", "investor-a"),
            Lines =
            [
                new("cash", AccountingTemplateLineSideDto.Debit, 12500m, "USD", "Assets:Cash", Dimensions: dimensions),
                new("capital", AccountingTemplateLineSideDto.Credit, 12500m, "USD", "Equity:Investor Capital", Dimensions: dimensions)
            ]
        };
    }
}
