using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;

namespace Meridian.Tests.Application.Integrations;

/// <summary>
/// Pins the one transform table and the one JSON record mapping that the manual CSV dry run, the
/// REST dry run, and quarantine replay share. Before they were shared, replay honored
/// <c>trimUppercase</c> and the two dry runs passed the value through untouched, so a replayed
/// record could be mapped differently from the run that first received it.
/// </summary>
public sealed class ProviderIntegrationJsonMappingTests
{
    private static FieldMappingDto Mapping(
        string sourcePath,
        string targetField,
        string? transform = null,
        bool required = false,
        string? defaultValue = null,
        string? constantValue = null,
        params (string Key, string Value)[] parameters) =>
        new(
            ProviderCapabilityKindDto.Positions,
            sourcePath,
            targetField,
            transform is null
                ? null
                : new TransformRuleDto(
                    transform,
                    parameters.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal)),
            required,
            ProviderMappingConfidenceDto.Approved,
            defaultValue,
            constantValue);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static object? Apply(string value, string transform, List<ValidationIssueDto> issues) =>
        ProviderIntegrationFieldTransforms.Apply(
            value,
            Mapping("$.value", "value", transform),
            static _ => null,
            issues);

    // --- Transform table ----------------------------------------------------

    [Theory]
    [InlineData("uppercase")]
    [InlineData("trimUppercase")]
    [InlineData("TRIMUPPERCASE")]
    [InlineData("  uppercase  ")]
    public void Apply_UppercaseAliases_TrimAndUpperCase(string transform)
    {
        var issues = new List<ValidationIssueDto>();

        Apply("  9128285m8 ", transform, issues).Should().Be("9128285M8");
        issues.Should().BeEmpty();
    }

    [Theory]
    [InlineData("lowercase")]
    [InlineData("trimLowercase")]
    public void Apply_LowercaseAliases_TrimAndLowerCase(string transform)
    {
        Apply("  USD ", transform, []).Should().Be("usd");
    }

    [Theory]
    [InlineData("decimal")]
    [InlineData("decimalParsing")]
    public void Apply_DecimalAliases_ParseToDecimal(string transform)
    {
        Apply("1,250.50", transform, []).Should().Be(1250.50m);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("dateParsing")]
    [InlineData("isoDate")]
    public void Apply_DateAliases_RenderIsoDate(string transform)
    {
        Apply("2026-06-30T00:00:00Z", transform, []).Should().Be("2026-06-30");
    }

    [Fact]
    public void Apply_Trim_OnlyTrims()
    {
        Apply("  Mixed Case ", "trim", []).Should().Be("Mixed Case");
    }

    [Fact]
    public void Apply_NoTransform_ReturnsTheValueUnchanged()
    {
        ProviderIntegrationFieldTransforms.Apply("  raw ", Mapping("$.value", "value"), static _ => null, [])
            .Should().Be("  raw ");
    }

    // Pins existing behavior rather than endorsing it: a transform name the table does not list is
    // not rejected, on any import path.
    [Fact]
    public void Apply_UnlistedTransform_ReturnsTheValueUnchanged()
    {
        var issues = new List<ValidationIssueDto>();

        Apply("  raw ", "parseDecimal", issues).Should().Be("  raw ");
        issues.Should().BeEmpty();
    }

    [Fact]
    public void Apply_InvalidDecimal_RecordsTheIssueAndReturnsNull()
    {
        var issues = new List<ValidationIssueDto>();

        Apply("not-a-number", "decimal", issues).Should().BeNull();
        issues.Should().ContainSingle().Which.Code.Should().Be("transform.decimal.invalid");
    }

    [Fact]
    public void Apply_SignedAmount_ReadsTheConditionThroughTheCallersRecord()
    {
        var mapping = Mapping(
            "$.amount",
            "amount.value",
            "signedAmount",
            parameters: [("conditionSourcePath", "$.side"), ("negativeValues", "DEBIT,SELL")]);

        ProviderIntegrationFieldTransforms.Apply("125.00", mapping, path => path == "$.side" ? "debit" : null, [])
            .Should().Be(-125.00m);
        ProviderIntegrationFieldTransforms.Apply("125.00", mapping, static _ => "CREDIT", [])
            .Should().Be(125.00m);
    }

    [Fact]
    public void MapEnum_TriesTheTrimmedValueThenItsUpperCaseForm()
    {
        var mapping = Mapping("$.type", "type", "enum", parameters: [("BUY", "Purchase"), ("div", "Dividend")]);
        var issues = new List<ValidationIssueDto>();

        ProviderIntegrationFieldTransforms.MapEnum(" buy ", mapping, issues).Should().Be("Purchase");
        ProviderIntegrationFieldTransforms.MapEnum("div", mapping, issues).Should().Be("Dividend");
        issues.Should().BeEmpty();

        ProviderIntegrationFieldTransforms.MapEnum("DIV", mapping, issues).Should().BeNull();
        issues.Should().ContainSingle().Which.Code.Should().Be("transform.enum.unmapped");
    }

    // --- Source paths -------------------------------------------------------

    [Theory]
    [InlineData("$.account_id", "account_id")]
    [InlineData("  $.security.cusip ", "security.cusip")]
    [InlineData("$['Market Value']", "Market Value")]
    [InlineData("quantity", "quantity")]
    public void NormalizeSourcePath_StripsRootNotation(string sourcePath, string expected)
    {
        ProviderIntegrationJsonMapping.NormalizeSourcePath(sourcePath).Should().Be(expected);
    }

    [Fact]
    public void ReadJsonString_KeepsRawNumberTextAndTreatsStructuresAsAbsent()
    {
        var record = Json("""{"qty":100.2500,"flag":true,"name":"Fund A","nested":{"cusip":"9128285M8"},"list":[1],"none":null}""");

        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.qty").Should().Be("100.2500");
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.flag").Should().Be(bool.TrueString);
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.name").Should().Be("Fund A");
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.nested.cusip").Should().Be("9128285M8");
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.nested").Should().BeNull();
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.list").Should().BeNull();
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.none").Should().BeNull();
        ProviderIntegrationJsonMapping.ReadJsonString(record, "$.missing.child").Should().BeNull();
    }

    [Fact]
    public void ExtractRecords_ReturnsArrayElementsASingleObjectOrNothing()
    {
        var body = Json("""{"data":{"positions":[{"id":1},{"id":2}],"account":{"id":"A"},"count":2}}""");

        ProviderIntegrationJsonMapping.ExtractRecords(body, "$.data.positions").Should().HaveCount(2);
        ProviderIntegrationJsonMapping.ExtractRecords(body, "$.data.account").Should().ContainSingle();
        ProviderIntegrationJsonMapping.ExtractRecords(body, "$.data.count").Should().BeEmpty();
        ProviderIntegrationJsonMapping.ExtractRecords(body, "$.data.missing").Should().BeEmpty();
        ProviderIntegrationJsonMapping.ExtractRecords(body, "$").Should().ContainSingle();
        ProviderIntegrationJsonMapping.ExtractRecords(Json("""[{"id":1},{"id":2},{"id":3}]"""), "").Should().HaveCount(3);
    }

    // --- Record mapping -----------------------------------------------------

    [Fact]
    public void MapJsonRecord_AppliesTransformsAndWritesNestedTargets()
    {
        var record = Json("""{"cusip":" 9128285m8 ","quantity":"1,000.5","currency":"usd"}""");
        var issues = new List<ValidationIssueDto>();

        var mapped = ProviderIntegrationJsonMapping.MapJsonRecord(
            record,
            [
                Mapping("$.cusip", "security.cusip", "trimUppercase", required: true),
                Mapping("$.quantity", "quantity", "decimal", required: true),
                Mapping("$.currency", "marketValue.currency", "uppercase"),
            ],
            issues);

        issues.Should().BeEmpty();
        mapped["security"]!["cusip"]!.GetValue<string>().Should().Be("9128285M8");
        mapped["quantity"]!.GetValue<decimal>().Should().Be(1000.5m);
        mapped["marketValue"]!["currency"]!.GetValue<string>().Should().Be("USD");
    }

    [Fact]
    public void MapJsonRecord_PrefersConstantThenSourceThenDefault()
    {
        var record = Json("""{"currency":"eur","blank":"  "}""");

        var mapped = ProviderIntegrationJsonMapping.MapJsonRecord(
            record,
            [
                Mapping("$.currency", "constant", constantValue: "USD"),
                Mapping("$.currency", "source", defaultValue: "GBP"),
                Mapping("$.blank", "blankFallsBack", defaultValue: "GBP"),
                Mapping("$.absent", "absentFallsBack", defaultValue: "GBP"),
            ],
            []);

        mapped["constant"]!.GetValue<string>().Should().Be("USD");
        mapped["source"]!.GetValue<string>().Should().Be("eur");
        mapped["blankFallsBack"]!.GetValue<string>().Should().Be("GBP");
        mapped["absentFallsBack"]!.GetValue<string>().Should().Be("GBP");
    }

    [Fact]
    public void MapJsonRecord_RequiredValueMissing_RecordsACriticalIssueAndOmitsTheField()
    {
        var issues = new List<ValidationIssueDto>();

        var mapped = ProviderIntegrationJsonMapping.MapJsonRecord(
            Json("""{"quantity":"10"}"""),
            [
                Mapping("$.cusip", "security.cusip", "uppercase", required: true),
                Mapping("$.isin", "security.isin", "uppercase"),
            ],
            issues);

        var issue = issues.Should().ContainSingle().Which;
        issue.Code.Should().Be("source.required.missing");
        issue.Severity.Should().Be(ProviderIntegrationIssueSeverityDto.Critical);
        mapped.ContainsKey("security").Should().BeFalse();
    }

    [Fact]
    public void MapJsonRecord_RejectedTransform_OmitsTheFieldSoRequiredChecksSeeItMissing()
    {
        var issues = new List<ValidationIssueDto>();

        var mapped = ProviderIntegrationJsonMapping.MapJsonRecord(
            Json("""{"quantity":"ten"}"""),
            [Mapping("$.quantity", "quantity", "decimal", required: true)],
            issues);

        issues.Should().ContainSingle().Which.Code.Should().Be("transform.decimal.invalid");
        ProviderIntegrationJsonMapping.HasJsonPath(mapped, "quantity").Should().BeFalse();
    }

    [Fact]
    public void SetJsonPath_KeepsDecimalAndBooleanTypes_AndHasJsonPathIgnoresBlankText()
    {
        var root = new JsonObject();

        ProviderIntegrationJsonMapping.SetJsonPath(root, "amount.value", 12.50m);
        ProviderIntegrationJsonMapping.SetJsonPath(root, "flags.callable", true);
        ProviderIntegrationJsonMapping.SetJsonPath(root, "memo", "   ");
        ProviderIntegrationJsonMapping.SetJsonPath(root, "terms", new JsonObject { ["coupon"] = "5.0" });

        root["amount"]!["value"]!.GetValueKind().Should().Be(JsonValueKind.Number);
        root["flags"]!["callable"]!.GetValueKind().Should().Be(JsonValueKind.True);
        root["terms"]!["coupon"]!.GetValue<string>().Should().Be("5.0");
        ProviderIntegrationJsonMapping.HasJsonPath(root, "amount.value").Should().BeTrue();
        ProviderIntegrationJsonMapping.HasJsonPath(root, "terms").Should().BeTrue();
        ProviderIntegrationJsonMapping.HasJsonPath(root, "memo").Should().BeFalse();
        ProviderIntegrationJsonMapping.HasJsonPath(root, "amount.currency").Should().BeFalse();
    }
}
