using FluentAssertions;
using Meridian.Reporting;
using Meridian.Storage.Reporting;
using Meridian.Tests.Ui;
using Npgsql;
using NSubstitute;

namespace Meridian.Tests.Storage.Reporting;

public sealed partial class ReportingGovernanceRepositoryTests
{
    [ReportingDatabaseFact]
    public async Task FinancialRestatement_RegisterSurvivesRestartBlocksReleaseAndPreservesSuccessivePublications()
    {
        var probe = new PostgresReportingDeploymentProbe(_database.Options).Probe();
        probe.HasTable("reporting_financial_impact_revisions").Should().BeTrue();
        probe.HasTrigger("trg_reporting_financial_impact_guard").Should().BeTrue();
        var evidence = await ReportLedgerAmountProvenanceTests.CreateCorrectionEvidenceAsync("combined");
        var before = evidence.Before;
        var scope = before.OperationalScope!;
        var scenario = new GovernanceScenario(scope.TenantId,
            new(before.RunId, $"series-{Guid.NewGuid():N}", before.TemplateId, "1", scope,
                before.ImmutableAccessScope!, before.CertifiedSnapshot!),
            Authority("creator", scope), Authority("approver", scope), Authority("releaser", scope), Authority("independent", scope));
        var service = NewService(_database.Repository);
        var original = await CreateReleasedRunAsync(service, scenario);
        var simulation = evidence.Preview;
        var first = await Register(service, original, simulation, scenario.Creator);
        var replay = await Register(service, original, simulation, scenario.Creator);
        replay.Should().BeEquivalentTo(first);
        var restarted = new ReportingGovernanceService(new PostgresReportingGovernanceRepository(_database.Options),
            correctionProofs: evidence.Proofs);
        var next = await ApprovedReplacement(restarted, original, scenario, 'f', evidence.After);
        Func<Task> release = () => ReleaseReplacement(restarted, next, scenario);
        await release.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*unresolved*");
        (await LoadRunAsync(_database.Repository, scenario.TenantId, next.RunId))!.Release.Should().BeNull();
        var confirmed = await Decide(restarted, first, "Confirm", simulation, scenario.Creator);
        var remediating = await Decide(restarted, confirmed, "Remediate", simulation, scenario.Creator);
        Func<Task> noProof = () => Decide(service, remediating, "SubmitReview", simulation, scenario.Creator, next.RunId);
        await noProof.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*posted correction*");
        var review = await Decide(restarted, remediating, "SubmitReview", simulation, scenario.Creator, next.RunId);
        review.CorrectionProof!.PostedJournalIds.Should().BeEquivalentTo(evidence.Adjustments);
        review.EvidenceReference.Should().Be(review.CorrectionProof.ComputeHash());
        (await restarted.ReadImpactsAsync(next.RunId, scenario.Creator)).Actions.Single().Decisions.Should().NotContain("Complete");
        (await restarted.ReadImpactsAsync(next.RunId, scenario.RestatementApprover)).Actions.Single().Decisions.Should().Contain("Complete");
        Func<Task> selfReview = () => Decide(restarted, review, "Complete", simulation, scenario.Creator);
        await selfReview.Should().ThrowAsync<ReportingGovernanceAuthorizationException>();
        await release.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*unresolved*");
        evidence.Runs.GetManifest(scope.TenantId, next.RunId).Returns(before);
        Func<Task> changed = () => Decide(restarted, review, "Complete", simulation, scenario.RestatementApprover);
        await changed.Should().ThrowAsync<ReportingGovernanceException>();
        evidence.Runs.GetManifest(scope.TenantId, next.RunId).Returns(evidence.After);
        var completed = await Decide(restarted, review, "Complete", simulation, scenario.RestatementApprover);
        completed.Status.Should().Be("Completed");
        evidence.Runs.GetManifest(scope.TenantId, next.RunId).Returns((ReportingOutputManifest?)null);
        await release.Should().ThrowAsync<ReportingGovernanceException>();
        (await LoadRunAsync(_database.Repository, scenario.TenantId, next.RunId))!.Release.Should().BeNull();
        evidence.Runs.GetManifest(scope.TenantId, next.RunId).Returns(evidence.After);
        var published = await ReleaseReplacement(restarted, next, scenario);
        var later = await ApprovedReplacement(restarted, published, scenario, '2');
        var latest = await ReleaseReplacement(restarted, later, scenario);
        latest.Revision.Should().Be(3);
        latest.RestatementOfRunId.Should().Be(published.RunId);
        var releases = await ListSeriesAsync(_database.Repository, scenario.TenantId, original.SeriesId);
        releases.OrderBy(row => row.Revision).Select(row => row.Release!.ManifestId)
            .Should().Equal(original.Release!.ManifestId, published.Release!.ManifestId, latest.Release!.ManifestId);
        var register = await service.ReadImpactsAsync(latest.RunId, scenario.Approver);
        register.Actions.Should().BeEmpty();
        var history = register.History;
        history.Select(item => item.Status).Should().Equal("Potential", "Confirmed", "Remediation", "Review", "Completed");
        history[0].Publication.Artifacts.Should().BeEquivalentTo(original.Release.Artifacts);
        history[^1].ReplacementRunId.Should().Be(next.RunId);
        history[^1].PreviousHash.Should().Be(history[^2].RevisionHash);
        history.Should().OnlyContain(item => item.RevisionHash == item.ComputeHash());
        Func<Task> stale = () => Decide(service, completed, "Reassess", simulation, scenario.Creator);
        await stale.Should().ThrowAsync<ReportingGovernanceConcurrencyException>();
    }

