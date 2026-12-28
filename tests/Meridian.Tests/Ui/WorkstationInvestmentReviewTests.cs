using Microsoft.Extensions.Configuration;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Tests.InvestmentReview;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    internal static async Task VerifyScopedReviewAsync(ReviewGrant grant, Action<IServiceCollection> register,
        string label, string expected, Action<bool> delay, Task started)
    {
        var scope = grant.Scope;
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { InvestmentReview = new { Grants = new[] { grant } } }));
        var config = new ConfigurationBuilder().AddJsonStream(json).Build();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IConfiguration>(config);
            register(services);
        }, currentUserPermissions: UserPermission.ViewTrades | UserPermission.ViewReporting | UserPermission.ViewDirectLending,
            currentUserName: grant.Actor, currentUserCompanyId: scope.Company, currentUserTenantId: scope.Tenant);
        var client = app.GetTestClient();
        var url = $"/api/workstation/investment-review?entity={scope.Entity}&account={scope.Account}" +
            $"&instrumentRevision={scope.InstrumentRevision}&population={scope.Population}&currency={scope.Currency}" +
            $"&family={scope.Family}&asOf=2024-02-29&cutoff=2024-02-29T13:00Z";
        var priorUrl = url.Replace("T13:00Z", "T12:00Z", StringComparison.Ordinal);
        var prior = await client.GetStringAsync(priorUrl);
        prior.Should().Contain("Missing reviewed terms").And.NotContain("Revisions");
        var reads = await Task.WhenAll(client.GetStringAsync(url), client.GetStringAsync(url));
        reads[0].Should().Be(reads[1]);
        using var response = JsonDocument.Parse(reads[0]);
        response.RootElement.GetProperty("lines").EnumerateArray().Should().Contain(x =>
            x.GetProperty("label").GetString() == label && x.GetProperty("value").GetString() == expected);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        delay(true);
        var pending = client.GetAsync(url, stop.Token);
        await started.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        delay(false);
        (await client.GetStringAsync(url)).Should().Be(reads[0]);
        (await client.GetStringAsync(priorUrl)).Should().Be(prior);
        var denied = await client.GetAsync(url.Replace(scope.Account, Guid.NewGuid().ToString()));
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await denied.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task InvestmentReview_RequiresExactScopeAndReplaysOneLot()
    {
        var scope = new ReviewScope("tenant-test", "tenant-test", "entity", "A", "asset", "lot", "USD", "F");
        var lot = new Bullet("AC", "FV", 960, 0, 100, .05m, 40, 968, 1, 1, 0, 0, 0, 0, 0, 0, false, 950, 965, 950);
        var first = new ReviewSnapshot(scope, new(2024, 2, 29), new(2024, 2, 29, 12, 0, 0, TimeSpan.Zero),
            "source", 1, null, "policy", JsonSerializer.SerializeToElement(lot));
        var fix = first with
        {
            Known = first.Known.AddHours(1),
            Revision = 2,
            Replaces = 1,
            Facts = JsonSerializer.SerializeToElement(lot with { RemainingCleanMark = 953 })
        };
        var source = new ProjectionTests.ReplaySource([fix, first]);
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new ReviewReader([new("ops-user", scope, "lot")], source)),
            currentUserPermissions: UserPermission.ViewTrades | UserPermission.ViewReporting);
        var client = app.GetTestClient();
        const string url = "/api/workstation/investment-review?entity=entity&account=A&instrumentRevision=asset" +
            "&population=lot&currency=USD&family=F&asOf=2024-02-29&cutoff=2024-02-29T12:00Z";
        var old = await client.GetStringAsync(url);
        old.Should().Contain("\"-18\"").And.Contain("\"-3\"");
        (await client.GetStringAsync(url.Replace("T12", "T13"))).Should().Contain("\"-15\"");
        (await client.GetStringAsync(url)).Should().Be(old);
        (await client.GetAsync(url.Replace("account=A", "account=B"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        client.DefaultRequestHeaders.Add("X-Meridian-Test-User", "other");
        (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        source.History.Should().Equal(fix, first);
    }
}
