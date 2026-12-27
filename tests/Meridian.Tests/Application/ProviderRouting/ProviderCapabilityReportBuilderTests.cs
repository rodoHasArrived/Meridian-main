using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Config.Credentials;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Services;
using Meridian.Infrastructure.Adapters.Core;
using Xunit;
using WizardProviderRegistry = Meridian.Application.Wizard.Metadata.ProviderRegistry;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// The provider capability report separates what this build implements from whether the
/// credentials its adapters read are present, and is the one source the CLI, provider help and
/// the credential-status diagnostics consult.
/// </summary>
public sealed class ProviderCapabilityReportBuilderTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(static v => v.Name, static v => v.Value, StringComparer.Ordinal);
        return name => map.TryGetValue(name, out var value) ? value : null;
    }

    private static ProviderCapabilityReportEntry Provider(ProviderCapabilityReport report, string providerId)
        => report.Providers.Single(provider => provider.ProviderId == providerId);

    [Fact]
    public void Build_ListsEveryMatrixProvider_WithSurfacesMatchingTheBrowserMatrix()
    {
        var report = ProviderCapabilityReportBuilder.Build(Env());
        var matrix = new ProviderInstrumentCapabilityMatrixService().GetMatrix();

        report.Providers.Select(static provider => provider.ProviderId)
            .Should().Equal(matrix.Providers.Select(static row => row.ProviderId));

        foreach (var row in matrix.Providers)
        {
            var entry = Provider(report, row.ProviderId);
            entry.Surfaces.Any(static s => s.Surface == ProviderCapabilitySurface.Streaming).Should().Be(row.Surfaces.Streaming, row.ProviderId);
            entry.Surfaces.Any(static s => s.Surface == ProviderCapabilitySurface.Historical).Should().Be(row.Surfaces.Historical, row.ProviderId);
            entry.Surfaces.Any(static s => s.Surface == ProviderCapabilitySurface.Brokerage).Should().Be(row.Surfaces.Brokerage, row.ProviderId);

            var historical = entry.Surfaces.SingleOrDefault(static s => s.Surface == ProviderCapabilitySurface.Historical);
            if (historical is not null)
            {
                historical.InstrumentTypes.Should().Equal(row.Cells.Where(static c => c.Backfill).Select(static c => c.InstrumentType), row.ProviderId);
            }
        }
    }

    [Fact]
    public void Build_OptionsChainSurface_IsLimitedToOptionInstrumentTypes()
    {
        var polygon = Provider(ProviderCapabilityReportBuilder.Build(Env()), "polygon");

        var options = polygon.Surfaces.Single(static s => s.Surface == ProviderCapabilitySurface.OptionsChain);
        options.InstrumentTypes.Should().NotBeEmpty()
            .And.NotContain("Equity")
            .And.OnlyContain(static type => type.Contains("Option"));
    }

    [Fact]
    public void Build_AlpacaWithOnlyKeyId_IsIncomplete_AndBothCredentialsMakeItPresent()
    {
        var keyOnly = Provider(ProviderCapabilityReportBuilder.Build(Env(("ALPACA_KEY_ID", "k"))), "alpaca");
        keyOnly.CredentialState.Should().Be(ProviderCredentialState.CredentialsIncomplete);
        keyOnly.Credentials.Single(static c => c.Name == "ALPACA_SECRET_KEY").Present.Should().BeFalse();
        keyOnly.Surfaces.Single(static s => s.Surface == ProviderCapabilitySurface.Historical).MissingCredentials
            .Should().Equal("ALPACA_SECRET_KEY");

        // APCA_* are the names the Alpaca adapter itself also reads.
        var both = Provider(ProviderCapabilityReportBuilder.Build(Env(("APCA_API_KEY_ID", "k"), ("APCA_API_SECRET_KEY", "s"))), "alpaca");
        both.CredentialState.Should().Be(ProviderCredentialState.CredentialsPresent);

        Provider(ProviderCapabilityReportBuilder.Build(Env()), "alpaca")
            .CredentialState.Should().Be(ProviderCredentialState.CredentialsMissing);
    }

    [Fact]
    public void Build_NasdaqKey_BlocksOnlyTheSurfaceThatNeedsIt()
    {
        // Backfill and corporate actions work anonymously; dataset search needs the key.
        var withoutKey = Provider(ProviderCapabilityReportBuilder.Build(Env()), "nasdaq");
        withoutKey.CredentialState.Should().Be(ProviderCredentialState.CredentialsIncomplete);
        withoutKey.Surfaces.Single(static s => s.Surface == ProviderCapabilitySurface.Historical).MissingCredentials.Should().BeEmpty();
        withoutKey.Surfaces.Single(static s => s.Surface == ProviderCapabilitySurface.SymbolSearch).MissingCredentials
            .Should().Equal("NASDAQ_DATA_LINK_API_KEY");
        withoutKey.Credentials.Single().RequiredFor.Should().Equal(ProviderCapabilitySurface.SymbolSearch);

        var withKey = Provider(ProviderCapabilityReportBuilder.Build(Env(("NASDAQ__APIKEY", "n"))), "nasdaq");
        withKey.CredentialState.Should().Be(ProviderCredentialState.CredentialsPresent);
        withKey.Surfaces.Should().OnlyContain(static s => s.MissingCredentials.Count == 0);
    }

    [Fact]
    public void Build_StooqNeedsNoCredentials_AndIbkrStatesWhatIsNotChecked()
    {
        var report = ProviderCapabilityReportBuilder.Build(Env());

        Provider(report, "stooq").CredentialState.Should().Be(ProviderCredentialState.NoCredentialsRequired);
        Provider(report, "ibkr").UncheckedPrerequisites.Should().Contain(static note => note.Contains("TWS"));
        Provider(report, "alpaca").UncheckedPrerequisites.Should().Contain(static note => note.Contains("live execution"));
        report.EvidenceScope.Should().Contain("not verified");
    }

    [Fact]
    public void Build_NeverSerializesCredentialValues()
    {
        const string secret = "sk-live-do-not-print-0123456789";
        var report = ProviderCapabilityReportBuilder.Build(Env(("POLYGON_API_KEY", secret), ("ALPACA_SECRET_KEY", secret)));

        JsonSerializer.Serialize(report).Should().NotContain(secret);
        Provider(report, "polygon").CredentialState.Should().Be(ProviderCredentialState.CredentialsPresent);
    }

    [Fact]
    public void Build_BlankVariable_DoesNotCountAsPresent()
    {
        Provider(ProviderCapabilityReportBuilder.Build(Env(("POLYGON_API_KEY", "   "))), "polygon")
            .CredentialState.Should().Be(ProviderCredentialState.CredentialsMissing);
    }

    [Fact]
    public void WizardProviderRegistry_AgreesWithTheCapabilityCatalog()
    {
        foreach (var wizard in WizardProviderRegistry.All)
        {
            var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors
                .SingleOrDefault(item => ProviderIdentity.EqualsId(item.ProviderId, wizard.Name));
            descriptor.Should().NotBeNull($"setup wizard provider '{wizard.Name}' must be a catalogued provider family");

            wizard.Capabilities.Contains("RealTime").Should().Be(descriptor!.HasStreaming,
                $"the wizard's RealTime tag for '{wizard.Name}' must match the catalog's streaming adapter");
            wizard.Capabilities.Contains("Historical").Should().Be(descriptor.HasHistorical,
                $"the wizard's Historical tag for '{wizard.Name}' must match the catalog's historical adapter");

            var wizardVariables = wizard.RequiredEnvVars.Concat(wizard.AlternativeEnvVars).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var credential in ProviderCapabilityReportBuilder.GetCredentialDeclarations(descriptor))
            {
                credential.EnvironmentVariables.Should().Contain(variable => wizardVariables.Contains(variable),
                    $"the wizard must recognise a variable the '{wizard.Name}' adapter reads for {credential.Name}");
            }
        }
    }

    [Fact]
    public void CredentialStatus_UsesTheVariablesTheAdaptersRead()
    {
        var nasdaq = ProviderCredentialResolver.GetCredentialStatus(Env(("NASDAQ_DATA_LINK_API_KEY", "n")));
        nasdaq["Nasdaq"].Should().BeTrue("the Nasdaq adapter reads NASDAQ_DATA_LINK_API_KEY");

        var alpacaKeyOnly = ProviderCredentialResolver.GetCredentialStatus(Env(("ALPACA_KEY_ID", "k")));
        alpacaKeyOnly["Alpaca"].Should().BeFalse("Alpaca needs both the key id and the secret");

        var alpacaBoth = ProviderCredentialResolver.GetCredentialStatus(Env(("ALPACA_KEY_ID", "k"), ("ALPACA_SECRET_KEY", "s")));
        alpacaBoth["Alpaca"].Should().BeTrue();

        var messaging = ProviderCredentialResolver.GetCredentialStatus(Env(("RABBITMQ_PASSWORD", "p")));
        messaging["RabbitMQ"].Should().BeTrue();
        messaging["Polygon"].Should().BeFalse();
    }

    [Fact]
    public void WizardDetection_OneAlternativeCannotSatisfyBothAlpacaVariables()
    {
        var alpaca = WizardProviderRegistry.Get("Alpaca")!;

        var keyOnly = AutoConfigurationService.CheckCredentials(alpaca, Env(("MDC_ALPACA_KEY_ID", "k")));
        keyOnly.HasCredentials.Should().BeFalse();
        keyOnly.Missing.Should().Equal("ALPACA_SECRET_KEY");

        AutoConfigurationService.CheckCredentials(alpaca, Env(("MDC_ALPACA_KEY_ID", "k"), ("MDC_ALPACA_SECRET_KEY", "s")))
            .HasCredentials.Should().BeTrue();

        var nasdaq = WizardProviderRegistry.Get("NasdaqDataLink")!;
        AutoConfigurationService.CheckCredentials(nasdaq, Env(("NASDAQ_DATA_LINK_API_KEY", "n")))
            .HasCredentials.Should().BeTrue("the adapter's own variable must count as configured");
        AutoConfigurationService.CheckCredentials(nasdaq, Env(("QUANDL_API_KEY", "n")))
            .HasCredentials.Should().BeTrue("older names stay accepted");
    }
}
