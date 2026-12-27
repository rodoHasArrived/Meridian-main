using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Banking;
using Meridian.Identity.Auth;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Integration.EndpointTests;

public sealed class ExternalLiabilityEndpointTests
{
    private const string FundQuery = "?fundProfileId=own-fund";
    private const string Observation = """
        {"lenderName":"First Bank","facilityKind":"SecuritiesBackedLine","currency":"USD","asOfDate":"2026-11-30","source":"Statement",
         "evidenceReference":"statement-2026-11","principalOutstanding":"250000.10","committedLimit":"1000000"}
        """;

    [Fact]
    public async Task RecordListAndTotal_KeepExactTextUnknownsAndTheAuthenticatedOperator()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();

        using var posted = await PostAsync(client, Observation.Replace("\"currency\"", "\"recordedBy\":\"forged\",\"currency\""));
        posted.StatusCode.Should().Be(HttpStatusCode.Created);
        var recorded = await posted.Content.ReadFromJsonAsync<JsonElement>();
        recorded.GetProperty("recordedBy").GetString().Should().Be("owner");
        recorded.GetProperty("principalOutstanding").GetString().Should().Be("250000.10");
        recorded.GetProperty("accruedInterest").ValueKind.Should().Be(JsonValueKind.Null);

        var list = await client.GetFromJsonAsync<JsonElement>(UiApiRoutes.FundAccountExternalLiabilities + FundQuery);
        list.GetProperty("facilities")[0].GetProperty("current").GetProperty("facilityKind").GetString().Should().Be("SecuritiesBackedLine");
        list.GetProperty("facilities")[0].GetProperty("history").GetArrayLength().Should().Be(1);

        var body = await client.GetStringAsync(UiApiRoutes.FundAccountExternalLiabilityTotals + FundQuery);
        var totals = JsonDocument.Parse(body).RootElement;
        totals.GetProperty("externalLiabilities")[0].GetProperty("principalOutstanding").GetString().Should().Be("250000.10");
        totals.GetProperty("externalLiabilities")[0].GetProperty("facilitiesWithUnknownAccruedInterest").GetInt32().Should().Be(1);
        // No broker reports are available on this host: that is said, and is not shown as nothing owed.
        totals.GetProperty("brokerMargin").ValueKind.Should().Be(JsonValueKind.Null);
        totals.GetProperty("notes").EnumerateArray().Select(note => note.GetString()).Should().Contain(note => note!.Contains("Broker margin could not be shown"));
        body.Should().NotContain("749999.90", "an undrawn limit is never stated");
    }

    [Theory]
    [InlineData("tenant-b", "company-a", UserPermission.AdminMaintenance)]
    [InlineData("tenant-a", "company-b", UserPermission.AdminMaintenance)]
    [InlineData("tenant-a", "company-a", UserPermission.ViewTrades)]
    [InlineData("tenant-a", "company-a", UserPermission.ManageDirectLending)]
    public async Task EveryRoute_RefusesACallerWithoutTheFund(string tenant, string company, UserPermission permission)
    {
        await using var app = await CreateAppAsync(tenant, company, permission);
        using var client = app.GetTestClient();

        (await PostAsync(client, Observation)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UiApiRoutes.FundAccountExternalLiabilities + FundQuery)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UiApiRoutes.FundAccountExternalLiabilityTotals + FundQuery)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InvalidRequests_SayWhatIsWrong()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();

        (await client.GetAsync(UiApiRoutes.FundAccountExternalLiabilities)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var refused = await PostAsync(client, Observation.Replace("250000.10", "-1"));
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("cannot be negative");
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string json)
        => client.PostAsync(UiApiRoutes.FundAccountExternalLiabilities + FundQuery, new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<WebApplication> CreateAppAsync(
        string tenant = "tenant-a", string company = "company-a", UserPermission permission = UserPermission.AdminMaintenance)
    {
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.ResolveAsync("own-fund", Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("own-fund", "tenant-a", "company-a"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new ExternalLiabilityService(new FilePrivateCapitalRecordStore(
            Path.Combine(Path.GetTempPath(), "meridian-tests", "external-liability-endpoints", Guid.NewGuid().ToString("N")))));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "owner";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            await next();
        });
        app.MapFundAccountEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
