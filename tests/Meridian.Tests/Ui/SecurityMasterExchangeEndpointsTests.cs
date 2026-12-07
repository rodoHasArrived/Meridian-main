using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The exchange routes end to end over the HTTP surface: export a package, review it on a receiving
/// installation, and refuse an altered one. Neither route writes.
/// </summary>
public sealed class SecurityMasterExchangeEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ExportedPackage_ReviewsOnAnEmptyInstallation_AsAllMissing_WithCreatePlan()
    {
        await using var source = await CreateAppAsync(SecurityMasterExchangeTests.SourceStore());
        using var export = await source.GetTestClient().GetAsync("/api/security-master/exchange/package");
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        var packageJson = await export.Content.ReadAsStringAsync();
        var read = SecurityMasterExchangePackageReader.Read(packageJson);
        read.IsValid.Should().BeTrue();
        export.Headers.GetValues("X-Meridian-Exchange-Content-Sha256").Single().Should().Be(read.Package!.ContentSha256);
        export.Headers.GetValues("X-Meridian-Exchange-Schema").Single().Should().Be("meridian.security-master-exchange/v1");

        await using var receiver = await CreateAppAsync(new SecurityMasterExchangeTests.ExchangeFakeStore([]));
        using var review = await receiver.GetTestClient().PostAsJsonAsync(
            "/api/security-master/exchange/reconcile", new SecurityMasterExchangeReconcileRequest(packageJson), Json);

        review.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("verified").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("reconciliation").GetProperty("securitiesCompared").GetInt32().Should().Be(3);
        body.RootElement.GetProperty("reconciliation").GetProperty("isComplete").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("importPlan").GetProperty("rows").EnumerateArray()
            .Select(row => row.GetProperty("disposition").ToString())
            .Should().HaveCount(3).And.OnlyContain(d => d == "Create" || d == "0");
    }

    [Fact]
    public async Task AlteredPackage_IsRefusedWith422()
    {
        var package = await new SecurityMasterExchangeExporter(SecurityMasterExchangeTests.SourceStore()).ExportAsync("ops.exporter");
        var tampered = SecurityMasterExchangePackageReader.Serialize(package).Replace("Example B Ordinary", "Example B Preferred", StringComparison.Ordinal);
        await using var receiver = await CreateAppAsync(new SecurityMasterExchangeTests.ExchangeFakeStore([]));

        using var review = await receiver.GetTestClient().PostAsJsonAsync(
            "/api/security-master/exchange/reconcile", new SecurityMasterExchangeReconcileRequest(tampered), Json);

        review.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await review.Content.ReadAsStringAsync()).Should().Contain("Content hash mismatch");
    }

    [Fact]
    public async Task CsvRenderings_ReportTheRowsTheyLeaveOut_AndUnknownFormatsAreRejected()
    {
        await using var app = await CreateAppAsync(SecurityMasterExchangeTests.SourceStore());
        var client = app.GetTestClient();

        using var csv = await client.GetAsync("/api/security-master/exchange/package?format=import-csv");
        csv.StatusCode.Should().Be(HttpStatusCode.OK);
        csv.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        csv.Headers.GetValues("X-Meridian-Exchange-Rows-Written").Single().Should().Be("2");
        csv.Headers.GetValues("X-Meridian-Exchange-Rows-Omitted").Single().Should().Be("1");

        using var crosswalk = await client.GetAsync("/api/security-master/exchange/package?format=crosswalk-csv&includeInactive=true");
        (await crosswalk.Content.ReadAsStringAsync()).Should().Contain(",Ticker,EXD,");

        (await client.GetAsync("/api/security-master/exchange/package?format=xml")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<WebApplication> CreateAppAsync(ISecurityMasterStore store)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterQueryService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new SecurityMasterExchangeExporter(store));
        var reconciler = new SecurityMasterExchangeReconciler(store);
        builder.Services.AddSingleton(reconciler);
        builder.Services.AddSingleton(new SecurityMasterExchangeReviewer(new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store), reconciler));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewSecurityMaster;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "casey.doyle";
            await next();
        });
        app.MapSecurityMasterEndpoints(Json);

        await app.StartAsync();
        return app;
    }
}
