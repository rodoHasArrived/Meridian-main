using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Export admission must preserve the economic meaning of literal authoring inputs before DTO
/// defaults or permissive decimal parsing can replace omitted terms or change their amounts.
/// </summary>
public sealed class FinancialArrangementEvidenceAdmissionTests
{
    private const string FixedRequestJson = """
        {
          "definition": {
            "templateId": "fixed-rate-bullet",
            "name": "Synthetic literal admission",
            "currency": "USD",
            "startDate": "2026-01-01",
            "maturityDate": "2028-01-01",
            "principal": 100000,
            "paymentMonths": 12,
            "dayCount": "Thirty360",
            "rateUnit": "Percent",
            "repayment": { "kind": "Bullet" },
            "fixedRate": 6,
            "fees": [{ "feeId": "origination", "kind": "Upfront", "basis": "FixedAmount", "amount": 750 }]
          }
        }
        """;

    [Theory]
    [InlineData("dayCount")]
    [InlineData("paymentMonths")]
    [InlineData("rateUnit")]
    [InlineData("feeAmount")]
    [InlineData("floatingSpread")]
    public void ReadRequest_OmittedEconomicTerm_RefusesInsteadOfSupplyingAZeroOrConvention(string missing)
    {
        var request = missing == "floatingSpread" ? FloatingRequest() : JsonNode.Parse(FixedRequestJson)!;
        var definition = request["definition"]!.AsObject();
        if (missing == "feeAmount")
            definition["fees"]![0]!.AsObject().Remove("amount");
        else if (missing == "floatingSpread")
            definition["floating"]!.AsObject().Remove("spread");
        else
            definition.Remove(missing);

        var read = () => Read(request.ToJsonString());

        read.Should().Throw<JsonException>("missing economics cannot silently become explicitly agreed zero values or default conventions");
    }

    [Fact]
    public void ReadRequest_UnrecognizedEconomicProvision_RefusesSilentDiscard()
    {
        var request = JsonNode.Parse(FixedRequestJson)!;
        request["definition"]!["collateralCallClause"] = "unmodeled guarantee";

        var read = () => Read(request.ToJsonString());

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void ReadRequest_ConflictingCaseVariantPrincipal_RefusesAmbiguousAmount()
    {
        var request = FixedRequestJson.Replace("\"principal\": 100000,",
            "\"principal\": 100000, \"Principal\": 200000,", StringComparison.Ordinal);

        var read = () => Read(request);

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("principal", "\"100000.12345678901234567890123456789\"")]
    [InlineData("principal", "100000.12345678901234567890123456789")]
    [InlineData("fee", "1e-29")]
    [InlineData("fee", "\"1e-29\"")]
    [InlineData("fee", "\"1,25\"")]
    [InlineData("fee", "\"1,000\"")]
    [InlineData("fee", "\"123-\"")]
    [InlineData("fee", "\" 125 \"")]
    public void ReadRequest_AmbiguousOrUnrepresentableAmount_RefusesChangingFinancialMeaning(string field, string rawValue)
    {
        var request = JsonNode.Parse(FixedRequestJson)!;
        var value = JsonNode.Parse(rawValue);
        if (field == "principal")
            request["definition"]!["principal"] = value;
        else
            request["definition"]!["fees"]![0]!["amount"] = value;

        var read = () => Read(request.ToJsonString());

        read.Should().Throw<JsonException>("overprecision must not round, a nonzero fee must not disappear, and string punctuation must not alter the entered amount");
    }

    [Fact]
    public void ReadRequest_ExplicitZeroSpreadAndFee_CalculatesTheDeclaredReferenceInterestOnly()
    {
        var request = Read(FloatingRequest().ToJsonString());

        var preview = FinancialArrangementBuilder.Preview(request);

        request.Definition.Floating!.Spread.Should().Be(0m);
        request.Definition.Fees.Should().ContainSingle(f => f.Amount == 0m);
        preview.IsCalculated.Should().BeTrue();
        // USD 100,000 × 4% observed reference × 90/360 = 1,000; spread and fee are explicitly zero.
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => l.Amount).Should().Equal(1_000m);
        preview.Totals!.Fees.Should().Be(0m);
        preview.Totals.Principal.Should().Be(100_000m);
        preview.Totals.TotalPayments.Should().Be(101_000m);
        preview.Totals.FinalBalance.Should().Be(0m);
        preview.GrantsTransactionAuthority.Should().BeFalse();
    }

    [Fact]
    public void ReadRequest_ExactlyRepresentableTrailingZeros_PreservesPrincipalAndRoundedCoupons()
    {
        var input = JsonNode.Parse(FixedRequestJson)!;
        input["definition"]!["principal"] = "100000.1234567800000000000000000000000";
        input["definition"]!["fees"]![0]!["amount"] = "750.0000000000000000000000000000000";

        var request = Read(input.ToJsonString());
        var preview = FinancialArrangementBuilder.Preview(request);

        request.Definition.Principal.Should().Be(100_000.12345678m);
        preview.IsCalculated.Should().BeTrue();
        // Each annual 30/360 coupon: 100000.12345678 × 6% = 6000.0074074068,
        // rounded independently to the engine's stated eight-decimal cash precision.
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => l.Amount).Should().Equal(6_000.00740741m, 6_000.00740741m);
        preview.Totals!.Interest.Should().Be(12_000.01481482m);
        preview.Totals.Fees.Should().Be(750m);
        preview.Totals.TotalPayments.Should().Be(112_750.13827160m);
    }

    [Fact]
    public void ReadRequest_ExactJsonNumberExponents_PreserveExplicitAmountsAndEconomics()
    {
        var input = JsonNode.Parse(FixedRequestJson)!;
        input["definition"]!["principal"] = JsonNode.Parse("1e5");
        input["definition"]!["fixedRate"] = JsonNode.Parse("6e0");
        input["definition"]!["fees"]![0]!["amount"] = JsonNode.Parse("7.5e2");

        var request = Read(input.ToJsonString());
        var preview = FinancialArrangementBuilder.Preview(request);

        request.Definition.Principal.Should().Be(100_000m);
        request.Definition.FixedRate.Should().Be(6m);
        preview.IsCalculated.Should().BeTrue();
        // Two exact annual periods: 6,000 + 6,000 + 100,000 principal + 750 fee.
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => l.Amount).Should().Equal(6_000m, 6_000m);
        preview.Totals!.Interest.Should().Be(12_000m);
        preview.Totals.Fees.Should().Be(750m);
        preview.Totals.TotalPayments.Should().Be(112_750m);
    }

    private static JsonNode FloatingRequest()
    {
        var request = JsonNode.Parse(FixedRequestJson)!;
        var definition = request["definition"]!.AsObject();
        definition["templateId"] = "floating-rate-loan";
        definition["maturityDate"] = "2026-04-01";
        definition["paymentMonths"] = 3;
        definition["dayCount"] = "Actual360";
        definition.Remove("fixedRate");
        definition["floating"] = JsonNode.Parse("""
            { "indexName": "SYNTH-SOFR", "spread": 0,
              "fixings": [{ "resetDate": "2026-01-01", "rate": 4, "source": "synthetic observed fixing" }] }
            """);
        definition["fees"]![0]!["amount"] = 0;
        return request;
    }

    private static FinancialArrangementPreviewRequest Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return FinancialArrangementEvidence.ReadRequest(document.RootElement);
    }
}
