using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Audit.Compliance;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Guards the audit extract an auditor pages through: no event may be missed or repeated, and a
/// page must never report integrity for only the part it returned.
/// </summary>
public sealed class ComplianceAuditExtractEndpointTests
{
    private const string Route = "/api/compliance/audit/extract";

    [Fact]
    public async Task Extract_FollowingNextAfter_ReturnsEveryEventOnce()
    {
        await using var app = await CreateAppAsync(eventCount: 5);
        using var client = app.GetTestClient();

        var seen = new List<string>();
        int? after = 0;
        while (after is not null)
        {
            using var page = await ReadAsync(client, $"{Route}?after={after}&limit=2");
            var root = page.RootElement;
            root.GetProperty("integrityValid").GetBoolean().Should().BeTrue();
            root.GetProperty("totalCount").GetInt32().Should().Be(5);
            root.GetProperty("events").GetArrayLength().Should().BeLessThanOrEqualTo(2);
            seen.AddRange(root.GetProperty("events").EnumerateArray().Select(static item => item.GetProperty("objectId").GetString()!));
            after = root.GetProperty("nextAfter") is { ValueKind: JsonValueKind.Number } next ? next.GetInt32() : null;
        }

        seen.Should().Equal("payment-0", "payment-1", "payment-2", "payment-3", "payment-4");
    }

    [Fact]
    public async Task Extract_WithoutPaging_StillReturnsTheWholeChain()
    {
        await using var app = await CreateAppAsync(eventCount: 3);
        using var client = app.GetTestClient();

        using var extract = await ReadAsync(client, Route);

        extract.RootElement.GetProperty("events").GetArrayLength().Should().Be(3);
        extract.RootElement.GetProperty("nextAfter").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("after=-1")]
    [InlineData("limit=0")]
    [InlineData("limit=1001")]
    public async Task Extract_WithInvalidPaging_IsRejected(string query)
    {
        await using var app = await CreateAppAsync(eventCount: 1);
        using var client = app.GetTestClient();

        (await client.GetAsync($"{Route}?{query}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<JsonDocument> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<WebApplication> CreateAppAsync(int eventCount)
    {
        var audit = new ImmutableAuditLogService();
        var actor = new ActorContext("auditor-1", ["Compliance"], "Audit", "127.0.0.1", "device-1", MfaSatisfied: true);
        for (var index = 0; index < eventCount; index++)
        {
            audit.Append(actor, new ComplianceActionRequest(
                SensitiveAction.PaymentRelease, "Payment", $"payment-{index}", null, null, $"corr-{index}", "fund-1"));
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(audit);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "auditor-1";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ManageCompliance;
            await next();
        });
        app.MapComplianceEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
