using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class FinancialArrangementValuationEvidenceTests
{
    private const string Export = "/api/financial-arrangements/value/export";
    private const string Replay = "/api/financial-arrangements/value/replay";
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly CashFlowCurvePin Discount = new("Discount", Guid.Parse("45c7dae3-2ac3-4641-bd6e-8ed080760df3"), Guid.Parse("6b136bac-3803-42dd-baaa-27b318bcb66c"));
    private static readonly ArrangementValuationRequest Request = new(
        new(FinancialArrangementTemplates.FixedRateBullet, "Synthetic bullet", "USD", Start, Start.AddYears(2), 100000m,
            12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m),
        Start, new(Discount, 0m, "Synthetic assumption"), KeyRateTenorsYears: [1, 2]);

    [Fact]
    public async Task PinnedDiscountAndRisk_ReproduceOnDisconnectedHost_RejectsRehashedResult()
    {
        string package;
        await using (var first = await Host(UserPermission.ViewSecurityMaster, Store()))
        {
            using var client = first.GetTestClient();
            var response = await client.PostAsJsonAsync(Export, Request);
            package = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, package);
        }

        await using var second = await Host(UserPermission.ViewDirectLending, null);
        using var offline = second.GetTestClient();
        var result = await offline.PostAsJsonAsync(Replay, new { packageJson = package });
        var replay = await result.Content.ReadAsStringAsync();
        result.StatusCode.Should().Be(HttpStatusCode.OK, replay);
        replay.Should().Be(package);
        var packet = JsonNode.Parse(replay)!;
        var content = packet["content"]!;
        var valuation = content["valuation"]!;
        // Annual 30/360 coupons at 6%. 6000 × .95 + 106000 × .90 = 101100.
        // For ±1bp continuous shifts: 5700 × sinh(.0001) + 95400 × sinh(.0002).
        decimal.Parse(valuation["value"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().Be(101100m);
        decimal.Parse(valuation["risk"]!["dv01"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().BeApproximately(19.65m, .00001m);
        valuation["isPostable"]!.GetValue<bool>().Should().BeFalse();
        valuation["discountCurve"]!["curveVersionId"]!.GetValue<string>().Should().Be(Discount.CurveVersionId.ToString());
        valuation["value"] = "101101";
        packet["contentHash"] = Sha256Digest.ComputeUtf8(content.ToJsonString());
        (await offline.PostAsJsonAsync(Replay, new { packageJson = packet.ToJsonString() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LateCurve_MissingSpread_AndUnauthorizedReplay_AreRefused()
    {
        await using var app = await Host(UserPermission.ViewSecurityMaster, Store());
        using var client = app.GetTestClient();
        var late = Request with { KnowledgeCutoff = new DateTimeOffset(2025, 12, 31, 23, 59, 59, TimeSpan.Zero) };
        (await client.PostAsJsonAsync(Export, late)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var omitted = JsonSerializer.SerializeToNode(Request, JsonSerializerOptions.Web)!;
        omitted["basis"]!.AsObject().Remove("creditSpreadBps");
        (await client.PostAsJsonAsync(Export, omitted)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using var denied = await Host((UserPermission)0, null);
        using var unauthorized = denied.GetTestClient();
        (await unauthorized.PostAsJsonAsync(Replay, new { packageJson = "{}" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await unauthorized.PostAsJsonAsync(Export, Request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OptionalRedemption_RemainsExcluded_OnReplay()
    {
        var service = new FinancialArrangementWorkbenchService(curveStore: Store());
        var callable = Request with { Definition = Request.Definition with { Calls = [new(Start.AddYears(1), 102m)] } };
        var package = await service.ExportValuationAsync(callable);
        using var result = JsonDocument.Parse(new FinancialArrangementWorkbenchService().ReplayValuation(package));
        var valuation = result.RootElement.GetProperty("content").GetProperty("valuation");
        valuation.GetProperty("isCompleteEstimate").GetBoolean().Should().BeFalse();
        valuation.GetProperty("excludedValue").GetArrayLength().Should().BePositive();
        Assert.Throws<OperationCanceledException>(() => service.ReplayValuation(package, new CancellationToken(true)));
    }

    private static ISecurityCurveStore Store()
    {
        var store = Substitute.For<ISecurityCurveStore>();
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        SecurityCurvePointDto[] points = [new(Start.AddYears(1), .95m), new(Start.AddYears(2), .90m)];
        store.GetDefinitionAsync(Discount.CurveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(
            Discount.CurveId, "USD-SYNTH", SecurityCurveKind.Discount, "USD", null, null, "Actual365Fixed",
            SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded));
        store.GetVersionByIdAsync(Discount.CurveId, Discount.CurveVersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(
            Discount.CurveVersionId, Discount.CurveId, "USD-SYNTH", 1, Start, recorded, recorded, "synthetic", "test",
            points, SecurityCurveRules.ContentSha256(Start, points)));
        return store;
    }

    private static async Task<WebApplication> Host(UserPermission permission, ISecurityCurveStore? store)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(curveStore: store));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic.valuation.analyst";
            await next();
        });
        app.MapFinancialArrangementEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
