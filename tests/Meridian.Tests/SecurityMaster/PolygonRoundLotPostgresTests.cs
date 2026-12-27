using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class PolygonRoundLotPostgresTests(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task Backfill_AppliesOnce_ReadsBackAndReplays_WithoutChangingExecutionIncrements()
    {
        var events = new PostgresSecurityMasterEventStore(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var master = new SecurityMasterService(events, snapshots, store, rebuilder, fixture.Options,
            NullLogger<SecurityMasterService>.Instance);
        var reader = new SecurityMasterQueryService(events, store, rebuilder);
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var security = await master.CreateAsync(new CreateSecurityRequest(Guid.NewGuid(), "Equity",
            JsonSerializer.SerializeToElement(new { displayName = "ABC", currency = "USD", lotSize = 1, tickSize = 0.01m }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new(SecurityIdentifierKind.InternalCode, "ABC-INTERNAL", true, start),
             new(SecurityIdentifierKind.Ticker, "ABC", false, start, Provider: "polygon")],
            start, "fixture", "steward", null, null));
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Meridian.Infrastructure.Http.HttpClientNames.Polygon).Returns(_ => new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage
        {
            Content = new StringContent("""{"status":"OK","results":{"ticker":"ABC","active":true,"market":"stocks","currency_name":"usd","round_lot":100}}""")
        })));
        using var service = new TradingParametersBackfillService(clients, master, reader, new SecurityResolver(store),
            NullLogger<TradingParametersBackfillService>.Instance, "synthetic");
        var batch = await service.BackfillAllAsync("operator");
        batch.Results.Should().ContainSingle().Which.Outcome.Should().Be(TradingParametersBackfillOutcome.Applied);
        batch.Applied.Should().Be(1);
        (await service.BackfillAllAsync("operator")).Unchanged.Should().Be(1);

        var replay = await reader.GetRecordedByIdAsOfAsync(security.SecurityId, DateTimeOffset.UtcNow.AddMinutes(1));
        replay!.Version.Should().Be(2);
        replay.CommonTerms.GetProperty("roundLotSize").GetInt32().Should().Be(100);
        var parameters = await reader.GetTradingParametersAsync(security.SecurityId, DateTimeOffset.UtcNow);
        parameters!.LotSize.Should().Be(1m);
        parameters.TickSize.Should().Be(0.01m);
        parameters.RoundLotSize.Should().Be(100);
        (await events.LoadAsync(security.SecurityId, default)).Last().Actor.Should().Be("operator");
    }
}