    [ReportingDatabaseFact]
    public async Task FinancialRestatement_MissingScopePolicyCannotHideUnresolvedReviewsAfterRestore()
    {
        var scenario = NewScenario();
        var service = NewService(_database.Repository);
        var original = await CreateReleasedRunAsync(service, scenario);
        await Register(service, original, Correction(original, scenario.Creator), scenario.Creator);
        var next = await ApprovedReplacement(service, original, scenario, 'f');
        await using var connection = new NpgsqlConnection(_database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var damage = new NpgsqlCommand($"""
            drop policy reporting_financial_impact_revisions_scope
                on "{_database.Options.Schema}".reporting_financial_impact_revisions
            """, connection);
        await damage.ExecuteNonQueryAsync();

        new PostgresReportingDeploymentProbe(_database.Options).Probe()
            .HasTable("reporting_financial_impact_revisions").Should().BeFalse();
        Func<Task> release = () => ReleaseReplacement(service, next, scenario);
        await release.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*scope policy*");
        (await LoadRunAsync(_database.Repository, scenario.TenantId, next.RunId))!.Release.Should().BeNull();
    }

    [ReportingDatabaseFact]
    public async Task FinancialRestatement_ConcurrentDecisionsRejectStaleOrCrossTenantWritersAndProtectHistory()
    {
        var scenario = NewScenario();
        var service = NewService(_database.Repository);
        var original = await CreateReleasedRunAsync(service, scenario);
        var preview = Correction(original, scenario.Creator);
        var first = await Register(service, original, preview, scenario.Creator);
        var writes = await Task.WhenAll(Write(scenario.Creator), Write(Authority("other", original.Scope)));
        writes.Should().BeEquivalentTo([true, false]);
        (await service.ReadImpactsAsync(original.RunId, scenario.Approver)).History.Should().HaveCount(2);
        await FinancialDependencyIndexTests.AssertDatabaseScopeAsync(_database.Options, scenario.TenantId, null, original.SeriesId);
        Func<Task> foreign = async () => await service.ReadImpactsAsync(original.RunId,
            scenario.Creator with { TenantId = "another-tenant" });
        await foreign.Should().ThrowAsync<ReportingGovernanceNotFoundException>();
        Func<Task> denied = () => Decide(service, first, "Confirm", preview, scenario.Creator with { Permissions = [] });
        await denied.Should().ThrowAsync<ReportingGovernanceAuthorizationException>();

        await using var connection = new NpgsqlConnection(_database.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[] { "delete from", "truncate table" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"{sql} \"{_database.Options.Schema}\".reporting_financial_impact_revisions";
            Func<Task> mutation = () => command.ExecuteNonQueryAsync();
            (await mutation.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55000");
        }

        async Task<bool> Write(ReportingAuthorityScope actor)
        {
            try
            {
                await Decide(service, first, "Confirm", preview, actor);
                return true;
            }
            catch (ReportingGovernanceConcurrencyException)
            {
                return false;
            }
        }
    }

    [ReportingDatabaseFact]
    public async Task FinancialRestatement_MaterialityRequiresCompleteCurrentPolicyAndIndependentReview()
    {
        var scenario = NewScenario();
        var provider = new ImpactTestPolicy();
        var service = new ReportingGovernanceService(_database.Repository, impactPolicies: provider);
        var original = await CreateReleasedRunAsync(service, scenario);
        var preview = Correction(original, scenario.Creator);
        var first = await Register(service, original, preview, scenario.Creator);
        Func<Task> submit = () => Decide(service, first, "SubmitDisposition", preview, scenario.Creator);
        await submit.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*materiality policy*");
        provider.Current = new("nav-policy", "1", original.Scope, original.TemplateId, original.TemplateVersion, "USD",
            [new("NAV", "Book net assets", 0.99m)]);
        await submit.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*threshold*");
        provider.Current = provider.Current with { Metrics = [new("NAV", "Book net assets", 1m, 1m)] };
        Func<Task> stale = () => Decide(service, first, "SubmitDisposition", preview with { Status = "Stale" }, scenario.Creator);
        await stale.Should().ThrowAsync<ReportingGovernanceException>();
        var submitted = await Decide(service, first, "SubmitDisposition", preview, scenario.Creator);
        provider.Current = provider.Current with { Version = "2" };
        Func<Task> changed = () => Decide(service, submitted, "Document", preview, scenario.RestatementApprover);
        await changed.Should().ThrowAsync<ReportingGovernanceConcurrencyException>();
        provider.Current = provider.Current with { Version = "1" };
        var documented = await Decide(service, submitted, "Document", preview, scenario.RestatementApprover);
        documented.Status.Should().Be("Documented");
        documented.Materiality!.Outcome.Should().Be("WithinTolerance");
        var replacement = await ApprovedReplacement(service, original, scenario, 'f');
        provider.Current = provider.Current with { Version = "3" };
        Func<Task> release = () => ReleaseReplacement(service, replacement, scenario);
        await release.Should().ThrowAsync<ReportingGovernanceException>().WithMessage("*stale*");
        var reassess = await Decide(service, documented, "Reassess", preview, scenario.Creator);
        reassess.Status.Should().Be("Potential");
        reassess.Materiality.Should().BeNull();
    }

    private static FinancialCorrectionSimulationDto Correction(GovernedReportingRun run, ReportingAuthorityScope creator) =>
        new(new string('a', 64), "financial-correction/v1", DateTimeOffset.UtcNow, creator.ActorId,
            new(run.RunId, Guid.NewGuid(), "ReplaceAmount", 101m, "Updated dividend"), "USD", run.Scope.PeriodId,
            run.Snapshot.SnapshotHash, new string('b', 64), new(run.Snapshot.SourceCheckpointHash, 1, "HardClosed"),
            "Current", new([], [new("NAV", "Book net assets", "retained", "Exact", 100m, 101m)], [], []));

    private static async Task<FinancialImpactRevisionDto> Register(ReportingGovernanceService service,
        GovernedReportingRun run, FinancialCorrectionSimulationDto preview, ReportingAuthorityScope maker) =>
        (await service.OpenImpactsAsync(new(preview.SimulationId, "correction-id", maker.ActorId, "Review the publication."),
            preview, [new(run.RunId, run.Snapshot.SnapshotHash, run.Release!.ManifestHash)], maker)).History.Single();

    private static Task<FinancialImpactRevisionDto> Decide(ReportingGovernanceService service, FinancialImpactRevisionDto item,
        string action, FinancialCorrectionSimulationDto preview, ReportingAuthorityScope actor, string? replacement = null) =>
        service.DecideImpactAsync(new(item.Publication.RunId, item.ImpactId, item.Version, action,
            $"Decision {action} from retained support", replacement, preview.SimulationId), preview, actor).AsTask();

    private static async Task<GovernedReportingRun> ApprovedReplacement(ReportingGovernanceService service,
        GovernedReportingRun predecessor, GovernanceScenario scenario, char snapshot, ReportingOutputManifest? replacement = null)
    {
        var request = await service.RequestRestatementAsync(new(predecessor.RunId, predecessor.Version,
            "Dividend correction", [new("nav", "100", "101", ["statement"])]), scenario.Creator);
        var result = await service.ApproveRestatementAsync(new(request.RequestId, request.Version,
            replacement?.CertifiedSnapshot ?? predecessor.Snapshot with
            {
                SnapshotId = $"replacement-{Guid.NewGuid():N}",
                SnapshotHash = new(snapshot, 64),
                CapturedAtUtc = DateTimeOffset.UtcNow
            }, replacement?.RunId ?? $"replacement-{Guid.NewGuid():N}", request.ChangedLines), scenario.RestatementApprover);
        var run = result.DraftRun;
        run = await service.BeginExecutionAsync(run.RunId, run.Version, scenario.Creator);
        run = await service.CompleteExecutionAsync(run.RunId, run.Version, scenario.Creator);
        var receipt = new ReportingReadinessReceipt($"ready-{Guid.NewGuid():N}", "", run.RunId, scenario.TenantId,
            run.Scope.OrganizationId, run.Scope.CompanyId, run.Snapshot.SnapshotId, run.Snapshot.SnapshotHash, DateTimeOffset.UtcNow,
            [new ReportingReadinessCheck("ledger-reconciled", true, ["statement"])]);
        receipt = receipt with { ReceiptHash = ReportingGovernanceCanonicalValidation.ComputeReadinessReceiptHash(receipt) };
        run = await service.ValidateAsync(run.RunId, run.Version, receipt, scenario.Creator);
        run = await service.SubmitAsync(run.RunId, run.Version, scenario.Creator);
        return await service.ApproveAsync(run.RunId, run.Version, "Independently checked", scenario.Approver);
    }

    private static Task<GovernedReportingRun> ReleaseReplacement(ReportingGovernanceService service,
        GovernedReportingRun run, GovernanceScenario scenario) =>
        service.ReleaseAsync(run.RunId, run.Version, new($"manifest-{Guid.NewGuid():N}", new string('8', 64),
            [new("artifact-1", new string('c', 64), 128)], ["corrected-population"]), scenario.Releaser).AsTask();

    private sealed class ImpactTestPolicy : IReportingReviewMaterialityPolicyProvider
    {
        public ReportingReviewMaterialityPolicy? Current { get; set; }
        public ValueTask<ReportingReviewMaterialityPolicy?> ResolveAsync(ReportingOperationalScope scope,
            string templateId, string templateVersion, string currency, CancellationToken ct = default)
            => ValueTask.FromResult(Current);
    }
}
