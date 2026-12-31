using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    // The contract is synthetic. The provider defines the quoted KPI as the signed
    // company figure divided by an integer scale, which can be negative.
    private static JsonObject KpiReference(string right, JsonNode? scale, decimal strike = 1.25m)
    {
        var row = Reference(strike, right);
        row["ticker"] = Ticker(strike, right, "KZCME");
        row["type"] = "binary";
        row["underlying_type"] = "kpi";
        row["underlying_ticker"] = "KZCME";
        row["primary_exchange"] = "XCBO";
        row["exercise_style"] = "european";
        row["shares_per_contract"] = 1;
        row["additional_underlyings"] = new JsonArray(new JsonObject
        {
            ["type"] = "currency",
            ["underlying"] = "USD",
            ["amount"] = 1
        });
        row["company_ticker"] = "ACME";
        row["metric"] = "Loss Per Share ($/share)";
        row["reporting_period"] = "2026Q4";
        row["report_time"] = "PM";
        row["scale"] = scale;
        return row;
    }

    private static BinarySettlementEvidence SignedValue(BinaryOptionResearchObservation contract, decimal reportedValue)
        => new(contract.NativeTicker, "ACME", contract.Kpi!.Metric, "2026Q4", Expiry, reportedValue,
            new DateTimeOffset(2026, 12, 18, 22, 0, 0, TimeSpan.Zero), new string('a', 64));

    [Theory]
    [InlineData("C", "-1.36", 1)]
    [InlineData("C", "-1.24", 0)]
    [InlineData("C", "2.51", 0)]
    [InlineData("P", "-1.36", 0)]
    [InlineData("P", "-1.24", 1)]
    [InlineData("P", "2.51", 1)]
    public async Task LossPerShare_UsesTheSignedCompanyFigureAndKeepsAnInvertedMetricResearchOnly(
        string right, string signedEarningsPerShare, int payout)
    {
        var row = KpiReference(right, -1);
        using var http = new HttpClient(Market(row, Snapshot(), single: true));
        var provider = Create(http);
        var contract = await provider.GetBinaryResearchContractAsync(row["ticker"]!.GetValue<string>());
        contract.Kpi!.Scale.Should().Be(-1m);
        contract.Strike.Should().Be(1.25m);
        contract.Threshold.Should().Be(-1.25m);
        contract.PremiumUsd(0.41m).Should().Be(0.41m);
        var evidence = SignedValue(contract, decimal.Parse(signedEarningsPerShare, CultureInfo.InvariantCulture));
        var asOf = evidence.AvailableAt;
        contract.IndicativePayoutUsd(evidence, asOf).Should().Be(payout);
        contract.IndicativePayoutUsd(evidence with { ReportedValue = -1.25m }, asOf).Should().BeNull();
        contract.IndicativePayoutUsd(evidence, asOf.AddTicks(-1)).Should().BeNull();
        contract.IndicativePayoutUsd(evidence with { Metric = "Earnings Per Share ($/share)" }, asOf).Should().BeNull();
        contract.IndicativePayoutUsd(evidence with { ReportingPeriod = "2026Q3" }, asOf).Should().BeNull();

        var standard = () => provider.GetExpirationsAsync("ACME");
        await standard.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("C", 1_000_000_000L, 1)]
    [InlineData("P", 1_000_000_000L, 0)]
    [InlineData("C", -1_000_000_000L, 0)]
    [InlineData("P", -1_000_000_000L, 1)]
    public async Task SignedScale_ComparisonIsExactOnEitherSideOfTheRawThreshold(string right, long scale, int above)
    {
        var row = KpiReference(right, scale, 115m);
        row["metric"] = scale > 0 ? "Revenue ($b)" : "Loss ($b)";
        using var http = new HttpClient(Market(row, Snapshot(), single: true));
        var contract = await Create(http).GetBinaryResearchContractAsync(row["ticker"]!.GetValue<string>());
        var raw = scale > 0 ? 115_000_000_000m : -115_000_000_000m;
        contract.Threshold.Should().Be(raw);
        var at = SignedValue(contract, raw);
        const decimal Unit = 0.00000000000000001m;
        contract.IndicativePayoutUsd(at, at.AvailableAt).Should().BeNull();
        contract.IndicativePayoutUsd(at with { ReportedValue = raw + Unit }, at.AvailableAt).Should().Be(above);
        contract.IndicativePayoutUsd(at with { ReportedValue = raw - Unit }, at.AvailableAt).Should().Be(1 - above);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("1.5")]
    [InlineData("-0.5")]
    [InlineData("1.00000000000000000000000000001")]
    [InlineData("-1.00000000000000000000000000001")]
    [InlineData("1000000000001")]
    [InlineData("-1000000000001")]
    [InlineData("-9223372036854775808")]
    [InlineData("9223372036854775808")]
    [InlineData("\"-1\"")]
    public async Task KpiScale_InvalidOrRoundedInputCannotSupportAResearchThreshold(string rawScale)
    {
        var row = KpiReference("C", JsonNode.Parse(rawScale));
        using var http = new HttpClient(Market(row, Snapshot(), single: true));
        var action = () => Create(http).GetBinaryResearchContractAsync(row["ticker"]!.GetValue<string>());
        await action.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task KpiScale_BindsTheSignToTheReferenceAndRefusesInvalidReconstitutedTerms()
    {
        var row = KpiReference("C", 1);
        using var http = new HttpClient(Market(row, Snapshot(), single: true));
        var provider = Create(http);
        var ticker = row["ticker"]!.GetValue<string>();
        var original = await provider.GetBinaryResearchContractAsync(ticker);
        row["scale"] = -1;
        var inverted = await provider.GetBinaryResearchContractAsync(ticker);
        inverted.ReferenceHash.Should().NotBe(original.ReferenceHash);
        row["scale"] = 1;
        (await provider.GetBinaryResearchContractAsync(ticker)).ReferenceHash.Should().Be(original.ReferenceHash);
        var evidence = SignedValue(original, 2m);
        foreach (var scale in new[] { 0m, 1.5m, -0.5m, decimal.MaxValue, decimal.MinValue })
        {
            var invalid = original with { Kpi = original.Kpi! with { Scale = scale } };
            invalid.IndicativePayoutUsd(evidence, evidence.AvailableAt).Should().BeNull();
        }
    }
}
