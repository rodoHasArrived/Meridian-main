using Meridian.FinancialOperations.OperationsContinuity;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster.Workbench;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Meridian.Tests.SecurityMaster.ValidTime.ValidTimeTestData;

namespace Meridian.Tests.SecurityMaster.ValidTime;

/// <summary>
/// ADR-034: a correction bounded by a later terms change is not approved or published until its end date
/// is acknowledged, and "already canonical" is judged on the effective date rather than today.
/// </summary>
public sealed class CorrectionWindowGovernanceTests
{
    private const string CouponPath = "assetSpecificTerms.couponOrIndex";
    private static readonly Guid SecurityId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly DateTimeOffset Repriced = Utc(2026, 7, 1);

    [Fact]
    public async Task CorrectionBehindALaterCoupon_IsApprovedOnlyWithItsExactEndDate()
    {
        var harness = await Harness.CreateAsync();
        await harness.AmendAsync("6%", Repriced);
        var revision = await harness.StageAsync(CouponPath, "5.5%", Utc(2026, 3, 1));

        var window = await harness.Workbench.GetCorrectionWindowAsync(SecurityId, revision);
        window.GovernsFrom.Should().Be(Utc(2026, 3, 1));
        window.GovernsUntil.Should().Be(Repriced);
        window.EndedByVersion.Should().Be(2);
        window.ValueAfterEnd.Should().Contain("6%");

        foreach (var acknowledged in new DateTimeOffset?[] { null, Repriced.AddDays(1) })
        {
            var refused = await harness.Invoking(h => h.ApproveAsync(revision, acknowledged))
                .Should().ThrowAsync<SecurityCorrectionWindowException>();
            refused.Which.Message.Should().Contain("2026-07-01");
            refused.Which.Window.GovernsUntil.Should().Be(Repriced);
        }
        (await harness.Revisions.GetAsync(revision))!.State.Should().Be(SecurityMasterRevisionStateDto.Submitted, "nothing was decided");

        await harness.ApproveAsync(revision, Repriced);
        await harness.PublishAsync(revision);

        (await harness.CouponAtAsync(Utc(2026, 4, 1))).Should().Be("5.5%");
        (await harness.CouponAtAsync(Utc(2026, 8, 1))).Should().Be("6%");
    }

    [Fact]
    public async Task EndDateThatMovesAfterApproval_IsRefusedAtPublication_UntilThePublisherSeesIt()
    {
        var harness = await Harness.CreateAsync();
        await harness.AmendAsync("6%", Repriced);
        var revision = await harness.StageAsync(CouponPath, "5.5%", Utc(2026, 3, 1));
        await harness.ApproveAsync(revision, Repriced);
        // Dated before the first change and carrying a different tranche, so the coupon base is unchanged.
        await harness.AmendAsync("6%", Utc(2026, 5, 1), tranche: "A-2");

        var refused = await harness.Invoking(h => h.PublishAsync(revision))
            .Should().ThrowAsync<SecurityCorrectionWindowException>();
        refused.Which.Window.GovernsUntil.Should().Be(Utc(2026, 5, 1));

        await harness.PublishAsync(revision, acknowledged: Utc(2026, 5, 1));
        (await harness.CouponAtAsync(Utc(2026, 4, 1))).Should().Be("5.5%");
    }

    [Fact]
    public async Task CarryingTheValueForward_IsWritten_AlthoughTheLatestTermsAlreadyHoldIt()
    {
        var harness = await Harness.CreateAsync();
        await harness.AmendAsync("6%", Repriced);
        var correction = await harness.StageAsync(CouponPath, "5.5%", Utc(2026, 3, 1));
        await harness.ApproveAsync(correction, Repriced);
        await harness.PublishAsync(correction);

        var carried = await harness.StageAsync(CouponPath, "5.5%", Repriced);
        (await harness.Workbench.GetCorrectionWindowAsync(SecurityId, carried)).GovernsUntil.Should().BeNull();
        await harness.ApproveAsync(carried);
        var published = await harness.PublishAsync(carried);

        published.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        (await harness.CouponAtAsync(Utc(2026, 8, 1))).Should().Be("5.5%");
    }

    [Fact]
    public async Task CorrectionBehindAChangeToAnotherTerm_NamesTheTermsItRestates()
    {
        var harness = await Harness.CreateAsync();
        await harness.AmendAsync("6%", Repriced);
        var revision = await harness.StageAsync("assetSpecificTerms.poolId", "POOL-9", Utc(2026, 3, 1));

        var window = await harness.Workbench.GetCorrectionWindowAsync(SecurityId, revision);

        window.GovernsUntil.Should().Be(Repriced, "the July terms carry no pool id");
        window.OtherTermsRestated.Should().Equal("couponOrIndex");
    }

