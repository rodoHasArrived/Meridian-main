using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Application.Wizard.Core;
using Meridian.Application.Wizard.Steps;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class StreamPresetTests
{
    [Theory]
    [InlineData("TIINGO_API_TOKEN", "FINNHUB_API_KEY", "ALPHA_VANTAGE_API_KEY", "FRED_API_KEY", "NASDAQ_DATA_LINK_API_KEY")]
    [InlineData("TIINGO_TOKEN", "MDC_FINNHUB_API_KEY", "ALPHAVANTAGE_API_KEY", "FRED__APIKEY", "NASDAQ_API_KEY")]
    [InlineData("MDC_TIINGO_TOKEN", "MDC_FINNHUB_API_KEY", "MDC_ALPHA_VANTAGE_API_KEY", "MDC_FRED_API_KEY", "MDC_NASDAQ_API_KEY")]
    [InlineData("TIINGO_API_TOKEN", "FINNHUB_API_KEY", "ALPHA_VANTAGE_API_KEY", "FRED_API_KEY", "QUANDL_API_KEY")]
    public async Task StockSetup_DoesNotExportOtherProvidersEnvironmentKeys(
        string tiingo, string finnhub, string alpha, string fred, string nasdaq)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { tiingo, finnhub, alpha, fred, nasdaq })
                Environment.SetEnvironmentVariable(name, "fixture-history-" + name);
            var source = new AutoConfigurationService().AutoConfigure().Config;
            var path = Path.Combine(root.FullName, "custom.json");
            await ConfigurationWizard.SaveGeneratedAsync(source, path, new(false), default);
            var json = await File.ReadAllTextAsync(path);
            json.Should().NotContain("fixture-history-");
            var saved = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJsonOptions.Read)!;
            var providers = ResolveCredentials(saved).Backfill!.Providers!;
            providers.Tiingo!.ApiToken.Should().Be("fixture-history-" + tiingo);
            providers.Finnhub!.ApiKey.Should().Be("fixture-history-" + finnhub);
            providers.AlphaVantage!.ApiKey.Should().Be("fixture-history-" + alpha);
            providers.Fred!.ApiKey.Should().Be("fixture-history-" + fred);
            providers.Nasdaq!.ApiKey.Should().Be("fixture-history-" + nasdaq);
            source.Backfill!.Providers!.Tiingo!.ApiToken.Should().Be("fixture-history-" + tiingo);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("ALPACA_KEY_ID", "ALPACA_SECRET_KEY", "POLYGON_API_KEY")]
    [InlineData("APCA_API_KEY_ID", "APCA_API_SECRET_KEY", "POLYGON__APIKEY")]
    [InlineData("ALPACA__KEYID", "ALPACA__SECRETKEY", "POLYGON__APIKEY")]
    [InlineData("MDC_ALPACA_KEY_ID", "MDC_ALPACA_SECRET_KEY", "MDC_POLYGON_API_KEY")]
    public async Task GeneratedFiles_KeepEnvironmentKeysOutOfStreamingAndBackfill(string key, string secret, string token)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable(key, "fixture-private-key");
        Environment.SetEnvironmentVariable(secret, "fixture-private-secret");
        Environment.SetEnvironmentVariable(token, "fixture-private-polygon");
        var config = new AutoConfigurationService().AutoConfigure().Config;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "appsettings.json");
            ConfigurationWizard.WriteConfiguration(config, path, ownershipPolicy: new(false), generated: true);
            var json = await File.ReadAllTextAsync(path);
            json.Should().NotContain("fixture-private-");
            var saved = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJsonOptions.Read)!;
            var loaded = ResolveCredentials(saved);
            loaded.Alpaca!.KeyId.Should().Be("fixture-private-key");
            loaded.Alpaca.SecretKey.Should().Be("fixture-private-secret");
            loaded.Polygon!.ApiKey.Should().Be("fixture-private-polygon");
            loaded.Backfill!.Providers!.Alpaca!.KeyId.Should().Be("fixture-private-key");
            loaded.Backfill.Providers.Alpaca.SecretKey.Should().Be("fixture-private-secret");
            loaded.Backfill.Providers.Polygon!.ApiKey.Should().Be("fixture-private-polygon");
            config.Alpaca!.SecretKey.Should().Be("fixture-private-secret");
            config.Polygon!.ApiKey.Should().Be("fixture-private-polygon");

            Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable(secret, null);
            Environment.SetEnvironmentVariable(token, null);
            var absent = ResolveCredentials(saved);
            absent.Alpaca!.KeyId.Should().BeNullOrWhiteSpace();
            absent.Alpaca.SecretKey.Should().BeNullOrWhiteSpace();
            absent.Polygon!.ApiKey.Should().BeNullOrWhiteSpace();
            absent.Backfill!.Providers!.Alpaca!.SecretKey.Should().BeNullOrWhiteSpace();
            absent.Backfill.Providers.Polygon!.ApiKey.Should().BeNullOrWhiteSpace();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(DataSourceKind.Polygon, false)]
    [InlineData(DataSourceKind.Alpaca, false)]
    [InlineData(DataSourceKind.Polygon, true)]
    [InlineData(DataSourceKind.Alpaca, true)]
    public async Task InteractiveDevelopmentFiles_PersistOnlyExplicitManualValues(DataSourceKind kind, bool manual)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        var input = "1\n\n\n";
        if (!manual)
        {
            Environment.SetEnvironmentVariable("APCA_API_KEY_ID", "fixture-private-id");
            Environment.SetEnvironmentVariable("APCA_API_SECRET_KEY", "fixture-private-secret");
            Environment.SetEnvironmentVariable("POLYGON__APIKEY", "fixture-private-polygon");
        }
        else
        {
            input = kind == DataSourceKind.Alpaca ? "1\nfixture-manual-id\nfixture-manual-secret\n\n\n"
                : "1\nfixture-manual-polygon\n\n\n";
        }

        var (context, output, source) = SetupSource(kind, input);
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
        (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var prompt = output.ToString().Split("Save this configuration");
        prompt.Should().HaveCount(2);
        prompt[0].Should().Contain(manual
            ? "Manually entered keys will be saved"
            : "Keep the selected provider's environment credentials available");

        // A key can rotate or disappear between preview and storage.
        Environment.SetEnvironmentVariable("APCA_API_KEY_ID", null);
        Environment.SetEnvironmentVariable("APCA_API_SECRET_KEY", null);
        Environment.SetEnvironmentVariable("POLYGON__APIKEY", null);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "appsettings.json");
            var step = new SaveConfigurationStep(output, new EndOfInputReader(""), path =>
                new Meridian.Application.UI.ConfigStore(path ?? file, new(false)));
            (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);

            output.ToString().Should().NotContain("fixture-");
            var body = await File.ReadAllTextAsync(file);
            body.Should().NotContain("fixture-private-");
            if (manual)
                body.Should().Contain(kind == DataSourceKind.Alpaca ? "fixture-manual-secret" : "fixture-manual-polygon");
            foreach (var path in Directory.EnumerateFiles(root.FullName, "*.json*", SearchOption.AllDirectories))
                (await File.ReadAllTextAsync(path)).Should().NotContain("fixture-private-");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("daytrader")]
    [InlineData("crypto")]
    public async Task PresetAndBackup_StoreSettingsWithoutEnvironmentCredentials(string name)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable("APCA_API_KEY_ID", "fixture-private-id");
        Environment.SetEnvironmentVariable("APCA_API_SECRET_KEY", "fixture-private-secret");
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "appsettings.json");
            var command = new Meridian.Application.Commands.ConfigPresetCommand(
                new AutoConfigurationService(), Serilog.Core.Logger.None, new(false));
            for (var i = 0; i < 3; i++)
                await command.ExecuteAsync(["--preset", name, "--output", path], default);
            var backups = Directory.GetFiles(root.FullName, "appsettings.json.backup-*");
            backups.Should().HaveCount(2);
            foreach (var file in backups.Append(path))
            {
                var json = await File.ReadAllTextAsync(file);
                json.Should().NotContain("fixture-private-");
                var loaded = ResolveCredentials(JsonSerializer.Deserialize<AppConfig>(json, AppConfigJsonOptions.Read)!);
                loaded.Alpaca!.SecretKey.Should().Be("fixture-private-secret");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DevelopmentSetup_RestrictsManualKeysAndBackup(bool keepSource)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "appsettings.json");
            await File.WriteAllTextAsync(path, "{}");
            string? protectedRules = null;
            if (OperatingSystem.IsWindows())
            {
                using var user = WindowsIdentity.GetCurrent();
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
                var info = new FileInfo(path);
                info.SetAccessControl(security);
                protectedRules = info.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            }
            else
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

            var (context, output, source) = SetupSource(DataSourceKind.Polygon, "1\nfixture-manual-key\n\n\n");
            (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
            var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
            (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
            if (!keepSource)
                context.DataSource = null;
            var save = new SaveConfigurationStep(output, new StringReader("y\n"), name =>
                new Meridian.Application.UI.ConfigStore(name ?? path, new(false)));
            (await save.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);

            var original = await File.ReadAllTextAsync(path);
            original.Should().Contain("fixture-manual-key");
            var backup = await Meridian.Application.UI.ConfigStore.BackUpForSetupAsync(path, new(false), default);
            (await File.ReadAllTextAsync(backup!)).Should().Be(original);
            if (OperatingSystem.IsWindows())
            {
                new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access)
                    .Should().Be(protectedRules);
                new FileInfo(backup!).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
            }
            else
            {
                var owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                File.GetUnixFileMode(path).Should().Be(owner);
                File.GetUnixFileMode(backup!).Should().Be(owner);
            }

            output.ToString().Should().NotContain("fixture-manual-key");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DecliningOverwrite_PreservesEachAlternateFileAndTheOriginal()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "appsettings.json");
            await File.WriteAllTextAsync(path, "{}");
            var alternates = new List<string>();
            foreach (var secret in new[] { "fixture-first", "fixture-second", "fixture-third" })
            {
                var context = new WizardContext
                {
                    FinalConfig = new AppConfig(DataSource: DataSourceKind.Polygon, Polygon: new(ApiKey: secret))
                };
                var step = new SaveConfigurationStep(TextWriter.Null, new StringReader("n\n"), alternate =>
                    new Meridian.Application.UI.ConfigStore(alternate ?? path, new(false)));
                (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
                context.SavedConfigPath.Should().NotBeNull().And.NotBe(path);
                alternates.Add(context.SavedConfigPath!);
                if (OperatingSystem.IsWindows())
                    new FileInfo(context.SavedConfigPath!).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
                else
                    File.GetUnixFileMode(context.SavedConfigPath!).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            (await File.ReadAllTextAsync(path)).Should().Be("{}");
            alternates.Should().OnlyHaveUniqueItems();
            alternates
                .Select(p => JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(p), AppConfigJsonOptions.Read)!.Polygon!.ApiKey)
                .Should().BeEquivalentTo("fixture-first", "fixture-second", "fixture-third");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Quickstart_ChecksOnlyMarketDataAndKeepsProviderErrorsPrivate(bool sandbox, bool reference, bool fail)
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.Alpaca,
            Alpaca: new("fixture-key", "fixture-secret", UseSandbox: sandbox),
            Polygon: reference ? new(ApiKey: "fixture-key") : null);
        var output = new StringWriter();
        var wizard = new ConfigurationWizard(output, new StringReader(""), new(false));
        var handler = new ReferenceHandler(fail);
        await using var service = new CredentialValidationService(new HttpClient(handler));

        await wizard.CheckQuickstartAccessAsync(config, service, default);

        if (reference)
        {
            handler.Requests.Should().Equal("GET api.polygon.io/v3/reference/tickers/AAPL");
            output.ToString().Should().Contain(fail ? "[FAIL]" : "[OK]");
        }
        else
        {
            handler.Requests.Should().BeEmpty();
        }
        output.ToString().Should().Contain("unverified").And.NotContain("fixture-");
        config.Alpaca!.SecretKey.Should().Be("fixture-secret");
    }

    [Theory]
    [InlineData("fixture-stream", 1)]
    [InlineData("fixture-history", 2)]
    public async Task Quickstart_SendsOneReferenceRequestPerDistinctKey(string historyKey, int expected)
    {
        var config = new AppConfig(DataSource: DataSourceKind.Polygon, Polygon: new("fixture-stream"),
            Backfill: new(Enabled: true, Providers: new(Polygon: new(Enabled: true, ApiKey: historyKey))));
        var handler = new ReferenceHandler(false);
        await using var service = new CredentialValidationService(new HttpClient(handler));
        var result = await service.ValidateMarketDataAsync(config, default);

        result.AllValid.Should().BeTrue();
        handler.Requests.Should().HaveCount(expected).And.OnlyContain(path =>
            path == "GET api.polygon.io/v3/reference/tickers/AAPL");
    }

    private sealed class ReferenceHandler(bool fail) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add($"{request.Method} {uri.Host}{uri.AbsolutePath}");
            if (fail)
                throw new HttpRequestException("fixture-private-response");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"OK","results":{"ticker":"AAPL"}}""")
            });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarketDataSetup_DoesNotUseBrokerageValidation(bool sandbox)
    {
        var output = new StringWriter();
        var calls = 0;
        var step = new ValidateCredentialsStep(output, new StringReader(""), new(false), (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("fixture-private-response");
        });
        var context = new WizardContext
        {
            DataSource = new DataSourceSelection
            {
                DataSource = DataSourceKind.Alpaca,
                Alpaca = new("fixture-id", "fixture-value", UseSandbox: sandbox)
            }
        };

        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);

        calls.Should().Be(0);
        output.ToString().Should().Contain("unverified").And.NotContain("fixture-");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task ReferenceCheck_CannotPrintPrivateResponseDetailsOrProveStreamingAccess(bool? ok)
    {
        var output = new StringWriter();
        var calls = 0;
        var step = new ValidateCredentialsStep(output, new StringReader("n\n"), new(false), (_, _) =>
        {
            calls++;
            if (ok is null)
                throw new InvalidOperationException("fixture-private-response");
            return Task.FromResult<CredentialValidationService.ValidationResult?>(
                new("Polygon", ok.Value, "fixture-private-message", "fixture-private-account", TimeSpan.Zero));
        });
        var context = new WizardContext
        {
            DataSource = new DataSourceSelection { DataSource = DataSourceKind.Polygon, Polygon = new("fixture-key") }
        };

        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);

        calls.Should().Be(1);
        output.ToString().Should().Contain("unverified").And.NotContain("fixture-");
    }
}
