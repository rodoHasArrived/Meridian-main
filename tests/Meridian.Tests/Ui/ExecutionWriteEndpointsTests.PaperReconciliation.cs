using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Testing;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    [Fact]
    public async Task SessionTca_OverHttp_PreservesExplicitZeroAndMissingCommissionCoverage()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SessionTca_OverHttp_PreservesExplicitZeroAndMissingCommissionCoverage));
        await using var app = await CreateAppAsync(
            services => RegisterSessionServices(services, artifacts.RootPath),
            currentUserPermissions: UserPermission.ViewTrades);
        var persistence = app.Services.GetRequiredService<PaperSessionPersistenceService>();
        var session = await persistence.CreateSessionAsync(new("cost-study", "Fee coverage", 10_000m, ["FREE", "UNKNOWN"]));
        await persistence.RecordFillAsync(session.SessionId, CreateFill("FREE", 2m, 50m) with { Commission = 0m });
        await persistence.RecordFillAsync(session.SessionId, CreateFill("UNKNOWN", 5m, 100m));

        using var response = await app.GetTestClient().GetAsync($"/api/execution/sessions/{session.SessionId}/tca");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var costs = document.RootElement.GetProperty("costSummary");
        costs.GetProperty("totalFills").GetInt32().Should().Be(2);
        var coverage = costs.GetProperty("commissionCoverage");
        coverage.GetProperty("reportedFills").GetInt32().Should().Be(1);
        coverage.GetProperty("reportedNotional").GetDecimal().Should().Be(100m);
        var bySymbol = document.RootElement.GetProperty("symbolSummaries").EnumerateArray()
            .ToDictionary(symbol => symbol.GetProperty("symbol").GetString()!, symbol => symbol.GetProperty("commissionCoverage"));
        bySymbol["FREE"].GetProperty("reportedRateBps").GetDecimal().Should().Be(0m);
        bySymbol["UNKNOWN"].GetProperty("reportedRateBps").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task SessionTca_ViewTradesOutsideAccountScope_ReturnsNoReportAndLeavesSessionUnchanged()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SessionTca_ViewTradesOutsideAccountScope_ReturnsNoReportAndLeavesSessionUnchanged));
        var owner = Guid.Parse("5d476840-e677-4495-bf37-f612c155507e");
        await using var app = await CreateAppAsync(
            services => RegisterSessionServices(services, artifacts.RootPath,
                (accountId, _) => Task.FromResult(accountId == owner ? "USD" : null)),
            currentUserPermissions: UserPermission.ViewTrades,
            allowedAccountScopes: [Guid.Parse("2237dc2b-b5aa-4c46-b016-2be2519a3d68")]);
        var persistence = app.Services.GetRequiredService<PaperSessionPersistenceService>();
        var session = await persistence.CreateSessionAsync(new("scoped-costs", "Synthetic account", 500m, ["TEST"])
        {
            FinancialAccountId = owner.ToString("D")
        });
        var before = persistence.GetSession(session.SessionId)!;

        using var response = await app.GetTestClient().GetAsync($"/api/execution/sessions/{session.SessionId}/tca");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("costSummary").And.NotContain("scoped-costs");
        var after = persistence.GetSession(session.SessionId)!;
        after.FillCount.Should().Be(before.FillCount);
        after.LedgerEntryCount.Should().Be(before.LedgerEntryCount);
        after.Portfolio!.Cash.Should().Be(before.Portfolio!.Cash);
    }

    [Fact]
    public async Task PaperReconciliation_RequiresLocalAdminAndReturnsExactScopeUsingDurableJournal()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PaperReconciliation_RequiresLocalAdminAndReturnsExactScopeUsingDurableJournal));
        var receiptStore = new PaperSessionDailyReconciliationStore(Path.Combine(artifacts.RootPath, "paper-reconciliation"));
        string path;
        string latestPath;
        await using (var app = await CreateAppAsync(
            services =>
            {
                RegisterSessionServices(services, artifacts.RootPath);
                services.AddSingleton(receiptStore);
            },
            currentUserPermissions: UserPermission.ViewTrades | UserPermission.AdminMaintenance))
        {
            var persistence = app.Services.GetRequiredService<PaperSessionPersistenceService>();
            var session = await persistence.CreateSessionAsync(new("paper-cutoff-strategy", "Synthetic cutoff", 125m, ["AAPL"]));
            var cutoff = session.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
            latestPath = $"/api/execution/sessions/{session.SessionId}/reconciliation";
            path = $"{latestPath}?cutoff={Uri.EscapeDataString(cutoff)}";

            var client = app.GetTestClient();
            (await client.GetAsync(latestPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var response = await client.GetAsync(path);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(json);
            document.RootElement.GetProperty("journalCash").GetString().Should().Be("125");
            var serializer = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var evidence = JsonSerializer.Deserialize<PaperSessionCutoffEvidence>(json, serializer)!;
            evidence.SessionId.Should().Be(session.SessionId);
            evidence.AccountId.Should().Be(PaperTradingPortfolio.DefaultAccountId);
            evidence.Cutoff.Should().Be(session.CreatedAt);
            evidence.Currency.Should().Be("USD");
            evidence.PortfolioCash.Should().Be(125m);
            evidence.JournalCash.Should().Be(125m);
            evidence.Breaks.Should().BeEmpty();
            evidence.CoverageBlocker.Should().BeNull();

            await receiptStore.RecordAsync(evidence);
            var latestResponse = await client.GetAsync(latestPath);
            latestResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonSerializer.Deserialize<PaperSessionCutoffEvidence>(await latestResponse.Content.ReadAsStringAsync(), serializer)
                .Should().BeEquivalentTo(evidence);
        }

        await using var reader = await CreateAppAsync(
            services => RegisterSessionServices(services, artifacts.RootPath),
            currentUserPermissions: UserPermission.ViewTrades);
        (await reader.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.GetTestClient().GetAsync(latestPath)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PaperReconciliation_FundAccountRequiresMatchingScope()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PaperReconciliation_FundAccountRequiresMatchingScope));
        var foreignAccount = Guid.Parse("2090a7d8-8b6e-4f4a-99be-deb9a3bf1378");
        await using var app = await CreateAppAsync(
            services => RegisterSessionServices(services, artifacts.RootPath,
                (accountId, _) => Task.FromResult(accountId == foreignAccount ? "USD" : null)),
            currentUserPermissions: UserPermission.ViewTrades,
            allowedAccountScopes: [Guid.Parse("b18d8dbb-249c-4cf1-915a-d6f4c067c619")]);
        var persistence = app.Services.GetRequiredService<PaperSessionPersistenceService>();
        var session = await persistence.CreateSessionAsync(new("fund-cutoff-strategy", "Synthetic account cutoff", 125m, ["AAPL"])
        {
            FinancialAccountId = foreignAccount.ToString("D")
        });
        var cutoff = Uri.EscapeDataString(session.CreatedAt.ToString("O", CultureInfo.InvariantCulture));

        var response = await app.GetTestClient().GetAsync(
            $"/api/execution/sessions/{session.SessionId}/reconciliation?cutoff={cutoff}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
