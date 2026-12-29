using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// A workbench edit of a bond is checked at staging by the same Write-mode mapping that publishes it, over
/// the real stores: an edit that stages also publishes, and one publish would refuse never reaches a reviewer.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BondCouponGovernedEditPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private const string CouponType = "assetSpecificTerms.couponType";
    private const string CouponRate = "assetSpecificTerms.couponRate";
    private const string CouponStructure = "assetSpecificTerms.couponStructure";

    [SecurityMasterDatabaseFact]
    public async Task ACouponTypeWithoutItsRate_IsRefusedAtStaging_AndTheTwoTogetherPublish()
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.CreateBondAsync("""{"maturity":"2034-05-15","issueDate":"2024-05-15","couponType":"ZeroCoupon","isCallable":false,"subclass":"Corporate","par":1000}""");

        (await desk.Invoking(d => d.StageAsync(id, CouponType, "Fixed")).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("couponRate").And.Contain(CouponStructure);
        (await desk.Invoking(d => d.StageAsync(id, CouponRate, "4.25")).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("couponRate").And.Contain(CouponStructure);
        (await desk.OpenRevisionsAsync(id)).Should().BeEmpty("nobody reviews an edit that cannot publish");

        var published = await desk.PublishAsync(id, CouponStructure, """{"couponType":"Fixed","couponRate":4.25,"dayCount":"30/360"}""");

        published.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        var terms = await desk.ReplayedTermsAsync(id);
        terms.GetProperty("couponType").GetString().Should().Be("Fixed");
        terms.GetProperty("couponRate").GetDecimal().Should().Be(4.25m);
        terms.GetProperty("dayCount").GetString().Should().Be("30/360");
        terms.GetProperty("par").GetDecimal().Should().Be(1000m);

        // The record stays editable through the same route afterwards.
        await desk.PublishAsync(id, CouponRate, "4.5");
        (await desk.ReplayedTermsAsync(id)).GetProperty("couponRate").GetDecimal().Should().Be(4.5m);
    }

    [SecurityMasterDatabaseFact]
    public async Task AZeroPercentFixedBond_BecomesAZeroCouponBond_AndLaterEditsIgnoreTheReplacedCoupon()
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.CreateBondAsync("""{"maturity":"2034-05-15","couponType":"Fixed","couponRate":5,"dayCount":"30/360","isCallable":false,"subclass":"Corporate"}""");
        await desk.PublishAsync(id, CouponRate, "0");

        await desk.PublishAsync(id, CouponStructure, """{"couponType":"ZeroCoupon"}""");
        await desk.PublishAsync(id, "assetSpecificTerms.seniority", "Senior");

        var terms = await desk.ReplayedTermsAsync(id);
        terms.GetProperty("couponType").GetString().Should().Be("ZeroCoupon");
        terms.GetProperty("couponRate").ValueKind.Should().Be(JsonValueKind.Null);
        terms.GetProperty("dayCount").ValueKind.Should().Be(JsonValueKind.Null);
        terms.GetProperty("seniority").GetString().Should().Be("Senior");
    }

    [SecurityMasterDatabaseFact]
    public async Task ABondStoredWithoutItsRate_AcceptsAnotherEdit_AndKeepsTheRateMissing()
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.SeedBondWithoutItsRateAsync();

        await desk.PublishAsync(id, "assetSpecificTerms.issuerName", "ACME Holdings");

        var terms = await desk.ReplayedTermsAsync(id);
        terms.GetProperty("issuerName").GetString().Should().Be("ACME Holdings");
        terms.GetProperty("couponRate").ValueKind.Should().Be(JsonValueKind.Null, "an unrelated edit does not state a 0% coupon");

        await desk.PublishAsync(id, CouponRate, "4.25");
        (await desk.ReplayedTermsAsync(id)).GetProperty("couponRate").GetDecimal().Should().Be(4.25m);
    }

    [SecurityMasterDatabaseFact]
    public async Task AnOpenCouponStructureEdit_AndASingleCouponTerm_CannotBeStagedTogether()
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.CreateBondAsync("""{"maturity":"2034-05-15","couponType":"Fixed","couponRate":5,"isCallable":false,"subclass":"Corporate"}""");
        var open = await desk.StageAsync(id, CouponRate, "4.25");

        (await desk.Invoking(d => d.StageAsync(id, CouponStructure, """{"couponType":"ZeroCoupon"}""")).Should().ThrowAsync<FieldAlreadyStagedException>())
            .Which.RevisionId.Should().Be(open);
        await desk.StageAsync(id, "assetSpecificTerms.seniority", "Senior");
    }

    // The projection shows this margin and day count, so a reviewer who approves a new index must not lose them.
    [SecurityMasterDatabaseFact]
    public Task ABondWithANestedCoupon_KeepsTheTermsACouponStructureEditDoesNotName()
        => AssertUnnamedTermsSurviveAsync("""{"coupon":{"kind":"Floating","index":"SOFR","spreadBps":150,"dayCount":"ACT/360","quotedBy":"desk"}}""");

    [SecurityMasterDatabaseFact]
    public Task ABondWithoutACouponType_KeepsTheTermsACouponStructureEditDoesNotName()
        => AssertUnnamedTermsSurviveAsync("""{"floatingIndex":"SOFR","spreadBps":150,"dayCount":"ACT/360"}""");

    private async Task AssertUnnamedTermsSurviveAsync(string coupon)
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.SeedBondAsync(coupon);

        var published = await desk.PublishAsync(id, CouponStructure, """{"couponType":"Floating","floatingIndex":"SONIA"}""");

        published.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        var terms = await desk.ReplayedTermsAsync(id);
        terms.GetProperty("couponType").GetString().Should().Be("Floating");
        terms.GetProperty("floatingIndex").GetString().Should().Be("SONIA");
        terms.GetProperty("spreadBps").GetDecimal().Should().Be(150m);
        terms.GetProperty("dayCount").GetString().Should().Be("ACT/360");
    }

    [SecurityMasterDatabaseFact]
    public async Task AnUnreadableStoredTerm_IsNamedAtStaging_UntilTheEditSettlesIt()
    {
        using var desk = new Desk(fixture.Options);
        var id = await desk.SeedBondAsync("""{"couponType":"Floating","floatingIndex":"SOFR","spreadBps":"N/A"}""");

        (await desk.Invoking(d => d.StageAsync(id, CouponStructure, """{"couponType":"Floating","floatingIndex":"SONIA"}""")).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("spreadBps");

        await desk.PublishAsync(id, CouponStructure, """{"couponType":"Floating","floatingIndex":"SONIA","spreadBps":125}""");
        (await desk.ReplayedTermsAsync(id)).GetProperty("spreadBps").GetDecimal().Should().Be(125m);
    }

    private sealed class Desk : IDisposable
    {
        private const string Maker = "synthetic.steward";
        private const string Reviewer = "synthetic.reviewer";
        private readonly PostgresSecurityMasterEventStore _events;
        private readonly PostgresSecurityMasterStore _store;
        private readonly PostgresSecurityMasterRevisionStore _revisions;
        private readonly SecurityMasterAggregateRebuilder _rebuilder;
        private readonly SecurityMasterService _canonical;
        private readonly SecurityMasterWorkbenchCommandService _workbench;
        private readonly Guid _closeId = Guid.NewGuid();
        private readonly IOperationsContinuityWorkflowService _workflow = Substitute.For<IOperationsContinuityWorkflowService>();
        private int _bonds;

        public Desk(SecurityMasterOptions options)
        {
            _events = new(options);
            _store = new(options);
            _revisions = new(options);
            var snapshots = new PostgresSecurityMasterSnapshotStore(options);
            _rebuilder = new(_events, snapshots);
            _canonical = new(_events, snapshots, _store, _rebuilder, options, NullLogger<SecurityMasterService>.Instance,
                canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options), revisionStore: _revisions);

            var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
            restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
                .Returns(new SecurityMasterRestatementDecision(false, []));
            var passports = Substitute.For<ISecurityMasterWorkbenchQueryService>();
            passports.GetInstrumentPassportAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => new InstrumentPassportDto(call.Arg<Guid>(), Identity: null!,
                    EconomicDefinition: new SecurityMasterEconomicDefinitionDrillInDto(call.Arg<Guid>(), "Bond", "USD", 1,
                        DateTimeOffset.UtcNow, null, null, null, null, null, null, null, null, null, null),
                    IdentifierSummary: null!, ProviderMappings: [], LifecycleEvents: [], CorporateActions: [], Pricing: null!,
                    Usage: null!, TrustPosture: null!, RetrievedAtUtc: DateTimeOffset.UtcNow));
            _workbench = new(_events, new PostgresOperatorOverridesStore(options),
                Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
                passports, _workflow, _revisions, restatement, Substitute.For<IAffectedLedgerBookResolver>(),
                [new ApprovedFieldEditCanonicalMergeHandler(_revisions, NullLogger<ApprovedFieldEditCanonicalMergeHandler>.Instance, _store, _canonical)],
                NullLogger<SecurityMasterWorkbenchCommandService>.Instance, projectionStore: _store);
        }

        public void Dispose() => _canonical.Dispose();

        public async Task<Guid> CreateBondAsync(string terms)
            => (await _canonical.CreateAsync(Request(terms))).SecurityId;

        /// <summary>The MA002 population: a Fixed bond an earlier build recorded with no rate.</summary>
        public async Task<Guid> SeedBondWithoutItsRateAsync()
        {
            var id = await SeedBondAsync("""{"couponType":"Fixed","couponRate":null,"dayCount":null}""");
            (await ReplayedTermsAsync(id)).GetProperty("couponRate").ValueKind.Should().Be(JsonValueKind.Null);
            return id;
        }

        /// <summary>A bond recorded with exactly this coupon, which the create would refuse or rewrite.</summary>
        public async Task<Guid> SeedBondAsync(string coupon)
        {
            var source = (await _store.GetProjectionAsync(await CreateBondAsync(
                """{"maturity":"2034-05-15","couponType":"Fixed","couponRate":4.25,"isCallable":false,"subclass":"Corporate"}""")))!;
            var terms = JsonNode.Parse(source.AssetSpecificTerms.GetRawText())!.AsObject();
            foreach (var key in SecurityCouponStructureEdit.CompanionKeys.Append("couponType"))
                terms.Remove(key);
            foreach (var (key, value) in JsonNode.Parse(coupon)!.AsObject())
                terms[key] = value?.DeepClone();
            var request = Request("{}");
            var stored = source with
            {
                SecurityId = request.SecurityId,
                PrimaryIdentifierValue = request.Identifiers[0].Value,
                Identifiers = request.Identifiers,
                AssetSpecificTerms = JsonSerializer.SerializeToElement(terms)
            };
            await _events.AppendAsync(stored.SecurityId, 0, [SecurityMasterMapping.ToEventEnvelope(
                SecurityEconomicDefinitionAdapter.ToEconomicRecord(stored), "SecurityCreated", Maker, "vendor-file", null, 1,
                validFrom: stored.EffectiveFrom)], default);
            await _store.UpsertProjectionAsync(stored, default);
            return stored.SecurityId;
        }

        public async Task<Guid> StageAsync(Guid id, string path, string value)
        {
            var version = (await _store.GetProjectionAsync(id))!.Version;
            return (await _workbench.UpdateSecurityFieldAsync(new(id, version, path, value, DateTimeOffset.UtcNow, Maker,
                "Offering document restates the coupon."))).RevisionId;
        }

        public async Task<SecurityMasterCanonicalMergeOutcomeDto> PublishAsync(Guid id, string path, string value)
        {
            var revision = await StageAsync(id, path, value);
            // The close supplies scope. The coupon review has its own workflow for this revision.
            _workflow.StartDraftReviewAsync(_closeId, 0, revision, Maker, Arg.Any<CancellationToken>())
                .Returns(new SecurityMasterDraftReviewBinding(revision, 0));
            _workflow.VerifyDraftReviewAsync(revision, revision, Arg.Any<CancellationToken>()).Returns(true);
            _workflow.SubmitForApprovalAsync(revision, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
            _workflow.ApproveWorkflowAsync(revision, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));
            var submitted = await _workbench.SubmitForApprovalAsync(new(id, revision, Maker, "Review the coupon", WorkflowId: _closeId,
                ExpectedWorkflowVersion: 0, Reviewer: Reviewer));
            submitted.WorkflowId.Should().Be(revision);
            await _workbench.ApproveRevisionAsync(new(id, revision, revision, 1, Reviewer, Reviewer, "Matches the offering document", "rp-sm"));
            return (await _workbench.PublishRevisionAsync(new(id, revision, "synthetic.publisher", Reviewer))).CanonicalMerge!;
        }

        public async Task<IReadOnlyList<SecurityMasterRevisionRecord>> OpenRevisionsAsync(Guid id)
            => (await _revisions.ListBySecurityAsync(id)).Where(static revision => revision.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved).ToArray();

        /// <summary>The terms the event stream replays to, checked against the stored projection.</summary>
        public async Task<JsonElement> ReplayedTermsAsync(Guid id)
        {
            var (economic, _) = await _rebuilder.ReadEconomicStateAsync(id, await _store.GetProjectionAsync(id), default);
            var replayed = SecurityEconomicDefinitionAdapter.ToProjection(economic!, null).AssetSpecificTerms;
            var stored = (await _store.GetProjectionAsync(id))!.AssetSpecificTerms;
            foreach (var key in new[] { "couponType", "couponRate", "dayCount" })
                replayed.GetProperty(key).GetRawText().Should().Be(stored.GetProperty(key).GetRawText(), "the stored {0} is what the events replay to", key);
            return replayed;
        }

        private CreateSecurityRequest Request(string terms)
        {
            var now = DateTimeOffset.UtcNow.AddDays(-30);
            return new(Guid.NewGuid(), "Bond", JsonSerializer.SerializeToElement(new { displayName = "ACME 2034", currency = "USD" }),
                JsonDocument.Parse(terms).RootElement.Clone(),
                [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"CPN{Guid.NewGuid():N}{_bonds++}", true, now)],
                now, "vendor-file", Maker, null, "New issue");
        }
    }
}
