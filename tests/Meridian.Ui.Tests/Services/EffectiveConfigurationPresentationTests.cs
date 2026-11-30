using FluentAssertions;
using Meridian.Contracts.Configuration;
using Meridian.Ui.Services.Services;

namespace Meridian.Ui.Tests.Services;

public sealed class EffectiveConfigurationPresentationTests
{
    private static readonly EffectiveConfigurationResponseDto Response = new(
        DateTimeOffset.Parse("2026-11-30T05:00:00Z"),
        "appsettings.Staging.json",
        [
            new("storage.namingConvention", "BySymbol", "default", ConfigurationChangeImpact.RestartHost),
            new("alpaca.feed", "sip", "env:MDC_ALPACA_FEED", ConfigurationChangeImpact.ReconnectProvider, "iex"),
            new("alpaca.secretKey", "[set]", "env:MDC_ALPACA_SECRET_KEY", ConfigurationChangeImpact.ReconnectProvider),
            new("pipeline.finalFlushTimeoutSeconds", "90", "overlay:appsettings.Staging.json", ConfigurationChangeImpact.RestartHost, "30"),
            new("dataRoot", "data", "config", ConfigurationChangeImpact.RestartHost)
        ],
        []);

    [Theory]
    [InlineData("default", EffectiveConfigurationSourceKind.Default, "Default", null)]
    [InlineData("config", EffectiveConfigurationSourceKind.ConfigFile, "Config file", null)]
    [InlineData("env:MDC_ALPACA_FEED", EffectiveConfigurationSourceKind.EnvironmentVariable, "Environment variable", "MDC_ALPACA_FEED")]
    [InlineData("overlay:appsettings.Staging.json", EffectiveConfigurationSourceKind.OverlayFile, "Overlay file", "appsettings.Staging.json")]
    public void DescribeSource_MatchesBrowserLabels(string source, EffectiveConfigurationSourceKind kind, string label, string? origin)
    {
        EffectiveConfigurationPresentation.DescribeSource(source)
            .Should().Be(new EffectiveConfigurationSourceDescription(kind, label, origin));
    }

    [Fact]
    public void BuildRows_ShowsRunningValueReplacedValueAndEnvironmentNote()
    {
        var feed = EffectiveConfigurationPresentation.BuildRows(Response, [], null)
            .Single(row => row.Key == "alpaca.feed");

        feed.Value.Should().Be("sip");
        feed.ReplacedText.Should().Be("Replaces iex");
        feed.SourceLabel.Should().Be("Environment variable");
        feed.SourceOrigin.Should().Be("MDC_ALPACA_FEED");
        feed.SourceNote.Should().Be(EffectiveConfigurationPresentation.EnvironmentOverrideNote);
        feed.ImpactLabel.Should().Be("Provider reconnect");
    }

    [Fact]
    public void BuildRows_NeverShowsAReplacedValueForASecret()
    {
        var secret = EffectiveConfigurationPresentation.BuildRows(Response, [], null)
            .Single(row => row.Key == "alpaca.secretKey");

        secret.Value.Should().Be("[set]");
        secret.ReplacedText.Should().BeEmpty();
    }

    [Fact]
    public void BuildRows_FiltersBySettingValueOrSourceAndOrdersBySection()
    {
        EffectiveConfigurationPresentation.BuildRows(Response, [], null).Select(row => row.Key).Should().Equal(
            "alpaca.feed", "alpaca.secretKey", "dataRoot", "pipeline.finalFlushTimeoutSeconds", "storage.namingConvention");
        EffectiveConfigurationPresentation.BuildRows(Response, [], "overlay").Select(row => row.Key)
            .Should().Equal("pipeline.finalFlushTimeoutSeconds");
        EffectiveConfigurationPresentation.BuildRows(Response, [], "  SIP ").Select(row => row.Key)
            .Should().Equal("alpaca.feed");
    }

    [Fact]
    public void BuildRows_MarksPendingSettingsBySectionPrefixInEitherDirection()
    {
        var rows = EffectiveConfigurationPresentation.BuildRows(Response, ["alpaca"], null);

        rows.Where(row => row.IsPending).Select(row => row.Key).Should().Equal("alpaca.feed", "alpaca.secretKey");
        EffectiveConfigurationPresentation.IsPendingPath("alpaca", ["alpaca.feed"]).Should().BeTrue();
        EffectiveConfigurationPresentation.IsPendingPath("alpacaExtra.feed", ["alpaca"]).Should().BeFalse();
    }

    [Fact]
    public void Summary_CountsOverridesAndNamesTheOverlay()
    {
        EffectiveConfigurationPresentation.Summary(Response, 2)
            .Should().Be("2 of 5 settings · 3 overridden outside the saved file · overlay appsettings.Staging.json");
    }
}
