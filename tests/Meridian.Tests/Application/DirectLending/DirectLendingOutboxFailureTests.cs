using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.DirectLending;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Application.DirectLending;

public sealed class DirectLendingOutboxFailureTests
{
    [Theory]
    [InlineData("unsupported.delivery")]
    [InlineData("direct-lending.journal.requested")]
    public async Task UnprocessableDelivery_IsRetainedInsteadOfAcknowledged(string topic)
    {
        var loanId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var message = new DirectLendingOutboxMessage(Guid.NewGuid(), topic, loanId.ToString("N"),
            JsonSerializer.Serialize(new { loanId, sourceEventId = Guid.NewGuid() }),
            null, now, now, null, 0, null);
        var store = Substitute.For<IDirectLendingOperationsStore>();
        var query = Substitute.For<IDirectLendingQueryService>();
        query.GetHistoryAsync(loanId, Arg.Any<CancellationToken>()).Returns([]);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        store.GetPendingOutboxMessagesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<DirectLendingOutboxMessage>>([message]));
        store.MarkOutboxFailedAsync(message.OutboxMessageId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { lifetime.Cancel(); return Task.CompletedTask; });
        store.MarkOutboxProcessedAsync(message.OutboxMessageId, Arg.Any<CancellationToken>())
            .Returns(_ => { lifetime.Cancel(); return Task.CompletedTask; });
        using var worker = new DirectLendingOutboxDispatcher(store, Substitute.For<IDirectLendingCommandService>(),
            query, new DirectLendingOptions(), NullLogger<DirectLendingOutboxDispatcher>.Instance);
        var execute = typeof(DirectLendingOutboxDispatcher).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)execute.Invoke(worker, [lifetime.Token])!).WaitAsync(TimeSpan.FromSeconds(10));
        await store.Received(1).MarkOutboxFailedAsync(message.OutboxMessageId, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().MarkOutboxProcessedAsync(message.OutboxMessageId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StrictHost_RunsEachMessageUnderItsRetainedTenant_AndClaimsNoUnattributedWork()
    {
        var now = DateTimeOffset.UtcNow;
        DirectLendingOutboxMessage Message(string tenant)
        {
            var loanId = Guid.NewGuid();
            return new(Guid.NewGuid(), "direct-lending.reconciliation.requested", loanId.ToString("N"),
                JsonSerializer.Serialize(new { loanId, sourceEventId = Guid.NewGuid(), commandId = Guid.NewGuid() }),
                JsonSerializer.Serialize(new { commandId = Guid.NewGuid(), tenantId = tenant }), now, now, null, 0, null);
        }

        var messages = new[] { Message("tenant-a"), Message("tenant-b") };
        var store = Substitute.For<IDirectLendingOperationsStore>();
        store.CountPendingOutboxMessagesWithoutTenantAsync(Arg.Any<CancellationToken>()).Returns(3L);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        store.GetPendingTenantOutboxMessagesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<DirectLendingOutboxMessage>>(messages));
        store.MarkOutboxProcessedAsync(messages[1].OutboxMessageId, Arg.Any<CancellationToken>())
            .Returns(_ => { lifetime.Cancel(); return Task.CompletedTask; });
        var tenants = new List<string?>();
        var commands = Substitute.For<IDirectLendingCommandService>();
        commands.ReconcileAsync(Arg.Any<Guid>(), Arg.Any<DirectLendingCommandMetadataDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                tenants.Add(FundScopeTenantAuthority.CurrentTenantId);
                return Task.FromResult(DirectLendingCommandResult<ReconciliationRunDto>.Success(
                    new ReconciliationRunDto(Guid.NewGuid(), call.ArgAt<Guid>(0), null, now, now, "Completed")));
            });
        using var worker = new DirectLendingOutboxDispatcher(store, commands, Substitute.For<IDirectLendingQueryService>(),
            new DirectLendingOptions(), NullLogger<DirectLendingOutboxDispatcher>.Instance, tenantScope: TenantScopeEnforcementOptions.FailClosed);
        var execute = typeof(DirectLendingOutboxDispatcher).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)execute.Invoke(worker, [lifetime.Token])!).WaitAsync(TimeSpan.FromSeconds(10));

        tenants.Take(2).Should().Equal("tenant-a", "tenant-b");
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull("the authority ends with each message");
        await store.DidNotReceive().GetPendingOutboxMessagesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"tenantId\":\"\"}")]
    [InlineData("{\"tenantId\":\"all\"}")]
    [InlineData("{\"tenantId\":7}")]
    public void MessageWithoutAConcreteTenant_RetainsNoAuthority(string? headers)
        => new DirectLendingOutboxMessage(Guid.NewGuid(), "topic", "key", "{}", headers, default, default, null, 0, null)
            .RetainedTenantId.Should().BeNull();

    [Theory]
    [InlineData("direct-lending.projection.requested")]
    [InlineData("direct-lending.reconciliation.requested")]
    [InlineData("direct-lending.asset-operations.requested")]
    public async Task RejectedCommand_RemainsRetryable_AndIsAcknowledgedOnlyAfterSuccess(string topic)
    {
        var loanId = Guid.NewGuid();
        var sourceEventId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var asOf = new DateOnly(2026, 5, 1);
        var now = DateTimeOffset.UtcNow;
        var projection = new ProjectionRunDto(Guid.NewGuid(), loanId, 1, 1, asOf, null,
            sourceEventId, "Retry", "terms-hash", "test", ProjectionRunStatus.Completed, null, now);
        var reconciliation = new ReconciliationRunDto(Guid.NewGuid(), loanId,
            projection.ProjectionRunId, now, now, "Completed");
        var message = new DirectLendingOutboxMessage(Guid.NewGuid(), topic, loanId.ToString("N"),
            JsonSerializer.Serialize(new
            {
                loanId,
                sourceEventId,
                commandId,
                effectiveDate = asOf,
                eventType = "LoanActivated",
                servicingRevision = 1,
                sourceSystem = "test"
            }),
            null, now, now, null, 0, null);
        var store = Substitute.For<IDirectLendingOperationsStore>();
        var commands = Substitute.For<IDirectLendingCommandService>();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attempts = 0;
        store.GetPendingOutboxMessagesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<DirectLendingOutboxMessage>>([message]));
        commands.RequestProjectionAsync(loanId, asOf, Arg.Any<DirectLendingCommandMetadataDto>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(++attempts == 1
                ? DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.ConcurrencyConflict, "retry projection")
                : DirectLendingCommandResult<ProjectionRunDto>.Success(projection)));
        commands.ReconcileAsync(loanId, Arg.Any<DirectLendingCommandMetadataDto>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(++attempts == 1
                ? DirectLendingCommandResult<ReconciliationRunDto>.Failure(DirectLendingErrorCode.ConcurrencyConflict, "retry reconciliation")
                : DirectLendingCommandResult<ReconciliationRunDto>.Success(reconciliation)));
        commands.PublishAssetOperationsAsync(loanId, Arg.Any<DirectLendingCommandMetadataDto>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(++attempts == 1
                ? DirectLendingCommandResult<bool>.Failure(DirectLendingErrorCode.Validation, "retry publication")
                : DirectLendingCommandResult<bool>.Success(true)));
        store.MarkOutboxProcessedAsync(message.OutboxMessageId, Arg.Any<CancellationToken>())
            .Returns(_ => { lifetime.Cancel(); return Task.CompletedTask; });
        using var worker = new DirectLendingOutboxDispatcher(store, commands,
            Substitute.For<IDirectLendingQueryService>(), new DirectLendingOptions(),
            NullLogger<DirectLendingOutboxDispatcher>.Instance);
        var execute = typeof(DirectLendingOutboxDispatcher).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)execute.Invoke(worker, [lifetime.Token])!).WaitAsync(TimeSpan.FromSeconds(10));

        attempts.Should().Be(2, "a failure result must not acknowledge the durable message");
        await store.Received(1).MarkOutboxFailedAsync(message.OutboxMessageId,
            Arg.Is<string>(error => error.StartsWith("retry ")), Arg.Any<CancellationToken>());
        await store.Received(1).MarkOutboxProcessedAsync(message.OutboxMessageId, Arg.Any<CancellationToken>());
        await store.Received(2).GetPendingOutboxMessagesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
