using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Core.Config;

public sealed class AlpacaOptionsFeedConfigTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("indicative")]
    [InlineData("opra")]
    public void OptionsFeed_AcceptsOnlyDocumentedFeedsAndCompatibilityOmission(string? feed)
    {
        var options = ValidOptions() with { OptionsFeed = feed };

        new AlpacaOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("OPRA")]
    [InlineData("opra ")]
    [InlineData("delayed")]
    [InlineData("sip")]
    public void OptionsFeed_RefusesUnsupportedOrMisspelledFeedInsteadOfSubstitution(string feed)
    {
        var result = new AlpacaOptionsValidator().Validate(ValidOptions() with { OptionsFeed = feed });

        result.Errors.Should().ContainSingle(error => error.PropertyName == nameof(AlpacaOptions.OptionsFeed));
    }

    [Theory]
    [InlineData("iex")]
    [InlineData("sip")]
    [InlineData("delayed_sip")]
    public void UnderlyingFeed_IsValidatedIndependentlyOfOptionsAndStreaming(string feed)
    {
        var options = ValidOptions() with { OptionsFeed = "opra", Feed = "iex", OptionsUnderlyingFeed = feed };

        new AlpacaOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("SIP")]
    [InlineData("opra")]
    [InlineData("indicative")]
    [InlineData("boats")]
    public void UnderlyingFeed_RejectsUnsupportedValues(string? feed)
    {
        var result = new AlpacaOptionsValidator().Validate(ValidOptions() with { OptionsUnderlyingFeed = feed! });

        result.Errors.Should().ContainSingle(error => error.PropertyName == nameof(AlpacaOptions.OptionsUnderlyingFeed));
    }

    [Fact]
    public void ConfigurationRoundTrip_RetainsSeparateOptionAndUnderlyingFeeds()
    {
        var configured = new AppConfig(Alpaca: ValidOptions() with
        {
            Feed = "iex",
            OptionsFeed = "opra",
            OptionsUnderlyingFeed = "delayed_sip"
        });

        var json = JsonSerializer.Serialize(configured, AppConfigJsonOptions.Write);
        var result = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJsonOptions.Read)!;

        result.Alpaca!.Feed.Should().Be("iex");
        result.Alpaca.OptionsFeed.Should().Be("opra");
        result.Alpaca.OptionsUnderlyingFeed.Should().Be("delayed_sip");
        var schema = new ConfigJsonSchemaGenerator().GenerateSchema();
        schema["$defs"]!["AlpacaOptions"]!["properties"]!["OptionsUnderlyingFeed"]
            .Should().NotBeNull("the configuration schema must admit the persisted independent underlying feed");
    }

    private static AlpacaOptions ValidOptions() => new("synthetic-alpaca-key", "synthetic-alpaca-secret");
}
