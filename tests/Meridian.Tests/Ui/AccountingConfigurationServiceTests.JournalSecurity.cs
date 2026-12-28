using FluentAssertions;
using Meridian.Contracts.Ledger;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingConfigurationServiceTests
{
    [Fact]
    public async Task ManualJournal_SecurityAndPostingDimensionMustAgreeBeforeSubmission()
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var service = CreateManualJournalEntryWorkbenchService(configuration);
        var original = await service.SaveDraftAsync(new(BalancedManualJournalEntry(), "ops-user", LedgerBookId: ManualJournalLedgerBookId));
        var debit = original.Lines.Single(line => line.LineId == "debit-cash");
        debit.Dimensions!.InstrumentId.Should().Be(DailyValuationAaplSecurityId);

        // A client updated the picker after saving but sent the original posting dimensions.
        var changed = debit with { SecurityId = DailyValuationMsftSecurityId, LedgerAccountSymbol = "MSFT" };
        var stale = await service.SaveDraftAsync(new(original with
        {
            Lines = original.Lines.Select(line => line.LineId == debit.LineId ? changed : line).ToArray()
        }, "ops-user", LedgerBookId: ManualJournalLedgerBookId));
        stale.Status.Should().Be(ManualJournalEntryStatusDto.NeedsFix);
        stale.ValidationIssues.Should().ContainSingle(issue =>
            issue.Code == "manual-je.security-dimension-mismatch" && issue.TargetId == debit.LineId &&
            issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        var submit = () => service.SubmitApprovalAsync(new(
            stale.JournalEntryId, stale.FundProfileId, "ops-user", stale.Version, LedgerBookId: stale.LedgerBookId));
        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");

        var corrected = await service.SaveDraftAsync(new(stale with
        {
            Lines = stale.Lines.Select(line => line.LineId != debit.LineId ? line : line with
            {
                Dimensions = line.Dimensions! with { InstrumentId = line.SecurityId }
            }).ToArray()
        }, "ops-user", LedgerBookId: ManualJournalLedgerBookId));
        var attached = await service.AttachEvidenceAsync(new(
            corrected.JournalEntryId, corrected.FundProfileId, "ops-user", corrected.Version,
            new("trade-blotter", "Trade blotter", "SourceDocument",
                "/api/workstation/evidence/subjects/accounting-record/trade-blotter", "EvidenceVault",
                DateTimeOffset.UtcNow, "ops-user", LineId: debit.LineId), LedgerBookId: corrected.LedgerBookId));
        var submitted = await service.SubmitApprovalAsync(new(
            attached.JournalEntryId, attached.FundProfileId, "ops-user", attached.Version, LedgerBookId: attached.LedgerBookId));
        submitted.Status.Should().Be(ManualJournalEntryStatusDto.Submitted);
        var retained = submitted.Lines.Single(line => line.LineId == debit.LineId);
        retained.SecurityId.Should().Be(DailyValuationMsftSecurityId);
        retained.Dimensions!.InstrumentId.Should().Be(retained.SecurityId);
        submitted.EvidenceAttachments.Should().ContainSingle(item => item.AttachmentId == "trade-blotter" && item.LineId == debit.LineId);
    }
}
