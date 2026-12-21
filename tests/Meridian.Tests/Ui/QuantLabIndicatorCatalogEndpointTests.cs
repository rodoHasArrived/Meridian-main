using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.QuantScript.Api;
using Meridian.QuantScript.Compilation;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The Quant Lab indicator catalog endpoint and the breadth template that uses the LEAN ports.
/// </summary>
public sealed class QuantLabIndicatorCatalogEndpointTests
{
    [Fact]
    public async Task Indicators_ListsEveryCatalogEntryWithProvenance_WithoutAScriptRunner()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/quant/indicators");
        var body = await response.Content.ReadFromJsonAsync<QuantIndicatorsResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body!.Indicators.Select(i => i.Id).Should().Equal(IndicatorCatalog.All.Select(d => d.Id));

        var mass = body.Indicators.Single(i => i.Id == "lean-mass-index");
        mass.Source.Should().Be("LeanSourcePort");
        mass.ComponentId.Should().Be("quantconnect.lean.indicators");
        mass.ComponentVersion.Should().Be("8d37eb82315f2c806a82cf467a72e335c78bdda8");
        mass.UpstreamPath.Should().Be("Indicators/MassIndex.cs");
        mass.License.Should().Be("Apache-2.0");
        mass.WarmUpBarsAtDefaults.Should().Be(41);
        mass.Parameters.Select(p => (p.Name, p.DefaultValue)).Should().Equal(("emaPeriod", 9d), ("sumPeriod", 25d));

        body.Indicators.Single(i => i.Id == "lean-arms-index").Inputs.Should().Be("Universe");
        body.Indicators.Single(i => i.Id == "rsi").Source.Should().Be("SkenderPackage");
    }

    [Fact]
    public async Task Indicators_RequiresStrategyPermission()
    {
        await using var app = await CreateAppAsync(UserPermission.None);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/quant/indicators");

        response.IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task MarketBreadthTemplate_CompilesAgainstTheScriptApi()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        using var client = app.GetTestClient();

        var templates = await client.GetFromJsonAsync<QuantTemplatesResponse>("/api/quant/templates", new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var template = templates!.Templates.Single(t => t.Id == "market-breadth");

        var compiler = new RoslynScriptCompiler(NullLogger<RoslynScriptCompiler>.Instance);
        var result = await compiler.CompileAsync(template.Source);

        result.Diagnostics.Where(d => d.Severity == "Error").Should().BeEmpty();
        result.Success.Should().BeTrue();
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "strategy-user";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next(context);
        });
        app.MapQuantLabEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
