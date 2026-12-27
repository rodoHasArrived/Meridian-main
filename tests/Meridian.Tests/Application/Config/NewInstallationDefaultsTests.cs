using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Core.Config;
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
    public async Task CreatingTheConfigurationFile_AcceptsPaperOrders(string how)
    {
        using var artifacts = new TempFolder();
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var store = new ConfigStore(path);
        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled, "a host running without a file never accepts paper orders");

        await (how switch
        {
            "first setting saved" => store.UpdateAsync(config => config with { Compress = true }),
            "quickstart" => Task.Run(() => Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path)),
            "setup wizard document" => store.SaveAsync(new AppConfig(DataRoot: "data")),
            _ => store.SaveFeatureCapabilityOverridesAsync(new Dictionary<string, bool> { ["trading-hours"] = false })
        });

        State(path).Should().Be(SetupPaperOrderState.Admitted);
        SetupReadinessCommand.ReadBrokerage(path)!.LiveExecutionEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("""{ "DataRoot": "data" }""", SetupPaperOrderState.PaperOrdersDisabled)]
    [InlineData("""{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }""", SetupPaperOrderState.PaperOrdersDisabled)]
    [InlineData("""{ "Execution": { "Brokerage": { "Gateway": "alpaca", "LiveExecutionEnabled": true } } }""", SetupPaperOrderState.RoutedToBroker)]
    public async Task ExistingFile_KeepsItsAnswer_AcrossSaves(string json, SetupPaperOrderState expected)
    {
        using var artifacts = new TempFolder();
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
        using var artifacts = new TempFolder();
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, "{ damaged");

        Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path);

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled, "the damaged file may have refused them");
    }

    [Fact]
    public async Task BrowserWholeDocumentSave_ThatOmitsExecution_KeepsIt()
    {
        using var artifacts = new TempFolder();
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
    [InlineData("appsettings.json.runtime-revision.json")]
    public async Task MissingFileWithAnEarlierCopy_IsNotANewInstallation(string copy)
    {
        using var artifacts = new TempFolder();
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
        using var artifacts = new TempFolder();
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
        using var artifacts = new TempFolder();
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(path, existing);
        var command = new ConfigCommands(new Meridian.Application.Services.ConfigurationService(log: Serilog.Core.Logger.None), Serilog.Core.Logger.None);

        (await command.ExecuteAsync(["--generate-config", "--template", "production", "--output", path])).ExitCode.Should().Be(0);

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled);
        using var empty = new TempFolder();
        var fresh = Path.Combine(empty.RootPath, "appsettings.json");
        await command.ExecuteAsync(["--generate-config", "--template", "production", "--output", fresh]);
        State(fresh).Should().Be(SetupPaperOrderState.Admitted);
    }

    [Theory]
    [InlineData("appsettings.json", "config/appsettings.json")]
    [InlineData("appsettings.json", "work/config/appsettings.json")]
    [InlineData("config/appsettings.json", "work/appsettings.json")]
    public async Task ConfigurationInAnotherFolderMeridianReads_IsAnEarlierInstallation(string earlier, string created)
    {
        using var artifacts = new TempFolder();
        await WriteAsync(artifacts, earlier, """{ "DataRoot": "data" }""");
        var path = Path.Combine(artifacts.RootPath, created);

        Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path);

        State(path).Should().Be(SetupPaperOrderState.PaperOrdersDisabled, "this file takes over from one that refuses them");
    }

    [Theory]
    [InlineData("appsettings.json.last-known-good", "config/appsettings.json")]
    [InlineData("appsettings.json.runtime-revision.json", "config/appsettings.json")]
    [InlineData("config/appsettings.json.backup-20261224", "appsettings.json")]
    [InlineData("config/appsettings.json.invalid-1.bak", "appsettings.generated.json")]
    [InlineData("appsettings.json.host-started", "appsettings.json")]
    [InlineData("config/appsettings.json.host-started", "appsettings.generated.json")]
    [InlineData("data/.started-with-configuration", "config/appsettings.json")]
    [InlineData("config/appsettings.Production.json", "appsettings.generated.json")]
    [InlineData("appsettings.Production.json", "config/appsettings.json")]
    public async Task SignInAnyFolderMeridianSearches_IsAnEarlierInstallation(string sign, string created)
    {
        const string content = """{ "CommittedAtUtc": "2026-12-24T00:00:00Z", "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled": false }""";
        using var artifacts = new TempFolder();
        var path = Path.Combine(artifacts.RootPath, created);
        NewInstallationDefaults.IsNewInstallation(path).Should().BeTrue();

        await WriteAsync(artifacts, sign, content);

        NewInstallationDefaults.IsNewInstallation(path).Should().BeFalse();
        // A file written elsewhere still belongs to the installation in the working directory.
        using var elsewhere = new TempFolder();
        path = Path.Combine(elsewhere.RootPath, "new.json");
        NewInstallationDefaults.IsNewInstallation(path).Should().BeTrue();
        NewInstallationDefaults.IsNewInstallation(path, artifacts.RootPath).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSave_KeepsTheNoteThatAnEarlierSaveCompleted(bool earlierSave)
    {
        using var artifacts = new TempFolder();
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var store = new ConfigStore(path);
        if (earlierSave)
        {
            await store.UpdateAsync(config => config with { Compress = true });
            File.Delete(path);
        }

        // A directory at the target path makes the final replace fail after the save record is prepared.
        Directory.CreateDirectory(path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var save = () => store.SaveAsync(new AppConfig(DataRoot: "data"));
            await save.Should().ThrowAsync<Exception>();
        }

        Directory.Delete(path);
        using (var record = JsonDocument.Parse(await File.ReadAllTextAsync(path + ".runtime-revision.json")))
            record.RootElement.GetProperty("committedAtUtc").ValueKind.Should().Be(JsonValueKind.Null, "the save failed after preparing its record");
        await store.SaveAsync(new AppConfig(DataRoot: "data"));

        State(path).Should().Be(earlierSave ? SetupPaperOrderState.PaperOrdersDisabled : SetupPaperOrderState.Admitted);
    }

    [Fact]
    public async Task SaveRecordOfAFailedFirstSave_DoesNotEndTheNewInstallation()
    {
        using var artifacts = new TempFolder();
        await WriteAsync(artifacts, "appsettings.json.runtime-revision.json", """{ "CommittedAtUtc": null }""");

        NewInstallationDefaults.IsNewInstallation(Path.Combine(artifacts.RootPath, "appsettings.json")).Should().BeTrue();
    }

    [Theory]
    [InlineData("appsettings.json.last-known-good", "{ damaged")]
    [InlineData("appsettings.Production.json", """{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }""")]
    public async Task GeneratingATemplateWhereAnEarlierSetupExisted_DoesNotAcceptPaperOrders(string earlier, string content)
    {
        using var artifacts = new TempFolder();
        await WriteAsync(artifacts, earlier, content);
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var template = System.Text.Json.Nodes.JsonNode.Parse(new ConfigTemplateGenerator().GetTemplate("docker")!.Json)!.AsObject();

        NewInstallationDefaults.PrepareTemplate(template, path);

        template.ContainsKey("Execution").Should().BeFalse();
    }

    [Fact]
    public async Task RerunningSetup_KeepsFlatKeysRepeatedKeysAndPaperTradingCosts()
    {
        using var artifacts = new TempFolder();
        var path = await WriteAsync(artifacts, "appsettings.json", """
            {
              "Execution:Brokerage:MaxOpenOrders": 3,
              "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled": false,
              "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled": true,
              "PaperTrading": { "Costs": { "SlippageBasisPoints": 5 } }
            }
            """);

        Meridian.Application.Services.ConfigurationWizard.WriteConfiguration(new AppConfig(DataRoot: "data"), path);

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        saved.RootElement.GetProperty("Execution:Brokerage:MaxOpenOrders").GetInt32().Should().Be(3);
        saved.RootElement.GetProperty(NewInstallationDefaults.PaperOrdersKey).GetBoolean().Should().BeTrue("a repeated key must not stop setup; the last value is kept");
        saved.RootElement.GetProperty("PaperTrading").GetProperty("Costs").GetProperty("SlippageBasisPoints").GetInt32().Should().Be(5);
    }

    [Fact]
    public void ANewDocumentThatStatesItsOwnExecutionSettings_IsNotChanged()
    {
        using var section = JsonDocument.Parse("""{ "Brokerage": { "Gateway": "alpaca" } }""");
        var config = new AppConfig() with { AdditionalSections = new() { ["execution"] = section.RootElement.Clone() } };

        NewInstallationDefaults.Apply(config).Should().BeSameAs(config);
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
        using var artifacts = new TempFolder();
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

    private static async Task<string> WriteAsync(TempFolder folder, string relative, string content)
    {
        var path = Path.Combine(folder.RootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    /// <summary>Outside the checkout, whose own configuration file would count as an earlier installation.</summary>
    private sealed class TempFolder : IDisposable
    {
        public string RootPath { get; } = Directory.CreateTempSubdirectory("meridian-new-install-").FullName;

        public void Dispose() => Directory.Delete(RootPath, recursive: true);
    }
}
