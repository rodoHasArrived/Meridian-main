using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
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
/// Real HTTP export/replay and workbench boundaries. Retained files are caller-owned and synthetic;
/// neither operation creates a security, loan, authoritative balance or accounting record.
/// </summary>
public sealed class FinancialArrangementEvidenceEndpointTests
{
    private const string ExportRoute = "/api/financial-arrangements/evidence/export";
    private const string ReplayRoute = "/api/financial-arrangements/evidence/replay";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 23, 59, 59, TimeSpan.Zero);
    private static readonly Guid CurveId = Guid.Parse("48d2e190-165d-46cb-bf51-e1706a70b353");
    private static readonly Guid VersionId = Guid.Parse("2b1456ad-5ee4-4c47-b38a-7997ca00fc9f");

    [Fact]
    public async Task FeeBearingBullet_ExportReopenAndCompare_UsesCompleteHypotheticalEconomics()
    {
        var path = Path.Combine(Path.GetTempPath(), "meridian-arrangement-http-" + Guid.NewGuid().ToString("N") + ".json");
        var curves = Substitute.For<ISecurityCurveStore>();
        try
        {
            await using (var firstHost = await CreateApp(UserPermission.ViewSecurityMaster, curves))
            {
                using var client = firstHost.GetTestClient();
                using var exported = await client.PostAsJsonAsync(ExportRoute, new FinancialArrangementPreviewRequest(Bullet()), Json);
                exported.StatusCode.Should().Be(HttpStatusCode.OK);
                await File.WriteAllTextAsync(path, await exported.Content.ReadAsStringAsync());
            }

            await using var restartedHost = await CreateApp(UserPermission.ViewDirectLending, curves);
            using var reopenedClient = restartedHost.GetTestClient();
            using var response = await reopenedClient.PostAsJsonAsync(ReplayRoute,
                new { packageJson = await File.ReadAllTextAsync(path) }, Json);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = result.RootElement;
            root.GetProperty("verified").GetBoolean().Should().BeTrue();
            var replay = root.GetProperty("replay");
            // Two exact 30/360 annual periods: 6,000 + 6,000 + 100,000 + 750 upfront.
            Money(replay.GetProperty("totals").GetProperty("interest")).Should().Be(12_000m);
            Money(replay.GetProperty("totals").GetProperty("principal")).Should().Be(100_000m);
            Money(replay.GetProperty("totals").GetProperty("fees")).Should().Be(750m);
            Money(replay.GetProperty("totals").GetProperty("totalPayments")).Should().Be(112_750m);
            replay.GetProperty("isHypothetical").GetBoolean().Should().BeTrue();
            replay.GetProperty("isPostable").GetBoolean().Should().BeFalse();
            replay.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();

            // Feed the reopened contractual terms into the existing real comparison endpoint.
            var retained = FinancialArrangementEvidence.Replay(await File.ReadAllTextAsync(path)).Packet!.Request.Definition;
            using var comparison = await reopenedClient.PostAsJsonAsync("/api/financial-arrangements/compare",
                new FinancialArrangementComparisonRequest([retained, retained with { Name = "Synthetic 7% alternative", FixedRate = 7m }]), Json);
            comparison.StatusCode.Should().Be(HttpStatusCode.OK);
            using var compared = JsonDocument.Parse(await comparison.Content.ReadAsStringAsync());
            compared.RootElement.GetProperty("rows")[1].GetProperty("interestDelta").GetDecimal().Should().Be(2_000m);
            compared.RootElement.GetProperty("isFairValue").GetBoolean().Should().BeFalse();
            curves.ReceivedCalls().Should().BeEmpty("fixed-arrangement exchange and comparison require no external observations or store writes");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task FloatingEvidence_ReplayedOnHostWithoutItsCurve_UsesPinnedObservationAndScenario()
    {
        var curves = CurveStore();
        string package;
        await using (var firstHost = await CreateApp(UserPermission.ViewDirectLending, curves))
        {
            using var client = firstHost.GetTestClient();
            using var response = await client.PostAsJsonAsync(ExportRoute, FloatingRequest(), Json);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            package = await response.Content.ReadAsStringAsync();
        }
        var disconnectedCurves = Substitute.For<ISecurityCurveStore>();
        await using var secondHost = await CreateApp(UserPermission.ViewDirectLending, disconnectedCurves);
        using var secondClient = secondHost.GetTestClient();

        using var replayResponse = await secondClient.PostAsJsonAsync(ReplayRoute, new { packageJson = package }, Json);

        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("verified").GetBoolean().Should().BeTrue();
        var replay = body.RootElement.GetProperty("replay");
        // 4% pinned reference + 1% spread: 90 and 91 days Actual/360 on 100,000.
        var interest = replay.GetProperty("cashFlows").EnumerateArray()
            .Where(line => line.GetProperty("component").GetString() == "Interest")
            .Select(line => Money(line.GetProperty("amount"))).ToArray();
        interest.Should().Equal(1_250m, 1_263.88888889m);
        Money(replay.GetProperty("totals").GetProperty("totalPayments")).Should().Be(102_513.88888889m);
        disconnectedCurves.ReceivedCalls().Should().BeEmpty("a restored analysis must not obtain today's curve or write an imported curve");
    }

    [Fact]
    public async Task FloatingPrepaymentScenario_ExportedWithEvidence_ReplaysOnHostWithoutItsCurve()
    {
        var curves = CurveStore();
        var request = FloatingRequest();
        var prepayable = request with { Definition = request.Definition with { Prepayment = new ArrangementPrepaymentTerms() } };
        var body = JsonSerializer.SerializeToNode(prepayable, Json)!.AsObject();
        body["scenarios"] = new JsonObject
        {
            ["prepayment"] = new JsonObject
            {
                ["prepayments"] = new JsonArray(new JsonObject { ["date"] = "2026-04-01", ["amount"] = "50000" }),
                ["application"] = "PreserveInstallments"
            }
        };
        string package;
        await using (var firstHost = await CreateApp(UserPermission.ViewDirectLending, curves))
        {
            using var client = firstHost.GetTestClient();
            using var response = await client.PostAsJsonAsync(ExportRoute, body, Json);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            package = await response.Content.ReadAsStringAsync();
        }
        var disconnectedCurves = Substitute.For<ISecurityCurveStore>();
        await using var secondHost = await CreateApp(UserPermission.ViewSecurityMaster, disconnectedCurves);
        using var secondClient = secondHost.GetTestClient();

        using var replayResponse = await secondClient.PostAsJsonAsync(ReplayRoute, new { packageJson = package }, Json);

        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());
        result.RootElement.GetProperty("verified").GetBoolean().Should().BeTrue();
        var packet = result.RootElement.GetProperty("packet");
        packet.GetProperty("schemaVersion").GetInt32().Should().Be(FinancialArrangementEvidence.ScenarioSchemaVersion);
        var scenario = packet.GetProperty("scenarios").GetProperty("prepayment");
        scenario.GetProperty("isConfirmedPrepayment").GetBoolean().Should().BeFalse();
        // Q1: 100,000 × 5% × 90/360 = 1,250, then 50,000 prepaid. Q2: 50,000 × 5% × 91/360 = 631.94444444.
        var prepaidInterest = scenario.GetProperty("prepaid").GetProperty("cashFlows").EnumerateArray()
            .Where(line => line.GetProperty("component").GetString() == "Interest")
            .Select(line => Money(line.GetProperty("amount"))).ToArray();
        prepaidInterest.Should().Equal(1_250m, 631.94444444m);
        Money(scenario.GetProperty("prepaid").GetProperty("totals").GetProperty("totalPayments")).Should().Be(101_881.94444444m);
        Money(scenario.GetProperty("contractual").GetProperty("totals").GetProperty("totalPayments")).Should().Be(102_513.88888889m);
        disconnectedCurves.ReceivedCalls().Should().BeEmpty("the scenario reuses the packet's retained curve snapshot");
    }

    [Fact]
    public async Task Export_ScenarioThatCannotBeCalculated_IsRefusedWithoutAPartialPackage()
    {
        var definition = Bullet() with { Prepayment = new ArrangementPrepaymentTerms() };
        var body = JsonSerializer.SerializeToNode(new FinancialArrangementPreviewRequest(definition), Json)!.AsObject();
        // 150,000 exceeds the 100,000 outstanding after the first scheduled payment: refused, never clipped.
        body["scenarios"] = new JsonObject
        {
            ["prepayment"] = new JsonObject
            {
                ["prepayments"] = new JsonArray(new JsonObject { ["date"] = "2027-01-01", ["amount"] = "150000" }),
                ["application"] = "PreserveInstallments"
            }
        };
        await using var host = await CreateApp(UserPermission.ViewSecurityMaster, Substitute.For<ISecurityCurveStore>());
        using var client = host.GetTestClient();

        using var response = await client.PostAsJsonAsync(ExportRoute, body, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("contentHash");
    }

    [Theory]
    [InlineData("future")]
    [InlineData("currency")]
    public async Task Export_InadmissiblePinnedCurve_ReturnsRefusalInsteadOfPortableSuccess(string mismatch)
    {
        var curves = CurveStore(mismatch);
        await using var app = await CreateApp(UserPermission.ViewDirectLending, curves);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(ExportRoute, FloatingRequest(), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await curves.DidNotReceiveWithAnyArgs().DefineAsync(default!, default);
        await curves.DidNotReceiveWithAnyArgs().PublishVersionAsync(default!, default);
    }

    [Theory]
    [InlineData("fixing")]
    [InlineData("principal")]
    [InlineData("unsupported")]
    public async Task Export_IncompleteOrUnsupportedContract_ReturnsNoEvidencePacket(string invalid)
    {
        var request = invalid switch
        {
            "fixing" => FloatingRequest() with { CurvePins = null },
            "principal" => new FinancialArrangementPreviewRequest(Bullet() with
            {
                TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
                Repayment = new(ArrangementRepaymentKind.ExplicitSchedule,
                    Schedule: [new(new DateOnly(2028, 1, 1), 110_000m)])
            }),
            _ => new FinancialArrangementPreviewRequest(Bullet() with
            {
                Fees = [new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.FixedAmount, 100m)]
            })
        };
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(ExportRoute, request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("dayCount")]
    [InlineData("paymentMonths")]
    [InlineData("feeAmount")]
    [InlineData("floatingSpread")]
    [InlineData("unknownEconomics")]
    [InlineData("duplicatePrincipal")]
    public async Task Export_OmittedOrAmbiguousEconomicTerms_RefusesBeforeCalculating(string changed)
    {
        var request = changed == "floatingSpread" ? FloatingRequest() : new FinancialArrangementPreviewRequest(Bullet());
        var root = JsonSerializer.SerializeToNode(request, Json)!.AsObject();
        var definition = root["definition"]!.AsObject();
        switch (changed)
        {
            case "dayCount":
                definition.Remove("dayCount");
                break;
            case "paymentMonths":
                definition.Remove("paymentMonths");
                break;
            case "feeAmount":
                definition["fees"]![0]!.AsObject().Remove("amount");
                break;
            case "floatingSpread":
                definition["floating"]!.AsObject().Remove("spread");
                break;
            case "unknownEconomics":
                definition["collateralCallClause"] = "unmodeled";
                break;
        }
        var json = root.ToJsonString();
        if (changed == "duplicatePrincipal")
        {
            var original = definition.ToJsonString();
            json = json.Replace(original, "{\"Principal\":\"200000\"," + original[1..], StringComparison.Ordinal);
        }
        var curves = CurveStore();
        curves.ClearReceivedCalls();
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster, curves);
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(ExportRoute,
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        curves.ReceivedCalls().Should().BeEmpty("incomplete or ambiguous economic inputs must be refused before resolving observations");
    }

    [Fact]
    public async Task Export_ExplicitZeroFeeAndSpread_KeepsZeroDistinctFromMissing()
    {
        var initial = FloatingRequest();
        var request = initial with
        {
            Definition = initial.Definition with
            {
                Floating = new("SYNTH-SOFR", 0m),
                Fees = [new("explicit-zero", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 0m)]
            }
        };
        await using var app = await CreateApp(UserPermission.ViewDirectLending, CurveStore());
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(ExportRoute, request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var definition = result.RootElement.GetProperty("request").GetProperty("definition");
        definition.GetProperty("dayCount").GetString().Should().Be("Actual360");
        Money(definition.GetProperty("floating").GetProperty("spread")).Should().Be(0m);
        Money(definition.GetProperty("fees")[0].GetProperty("amount")).Should().Be(0m);
        var totals = result.RootElement.GetProperty("preview").GetProperty("totals");
        // 4% reference with zero spread: 1,000 + 1,011.11111111 on the two Actual/360 quarters.
        Money(totals.GetProperty("interest")).Should().Be(2_011.11111111m);
        Money(totals.GetProperty("fees")).Should().Be(0m);
        Money(totals.GetProperty("totalPayments")).Should().Be(102_011.11111111m);
    }

    [Theory]
    [InlineData("principal")]
    [InlineData("numericFee")]
    [InlineData("stringFee")]
    public async Task Export_UnrepresentableDecimal_RefusesInsteadOfRoundingContractTerms(string changed)
    {
        var request = JsonSerializer.SerializeToNode(new FinancialArrangementPreviewRequest(Bullet()), Json)!;
        var definition = request["definition"]!;
        if (changed == "principal")
            definition["principal"] = "100000.12345678901234567890123456789";
        else
            definition["fees"]![0]!["amount"] = changed == "numericFee" ? JsonNode.Parse("1e-29") : JsonValue.Create("1e-29");
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(ExportRoute,
            new StringContent(request.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a nonzero subdecimal fee and an overprecision principal must not silently change meaning at admission");
    }

    [Fact]
    public async Task Export_ExactlyRepresentableDecimalWithExtraTrailingZeros_PreservesTheEnteredValue()
    {
        var request = JsonSerializer.SerializeToNode(new FinancialArrangementPreviewRequest(Bullet()), Json)!;
        request["definition"]!["principal"] = "100000.1234567800000000000000000000000";
        request["definition"]!["fees"]![0]!["amount"] = "750.0000000000000000000000000000000";
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(ExportRoute,
            new StringContent(request.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var totals = result.RootElement.GetProperty("preview").GetProperty("totals");
        // Each coupon: 100000.12345678 × 6% = 6000.0074074068, rounded to 6000.00740741.
        Money(totals.GetProperty("principal")).Should().Be(100_000.12345678m);
        Money(totals.GetProperty("interest")).Should().Be(12_000.01481482m);
        Money(totals.GetProperty("fees")).Should().Be(750m);
        Money(totals.GetProperty("totalPayments")).Should().Be(112_750.13827160m);
    }

    [Fact]
    public async Task Replay_AlteredFeeAmount_DoesNotExposeAcceptedFinancialOutput()
    {
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        using var exported = await client.PostAsJsonAsync(ExportRoute, new FinancialArrangementPreviewRequest(Bullet()), Json);
        exported.StatusCode.Should().Be(HttpStatusCode.OK);
        var node = JsonNode.Parse(await exported.Content.ReadAsStringAsync())!;
        node["preview"]!["cashFlows"]!.AsArray().Single(l => l!["component"]!.GetValue<string>() == "Fee")!["amount"] = "751";

        using var response = await client.PostAsJsonAsync(ReplayRoute, new { packageJson = node.ToJsonString() }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        result.RootElement.GetProperty("verified").GetBoolean().Should().BeFalse();
        result.RootElement.GetProperty("packet").ValueKind.Should().Be(JsonValueKind.Null);
        result.RootElement.GetProperty("replay").ValueKind.Should().Be(JsonValueKind.Null);
        result.RootElement.GetProperty("diagnostics").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task EvidenceRoutes_WithoutViewPermission_DenyExportAndReplay()
    {
        await using var app = await CreateApp((UserPermission)0);
        using var client = app.GetTestClient();

        using var export = await client.PostAsJsonAsync(ExportRoute, new FinancialArrangementPreviewRequest(Bullet()), Json);
        using var replay = await client.PostAsJsonAsync(ReplayRoute, new { packageJson = "{}" }, Json);

        export.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        replay.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task EvidenceOperations_AlreadyCancelled_StopBeforeResolvingFinancialInputs()
    {
        var curves = CurveStore();
        curves.ClearReceivedCalls();
        var service = new FinancialArrangementWorkbenchService(curveStore: curves);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var export = () => service.ExportEvidenceAsync(FloatingRequest(), cancellation.Token);
        var replay = () => service.ReplayEvidence("{}", cancellation.Token);

        await export.Should().ThrowAsync<OperationCanceledException>();
        replay.Should().Throw<OperationCanceledException>();
        curves.ReceivedCalls().Should().BeEmpty();
    }

    private static decimal Money(JsonElement value)
    {
        value.ValueKind.Should().Be(JsonValueKind.String, "portable evidence must avoid a JavaScript binary floating-point round-trip");
        return decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture);
    }

    private static FinancialArrangementDefinition Bullet() => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic HTTP evidence", "USD", Start, new DateOnly(2028, 1, 1),
        100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        FixedRate: 6m, Fees: [new("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 750m)]);

    private static FinancialArrangementPreviewRequest FloatingRequest() => new(new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic HTTP floater", "USD", Start, new DateOnly(2026, 7, 1),
        100_000m, 3, DayCountConvention.Actual360, ArrangementRateUnit.Percent,
        new(ArrangementRepaymentKind.Bullet), Floating: new("SYNTH-SOFR", 1m)),
        Start, Cutoff, CurvePins: [new("SYNTH-SOFR", CurveId, VersionId)]);

    private static ISecurityCurveStore CurveStore(string? mismatch = null)
    {
        var store = Substitute.For<ISecurityCurveStore>();
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), .04m)];
        store.GetDefinitionAsync(CurveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(
            CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, mismatch == "currency" ? "EUR" : "USD", "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded));
        store.GetVersionByIdAsync(CurveId, VersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(
            VersionId, CurveId, "SYNTH-SOFR", 1, Start, mismatch == "future" ? recorded.AddDays(1) : recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
        return store;
    }

    private static async Task<WebApplication> CreateApp(UserPermission permission, ISecurityCurveStore? curves = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(curveStore: curves));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic.arrangement.analyst";
            await next();
        });
        app.MapFinancialArrangementEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
