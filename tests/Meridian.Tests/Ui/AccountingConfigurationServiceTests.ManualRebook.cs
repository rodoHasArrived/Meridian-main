using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingConfigurationServiceTests
{
    [Fact]
    public async Task ManualJournalRebook_ReplacesThePostedJournal_InsteadOfAddingToIt()
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var journalStore = WritableManualJournalLedgerJournalStore.Default();
        var service = CreateManualJournalEntryWorkbenchService(configuration, journalStore: journalStore);
        var posted = await PostBalancedManualJournalAsync(service);
        ManualJournalEntryLineDto[] replacement =
        [
            new("reclass-debit-cash", AccountingTemplateLineSideDto.Debit, 100m, "USD", "Assets:Cash"),
            new("reclass-credit-accrued", AccountingTemplateLineSideDto.Credit, 100m, "USD", "Liabilities:Accrued Expenses")
        ];

        var rebook = await service.ApplyLifecycleActionAsync(ManualRebookRequest(posted, replacement));

        var draft = rebook.GeneratedJournalEntries.Should().ContainSingle().Subject;
        draft.Lines.Where(line => line.LineId.StartsWith("rebook-inverse-", StringComparison.Ordinal))
            .Should().HaveCount(posted.Lines.Count);
        draft.Lines.Where(line => line.LineId.StartsWith("rebook-replacement-", StringComparison.Ordinal))
            .Should().HaveCount(replacement.Length);
        // The original stays posted (Rebooked cannot be reversed later), so the rebook draft alone
        // must move the books from the original economics to exactly the replacement economics.
        NetByAccount(posted.Lines.Concat(draft.Lines)).Should().BeEquivalentTo(NetByAccount(replacement));

        var postedRebook = await PostCorrectionDraftAsync(service, draft);
        postedRebook.JournalEntry.Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        postedRebook.PostedJournal.Should().NotBeNull();
        var write = journalStore.Appended.Single(w => w.Entry.JournalEntryId == draft.JournalEntryId);
        write.SourceJournalEntryId.Should().Be(posted.JournalEntryId);
        write.AdjustmentApproval!.Status.Should().Be(LedgerAdjustmentApprovalStatusDto.Approved);
        var activities = write.Entry.Lines.GroupBy(line => write.Entry.Metadata.Tags![$"cash-flow.group.v1.{line.EntryId:D}"]).ToArray();
        activities.Select(group => group.Key).Should().BeEquivalentTo("Inverse", "Replacement");
        activities.Should().OnlyContain(group => group.Sum(line => line.Debit - line.Credit) == 0m);
    }

    [Fact]
    public async Task ManualJournalRebook_WithoutReplacementLines_NetsToZeroInsteadOfDuplicatingTheJournal()
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var journalStore = WritableManualJournalLedgerJournalStore.Default();
        var service = CreateManualJournalEntryWorkbenchService(configuration, journalStore: journalStore);
        var posted = await PostBalancedManualJournalAsync(service);

        var rebook = await service.ApplyLifecycleActionAsync(ManualRebookRequest(posted, []));

        var draft = rebook.GeneratedJournalEntries.Should().ContainSingle().Subject;
        draft.Lines.Should().HaveCount(posted.Lines.Count * 2);
        NetByAccount(draft.Lines).Should().BeEmpty("an unchanged rebook restates the posted journal; it must not post it again");
        NetByAccount(posted.Lines.Concat(draft.Lines)).Should().BeEquivalentTo(NetByAccount(posted.Lines));
    }

    [Fact]
    public async Task ManualJournalRebook_EditingOnlyTheReplacementKeepsTheDraftReviewable()
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var service = CreateManualJournalEntryWorkbenchService(configuration, journalStore: WritableManualJournalLedgerJournalStore.Default());
        var posted = await PostBalancedManualJournalAsync(service);
        var draft = (await service.ApplyLifecycleActionAsync(ManualRebookRequest(posted, []))).GeneratedJournalEntries.Single();
        draft.ValidationIssues.Should().NotContain(issue => issue.Code == RebookInverseIssue);

        var edited = await service.SaveDraftAsync(new SaveManualJournalEntryDraftRequest(draft with
        {
            Lines = draft.Lines.Select(line => line.LineId.StartsWith("rebook-replacement-", StringComparison.Ordinal)
                ? line with { AccountPath = line.AccountPath == "Income:Interest" ? "Liabilities:Accrued Expenses" : line.AccountPath }
                : line).ToArray()
        }, "controller", LedgerBookId: draft.LedgerBookId));

        edited.ValidationIssues.Should().NotContain(issue => issue.Code == RebookInverseIssue);
        var submitted = await service.SubmitApprovalAsync(new SubmitManualJournalEntryApprovalRequest(
            edited.JournalEntryId, edited.FundProfileId, "controller", edited.Version, LedgerBookId: edited.LedgerBookId));
        submitted.Status.Should().Be(ManualJournalEntryStatusDto.Submitted);
    }

    [Theory]
    [InlineData("drop-inverse")]
    [InlineData("change-inverse-amount")]
    public async Task ManualJournalRebook_DraftThatNoLongerReversesTheOriginalCannotBeSubmitted(string tamper)
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var service = CreateManualJournalEntryWorkbenchService(configuration, journalStore: WritableManualJournalLedgerJournalStore.Default());
        var posted = await PostBalancedManualJournalAsync(service);
        var draft = (await service.ApplyLifecycleActionAsync(ManualRebookRequest(posted, []))).GeneratedJournalEntries.Single();
        IReadOnlyList<ManualJournalEntryLineDto> lines = tamper == "drop-inverse"
            ? draft.Lines.Where(line => !line.LineId.StartsWith("rebook-inverse-", StringComparison.Ordinal)).ToArray()
            // Shrinking an inverse leg together with its balancing leg keeps the draft balanced.
            : draft.Lines.Select(line => line.LineId.StartsWith("rebook-inverse-", StringComparison.Ordinal)
                ? line with { Amount = 60m } : line).ToArray();

        var tampered = await service.SaveDraftAsync(new SaveManualJournalEntryDraftRequest(
            draft with { Lines = lines }, "controller", LedgerBookId: draft.LedgerBookId));

        tampered.ValidationIssues.Should().ContainSingle(issue =>
            issue.Code == RebookInverseIssue && issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        tampered.Status.Should().Be(ManualJournalEntryStatusDto.NeedsFix);
        var submit = () => service.SubmitApprovalAsync(new SubmitManualJournalEntryApprovalRequest(
            tampered.JournalEntryId, tampered.FundProfileId, "controller", tampered.Version, LedgerBookId: tampered.LedgerBookId));
        await submit.Should().ThrowAsync<InvalidOperationException>();
    }

    private const string RebookInverseIssue = "manual-je.rebook-inverse-required";

    private async Task<ManualJournalEntryDraftDto> PostBalancedManualJournalAsync(ManualJournalEntryWorkbenchService service,
        ManualJournalEntryDraftDto? source = null)
    {
        var saved = await service.SaveDraftAsync(new SaveManualJournalEntryDraftRequest(source ?? BalancedManualJournalEntry(), "ops-user"));
        var submitted = await service.SubmitApprovalAsync(new SubmitManualJournalEntryApprovalRequest(
            saved.JournalEntryId, saved.FundProfileId, "controller", saved.Version, LedgerBookId: saved.LedgerBookId));
        var approved = await service.ApplyLifecycleActionAsync(new JournalEntryLifecycleActionRequestDto(
            submitted.JournalEntryId, submitted.FundProfileId, JournalEntryLifecycleActionDto.Approve, "controller",
            submitted.Version, Notes: "Controller approved the source entry.",
            EvidenceLinks: [ManualJournalApprovalEvidence(submitted)], LedgerBookId: submitted.LedgerBookId));
        var posted = await service.ApplyLifecycleActionAsync(new JournalEntryLifecycleActionRequestDto(
            approved.JournalEntry.JournalEntryId, approved.JournalEntry.FundProfileId, JournalEntryLifecycleActionDto.Post,
            "controller", approved.JournalEntry.Version, Notes: "Posted before rebook.",
            EvidenceLinks: [ManualJournalPostingEvidence(approved.JournalEntry)], LedgerBookId: approved.JournalEntry.LedgerBookId));
        posted.JournalEntry.Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        return posted.JournalEntry;
    }

    private static JournalEntryLifecycleActionRequestDto ManualRebookRequest(
        ManualJournalEntryDraftDto posted, IReadOnlyList<ManualJournalEntryLineDto> replacement)
        => new(posted.JournalEntryId, posted.FundProfileId, JournalEntryLifecycleActionDto.Rebook, "controller",
            posted.Version, Notes: "Reclassify the posted income",
            EvidenceLinks: [$"/api/workstation/evidence/subjects/accounting-record/rebook/ledger-book/{posted.LedgerBookId:D}/{posted.PeriodId}"],
            RebookLines: replacement, LedgerBookId: posted.LedgerBookId);

    private async Task<JournalEntryLifecycleActionResultDto> PostCorrectionDraftAsync(
        ManualJournalEntryWorkbenchService service, ManualJournalEntryDraftDto draft)
    {
        var submitted = await service.SubmitApprovalAsync(new SubmitManualJournalEntryApprovalRequest(
            draft.JournalEntryId, draft.FundProfileId, "controller", draft.Version, LedgerBookId: draft.LedgerBookId));
        var approved = await service.ApplyLifecycleActionAsync(new JournalEntryLifecycleActionRequestDto(
            submitted.JournalEntryId, submitted.FundProfileId, JournalEntryLifecycleActionDto.Approve, "reviewer",
            submitted.Version, Notes: "Reviewer approved the rebook.",
            EvidenceLinks: [ManualJournalApprovalEvidence(submitted)], LedgerBookId: submitted.LedgerBookId));
        return await service.ApplyLifecycleActionAsync(new JournalEntryLifecycleActionRequestDto(
            approved.JournalEntry.JournalEntryId, approved.JournalEntry.FundProfileId, JournalEntryLifecycleActionDto.Post,
            "reviewer", approved.JournalEntry.Version, Notes: "Posted the reviewed rebook.",
            EvidenceLinks: [ManualJournalPostingEvidence(approved.JournalEntry)], LedgerBookId: approved.JournalEntry.LedgerBookId));
    }

    // Signed net (debit positive) per posting account identity, omitting accounts that net to zero.
    private static Dictionary<string, decimal> NetByAccount(IEnumerable<ManualJournalEntryLineDto> lines)
        => lines
            .GroupBy(line => $"{line.AccountPath}|{line.LedgerAccountSymbol}|{line.LedgerAccountFinancialAccountId}|{line.Currency}")
            .Select(group => (group.Key, Net: group.Sum(line => line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : -line.Amount)))
            .Where(item => item.Net != 0m)
            .ToDictionary(item => item.Key, item => item.Net);
}
