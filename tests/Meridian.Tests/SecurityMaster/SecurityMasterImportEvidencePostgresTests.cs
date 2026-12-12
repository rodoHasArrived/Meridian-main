using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityMasterImportEvidencePostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task Import_RecordsOnlySuppliedCurrencies_ThenSkipsARepeatedSecurityIdWithoutRevisingIt()
    {
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        using var canonical = new SecurityMasterService(events, snapshots, store,
            new SecurityMasterAggregateRebuilder(events, snapshots), options, NullLogger<SecurityMasterService>.Instance,
            canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options));
        var parser = new SecurityMasterCsvParser();
        var importer = new SecurityMasterImportService(canonical, parser, NullLogger<SecurityMasterImportService>.Instance);
        const string file = """
            Ticker,Name,AssetClass,Currency
            JAPAN,Japan Equity,Equity,JPY
            UNKNOWN,Missing Currency,Equity,
            USA,US Equity,Equity,USD
            UNNAMED,,Equity,USD
            """;

        var result = await importer.ImportAsync(file, ".csv", "ops.currency");
        result.Should().BeEquivalentTo(new { Imported = 2, Failed = 2, Skipped = 0 });
        var recordedAt = DateTimeOffset.UtcNow;
        var japan = await store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "JAPAN", null, recordedAt, false);
        var usa = await store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "USA", null, recordedAt, false);
        japan!.Currency.Should().Be("JPY");
        usa!.Currency.Should().Be("USD");
        foreach (var rejected in new[] { "UNKNOWN", "UNNAMED" })
        {
            (await store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, rejected, null, recordedAt)).Should().BeEmpty();
        }

        var retry = new CreateSecurityRequest(japan.SecurityId, japan.AssetClass, japan.CommonTerms, japan.AssetSpecificTerms,
            japan.Identifiers, japan.EffectiveFrom, "external", "untrusted", null, null);
        var repeated = await importer.ImportAsync(JsonSerializer.Serialize(new List<CreateSecurityRequest> { retry },
            SecurityMasterJsonContext.Default.ListCreateSecurityRequest), ".json", "ops.retry");
        repeated.Should().BeEquivalentTo(new { Imported = 0, Skipped = 1, Failed = 0 });
        var retained = await store.GetDetailAsync(japan.SecurityId);
        retained!.Currency.Should().Be("JPY");
        retained.Version.Should().Be(1);
        var creation = (await events.LoadAsync(japan.SecurityId)).Should().ContainSingle().Subject;
        creation.Actor.Should().Be("ops.currency");
        creation.EventType.Should().Be("SecurityCreated");
    }
}