    [Fact]
    public async Task RestatementOfAValueThatAlreadyApplies_IsStillANoOp()
    {
        var harness = await Harness.CreateAsync();
        var revision = await harness.StageAsync(CouponPath, "5%", Utc(2026, 3, 1));
        await harness.ApproveAsync(revision);

        (await harness.PublishAsync(revision)).CanonicalMerge!.Outcome
            .Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
    }

    [Fact]
    public async Task ACreateNamingATermTheClassDoesNotStore_IsRefused()
    {
        var create = () => Harness.CreateAsync(""","servicer":"Acme Servicing" """);

        (await create.Should().ThrowAsync<SecurityMasterWriteRefusedException>()).Which.Message.Should().Contain("'servicer'");
    }

    [Fact]
    public async Task ACreateStatingItsConventions_KeepsThem()
    {
        var harness = await Harness.CreateAsync(""","issueDate":"2025-01-15","paymentFrequency":"Monthly","dayCount":"30/360" """, version: 7);

        var terms = harness.Current.AssetSpecificTerms;
        terms.GetProperty("issueDate").GetString().Should().Be("2025-01-15");
        terms.GetProperty("paymentFrequency").GetString().Should().Be("Monthly");
        terms.GetProperty("dayCount").GetString().Should().Be("30/360");
    }

    [Fact]
    public async Task MissingDayCount_IsRepairedThroughTheGovernedEdit()
    {
        var harness = await Harness.CreateAsync();
        var revision = await harness.StageAsync("assetSpecificTerms.dayCount", "30/360", Utc(2025, 1, 1));
        await harness.ApproveAsync(revision);

        await harness.PublishAsync(revision);

        var terms = harness.Current.AssetSpecificTerms;
        terms.GetProperty("dayCount").GetString().Should().Be("30/360");
        terms.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32().Should().Be(7);
        terms.TryGetProperty("paymentFrequency", out _).Should().BeFalse("no other convention is inferred");
    }

    private sealed class Harness
    {
        private readonly ISecurityMasterStore _store = Substitute.For<ISecurityMasterStore>();
        private readonly IOperationsContinuityWorkflowService _workflow = Substitute.For<IOperationsContinuityWorkflowService>();
        private readonly Guid _workflowId = Guid.NewGuid();
        private readonly CanonicalAmendHarness _canonical;
        private readonly SecurityMasterValidTimeQuery _validTime;
        private OperationsContinuityWorkflowDto _state;

        private Harness()
        {
            _canonical = new CanonicalAmendHarness(_store, revisionStore: Revisions);
            _store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => _canonical.Upserted.LastOrDefault());
            var events = Substitute.For<ISecurityMasterEventStore>();
            events.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => _canonical.Appended.ToArray());
            _validTime = new SecurityMasterValidTimeQuery(events);
            _state = new OperationsContinuityWorkflowDto(_workflowId, Guid.NewGuid(), "2026-06", null,
                "custodian", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1,
                OperationsWorkflowStatusDto.ApprovalPending, OperationsBrokerIntakeStateDto.Complete,
                OperationsSecurityMasterStateDto.Complete, OperationsLedgerPostingStateDto.Complete,
                OperationsReconciliationStateDto.Complete, OperationsApprovalStateDto.Submitted,
                [], [], [], null, [], new OperationsReportPackReadinessDto(true, "rp-1", null, []), [], [], [], []);
            _workflow.GetAsync(_workflowId, Arg.Any<CancellationToken>()).Returns(_ => _state);
            _workflow.SubmitForApprovalAsync(_workflowId, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
            _workflow.ApproveWorkflowAsync(_workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2))
                .AndDoes(call => _state = _state with { Approvals = [Approval(call.ArgAt<OperationsApprovalDecisionRequestDto>(1))] });

