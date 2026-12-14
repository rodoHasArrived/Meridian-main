using FluentAssertions;
using Meridian.Contracts.Etl;
using Meridian.DataIntegration.Canonicalization;
using Meridian.DataIntegration.Etl;
using Meridian.Domain.Events;
using NSubstitute;

namespace Meridian.Tests.DataIntegration.Etl;

public sealed class EtlNormalizationServiceTests
{
    [Fact]
    public async Task NormalizeAsync_MapsTradeRecord_ToAcceptedMarketEvent()
    {
        var canonicalizer = Substitute.For<IEventCanonicalizer>();
        canonicalizer.Canonicalize(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<MarketEvent>());
        var sut = new EtlNormalizationService(canonicalizer);

        var outcome = await sut.NormalizeAsync(
            new EtlJobDefinition
            {
                JobId = "job-1",
                FlowDirection = EtlFlowDirection.Import,
                PartnerSchemaId = "partner.trades.csv.v1",
                LogicalSourceName = "partner-a",
                Source = new EtlSourceDefinition { Kind = EtlSourceKind.Local, Location = "/tmp" },
                Destination = new EtlDestinationDefinition { Kind = EtlDestinationKind.StorageCatalog }
            },
            new PartnerRecordEnvelope
            {
                PartnerSchemaId = "partner.trades.csv.v1",
                SourceFileName = "input.csv",
                SourceFileChecksum = "abc",
                RecordIndex = 1,
                Fields = new Dictionary<string, string?>
                {
                    ["timestamp"] = "2026-01-01T00:00:00Z",
                    ["symbol"] = "AAPL",
                    ["price"] = "123.45",
                    ["size"] = "100",
                    ["venue"] = "XNAS",
                    ["sequence"] = "9",
                    ["aggressor"] = "BUY"
                }
            });

        outcome.Disposition.Should().Be(EtlRecordDisposition.Accepted);
        outcome.Event.Should().NotBeNull();
        outcome.Event!.Symbol.Should().Be("AAPL");
        outcome.Event.Source.Should().Be("partner-a");
    }

    // data-pipeline-010: a partner timestamp with no UTC offset used to be assumed UTC.
    [Theory]
    [InlineData("2026-01-02T09:30:00Z", null, "2026-01-02T09:30:00+00:00")]
    [InlineData("2026-01-02T09:30:00-05:00", null, "2026-01-02T14:30:00+00:00")]
    [InlineData("2026-01-02T09:30:00", "America/New_York", "2026-01-02T14:30:00+00:00")]
    [InlineData("2026-07-02T09:30:00", "America/New_York", "2026-07-02T13:30:00+00:00")]
    public async Task NormalizeAsync_ResolvesTimestampToTheUtcInstant(string raw, string? zone, string expectedUtc)
    {
        var outcome = await NormalizeTimestampAsync(raw, zone);

        outcome.Disposition.Should().Be(EtlRecordDisposition.Accepted, outcome.RejectMessage);
        outcome.Event!.Timestamp.Should().Be(DateTimeOffset.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture));
        outcome.Event.Timestamp.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("2026-01-02T09:30:00", null, "ambiguous_timestamp")]
    [InlineData("2026-01-02T09:30:00", "Not/AZone", "unknown_time_zone")]
    [InlineData("2026-11-01T01:30:00", "America/New_York", "ambiguous_timestamp")]
    [InlineData("2026-03-08T02:30:00", "America/New_York", "ambiguous_timestamp")]
    public async Task NormalizeAsync_RejectsTimestampsThatDoNotNameOneInstant(string raw, string? zone, string rejectCode)
    {
        var outcome = await NormalizeTimestampAsync(raw, zone);

        outcome.Disposition.Should().Be(EtlRecordDisposition.Rejected);
        outcome.RejectCode.Should().Be(rejectCode);
    }

    private static ValueTask<NormalizationOutcome> NormalizeTimestampAsync(string raw, string? zone)
    {
        var canonicalizer = Substitute.For<IEventCanonicalizer>();
        canonicalizer.Canonicalize(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<MarketEvent>());
        return new EtlNormalizationService(canonicalizer).NormalizeAsync(
            new EtlJobDefinition
            {
                JobId = "job-tz",
                FlowDirection = EtlFlowDirection.Import,
                PartnerSchemaId = "partner.trades.csv.v1",
                LogicalSourceName = "partner-a",
                Source = new EtlSourceDefinition { Kind = EtlSourceKind.Local, Location = "/tmp" },
                Destination = new EtlDestinationDefinition { Kind = EtlDestinationKind.StorageCatalog },
                SourceTimeZoneId = zone
            },
            new PartnerRecordEnvelope
            {
                PartnerSchemaId = "partner.trades.csv.v1",
                SourceFileName = "input.csv",
                SourceFileChecksum = "abc",
                RecordIndex = 1,
                Fields = new Dictionary<string, string?>
                {
                    ["timestamp"] = raw,
                    ["symbol"] = "AAPL",
                    ["price"] = "123.45",
                    ["size"] = "100"
                }
            });
    }
}
