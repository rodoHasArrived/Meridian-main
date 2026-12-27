using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage.Operations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RunInvestigation_ReloadsScopedEvidenceAndHandlesMissingRuns()
    {
        var root = Directory.CreateTempSubdirectory("meridian-investigation-");
        try
        {
            var writer = new StrategyRunStore(new FileOperationalCaseHistoryStore(root.FullName));
            var retained = BuildWinningMetricTransportRun("result-01");
            var run = StrategyRunEntry.Start(retained.StrategyId, retained.StrategyName, RunType.Backtest, retained.RunId,
                datasetReference: "synthetic-index", parameterSet: new Dictionary<string, string>
                {
                    ["workstationTenantId"] = "tenant-test",
                    ["workstationCompanyId"] = "tenant-test"
                }).Complete(retained.Metrics);
            await writer.RecordRunAsync(run);
            for (var i = 2; i <= 8; i++)
                await writer.RecordRunAsync(BuildWinningMetricTransportRun($"result-{i:00}"));
            await writer.RecordRunAsync(StrategyRunEntry.Start("incomplete", "Missing metrics", RunType.Backtest, "result-09"));

            await writer.RecordRunAsync(StrategyRunEntry.Start("covered-call-overwrite:foreign", "Private",
                RunType.Backtest, "foreign", parameterSet: new Dictionary<string, string>
                {
                    ["workstationTenantId"] = "other",
                    ["workstationCompanyId"] = "other"
                }));

            var signal = Environment.GetEnvironmentVariable("MERIDIAN_INVESTIGATION_TEST_SIGNAL");
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                RegisterPromotionServices(services, Path.Combine(root.FullName, "promotions"));
                services.AddSingleton<IStrategyRepository>(new StrategyRunStore(new FileOperationalCaseHistoryStore(root.FullName)));
            }, currentUserPermissions: UserPermission.ViewStrategies | UserPermission.ViewTrades, mapPromotionApi: true, mapLedgerApi: true);
            await app.Services.GetRequiredService<IPromotionRecordStore>().AppendAsync(new StrategyPromotionRecord(
                "promotion-01", run.StrategyId, run.StrategyName, RunType.Backtest, RunType.Paper,
                run.RunId, "paper-01", 1.2, 0m, 0.02m, PromotionDecisionKinds.Approved, run.StartedAt,
                ApprovalReason: "Synthetic paper decision for run navigation.",
                ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
                EvidenceReferences: BuildPaperPromotionEvidenceReferences("evidence://evidence-vault/ev-000000000000000000000005"),
                AuditReference: "audit-01", ApprovedBy: "test-operator"));
            using var client = app.GetTestClient();
            var history = await client.GetFromJsonAsync<StrategyPromotionRecord[]>("/api/promotion/history", ServerJsonOptions);
            history.Should().ContainSingle(record => record.SourceRunId == run.RunId && record.TargetRunId == "paper-01");
            const string path = "/api/workstation/runs/";
            var result = await client.GetFromJsonAsync<RunPortfolioDrillInSummary>(path + "result-01/portfolio-drill-in", ServerJsonOptions);
            result!.Summary!.RunId.Should().Be(run.RunId);
            result.Summary.SharpeRatio.Should().Be(1.2d);
            result.Attribution!.BySymbol.Single().TotalPnl.Should().Be(20m);
            result.Trades!.Fills.Should().HaveCount(2);
            result.DrawdownProfile!.Points.Should().HaveCountGreaterThan(1);
            result.FailedSections.Should().BeEmpty();
            var partial = await client.GetFromJsonAsync<RunPortfolioDrillInSummary>(path + "result-09/portfolio-drill-in", ServerJsonOptions);
            partial!.Trades.Should().BeNull();
            partial.Attribution.Should().BeNull();
            (await client.GetAsync(path + "missing/portfolio-drill-in")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync(path + "foreign/portfolio-drill-in")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            if (signal != null)
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                await using var bridge = builder.Build();
                bridge.Run(async context =>
                {
                    var request = context.Request;
                    using var message = new HttpRequestMessage(new HttpMethod(request.Method),
                        client.BaseAddress!.GetLeftPart(UriPartial.Authority) + request.Path + request.QueryString);
                    if (request.ContentLength is > 0)
                    {
                        message.Content = new StreamContent(request.Body);
                        message.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
                    }
                    using var response = await client.SendAsync(message, context.RequestAborted);
                    context.Response.StatusCode = (int)response.StatusCode;
                    context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                    await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
                });
                await bridge.StartAsync();
                await File.WriteAllTextAsync(signal, bridge.Urls.Single());
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                while (File.Exists(signal))
                    await Task.Delay(250, timeout.Token);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}
