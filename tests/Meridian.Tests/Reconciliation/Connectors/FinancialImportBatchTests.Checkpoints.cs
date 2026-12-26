using System.Text;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private sealed class PagedProvider : IFetchingStatementConnector
    {
        public int FetchCount { get; private set; }
        public bool Complete { get; set; } = true;
        public bool Drift { get; set; }
        public StatementConnectorDescriptor Descriptor { get; } = new("test-pages", "Paged retrieval", [".pages"],
            true, true, false, null);
        public bool CanHandle(StatementSourceDocument document) => document.FileName.EndsWith(".pages", StringComparison.Ordinal);
        public Task<StatementSourceDocument> FetchAsync(StatementFetchRequest request, CancellationToken ct = default)
        {
            request.Since.Should().Be(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
            request.UntilExclusive.Should().Be(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
            request.Datasets.Should().Be(StatementFetchDatasets.Activity);
            var body = Encoding.UTF8.GetBytes($"delivery {++FetchCount}");
            return Task.FromResult(new StatementSourceDocument("remote.pages", body, ExternalAccountId: request.ExternalAccountId));
        }

        public Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default) =>
            Task.FromResult(new StatementParseResult("test-pages", null, [], [], [Fee("F1", -1)], [],
                new(Sha256Digest.Compute(document.Content.Span), [], ","), ActivityCursors: [new("provider-id", null, 2, 1, Complete)])
            {
                ExecutedMappingFingerprint = Sha256Digest.ComputeUtf8(Drift ? "changed" : "original"),
                ReportedStart = June(1),
                ReportedEnd = June(30)
            });
    }

    private StatementFetchSchedule Schedule() => new("delivery", "test-pages", "FUND-A",
        _subject.Scope.FundAccountId!.Value.ToString("D"), _subject.Institution, null,
        StatementToleranceProfile.DefaultProfileId, 24, true, TenantId: "alpha", CompanyId: "finance",
        PeriodStart: June(1), PeriodEnd: June(30), AccountingScope: _subject.Authorization().AccountingScope);

    private static Task<StatementImportCommitResultDto> Fetched(StatementFetchIngestionCommand command, CancellationToken ct)
    {
        var scope = command.AccountingScope;
        return Task.FromResult(new StatementImportCommitResultDto("provider-run", false, 1, [], 0, 0, "", "", "Imported", "Review")
        {
            AccountingScope = new(scope.FundProfileId, scope.LedgerBookId, scope.AccountingPeriodId, scope.AsOfDate),
            OperationsWorkflowId = Guid.NewGuid(),
            StatementReconciliationReportWorkflowId = "provider-workflow"
        });
    }

    [Fact]
    public async Task InterruptedFetchRefetchesIncompletePagesThenReplaysOnlyVerifiedBytesAfterAProcessRestart()
    {
        var store = new FileFinancialImportStore(_root);
        var schedules = new FileStatementFetchScheduleStore(_root);
        var schedule = await schedules.UpsertAsync(Schedule());
        var provider = new PagedProvider { Complete = false };
        var imports = Connectors(provider: provider);
        var checkpoints = new StatementFetchCheckpointService(store, imports);
        StatementFetchScheduleRunner Runner() => new(schedules, imports, _authority,
            checkpoints: new StatementFetchCheckpointService(new FileFinancialImportStore(_root), imports));
        var now = DateTimeOffset.UtcNow;
        (await Runner().RunScheduleAsync(schedule, now)).Should().BeNull();
        var failed = await checkpoints.ProgressAsync(schedule);
        failed!.Status.Should().Be("FetchFailed");
        failed.RetrievedAt.Should().BeNull();
        (await schedules.ListAsync()).Single().LastRunAtUtc.Should().BeNull();

        provider.Complete = true;
        _authority.Ingestion = (_, _) => throw new IOException("token-not-for-retention");
        (await Runner().RunScheduleAsync(schedule, now.AddHours(1))).Should().BeNull();
        var pending = await checkpoints.ProgressAsync(schedule);
        pending!.Status.Should().Be("ImportFailed");
        pending.RetrievedAt.Should().NotBeNull();
        pending.Pages.Should().Be(2);
        pending.ImportedAt.Should().BeNull();
        (await schedules.ListAsync()).Single().LastRunStatus.Should().NotContain("token-not-for-retention");

        _authority.Ingestion = Fetched;
        (await Runner().RunScheduleAsync(schedule, now.AddHours(2)))!.RunId.Should().Be("provider-run");
        provider.FetchCount.Should().Be(2);
        var imported = await checkpoints.ProgressAsync(schedule);
        imported!.Status.Should().Be("Imported");
        imported.RetrievedAt.Should().Be(pending.RetrievedAt);
        imported.ImportedAt.Should().NotBeNull();
        imported.Attempt.Should().Be(3);
        (await checkpoints.ProgressAsync(schedule with { TenantId = "other" })).Should().BeNull();
        (await checkpoints.ProgressAsync(schedule with { MappingProfileId = "other" })).Should().BeNull();
        await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.ReleaseAsync(schedule, imported.Version, "operator", "reason"));

        var batches = new FinancialImportBatchService(store, _authority, _authority, imports, schedules, checkpoints);
        var batch = await batches.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        await Assert.ThrowsAsync<InvalidOperationException>(() => batches.StageScheduleAsync(_subject, batch.BatchId, batch.Version,
            schedule.ScheduleId, pending.Version, null, "operator"));
        var staged = await batches.StageScheduleAsync(_subject, batch.BatchId, batch.Version,
            schedule.ScheduleId, imported.Version, null, "operator");
        var validated = await Validate(batches, staged, [Cash(99, 1)]);
        _authority.Ingestion = null;
        var accepted = await batches.PublishAsync(_subject, validated.BatchId, validated.Version, "manager");
        accepted.Receipt!.RunId.Should().Be("provider-run");
        (await new FinancialImportReader(store).EvaluateAsync(_subject.Scope, "alpha", "finance", default))!.Status.Should().Be("Ready");
    }

    [Fact]
    public async Task CancellationMappingDriftAndStaleReleaseNeverSilentlyChangeTheRetainedSnapshot()
    {
        var store = new FileFinancialImportStore(_root);
        var schedules = new FileStatementFetchScheduleStore(_root);
        var schedule = await schedules.UpsertAsync(Schedule());
        var provider = new PagedProvider();
        var imports = Connectors(provider: provider);
        var checkpoints = new StatementFetchCheckpointService(store, imports);
        var runner = new StatementFetchScheduleRunner(schedules, imports, _authority, checkpoints: checkpoints);
        var now = DateTimeOffset.UtcNow;
        _authority.Ingestion = (_, _) => throw new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.RunScheduleAsync(schedule, now));
        var cancelled = await checkpoints.ProgressAsync(schedule);
        cancelled!.Status.Should().Be("Cancelled");
        cancelled.HasRetainedDocument.Should().BeTrue();
        provider.Drift = true;
        _authority.Ingestion = Fetched;
        (await runner.RunScheduleAsync(schedule, now.AddMinutes(1))).Should().BeNull();
        provider.FetchCount.Should().Be(1);
        var changed = await checkpoints.ProgressAsync(schedule);
        await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.ReleaseAsync(schedule, cancelled.Version, "operator", "Revised export"));
        var released = await checkpoints.ReleaseAsync(schedule, changed!.Version, "operator", "Revised export");
        released.HasRetainedDocument.Should().BeFalse();
        (await runner.RunScheduleAsync(schedule, now.AddMinutes(2)))!.RunId.Should().Be("provider-run");
        provider.FetchCount.Should().Be(2);
    }

    [Fact]
    public async Task OnlyOneWorkerCanReserveAProviderWindowAndBackfillHasIndependentProgress()
    {
        var checkpoints = new StatementFetchCheckpointService(new FileFinancialImportStore(_root), Connectors());
        var schedule = Schedule();
        var first = await checkpoints.ClaimAsync(schedule, false, default);
        await Assert.ThrowsAsync<StatementFetchInProgressException>(() => checkpoints.ClaimAsync(schedule, false, default));
        var backfill = await checkpoints.ClaimAsync(schedule, true, default);
        backfill.Key.Should().NotBe(first.Key);
        await checkpoints.FailedAsync(first, false);
        (await checkpoints.ClaimAsync(schedule, false, default)).Attempt.Should().Be(2);
    }
}
