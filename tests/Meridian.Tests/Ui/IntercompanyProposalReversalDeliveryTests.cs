using Meridian.Tests.TestSupport;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Tests.FinancialOperations.Intercompany;
using Meridian.Ui.Shared.Services;
using FluentAssertions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class IntercompanyProposalReversalDeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceReversal_AfterAgreementEnded_UsesExactEventManualReplacementAndOriginalFx(bool targetAlreadyReversed)
    {
        var fixture = IntercompanyCounterpartReversalBuilderTests.Fixture(foreign: true);
        var source = IntercompanyCounterpartReversalBuilderTests.SourceRecord(fixture.Prior.Source);
        var inverse = IntercompanyCounterpartReversalBuilderTests.InverseRecord(source, fixture.Proposal.Source.SourceJournalId, fixture.Proposal.Source.EffectiveDate);
        var targets = new List<LedgerJournalEntryRecord> { fixture.Original };
        if (targetAlreadyReversed)
            targets.Add(IntercompanyCounterpartReversalBuilderTests.InverseRecord(fixture.Original, Guid.NewGuid(), fixture.Proposal.Source.EffectiveDate));
        var claim = fixture.Proposal with { ClaimToken = "worker-lease" };
        var proposals = Substitute.For<IIntercompanyProposalStore>();
        proposals.ClaimAsync("worker", 20, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns([claim]);
        proposals.ListAsync("tenant-a", IntercompanyProposalTestData.BookA, Arg.Any<CancellationToken>()).Returns([
            fixture.Prior,
            fixture.Prior with { Source = fixture.Prior.Source with { ProposalId = Guid.NewGuid(), TransactionId = "other-equal-amount-event" } },
            fixture.Prior with { Source = fixture.Prior.Source with { ProposalId = Guid.NewGuid(), AccountingArrangementRevisionId = Guid.NewGuid() } }]);
        string? failure = null;
        proposals.FailAsync("tenant-a", claim.Source.ProposalId, claim.ClaimToken!, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask).AndDoes(callInfo => { var error = callInfo.ArgAt<string>(3); failure = error; });
        proposals.CompleteAsync("tenant-a", claim.Source.ProposalId, claim.ClaimToken!, IntercompanyProposalTestData.BookB,
            claim.Source.ProposalId, Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var journals = Substitute.For<ILedgerJournalStore>();
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0);
                return Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(
                (query.LedgerBookId == IntercompanyProposalTestData.BookA ? new[] { source, inverse } : targets.ToArray())
                    .Where(record => query.JournalEntryId is null || record.Entry.JournalEntryId == query.JournalEntryId).ToArray());
            });
        journals.GetLedgerBookAsync(IntercompanyProposalTestData.BookB, Arg.Any<CancellationToken>()).Returns(IntercompanyProposalTestData.TargetBook());
        var period = IntercompanyProposalTestData.Period() with { StartDate = new(2026, 7, 1), EndDate = new(2026, 7, 31) };
        journals.ListPeriodsAsync(IntercompanyProposalTestData.BookB, null, null, null, Arg.Any<CancellationToken>()).Returns([period]);
        var agreementStore = Substitute.For<IIntercompanyAccountingArrangementStore>();
        agreementStore.GetAsync("tenant-a", fixture.Agreement.ArrangementId, Arg.Any<CancellationToken>()).Returns(new IntercompanyAccountingArrangementHistoryDto([new(Guid.NewGuid(), "approval", IntercompanyAccountingArrangementActionDto.Approve,
                "reviewer", IntercompanyProposalTestData.Now, "Retained synthetic approval", fixture.Agreement.Arrangement)]));
        var agreements = IntercompanyArrangementTestData.Service(agreementStore, fixture.Agreement);
        var bindings = Substitute.For<IIntercompanyAccountBindingStore>();
        bindings.ListAsync(IntercompanyProposalTestData.BookB, claim.Source.EffectiveDate, Arg.Any<CancellationToken>()).Returns(IntercompanyProposalTestData.TargetBindings());
        var configuration = Substitute.For<IAccountingConfigurationService>();
        configuration.GetWorkspaceAsync("target-fund", IntercompanyProposalTestData.BookB, Arg.Any<CancellationToken>(), "tenant-a", "company-a")
            .Returns(new AccountingConfigurationWorkspaceDto("target-fund", IntercompanyProposalTestData.BookB, AccountingConfigurationStatusDto.Active,
                "fixture-v1", IntercompanyProposalTestData.Now, [], IntercompanyProposalTestData.Chart(), [], [], [], [], TenantId: "tenant-a", CompanyId: "company-a"));
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync("target-fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("target-fund", "tenant-a", "company-a"));
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, new InMemoryAccountingActionAuditStore(), journalStore: journals);
        var fx = Substitute.For<IConsolidationFxAuthority>();
        var delivery = new IntercompanyProposalDeliveryService(proposals, agreements, journals, bindings,
            configuration, drafts, workbench, owners, fx);

        var count = await delivery.RunOnceAsync("worker");

        Assert.Equal(targetAlreadyReversed ? 0 : 1, count);
        fx.ReceivedCalls().Should().BeEmpty();
        if (targetAlreadyReversed)
        {
            Assert.Contains("already has posted corrections", failure);
            Assert.Null(await drafts.GetAsync("target-fund", claim.Source.ProposalId, tenantId: "tenant-a", companyId: "company-a"));
        }
        else
        {
            Assert.Null(failure);
            var saved = await drafts.GetAsync("target-fund", claim.Source.ProposalId, tenantId: "tenant-a", companyId: "company-a");
            Assert.NotNull(saved);
            Assert.Equal(fixture.Prior.ResolvedTargetJournalId, saved!.ReversalOfJournalEntryId);
            Assert.All(saved.Lines, line => Assert.Equal(1.25m, line.TransactionCurrency!.FxRateToFunctional));
        }
    }
}
