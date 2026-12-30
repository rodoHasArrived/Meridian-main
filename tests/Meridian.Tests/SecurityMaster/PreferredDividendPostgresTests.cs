using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class PreferredDividendPostgresTests(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task DimensionOnlyAmendment_RestartAndEventRebuildPreserveConversionAndRejectContradiction()
    {
        var options = fixture.Options;
        var id = Guid.NewGuid();
        var underlying = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        var amendment = new AmendPreferredEquityTermsRequest(1, null, null, null, null, null, null, null, null, null,
            start.AddDays(1), "synthetic", "steward", "terms-2", "Accumulation only")
        { DividendAccumulation = "Cumulative" };

        using (var service = new SecurityMasterService(events, snapshots, store, new(events, snapshots), options,
            NullLogger<SecurityMasterService>.Instance))
        {
            await service.CreateAsync(new CreateSecurityRequest(id, "Equity",
                JsonSerializer.SerializeToElement(new { displayName = "Preferred series A", currency = "USD" }),
                JsonSerializer.SerializeToElement(new
                {
                    shareClass = "A",
                    classification = "ConvertiblePreferred",
                    preferredTerms = new
                    {
                        dividendRate = 5.75m,
                        dividendCalculation = "Fixed",
                        redemptionPrice = 25m,
                        liquidationPreference = new { kind = "Pari" }
                    },
                    convertibleTerms = new { underlyingSecurityId = underlying, conversionRatio = 2.5m, conversionPrice = 50m }
                }),
                [new(SecurityIdentifierKind.InternalCode, $"PREF-{id:N}", true, start)],
                start, "synthetic", "maker", "terms-1", "Issue"), default);
            await service.AmendPreferredEquityTermsAsync(id, amendment);
        }

        var restarted = new PostgresSecurityMasterEventStore(options);
        var persisted = new PostgresSecurityMasterStore(options);
        var freshSnapshots = new PostgresSecurityMasterSnapshotStore(options);
        var rebuilder = new SecurityMasterAggregateRebuilder(restarted, freshSnapshots);
        var history = await restarted.LoadAsync(id);
        history.Should().HaveCount(2);
        history.Should().ContainSingle(e => e.EventType == "PreferredTermsAmended");
        var projection = (await persisted.GetProjectionAsync(id))!;
        var rebuilt = (await rebuilder.RebuildAsync(id, null))!;
        foreach (var row in new[] { projection, rebuilt })
        {
            row.Version.Should().Be(2);
            row.Provenance.GetProperty("sourceRecordId").GetString().Should().Be("terms-2");
            row.Provenance.GetProperty("updatedBy").GetString().Should().Be("steward");
            var preferred = row.AssetSpecificTerms.GetProperty("preferredTerms");
            preferred.GetProperty("dividendRate").GetDecimal().Should().Be(5.75m);
            preferred.GetProperty("dividendCalculation").GetString().Should().Be("Fixed");
            preferred.GetProperty("dividendAccumulation").GetString().Should().Be("Cumulative");
            preferred.GetProperty("redemptionPrice").GetDecimal().Should().Be(25m);
            preferred.GetProperty("liquidationPreference").GetProperty("kind").GetString().Should().Be("Pari");
            var conversion = row.AssetSpecificTerms.GetProperty("convertibleTerms");
            conversion.GetProperty("underlyingSecurityId").GetGuid().Should().Be(underlying);
            conversion.GetProperty("conversionRatio").GetDecimal().Should().Be(2.5m);
            conversion.GetProperty("conversionPrice").GetDecimal().Should().Be(50m);
        }
        JsonElement.DeepEquals(rebuilt.Provenance, projection.Provenance).Should().BeTrue();

        using var retry = new SecurityMasterService(restarted, freshSnapshots, persisted, rebuilder, options,
            NullLogger<SecurityMasterService>.Instance);
        var contradictory = () => retry.AmendPreferredEquityTermsAsync(id, amendment with
        {
            ExpectedVersion = 2,
            DividendType = "Cumulative",
            DividendAccumulation = "NonCumulative",
            SourceRecordId = "terms-3",
            EffectiveFrom = start.AddDays(2)
        });
        await contradictory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*contradicts*");
        JsonSerializer.Serialize(await restarted.LoadAsync(id)).Should().Be(JsonSerializer.Serialize(history));
        JsonSerializer.Serialize(await persisted.GetProjectionAsync(id)).Should().Be(JsonSerializer.Serialize(projection));
    }
}
