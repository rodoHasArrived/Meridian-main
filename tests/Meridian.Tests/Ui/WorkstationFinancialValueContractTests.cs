using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Tests.Ui;

public sealed class WorkstationFinancialValueContractTests
{
    private static readonly JsonSerializerOptions Options = UiEndpoints.CreateEndpointJsonOptions();
    private sealed record LegacyCard(string Id, string Label, string Value, string Delta, string Tone);

    [Fact]
    public void PartialValuation_MatchesBrowserFixture_AndLegacyClientsCanStillReadTheDisplay()
    {
        var card = new WorkstationMetricCard("portfolio-exposure", "Gross exposure", "Partial valuation", "", "warning",
            FinancialValue: new("9007199254740993.01", "EUR", "GrossExposure", new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero),
                WorkstationFinancialAvailability.Partial, 2, 3, "One mark missing"));
        var json = JsonSerializer.Serialize(card, Options);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        var fixture = File.ReadAllText(Path.Combine(root!.FullName,
            "src", "Meridian.Ui", "dashboard", "src", "test", "fixtures", "financial-value.host.json"));
        JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(fixture)).Should().BeTrue();
        JsonSerializer.Deserialize<WorkstationMetricCard>(fixture, Options).Should().Be(card);

        var legacy = JsonSerializer.Deserialize<LegacyCard>(json, Options);
        legacy.Should().Be(new LegacyCard("portfolio-exposure", "Gross exposure", "Partial valuation", "", "warning"));
        var restored = JsonSerializer.Deserialize<WorkstationMetricCard>(JsonSerializer.Serialize(legacy, Options), Options);
        restored!.FinancialValue.Should().BeNull();
        restored.Value.Should().Be("Partial valuation");
    }

    [Fact]
    public void RetainedDecimals_PreserveScaleAndSign_WithoutInventingCurrencyOrTime()
    {
        var values = new[]
        {
            WorkstationFinancialValueDto.FromDecimal(9007199254740993.01m, "Cash", "EUR"),
            WorkstationFinancialValueDto.FromDecimal(-12500.75m, "Cash", "USD"),
            WorkstationFinancialValueDto.FromDecimal(0.1234567890123456789012345678m, "SignedQuantity"),
            WorkstationFinancialValueDto.FromDecimal(0.00m, "Cash"),
            WorkstationFinancialValueDto.FromDecimal(null, "Cash", unavailableReason: "No balance")
        };
        var json = JsonSerializer.Serialize(values, Options);
        var read = JsonSerializer.Deserialize<WorkstationFinancialValueDto[]>(json, Options)!;
        read.Select(v => v.ExactValue).Should().Equal("9007199254740993.01", "-12500.75", "0.1234567890123456789012345678", "0.00", null);
        read[3].Availability.Should().Be(WorkstationFinancialAvailability.Complete);
        read[3].Currency.Should().BeNull();
        read[4].Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        read[4].UnavailableReason.Should().Be("No balance");
        read.Should().OnlyContain(v => v.ObservedAtUtc == null);
    }

    [Fact]
    public void StaleEvidence_PreservesSignedZeroAndNormalizesKnownCurrencyAndObservation()
    {
        var stale = new WorkstationFinancialValueDto("-0.00", " eur ", "Cash",
            new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.FromHours(-5)), WorkstationFinancialAvailability.Stale);
        var json = JsonSerializer.Serialize(stale, Options);
        var retained = JsonSerializer.Deserialize<WorkstationFinancialValueDto>(json, Options)!;
        retained.ExactValue.Should().Be("-0.00");
        retained.Currency.Should().Be("EUR");
        retained.ObservedAtUtc!.Value.Offset.Should().Be(TimeSpan.Zero);
        retained.ObservedAtUtc.Value.Hour.Should().Be(21);
        retained.Availability.Should().Be(WorkstationFinancialAvailability.Stale);
        WorkstationFinancialValueDto.FromDecimal(10m, "Cash", "$").Currency.Should().BeNull();
    }

    [Theory]
    [InlineData("1e3")]
    [InlineData("+12")]
    [InlineData("0.")]
    [InlineData("00.50")]
    [InlineData("1,000")]
    [InlineData("12\n")]
    [InlineData(null)]
    public void Complete_RejectsMissingOrNoncanonicalDecimals(string? exact)
    {
        Action create = () => _ = new WorkstationFinancialValueDto(exact, "USD", "Cash", null,
            WorkstationFinancialAvailability.Complete);
        create.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("""{"exactValue":9007199254740993,"availability":"Complete"}""")]
    [InlineData("""{"exactValue":"0","availability":"Healthy"}""")]
    [InlineData("""{"exactValue":"0","availability":2}""")]
    public void WireReader_RejectsLossyNumbersAndUnsupportedStates(string json)
    {
        Action read = () => JsonSerializer.Deserialize<WorkstationFinancialValueDto>(json, Options);
        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData(WorkstationFinancialAvailability.Complete, 1, 2)]
    [InlineData(WorkstationFinancialAvailability.Partial, 2, 2)]
    [InlineData(WorkstationFinancialAvailability.Partial, 0, 2)]
    [InlineData(WorkstationFinancialAvailability.Partial, null, null)]
    [InlineData(WorkstationFinancialAvailability.Unavailable, null, null)]
    [InlineData(WorkstationFinancialAvailability.Stale, 3, 2)]
    public void RejectsContradictoryCoverage(WorkstationFinancialAvailability state, int? covered, int? total)
    {
        Action create = () => _ = new WorkstationFinancialValueDto("1.00", "USD", "Exposure", null, state, covered, total);
        create.Should().Throw<ArgumentException>();
    }
}
