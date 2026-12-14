using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Application.Commands;

/// <summary>
/// <c>--feature-capabilities</c> reports the workstation's feature switches as configuration
/// resolves them, which surfaces honour each one, and the setup readiness each feature depends on.
/// It must never change configuration and must not present a switch that is on as a configured feature.
/// </summary>
public sealed class FeatureCapabilitiesCommandTests
{
    [Fact]
    public async Task Json_ReportsResolvedStateEnforcementAndLinkedSetupReadiness_WithoutWritingConfiguration()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Json_ReportsResolvedStateEnforcementAndLinkedSetupReadiness_WithoutWritingConfiguration));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        const string config = """
            {
              "DataRoot": "data",
              "FeatureCapabilities": {
                "Overrides": {
                  "desktop.trading.hours": false,
                  "desktop.retired.surface": true
                }
              }
            }
            """;
        await File.WriteAllTextAsync(path, config);

        var (result, output) = await RunAsync(path, ["--feature-capabilities", "--json"]);

        result.ExitCode.Should().Be(0);
        (await File.ReadAllTextAsync(path)).Should().Be(config, "the report is read-only");

        using var document = JsonDocument.Parse(output);
        var rows = document.RootElement.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("capabilityKey").GetString()!);
        rows.Should().HaveCount(FeatureCapabilityCatalog.All.Count);

        var hours = rows[FeatureCapabilityCatalog.TradingHoursKey];
        hours.GetProperty("isEnabled").GetBoolean().Should().BeFalse();
        hours.GetProperty("stateSource").GetString().Should().Be("Override");
        hours.GetProperty("desktopPageTags").EnumerateArray().Select(static tag => tag.GetString()).Should().Equal("TradingHours");

        var securityMaster = rows[FeatureCapabilityCatalog.SecurityMasterKey];
        securityMaster.GetProperty("isEnabled").GetBoolean().Should().BeTrue();
        securityMaster.GetProperty("setupCapabilityId").GetString().Should().Be("security-master");
        securityMaster.GetProperty("setupStatus").GetString().Should().NotBe("Ready",
            "an offline evaluation never verifies a database, so a switch that is on is not a ready feature");

        document.RootElement.GetProperty("setupEvaluatedBy").GetString().Should().Be(SetupAssistantPlanner.OfflineEvaluator);
        document.RootElement.GetProperty("unrecognizedOverrides").EnumerateArray()
            .Select(static entry => entry.GetProperty("capabilityKey").GetString())
            .Should().Equal("desktop.retired.surface");
    }

    [Fact]
    public async Task Text_SaysWhatEachSwitchHidesAndWhatItNeeds()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Text_SaysWhatEachSwitchHidesAndWhatItNeeds));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, """{ "DataRoot": "data" }""");

        var (_, output) = await RunAsync(path, ["--feature-capabilities"]);

        output.Should().Contain("[ON] Retention assurance (desktop.data.retention)")
            .And.Contain("Hides desktop pages when off: ArchiveHealth, StorageOptimization, RetentionAssurance")
            .And.Contain("Needs setup: Security Master (security-master)")
            .And.Contain("[ALWAYS ON] Trading workspace")
            .And.Contain("does not configure its feature");
    }

    [Fact]
    public void EveryLinkedSetupCapability_IsOneTheSetupAssistantEvaluates()
    {
        FeatureCapabilityCatalog.All
            .Select(static descriptor => descriptor.SetupCapabilityId)
            .OfType<string>()
            .Should().OnlyContain(id => SetupAssistantPlanner.CapabilityIds.Contains(id),
                "a switch must link to readiness the Setup Assistant actually reports");
    }

    [Fact]
    public void StandaloneQuery_OnlyWhenNoOtherHostFlagIsPresent()
    {
        FeatureCapabilitiesCommand.IsStandaloneQuery(["--feature-capabilities", "--config", "/srv/appsettings.json", "--json"]).Should().BeTrue();
        FeatureCapabilitiesCommand.IsStandaloneQuery(["--feature-capabilities", "--backfill"]).Should().BeFalse();
        FeatureCapabilitiesCommand.IsStandaloneQuery(["--setup-readiness"]).Should().BeFalse();
    }

    private static async Task<(CliResult Result, string Output)> RunAsync(string configPath, string[] args)
    {
        using var output = new StringWriter();
        var command = new FeatureCapabilitiesCommand(
            new ConfigStore(configPath),
            () => SetupAssistantService.CreateOfflineAssessment(new ConfigStore(configPath)),
            output);
        var result = await command.ExecuteAsync(args);
        return (result, output.ToString());
    }
}
