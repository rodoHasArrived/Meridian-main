using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Integrity;
using Xunit;

namespace Meridian.Contracts.UnitTests;

public sealed class RepaymentDesignTests
{
    private static JsonElement Fixture => JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "repayment-design.json")));

    private static RepaymentDesignDraft Solar => Fixture.GetProperty("draft").Deserialize<RepaymentDesignDraft>(JsonSerializerOptions.Web)!;

    [Fact]
    public void Browser_and_desktop_match_the_same_hand_worked_schedule_across_locales()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var result = RepaymentDesign.Evaluate(new(Solar));
            result.Errors.Should().BeEmpty();
            var expected = Fixture.GetProperty("expected");
            result.Periods.Should().BeEquivalentTo(expected.GetProperty("periods").Deserialize<RepaymentDesignPeriod[]>(JsonSerializerOptions.Web),
                options => options.WithStrictOrdering());
            result.TotalPayments.Should().Be("111000");
            result.InterestDelta.Should().Be("1800");
            result.IsPostable.Should().BeFalse();
            result.GrantsTransactionAuthority.Should().BeFalse();
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            RepaymentDesign.Evaluate(new(Packet: result.Packet)).Should().BeEquivalentTo(result);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Forecast_revision_and_downside_survive_reopen_even_when_the_loan_is_identical()
    {
        var draft = Solar;
        var first = RepaymentDesign.Evaluate(new(draft));
        foreach (var revised in new[]
        {
            draft with { ForecastRevision = "Budget-8" },
            draft with { ForecastSource = "Revised budget" },
            draft with { ForecastAsOf = "2025-12-30" },
            draft with { Forecast = [draft.Forecast[0], draft.Forecast[1] with { DownsideAvailable = "84900" }] }
        })
        {
            var next = RepaymentDesign.Evaluate(new(revised));
            next.DefinitionJson.Should().Be(first.DefinitionJson);
            next.Fingerprint.Should().NotBe(first.Fingerprint);
            RepaymentDesign.Evaluate(new(Packet: next.Packet)).Draft.Should().BeEquivalentTo(revised);
        }
        var retained = RepaymentDesign.Evaluate(new(Packet: first.Packet));
        retained.Draft!.ForecastRevision.Should().Be("Budget-7");
        retained.Periods[^1].DownsideShortfall.Should().Be("1");
    }

    [Fact]
    public void Changed_or_unreproducible_study_never_yields_exportable_terms()
    {
        var result = RepaymentDesign.Evaluate(new(Solar));
        var original = result.Packet!;
        var altered = JsonNode.Parse(original)!;
        altered["evidence"]!["periods"]![0]!["interest"] = "0";
        // A checksum by itself cannot establish correctness. The server must reprice even a rehashed file.
        var evidence = altered["evidence"]!.Deserialize<RepaymentDesignEvidence>(RepaymentDesignJson.Default.RepaymentDesignEvidence)!;
        altered["fingerprint"] = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(evidence, RepaymentDesignJson.Default.RepaymentDesignEvidence));
        foreach (var text in new[]
        {
            altered.ToJsonString(), original.Replace("Budget-7", "Budget-8"), original.Replace("fixed-30-360-v1", "future"),
            original.Replace("\"version\":1", "\"version\":2"), original.Replace("\"version\":1", "\"version\":1,\"version\":1"),
            original.Replace("\"version\":1", "\"version\":1,\"execute\":true"), "null", "{", new string('x', RepaymentDesign.MaxPacketBytes + 1)
        })
            Refused(new(Packet: text));
        Refused(new(Solar, original));
        Refused(new());
    }

    [Fact]
    public void Missing_or_ambiguous_values_cannot_turn_into_valid_defaults()
    {
        foreach (var invalid in new[]
        {
            Solar with { ForecastAsOf = "2026-01-02" }, Solar with { ForecastAsOf = "" },
            Solar with { ForecastRevision = " " }, Solar with { ForecastSource = "" },
            Solar with { Forecast = [null!, Solar.Forecast[1]] },
            Solar with { FeePerPayment = "" }, Solar with { PaymentMonths = "012" },
            Solar with { Principal = "100000.00000000000000000000000000001" },
            Solar with { AnnualRatePercent = "6,0" }, Solar with { TargetCoverage = "1e0" },
            Solar with { Principal = "100,000" }, Solar with { Principal = "1.2.3" }
        })
            Refused(new(invalid));
    }

    private static void Refused(RepaymentDesignRequest request)
    {
        var result = RepaymentDesign.Evaluate(request);
        result.Errors.Should().NotBeEmpty();
        result.Periods.Should().BeEmpty();
        result.Draft.Should().BeNull();
        result.Packet.Should().BeNull();
        result.DefinitionJson.Should().BeNull();
        result.Fingerprint.Should().BeNull();
    }
}
