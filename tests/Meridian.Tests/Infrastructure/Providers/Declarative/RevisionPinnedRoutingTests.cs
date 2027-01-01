using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.Infrastructure.Adapters.Synthetic;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using NSubstitute;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

[Trait("Category", "Unit")]
public sealed class RevisionPinnedRoutingTests
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 6);
    private static readonly HistoricalSourceRequirement Request = new("AAPL", From, To, HistoricalPriceBasis.Raw, "USD");
    private static readonly Func<string, string> Definition = Definitions(("acme.json", AcmeDefinition));

    [Fact]
    public async Task CatalogToDurableJob_ChangedPrimaryIsNeverCalled_OnlyTheApprovedBackupServes()
    {
        var handler = StubHandler.Json(GoodPage);
        var primary = Instance("acme-one", "first", priority: 1);
        var backup = Instance("acme-two", "second", priority: 2);
        using var runtime = Runtime(handler, ("first", "first-value"), ("second", "second-value"));
        var catalog = new DeclarativeConnectorCatalogService(runtime, readDefinition: Definition);
        var decision = catalog.Resolve(Request, [primary, backup]).Decision;
        decision.EligibleInOrder.Should().Equal("acme-one", "acme-two");
        var pins = decision.Evaluations.Select(e => $"{e.SourceId}@{e.InstanceRevision}").ToArray();
        var policy = new HistoricalSourcePolicy { PriceBasis = "raw", Currency = "USD", PinnedSources = pins };
        var schedule = new BackfillSchedule { Name = "reviewed", Symbols = ["AAPL"], SourcePolicy = policy };
        var restored = JsonSerializer.Deserialize<BackfillJob>(JsonSerializer.Serialize(schedule.CreateJob(From, To)))!;
        restored.Options.SourcePolicy!.Describe().Should().Be(policy.Describe());

        using var restarted = Runtime(handler, ("first", "first-value"), ("second", "second-value"));
        var report = restarted.Discover([primary with { Environment = "sandbox" }, backup], Definition);
        using var changed = restarted.Activate(report.Instances.Single(d => d.Provenance.InstanceId == primary.InstanceId), out _)!;
        using var stable = restarted.Activate(report.Instances.Single(d => d.Provenance.InstanceId == backup.InstanceId), out _)!;
        var gate = new SourcePolicyHistoricalDataProvider("composite", [changed, stable, new SyntheticHistoricalDataProvider()],
            restored.Options.SourcePolicy!);
        HistoricalSourceReadResult? read = null;
        gate.Resolved += result => read = result;
        var acquisition = await gate.AcquireDailyBarsAsync("AAPL", From, To);

        read!.Decision.EligibleInOrder.Should().Equal("acme-two");
        read.Decision.Evaluations.Single(e => e.SourceId == "acme-one").Findings.Should()
            .Contain(f => f.Blocking && f.Code == "revision-mismatch");
        acquisition.Bars.Select(b => b.Close).Should().Equal(101.25m, 102m);
        acquisition.Bars.Should().OnlyContain(b => b.Source == "acme-two" && b.PriceBasis == HistoricalPriceBasis.Raw);
        acquisition.Attestation.Revision.Should().Be(decision.Evaluations[1].InstanceRevision);
        handler.Requests.Single().Authorization.Should().Be("Bearer second-value");
    }

    [Fact]
    public async Task StaleDescriptor_CannotLendItsRevisionToAnotherProvider()
    {
        var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "value"));
        var original = Instance("acme-one");
        var prior = runtime.Discover([original], Definition).Instances.Single().ToSourceCandidate();
        var live = runtime.Discover([original with { Priority = 12 }], Definition).Instances.Single();
        using var provider = runtime.Activate(live, out _)!;
        var reader = new ResolvedHistoricalSourceReader([provider], [prior]);
        var request = Request with { PinnedSources = [$"acme-one@{prior.InstanceRevision}"] };
        var refused = await reader.ReadAsync(request);
        refused.Decision.IsResolved.Should().BeFalse();
        refused.Attempts.Should().BeEmpty();

        var pins = request.PinnedSources!.ToArray();
        var gate = new SourcePolicyHistoricalDataProvider("acme-one", [provider], new() { PinnedSources = pins });
        pins[0] = "acme-one";
        var run = () => gate.GetDailyBarsAsync("AAPL", From, To);
        await run.Should().ThrowAsync<HistoricalSourceUnavailableException>().WithMessage("*revision-mismatch*");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void MatchingRevisionCannotGrantPermission_AndMissingRevisionIsBlocking()
    {
        var revision = "sha256:" + new string('a', 64);
        var candidate = new HistoricalSourceCandidate("one", "declarative", "active", 1,
            HistoricalPriceBasis.Raw, "USD", [], [HistoricalDataUse.Research])
        { InstanceRevision = revision };
        var request = Request with { PinnedSources = [$"one@{revision}", $"two@{revision}"], Use = HistoricalDataUse.Redistribution };
        var result = HistoricalSourceResolver.Resolve(request, [candidate, candidate with
        {
            SourceId = "two", Kind = "native", InstanceRevision = null, PermittedUses = [HistoricalDataUse.Redistribution]
        }]);
        result.Status.Should().Be("unavailable");
        result.Evaluations.SelectMany(e => e.Findings).Where(f => f.Blocking).Select(f => f.Code)
            .Should().BeEquivalentTo("use-not-entitled", "revision-unavailable");
    }

    [Theory]
    [InlineData("one@sha256:deadbeef")]
    [InlineData("one@")]
    [InlineData("@sha256:")]
    [InlineData("one@sha256:ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void InvalidRevisionCannotBecomeAnUnrestrictedQuery(string pin)
    {
        var (request, error) = DeclarativeConnectorCatalogService.ParseRequirement("AAPL", null, null, null, null, null, null, pin);
        request.Should().BeNull();
        error.Should().Contain("64 hexadecimal");
        var resolve = () => HistoricalSourceResolver.Resolve(Request with { PinnedSources = [pin] }, []);
        resolve.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void CannotWeakenARevisionPinWithAnUnqualifiedDuplicate()
    {
        var qualified = "one@sha256:" + new string('b', 64);
        foreach (string[] names in new[] { new[] { "ONE", qualified }, new[] { qualified, "one" }, new[] { qualified, qualified } })
            new HistoricalSourcePolicy { PinnedSources = names }.Validate().Should().ContainSingle();
    }

    [Fact]
    public async Task ActiveDeclaration_CanNarrowButCannotWidenLiveEntitlements()
    {
        var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "value"));
        var instance = Instance("acme-one") with { PermittedUses = ["research", "redistribution"] };
        var descriptor = runtime.Discover([instance], Definition).Instances.Single();
        using var provider = runtime.Activate(descriptor, out _)!;
        var restricted = descriptor.ToSourceCandidate() with
        {
            PermittedUses = [HistoricalDataUse.Research, HistoricalDataUse.Valuation]
        };
        var reader = new ResolvedHistoricalSourceReader([provider], [restricted]);
        foreach (var use in new[] { HistoricalDataUse.Redistribution, HistoricalDataUse.Valuation })
        {
            var refused = await reader.ReadAsync(Request with { Use = use });
            refused.Decision.Evaluations.Single().Findings.Should().Contain(f => f.Code == "use-not-entitled" && f.Blocking);
            refused.Attempts.Should().BeEmpty();
        }

        handler.Requests.Should().BeEmpty();
        (await reader.ReadAsync(Request)).Bars.Should().HaveCount(2);
    }

    [Fact]
    public async Task ConcurrentResolvers_ShareEvidenceAndCancelIndependently()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var evidence = Substitute.For<IDeclarativeConnectorEvidenceStore>();
        evidence.GetReceiptsAsync("acme-one", null, Arg.Any<int>(), CancellationToken.None).Returns(_ =>
        {
            entered.TrySetResult();
            if (!release.Wait(timeout * 3))
                throw new TimeoutException();
            return Task.FromResult(new DeclarativeAcquisitionReceiptPage([], 0));
        });
        using var runtime = new DeclarativeConnectorRuntime(new DictionarySecretResolver(
            new Dictionary<string, string> { ["acme-api-key"] = "value" }), _ => StubHandler.Json(GoodPage), evidence: evidence);
        using var provider = runtime.Activate(runtime.Discover([Instance("acme-one")], Definition).Instances.Single(), out _)!;
        var reader = new ResolvedHistoricalSourceReader([provider]);
        using var cancellation = new CancellationTokenSource();
        var first = Task.Run(() => reader.ResolveAsync(Request));
        try
        {
            await entered.Task.WaitAsync(timeout);
            // Even returning the second task would block if the first scan ran under Lazy's lock.
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Task.Run(async () =>
            {
                var pending = reader.ResolveAsync(Request, cancellation.Token);
                published.SetResult();
                await pending;
            });
            await published.Task.WaitAsync(timeout);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(timeout));
            first.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.Set();
        }

        (await first.WaitAsync(timeout)).IsResolved.Should().BeTrue();
        await evidence.Received(1).GetReceiptsAsync("acme-one", null, Arg.Any<int>(), CancellationToken.None);
    }
}
