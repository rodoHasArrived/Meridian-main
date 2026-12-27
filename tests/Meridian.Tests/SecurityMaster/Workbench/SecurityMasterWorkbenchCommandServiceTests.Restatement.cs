using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

public sealed partial class SecurityMasterWorkbenchCommandServiceTests
{
    [Fact]
    public async Task Publish_LaterAmendmentWhileRoutingIsDelayed_AttachesOnlyToMergedVersion()
    {
        var handler = new ReportingHandler(SecurityMasterCanonicalMergeOutcomeKind.Merged, 2);
        var stream = Substitute.For<ISecurityMasterEventStore>();
        var outbox = Substitute.For<ISecurityMasterChangeOutbox>();
        var requester = new Harness(1, [handler], eventStore: stream, changeOutbox: outbox);
        var revision = await requester.SeedRevisionAsync(SecurityMasterRevisionStateDto.Approved);
        var history = new List<SecurityMasterEventEnvelope> { Change(1, Guid.NewGuid()) };
        stream.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(_ => history.ToArray());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SecurityMasterRestatementDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        requester.Restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            history.Add(Change(2, revision));
            entered.SetResult();
            return release.Task;
        });
        outbox.RecordRestatementDecisionAsync(SecurityId, 2, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var reportId = Guid.NewGuid();
        var publish = requester.Service.PublishRevisionAsync(new(SecurityId, revision, "ops", "reviewer"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        history.Add(Change(3, Guid.NewGuid()));
        release.SetResult(new(true, [new(reportId, Guid.NewGuid(), "Q1", "review", [])])
        {
            GovernedFrom = new DateOnly(2026, 1, 1),
            GovernedUntil = new DateOnly(2026, 4, 1)
        });

        var result = await publish;

        result.RestatementRequired.Should().BeTrue();
        await outbox.Received(1).RecordRestatementDecisionAsync(SecurityId, 2,
            Arg.Is<string>(s => s.Contains(revision.ToString()) && s.Contains(reportId.ToString()) && s.Contains("2026-04-01")),
            Arg.Any<CancellationToken>());
        await outbox.DidNotReceive().RecordRestatementDecisionAsync(SecurityId, 3, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Publish_FailedDecisionWrite_StaysApprovedAndRetryFindsItsOriginalMerge()
    {
        var handler = new ReportingHandler(SecurityMasterCanonicalMergeOutcomeKind.Merged, 2);
        var stream = Substitute.For<ISecurityMasterEventStore>();
        var outbox = Substitute.For<ISecurityMasterChangeOutbox>();
        var harness = new Harness(1, [handler], eventStore: stream, changeOutbox: outbox);
        var revision = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Approved);
        var request = new PublishSecurityMasterRevisionRequest(SecurityId, revision, "ops", "reviewer");
        stream.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns([Change(1, Guid.NewGuid())]);
        outbox.RecordRestatementDecisionAsync(SecurityId, 2, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false, true);

        var first = () => harness.Service.PublishRevisionAsync(request);
        await first.Should().ThrowAsync<InvalidOperationException>().WithMessage("*version 2*");
        (await harness.Revisions.GetAsync(revision))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);

        handler.Outcome = new(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical, "retry", 3);
        stream.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns([Change(2, revision), Change(3, Guid.NewGuid())]);
        await harness.Service.PublishRevisionAsync(request);

        await outbox.Received(2).RecordRestatementDecisionAsync(SecurityId, 2, Arg.Any<string>(), Arg.Any<CancellationToken>());
        (await harness.Revisions.GetAsync(revision))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
    }

    [Theory]
    [InlineData(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical)]
    [InlineData(SecurityMasterCanonicalMergeOutcomeKind.NotApplicable)]
    [InlineData(SecurityMasterCanonicalMergeOutcomeKind.OverlayOnly)]
    public async Task Publish_NoOwnedEvent_LeavesAnotherRevisionsDecisionAlone(SecurityMasterCanonicalMergeOutcomeKind outcome)
    {
        var stream = Substitute.For<ISecurityMasterEventStore>();
        stream.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns([Change(2, Guid.NewGuid())]);
        var outbox = Substitute.For<ISecurityMasterChangeOutbox>();
        var harness = new Harness(2, [new ReportingHandler(outcome, 2)], eventStore: stream, changeOutbox: outbox);
        var revision = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Approved);

        await harness.Service.PublishRevisionAsync(new(SecurityId, revision, "ops", "reviewer"));

        await outbox.DidNotReceiveWithAnyArgs().RecordRestatementDecisionAsync(default, default, default!);
    }

    private static SecurityMasterEventEnvelope Change(long version, Guid revision)
        => new(null, SecurityId, version, "TermsAmended", DateTimeOffset.UtcNow, "ops", null, null, default,
            JsonSerializer.SerializeToElement(new { approvedRevisionId = revision }));

    private sealed class ReportingHandler(SecurityMasterCanonicalMergeOutcomeKind kind, long version)
        : ISecurityMasterRevisionPublishedHandler, ISecurityMasterCanonicalMergeOutcomeReporter
    {
        public SecurityMasterCanonicalMergeOutcomeDto Outcome { get; set; } = new(kind, "canonical", version);
        public int Order => 1;
        public Task HandleAsync(SecurityMasterRevisionPublishedEvent evt, CancellationToken ct = default) => Task.CompletedTask;
        public SecurityMasterCanonicalMergeOutcomeDto? TakeOutcome(Guid revisionId) => Outcome;
    }
}
