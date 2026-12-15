using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// A governed policy revision (v1 -> v2 from 1 June) must not block an approved manual journal
/// dated in a reopened May period: storage requires the policy in force on the accounting date.
/// </summary>
public sealed class ManualJournalPolicyRevisionPostingTests
{
    [Theory]
    [InlineData(2026, 5, 31, "policy-v1")]
    [InlineData(2026, 6, 1, "policy-v2")]
    public async Task ApprovedJournal_PostsUnderThePolicyInForceOnItsAccountingDate(int year, int month, int day, string expectedVersion)
    {
        var now = DateTimeOffset.UtcNow;
        var accountingDate = new DateOnly(year, month, day);
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund-policy-revision", Guid.NewGuid(), FundStructureNodeKindDto.Fund,
            "Policy Revision Book", "USD", now, now, AccountingPolicyId: "policy", AccountingPolicyVersion: "policy-v2");
        var periodId = Guid.NewGuid();
        var periodStart = new DateOnly(year, month, 1);
        var period = new LedgerAccountingPeriod(periodId, book.LedgerBookId, year, month, $"{year}-{month:00}",
            periodStart, periodStart.AddMonths(1).AddDays(-1), "Open", now, null, 3);

        var journals = (ILedgerJournalStore)Substitute.For([typeof(ILedgerJournalStore),
            typeof(ILedgerBookIdentityHistory), typeof(ILedgerPostingIdentityCollisionLookup)], []);
        journals.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        journals.GetPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(period);
        ((ILedgerBookIdentityHistory)journals).ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, Arg.Any<CancellationToken>())
            .Returns(new LedgerBookIdentityRevisionRecord[]
            {
                new(book.LedgerBookId, 1, LedgerBookIdentityChangeKind.Created, book.FundProfileId, book.FundStructureNodeId,
                    book.FundStructureNodeKind, "USD", AccountingBasisKindDto.Primary, "policy", "policy-v1", null, null, 0, now),
                new(book.LedgerBookId, 2, LedgerBookIdentityChangeKind.PolicyRevised, book.FundProfileId, book.FundStructureNodeId,
                    book.FundStructureNodeKind, "USD", AccountingBasisKindDto.Primary, "policy", "policy-v2", "policy", "policy-v1", 4, now)
                { EffectiveFrom = new DateOnly(2026, 6, 1), RevisedBy = "fund-controller" }
            });
        var posted = new List<LedgerJournalEntryWrite>();
        var records = new List<LedgerJournalEntryRecord>();
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(records.ToArray()));
        journals.GetByPeriodAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(records.ToArray()));
        ((ILedgerPostingIdentityCollisionLookup)journals).FindPostingIdentityCollisionsAsync(Arg.Any<LedgerPostingIdentity>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(records.ToArray()));
        journals.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var write = AccountingPostingCommandValidator.NormalizeAndValidate(call.Arg<LedgerJournalEntryWrite>());
            posted.Add(write);
            records.Add(new(write.Entry, write.AggregateId, write.PeriodId, write.CommandId, write.CorrelationId, 1, now,
                write.AccountingBasis, write.AccountingPolicyId, write.AccountingPolicyVersion, write.RuleId, write.RuleVersion,
                write.SourceEventId, write.SourceJournalEntryId, write.PostingKind, write.AdjustmentApproval));
            return Task.CompletedTask;
        });

        var configuration = Substitute.For<IAccountingConfigurationService>();
        configuration.GetWorkspaceAsync(Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new AccountingConfigurationWorkspaceDto(book.FundProfileId, book.LedgerBookId,
                AccountingConfigurationStatusDto.Active, "v1", now, [],
                [new("cash", "Assets:Cash", "Assets:Cash", "Asset"),
                 new("expense", "Expenses:Fees", "Expenses:Fees", "Expense")], [], [], [], [],
                TenantId: "tenant-policy", CompanyId: "company-policy"));
        var service = new ManualJournalEntryWorkbenchService(new InMemoryManualJournalEntryDraftStore(), configuration,
            new InMemoryAccountingActionAuditStore(), journalStore: journals);

        var draft = await service.SaveDraftAsync(new(new ManualJournalEntryDraftDto(Guid.NewGuid(), ManualJournalEntryStatusDto.Draft,
            book.FundProfileId, book.LedgerBookId, AccountingBasisKindDto.Primary, accountingDate, periodId.ToString("D"),
            "entity-policy", "fund-policy-revision", "USD", "Reopened-period fee accrual", "preparer", now, now, 1,
            [new("expense", AccountingTemplateLineSideDto.Debit, 50m, "USD", "Expenses:Fees"),
             new("cash", AccountingTemplateLineSideDto.Credit, 50m, "USD", "Assets:Cash")],
            ["evidence:fee-invoice"], [], TenantId: "tenant-policy", CompanyId: "company-policy"), "preparer",
            TenantId: "tenant-policy", CompanyId: "company-policy"));
        Assert.Empty((await service.ValidateDraftAsync(new(draft, "preparer"))).ValidationIssues.Where(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical).Select(issue => issue.Code + ": " + issue.Message));
        var submitted = await service.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, "preparer", draft.Version,
            Notes: "Fee accrual for review.", LedgerBookId: draft.LedgerBookId, TenantId: draft.TenantId, CompanyId: draft.CompanyId));
        var approved = (await service.ApplyLifecycleActionAsync(Action(submitted, JournalEntryLifecycleActionDto.Approve))).JournalEntry;

        var result = await service.ApplyLifecycleActionAsync(Action(approved, JournalEntryLifecycleActionDto.Post));

        Assert.Equal(ManualJournalEntryStatusDto.Posted, result.JournalEntry.Status);
        var write = Assert.Single(posted);
        Assert.Equal("policy", write.AccountingPolicyId);
        Assert.Equal(expectedVersion, write.AccountingPolicyVersion);
        Assert.Equal(accountingDate, DateOnly.FromDateTime(write.Entry.Timestamp.UtcDateTime));
    }

    private static JournalEntryLifecycleActionRequestDto Action(ManualJournalEntryDraftDto draft, JournalEntryLifecycleActionDto action)
        => new(draft.JournalEntryId, draft.FundProfileId, action, "reviewer", draft.Version,
            Notes: "Reviewed fee accrual evidence.",
            EvidenceLinks: [$"/api/workstation/evidence/subjects/accounting-record/{(action == JournalEntryLifecycleActionDto.Post ? "posting" : "approval")}/tenant/{draft.TenantId}/company/{draft.CompanyId}/ledger-book/{draft.LedgerBookId:D}/{draft.PeriodId}"],
            LedgerBookId: draft.LedgerBookId, TenantId: draft.TenantId, CompanyId: draft.CompanyId);
}
