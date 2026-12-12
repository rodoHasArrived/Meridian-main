using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Platform.Results;
using Xunit;

namespace Meridian.Tests.Application.Commands;

public sealed class ProviderCapabilitiesCommandTests
{
    private static async Task<(CliResult Result, string Output, string Error)> RunAsync(
        string[] args,
        params (string Name, string Value)[] environment)
    {
        var map = environment.ToDictionary(static v => v.Name, static v => v.Value);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var command = new ProviderCapabilitiesCommand(name => map.GetValueOrDefault(name), output, error);
        var result = await command.ExecuteAsync(args);
        return (result, output.ToString(), error.ToString());
    }

    [Fact]
    public void CanHandle_OnlyItsOwnFlag()
    {
        var command = new ProviderCapabilitiesCommand();
        command.CanHandle(["--provider-capabilities"]).Should().BeTrue();
        command.CanHandle(["--detect-providers"]).Should().BeFalse();
    }

    [Fact]
    public async Task BondHistorical_ListsOnlyProvidersThatBackfillBonds()
    {
        var (result, output, _) = await RunAsync(["--provider-capabilities", "--instrument-type", "bond", "--capability", "historical", "--json"]);

        result.Success.Should().BeTrue();
        using var json = JsonDocument.Parse(output);
        var providers = json.RootElement.GetProperty("providers").EnumerateArray().ToArray();
        providers.Select(static p => p.GetProperty("providerId").GetString()).Should().Contain("ibkr").And.NotContain("alpaca");
        foreach (var provider in providers)
        {
            var surfaces = provider.GetProperty("surfaces").EnumerateArray().ToArray();
            surfaces.Should().ContainSingle();
            surfaces[0].GetProperty("surface").GetString().Should().Be("Historical");
            surfaces[0].GetProperty("instrumentTypes").EnumerateArray().Select(static t => t.GetString()).Should().Contain("Bond");
        }
    }

    [Fact]
    public async Task TextOutput_ShowsCredentialStateWithoutValues()
    {
        const string secret = "polygon-secret-value-42";
        var (result, output, _) = await RunAsync(["--provider-capabilities", "--capability", "options-chain"], ("POLYGON_API_KEY", secret));

        result.Success.Should().BeTrue();
        output.Should().Contain("polygon").And.Contain("[credentials set, not verified]");
        output.Should().Contain("Options chain:");
        output.Should().NotContain(secret);
        output.Should().Contain("not verified");
    }

    [Fact]
    public async Task TextOutput_MarksOnlyTheCapabilityThatNeedsAMissingCredential()
    {
        var (_, output, _) = await RunAsync(["--provider-capabilities", "--instrument-type", "Commodity"]);

        var nasdaqBlock = output[output.IndexOf("  nasdaq", StringComparison.Ordinal)..];
        nasdaqBlock = nasdaqBlock[..nasdaqBlock.IndexOf("\n\n", StringComparison.Ordinal)];
        nasdaqBlock.Should().Contain("[credentials incomplete]");
        nasdaqBlock.Split('\n').Single(static line => line.Contains("Symbol search:")).Should().Contain("[needs NASDAQ_DATA_LINK_API_KEY]");
        nasdaqBlock.Split('\n').Single(static line => line.Contains("Historical:")).Should().NotContain("[needs");
    }

    [Fact]
    public async Task UnknownInstrumentType_FailsAndListsValidTypes()
    {
        var (result, output, error) = await RunAsync(["--provider-capabilities", "--instrument-type", "Pokemon"]);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorCode.ValidationFailed);
        output.Should().BeEmpty();
        error.Should().Contain("Valid instrument types:").And.Contain("Bond");
    }

    [Fact]
    public async Task UnknownCapability_FailsAndListsValidCapabilities()
    {
        var (result, _, error) = await RunAsync(["--provider-capabilities", "--capability", "teleport"]);

        result.Error.Should().Be(ErrorCode.ValidationFailed);
        error.Should().Contain("Valid capabilities:").And.Contain("corporate-actions");
    }

    [Fact]
    public async Task NoMatch_PointsToOtherCapabilitiesForThatInstrument()
    {
        // No catalogued family streams bonds, but bonds can be backfilled.
        var (result, output, _) = await RunAsync(["--provider-capabilities", "--instrument-type", "Bond", "--capability", "streaming"]);

        result.Success.Should().BeTrue();
        output.Should().Contain("No catalogued provider implements streaming on Bond.");
        output.Should().Contain("Other Bond capabilities:").And.Contain("ibkr (Historical)");
    }

    [Theory]
    [InlineData("terms", "AdapterDeclared")]
    [InlineData("ExecutableQuotes", "Unsupported")]
    public async Task BondDesk_SeparatesReferenceTermsFromExecutableQuotes(string task, string expected)
    {
        var (result, output, _) = await RunAsync(["--provider-capabilities", "--fixed-income-task", task, "--json"]);

        result.Success.Should().BeTrue();
        using var json = JsonDocument.Parse(output);
        var ibkr = json.RootElement.GetProperty("providers").EnumerateArray()
            .Single(row => row.GetProperty("providerId").GetString() == "ibkr");
        ibkr.GetProperty("adapterSupport").GetString().Should().Be(expected);
        ibkr.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        json.RootElement.GetProperty("evidenceScope").GetString().Should().Contain("unchecked");
    }

    [Fact]
    public async Task CurveResearch_TextReportExplainsFredInputLimitations()
    {
        var (result, output, _) = await RunAsync(["--provider-capabilities", "--fixed-income-task", "curves"]);
        result.Success.Should().BeTrue();
        output.Should().Contain("Fixed-income task: Curves").And.Contain("fred: AdapterDeclared")
            .And.Contain("construction method").And.Contain("unchecked");
    }

    [Theory]
    [InlineData("--fixed-income-task")]
    [InlineData("--fixed-income-task", "MadeUp")]
    [InlineData("--fixed-income-task", "Terms", "--capability", "streaming")]
    public async Task InvalidTaskQuery_FailsWithoutWritingAReport(params string[] options)
    {
        var (result, output, error) = await RunAsync(["--provider-capabilities", .. options]);
        result.Error.Should().Be(ErrorCode.ValidationFailed);
        output.Should().BeEmpty();
        error.Should().Contain("fixed-income");
    }

    [Fact]
    public void ProvidersHelp_IsGeneratedFromTheCatalog()
    {
        var help = HelpCommand.BuildProvidersHelp();

        help.Should().Contain("HISTORICAL:").And.Contain("twelvedata").And.Contain("robinhood");
        help.Should().Contain("--provider-capabilities");
        help.Should().NotContain("full L2", "the hand-written streaming list is replaced by catalog output");
    }
}
