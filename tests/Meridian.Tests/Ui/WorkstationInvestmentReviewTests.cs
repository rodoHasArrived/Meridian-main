using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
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
        var path = Path.GetTempFileName();
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { fix, first });
            await File.WriteAllBytesAsync(path, bytes);
            await using var app = await CreateAppAsync(services =>
                services.AddSingleton(new ReviewReader([new("ops-user", scope, path)])),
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
            (await File.ReadAllBytesAsync(path)).Should().Equal(bytes);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
