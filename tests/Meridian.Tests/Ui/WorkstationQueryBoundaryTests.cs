using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Query;
using Meridian.Storage.Services;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class WorkstationQueryBoundaryTests
{
    [Theory]
    [InlineData(UserRole.ReadOnly)]
    [InlineData(UserRole.Admin)]
    public async Task QueryRoute_RetainsMarketResultsButNeverGovernanceRecords(UserRole role)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(QueryRoute_RetainsMarketResultsButNeverGovernanceRecords));
        var root = Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "data")).FullName;
        var trades = Directory.CreateDirectory(Path.Combine(root, "SPY", "Trade"));
        var market = Path.Combine(trades.FullName, "2026-06-15.jsonl");
        await File.WriteAllTextAsync(market, "{\"price\":400}\n");
        string[] protectedFiles =
        [
            "governance/manual-journal-drafts.json",
            "governance/reconciliation-break-queue.json",
            "governance/user-access-assignments.json",
            "governance/fund-structure.json",
            "ledger/postings.jsonl",
            "reporting/issued.jsonl",
            "workstation/cases.jsonl",
            "tenants/other-company/SPY/Trade/2026-06-15.jsonl"
        ];
        foreach (var relativePath in protectedFiles)
        {
            var file = new FileInfo(Path.Combine(root, relativePath));
            file.Directory!.Create();
            await File.WriteAllTextAsync(file.FullName, "{\"price\":999}\n");
        }

        var storage = new StorageOptions { RootPath = root };
        var catalog = new StorageCatalogService(root, storage);
        await catalog.InitializeAsync();
        Assert.True((await catalog.ScanDirectoryAsync(trades.FullName)).Success);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new DuckDbQueryService(catalog, storage));
        builder.Services.Configure<DataQueryOptions>(options =>
            options.RetainedResultsRoot = Path.Combine(artifacts.RootPath, "private"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-test";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "test-operator";
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = role;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = RolePermissions.For(role);
            await next();
        });
        app.MapWorkstationEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        using var client = app.GetTestClient();
        async Task<DataQueryResult> ReadAsync(string path)
        {
            var sql = $"SELECT price FROM read_json_auto('{path.Replace("'", "''", StringComparison.Ordinal)}')";
            using var response = await client.PostAsJsonAsync("/api/workstation/data/query", new { sql });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<DataQueryResult>())!;
        }

        var allowed = await ReadAsync(market);
        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal("400", Assert.Single(allowed.Rows)[0]);
        Assert.NotNull(allowed.ExecutionId);
        foreach (var relativePath in protectedFiles)
        {
            var denied = await ReadAsync(Path.Combine(root, relativePath));
            Assert.False(denied.Success, relativePath);
            Assert.Null(denied.ExecutionId);
            Assert.Empty(denied.Rows);
            Assert.Contains("market data", denied.Error);
            Assert.DoesNotContain(root, denied.Error);
        }
    }
}