            var query = Substitute.For<ISecurityMasterWorkbenchQueryService>();
            query.GetInstrumentPassportAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(new InstrumentPassportDto(SecurityId, null!,
                    new SecurityMasterEconomicDefinitionDrillInDto(SecurityId, "StructuredCredit", "USD", 1, DateTimeOffset.UtcNow, null,
                        null, null, null, null, null, null, null, null, null),
                    null!, [], [], [], null!, null!, null!, DateTimeOffset.UtcNow));
            var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
            restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
                .Returns(new SecurityMasterRestatementDecision(RestatementRequired: false, Candidates: []));
            var books = Substitute.For<IAffectedLedgerBookResolver>();
            books.ResolveForSecurityAsync(Arg.Any<Guid>(), Arg.Any<SecurityMasterDownstreamImpactDto>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<Guid>)[]);
            Workbench = new SecurityMasterWorkbenchCommandService(
                events, Substitute.For<IOperatorOverridesStore>(), Substitute.For<ISecurityMasterConflictAuthorityPolicy>(),
                Substitute.For<ISecurityMasterConflictService>(), query, _workflow, Revisions, restatement, books,
                [new ApprovedFieldEditCanonicalMergeHandler(Revisions, NullLogger<ApprovedFieldEditCanonicalMergeHandler>.Instance,
                    _store, _canonical.Service, validTime: _validTime)],
                NullLogger<SecurityMasterWorkbenchCommandService>.Instance, projectionStore: _store, validTime: _validTime);
        }

        public InMemorySecurityMasterRevisionStore Revisions { get; } = new();

        public SecurityMasterWorkbenchCommandService Workbench { get; }

        public SecurityProjectionRecord Current => _canonical.Upserted[^1];

        public static async Task<Harness> CreateAsync(string extraTerms = "", int version = 2)
        {
            var harness = new Harness();
            await harness._canonical.Service.CreateAsync(new CreateSecurityRequest(
                SecurityId, "StructuredCredit", Json("""{"displayName":"Synthetic pool","currency":"USD"}"""), Terms("5%", "A-1", extraTerms, version),
                [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, "POOL-1", true, Utc(2025, 1, 1))],
                Utc(2025, 1, 1), "vendor", "ops.importer", null, "Initial load"));
            return harness;
        }

        public Task AmendAsync(string coupon, DateTimeOffset effectiveFrom, string tranche = "A-1")
            => _canonical.Service.AmendTermsAsync(new AmendSecurityTermsRequest(
                SecurityId, Current.Version, null, Terms(coupon, tranche), [], [], effectiveFrom, "vendor", "ops.importer", null, "Vendor change"));

        public async Task<Guid> StageAsync(string path, string value, DateTimeOffset effectiveFrom)
        {
            var staged = await Workbench.UpdateSecurityFieldAsync(new UpdateSecurityFieldRequest(
                SecurityId, Current.Version, path, value, effectiveFrom, "ops.drafter", "Trustee notice."));
            await Workbench.SubmitForApprovalAsync(new SubmitSecurityMasterRevisionRequest(
                SecurityId, staged.RevisionId, "ops.drafter", "For review.", WorkflowId: _workflowId, Reviewer: "ops.reviewer"));
            return staged.RevisionId;
        }

        public Task ApproveAsync(Guid revisionId, DateTimeOffset? acknowledged = null)
            => Workbench.ApproveRevisionAsync(new ApproveSecurityMasterRevisionRequest(
                SecurityId, revisionId, _workflowId, 1, "ops.reviewer", "ops.reviewer", "Matches the notice.", "rp-sm")
            { AcknowledgedGovernsUntil = acknowledged });

        public Task<SecurityMasterPublishResultDto> PublishAsync(Guid revisionId, DateTimeOffset? acknowledged = null)
            => Workbench.PublishRevisionAsync(new PublishSecurityMasterRevisionRequest(SecurityId, revisionId, "ops.publisher", "ops.reviewer")
            { AcknowledgedGovernsUntil = acknowledged });

        public async Task<string?> CouponAtAsync(DateTimeOffset at)
            => SecurityMasterValidTimeQuery.ToDetail((await _validTime.GetValidAtAsync(SecurityId, at))!.Definition)
                .AssetSpecificTerms.GetProperty("couponOrIndex").GetString();

        private static OperationsApprovalDto Approval(OperationsApprovalDecisionRequestDto decision)
            => new("approval-1", OperationsApprovalStateDto.Approved, decision.Actor, decision.Reviewer, decision.Rationale, null, DateTimeOffset.UtcNow, []);

        private static JsonElement Terms(string coupon, string tranche, string extra = "", int version = 2) => Json($$"""
            {"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":{{version}},"couponOrIndex":"{{coupon}}","tranche":"{{tranche}}","collateralType":"RMBS","originalFace":1000000,"maturity":"2035-01-15"{{extra}}}
            """);
    }
}
