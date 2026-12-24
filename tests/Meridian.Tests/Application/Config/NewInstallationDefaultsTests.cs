using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests.Application.Config;

/// <summary>
/// A new installation accepts paper orders. An existing configuration file is never switched on,
/// and nothing here enables live execution.
/// </summary>
public sealed class NewInstallationDefaultsTests
{
    [Theory]
    [InlineData("first setting saved")]
    [InlineData("setup wizard document")]
    [InlineData("feature switch")]
    [InlineData("quickstart")]
    public async Task CreatingTheConfigurationFile_AcceptsPaperOrders_AndLeavesNothingPending(string how)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CreatingTheConfigurationFile_AcceptsPaperOrders_AndLeavesNothingPending));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var store = new ConfigStore(path);
        State(path).Should().Be(SetupPaperOrderState.Admitted, "a host started before the file exists behaves the same way");

        await (how switch
        {
            "first setting saved" => store.UpdateAsync(config => config with { Compress = true }),
            "quickstart" => Task.Run(() => Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path)),
            "setup wizard document" => store.SaveAsync(new AppConfig(DataRoot: "data")),
            _ => store.SaveFeatureCapabilityOverridesAsync(new Dictionary<string, bool> { ["trading-hours"] = false })
        });

        State(path).Should().Be(SetupPaperOrderState.Admitted);
        SetupReadinessCommand.ReadBrokerage(path)!.LiveExecutionEnabled.Should().BeFalse();
        store.GetChangeStatus().PendingChanges.Should().NotContain(change => change.Path.StartsWith("execution", StringComparison.OrdinalIgnoreCase),
            "the running host already has this setting");
    }

    [Theory]
    [InlineData("""{ "DataRoot": "data" }""", SetupPaperOrderState.PaperOrdersDisabled)]
    [InlineData("""{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }""", SetupPaperOrderState.PaperOrdersDisabled)]
    [InlineData("""{ "Execution": { "Brokerage": { "Gateway": "alpaca", "LiveExecutionEnabled": true } } }""", SetupPaperOrderState.RoutedToBroker)]
    public async Task ExistingFile_KeepsItsAnswer_AcrossSaves(string json, SetupPaperOrderState expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExistingFile_KeepsItsAnswer_AcrossSaves));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, json);
        var store = new ConfigStore(path);

        await store.UpdateAsync(config => config with { Compress = true });
        await store.SaveAsync(store.Load());
        State(path).Should().Be(expected);

        // Rerunning setup replaces the whole file without reading its execution section.
        await store.SaveAsync(new AppConfig(DataRoot: "data"));
        State(path).Should().Be(expected);
        Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path);
        State(path).Should().Be(expected);
    }

    [Fact]
    public async Task ReplacingADamagedFile_DoesNotSwitchPaperOrdersOn()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ReplacingADamagedFile_DoesNotSwitchPaperOrdersOn));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, "{ damaged");

        Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path);

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled, "the damaged file may have refused them");
    }

    [Fact]
    public async Task BrowserWholeDocumentSave_ThatOmitsExecution_KeepsIt()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(BrowserWholeDocumentSave_ThatOmitsExecution_KeepsIt));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var store = new Meridian.Ui.Shared.Services.ConfigStore(path);
        await store.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));

        await store.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath, Compress: true));

        State(path).Should().Be(SetupPaperOrderState.Admitted);
    }

    [Theory]
    [InlineData("appsettings.json.last-known-good")]
    [InlineData("appsettings.json.invalid-20261224-1.bak")]
    [InlineData("appsettings.json.backup-20261224-120000")]
    public async Task MissingFileWithAnEarlierCopy_IsNotANewInstallation(string copy)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(MissingFileWithAnEarlierCopy_IsNotANewInstallation));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(Path.Combine(artifacts.RootPath, copy), "{ damaged");
        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled);

        await new ConfigStore(path).UpdateAsync(config => config with { Compress = true });

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled, "the earlier file may have refused them");
    }

    [Theory]
    [InlineData("""{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }""", false)]
    [InlineData("""{ "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled": false }""", false)]
    [InlineData("{ damaged", false)]
    [InlineData("""{ "Execution": { "Brokerage": { "MaxOpenOrders": 3 } } }""", true)]
    public async Task EnvironmentSpecificFileThatStatesTheChoice_IsNotOverruledByTheNewFile(string environmentFile, bool added)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(EnvironmentSpecificFileThatStatesTheChoice_IsNotOverruledByTheNewFile));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(Path.Combine(artifacts.RootPath, "appsettings.Production.json"), environmentFile);

        (NewInstallationDefaults.ForWrite(new AppConfig(), path).AdditionalSections?.Count ?? 0).Should().Be(added ? 1 : 0);
        NewInstallationDefaults.IsNewInstallation(path).Should().Be(added);
    }

    [Theory]
    [InlineData("""{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }""")]
    [InlineData("""{ "DataRoot": "data" }""")]
    [InlineData("{ damaged")]
    public async Task GeneratingATemplateOverAnExistingFile_DoesNotSwitchPaperOrdersOn(string existing)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GeneratingATemplateOverAnExistingFile_DoesNotSwitchPaperOrdersOn));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, existing);
        var command = new ConfigCommands(new Meridian.Application.Services.ConfigurationService(log: Serilog.Core.Logger.None), Serilog.Core.Logger.None);

        (await command.ExecuteAsync(["--generate-config", "--template", "production", "--output", path])).ExitCode.Should().Be(0);

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled);
        var fresh = Path.Combine(artifacts.RootPath, "new", "appsettings.json");
        await command.ExecuteAsync(["--generate-config", "--template", "production", "--output", fresh]);
        State(fresh).Should().Be(SetupPaperOrderState.Admitted);
    }

    [Fact]
    public void ANewDocumentThatStatesItsOwnExecutionSettings_IsNotChanged()
    {
        using var section = JsonDocument.Parse("""{ "Brokerage": { "Gateway": "alpaca" } }""");
        var config = new AppConfig() with { AdditionalSections = new() { ["execution"] = section.RootElement.Clone() } };

        NewInstallationDefaults.Apply(config).Should().BeSameAs(config);
    }

    [Fact]
    public void HostWithoutAFile_StillLetsLaterSourcesRefusePaperOrders()
    {
        var builder = new ConfigurationBuilder();
        builder.AddInMemoryCollection(new Dictionary<string, string?> { [NewInstallationDefaults.PaperOrdersKey] = "false" });

        Meridian.HostConfigurationLayering.AddNewInstallationDefaults(builder);

        builder.Build().GetValue<bool>(NewInstallationDefaults.PaperOrdersKey).Should().BeFalse();
        var alone = new ConfigurationBuilder();
        Meridian.HostConfigurationLayering.AddNewInstallationDefaults(alone);
        alone.Build().GetValue<bool>(NewInstallationDefaults.PaperOrdersKey).Should().BeTrue();
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("full")]
    [InlineData("alpaca")]
    [InlineData("backfill")]
    [InlineData("production")]
    [InlineData("docker")]
    public async Task GeneratedTemplates_AcceptPaperOrdersOnly(string template)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GeneratedTemplates_AcceptPaperOrdersOnly));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, new ConfigTemplateGenerator().GetTemplate(template)!.Json);

        State(path).Should().Be(SetupPaperOrderState.Admitted);
        SetupReadinessCommand.ReadBrokerage(path)!.LiveExecutionEnabled.Should().BeFalse();
    }

    [Fact]
    public void SampleConfiguration_AcceptsPaperOrdersOnly()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        var path = Path.Combine(directory!.FullName, "config", "appsettings.sample.json");

        State(path).Should().Be(SetupPaperOrderState.Admitted);
        SetupReadinessCommand.ReadBrokerage(path)!.LiveExecutionEnabled.Should().BeFalse();
    }

    /// <summary>What the host's own order gate answers for the configuration at this path.</summary>
    private static SetupPaperOrderState State(string path) => SetupReadinessCommand.ReadBrokerage(path)!.PaperOrders!.State;
}
