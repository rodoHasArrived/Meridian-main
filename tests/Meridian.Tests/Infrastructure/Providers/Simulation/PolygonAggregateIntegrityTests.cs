using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

public sealed class PolygonAggregateIntegrityTests
{
    private static readonly DateOnly Day = new(2026, 3, 2);

    [Theory]
    [InlineData("wrong-instrument", "invalid")]
    [InlineData("conflicting-observation", "invalid")]
    [InlineData("reverse-conflict", "invalid")]
    [InlineData("unknown-adjustment", "invalid")]
    [InlineData("invalid-count", "invalid")]
    [InlineData("invalid-ohlcv", "partial")]
    [InlineData("identical", "complete")]
    public async Task GovernedReader_SealsPageEvidenceAndWithholdsDefectiveAcquisitions(string scenario, string status)
    {
        const long shares = 100_000;
        const decimal first = 25.00m, other = 23.50m;
        ((first - other) * shares).Should().Be(150_000m);
        object Row(decimal close) => new
        {
            t = new DateTimeOffset(2026, 3, 2, 5, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            o = 24,
            h = 26,
            l = 23,
            c = close,
            v = shares
        };
        var results = scenario switch
        {
            "conflicting-observation" => new[] { Row(first), Row(other) },
            "reverse-conflict" => new[] { Row(other), Row(first) },
            "invalid-ohlcv" => new[] { Row(first), Row(27) },
            _ => new[] { Row(first), Row(first) }
        };
        var body = JsonSerializer.Serialize(new
        {
            ticker = scenario == "wrong-instrument" ? "ZZOTHER" : "ZZSYN1",
            adjusted = scenario == "unknown-adjustment" ? (bool?)null : true,
            request_id = "synthetic-request",
            status = "DELAYED",
            queryCount = 2,
            resultsCount = scenario == "invalid-count" ? 1 : 2,
            results
        });
        using var sim = new ProviderSimulation(new("polygon-" + scenario, 1, "api.polygon.io",
            [new("GET", "/v2/aggs/ticker/ZZSYN1/range/1/day/2026-03-02/2026-03-02", 200, body, "adjusted", "true")]));
        using var client = sim.CreateClient();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileDeclarativeConnectorEvidenceStore(root.FullName);
            using var provider = new PolygonHistoricalDataProvider("synthetic-key", client, evidence: store);
            var reader = new ResolvedHistoricalSourceReader([provider], observeHealth: false);
            var result = await reader.ReadAsync(new("ZZSYN1", Day, Day, HistoricalPriceBasis.SplitAdjusted,
                null, HistoricalDataUse.Backtest, Completeness: HistoricalCompletenessRequirement.RequireAttestedComplete));
            var attempt = result.Attempts.Should().ContainSingle().Subject;
            attempt.AcquisitionStatus.Should().Be(status);
            var receipts = await store.GetReceiptsAsync("polygon");
            receipts.UnverifiableEntries.Should().Be(0);
            var receipt = receipts.Receipts.Should().ContainSingle().Subject;
            receipt.ReceiptId.Should().Be(attempt.Acquisition!.ReceiptId);
            var page = receipt.AggregatePages.Should().ContainSingle().Subject;
            page.RequestId.Should().Be("synthetic-request");
            page.Status.Should().Be("DELAYED");
            page.QueryCount.Should().Be(2);
            if (scenario == "identical")
            {
                result.Bars.Should().ContainSingle().Which.Close.Should().Be(first);
                result.Bars.Single().AggregateWindow!.Delayed.Should().BeTrue();
                receipt.DuplicateRowsCollapsed.Should().Be(1);
                DeclarativeConnectorEvidence.Verify(receipt, result.Bars).Should().Be(DeclarativeReproducibilityStatus.Reproduced);
            }
            else
            {
                result.Bars.Should().BeEmpty();
                receipt.RowsAdmitted.Should().Be(0);
                receipt.Outcome.Should().Be("rejected");
                if (scenario == "unknown-adjustment")
                    receipt.PriceBasis.Should().Be(HistoricalPriceBasis.Unknown);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}
