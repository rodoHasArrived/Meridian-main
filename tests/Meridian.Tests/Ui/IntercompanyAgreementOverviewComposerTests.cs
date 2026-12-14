using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class IntercompanyAgreementOverviewComposerTests
{
    private static readonly Guid AgreementId = Guid.NewGuid();
    private static readonly Guid OtherAgreementId = Guid.NewGuid();
    private static readonly DateOnly AsOf = new(2026, 11, 30);

    [Fact]
    public void Proposals_FiltersToAgreement_OrdersNewestFirst_AndBounds()
    {
        var older = Proposal(AgreementId, AsOf.AddDays(-3));
        var newer = Proposal(AgreementId, AsOf.AddDays(-1));
        var newest = Proposal(AgreementId, AsOf);
        var foreign = Proposal(OtherAgreementId, AsOf);
        var input = IntercompanyOverviewSectionInput<IntercompanyProposalDto>.Loaded([older, foreign, newest, newer], "/source");

        var section = IntercompanyAgreementOverviewComposer.Proposals(AgreementId, input, limit: 2);

        section.Items.Should().Equal(newest, newer);
        section.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Available);
        section.Status.TotalCount.Should().Be(3);
        section.Status.IsTruncated.Should().BeTrue();
        section.Status.SourceRoute.Should().Be("/source");
    }

    [Fact]
    public void Empty_IsDistinctFromNotPermitted()
    {
        var empty = IntercompanyAgreementOverviewComposer.Breaks(AgreementId,
            IntercompanyOverviewSectionInput<IntercompanyBreakDto>.Loaded([Break(OtherAgreementId)], "/breaks"), 25);
        var refused = IntercompanyAgreementOverviewComposer.Breaks(AgreementId,
            IntercompanyOverviewSectionInput<IntercompanyBreakDto>.Refused(IntercompanyOverviewSectionStateDto.NotPermitted, "No access.", "/breaks"), 25);

        empty.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Empty);
        empty.Items.Should().BeEmpty();
        refused.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.NotPermitted);
        refused.Status.Reason.Should().Be("No access.");
        refused.Items.Should().BeEmpty();
    }

    [Fact]
    public void AccrualSchedules_MatchProfileOrPrincipalArrangement()
    {
        var profile = Guid.NewGuid();
        var principal = Guid.NewGuid();
        var byProfile = Schedule(profile, null);
        var byPrincipal = Schedule(Guid.NewGuid(), principal);
        var unrelated = Schedule(Guid.NewGuid(), Guid.NewGuid());

        var section = IntercompanyAgreementOverviewComposer.AccrualSchedules(new HashSet<Guid> { profile, principal }, true,
            IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto>.Loaded([byProfile, byPrincipal, unrelated], "/schedules"), 25);

        section.Items.Should().BeEquivalentTo([byProfile, byPrincipal]);
        section.Status.TotalCount.Should().Be(2);
    }

    [Fact]
    public void AccrualSchedules_AreNotApplicable_WhenProfilesCannotBeRead()
    {
        var section = IntercompanyAgreementOverviewComposer.AccrualSchedules(new HashSet<Guid>(), profilesReadable: false,
            IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto>.Loaded([Schedule(Guid.NewGuid(), null)], "/schedules"), 25);

        section.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.NotApplicable);
        section.Items.Should().BeEmpty();
    }

    [Fact]
    public void AccrualSchedules_KeepTheirOwnRefusal_WhenProfilesCannotBeRead()
    {
        var section = IntercompanyAgreementOverviewComposer.AccrualSchedules(new HashSet<Guid>(), profilesReadable: false,
            IntercompanyOverviewSectionInput<IntercompanyAccrualScheduleDto>.Refused(IntercompanyOverviewSectionStateDto.Unavailable, "Down.", "/schedules"), 25);

        section.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Unavailable);
    }

    [Fact]
    public void ArrangementIds_AreEmpty_WhenProfilesWereRefused()
    {
        var refused = IntercompanyOverviewSectionInput<ResolvedIntercompanyAccountingArrangementDto>.Refused(
            IntercompanyOverviewSectionStateDto.NotPermitted, "No access.", "/profiles");

        IntercompanyAgreementOverviewComposer.ArrangementIds(AgreementId, refused).Should().BeEmpty();
    }

    [Fact]
    public void Confirmations_FilterByAgreement_AndFindingsByLinkedProfile()
    {
        var profile = Guid.NewGuid();
        var mine = Confirmation(AgreementId, profile);
        var foreign = Confirmation(OtherAgreementId, Guid.NewGuid());
        var summary = new IntercompanyBalanceConfirmationSummaryDto(Guid.NewGuid(), AsOf, [mine, foreign],
            [new("Disputed", "Disputed.", profile, mine.ConfirmationId), new("NotProposed", "Missing.", Guid.NewGuid(), null)]);

        var section = IntercompanyAgreementOverviewComposer.Confirmations(AgreementId, new HashSet<Guid> { profile }, true,
            IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationSummaryDto>.Loaded([summary], "/confirmations"), 25);

        section.Items.Should().Equal(mine);
        section.Findings.Should().ContainSingle().Which.AccountingArrangementId.Should().Be(profile);
    }

    [Fact]
    public void Confirmations_WithoutProfileAccess_ShowConfirmationsButNoFindings()
    {
        var mine = Confirmation(AgreementId, Guid.NewGuid());
        var summary = new IntercompanyBalanceConfirmationSummaryDto(Guid.NewGuid(), AsOf, [mine],
            [new("Disputed", "Disputed.", mine.AccountingArrangementId, mine.ConfirmationId)]);

        var section = IntercompanyAgreementOverviewComposer.Confirmations(AgreementId, new HashSet<Guid>(), false,
            IntercompanyOverviewSectionInput<IntercompanyBalanceConfirmationSummaryDto>.Loaded([summary], "/confirmations"), 25);

        section.Items.Should().Equal(mine);
        section.Findings.Should().BeEmpty();
        section.Status.Reason.Should().Contain("accounting profiles");
    }

    [Fact]
    public void Header_UsesApplicableRevisionAndPendingProposal()
    {
        var revision = Revision(1, effectiveTo: AsOf.AddDays(20), termination: AsOf.AddDays(10));
        var pending = new IntercompanyAgreementProposalDto(Guid.NewGuid(), IntercompanyAgreementActionDto.Amend,
            IntercompanyAgreementProposalStateDto.Submitted, revision.Terms, 1, ["author"], "author", DateTimeOffset.UtcNow,
            "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var detail = Detail([revision], [pending], revision);

        var header = IntercompanyAgreementOverviewComposer.Header(detail);

        header.ApplicableVersion.Should().Be(1);
        header.PendingProposalState.Should().Be(IntercompanyAgreementProposalStateDto.Submitted);
        header.PendingProposalAction.Should().Be(IntercompanyAgreementActionDto.Amend);
        header.EffectiveTo.Should().Be(AsOf.AddDays(20));
        header.TerminationEffectiveDate.Should().Be(AsOf.AddDays(10));
        header.DaysToExpiry.Should().Be(10);
        header.MigrationWarnings.Should().BeEmpty();
    }

    [Fact]
    public void UpcomingDates_IncludeExpiryTerminationAndPaymentsWithinHorizon_Only()
    {
        var revision = Revision(1, effectiveTo: AsOf.AddDays(90), termination: AsOf.AddDays(15));
        var detail = Detail([revision], [], revision);
        var preview = new IntercompanyStructuredTermsPreviewDto("Ready", "structured", "hash", "k1", null, null,
            [new(1, AsOf.AddDays(-30), AsOf, AsOf.AddDays(-1)), new(2, AsOf, AsOf.AddDays(30), AsOf.AddDays(30)),
             new(3, AsOf.AddDays(30), AsOf.AddDays(60), AsOf.AddDays(61))], []);

        var dates = IntercompanyAgreementOverviewComposer.UpcomingDates(detail, preview, horizonDays: 60);

        dates.Select(d => (d.Date, d.Kind)).Should().Equal((AsOf.AddDays(15), "Termination"), (AsOf.AddDays(30), "Payment"));
    }

    [Fact]
    public void WorkItems_PutOpenCasesBeforeResolved()
    {
        var resolved = WorkItem("resolved", IntercompanyAgreementWorkItemStateDto.Resolved, 40);
        var open = WorkItem("open", IntercompanyAgreementWorkItemStateDto.Open, 2);
        var foreign = WorkItem("foreign", IntercompanyAgreementWorkItemStateDto.Open, 90) with { AgreementId = OtherAgreementId };

        var section = IntercompanyAgreementOverviewComposer.WorkItems(AgreementId,
            IntercompanyOverviewSectionInput<IntercompanyAgreementWorkItemDto>.Loaded([resolved, foreign, open], "/work"), 25);

        section.Items.Select(i => i.CaseId).Should().Equal("open", "resolved");
    }

    internal static IntercompanyProposalDto Proposal(Guid agreementId, DateOnly recorded, Guid? sourceBookId = null)
    {
        var source = new IntercompanyProposalSourceDto(Guid.NewGuid(), "tenant-a", "company-a", Guid.NewGuid(), sourceBookId ?? Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "txn-1", recorded, "USD", [])
        { IntercompanyAgreementId = agreementId, IntercompanyAgreementVersion = 1, IntercompanyAgreementPayloadHash = "hash" };
        return new(source, "digest", IntercompanyProposalStatusDto.Pending, 0, new DateTimeOffset(recorded.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
    }

    private static IntercompanyBreakDto Break(Guid agreementId) => new(Guid.NewGuid(), Guid.NewGuid(), "txn", "Unmatched",
        AsOf.AddDays(-5), 5, "SourceEffectiveDate", "Detail", Guid.NewGuid(), null)
    { IntercompanyAgreementId = agreementId };

    private static IntercompanyAccrualScheduleDto Schedule(Guid profile, Guid? principal) => new(Guid.NewGuid(), "tenant-a", null,
        Guid.NewGuid(), default, profile, principal, 1, default, null, []);

    private static IntercompanyBalanceConfirmationDto Confirmation(Guid agreementId, Guid profile)
    {
        var side = new IntercompanyBalanceConfirmationSideDto(Guid.NewGuid(), Guid.NewGuid(), "USD", 0m, "USD", 0m, "hash", []);
        return new(Guid.NewGuid(), "tenant-a", "company-a", profile, agreementId, AsOf, 1, default, side, side, 0m, "digest", []);
    }

    internal static IntercompanyAgreementWorkItemDto WorkItem(string caseId, IntercompanyAgreementWorkItemStateDto state, int? overdue) =>
        new(caseId, Guid.NewGuid(), AgreementId, 1, "Expiring", "Warning", "Message", "Act", null, AsOf, true, true, state, null,
            null, null, null, overdue, "fingerprint", 1, null, []);

    private static IntercompanyAgreementRevisionDto Revision(int version, DateOnly? effectiveTo, DateOnly? termination) =>
        new(AgreementId, version, null, null, IntercompanyAgreementActionDto.Activate,
            new IntercompanyAgreementDraftDto("IC-1", "Synthetic", Guid.NewGuid(), "Lender", Guid.NewGuid(), "Borrower",
                IntercompanyAgreementTypeDto.Loan, "USD", AsOf.AddDays(-100), effectiveTo, TerminationEffectiveDate: termination),
            Guid.NewGuid(), "hash", ["author"], "author", "approver", DateTimeOffset.UtcNow, "Approved");

    private static IntercompanyAgreementDetailDto Detail(IReadOnlyList<IntercompanyAgreementRevisionDto> revisions,
        IReadOnlyList<IntercompanyAgreementProposalDto> proposals, IntercompanyAgreementRevisionDto? applicable) =>
        new(AgreementId, 3, "IC-1", "Synthetic", Guid.NewGuid(), "Lender", Guid.NewGuid(), "Borrower",
            IntercompanyAgreementTypeDto.Loan, "USD", AsOf, IntercompanyAgreementStatusDto.Active,
            revisions.Count == 0 ? null : revisions.Max(r => r.AgreementVersion), applicable, proposals, revisions, [],
            new(false, false, false, false, false, false, false));
}
