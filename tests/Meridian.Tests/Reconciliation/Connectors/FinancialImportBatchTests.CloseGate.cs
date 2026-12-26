using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Reporting;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private sealed class Gate(Action<int> entered) : IReportingReleaseConsistencyGate, IAsyncDisposable
    {
        public List<string> Periods { get; } = [];
        public bool Held { get; private set; }

        public ValueTask<IAsyncDisposable> AcquireAsync(string accountingPeriodId, CancellationToken cancellationToken = default)
        {
            Held.Should().BeFalse();
            Held = true;
            Periods.Add(accountingPeriodId);
            entered(Periods.Count);
            return ValueTask.FromResult<IAsyncDisposable>(this);
        }

        public ValueTask DisposeAsync()
        {
            Held.Should().BeTrue();
            Held = false;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task CloseWhileWaitingForCreationRejectsFirstWrite()
    {
        var store = new FileFinancialImportStore(_root);
        var gate = new Gate(_ => _authority.Closed = true);
        var service = new FinancialImportBatchService(store, _authority, _authority, Connectors(store: store), releaseGate: gate);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(_subject, Guid.NewGuid(), null, "operator"));
        gate.Periods.Should().Equal(_subject.Scope.PeriodId!);
        gate.Held.Should().BeFalse();
        (await store.ReadAsync(_subject.AccountKey, default)).Should().BeNull();
    }

    [Fact]
    public async Task CloseAtAcceptancePreservesTheReservationAndNeverHoldsTheGateAcrossReportPublication()
    {
        var store = new FileFinancialImportStore(_root);
        var gate = new Gate(n => _authority.Closed = n >= 2);
        var service = new FinancialImportBatchService(store, _authority, _authority, Connectors(store: store), releaseGate: gate);
        var batch = await FeeBatch(2);
        _authority.Ingestion = (command, ct) =>
        {
            gate.Held.Should().BeFalse();
            return Commit(command, ct);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PublishAsync(_subject, batch.BatchId, batch.Version, "operator"));
        gate.Periods.Count.Should().BeGreaterThanOrEqualTo(2);
        gate.Periods.Should().OnlyContain(id => id == _subject.Scope.PeriodId);
        gate.Held.Should().BeFalse();
        var pending = (await service.ListAsync(_subject)).Single();
        pending.Status.Should().Be(FinancialBatchStatus.Publishing);
        pending.IsReadOnly.Should().BeTrue();
        var reader = new FinancialImportReader(store);
        (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Should().BeEmpty();
        (await reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default))!.Status.Should().Be("Blocked");
        _authority.Closed = false;
        var recovered = await Publish(pending);
        recovered.Status.Should().Be(FinancialBatchStatus.Accepted);
        recovered.IsReadOnly.Should().BeFalse();
        _attempts[0].Document.Content.ToArray().Should().Equal(_attempts[1].Document.Content.ToArray());
    }
}
