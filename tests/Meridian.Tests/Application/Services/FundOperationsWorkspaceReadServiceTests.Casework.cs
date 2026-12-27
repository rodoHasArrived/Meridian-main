using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class FundOperationsWorkspaceReadServiceTests
{
    [Fact]
    public async Task CaseworkSection_SelectsOnlyThisFundAndPreservesCountsAndSource()
    {
        var scope = new ReconciliationBreakQueueScope("tenant", "company");
        var source = BuildScopedQueueItem("selected", "run-a", "alpha", scope) with
        {
            UpstreamSyncCursor = "statement-42"
        };
        var repository = new TrackingReconciliationBreakQueueRepository(
            [source, BuildScopedQueueItem("other", "run-b", "beta", scope)]);
        var context = new WorkspaceReadContext("tenant", "company", "alpha", source.LastUpdatedAt);
        var result = await new FundReconciliationQueueReader(repository).ReadAsync(context, default);

        result!.TotalCount.Should().Be(1);
        result.CriticalOpenCount.Should().Be(1);
        var row = result.Items.Should().ContainSingle().Which;
        row.BreakId.Should().Be("selected");
        row.EvidenceReference.Should().Be("statement-42");
        row.LastUpdatedAt.Should().Be(source.LastUpdatedAt);
        repository.ScopedReadCount.Should().Be(1);
        repository.MutationCount.Should().Be(0);
    }

    [Fact]
    public async Task CaseworkSection_RejectsRowsFromAnotherCompanyEvenIfTheRepositoryReturnsThem()
    {
        var context = new WorkspaceReadContext("tenant", "company", "alpha", DateTimeOffset.UnixEpoch);
        var foreign = BuildScopedQueueItem("hidden", "run", "alpha", new("tenant", "other"));
        var repository = Substitute.For<IReconciliationBreakQueueRepository>();
        repository.GetAllAsync(Arg.Any<ReconciliationBreakQueueScope>(), null, Arg.Any<CancellationToken>())
            .Returns(new[] { foreign });
        var read = () => new FundReconciliationQueueReader(repository).ReadAsync(context, default);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant and company*");
    }

    [Fact]
    public async Task CaseworkSection_DisabledIsDistinctFromAnEmptyQueue()
    {
        var context = new WorkspaceReadContext("tenant", "company", "alpha", DateTimeOffset.UnixEpoch);
        (await new FundReconciliationQueueReader(null).ReadAsync(context, default)).Should().BeNull();
        var available = new FundReconciliationQueueReader(new TrackingReconciliationBreakQueueRepository([]));
        (await available.ReadAsync(context, default))!.TotalCount.Should().Be(0);
        var cancelled = () => available.ReadAsync(context, new CancellationToken(true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }
}
