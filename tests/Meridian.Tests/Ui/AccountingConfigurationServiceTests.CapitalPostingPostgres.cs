using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingConfigurationServiceTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CapitalPostingWorkpaper_PostgresRestartReconcilesOneSubscriptionAfterRetry()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var book = (await (await WorkpaperJournalStoreAsync()).GetLedgerBookAsync(ManualJournalLedgerBookId))!;
        var ledger = database.JournalStore;
        await ledger.SaveLedgerBookAsync(book);
        await ledger.SavePeriodAsync(ManualJournalAccountingPeriod("Open") with { Version = 0, MutationActor = "controller" }, 0);

        var configuration = await CreateWorkpaperConfigurationAsync();
        var store = new PostgresManualJournalEntryDraftStore(database.Options);
        var lifecycle = CreateManualJournalEntryWorkbenchService(configuration, ledger, draftStore: store);
        var saved = await lifecycle.SaveDraftAsync(new(WorkpaperSubscription(), "preparer",
            LedgerBookId: book.LedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var submitted = await lifecycle.SubmitApprovalAsync(new(saved.JournalEntryId, saved.FundProfileId,
            "preparer", saved.Version, LedgerBookId: book.LedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany));
        var pending = await new CapitalPostingWorkpaperService(store, ledger).GetAsync(WorkpaperScope);
        pending!.CurrencyTotals.Should().ContainSingle().Which.PendingActivity.Should().Be(12500m);

        var approved = (await lifecycle.ApplyLifecycleActionAsync(new(saved.JournalEntryId, saved.FundProfileId,
            JournalEntryLifecycleActionDto.Approve, "reviewer", submitted.Version, Notes: "Reviewed subscription.",
            EvidenceLinks: [WorkpaperLifecycleEvidence(submitted, "approval")], LedgerBookId: book.LedgerBookId,
            TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany))).JournalEntry;
        var post = new JournalEntryLifecycleActionRequestDto(saved.JournalEntryId, saved.FundProfileId,
            JournalEntryLifecycleActionDto.Post, "controller", approved.Version, Notes: "Post subscription.",
            CorrelationId: "synthetic-post-retry", EvidenceLinks: [WorkpaperLifecycleEvidence(approved, "posting")],
            LedgerBookId: book.LedgerBookId, TenantId: WorkpaperTenant, CompanyId: WorkpaperCompany);
        var first = await lifecycle.ApplyLifecycleActionAsync(post);
        var restartedLedger = new PostgresLedgerJournalStore(database.Options);
        var restartedDrafts = new PostgresManualJournalEntryDraftStore(database.Options);
        var restarted = CreateManualJournalEntryWorkbenchService(configuration, restartedLedger, draftStore: restartedDrafts);
        var replay = await restarted.ApplyLifecycleActionAsync(post);
        replay.Transition.TransitionId.Should().Be(first.Transition.TransitionId);

        var workpaper = await new CapitalPostingWorkpaperService(restartedDrafts, restartedLedger).GetAsync(WorkpaperScope);
        workpaper!.Rows.Should().ContainSingle().Which.JournalEntryId.Should().Be(saved.JournalEntryId);
        workpaper.IsComplete.Should().BeTrue();
        workpaper.CurrencyTotals.Should().Equal(new CapitalPostingCurrencyTotalDto("USD", 0m, 12500m, 12500m));
        (await restartedLedger.QueryAsync(new(LedgerBookId: book.LedgerBookId))).Should().ContainSingle();
    }
}
