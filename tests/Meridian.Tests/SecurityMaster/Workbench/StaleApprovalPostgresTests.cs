using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

[Trait("Category", "Integration")]
public sealed class StaleApprovalPostgresTests(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task ApprovedWorkflow_SameFieldEdit_RestartRefusesStaleEconomicsAndAllowsExplicitWithdrawal()
    {
        await using var ledger = await LedgerPostgresTestDatabase.CreateAsync();
        var receipts = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var impact in new[] { false, true })
                foreach (var transitioned in new[] { false, true })
                    await VerifyAsync(ledger, receipts.FullName, impact, transitioned);
        }
        finally
        {
            receipts.Delete(recursive: true);
        }
    }

    private async Task VerifyAsync(LedgerPostgresTestDatabase ledger, string directory, bool strict, bool transitioned)
    {
        var id = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var effective = start.AddMonths(14);
        var until = start.AddMonths(18);
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var projections = new PostgresSecurityMasterStore(options);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        using var canonical = new SecurityMasterService(events, snapshots, projections, new(events, snapshots), options,
            NullLogger<SecurityMasterService>.Instance, canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options),
            revisionStore: revisions);
        static JsonElement Terms(string coupon) => JsonSerializer.SerializeToElement(new
        {
            termsFormat = "flat",
            schemaVersion = 1,
            assetClassTermsVersion = 2,
            couponOrIndex = coupon,
            tranche = "A-1",
            collateralType = "RMBS",
            originalFace = 1000000,
            maturity = "2035-01-15"
        });
        await canonical.CreateAsync(new(id, "StructuredCredit",
            JsonSerializer.SerializeToElement(new { displayName = "Synthetic pool", currency = "USD" }), Terms("5%"),
            [new(SecurityIdentifierKind.InternalCode, $"POOL-{id:N}", true, start)], start, "vendor", "maker", null, "Initial"));
        await canonical.AmendTermsAsync(new(id, 1, null, Terms("6%"), [], [], until, "vendor", "importer", null, "Repricing"));
        var query = Substitute.For<ISecurityMasterWorkbenchQueryService>();
        query.GetInstrumentPassportAsync(id, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new InstrumentPassportDto(id, null!,
                new SecurityMasterEconomicDefinitionDrillInDto(id, "StructuredCredit", "USD", 2, until, null,
                    null, null, null, null, null, null, null, null, null),
                null!, [], [], [], null!, null!, null!, until));
        var books = Substitute.For<IAffectedLedgerBookResolver>();
        books.ResolveWithEvidenceAsync(Arg.Any<SecurityMasterDownstreamImpactDto>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityAffectedLedgerBooksResult(SecurityImpactCompleteness.Partial, [], "No synthetic books", []));
        var scope = new SecurityMasterImpactScope("synthetic");
        var accessor = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        accessor.GetRequired().Returns(scope);
        SecurityMasterImpactPreviewService Preview() => new(new PostgresSecurityMasterRevisionStore(options),
            new PostgresSecurityMasterStore(options), query, books, Substitute.For<ISecurityMasterCashFlowService>(),
            new FileSecurityMasterImpactPreviewStore(directory), Substitute.For<IFundProfileTenancyRegistry>());

        SecurityMasterWorkbenchCommandService Restart()
        {
            var repository = new PostgresOperationsContinuityStore(ledger.Options, ledger.JournalStore, ledger.StatusDerivation);
            var workflow = new OperationsContinuityWorkflowService(repository, repository, ledger.StatusDerivation);
            var history = new PostgresSecurityMasterEventStore(options);
            var records = new PostgresSecurityMasterRevisionStore(options);
            var store = new PostgresSecurityMasterStore(options);
            var time = new SecurityMasterValidTimeQuery(history);
            // The fixture has no tenant books. Only the dependency lease is substituted.
            var impact = Substitute.For<ISecurityMasterImpactPreviewService>();
            impact.AcquireFinalizationLeaseAsync(Arg.Any<SecurityMasterRevisionRecord>(), scope, Arg.Any<CancellationToken>())
                .Returns(_ => new EmptyLease());
            impact.ValidateAsync(Arg.Any<SecurityMasterRevisionRecord>(), scope, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call => Preview().ValidateAsync(call.ArgAt<SecurityMasterRevisionRecord>(0), scope,
                    call.ArgAt<string>(2), call.ArgAt<bool>(3), call.ArgAt<CancellationToken>(4)));
            return new(history, new PostgresOperatorOverridesStore(options), Substitute.For<ISecurityMasterConflictAuthorityPolicy>(),
                Substitute.For<ISecurityMasterConflictService>(), query, workflow, records,
                Substitute.For<IPeriodAwareRestatementResolver>(), books,
                [new ApprovedFieldEditCanonicalMergeHandler(records, NullLogger<ApprovedFieldEditCanonicalMergeHandler>.Instance,
                    store, canonical, validTime: time)], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
                projectionStore: store, validTime: time, impactPreview: impact, impactScope: accessor);
        }

        var before = Restart();
        var staged = await before.UpdateSecurityFieldAsync(new(id, 2, "assetSpecificTerms.couponOrIndex", "5.5%", effective,
            "maker", "Trustee notice"));
        var revision = staged.RevisionId;
        await revisions.TransitionAsync(revision, SecurityMasterRevisionStateDto.Draft,
            SecurityMasterRevisionStateDto.Submitted, "maker", workflowIdForSubmit: workflowId);
        (await before.GetCorrectionWindowAsync(id, revision)).GovernsUntil.Should().Be(until);
        string? digest = null;
        var rationale = $"Reviewed {SecurityCorrectionWindow.Marker(until)}";
        if (strict)
        {
            var receipt = await Preview().CreateAsync(id, revision, scope, effective);
            digest = receipt.ContentSha256;
            await revisions.BindImpactPreviewAsync(revision, id, SecurityMasterRevisionStateDto.Submitted, digest, 2, default);
            rationale += $" [security-master-impact:{digest}]";
        }
        // Seed the gate's durable decision independently of the workbench transition.
        var gate = OperationsContinuityWorkflow.Start(workflowId, Guid.NewGuid(), "2026-03", null, "synthetic", start);
        gate.SubmitForApproval(new(gate.Version, "maker", "reviewer", "Review", "rp"), [], effective);
        gate.Approve(new(gate.Version, "reviewer", "reviewer", rationale, "rp"), [], effective.AddDays(1));
        await ledger.OperationsStore.SaveAsync(gate);
        var retry = new ApproveSecurityMasterRevisionRequest(id, revision, workflowId, gate.Version, "retry", "retry", "Retry", "rp")
        { AcknowledgedGovernsUntil = until, ImpactReceiptId = digest };
        if (transitioned)
        {
            await Restart().ApproveRevisionAsync(retry);
            (await revisions.GetAsync(revision))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
            (await new PostgresOperatorOverridesStore(options).GetAsync(id))!.ReviewedBy.Should().Be("reviewer");
        }
        await canonical.AmendTermsAsync(new(id, 2, null, Terms("7%"), [], [], until.AddMonths(1), "vendor", "importer", null, "New coupon"));

        var after = Restart();
        if (!transitioned)
        {
            var approve = () => after.ApproveRevisionAsync(retry);
            if (strict)
                await approve.Should().ThrowAsync<SecurityMasterImpactPreviewException>().Where(e => e.Code == "ImpactSecurityChanged");
            else
                await approve.Should().ThrowAsync<StaleFieldProposalException>();
        }
        else
        {
            var publish = () => after.PublishRevisionAsync(new PublishSecurityMasterRevisionRequest(id, revision, "publisher", "reviewer")
            { ImpactReceiptId = digest });
            if (strict)
                await publish.Should().ThrowAsync<SecurityMasterImpactPreviewException>().Where(e => e.Code == "ImpactSecurityChanged");
            else
                await publish.Should().ThrowAsync<StaleFieldProposalException>();
        }
        await after.DiscardRevisionAsync(new(id, revision, "maker", "Superseded coupon"));
        var abandoned = (await revisions.GetAsync(revision))!;
        abandoned.State.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        abandoned.ReviewedImpactReceiptId.Should().Be(digest);
        var overlay = await new PostgresOperatorOverridesStore(options).GetAsync(id);
        overlay?.Values.Should().NotContainKey("assetSpecificTerms.couponOrIndex");
        var saved = (await ledger.OperationsStore.GetAsync(workflowId))!;
        var decision = saved.Approvals.Should().ContainSingle(a => a.Status == OperationsApprovalStateDto.Approved).Which;
        decision.Reviewer.Should().Be("reviewer");
        decision.Rationale.Should().Be(rationale);
        (await events.LoadAsync(id)).Should().HaveCount(3);
        (await projections.GetProjectionAsync(id))!.AssetSpecificTerms.GetProperty("couponOrIndex").GetString().Should().Be("7%");
    }

    private sealed class EmptyLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
