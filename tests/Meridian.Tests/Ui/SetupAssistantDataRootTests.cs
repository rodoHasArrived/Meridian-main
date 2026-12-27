using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Application.Setup;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

/// <summary>
/// Setup Assistant data directory: a preview never changes anything, a save goes through the
/// authoritative configuration document only after the host re-checks it, existing data is never
/// moved, and the saved directory is used by storage only once the host is composed again.
/// </summary>
public sealed class SetupAssistantDataRootTests
{
    private const long Plenty = 50L * 1024 * 1024 * 1024;

    // ── Preview: read-only evaluation ─────────────────────────────────────────────────

    [Theory]
    [InlineData("null")]
    [InlineData("{invalid")]
    public async Task UnreadableConfiguration_RefusesPreviewAndSave(string content)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnreadableConfiguration_RefusesPreviewAndSave));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var service = CreateService(config);
        await File.WriteAllTextAsync(path, content);
        service.Preview("archive").Status.Should().Be(SetupDataRootPreviewStatus.Rejected);
        var result = await service.ApplyAsync(new ApplySetupDataRootRequestDto("archive", "data", AcknowledgeConsequences: true));
        result.Applied.Should().BeFalse();
        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Theory]
    [InlineData("/etc/meridian")]
    [InlineData("../outside")]
    [InlineData("   ")]
    public async Task Preview_RejectsLocationsTheStorageWriterWouldRefuse_AndChangesNothing(string proposed)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Preview_RejectsLocationsTheStorageWriterWouldRefuse_AndChangesNothing));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var before = await File.ReadAllBytesAsync(path);

        var preview = CreateService(config).Preview(proposed);

        preview.Status.Should().Be(SetupDataRootPreviewStatus.Rejected);
        preview.Findings.Should().Contain(item => item.Id == "proposed-value" && item.Severity == SetupDataRootFindingSeverity.Blocking);
        (await File.ReadAllBytesAsync(path)).Should().Equal(before, "a preview never writes configuration");
    }

    [Fact]
    public async Task Preview_OfNewDirectory_ListsDataThatStaysBehind_AndCreatesNothing()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Preview_OfNewDirectory_ListsDataThatStaysBehind_AndCreatesNothing));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var before = await File.ReadAllBytesAsync(path);

        var preview = CreateService(config).Preview("data-archive");

        preview.Status.Should().Be(SetupDataRootPreviewStatus.NeedsAcknowledgement);
        preview.CurrentValue.Should().Be(Current(config), "the value is round-tripped to bind a later save to this preview");
        preview.ProposedDirectory.Should().Be(Path.Combine(artifacts.RootPath, "data-archive"));
        preview.RequiresHostRestart.Should().BeTrue("DataRoot is classified as a restart-host change");
        Finding(preview, "proposed-location").Severity.Should().Be(SetupDataRootFindingSeverity.Attention);
        Finding(preview, "proposed-location").Detail.Should().Contain("does not create it");
        var existing = Finding(preview, "existing-data");
        existing.Severity.Should().Be(SetupDataRootFindingSeverity.Attention);
        existing.Detail.Should().Contain("does not move them");
        existing.Items.Should().Equal("live", "workspaces");
        preview.AffectedCapabilityIds.Should().Contain(["local-workspace", "historical-research", "market-data-collection"])
            .And.NotContain("investment-accounting", "a database capability does not depend on the data directory");

        Directory.Exists(Path.Combine(artifacts.RootPath, "data-archive")).Should().BeFalse("a preview never creates directories");
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task Preview_OfAFileOrAFullDrive_IsRejected()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Preview_OfAFileOrAFullDrive_IsRejected));
        var (config, _) = await CreateInstallationAsync(artifacts.RootPath);
        await File.WriteAllTextAsync(Path.Combine(artifacts.RootPath, "not-a-directory"), "x");
        Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "small"));

        CreateService(config).Preview("not-a-directory").Status.Should().Be(SetupDataRootPreviewStatus.Rejected);
        var beneathFile = CreateService(config).Preview("appsettings.json/archive");
        beneathFile.Status.Should().Be(SetupDataRootPreviewStatus.Rejected, "a directory cannot be created beneath a file");
        Finding(beneathFile, "proposed-location").Detail.Should().Contain("cannot be created beneath it");

        CreateService(config).Preview("not-a-directory/child").Status.Should().Be(SetupDataRootPreviewStatus.Rejected);
        var full = CreateService(config, freeBytes: _ => 512L * 1024 * 1024).Preview("small");
        full.Status.Should().Be(SetupDataRootPreviewStatus.Rejected);
        Finding(full, "free-space").Detail.Should().Contain("below 2 GiB");

        var unknown = CreateService(config, freeBytes: _ => null).Preview("small");
        Finding(unknown, "free-space").Severity.Should().Be(SetupDataRootFindingSeverity.Attention,
            "unmeasured free space is never reported as sufficient");
    }

    [Fact]
    public async Task Preview_OfAnotherInstallationsDirectory_FlagsItsContents()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Preview_OfAnotherInstallationsDirectory_FlagsItsContents));
        var (config, _) = await CreateInstallationAsync(artifacts.RootPath);
        Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "other", "workspaces"));

        var preview = CreateService(config).Preview("other");

        Finding(preview, "proposed-contents").Items.Should().Equal("workspaces");
        Finding(preview, "proposed-contents").Detail.Should().Contain("Nothing in it is replaced by setup");
    }

    [Fact]
    public async Task Preview_OfTheCurrentDirectory_IsNoChange()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Preview_OfTheCurrentDirectory_IsNoChange));
        var (config, _) = await CreateInstallationAsync(artifacts.RootPath);

        CreateService(config).Preview("data").Status.Should().Be(SetupDataRootPreviewStatus.NoChange);
    }

    // ── Apply: explicit, re-checked, and data-preserving ─────────────────────────────

    [Fact]
    public async Task Apply_WithoutAcknowledgement_OrAgainstAStalePreview_IsRefusedAndLeavesConfigurationUntouched()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Apply_WithoutAcknowledgement_OrAgainstAStalePreview_IsRefusedAndLeavesConfigurationUntouched));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var before = await File.ReadAllBytesAsync(path);
        var service = CreateService(config);

        var unacknowledged = await service.ApplyAsync(new ApplySetupDataRootRequestDto("data-archive", Current(config), AcknowledgeConsequences: false));
        unacknowledged.Applied.Should().BeFalse();
        unacknowledged.Message.Should().Contain("Acknowledge");

        var stale = await service.ApplyAsync(new ApplySetupDataRootRequestDto("data-archive", "previous-root", AcknowledgeConsequences: true));
        stale.Applied.Should().BeFalse();
        stale.Message.Should().Contain("changed");

        var rejected = await service.ApplyAsync(new ApplySetupDataRootRequestDto("/var/lib/meridian", Current(config), AcknowledgeConsequences: true));
        rejected.Applied.Should().BeFalse();

        (await File.ReadAllBytesAsync(path)).Should().Equal(before, "a refused save leaves the previous working configuration in place");
    }

    [Fact]
    public async Task Apply_SavesOnlyDataRoot_MovesNoData_AndReportsThatARestartIsPending()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Apply_SavesOnlyDataRoot_MovesNoData_AndReportsThatARestartIsPending));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "data-archive"));
        var retained = Path.Combine(artifacts.RootPath, "data", "live", "AAPL.jsonl");

        var result = await CreateService(config).ApplyAsync(new ApplySetupDataRootRequestDto("data-archive", Current(config), AcknowledgeConsequences: true));

        result.Applied.Should().BeTrue(result.Message);
        result.Message.Should().Contain("no data was moved");
        result.ChangeStatus!.RequiresRestart.Should().BeTrue();
        var saved = new CoreConfigStore(path).Load();
        saved.DataRoot.Should().Be(Path.Combine(artifacts.RootPath, "data-archive"));
        (await File.ReadAllTextAsync(path)).Should().Contain("\"data-archive\"", "the accepted relative value is what is saved");
        saved.DataSource.Should().Be(DataSourceKind.Synthetic, "settings outside DataRoot are preserved");
        saved.Storage!.NamingConvention.Should().Be("ByDate");
        File.Exists(retained).Should().BeTrue("existing data stays where it was");
        Directory.EnumerateFileSystemEntries(Path.Combine(artifacts.RootPath, "data-archive")).Should().BeEmpty();
    }

    // ── Saved versus effective: the real storage consumer ────────────────────────────

    [Fact]
    public async Task SavedDataRoot_IsUsedByStorageOnlyAfterRecomposition_AndSetupProgressSurvivesUntilThen()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SavedDataRoot_IsUsedByStorageOnlyAfterRecomposition_AndSetupProgressSurvivesUntilThen));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var oldRoot = Path.Combine(artifacts.RootPath, "data");
        var newRoot = Path.Combine(artifacts.RootPath, "data-archive");
        Directory.CreateDirectory(newRoot);

        await using (var running = BuildHost(path))
        {
            var assistant = running.GetRequiredService<SetupAssistantService>();
            var firstRun = running.GetRequiredService<FirstRunExperienceService>();
            (await firstRun.CompleteAsync("operator", new CompleteFirstRunRequestDto("collect-market-data", "market-data", "sample", true)))
                .IsComplete.Should().BeTrue();
            await assistant.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("market-data", null, null));
            var progressFile = assistant.ProgressPath("operator");
            progressFile.Should().StartWith(oldRoot);

            var saved = await running.GetRequiredService<SetupDataRootService>()
                .ApplyAsync(new ApplySetupDataRootRequestDto("data-archive", Current(config), AcknowledgeConsequences: true));
            saved.Applied.Should().BeTrue(saved.Message);

            // The running host was composed with the old directory and keeps using it.
            running.GetRequiredService<StorageOptions>().RootPath.Should().Be(oldRoot);
            var pending = await assistant.GetAsync("operator");
            pending.Environment.DataRoot.Should().Be(newRoot);
            pending.Environment.EffectiveDataRoot.Should().Be(oldRoot);
            pending.Environment.DataRootChangePendingRestart.Should().BeTrue();
            var dataRoot = pending.Prerequisites.Single(item => item.Id == "data-root");
            dataRoot.Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified,
                "the host's data-root check still describes the old directory");
            dataRoot.Detail.Should().Contain("until it restarts");
            pending.Capabilities.Single(item => item.Id == "local-workspace").Status.Should().NotBe(SetupCapabilityStatus.Ready);
            pending.SelectedProfileId.Should().Be("market-data", "saving a new directory does not make progress look reset before the restart");
            assistant.ProgressPath("operator").Should().Be(progressFile);
            (await firstRun.GetAsync("operator")).IsComplete.Should().BeTrue(
                "first-run state stays with the directory the host uses, so a refresh before the restart does not send the operator back to setup");
        }

        // A recomposed host (what a restart does) builds storage from the saved setting.
        await using var restarted = BuildHost(path);
        restarted.GetRequiredService<StorageOptions>().RootPath.Should().Be(newRoot);
        var after = await restarted.GetRequiredService<SetupAssistantService>().GetAsync("operator");
        after.Environment.DataRootChangePendingRestart.Should().BeFalse();
        after.Environment.EffectiveDataRoot.Should().Be(newRoot);
        after.SelectedProfileId.Should().BeNull("progress was kept under the old directory, which was not moved");
        File.Exists(Path.Combine(oldRoot, "workspaces", "operator", "setup-assistant.json")).Should().BeTrue();
    }

    [Fact]
    public void UnreadableDataRoot_IsInvalid_NotAnEmptyFreshInstall()
    {
        var evidence = new SetupAssistantEvidence(
            new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, Plenty, "none", "synthetic",
                true, ["The data directory exists but cannot be listed, so existing data cannot be ruled out."],
                EffectiveDataRoot: "/tmp/data", DataRootAccessDenied: true),
            new Dictionary<string, SetupLifecycleCheckEvidence>
            {
                ["configuration"] = new(LifecycleCheckStatus.Passing, "Configuration loaded."),
                ["data-root"] = new(LifecycleCheckStatus.Passing, "Data root is available."),
                ["workstation-assets"] = new(LifecycleCheckStatus.Passing, "ok")
            },
            null,
            [],
            null,
            "synthetic",
            new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)));

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, DateTimeOffset.UnixEpoch);

        plan.Prerequisites.Single(item => item.Id == "data-root").Status.Should().Be(SetupPrerequisiteStatus.Invalid);
        plan.Capabilities.Single(item => item.Id == "local-workspace").Status.Should().Be(SetupCapabilityStatus.ConfigurationInvalid);
    }

    // ── Endpoints: permission and refusal semantics ──────────────────────────────────

    [Fact]
    public async Task Endpoints_RequireModifyConfig_AndReturn422ForARefusedSave()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Endpoints_RequireModifyConfig_AndReturn422ForARefusedSave));
        var (config, path) = await CreateInstallationAsync(artifacts.RootPath);
        var permissions = UserPermission.ViewDiagnostics;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(CreateService(config));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapSetupAssistantEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();

        var forbidden = await client.PostAsJsonAsync("/api/workstation/setup-assistant/data-root/preview", new SetupDataRootPreviewRequestDto("data-archive"));
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        permissions = UserPermission.ViewDiagnostics | UserPermission.ModifyConfig;
        var preview = await client.PostAsJsonAsync("/api/workstation/setup-assistant/data-root/preview", new SetupDataRootPreviewRequestDto("data-archive"));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await client.PutAsJsonAsync("/api/workstation/setup-assistant/data-root",
            new ApplySetupDataRootRequestDto("data-archive", Current(config), AcknowledgeConsequences: false));
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        new CoreConfigStore(path).Load().DataRoot.Should().Be(Path.Combine(artifacts.RootPath, "data"));
        await app.StopAsync();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────

    private static string Current(ConfigStore config) => config.CoreStore.Load().DataRoot;

    private static SetupDataRootFindingDto Finding(SetupDataRootPreviewDto preview, string id) =>
        preview.Findings.Single(item => item.Id == id);

    /// <summary>An existing installation: saved settings and retained data under <c>data/</c>.</summary>
    private static async Task<(ConfigStore Config, string Path)> CreateInstallationAsync(string root)
    {
        var path = Path.Combine(root, "appsettings.json");
        var config = new ConfigStore(path);
        await config.SaveAsync(new AppConfig(DataRoot: "data", DataSource: DataSourceKind.Synthetic, Storage: new StorageConfig(NamingConvention: "ByDate")));
        Directory.CreateDirectory(Path.Combine(root, "data", "live"));
        Directory.CreateDirectory(Path.Combine(root, "data", "workspaces"));
        await File.WriteAllTextAsync(Path.Combine(root, "data", "live", "AAPL.jsonl"), "{}");
        return (config, path);
    }

    private static SetupDataRootService CreateService(ConfigStore config, Func<string, long?>? freeBytes = null) =>
        new(config.CoreStore,
            () => config.CoreStore.GetDataRoot(),
            PathValidation.SanitizeDataRoot,
            freeBytes ?? (_ => Plenty),
            TimeProvider.System);

    /// <summary>
    /// Composes the production descriptors a host start uses: storage options from the storage
    /// feature, and the Setup Assistant and data-root services from the workstation registration.
    /// </summary>
    private static ServiceProvider BuildHost(string configPath)
    {
        var storage = new ServiceCollection();
        new StorageFeatureRegistration().Register(storage, CompositionOptions.Minimal with
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DOTNET_ENVIRONMENT"] = "Test",
                ["MERIDIAN_USE_INMEMORY_GOVERNANCE"] = "true"
            }).Build()
        });
        var workstation = new ServiceCollection();
        workstation.AddWorkstationSharedServices();

        var services = new ServiceCollection();
        services.AddLogging();
        var ui = new ConfigStore(configPath);
        services.AddSingleton(ui);
        services.AddSingleton(ui.CoreStore);
        services.Add(storage.Single(static descriptor => descriptor.ServiceType == typeof(StorageOptions)));
        services.Add(workstation.Single(static descriptor => descriptor.ServiceType == typeof(SetupAssistantService)));
        services.Add(workstation.Single(static descriptor => descriptor.ServiceType == typeof(SetupDataRootService)));
        services.Add(workstation.Single(static descriptor => descriptor.ServiceType == typeof(FirstRunExperienceService)));
        return services.BuildServiceProvider();
    }
}
