using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Catalog;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Alias writes keep the projection version and the cache accepts an equal version, so the
/// post-commit reread that refreshes this node's cache must be ordered across concurrent writes.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityMasterServiceAliasCacheRefreshTests
{
    [Fact]
    public async Task ConcurrentAliasWrites_LeaveTheCacheOnTheLatestReread()
    {
        var securityId = Guid.NewGuid();
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());

        // The first reread stalls until released and then returns the earlier state; the second
        // reread returns the later state. Ungated, the second write would refresh the cache first
        // and the stalled first reread would then overwrite it with the superseded alias.
        var releaseFirstReread = new TaskCompletionSource();
        var firstRereadStarted = new TaskCompletionSource();
        var rereads = 0;
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref rereads) == 1)
                {
                    firstRereadStarted.SetResult();
                    await releaseFirstReread.Task;
                    return (SecurityProjectionRecord?)Projection(securityId, "ACME.O");
                }

                return Projection(securityId, "ACME.OQ");
            });

        var cache = new SecurityMasterProjectionCache();
        using var service = new SecurityMasterService(
            Substitute.For<ISecurityMasterEventStore>(),
            Substitute.For<ISecurityMasterSnapshotStore>(),
            store,
            new SecurityMasterAggregateRebuilder(Substitute.For<ISecurityMasterEventStore>(), Substitute.For<ISecurityMasterSnapshotStore>()),
            new SecurityMasterOptions { ConnectionString = "Host=unused", Schema = "security_master" },
            NullLogger<SecurityMasterService>.Instance,
            projectionCache: cache);

        var first = service.UpsertAliasAsync(Request(securityId, "ACME.O"));
        await firstRereadStarted.Task;
        var second = service.UpsertAliasAsync(Request(securityId, "ACME.OQ"));
        await Task.Delay(50);
        releaseFirstReread.SetResult();
        await Task.WhenAll(first, second);

        cache.Get(securityId)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("ACME.OQ");
    }

    [Fact]
    public async Task CommittedAliasWrite_ReportsSuccessWhenTheCacheRereadFails()
    {
        // The alias is durable once the store returns; a failed or cancelled post-commit cache
        // refresh must not surface as a failed write.
        var securityId = Guid.NewGuid();
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns<SecurityProjectionRecord?>(_ => throw new InvalidOperationException("transient reread failure"));
        using var service = CreateService(store, new SecurityMasterProjectionCache());

        var persisted = await service.UpsertAliasAsync(Request(securityId, "ACME.OQ"));

        persisted.AliasValue.Should().Be("ACME.OQ");
    }

    [Fact]
    public async Task FailedPostCommitRefresh_IsRetriedUntilTheCacheHoldsTheCorrection()
    {
        // This node ignores its own notification and periodic re-warm is off by default, so a
        // transient reread failure must be retried rather than left for a refresh that never comes.
        var securityId = Guid.NewGuid();
        var cache = new SecurityMasterProjectionCache();
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException<SecurityProjectionRecord?>(new InvalidOperationException("transient reread failure")),
                _ => Task.FromException<SecurityProjectionRecord?>(new InvalidOperationException("still failing")),
                _ => Task.FromResult<SecurityProjectionRecord?>(Projection(securityId, "ACME.OQ")));
        using var service = new SecurityMasterService(
            Substitute.For<ISecurityMasterEventStore>(),
            Substitute.For<ISecurityMasterSnapshotStore>(),
            store,
            new SecurityMasterAggregateRebuilder(Substitute.For<ISecurityMasterEventStore>(), Substitute.For<ISecurityMasterSnapshotStore>()),
            new SecurityMasterOptions { ConnectionString = "Host=unused", Schema = "security_master" },
            NullLogger<SecurityMasterService>.Instance,
            projectionCache: cache)
        {
            AliasCacheRefreshRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        await service.UpsertAliasAsync(Request(securityId, "ACME.OQ"));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (cache.Get(securityId) is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        cache.Get(securityId)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("ACME.OQ");
    }

    [Fact]
    public async Task RemoteRefreshAndLocalAliasWrite_ShareTheCacheRefreshGate()
    {
        // A remote notification's reread holds the cache's refresh gate; a local alias write's
        // reread must wait for it, so the later local state is the one left in the cache.
        var securityId = Guid.NewGuid();
        var cache = new SecurityMasterProjectionCache();
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Projection(securityId, "ACME.OQ"));
        using var service = CreateService(store, cache);

        await cache.RefreshGate.WaitAsync();
        var write = service.UpsertAliasAsync(Request(securityId, "ACME.OQ"));
        await Task.Delay(50);
        write.IsCompleted.Should().BeFalse("the local reread waits for the in-flight remote refresh");
        cache.Upsert(Projection(securityId, "ACME.O"));
        cache.RefreshGate.Release();
        await write;

        cache.Get(securityId)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("ACME.OQ");
    }

    [Fact]
    public async Task FailedRegistryReseed_RetriesWithoutAnotherAliasWrite()
    {
        var securityId = Guid.NewGuid();
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>()).Returns(Projection(securityId, "ACME.OQ"));
        var cache = new SecurityMasterProjectionCache();
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var attempts = 0;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.RegisterBatchAsync(Arg.Any<IEnumerable<CanonicalSymbolDefinition>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new IOException("transient registry write failure");
                recovered.TrySetResult();
                return Task.FromResult(1);
            });
        var seed = new SecurityMasterCanonicalSymbolSeedService(cache, registry,
            NullLogger<SecurityMasterCanonicalSymbolSeedService>.Instance);
        using var service = CreateService(store, cache, seed);
        service.RegistryReseedRetryDelay = TimeSpan.FromMilliseconds(10);

        var result = await service.UpsertAliasAsync(Request(securityId, "ACME.OQ"));
        result.AliasValue.Should().Be("ACME.OQ");
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        attempts.Should().BeGreaterThanOrEqualTo(2);
        await store.Received(1).UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownThroughMultipleWriteInterfaces_CancelsOneSharedLifetime(bool asynchronous)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        CancellationToken lifetime = default;
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lifetime = call.Arg<CancellationToken>();
                return Task.FromResult<SecurityProjectionRecord?>(null);
            });
        var services = new ServiceCollection();
        services.AddSingleton<ISecurityMasterService>(_ => CreateService(store, new SecurityMasterProjectionCache()));
        services.AddSingleton<ISecurityMasterAmender>(sp => (ISecurityMasterAmender)sp.GetRequiredService<ISecurityMasterService>());
        services.AddSingleton<IGovernedPublicationAmender>(sp => (IGovernedPublicationAmender)sp.GetRequiredService<ISecurityMasterService>());
        var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ISecurityMasterService>();
        provider.GetRequiredService<ISecurityMasterAmender>().Should().BeSameAs(service);
        provider.GetRequiredService<IGovernedPublicationAmender>().Should().BeSameAs(service);
        await service.UpsertAliasAsync(Request(Guid.NewGuid(), "ACME.OQ"));
        lifetime.CanBeCanceled.Should().BeTrue();
        lifetime.IsCancellationRequested.Should().BeFalse();

        if (asynchronous)
            await provider.DisposeAsync();
        else
            provider.Dispose();

        lifetime.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDuringFailedReadback_DoesNotReportTheCommittedAliasAsAFailedWrite(bool cancelledRead)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        var service = CreateService(store, new SecurityMasterProjectionCache());
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                service.Dispose();
                return cancelledRead
                    ? Task.FromCanceled<SecurityProjectionRecord?>(call.Arg<CancellationToken>())
                    : Task.FromException<SecurityProjectionRecord?>(new IOException("readback interrupted"));
            });

        var persisted = await service.UpsertAliasAsync(Request(Guid.NewGuid(), "ACME.OQ"));

        persisted.AliasValue.Should().Be("ACME.OQ");
        await store.Received(1).UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ShutdownWaitingForRefreshGate_ReturnsCommittedAliasAndLeavesGateWithItsOwner()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.UpsertAliasAsync(Arg.Any<SecurityAliasDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<SecurityAliasDto>());
        var cache = new SecurityMasterProjectionCache();
        var service = CreateService(store, cache);
        await cache.RefreshGate.WaitAsync();
        try
        {
            var write = service.UpsertAliasAsync(Request(Guid.NewGuid(), "ACME.OQ"));
            write.IsCompleted.Should().BeFalse();
            service.Dispose();

            var alias = await write.WaitAsync(TimeSpan.FromSeconds(5));

            alias.AliasValue.Should().Be("ACME.OQ");
            cache.RefreshGate.CurrentCount.Should().Be(0);
            await store.DidNotReceive().GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            cache.RefreshGate.Release();
        }
    }

    private static SecurityMasterService CreateService(ISecurityMasterStore store, SecurityMasterProjectionCache cache,
        SecurityMasterCanonicalSymbolSeedService? seed = null)
        => new(
            Substitute.For<ISecurityMasterEventStore>(),
            Substitute.For<ISecurityMasterSnapshotStore>(),
            store,
            new SecurityMasterAggregateRebuilder(Substitute.For<ISecurityMasterEventStore>(), Substitute.For<ISecurityMasterSnapshotStore>()),
            new SecurityMasterOptions { ConnectionString = "Host=unused", Schema = "security_master" },
            NullLogger<SecurityMasterService>.Instance,
            projectionCache: cache, seedService: seed);

    private static UpsertSecurityAliasRequest Request(Guid securityId, string value)
        => new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), securityId, "Ticker", value, null,
            SecurityAliasScope.Operations, "tests", DateTimeOffset.UtcNow.AddDays(-1), null, null);

    private static SecurityProjectionRecord Projection(Guid securityId, string aliasValue)
    {
        var asOf = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new SecurityProjectionRecord(
            securityId,
            "Equity",
            SecurityStatusDto.Active,
            "Acme",
            "USD",
            "Ticker",
            "ACME",
            JsonSerializer.SerializeToElement(new { displayName = "Acme", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { schemaVersion = 1 }),
            JsonSerializer.SerializeToElement(new { sourceSystem = "tests", updatedBy = "tests", asOf = "2026-01-01T00:00:00Z" }),
            3,
            asOf,
            null,
            [],
            [new SecurityAliasDto(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), securityId, "Ticker", aliasValue, null,
                SecurityAliasScope.Operations, null, "tests", asOf, asOf, null, true)]);
    }
}
