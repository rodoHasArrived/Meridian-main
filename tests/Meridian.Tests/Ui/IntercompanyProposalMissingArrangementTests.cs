using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Tests.FinancialOperations.Intercompany;
using Meridian.Tests.TestSupport;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// A retained counterpart proposal whose accounting arrangement is no longer returned by the
/// tenant's arrangement registry. Guards against one unreadable arrangement taking down the whole
/// aged-break list or aborting a delivery worker run instead of being recorded against that
/// single proposal.
/// </summary>
public sealed class IntercompanyProposalMissingArrangementTests
{
    [Fact]
    public async Task Breaks_ArrangementMissingFromTenant_IsReportedAsAgreementAuthorityUnavailableInsteadOfFailingTheList()
    {
        var fixture = new IntercompanyProposalBreakAgingTests.BreakFixture(agreementAvailable: false);

        var aged = (await fixture.Breaks(new(2026, 7, 15))).Should().ContainSingle().Subject;

        aged.Classification.Should().Be("AgreementAuthorityUnavailable");
        aged.AgingBasis.Should().Be("Source effective date");
        aged.AgeFrom.Should().Be(IntercompanyProposalTestData.Date);
        aged.AgeDays.Should().Be(15);
    }

    [Fact]
    public async Task Delivery_ArrangementMissingFromTenant_FailsThatProposalInsteadOfAbortingTheWorkerRun()
    {
        var fixture = new IntercompanyProposalDeliveryRetryTests.DeliveryFixture { ArrangementRetained = false };

        var delivered = await fixture.Service.RunOnceAsync("worker");

        delivered.Should().Be(0);
        fixture.Completions.Should().BeEmpty();
        fixture.Failures.Should().ContainSingle();
        (await fixture.StoredDrafts()).Should().BeEmpty();
    }

    /// <summary>
    /// One worker claim carries three month-end drawdowns. The arrangement of one of them is no
    /// longer returned by the tenant registry; the other two must still reach the destination
    /// review queue in the same run, each under its own claim token and proposal identity.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Delivery_ClaimOfSeveralProposals_FailsOnlyTheOneWithTheMissingArrangementAndStillDeliversTheRest(int missingAt)
    {
        var fixture = new BatchFixture(missingAt);
        var missing = fixture.Claims[missingAt];
        var deliverable = fixture.Claims.Where(claim => claim != missing).ToArray();

        var delivered = await fixture.Service.RunOnceAsync("worker");

        delivered.Should().Be(2);
        var failure = fixture.Failures.Should().ContainSingle().Subject;
        failure.Proposal.Should().Be(missing.Source.ProposalId);
        failure.Token.Should().Be(missing.ClaimToken);
        failure.Error.Should().Be("Accounting arrangement was not found in this tenant.");
        // Later proposals are completed in claim order, each against its own deterministic draft.
        fixture.Completions.Should().Equal(deliverable.Select(claim =>
            (claim.Source.ProposalId, claim.ClaimToken!, IntercompanyProposalTestData.BookB, claim.Source.ProposalId)));
        var drafts = await fixture.StoredDrafts();
        drafts.Select(draft => draft.JournalEntryId).Should().BeEquivalentTo(deliverable.Select(claim => claim.Source.ProposalId));
        drafts.Should().NotContain(draft => draft.IntercompanyProposalId == missing.Source.ProposalId);
        foreach (var claim in deliverable)
        {
            var draft = drafts.Should().ContainSingle(item => item.IntercompanyProposalId == claim.Source.ProposalId).Subject;
            draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
            draft.LedgerBookId.Should().Be(IntercompanyProposalTestData.BookB);
            draft.Lines.Should().HaveCount(2);
            draft.Lines.Sum(line => line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : -line.Amount).Should().Be(0m);
            draft.Lines.Should().Contain(line => line.Dimensions != null && line.Dimensions.IntercompanyTransactionId == claim.Source.TransactionId);
        }
        fixture.VerifyNothingPosted();
    }

    /// <summary>Several retained sources handed to one worker in a single claim.</summary>
    private sealed class BatchFixture
    {
        private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore, IIntercompanyAgreementJournalValidation>();

        internal BatchFixture(int missingAt)
        {
            var agreement = IntercompanyProposalTestData.Agreement();
            var period = IntercompanyProposalTestData.Period();
            var targetBindings = IntercompanyProposalTestData.TargetBindings();
            Claims = Enumerable.Range(0, 3).Select(index =>
            {
                var proposal = IntercompanyProposalTestData.Proposal(transaction: $"invoice-10{index}");
                // The missing proposal names an arrangement this tenant's registry does not return.
                return proposal with
                {
                    ClaimToken = $"worker-lease-{index}",
                    Source = index == missingAt ? proposal.Source with { AccountingArrangementId = Guid.NewGuid() } : proposal.Source
                };
            }).ToArray();

            var proposals = Substitute.For<IIntercompanyProposalStore>();
            proposals.ClaimAsync("worker", 20, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claims);
            proposals.CompleteAsync("tenant-a", Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var proposal = callInfo.ArgAt<Guid>(1);
                    var token = callInfo.ArgAt<string>(2);
                    var book = callInfo.ArgAt<Guid>(3);
                    var journal = callInfo.ArgAt<Guid>(4);
                    Completions.Add((proposal, token, book, journal));
                    return Task.CompletedTask;
                });
            proposals.FailAsync("tenant-a", Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var proposal = callInfo.ArgAt<Guid>(1);
                    var token = callInfo.ArgAt<string>(2);
                    var error = callInfo.ArgAt<string>(3);
                    Failures.Add((proposal, token, error));
                    return Task.CompletedTask;
                });

