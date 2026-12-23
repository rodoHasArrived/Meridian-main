using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Spread repricing and commitment cancellation over HTTP in the browser's shape. Hand-worked: 360,000
/// Actual/360 pays 1,000 × days × rate. At a 4% reference plus 2%, the 90 and 91 day quarters pay 5,400
/// and 5,460; at plus 1% from 1 April the second pays 4,550.
/// </summary>
public sealed class FinancialArrangementAmendmentEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid CurveId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0101");
    private static readonly Guid KnownVersionId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0102");
    private static readonly Guid FutureVersionId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0103");

    private static readonly Guid DiscountId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0104");
    private static readonly Guid DiscountVersionId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0105");

    private const string Floater = """
        {"templateId":"floating-rate-loan","name":"Synthetic floater","currency":"USD","startDate":"2026-01-01","maturityDate":"2026-07-01",
         "principal":"360000","paymentMonths":3,"dayCount":"Actual360","rateUnit":"Percent","repayment":{"kind":"Bullet"},
         "floating":{"indexName":"SYNTH-SOFR","spread":"2","floorCapBasis":"AllInRate","fixings":[{"resetDate":"2026-01-01","rate":"4","source":"synthetic"}]}}
        """;
    private const string Repricing = """{"effectiveDate":"2026-04-01","reason":"Repriced","newSpread":"1"}""";

    [Fact]
    public async Task A_floating_history_resolves_its_pinned_curve_and_refuses_one_published_later()
    {
        await using var app = await CreateApp();
        using var client = app.GetTestClient();
        string History(Guid version) => $$"""
            {"original":{{Floater}},"originalRecordedOn":"2025-12-15","amendments":[{"revisionId":"rev-1","recordedOn":"2026-03-20","amendment":{{Repricing}}}],
             "curvePins":[{"benchmarkKey":"SYNTH-SOFR","curveId":"{{CurveId}}","curveVersionId":"{{version}}"}]}
            """;

        var history = await Post(client, "revisions/history", History(KnownVersionId));
        history["isComplete"]!.GetValue<bool>().Should().BeTrue(history["diagnostics"]!.ToJsonString());
        history["revisions"]!.AsArray().Select(r => r!["totals"]!["interest"]!.GetValue<decimal>()).Should().Equal(10_860m, 9_950m);
        history["isApplied"]!.GetValue<bool>().Should().BeFalse();
        history["grantsTransactionAuthority"]!.GetValue<bool>().Should().BeFalse();

        var future = await Post(client, "revisions/history", History(FutureVersionId));
        future["isComplete"]!.GetValue<bool>().Should().BeFalse();
        future["termsInForce"].Should().BeNull();
        future["diagnostics"]!.AsArray().Select(d => d!["code"]!.GetValue<string>()).Should().Contain("CurveOutsideCutoff");
    }

    [Fact]
    public async Task A_cancellation_preview_reports_both_fees_and_leaves_the_original_unchanged()
    {
        // 100,000 committed, 60,000 drawn: the 1% fee on 40,000 for 330 days is 366.66666667. Cancelling 20,000 on 1 July
        // leaves 20,000 for 150 days: 40,000 × 1% × ½ + 20,000 × 1% × 150/360 = 283.33333333. A 2% cancellation fee is 400.
        const string body = """
            {"original":{"templateId":"fixed-rate-delayed-draw-loan","name":"Facility","currency":"USD","startDate":"2026-01-01","maturityDate":"2027-01-01",
              "principal":"100000","paymentMonths":12,"dayCount":"Thirty360","rateUnit":"Percent","fixedRate":"6","repayment":{"kind":"Bullet"},
              "fees":[{"feeId":"commitment","kind":"Commitment","basis":"AnnualRateOnUndrawnCommitment","amount":"1"},
                {"feeId":"cancellation","kind":"PerCancellation","basis":"PercentOfEventAmount","amount":"2"}],
              "delayedDraw":{"commitmentTerminationDate":"2026-12-01","draws":[{"date":"2026-01-01","amount":"60000"}]}},
             "amendment":{"effectiveDate":"2026-07-01","reason":"Notice","cancelCommitment":"20000"}}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var result = await Post(client, "amendments/preview", body);

        result["historyPreserved"]!.GetValue<bool>().Should().BeTrue(result["diagnostics"]!.ToJsonString());
        result["deltas"]!.AsArray().Select(d => (d!["date"]!.GetValue<string>(), d["original"]!.GetValue<decimal>(), d["amended"]!.GetValue<decimal>()))
            .Should().Equal(("2026-07-01", 0m, 400m), ("2027-01-01", 366.66666667m, 283.33333333m));
        result["original"]!["definition"]!["delayedDraw"]!["reductions"].Should().BeNull();
        result["isApplied"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_value_risk_and_accounting_preview_are_calculated_over_http_and_never_postable()
    {
        const string bond = """
            {"templateId":"fixed-rate-bullet","name":"Bond","currency":"USD","startDate":"2026-01-01","maturityDate":"2027-01-01","principal":"100000","paymentMonths":12,
             "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":"6","repayment":{"kind":"Bullet"},"fees":[{"feeId":"upfront","kind":"Upfront","basis":"PercentOfOriginalPrincipal","amount":"1"}]}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();
        var basis = $$"""{"discountCurve":{"benchmarkKey":"Discount","curveId":"{{DiscountId}}","curveVersionId":"{{DiscountVersionId}}"},"creditSpreadBps":"0","creditSpreadSource":"Desk"}""";
        var request = $$"""{"definition":{{bond}},"valuationDate":"2026-01-01","basis":{{basis}}}""";

        // 106,000 × 0.95.
        var value = await Post(client, "valuation", request);
        value["value"]!.GetValue<decimal>().Should().Be(100_700m, value["diagnostics"]!.ToJsonString());
        value["isPostable"]!.GetValue<bool>().Should().BeFalse();
        var risk = await Post(client, "risk", $$"""{"arrangements":[{{request}},{{request}}]}""");
        risk["currencies"]![0]!["netValue"]!.GetValue<decimal>().Should().Be(201_400m);

        // One period: 106,000 / 99,000 − 1 = 7.0707070707%.
        var accounting = await Post(client, "accounting-preview", $$"""{"definition":{{bond}},"policyReference":"Synthetic v1","feeElections":[{"feeId":"upfront","treatment":"EffectiveInterest"}]}""");
        accounting["nominalAnnualYield"]!.GetValue<decimal>().Should().Be(0.0707070707m);
        accounting["totalAmortization"]!.GetValue<decimal>().Should().Be(1_000m);
        accounting["isPostable"]!.GetValue<bool>().Should().BeFalse();

        // A basis without its spread is malformed, not a zero spread.
        (await client.PostAsync("/api/financial-arrangements/valuation", new StringContent(request.Replace("\"creditSpreadBps\":\"0\",", "", StringComparison.Ordinal), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<JsonNode> Post(HttpClient client, string route, string body)
    {
        var response = await client.PostAsync($"/api/financial-arrangements/{route}", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!;
    }

    private static async Task<WebApplication> CreateApp()
    {
        var curves = Substitute.For<ISecurityCurveStore>();
        curves.GetDefinitionAsync(CurveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR",
            SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "ACT/360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", DateTimeOffset.UnixEpoch));
        SecurityCurveVersionDto Version(Guid id, int number, DateOnly asOf) => new(id, CurveId, "SYNTH-SOFR", number, asOf,
            new DateTimeOffset(asOf.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), null, "synthetic", "test", [new SecurityCurvePointDto(new DateOnly(2026, 12, 31), .04m)], $"hash-{number}");
        curves.GetVersionByIdAsync(CurveId, KnownVersionId, Arg.Any<CancellationToken>()).Returns(Version(KnownVersionId, 1, new(2026, 1, 1)));
        curves.GetVersionByIdAsync(CurveId, FutureVersionId, Arg.Any<CancellationToken>()).Returns(Version(FutureVersionId, 2, new(2026, 6, 1)));

        curves.GetDefinitionAsync(DiscountId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(DiscountId, "SYNTH-OIS",
            SecurityCurveKind.Discount, "USD", null, null, "ACT/365", SecurityCurveInterpolation.Linear, "synthetic", null, "test", DateTimeOffset.UnixEpoch));
        curves.GetVersionByIdAsync(DiscountId, DiscountVersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(DiscountVersionId, DiscountId, "SYNTH-OIS", 1, new(2026, 1, 1),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, "synthetic", "test", [new SecurityCurvePointDto(new DateOnly(2027, 1, 1), .95m)], "hash-discount"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(curveStore: curves));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewDirectLending;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "arrangement.analyst";
            await next();
        });
        app.MapFinancialArrangementEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
