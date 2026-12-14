using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Ledger;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Tests.FinancialOperations.Intercompany;
using Meridian.Tests.TestSupport;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Entity A posted an intercompany loan receivable and entity B booked the payable. A reviewer in
/// tenant A links the manual counterpart, reprices the generated draft or reads the aged breaks.
/// Guards against any of those acting on a destination or source book whose retained owner is
/// another tenant, another company, or no registered owner at all: nothing may be linked, saved,
/// repriced or reported as reconciled across that boundary. The service enforces the company rule
/// itself, so a caller that bypasses the HTTP endpoints cannot cross companies inside one tenant.
/// </summary>
public sealed class IntercompanyProposalDestinationAuthorityTests
{
    private static readonly DateOnly AsOf = new(2026, 7, 3);

    [Fact]
    public async Task Link_PostedCounterpartInADestinationOwnedByTheSourceTenantAndCompany_IsRetained()
    {
        var fixture = new AuthorityFixture();
        var request = fixture.LinkRequest();

        await fixture.Service.LinkAsync("tenant-a", fixture.ProposalId, request, "reviewer");

        _ = fixture.Proposals.Received(1).LinkAsync("tenant-a", fixture.ProposalId, request, "reviewer", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("foreign-tenant")]
    [InlineData("foreign-company")]
    [InlineData("unbound")]
    public async Task Link_DestinationBookOutsideTheSourceTenantOrCompany_IsRefusedAndNothingIsLinked(string ownership)
    {
        var fixture = new AuthorityFixture();
        fixture.Owners["target-fund"] = Owner("target-fund", ownership);

        var link = () => fixture.Service.LinkAsync("tenant-a", fixture.ProposalId, fixture.LinkRequest(), "reviewer");

        await link.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*belongs to another tenant or company*");
        fixture.VerifyNothingLinked();
        (await fixture.Drafts.ListAsync("target-fund")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("foreign-tenant")]
    [InlineData("foreign-company")]
    [InlineData("unbound")]
    public async Task Link_SourceBookOutsideTheSourceTenantOrCompany_IsRefusedAndNothingIsLinked(string ownership)
    {
        var fixture = new AuthorityFixture();
        fixture.Owners["source-fund"] = Owner("source-fund", ownership);

        var link = () => fixture.Service.LinkAsync("tenant-a", fixture.ProposalId, fixture.LinkRequest(), "reviewer");

        await link.Should().ThrowAsync<InvalidOperationException>().WithMessage("*book owner differs from the approved parties*");
        fixture.VerifyNothingLinked();
    }

    [Fact]
    public async Task Refresh_DestinationOwnedByTheCallingTenant_PassesTheOwnershipGateAndReachesTheRepricingRules()
    {
        var fixture = new AuthorityFixture();
        var delivered = await fixture.DeliverGeneratedDraftAsync();

        var preview = () => fixture.Service.RefreshPreviewAsync("tenant-a", "company-a", fixture.ProposalId);
        var refresh = () => fixture.Service.RefreshAsync("tenant-a", "company-a", fixture.ProposalId,
            new(Guid.NewGuid(), delivered.Version, "reviewed-preview-fingerprint", "Reprice at the approved rate"), "reviewer");

        // A same-currency loan needs no repricing; reaching this rule shows the caller was accepted as the owner.
        await preview.Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires no foreign-currency repricing*");
        await refresh.Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires no foreign-currency repricing*");
        _ = fixture.Fx.Received(1).AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>());
        (await fixture.StoredDraftsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(delivered);
    }

    [Theory]
    [InlineData("foreign-tenant", "company-a")]
    [InlineData("foreign-company", "company-a")]
    [InlineData("unbound", "company-a")]
    // The destination is owned by company-a, but the caller acts for another company of the same tenant.
    [InlineData("owned", "company-b")]
    [InlineData("owned", null)]
    public async Task Refresh_DestinationBookOutsideTheCallingTenantOrCompany_IsRefusedBeforeFxAuthorityAndTheDraftIsUntouched(
        string ownership, string? callerCompany)
    {
        var fixture = new AuthorityFixture();
        var delivered = await fixture.DeliverGeneratedDraftAsync();
        if (ownership != "owned")
            fixture.Owners["target-fund"] = Owner("target-fund", ownership);

        var preview = () => fixture.Service.RefreshPreviewAsync("tenant-a", callerCompany, fixture.ProposalId);
        var refresh = () => fixture.Service.RefreshAsync("tenant-a", callerCompany, fixture.ProposalId,
            new(Guid.NewGuid(), delivered.Version, "reviewed-preview-fingerprint", "Reprice at the approved rate"), "reviewer");

        await preview.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*destination is outside the current tenant or company*");
        await refresh.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*destination book is unavailable*");
        _ = fixture.Fx.DidNotReceive().AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>());
        _ = fixture.Fx.DidNotReceive().ResolveAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        (await fixture.StoredDraftsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(delivered);
    }

    [Theory]
    [InlineData("foreign-tenant", "company-a")]
    [InlineData("foreign-company", "company-a")]
    [InlineData("unbound", "company-a")]
    // The source book is owned by company-a, but the caller acts for another company of the same tenant.
    [InlineData("owned", "company-b")]
    [InlineData("owned", null)]
    public async Task Breaks_SourceBookOutsideTheCallingTenantOrCompany_AreRefusedBeforeAnyProposalIsRead(
        string ownership, string? callerCompany)
    {
        var fixture = new AuthorityFixture();
        fixture.DeliverPostedCounterpart();
        if (ownership != "owned")
            fixture.Owners["source-fund"] = Owner("source-fund", ownership);

        var breaks = () => fixture.Service.BreaksAsync("tenant-a", callerCompany, IntercompanyProposalTestData.BookA, AsOf);

        await breaks.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*source book is outside the current tenant or company*");
        _ = fixture.Proposals.DidNotReceive().ListAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Breaks_SourceBookWithNoCompanyBinding_IsReadableByAnyCompanyOfTheOwningTenant()
    {
        var fixture = new AuthorityFixture();
        fixture.DeliverPostedCounterpart();
        fixture.Owners["source-fund"] = new("source-fund", "tenant-a", null);

        // A tenant-level book matches the endpoint rule: no company comparison applies, so the
        // caller passes the scope gate and the retained proposals are evaluated.
        var breaks = await fixture.Service.BreaksAsync("tenant-a", "company-b", IntercompanyProposalTestData.BookA, AsOf);

        breaks.Should().NotBeNull();
        _ = fixture.Proposals.Received(1).ListAsync("tenant-a", IntercompanyProposalTestData.BookA, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("owned", null)]
    [InlineData("foreign-tenant", "AmountOrIdentityMismatch")]
    [InlineData("foreign-company", "AmountOrIdentityMismatch")]
    [InlineData("unbound", "AmountOrIdentityMismatch")]
    public async Task Breaks_ReciprocalCounterpartInABookOutsideTheSourceTenantOrCompany_IsNotAcceptedAsReconciled(
        string ownership, string? expectedClassification)
    {
        var fixture = new AuthorityFixture();
        var counterpart = fixture.DeliverPostedCounterpart();
        if (ownership != "owned")
            fixture.Owners["target-fund"] = Owner("target-fund", ownership);

        var breaks = await fixture.Service.BreaksAsync("tenant-a", "company-a", IntercompanyProposalTestData.BookA, AsOf);

        if (expectedClassification is null)
        {
            // Same amounts, same agreement and transaction identity, same tenant and company: reconciled.
            breaks.Should().BeEmpty();
            return;
        }
        var reported = breaks.Should().ContainSingle().Subject;
        reported.ProposalId.Should().Be(fixture.ProposalId);
        reported.Classification.Should().Be(expectedClassification);
        reported.Detail.Should().Contain("book owner differs from the approved parties");
        reported.TargetJournalId.Should().Be(counterpart);
    }

    private static FundProfileOwnership? Owner(string fund, string ownership) => ownership switch
    {
        "foreign-tenant" => new(fund, "tenant-b", "company-a"),
        "foreign-company" => new(fund, "tenant-a", "company-b"),
        _ => null
    };

    private sealed class AuthorityFixture
    {
        private readonly List<LedgerJournalEntryRecord> _source = [];
        private readonly List<LedgerJournalEntryRecord> _target = [];
        private readonly ResolvedIntercompanyAccountingArrangementDto _agreement = IntercompanyProposalTestData.Agreement();
        private readonly LedgerJournalEntryRecord _manualCounterpart;
        private IntercompanyProposalDto _proposal;

        internal AuthorityFixture()
        {
            var source = Record(IntercompanyProposalTestData.BookA, 100m);
            _source.Add(source);
            _manualCounterpart = Record(IntercompanyProposalTestData.BookB, -100m);
            _target.Add(_manualCounterpart);
            var proposal = IntercompanyProposalTestData.Proposal();
            _proposal = proposal with { Source = proposal.Source with { SourceJournalId = source.Entry.JournalEntryId } };

            Proposals.GetAsync("tenant-a", ProposalId, Arg.Any<CancellationToken>()).Returns(_ => _proposal);
            Proposals.ListAsync("tenant-a", IntercompanyProposalTestData.BookA, Arg.Any<CancellationToken>())
                .Returns(_ => [_proposal]);
            var sourceBook = new LedgerBookRecord(IntercompanyProposalTestData.BookA, "source-fund", IntercompanyProposalTestData.EntityA,
                FundStructureNodeKindDto.Entity, "Source", "USD", IntercompanyProposalTestData.Now, IntercompanyProposalTestData.Now);
            var journals = Substitute.For<ILedgerJournalStore>();
            journals.GetLedgerBookAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var book = callInfo.ArgAt<Guid>(0);
                    return book == IntercompanyProposalTestData.BookA ? sourceBook
                    : book == IntercompanyProposalTestData.BookB ? IntercompanyProposalTestData.TargetBook() : null;
                });
            journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0); return (query.LedgerBookId == IntercompanyProposalTestData.BookA ? _source : _target).ToArray(); });
            var arrangements = Substitute.For<IIntercompanyAccountingArrangementStore>();
            arrangements.GetAsync("tenant-a", IntercompanyProposalTestData.AccountingArrangementId, Arg.Any<CancellationToken>())
                .Returns(new IntercompanyAccountingArrangementHistoryDto([new(Guid.NewGuid(), "synthetic", IntercompanyAccountingArrangementActionDto.Approve,
                    "reviewer", IntercompanyProposalTestData.Now, "Approved synthetic source", _agreement.Arrangement)]));
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var fund = callInfo.ArgAt<string>(0); return Owners.GetValueOrDefault(fund); });
            Fx.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>())
                .Returns(EmptyLedgerAuthorityLease.Instance);
            var configuration = Substitute.For<IAccountingConfigurationService>();
            var workbench = new ManualJournalEntryWorkbenchService(Drafts, configuration, new InMemoryAccountingActionAuditStore(),
                journalStore: journals, mutationRecovery: new InMemoryManualJournalMutationRecoveryStore());
            Service = new IntercompanyProposalDeliveryService(Proposals,
                IntercompanyArrangementTestData.Service(arrangements, _agreement), journals,
                Substitute.For<IIntercompanyAccountBindingStore>(), configuration, Drafts, workbench, owners, Fx, new FixtureClock());
        }

        internal IntercompanyProposalDeliveryService Service { get; }
        internal IIntercompanyProposalStore Proposals { get; } = Substitute.For<IIntercompanyProposalStore>();
        internal IConsolidationFxAuthority Fx { get; } = Substitute.For<IConsolidationFxAuthority>();
        internal InMemoryManualJournalEntryDraftStore Drafts { get; } = new();
        internal Guid ProposalId => _proposal.Source.ProposalId;
        /// <summary>The retained owner of each fund profile; a null value is a book with no registered owner.</summary>
        internal Dictionary<string, FundProfileOwnership?> Owners { get; } = new(StringComparer.Ordinal)
        {
            ["source-fund"] = new("source-fund", "tenant-a", "company-a"),
            ["target-fund"] = new("target-fund", "tenant-a", "company-a")
        };

        internal LinkIntercompanyCounterpartRequest LinkRequest() => new(Guid.NewGuid(), IntercompanyProposalTestData.BookB,
            _manualCounterpart.Entry.JournalEntryId, "Reviewed the manually booked payable");

        /// <summary>The worker delivered its generated draft into the destination review queue.</summary>
        internal async Task<ManualJournalEntryDraftDto> DeliverGeneratedDraftAsync()
        {
            var draft = IntercompanyProposalDraftBuilder.Build(_proposal, _agreement, IntercompanyProposalTestData.TargetBook(),
                IntercompanyProposalTestData.Period(), [], IntercompanyProposalTestData.TargetBindings(), IntercompanyProposalTestData.Chart(),
                null, IntercompanyProposalTestData.Now) with
            { TenantId = "tenant-a", CompanyId = "company-a" };
            await Drafts.SaveAsync(draft);
            _proposal = _proposal with
            {
                Status = IntercompanyProposalStatusDto.Drafted,
                TargetBookId = IntercompanyProposalTestData.BookB,
                TargetJournalId = draft.JournalEntryId
            };
            return (await StoredDraftsAsync()).Should().ContainSingle().Subject;
        }

        /// <summary>The delivered counterpart was reviewed and posted in the destination book.</summary>
        internal Guid DeliverPostedCounterpart()
        {
            _proposal = _proposal with
            {
                Status = IntercompanyProposalStatusDto.Drafted,
                TargetBookId = IntercompanyProposalTestData.BookB,
                TargetJournalId = _manualCounterpart.Entry.JournalEntryId
            };
            return _manualCounterpart.Entry.JournalEntryId;
        }

        internal Task<IReadOnlyList<ManualJournalEntryDraftDto>> StoredDraftsAsync()
            => Drafts.ListAsync("target-fund", tenantId: "tenant-a", companyId: "company-a");

        internal void VerifyNothingLinked()
        {
            _ = Proposals.DidNotReceive().LinkAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<LinkIntercompanyCounterpartRequest>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>());
            _ = Proposals.DidNotReceive().LinkRejectedDraftAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<LinkIntercompanyCounterpartRequest>(),
                Arg.Any<string>(), Arg.Any<RejectedIntercompanyDraftEvidenceDto>(), Arg.Any<CancellationToken>());
        }

        private LedgerJournalEntryRecord Record(Guid book, decimal signed)
        {
            var journal = Guid.NewGuid();
            var source = book == IntercompanyProposalTestData.BookA;
            var timestamp = new DateTimeOffset(IntercompanyProposalTestData.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            var dimensions = new LedgerLineDimensionSet(
                EntityId: (source ? IntercompanyProposalTestData.EntityA : IntercompanyProposalTestData.EntityB).ToString("D"),
                CounterpartyId: (source ? IntercompanyProposalTestData.EntityB : IntercompanyProposalTestData.EntityA).ToString("D"))
            {
                IntercompanyAgreementId = _agreement.CanonicalAgreementId,
                IntercompanyAgreementVersion = _agreement.CanonicalAgreementVersion,
                AccountingArrangementId = IntercompanyProposalTestData.AccountingArrangementId.ToString("D"),
                AccountingArrangementRevisionId = IntercompanyProposalTestData.RevisionId.ToString("D"),
                ChartAccountNodeId = source ? "a-receivable" : "b-payable",
                IntercompanyTransactionId = "invoice-100"
            };
            var entry = new JournalEntry(journal, timestamp, "Posted loan drawdown", [
                new(Guid.NewGuid(), journal, timestamp,
                    new(source ? "Assets:Due from B" : "Liabilities:Due to A", source ? LedgerAccountType.Asset : LedgerAccountType.Liability),
                    Math.Max(0m, signed), Math.Max(0m, -signed), "Posted loan drawdown", dimensions),
                new(Guid.NewGuid(), journal, timestamp, new("Assets:Cash", LedgerAccountType.Asset),
                    Math.Max(0m, -signed), Math.Max(0m, signed), "Posted loan drawdown")],
                new JournalEntryMetadata(EffectiveDate: IntercompanyProposalTestData.Date));
            return new(entry, book, Guid.NewGuid(), null, null, 1, timestamp);
        }
    }

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 7, 3, 0, 0, 0, TimeSpan.Zero);
    }
}