            var sourceBook = new LedgerBookRecord(IntercompanyProposalTestData.BookA, "source-fund", IntercompanyProposalTestData.EntityA,
                FundStructureNodeKindDto.Entity, "Source", "USD", IntercompanyProposalTestData.Now, IntercompanyProposalTestData.Now);
            _journals.GetLedgerBookAsync(IntercompanyProposalTestData.BookA, Arg.Any<CancellationToken>()).Returns(sourceBook);
            _journals.GetLedgerBookAsync(IntercompanyProposalTestData.BookB, Arg.Any<CancellationToken>())
                .Returns(IntercompanyProposalTestData.TargetBook());
            _journals.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period);
            ((IIntercompanyAgreementJournalValidation)_journals).ValidateIntercompanyAgreementReferencesAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            _journals.ListPeriodsAsync(IntercompanyProposalTestData.BookB, null, null, null, Arg.Any<CancellationToken>())
                .Returns([period]);
            _journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<LedgerJournalEntryRecord>());

            var arrangementStore = Substitute.For<IIntercompanyAccountingArrangementStore>();
            arrangementStore.GetAsync("tenant-a", agreement.ArrangementId, Arg.Any<CancellationToken>())
                .Returns(new IntercompanyAccountingArrangementHistoryDto([new(Guid.NewGuid(), "approval", IntercompanyAccountingArrangementActionDto.Approve,
                    "reviewer", IntercompanyProposalTestData.Now, "Retained synthetic approval", agreement.Arrangement)]));
            var bindings = Substitute.For<IIntercompanyAccountBindingStore>();
            bindings.ListAsync(IntercompanyProposalTestData.BookB, IntercompanyProposalTestData.Date, Arg.Any<CancellationToken>())
                .Returns(targetBindings);
            bindings.ListAsync(IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date, Arg.Any<CancellationToken>())
                .Returns([]);
            var configuration = Substitute.For<IAccountingConfigurationService>();
            configuration.GetWorkspaceAsync("target-fund", IntercompanyProposalTestData.BookB, Arg.Any<CancellationToken>(), "tenant-a", "company-a")
                .Returns(new AccountingConfigurationWorkspaceDto("target-fund", IntercompanyProposalTestData.BookB, AccountingConfigurationStatusDto.Active,
                    "fixture-v1", IntercompanyProposalTestData.Now, [], IntercompanyProposalTestData.Chart(), [], [], [], [], TenantId: "tenant-a", CompanyId: "company-a"));
            configuration.GetWorkspaceAsync("source-fund", IntercompanyProposalTestData.BookA, Arg.Any<CancellationToken>(), "tenant-a", "company-a")
                .Returns(new AccountingConfigurationWorkspaceDto("source-fund", IntercompanyProposalTestData.BookA, AccountingConfigurationStatusDto.Active,
                    "fixture-v1", IntercompanyProposalTestData.Now, [], [], [], [], [], [], TenantId: "tenant-a", CompanyId: "company-a"));
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync("target-fund", Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership("target-fund", "tenant-a", "company-a"));
            var workbench = new ManualJournalEntryWorkbenchService(Drafts, configuration, new InMemoryAccountingActionAuditStore(),
                journalStore: _journals);
            Service = new IntercompanyProposalDeliveryService(proposals,
                IntercompanyArrangementTestData.Service(arrangementStore, agreement), _journals, bindings,
                configuration, Drafts, workbench, owners, Substitute.For<IConsolidationFxAuthority>());
        }

        internal IntercompanyProposalDeliveryService Service { get; }
        internal InMemoryManualJournalEntryDraftStore Drafts { get; } = new();
        internal IReadOnlyList<IntercompanyProposalDto> Claims { get; }
        internal List<(Guid Proposal, string Token, Guid Book, Guid Journal)> Completions { get; } = [];
        internal List<(Guid Proposal, string Token, string Error)> Failures { get; } = [];

        internal Task<IReadOnlyList<ManualJournalEntryDraftDto>> StoredDrafts()
            => Drafts.ListAsync("target-fund", tenantId: "tenant-a", companyId: "company-a");

        internal void VerifyNothingPosted()
            => _ = _journals.DidNotReceive().AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>());
    }
}
