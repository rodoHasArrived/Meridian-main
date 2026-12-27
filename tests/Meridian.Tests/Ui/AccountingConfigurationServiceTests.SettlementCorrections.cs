using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingConfigurationServiceTests
{
    /// <summary>
    /// ADR-039 sends a posted settlement to reversal. The correction must not reuse the settlement's posting identity,
    /// which the ledger refuses as a collision, and neither must a correction of that correction.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APostedSettlementJournal_IsCorrectedUnderItsOwnPostingIdentity(bool rebook)
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var journalStore = WritableManualJournalLedgerJournalStore.Default();
        var service = CreateManualJournalEntryWorkbenchService(configuration, journalStore: journalStore);
        var draft = BalancedManualJournalEntry();
        var key = IntercompanySettlementDraftService.SourcePrefix + draft.JournalEntryId.ToString("D");
        var posted = await PostBalancedManualJournalAsync(service, draft with { TreasuryContext = new(draft.AccountingDate, key) });
        posted.TreasuryContext!.IdempotencyKey.Should().Be(key);

        var action = ManualRebookRequest(posted, []);
        var correction = (await service.ApplyLifecycleActionAsync(rebook ? action : action with { Action = JournalEntryLifecycleActionDto.Reverse }))
            .GeneratedJournalEntries.Should().ContainSingle().Subject;

        correction.TreasuryContext!.IdempotencyKey.Should().Be(IntercompanySettlementDraftService.CorrectionKey(posted.JournalEntryId, correction.JournalEntryId));
        IntercompanySettlementDraftService.IsSettlementKey(correction.TreasuryContext.IdempotencyKey).Should().BeTrue();
        (await PostCorrectionDraftAsync(service, correction)).JournalEntry.Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        journalStore.Appended.Select(write => write.Entry.Metadata.IdempotencyKey).Should().OnlyHaveUniqueItems();
    }
}
