using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class CollateralObservationJournalTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("collateral-observations-");
    private static readonly CollateralTenantScope Scope = CollateralTenantScope.For("tenant", "company");
    private static readonly CollateralInputRow First = new(DateTimeOffset.UtcNow.AddHours(-1), "Example",
        "Loan", 125m, 10m, 50m, "Cash", 4m, 2m, "one", "USD");
    private CollateralObservationJournal Open() => new(_directory.FullName);
    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public async Task RestartsKeepSeparateBatchesAndRejectAStaleReplayAcrossHosts()
    {
        var second = First with { ChunkId = "two" };
        await Task.WhenAll(Open().AppendAsync(Scope, [First], "operator", default),
            Open().AppendAsync(Scope, [second], "operator", default));
        (await Open().ReadAsync(Scope, default)).Should().BeEquivalentTo(new[] { First, second });
        await Open().AppendAsync(Scope, [First], "operator", default);
        await Open().AppendAsync(Scope, [second], "operator", default);
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).Should().HaveCount(2);
        var current = First with { AsOf = First.AsOf.AddMinutes(1), CollateralBalance = 75m };
        foreach (var item in new[] { current, current, First })
            await Open().AppendAsync(Scope, [item], "operator", default);
        (await Open().ReadAsync(Scope, default)).Should().Equal(current);
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).Should().HaveCount(3);
        (await Open().ReadAsync(CollateralTenantScope.For("other", "company"), default)).Should().BeEmpty();
        (await Open().ReadAsync(CollateralTenantScope.For("tenant", "other"), default)).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().ReadAsync(CollateralTenantScope.Unscoped, default));
    }

    [Fact]
    public async Task ReplaysTheCommittedTailAfterAnInterruptedCheckpointAndDetectsMissingBatches()
    {
        await Open().AppendAsync(Scope, [First], "operator", default);
        var checkpoint = _directory.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName;
        var prior = await File.ReadAllTextAsync(checkpoint);
        var updated = First with { AsOf = First.AsOf.AddMinutes(1), Currency = "CAD" };
        await Open().AppendAsync(Scope, [updated], "operator", default);
        await File.WriteAllTextAsync(checkpoint, prior);
        (await Open().ReadAsync(Scope, default)).Should().BeEquivalentTo(new[] { First, updated });
        File.Delete(checkpoint);
        (await Open().ReadAsync(Scope, default)).Should().BeEquivalentTo(new[] { First, updated });
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).OrderBy(file => file.Name).First().Delete();
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().ReadAsync(Scope, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveReaderChecksReplacedAndExternallyAdvancedCheckpointsAgainstBatches(bool advanced)
    {
        var reader = Open();
        await reader.AppendAsync(Scope, [First], "operator", default);
        var path = _directory.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName;
        var divergent = _directory.CreateSubdirectory("other-root");
        var other = new CollateralObservationJournal(divergent.FullName);
        await other.AppendAsync(Scope, [First with { CollateralBalance = 12m }], "operator", default);
        if (advanced)
        {
            var next = First with { ChunkId = "two" };
            await Open().AppendAsync(Scope, [next], "operator", default);
            await other.AppendAsync(Scope, [next], "operator", default);
        }
        var good = await File.ReadAllTextAsync(path);
        File.Copy(divergent.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName, path, true);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(Scope, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.AppendAsync(Scope, [First with { ChunkId = "three" }], "operator", default));
        await File.WriteAllTextAsync(path, good);
        (await reader.ReadAsync(Scope, default)).Should().HaveCount(advanced ? 2 : 1).And.Contain(First);
    }

    [Fact]
    public async Task OlderCheckpointNeedsTheEntirePreviouslyObservedTail()
    {
        var writer = Open();
        await writer.AppendAsync(Scope, [First], "operator", default);
        var checkpoint = _directory.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName;
        var prior = await File.ReadAllTextAsync(checkpoint);
        var next = First with { ChunkId = "two" };
        await writer.AppendAsync(Scope, [next], "operator", default);
        await File.WriteAllTextAsync(checkpoint, prior);
        (await writer.ReadAsync(Scope, default)).Should().BeEquivalentTo(new[] { First, next });
        await File.WriteAllTextAsync(checkpoint, prior);
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).OrderBy(file => file.Name).Last().Delete();
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.ReadAsync(Scope, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.AppendAsync(Scope, [next], "operator", default));
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).Should().ContainSingle();
    }

    [Fact]
    public async Task RestartVerifiesAnOlderBatchEvenWithAValidCurrentCheckpoint()
    {
        var writer = Open();
        await writer.AppendAsync(Scope, [First], "operator", default);
        var oldest = _directory.GetFiles("*.batch", SearchOption.AllDirectories).Single().FullName;
        await writer.AppendAsync(Scope, [First with { ChunkId = "b" }], "operator", default);
        (await writer.ReadAsync(Scope, default)).Should().HaveCount(2);
        await File.WriteAllTextAsync(oldest, "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().ReadAsync(Scope, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().AppendAsync(Scope, [First], "operator", default));
        _directory.GetFiles("*.batch", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    [Fact]
    public async Task InvalidInputAndCrossScopeCheckpointsCannotReplaceEvidence()
    {
        var other = CollateralTenantScope.For("tenant", "elsewhere");
        await Open().AppendAsync(Scope, [First], "operator", default);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().AppendAsync(Scope,
            [First, First with { Currency = "not-currency" }], "operator", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().AppendAsync(Scope,
            [First with { Currency = "GBp" }], "operator", default));
        (await Open().ReadAsync(Scope, default)).Should().Equal(First);
        var first = _directory.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName;
        await Open().AppendAsync(other, [First], "operator", default);
        var next = _directory.GetFiles("current.json", SearchOption.AllDirectories).Single(file => file.FullName != first).FullName;
        File.Copy(first, next, overwrite: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().ReadAsync(other, default));
    }
}

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RetainedCollateral_OmittedAmountsAndUnknownDatesCannotReplaceAReportedZero()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<CollateralIngestionBuffer>();
            services.AddSingleton<CollateralExposureService>();
        }, currentUserCompanyId: "tenant");
        var client = app.GetTestClient();
        const string endpoint = "/api/workstation/collateral/ingest";
        var row = new CollateralInputRow(DateTimeOffset.UtcNow.AddMinutes(-1), "Example", "Loan",
            0m, 0m, 0m, "Cash", 0m, 0m, "one", "USD");
        (await client.PostAsJsonAsync(endpoint, new[] { row }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.PostAsJsonAsync(endpoint, new[] { row with { AsOf = default } }, ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(endpoint, new[] { new { asOf = DateTimeOffset.UtcNow, counterparty = "Example",
            productType = "Loan", collateralType = "Cash", currency = "USD" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("1e-29")]
    [InlineData("0.10000000000000000000000000001")]
    public async Task RetainedCollateral_OverPrecisionCannotReplaceTheCommittedDelivery(string amount)
    {
        var root = Directory.CreateTempSubdirectory("collateral-precision-");
        try
        {
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(new CollateralObservationJournal(root.FullName));
                services.AddSingleton<CollateralExposureService>();
            }, currentUserCompanyId: "sample");
            var client = app.GetTestClient();
            const string endpoint = "/api/workstation/collateral/ingest";
            var row = new CollateralInputRow(DateTimeOffset.UtcNow.AddHours(-1), "Example", "Loan",
                100m, 10m, 50m, "Cash", 4m, 2m, "one", "USD");
            (await client.PostAsJsonAsync(endpoint, new[] { row }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            var path = root.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName;
            var before = await File.ReadAllTextAsync(path);
            var json = System.Text.Json.JsonSerializer.Serialize(new[] { row });
            json.Should().Contain("\"InitialMargin\":4");
            var invalid = json.Replace("\"InitialMargin\":4", "\"InitialMargin\":" + amount, StringComparison.Ordinal);
            using var body = new StringContent(invalid, System.Text.Encoding.UTF8, "application/json");
            (await client.PostAsync(endpoint, body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await File.ReadAllTextAsync(path)).Should().Be(before);
            root.GetFiles("*.batch", SearchOption.AllDirectories).Should().ContainSingle();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task RetainedCollateral_RestartReadsTheSavedExposureAndNeverTreatsACorruptCheckpointAsEmpty()
    {
        var root = Directory.CreateTempSubdirectory("workstation-collateral-");
        try
        {
            void Configure(IServiceCollection services)
            {
                services.AddSingleton(new CollateralObservationJournal(root.FullName));
                services.AddSingleton<CollateralExposureService>();
            }

            await using (var first = await CreateAppAsync(Configure, currentUserCompanyId: "sample"))
            {
                var response = await first.GetTestClient().PostAsJsonAsync("/api/workstation/collateral/ingest",
                    new[] { new CollateralInputRow(DateTimeOffset.UtcNow.AddHours(-1), "Example", "Loan",
                        125m, 10m, 50m, "Cash", 4m, 2m, "one", "USD") }, ServerJsonOptions);
                response.StatusCode.Should().Be(HttpStatusCode.Accepted);
            }
            await using var next = await CreateAppAsync(Configure, currentUserCompanyId: "sample");
            const string endpoint = "/api/workstation/collateral/exposure";
            var snapshot = await next.GetTestClient().GetFromJsonAsync<ExposureSnapshotDto>(endpoint, ServerJsonOptions);
            snapshot!.Counterparties.Single().CollateralBalance.Should().Be(50m);
            await File.WriteAllTextAsync(root.GetFiles("current.json", SearchOption.AllDirectories).Single().FullName, "{}");
            (await next.GetTestClient().GetAsync(endpoint)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
