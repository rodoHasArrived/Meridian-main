using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Tests.Application.Subscriptions;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The account-activity workflow a workstation runs, over HTTP and across a host restart: save a
/// mapping, stage, find the stage again, retain, read the retention back, and roll the opening
/// holdings forward. Only the retained files carry state from one host to the next. Figures are
/// computed by hand from the synthetic files.
/// </summary>
public sealed class AccountActivityExchangeEndpointsTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string HoldingsHeader = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id\n";

    private const string LegacyProfile = """
        {"profileId":"legacy-broker","sourceSystem":"legacy-broker","cashSign":"InflowPositive","dateFormat":"yyyy-MM-dd",
         "decimalConvention":"Point","delimiter":",","constants":{"instrument_id_type":"TICKER"},
         "columns":{"activity_type":"Kind","account_id":"Acct","trade_date":"Date","instrument_id":"Symbol","quantity":"Units",
                    "gross_amount":"Gross","fees":"Fee","net_cash_amount":"Net","currency":"Ccy","source_transaction_id":"Ref"},
         "activityTypeValues":{"BOT":"buy","DEP":"deposit"}}
        """;

    // Buy 10 AAPL: gross 100, fee 5, cash -105. Deposit 1,000. The third row has no transaction id.
    private const string Activity = "Kind,Acct,Date,Symbol,Units,Gross,Fee,Net,Ccy,Ref\n"
        + "BOT,ACCT-001,2026-12-02,AAPL,10,100.00,5.00,-105.00,USD,R-1\n"
        + "DEP,ACCT-001,2026-12-03,,,,,1000.00,USD,R-2\n"
        + "DEP,ACCT-001,2026-12-04,,,,,7.00,USD,\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-activity-endpoints-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Workflow_SurvivesARestartWithoutTheCallerKeepingAnyIdentifier()
    {
        string stageId;
        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            await SendAsync(client, HttpMethod.Put, UiApiRoutes.PortfolioActivityExchangeProfile.Replace("{profileId}", "legacy-broker"), LegacyProfile);
            // Opening 30 Nov: 100 AAPL, 10,000 USD. Closing 9 Dec: 110 AAPL, 10,000 - 105 + 1,000 = 10,895 USD.
            await StageHoldingsAsync(client, "2026-11-30", "100", "10000.00");
            await StageHoldingsAsync(client, "2026-12-09", "110", "10895.00");
            var stage = await SendAsync(client, HttpMethod.Post, UiApiRoutes.PortfolioActivityExchangeStages + "?profileId=legacy-broker&fileName=dec.csv", Activity);
            stageId = (string)stage["stageId"]!;
            ((string)stage["status"]!).Should().Be("ReadyWithExclusions");
            (await RetentionAsync(client, stageId))["state"]!.GetValue<string>().Should().Be("Open");
        }

        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            var profiles = await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioActivityExchangeProfiles);
            profiles["profiles"]!.AsArray().Select(p => (string)p!["profile"]!["profileId"]!)
                .Should().Equal(AccountActivitySchema.CanonicalProfileId, AccountActivitySchema.OfxProfileId, "legacy-broker");
            var listed = (await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioActivityExchangeStages))["stages"]!.AsArray().Single()!;
            ((string)listed["stageId"]!).Should().Be(stageId);
            ((string)listed["accountId"]!).Should().Be("ACCT-001");
            listed["rows"].Should().BeNull("a listing carries headers, never rows");

            var stage = await SendAsync(client, HttpMethod.Get, Stage(UiApiRoutes.PortfolioActivityExchangeStage, stageId));
            var retain = Stage(UiApiRoutes.PortfolioActivityExchangeStageRetain, stageId);
            var hash = (string)stage["stageHash"]!;
            using (var refused = await client.PostAsync(retain, Json($$"""{"expectedStageHash":"{{hash}}"}""")))
                refused.StatusCode.Should().Be(HttpStatusCode.Conflict, "a rejected row needs explicit consent");
            (await RetentionAsync(client, stageId))["state"]!.GetValue<string>().Should().Be("Open", "a refusal retains nothing");
            await SendAsync(client, HttpMethod.Post, retain, $$"""{"expectedStageHash":"{{hash}}","retainWithExclusions":true}""");
        }

        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            var retention = await RetentionAsync(client, stageId);
            retention["state"]!.GetValue<string>().Should().Be("Retained");
            retention["receipt"]!["newTransactions"]!.GetValue<int>().Should().Be(2);
            retention["receipt"]!["excluded"]!.GetValue<int>().Should().Be(1);
            retention["receipt"]!["retainedBy"]!.GetValue<string>().Should().Be("operator-a");

            var holdings = (await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioHoldingsMigrationStages))["stages"]!.AsArray();
            string HoldingsStage(string asOf) => (string)holdings.Single(s => (string)s!["asOfDate"]! == asOf)!["stageId"]!;
            var report = await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioActivityExchangeRollForwards
                + $"?openingStageId={HoldingsStage("2026-11-30")}&closingStageId={HoldingsStage("2026-12-09")}&cashDateBasis=TradeDate&activitySourceSystem=legacy-broker");
            ((string)report["status"]!).Should().Be("Reconciled");
            report["cash"]!.AsArray().Single()!["expectedClosing"]!.GetValue<decimal>().Should().Be(10_895m);
            report["instruments"]!.AsArray().Single()!["activityDelta"]!.GetValue<decimal>().Should().Be(10m);
        }
    }

    [Fact]
    public async Task ListingsAndRetention_AreClosedToOtherScopesAndToCallersWithoutThePermission()
    {
        string stageId;
        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            await SendAsync(client, HttpMethod.Put, UiApiRoutes.PortfolioActivityExchangeProfile.Replace("{profileId}", "legacy-broker"), LegacyProfile);
            await StageHoldingsAsync(client, "2026-11-30", "100", "10000.00");
            stageId = (string)(await SendAsync(client, HttpMethod.Post,
                UiApiRoutes.PortfolioActivityExchangeStages + "?profileId=legacy-broker&fileName=dec.csv", Activity))["stageId"]!;
        }

        await using (var other = await CreateAppAsync(company: "company-b"))
        {
            var client = other.GetTestClient();
            foreach (var route in new[] { UiApiRoutes.PortfolioActivityExchangeStages, UiApiRoutes.PortfolioHoldingsMigrationStages })
                (await SendAsync(client, HttpMethod.Get, route))["stages"]!.AsArray().Should().BeEmpty();
            (await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioActivityExchangeProfiles))["profiles"]!.AsArray().Select(p => (string)p!["profile"]!["profileId"]!)
                .Should().Equal([AccountActivitySchema.CanonicalProfileId, AccountActivitySchema.OfxProfileId], "only the built-in profiles are shared between companies");
            using var foreign = await client.GetAsync(Stage(UiApiRoutes.PortfolioActivityExchangeStageRetention, stageId));
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        foreach (var (permission, company) in new[] { (UserPermission.ViewStrategies, (string?)Company), (UserPermission.ManageFundStructure, null) })
        {
            await using var denied = await CreateAppAsync(permission, company);
            foreach (var route in new[]
                     {
                         UiApiRoutes.PortfolioActivityExchangeStages, UiApiRoutes.PortfolioActivityExchangeProfiles,
                         UiApiRoutes.PortfolioHoldingsMigrationStages, Stage(UiApiRoutes.PortfolioActivityExchangeStageRetention, stageId)
                     })
            {
                using var response = await denied.GetTestClient().GetAsync(route);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden, route);
            }
        }
    }

    [Fact]
    public async Task CancellationAndIdentityBasis_WorkOverHttpWithTheHostsOwnSecurityMaster()
    {
        const string head = "Kind,Acct,Date,Symbol,Units,Gross,Fee,Net,Ccy,Ref\n";
        const string kept = "BOT,ACCT-001,2026-12-02,AAPL,10,100.00,5.00,-105.00,USD,R-1\n";
        const string dropped = "BOT,ACCT-001,2026-12-03,AAPL,2,20.00,0,-20.00,USD,R-2\n";
        const string last = "DEP,ACCT-001,2026-12-04,,,,,1000.00,USD,R-3\n";
        var security = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(SecurityCanonicalResolution.Resolve(security));
        await using var app = await CreateAppAsync(resolver: resolver);
        var client = app.GetTestClient();
        await SendAsync(client, HttpMethod.Put, UiApiRoutes.PortfolioActivityExchangeProfile.Replace("{profileId}", "legacy-broker"), LegacyProfile);
        var stages = UiApiRoutes.PortfolioActivityExchangeStages + "?profileId=legacy-broker&fileName=dec.csv";
        async Task<(string Id, string Hash, JsonNode Body)> StageAsync(string rows)
        {
            var stage = await SendAsync(client, HttpMethod.Post, stages, head + rows);
            return ((string)stage["stageId"]!, (string)stage["stageHash"]!, stage);
        }

        var first = await StageAsync(kept + dropped + last);
        first.Body["notInFile"].Should().BeNull();
        await SendAsync(client, HttpMethod.Post, Stage(UiApiRoutes.PortfolioActivityExchangeStageRetain, first.Id), $$"""{"expectedStageHash":"{{first.Hash}}"}""");
        var later = await StageAsync(kept + last);
        ((string)later.Body["notInFile"]!.AsArray().Single()!["sourceTransactionId"]!).Should().Be("R-2");
        var retain = Stage(UiApiRoutes.PortfolioActivityExchangeStageRetain, later.Id);
        using (var refused = await client.PostAsync(retain, Json($$"""{"expectedStageHash":"{{later.Hash}}","cancelTransactionIds":["R-2"]}""")))
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a cancellation states its reason");
        await SendAsync(client, HttpMethod.Post, retain,
            $$"""{"expectedStageHash":"{{later.Hash}}","cancelTransactionIds":["R-2"],"cancellationReason":"Bust notice"}""");
        (await RetentionAsync(client, later.Id))["receipt"]!["cancelled"]!.GetValue<int>().Should().Be(1);

        // 100 + 10 = 110 units and 10,000 - 105 + 1,000 = 10,895 USD once R-2 is cancelled. The closing file names the ISIN.
        await StageHoldingsAsync(client, "2026-11-30", "100", "10000.00");
        await SendAsync(client, HttpMethod.Post, UiApiRoutes.PortfolioHoldingsMigrationStages
                + $"?profileId={HoldingsSnapshotSchema.CanonicalProfileId}&fileName=h.csv",
            HoldingsHeader + "1,position,ACCT-001,2026-12-09,ISIN,US0378331005,equity,110,USD,,,,\n1,cash,ACCT-001,2026-12-09,,,,,USD,,,10895.00,\n");
        var holdings = (await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioHoldingsMigrationStages))["stages"]!.AsArray();
        string HoldingsStage(string asOf) => (string)holdings.Single(s => (string)s!["asOfDate"]! == asOf)!["stageId"]!;
        var roll = UiApiRoutes.PortfolioActivityExchangeRollForwards
            + $"?openingStageId={HoldingsStage("2026-11-30")}&closingStageId={HoldingsStage("2026-12-09")}&cashDateBasis=TradeDate&activitySourceSystem=legacy-broker";
        ((string)(await SendAsync(client, HttpMethod.Get, roll))["status"]!).Should().Be("Breaks", "a ticker never matches an ISIN unless the caller asks for it");
        var report = await SendAsync(client, HttpMethod.Get, roll + "&identityBasis=SecurityMasterAsOf");
        ((string)report["status"]!).Should().Be("Reconciled");
        ((string)report["instruments"]!.AsArray().Single()!["instrumentKey"]!).Should().Be($"SECURITY:{security:D}:USD");
        using var unknown = await client.GetAsync(roll + "&identityBasis=Guess");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LotWorkflow_RestoredForeignRecordCannotLeakThroughReplayOrExport()
    {
        const string lots = "schema_version,account_id,as_of_date,instrument_id_type,instrument_id,lot_id,acquisition_date,holding_period_start,quantity,cost_per_unit,cost_total,currency\n"
            + "1,ACCT-001,2026-12-09,TICKER,AAPL,L-1,2024-01-05,,100,,1000.00,USD\n";
        var stages = UiApiRoutes.PortfolioLotExchangeStages + $"?profileId={LotExchangeSchema.CanonicalProfileId}&fileName=lots.csv";
        string firstId;
        string otherId;
        await using (var app = await CreateAppAsync())
        {
            firstId = (string)(await SendAsync(app.GetTestClient(), HttpMethod.Post, stages, lots))["stageId"]!;
        }
        await using (var other = await CreateAppAsync(company: "company-b"))
        {
            otherId = (string)(await SendAsync(other.GetTestClient(), HttpMethod.Post, stages, lots.Replace("ACCT-001", "ACCT-002")))["stageId"]!;
        }

        // Simulate restoring an intact record into the wrong company's directory.
        string PathFor(string id) => Directory.GetFiles(_root, id + ".json", SearchOption.AllDirectories).Single();
        var path = PathFor(firstId);
        var original = await File.ReadAllBytesAsync(path);
        File.Copy(PathFor(otherId), path, overwrite: true);
        await using var restarted = await CreateAppAsync();
        using var client = restarted.GetTestClient();
        var listing = await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioLotExchangeStages);
        listing["stages"]!.AsArray().Should().BeEmpty();
        ((int)listing["unreadable"]!).Should().Be(1);
        using var replay = await client.PostAsync(stages, Json(lots));
        replay.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await replay.Content.ReadAsStringAsync()).Should().NotContain("ACCT-002").And.NotContain(otherId);
        foreach (var route in new[] { UiApiRoutes.PortfolioLotExchangeStage, UiApiRoutes.PortfolioLotExchangeStageLotsCsv,
                     UiApiRoutes.PortfolioLotExchangeStageLotsXlsx, UiApiRoutes.PortfolioLotExchangeStageRejectionsCsv })
        {
            using var denied = await client.GetAsync(Stage(route, firstId));
            denied.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await denied.Content.ReadAsStringAsync()).Should().NotContain("ACCT-002").And.NotContain(otherId);
        }

        await File.WriteAllBytesAsync(path, original);
        var recovered = await SendAsync(client, HttpMethod.Post, stages, lots);
        ((string)recovered["stageId"]!).Should().Be(firstId);
        (await client.GetStringAsync(Stage(UiApiRoutes.PortfolioLotExchangeStageLotsCsv, firstId))).Should().Be(lots);
    }

    [Fact]
    public async Task LotWorkflow_StagesTiesOutAndExportsOverHttpAndIsClosedToOthers()
    {
        const string lots = "schema_version,account_id,as_of_date,instrument_id_type,instrument_id,lot_id,acquisition_date,holding_period_start,quantity,cost_per_unit,cost_total,currency\n"
            + "1,ACCT-001,2026-12-09,TICKER,AAPL,L-1,2024-01-05,,100,,1000.00,USD\n1,ACCT-001,2026-12-09,TICKER,AAPL,L-2,2026-12-02,,10,,105.00,USD\n";
        var stages = UiApiRoutes.PortfolioLotExchangeStages + $"?profileId={LotExchangeSchema.CanonicalProfileId}&fileName=lots.csv";
        string stageId;
        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            await StageHoldingsAsync(client, "2026-12-09", "110", "0");
            stageId = (string)(await SendAsync(client, HttpMethod.Post, stages, lots))["stageId"]!;
        }

        await using (var app = await CreateAppAsync())
        {
            var client = app.GetTestClient();
            var listed = (await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioLotExchangeStages))["stages"]!.AsArray().Single()!;
            ((string)listed["stageId"]!).Should().Be(stageId);
            var holdings = (string)(await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioHoldingsMigrationStages))["stages"]!.AsArray().Single()!["stageId"]!;
            // 100 + 10 = 110 units; the snapshot states no cost, so cost cannot be tied out.
            var report = await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioLotExchangeTieOuts + $"?lotStageId={stageId}&holdingsStageId={holdings}");
            ((string)report["lotStageId"]!).Should().Be(stageId);
            ((string)report["holdingsStageId"]!).Should().Be(holdings);
            ((string)report["identityBasis"]!).Should().Be("SourceIdentifiers");
            ((string)report["status"]!).Should().Be("NotComparable");
            ((string)report["lines"]!.AsArray().Single()!["quantityStatus"]!).Should().Be("Matched");

            using var csv = await client.GetAsync(Stage(UiApiRoutes.PortfolioLotExchangeStageLotsCsv, stageId));
            csv.Headers.GetValues("X-Meridian-Exchange-Schema").Should().Equal("meridian.open-lots/1");
            (await csv.Content.ReadAsStringAsync()).Should().Be(lots);
            using var workbook = await client.GetAsync(Stage(UiApiRoutes.PortfolioLotExchangeStageLotsXlsx, stageId));
            workbook.StatusCode.Should().Be(HttpStatusCode.OK);
            using var unstated = await client.GetAsync(UiApiRoutes.PortfolioLotExchangeComparisons + $"?sourceStageId={stageId}&destinationStageId={stageId}");
            unstated.StatusCode.Should().Be(HttpStatusCode.BadRequest, "how lots are paired is always stated");

            var otherFile = lots.Replace("10,,105.00", "11,,120.00", StringComparison.Ordinal);
            var destination = (string)(await SendAsync(client, HttpMethod.Post, stages, otherFile))["stageId"]!;
            var compared = await SendAsync(client, HttpMethod.Get, UiApiRoutes.PortfolioLotExchangeComparisons
                + $"?sourceStageId={stageId}&destinationStageId={destination}&matchBasis=LotId");
            ((string)compared["sourceStageId"]!).Should().Be(stageId);
            ((string)compared["destinationStageId"]!).Should().Be(destination);
            ((string)compared["matchBasis"]!).Should().Be("LotId");
            ((string)compared["status"]!).Should().Be("Breaks");

            // Kestrel refuses a header with other characters, which made such a file impossible to export.
            var umlaut = (string)(await SendAsync(client, HttpMethod.Post, stages, lots.Replace("currency\n", "currency,W\u00e4hrung\n").Replace("USD\n", "USD,EUR\n")))["stageId"]!;
            using var named = await client.GetAsync(Stage(UiApiRoutes.PortfolioLotExchangeStageLotsCsv, umlaut));
            named.Headers.GetValues("X-Meridian-Exchange-Omitted-Fields").Should().Equal("unmapped source columns: W\\u00E4hrung");

            // One unit more than a decimal can hold: refused with a reason, not a server error.
            var largest = (string)(await StageHoldingsAsync(client, "2026-12-09", "79228162514264337593543950335", "1"))["stageId"]!;
            var shorted = (string)(await SendAsync(client, HttpMethod.Post, stages, lots.Replace(",100,,1000.00", ",-100,,1000.00")))["stageId"]!;
            using var overflow = await client.GetAsync(UiApiRoutes.PortfolioLotExchangeTieOuts + $"?lotStageId={shorted}&holdingsStageId={largest}");
            overflow.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        }

        await using (var other = await CreateAppAsync(company: "company-b"))
        {
            using var foreign = await other.GetTestClient().GetAsync(Stage(UiApiRoutes.PortfolioLotExchangeStage, stageId));
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        await using var denied = await CreateAppAsync(UserPermission.ViewStrategies);
        using var refused = await denied.GetTestClient().GetAsync(UiApiRoutes.PortfolioLotExchangeStages);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static string Stage(string route, string stageId) => route.Replace("{stageId}", stageId, StringComparison.Ordinal);

    private static Task<JsonNode> RetentionAsync(HttpClient client, string stageId)
        => SendAsync(client, HttpMethod.Get, Stage(UiApiRoutes.PortfolioActivityExchangeStageRetention, stageId));

    private static Task<JsonNode> StageHoldingsAsync(HttpClient client, string asOf, string units, string usd)
        => SendAsync(client, HttpMethod.Post, UiApiRoutes.PortfolioHoldingsMigrationStages
                + $"?profileId={HoldingsSnapshotSchema.CanonicalProfileId}&fileName=h-{asOf}.csv",
            HoldingsHeader + $"1,position,ACCT-001,{asOf},TICKER,AAPL,equity,{units},USD,,,,\n1,cash,ACCT-001,{asOf},,,,,USD,,,{usd},\n");

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonNode> SendAsync(HttpClient client, HttpMethod method, string route, string? body = null)
    {
        using var request = new HttpRequestMessage(method, route) { Content = body is null ? null : Json(body) };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{method} {route}: {text}");
        return JsonNode.Parse(text)!;
    }

    private async Task<WebApplication> CreateAppAsync(
        UserPermission permissions = UserPermission.ManageFundStructure, string? company = Company, ISecurityResolver? resolver = null)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        if (!File.Exists(path))
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, new HttpClient(new OfflineHandler())),
            watchlists, new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        // Registered by type, as the workstation host does, so the optional resolver comes from the container.
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(runs);
        if (resolver is not null)
            builder.Services.AddSingleton(resolver);
        builder.Services.AddSingleton<HoldingsMigrationService>();
        builder.Services.AddSingleton<AccountActivityExchangeService>();
        builder.Services.AddSingleton<LotExchangeService>();
        builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter("test")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            if (company is not null)
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            await next();
        });
        app.UseRateLimiter();
        app.MapHoldingsMigrationEndpoints();
        app.MapAccountActivityExchangeEndpoints();
        app.MapLotExchangeEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("A file exchange never reads a broker.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
