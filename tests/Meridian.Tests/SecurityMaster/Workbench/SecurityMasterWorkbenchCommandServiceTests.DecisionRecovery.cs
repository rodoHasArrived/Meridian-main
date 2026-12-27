using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Npgsql;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

public sealed partial class SecurityMasterWorkbenchCommandServiceTests
{
    [Trait("Category", "Integration")]
    public sealed class DecisionRecovery(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
    {
        [SecurityMasterDatabaseFact]
        public async Task CommittedMerge_AnotherAmendmentDuringRouting_RecoveryKeepsOriginalEvidence()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var events = new PostgresSecurityMasterEventStore(fixture.Options);
            var outbox = new PostgresSecurityMasterChangeOutbox(fixture.Options);
            var merge = Substitute.For<ISecurityMasterRevisionPublishedHandler, ISecurityMasterCanonicalMergeOutcomeReporter>();
            merge.HandleAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
                .Returns(call => events.AppendAsync(SecurityId, 0,
                    [Amendment(1, call.ArgAt<SecurityMasterRevisionPublishedEvent>(0).RevisionId)], ct));
            ((ISecurityMasterCanonicalMergeOutcomeReporter)merge).TakeOutcome(Arg.Any<Guid>())
                .Returns(new SecurityMasterCanonicalMergeOutcomeDto(SecurityMasterCanonicalMergeOutcomeKind.Merged, "appended", 1));
            var harness = new Harness(0, [merge], eventStore: events, changeOutbox: outbox);
            var revision = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Approved);
            var request = new PublishSecurityMasterRevisionRequest(SecurityId, revision, "ops", "reviewer");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var report = Guid.NewGuid();
            var original = new SecurityMasterRestatementDecision(true, [new(report, Guid.NewGuid(), "Q1", "review", [])])
            {
                GovernedFrom = new(2026, 1, 1),
                GovernedUntil = new(2026, 4, 1)
            };
            var resolutions = 0;
            harness.Restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    if (++resolutions > 1)
                        return new SecurityMasterRestatementDecision(false, []);
                    entered.SetResult();
                    await release.Task.WaitAsync(ct);
                    return original;
                });

            // Fail only the final attachment, leaving the committed merge and pending work visible.
            await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
            await connection.OpenAsync(ct);
            var table = $"{fixture.Options.Schema}.security_master_change_outbox";
            await new NpgsqlCommand($"alter table {table} add constraint simulate_failure check (not (restatement_decision ? 'restatementRequired'))", connection)
                .ExecuteNonQueryAsync(ct);
            var publication = harness.Service.PublishRevisionAsync(request, ct);
            await entered.Task.WaitAsync(ct);
            var other = Guid.NewGuid();
            try
            {
                // The canonical transaction has released its lock. The final field-edit gate
                // now encloses attachment, so this is the last open interval before it.
                await events.AppendAsync(SecurityId, 1, [Amendment(2, other)], ct);
            }
            finally
            {
                release.TrySetResult();
            }

            var failed = () => publication;
            await failed.Should().ThrowAsync<PostgresException>().Where(e => e.ConstraintName == "simulate_failure");
            (await harness.Revisions.GetAsync(revision, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
            await new NpgsqlCommand($"alter table {table} drop constraint simulate_failure", connection).ExecuteNonQueryAsync(ct);
            var pending = await outbox.ListAsync(SecurityId, ct);
            pending[0].RestatementDecisionJson.Should().Contain(revision.ToString()).And.Contain(report.ToString());
            pending[1].RestatementDecisionJson.Should().Contain(other.ToString()).And.NotContain(report.ToString());

            // Completion of the failed attempt is the post-gate barrier. Append again
            // while A is paused before recovery, this time without any revision marker.
            var direct = Amendment(3, Guid.NewGuid()) with { Metadata = JsonSerializer.SerializeToElement(new { }) };
            await events.AppendAsync(SecurityId, 2, [direct], ct);
            var recovered = await harness.Service.PublishRevisionAsync(request, ct);
            resolutions.Should().Be(1);
            await merge.Received(1).HandleAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>());
            recovered.RestatementCandidates.Should().BeEquivalentTo(original.Candidates);
            var history = await events.LoadAsync(SecurityId, ct);
            history.Select(e => SecurityMasterEventPayloads.ApprovedRevisionId(e.Metadata)).Should().Equal(revision, other, null);
            var rows = await outbox.ListAsync(SecurityId, ct);
            rows.Select(r => r.StreamVersion).Should().Equal(history.Select(e => e.StreamVersion));
            rows[1].Should().Be(pending[1]);
            rows[2].RestatementDecisionJson.Should().BeNull();
            var json = rows[0].RestatementDecisionJson!;
            using var evidence = JsonDocument.Parse(json);
            evidence.RootElement.TryGetProperty("candidates", out _).Should().BeFalse("consumers receive only report IDs");
            evidence.RootElement.GetProperty("restatementRequired").GetBoolean().Should().BeTrue();
            evidence.RootElement.GetProperty("revisionId").GetGuid().Should().Be(revision);
            evidence.RootElement.GetProperty("governedFrom").GetString().Should().Be("2026-01-01");
            evidence.RootElement.GetProperty("governedUntil").GetString().Should().Be("2026-04-01");
            evidence.RootElement.GetProperty("candidateReportIds")[0].GetGuid().Should().Be(report);
            (await outbox.RecordRestatementDecisionAsync(SecurityId, 1, json, ct)).Should().BeTrue();
            (await outbox.RecordRestatementDecisionAsync(SecurityId, 2, json, ct)).Should().BeFalse();
            (await outbox.RecordRestatementDecisionAsync(SecurityId, 3, json, ct)).Should().BeFalse();

            var noChange = new Harness(3, [new ReportingHandler(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical, 3)],
                eventStore: events, changeOutbox: outbox);
            var noop = await noChange.SeedRevisionAsync(SecurityMasterRevisionStateDto.Approved);
            await noChange.Service.PublishRevisionAsync(new(SecurityId, noop, "ops", "reviewer"), ct);
            (await outbox.ListAsync(SecurityId, ct)).Should().Equal(rows);
        }

        private static SecurityMasterEventEnvelope Amendment(long version, Guid revision)
            => Change(version, revision) with { Payload = JsonSerializer.SerializeToElement(new { }) };
    }
}
