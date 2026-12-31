using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Strategies.Interfaces;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountingEvidence_RequiresAccountAndNeverConstructsOrderManagerOrJournal(bool grant)
    {
        var account = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            services.AddSingleton<IScopedAuthorizationService>(new StubScopedAuthorizationService(account, grant));
            services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(account));
            services.AddSingleton<ExecutionJournalView>();
            services.AddSingleton<ITradeFillPostingStore>(_ => throw new InvalidOperationException("Posting WAL opened"));
            services.AddSingleton<ITradeFillHandoffFailureStore>(_ => throw new InvalidOperationException("Publisher opened"));
            services.AddSingleton<TradeFillInvestigation>();
            services.AddSingleton<ExecutionJournal>(_ => throw new InvalidOperationException("WAL opened"));
            services.AddSingleton<IOrderManager>(_ => throw new InvalidOperationException("OMS constructed"));
        }, currentUserPermissions: UserPermission.ViewStrategies | UserPermission.ViewTrades);
        await app.Services.GetRequiredService<IStrategyRepository>().RecordRunAsync(
            StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null, FundAccountId = account });
        using var client = app.GetTestClient();
        const string route = "/api/workstation/runs/paper-1/accounting-evidence";
        const string cut = "2026-11-03T13:00:00.1234567-07:00";
        foreach (var invalid in new[] { "?take=0", "?take=101", "?take=1&take=2", "?asOf=2026-10-01", "?accountId=x", "?statementRunId=..%2Fa", "?statementRunId=A&statementRunId=B", "?statementRunId=S1&asOf=" + cut, "?discoverStatements=false", "?discoverStatements=true&discoverStatements=true",
            "?discoverStatements=true&statementRunId=S1", "?discoverStatements=true&statementRunIds=S1",
            "?discoverStatements=true&asOf=" + cut })
            (await client.GetAsync(route + invalid)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var response = await client.GetAsync(route + "?asOf=" + cut);
        if (!grant)
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).Should().NotContain(account.ToString());
            using var discovered = await client.GetAsync(route + "?discoverStatements=true");
            discovered.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await discovered.Content.ReadAsStringAsync()).Should().NotContain(account.ToString());
            return;
        }
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<StrategyAccountingEvidenceDto>())!;
        result.AsOf.Should().Be(cut);
        result.Orders.Should().BeEmpty();
        result.CurrentCommissions.Should().BeEmpty();
        result.StatementAllocations.Should().BeEmpty();
        (await client.GetStringAsync(route + "?statementRunId=foreign")).Should().NotContain("foreign");
        result.Coverage.Should().OnlyContain(c => c.Status == "NotChecked");
        var discoveredCurrent = (await client.GetFromJsonAsync<StrategyAccountingEvidenceDto>(route + "?discoverStatements=true"))!;
        discoveredCurrent.StatementAllocations.Should().BeEmpty();
        discoveredCurrent.CurrentCommissions.Should().BeEmpty();
        (await client.GetAsync(route + "?cursor=1.invalid")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task AccountingEvidence_StablePagesAreBoundToRunCutAndDurableRevision()
    {
        var root = Directory.CreateTempSubdirectory();
        var account = Guid.NewGuid();
        var view = new ExecutionJournalView();
        var run = StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null, FundAccountId = account };
        const string route = "/api/workstation/runs/paper-1/accounting-evidence";
        try
        {
            await using var journal = new ExecutionJournal(root.FullName) { InvestigationView = view };
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IScopedAuthorizationService>(new StubScopedAuthorizationService(account, true));
                services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(account));
                services.AddSingleton(view);
                services.AddSingleton<TradeFillInvestigation>(_ => throw new InvalidOperationException("Unauthorized handoff"));
            }, currentUserPermissions: UserPermission.ViewStrategies | UserPermission.ViewTrades);
            await app.Services.GetRequiredService<IStrategyRepository>().RecordRunAsync(run);
            using var client = app.GetTestClient();
            var at = DateTimeOffset.Parse("2026-11-03T13:00:00.1234567-07:00");
            async Task Append(int i)
            {
                var attempt = Guid.NewGuid();
                var orderId = $"order-{i}";
                var state = new OrderState
                {
                    OrderId = orderId,
                    Symbol = "ABC",
                    Side = OrderSide.Buy,
                    Quantity = 100,
                    Type = OrderType.Market,
                    Status = OrderStatus.PartiallyFilled,
                    CreatedAt = at,
                    JournalAttemptId = attempt,
                    StrategyId = run.StrategyId,
                    AccountingRunId = run.RunId,
                    FundAccountId = account,
                    StrategyArtifactId = run.StrategyArtifactId
                };
                foreach (var quantity in new[] { 40, 70 })
                {
                    var id = $"{orderId}-{quantity}";
                    var report = new ExecutionReport
                    {
                        OrderId = orderId,
                        Symbol = "ABC",
                        Side = OrderSide.Buy,
                        ExecutionId = id,
                        OrderQuantity = 100,
                        FilledQuantity = quantity,
                        FillPrice = quantity == 40 ? 10 : 11,
                        Commission = quantity == 40 ? 2m : 1.50m,
                        OrderStatus = OrderStatus.PartiallyFilled,
                        Timestamp = at,
                        ReportType = ExecutionReportType.PartialFill
                    };
                    await journal.AppendAsync(new(1, id, "local-paper:gateway", account, orderId,
                        "PartialFill", at, State: state with { FilledQuantity = quantity }, Report: report, AttemptId: attempt));
                }
            }
            for (var i = 0; i < 100; i++)
                await Append(i);
            var first = (await client.GetFromJsonAsync<StrategyAccountingEvidenceDto>(route))!;
            first.Orders.Should().HaveCount(50);
            first.CurrentCommissions.Should().BeEmpty();
            first.Orders.Should().OnlyContain(o => o.Executed == "70" && o.PotentiallyWorking == "30");
            var next = route + "?cursor=" + first.NextCursor;
            var second = (await client.GetFromJsonAsync<StrategyAccountingEvidenceDto>(next))!;
            first.Orders.Concat(second.Orders).Select(o => o.AttemptId).Distinct().Should().HaveCount(100);
            second.NextCursor.Should().BeNull();
            (await client.GetAsync(next + "&take=10")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(next + "&statementRunId=S1")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(next + "&discoverStatements=true")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            var discoveryFirst = (await client.GetFromJsonAsync<StrategyAccountingEvidenceDto>(route + "?discoverStatements=true"))!;
            discoveryFirst.Orders.Should().HaveCount(50);
            (await client.GetAsync(route + "?cursor=" + discoveryFirst.NextCursor)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            var discoveryNext = (await client.GetFromJsonAsync<StrategyAccountingEvidenceDto>(route + "?discoverStatements=true&cursor=" + discoveryFirst.NextCursor))!;
            discoveryNext.Orders.Should().HaveCount(50);
            discoveryFirst.Orders.Concat(discoveryNext.Orders).Select(o => o.AttemptId).Distinct().Should().HaveCount(100);
            (await client.GetAsync(next + "&asOf=2026-11-04T00:00:00Z")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            await Append(101);
            (await client.GetAsync(next)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
