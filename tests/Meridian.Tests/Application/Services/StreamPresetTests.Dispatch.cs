using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Composition.Startup;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Services;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class StreamPresetTests
{
    [Fact]
    public void GeneratedSetup_UsesTheLocalConfigFolderWithoutShadowingAnExistingApp()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var folder = root.FullName;
            var implicitPath = Path.Combine(folder, "appsettings.json");
            var local = Path.Combine(folder, "config", "appsettings.json");
            ConfigCommands.GeneratedTarget(implicitPath, folder, null).Should().Be(local);
            ConfigCommands.GeneratedTarget(local, folder, null).Should().Be(local);
            File.WriteAllText(implicitPath, "{}");
            ConfigCommands.GeneratedTarget(implicitPath, folder, null).Should().BeNull();
            ConfigCommands.GeneratedTarget(implicitPath, folder, implicitPath).Should().Be(implicitPath);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("../appsettings.json", null, false)]
    [InlineData("../config/appsettings.json", null, false)]
    [InlineData("../config/appsettings.json", "appsettings.json", false)]
    [InlineData("../appsettings.json", "../appsettings.json", true)]
    [InlineData("config/appsettings.json", null, true)]
    [InlineData("appsettings.json", null, true)]
    public void UnattendedSetup_RequiresExplicitSelectionOutsideWorkingDirectory(string target, string? requested, bool allowed)
    {
        var folder = Path.Combine(Path.GetTempPath(), "installation", "child");
        ConfigCommands.AllowsUnattendedSetup(Path.GetFullPath(target, folder), folder, requested).Should().Be(allowed);
    }

    [Theory]
    [InlineData("--wizard")]
    [InlineData("--preset")]
    public async Task AlternateSetupFile_DoesNotTurnOnPaperOrders(string command)
    {
        var root = Directory.CreateTempSubdirectory();
        var original = NewInstallationDefaults.SearchDirectory;
        try
        {
            NewInstallationDefaults.SearchDirectory = root.FullName;
            var selected = Path.Combine(root.FullName, "selected.json");
            var output = Path.Combine(root.FullName, "candidate.json");
            var disabled = JsonSerializer.Serialize(new Dictionary<string, bool> { [NewInstallationDefaults.PaperOrdersKey] = false });
            await File.WriteAllTextAsync(selected, disabled);
            var cfg = new AppConfig(DataRoot: Path.Combine(root.FullName, "data"));
            var policy = new ProviderCredentialOwnershipPolicy(false);
            using var input = new StringReader("\n2\n" + new string('\n', 24));
            var wizard = new ConfigurationWizard(TextWriter.Null, input, policy);
            await using var config = new ConfigurationService(Logger.None, wizard, ownershipPolicy: policy);
            var registration = new ServiceCollection();
            registration.AddSingleton(policy);
            registration.AddCommandDispatchServices(cfg, selected, Logger.None, config);
            await using var services = registration.BuildServiceProvider();
            var cli = services.GetRequiredService<CommandDispatcher>();
            string[] args = command == "--wizard" ? [command, "--config", selected] :
                [command, "daytrader", "--config", selected, "--output", output];
            var result = await cli.TryDispatchAsync(args);
            result.Result.Success.Should().BeTrue();
            (await File.ReadAllTextAsync(selected)).Should().Be(disabled);
            if (command == "--wizard")
                output = Directory.GetFiles(root.FullName, "selected.*.json")
                    .Single(p => !p.EndsWith(".runtime-revision.json", StringComparison.Ordinal));
            File.Exists(output).Should().BeTrue();
            SetupReadinessCommand.ReadBrokerage(output)!.PaperOrders!.State.Should().Be(SetupPaperOrderState.PaperOrdersDisabled);
            if (command == "--wizard")
                Path.GetFileName(output).Should().StartWith("selected.meridian-local-");
        }
        finally
        {
            NewInstallationDefaults.SearchDirectory = original;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("--auto-config")]
    [InlineData("--quickstart")]
    [InlineData("--setup")]
    [InlineData("--first-run")]
    [InlineData("--wizard")]
    public async Task RegisteredSetup_RespectsTheResolvedInstallation(string command)
    {
        var root = Directory.CreateTempSubdirectory();
        var original = ConfigStore.DefaultPathResolver;
        try
        {
            var active = Path.Combine(root.FullName, "selected.json");
            var fallback = Path.Combine(root.FullName, "fallback.json");
            ConfigStore.DefaultPathResolver = () => fallback;
            var cfg = new AppConfig(DataRoot: Path.Combine(root.FullName, "data"));
            var before = JsonSerializer.Serialize(cfg, AppConfigJsonOptions.Write);
            await File.WriteAllTextAsync(active, before);
            var policy = new ProviderCredentialOwnershipPolicy(false);
            // Development, Alpaca, then defaults. Decline overwriting the selected
            // file in the interactive flow, so the alternate must live next to it.
            using var input = new StringReader("\n2\n" + new string('\n', 24));
            var wizard = new ConfigurationWizard(TextWriter.Null, input, policy);
            await using var config = new ConfigurationService(Logger.None, wizard, ownershipPolicy: policy);
            var registration = new ServiceCollection();
            registration.AddSingleton(policy);
            registration.AddCommandDispatchServices(cfg, active, Logger.None, config);
            await using var services = registration.BuildServiceProvider();
            var cli = services.GetRequiredService<CommandDispatcher>();

            foreach (var invalid in new string[][]
            {
                [command, "--config", active, "--config", fallback],
                [command, "--config"],
                [command, "--output", fallback]
            })
            {
                var refused = await cli.TryDispatchAsync(invalid);
                refused.Handled.Should().BeTrue();
                refused.Result.Success.Should().BeFalse();
                Directory.GetFiles(root.FullName).Should().Equal(active);
                (await File.ReadAllTextAsync(active)).Should().Be(before);
            }

            var result = await cli.TryDispatchAsync([command, "--config", active]);
            result.Handled.Should().BeTrue();
            result.Result.Success.Should().BeTrue();
            Directory.GetFiles(root.FullName, "fallback*").Should().BeEmpty();
            var saved = active;
            if (command == "--wizard")
            {
                (await File.ReadAllTextAsync(active)).Should().Be(before);
                saved = Directory.GetFiles(root.FullName, "selected.*.json")
                    .Single(path => !path.EndsWith(".runtime-revision.json", StringComparison.Ordinal));
                new ConfigStore(saved, policy).LoadRequired().DataSource.Should().Be(DataSourceKind.Alpaca);
            }
            else
            {
                var backup = Directory.GetFiles(root.FullName, "selected.json.backup-*").Single();
                (await File.ReadAllTextAsync(backup)).Should().Be(before);
                new ConfigStore(saved, policy).LoadRequired().DataSource.Should().Be(DataSourceKind.Synthetic);
            }
            (await File.ReadAllTextAsync(saved)).Should().NotBe(before).And.NotContain("fixture-");
        }
        finally
        {
            ConfigStore.DefaultPathResolver = original;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task RegisteredAutoConfig_CannotWeakenCredentialOwnership(bool service, bool wizard, bool store)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "active.json");
            var setup = new ConfigurationWizard(TextWriter.Null, TextReader.Null, new(wizard));
            await using var config = new ConfigurationService(Logger.None, setup, ownershipPolicy: new(service));
            var command = new ConfigCommands(config, Logger.None, new ConfigStore(path, new(store)));
            var run = () => command.ExecuteAsync(["--auto-config", "--config", path]);
            await run.Should().ThrowAsync<ProviderConfigurationCredentialException>();
            Directory.GetFiles(root.FullName).Should().BeEmpty();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("explicit")]
    [InlineData("active")]
    [InlineData("cancel")]
    [InlineData("owned")]
    [InlineData("missing-output")]
    [InlineData("blank-output")]
    [InlineData("flag-output")]
    [InlineData("inline-output")]
    [InlineData("duplicate-output")]
    [InlineData("missing-config")]
    [InlineData("blank-config")]
    [InlineData("flag-config")]
    [InlineData("inline-config")]
    [InlineData("duplicate-config")]
    [InlineData("explicit-cancel")]
    [InlineData("explicit-owned")]
    public async Task RegisteredPresetCommand_UsesOnlyTheRequestedFile(string scenario)
    {
        var root = Directory.CreateTempSubdirectory();
        var fallback = Path.Combine(root.FullName, "fallback.json");
        var active = Path.Combine(root.FullName, "active.json");
        var candidate = Path.Combine(root.FullName, "candidate.json");
        var original = ConfigStore.DefaultPathResolver;
        try
        {
            // The host supplies a resolved path. A second lookup would update another installation.
            ConfigStore.DefaultPathResolver = () => fallback;
            var cfg = new AppConfig(DataRoot: Path.Combine(root.FullName, "data"),
                Alpaca: new("fixture-manual-id", "fixture-manual-secret", Feed: "delayed_sip"));
            var json = JsonSerializer.Serialize(cfg, AppConfigJsonOptions.Write);
            await File.WriteAllTextAsync(active, json);
            await File.WriteAllTextAsync(fallback, "{}");
            await File.WriteAllTextAsync(candidate, "{}");
            var policy = new ProviderCredentialOwnershipPolicy(scenario is "owned" or "explicit-owned");
            var registration = new ServiceCollection();
            registration.AddSingleton(policy);
            await using var config = new ConfigurationService(Logger.None, ownershipPolicy: policy);
            registration.AddCommandDispatchServices(cfg, active, Logger.None, config);
            await using var services = registration.BuildServiceProvider();
            var cli = services.GetRequiredService<CommandDispatcher>();
            string[] args = scenario switch
            {
                "explicit" or "explicit-cancel" or "explicit-owned" => ["--preset", "daytrader", "--output", candidate],
                "missing-output" => ["--preset", "daytrader", "--output"],
                "blank-output" => ["--preset", "daytrader", "--output", ""],
                "flag-output" => ["--preset", "daytrader", "--output", "--config", active],
                "inline-output" => ["--preset", "daytrader", "--output=" + candidate],
                "duplicate-output" => ["--preset", "daytrader", "--output", active, "--output", candidate],
                "missing-config" => ["--preset", "daytrader", "--config"],
                "blank-config" => ["--preset", "daytrader", "--config", "  "],
                "flag-config" => ["--preset", "daytrader", "--config", "--invalid"],
                "inline-config" => ["--preset", "daytrader", "--config=" + candidate],
                "duplicate-config" => ["--preset", "daytrader", "--config", active, "--config", candidate],
                _ => ["--preset", "daytrader"]
            };
            if (scenario is "cancel" or "explicit-cancel")
            {
                var run = () => cli.TryDispatchAsync(args, new CancellationToken(true));
                await run.Should().ThrowAsync<OperationCanceledException>();
            }
            else if (scenario is "owned" or "explicit-owned")
            {
                var run = () => cli.TryDispatchAsync(args);
                await run.Should().ThrowAsync<ProviderConfigurationCredentialException>();
            }
            else
            {
                var result = await cli.TryDispatchAsync(args);
                result.Handled.Should().BeTrue();
                result.Result.Success.Should().Be(scenario is "active" or "explicit");
            }

            (await File.ReadAllTextAsync(fallback)).Should().Be("{}");
            var backups = Directory.GetFiles(root.FullName, "*.backup-*");
            if (scenario == "active")
            {
                var changed = new ConfigStore(active, policy).LoadRequired();
                changed.DataRoot.Should().Be(cfg.DataRoot);
                changed.Alpaca!.Feed.Should().Be("delayed_sip");
                changed.Alpaca.SecretKey.Should().Be("fixture-manual-secret");
                changed.Alpaca.SubscribeQuotes.Should().BeTrue();
                (await File.ReadAllTextAsync(backups.Single())).Should().Be(json);
            }
            else
                (await File.ReadAllTextAsync(active)).Should().Be(json);
            if (scenario == "explicit")
            {
                var saved = await File.ReadAllTextAsync(candidate);
                saved.Should().NotContain("fixture-");
                JsonSerializer.Deserialize<AppConfig>(saved, AppConfigJsonOptions.Read)!.DataSource.Should().Be(DataSourceKind.Alpaca);
                (await File.ReadAllTextAsync(backups.Single())).Should().Be("{}");
            }
            else
                (await File.ReadAllTextAsync(candidate)).Should().Be("{}");
            if (scenario is not ("active" or "explicit"))
                backups.Should().BeEmpty();
        }
        finally
        {
            ConfigStore.DefaultPathResolver = original;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExplicitOutput_RespectsACurrentWriterAndCancellation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "candidate.json");
            await File.WriteAllTextAsync(path, "{}");
            using var lease = await new ConfigStore(path, new(false)).AcquireWriteLeaseAsync();
            using var cancel = new CancellationTokenSource();
            var command = new ConfigPresetCommand(new AutoConfigurationService(), Logger.None, new(false));
            // Any read before the lease is granted would fail with an I/O error.
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var pending = command.ExecuteAsync(["--preset", "daytrader", "--output", path], cancel.Token);
                cancel.Cancel();
                await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>();
            }
            (await File.ReadAllTextAsync(path)).Should().Be("{}");
            Directory.GetFiles(root.FullName, "*.backup-*").Should().BeEmpty();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InPlacePreset_RestrictsExistingBackfillKeys(bool alpaca)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "active.json");
            var config = new AppConfig(Backfill: new(Providers: new(
                Alpaca: alpaca ? new(KeyId: "fixture-key", SecretKey: "fixture-legacy") : null,
                Polygon: alpaca ? null : new(ApiKey: "fixture-legacy"))));
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config, AppConfigJsonOptions.Write));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

            var store = new ConfigStore(path, new(false));
            await store.ApplyPresetAsync(c => ConfigurationPresets.ApplyPreset("daytrader", c), default);
            (await File.ReadAllTextAsync(path)).Should().Contain("fixture-legacy");
            if (OperatingSystem.IsWindows())
                new FileInfo(path).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
            else
                File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
