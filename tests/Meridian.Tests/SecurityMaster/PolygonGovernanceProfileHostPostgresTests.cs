using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Platform.Results;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.Identity;
using Serilog.Core;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The Polygon command starts its own storage host. That host must follow the governance profile in the
/// deployment's configuration file, or a command line could create securities the web host would refuse.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public sealed class PolygonGovernanceProfileHostPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task TheCommandsOwnHost_FollowsTheConfiguredProfile()
    {
        using var environment = new EnvironmentVariableScope()
            .Set("DOTNET_ENVIRONMENT", "Development").Set("ASPNETCORE_ENVIRONMENT", "Development")
            .Set("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true")
            .Set("SecurityMasterWorkbench__GovernanceProfile", null)
            .Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", fixture.Options.ConnectionString)
            .Set("MERIDIAN_SECURITY_MASTER_SCHEMA", fixture.Options.Schema);
        var root = Directory.CreateTempSubdirectory("meridian-polygon-profile-").FullName;
        try
        {
            var events = new PostgresSecurityMasterEventStore(fixture.Options);
            var refused = Mapping("SMPOLYI");
            var created = Mapping("SMPOLYS");

            (await IngestAsync("Institutional", refused)).Error.Should().Be(ErrorCode.AuthenticationFailed);
            (await events.LoadAsync(refused.Request!.SecurityId, default)).Should().BeEmpty();

            (await IngestAsync("Standard", created)).Success.Should().BeTrue();
            (await events.LoadAsync(created.Request!.SecurityId, default)).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        async Task<CliResult> IngestAsync(string profile, PolygonReferenceMapping mapping)
        {
            var config = Path.Combine(root, "appsettings.json");
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
            {
                DataRoot = Path.Combine(root, "data"),
                SecurityMasterWorkbench = new { GovernanceProfile = profile }
            }));
            return await new SecurityMasterCommands(null, Logger.None, dataRoot: root, configPath: config)
                .AdmitPolygonAsync([mapping], dryRun: false, CancellationToken.None);
        }
    }

    private static PolygonReferenceMapping Mapping(string ticker)
        => new(new(ticker, "CS", true, "USD", null, null), PolygonMappingStatus.Supported, null,
            new(Guid.NewGuid(), "Equity",
                JsonSerializer.SerializeToElement(new { displayName = "Synthetic listing", currency = "USD" }),
                JsonSerializer.SerializeToElement(new { classification = "Common" }),
                [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, DateTimeOffset.UtcNow)],
                DateTimeOffset.UtcNow, "polygon", "PolygonSecurityMasterIngestProvider", ticker, "Synthetic reference load"),
            JsonSerializer.SerializeToElement(new { ticker }), new("USD", "observed", "synthetic"), true);
}
