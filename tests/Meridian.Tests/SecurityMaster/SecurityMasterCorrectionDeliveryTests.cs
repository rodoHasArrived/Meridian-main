using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityMasterCorrectionDeliveryTests
{
    [Fact]
    public async Task RetriesKeepOneOpenHoldAndOnlyTheMatchingReplayClosesIt()
    {
        var store = new InMemorySecurityMasterHeldAmendmentStore();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var request = new AmendSecurityTermsRequest(id, 3,
            JsonSerializer.SerializeToElement(new { currency = "USD", countryOfRisk = "US" }),
            null, [], [], now, "feed", "analyst", null, "vendor refresh");
        SecurityMasterHeldAmendment Hold(AmendSecurityTermsRequest edit) => new(
            Guid.NewGuid(), id, edit.SourceSystem, SecurityMasterHeldAmendmentJson.Serialize(edit),
            ["countryOfRisk"], [], edit.ExpectedVersion, now, SecurityMasterHeldAmendmentStatus.Held);
        var first = Hold(request);
        var retry = Hold(request with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { countryOfRisk = "US", currency = "USD" })
        });
        (await store.AddAsync(first)).Should().Be(first.HeldAmendmentId);
        (await store.AddAsync(retry)).Should().Be(first.HeldAmendmentId);
        var later = await store.AddAsync(Hold(request with { ExpectedVersion = 4 }));
        var other = await store.AddAsync(Hold(request with { SourceSystem = "other feed" }));
        var different = await store.AddAsync(Hold(request with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { currency = "USD", countryOfRisk = "GB" })
        }));

        await store.CloseReplayedAsync(request);
        await store.CloseReplayedAsync(request);
        var replayed = await store.GetAsync(first.HeldAmendmentId);
        replayed!.Status.Should().Be(SecurityMasterHeldAmendmentStatus.Replayed);
        replayed.ClosedBy.Should().Be("analyst");
        replayed.ClosedAt.Should().NotBeNull();
        (await store.CloseAsync(first.HeldAmendmentId, SecurityMasterHeldAmendmentStatus.Discarded, "other")).Should().BeFalse();
        (await store.ListAsync(id, SecurityMasterHeldAmendmentStatus.Held))
            .Select(row => row.HeldAmendmentId).Should().BeEquivalentTo(new[] { later, other, different });
        (await store.AddAsync(retry)).Should().Be(retry.HeldAmendmentId);
    }

    [Fact]
    public async Task WorkerLeavesAFailedChangeUnacknowledgedAndPreservesAReviewedCaseAcrossRedelivery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var delivery = Substitute.For<ISecurityMasterChangeDelivery>();
        var cases = new InMemorySecurityMasterExceptionCaseStore();
        var now = DateTimeOffset.UtcNow;
        var changeId = Guid.NewGuid();
        var security = Guid.NewGuid();
        var good = new SecurityMasterChangeRecord(changeId, security, 3, "TermsAmended", "source", now,
            JsonSerializer.Serialize(new { changeId, restatementRequired = true }), null);
        var damaged = good with { ChangeId = Guid.NewGuid(), StreamVersion = 2, RestatementDecisionJson = "{}" };
        delivery.ClaimAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SecurityMasterChangeRecord>)[damaged, good]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecurityMasterChangeOutbox>(delivery);
        services.AddSingleton<ISecurityMasterExceptionCaseStore>(cases);
        services.AddSingleton(Substitute.For<ISecurityMasterEventStore>());
        services.AddSingleton(Substitute.For<ILedgerJournalStore>());
        services.AddSingleton(Substitute.For<IPeriodAwareRestatementResolver>());
        await using var provider = services.BuildServiceProvider();
        async Task RunOnceAsync()
        {
            var processed = new TaskCompletionSource<Guid[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            delivery.MarkProcessedAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var ids = call.Arg<IReadOnlyCollection<Guid>>().ToArray();
                    processed.TrySetResult(ids);
                    return ids.Length;
                });
            using var worker = new SecurityMasterChangeWorker(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<SecurityMasterChangeWorker>.Instance);
            await worker.StartAsync(ct);
            try
            {
                (await processed.Task.WaitAsync(ct)).Should().Equal(changeId);
            }
            finally
            {
                await worker.StopAsync(ct);
            }
        }

        await RunOnceAsync();
        var review = (await cases.FindEventsAsync(security, SecurityMasterChangeDispatcher.Category, [changeId], ct))
            .Should().ContainSingle().Which;
        review.Status.Should().Be(SecurityMasterExceptionCaseStatus.Open);
        await FluentActions.Invoking(() => cases.ReviewRestatementAsync(review.CaseId, "reviewer", " ", ct))
            .Should().ThrowAsync<ArgumentException>();
        (await cases.ReviewRestatementAsync(review.CaseId, "reviewer", "Reviewed period", ct)).Should().BeTrue();
        await RunOnceAsync();
        (await cases.ReviewRestatementAsync(review.CaseId, "other", "Overwrite", ct)).Should().BeFalse();
        var closed = (await cases.ListAsync(null, ct)).Should().ContainSingle().Which;
        closed.CaseId.Should().Be(review.CaseId);
        closed.Status.Should().Be(SecurityMasterExceptionCaseStatus.Closed);
        closed.ClosedReason.Should().Contain("reviewer").And.Contain("Reviewed period");
        await delivery.DidNotReceive().MarkProcessedAsync(Arg.Any<string>(),
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(damaged.ChangeId)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WorkerWithoutALedgerLeavesEveryChangeAvailableForAnotherHost()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var delivery = Substitute.For<ISecurityMasterChangeDelivery>();
        var services = new ServiceCollection();
        services.AddSingleton<ISecurityMasterChangeOutbox>(delivery);
        await using var provider = services.BuildServiceProvider();
        using var worker = new SecurityMasterChangeWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityMasterChangeWorker>.Instance);
        await worker.StartAsync(timeout.Token);
        await worker.ExecuteTask!.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        await delivery.DidNotReceive().ClaimAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }
}
