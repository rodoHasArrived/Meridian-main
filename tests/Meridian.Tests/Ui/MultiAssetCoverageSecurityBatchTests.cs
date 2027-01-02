using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class MultiAssetCoverageSecurityBatchTests
{
    [Fact]
    public async Task BatchReaderIsBoundedAndDoesNotAdmitUnrequestedOrMissingSecurityIds()
    {
        var query = Substitute.For<ISecurityMasterQueryService, ICurrentSecurityBatchReader>();
        var batch = (ICurrentSecurityBatchReader)query;
        var ids = Enumerable.Range(1, 257).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        var unexpected = Guid.NewGuid();
        var chunks = new List<Guid[]>();
        batch.GetCurrentDetailsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requested = call.Arg<IReadOnlyCollection<Guid>>().ToArray();
                chunks.Add(requested);
                IReadOnlyDictionary<Guid, SecurityDetailDto> results = requested
                    .Where(id => id != ids[0]).ToDictionary(id => id, id => Detail(id, "Equity"));
                var extra = results.ToDictionary(pair => pair.Key, pair => pair.Value);
                extra.Add(unexpected, Detail(unexpected, "Equity"));
                return Task.FromResult<IReadOnlyDictionary<Guid, SecurityDetailDto>>(extra);
            });
        var service = new MultiAssetCoverageReadService(Substitute.For<ISecurityMasterOperationalReadinessService>(),
            securityMasterQuery: query);
        var input = ids.Select(id => (Guid?)id).Concat([null, Guid.Empty, ids[1]]);
        var result = await service.ResolveDeclaredAssetClassesAsync(input, default);
        result.Keys.Should().BeEquivalentTo(ids.Skip(1));
        chunks.SelectMany(chunk => chunk).Should().Equal(ids);
        chunks.Select(chunk => chunk.Length).Should().Equal(256, 1);
        await query.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LegacyReaderRetainsDistinctIdsAndMissingRows()
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        var id = Guid.NewGuid();
        var missing = Guid.NewGuid();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Detail(id, "Equity"));
        query.GetByIdAsync(missing, Arg.Any<CancellationToken>()).Returns((SecurityDetailDto?)null);
        var service = new MultiAssetCoverageReadService(Substitute.For<ISecurityMasterOperationalReadinessService>(),
            securityMasterQuery: query);
        var result = await service.ResolveDeclaredAssetClassesAsync([id, id, null, Guid.Empty, missing], default);
        result.Should().ContainSingle().Which.Key.Should().Be(id);
        await query.Received(1).GetByIdAsync(id, Arg.Any<CancellationToken>());
        await query.Received(1).GetByIdAsync(missing, Arg.Any<CancellationToken>());
    }

    private static SecurityDetailDto Detail(Guid id, string assetClass) =>
        new(id, assetClass, SecurityStatusDto.Active, "Synthetic", "USD", default, default,
            [], [], 1, DateTimeOffset.UnixEpoch, null);
}
