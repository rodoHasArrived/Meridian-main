using FluentAssertions;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Reporting;

public sealed partial class ReportingSecureDistributionTests
{
    [Theory]
    [InlineData("reclaimed")]
    [InlineData("release-revoked")]
    [InlineData("grant-revoked")]
    [InlineData("during-verification")]
    [InlineData("grant-expired")]
    public async Task Dispatch_RechecksAuthorityAfterPendingGrantWrite(string interruption)
    {
        var clock = new MutableTimeProvider(FixedNow);
        var store = new InMemoryDeliveryStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grants = new InMemoryAccessGrantStore
        {
            AfterGrantCreated = () =>
            {
                entered.SetResult();
                return resume.Task;
            }
        };
        var service = new ReportingAccessGrantService(grants, clock);
        var relay = new RecordingRelayClient(new ReportingHttpRelayResult(
            true, false, "ACCEPTED", ProviderMessageId: "relay-1"));
        var transport = new HttpRelayReportingDeliveryTransport(relay, service, CreateCredentialDeriver(), clock);
        var release = new RevocableRelease();
        var dispatcher = CreateDispatcher(store, [transport], clock, release);
        var queued = await dispatcher.QueueAsync(BuildQueueRequest("http-relay",
            access: new ReportingDeliveryAccessPolicy(
                "investor-42", "https://reports.example.test/portal/reporting/access",
                interruption == "grant-expired" ? TimeSpan.FromSeconds(2) : TimeSpan.FromHours(1),
                ArtifactIds: ["statement.pdf"])));

        var pending = dispatcher.DispatchDueAsync("first");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            relay.Messages.Should().BeEmpty();
            switch (interruption)
            {
                case "reclaimed":
                    clock.Advance(TimeSpan.FromMinutes(1));
                    var next = CreateDispatcher(store, [transport], clock, release);
                    var sent = (await next.DispatchDueAsync("second")).Single();
                    sent.JobId.Should().Be(queued.JobId);
                    sent.State.Should().Be(ReportingDeliveryState.Sent);
                    break;
                case "grant-expired":
                    clock.Advance(TimeSpan.FromSeconds(2));
                    break;
                case "grant-revoked":
                    (await service.RevokeAsync(grants.Records.Single().GrantId, queued.TenantId, "controller", "withdrawn"))
                        .Should().BeTrue();
                    break;
                case "during-verification":
                    release.BeforeReturning = () => service.RevokeAsync(
                        grants.Records.Single().GrantId, queued.TenantId, "controller", "withdrawn");
                    break;
                case "release-revoked":
                    release.Revoked = true;
                    break;
            }
        }
        finally
        {
            resume.TrySetResult();
        }

        var outcome = await pending;
        var retained = (await store.GetAsync(queued.JobId))!;
        retained.ReleaseAuthorization.Should().BeEquivalentTo(queued.ReleaseAuthorization);
        retained.Receipts.Should().ContainSingle();
        retained.AttemptCount.Should().Be(1);
        var grant = grants.Records.Should().ContainSingle().Subject;
        grant.UseCount.Should().Be(0);
        if (interruption == "reclaimed")
        {
            outcome.Should().BeEmpty();
            retained.State.Should().Be(ReportingDeliveryState.Sent);
            grant.RevokedAtUtc.Should().BeNull();
            relay.Messages.Should().ContainSingle();
        }
        else
        {
            outcome.Should().ContainSingle();
            retained.State.Should().Be(ReportingDeliveryState.Failed);
            relay.Messages.Should().BeEmpty();
            if (interruption == "during-verification")
            {
                retained.LastErrorCode.Should().Be("RELEASE_ACCESS_GRANT_INACTIVE");
                grant.RevokedAtUtc.Should().NotBeNull();
            }
            if (interruption == "release-revoked")
            {
                retained.LastErrorCode.Should().Be("RELEASE_REVOKED");
                grant.RevokedAtUtc.Should().NotBeNull();
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task RelayFailure_OnlyTheVersionWinnerCanRevokeTheGrant(bool reclaimed, bool throws)
    {
        var clock = new MutableTimeProvider(FixedNow);
        var store = new InMemoryDeliveryStore();
        var grants = new InMemoryAccessGrantStore();
        var relay = new DelayedRejection(throws);
        var transport = new HttpRelayReportingDeliveryTransport(
            relay, new ReportingAccessGrantService(grants, clock), CreateCredentialDeriver(), clock);
        var first = CreateDispatcher(store, [transport], clock);
        var queued = await first.QueueAsync(BuildQueueRequest("http-relay",
            access: new ReportingDeliveryAccessPolicy(
                "investor-42", "https://reports.example.test/portal/reporting/access",
                TimeSpan.FromHours(1), ArtifactIds: ["statement.pdf"])));
        var pending = first.DispatchDueAsync("first");
        try
        {
            await relay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (reclaimed)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                var next = CreateDispatcher(store, [transport], clock);
                var winner = (await next.DispatchDueAsync("second")).Single();
                winner.State.Should().Be(ReportingDeliveryState.Sent);
                relay.Keys.Should().HaveCount(2);
                relay.Keys.Distinct().Should().ContainSingle();
            }
        }
        finally
        {
            relay.Resume.TrySetResult();
        }

        var outcome = await pending;
        var retained = (await store.GetAsync(queued.JobId))!;
        var grant = grants.Records.Should().ContainSingle().Subject;
        retained.AccessGrantId.Should().Be(grant.GrantId);
        retained.Receipts.Should().ContainSingle();
        retained.AttemptCount.Should().Be(1);
        if (reclaimed)
        {
            outcome.Should().BeEmpty();
            retained.State.Should().Be(ReportingDeliveryState.Sent);
            retained.ProviderMessageId.Should().Be("accepted-by-second");
            grant.RevokedAtUtc.Should().BeNull();
        }
        else
        {
            outcome.Should().ContainSingle();
            retained.State.Should().Be(ReportingDeliveryState.Failed);
            grant.RevokedAtUtc.Should().NotBeNull();
        }
    }

    private sealed class DelayedRejection(bool throws) : IReportingHttpRelayClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Keys { get; } = [];

        public async Task<ReportingHttpRelayResult> SendAsync(
            ReportingHttpRelayMessage message, CancellationToken ct = default)
        {
            Keys.Add(message.IdempotencyKey);
            if (Keys.Count > 1)
                return new ReportingHttpRelayResult(true, false, "ACCEPTED", "accepted-by-second");

            Entered.SetResult();
            await Resume.Task.WaitAsync(ct);
            if (throws)
                throw new InvalidOperationException("Relay rejected the message.");
            return new ReportingHttpRelayResult(false, false, "HTTP_400");
        }
    }

    private sealed class RevocableRelease : IReportingReleaseAuthorizationVerifier
    {
        public bool Revoked { get; set; }

        public Func<Task>? BeforeReturning { get; set; }

        public async Task<ReportingReleaseAuthorizationResult> VerifyAsync(
            ReportingDeliveryReleaseAuthorization authorization, CancellationToken ct = default)
        {
            if (BeforeReturning is not null)
                await BeforeReturning();
            return new ReportingReleaseAuthorizationResult(!Revoked, Revoked ? "REVOKED" : "VERIFIED");
        }
    }
}
