using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Risk.Scenarios;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string MarginStressRunsRoute = "/api/workstation/reconciliation/margin-control/stress-runs";

    [Fact]
    public async Task MapWorkstationEndpoints_MarginStress_WithoutOwnershipRegistries_ShouldFailClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-stress-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services => AddStress(services, root));

        var response = await app.GetTestClient().PostAsJsonAsync(MarginStressRunsRoute,
            new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)]));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_MarginStress_ShouldRejectRunsWithNothingVisibleAndUnknownRunIds()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-stress-endpoint-{Guid.NewGuid():N}");
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>([]));
        await using var app = await CreateAppAsync(services =>
        {
            AddStress(services, root);
            services.AddSingleton(accounts);
            services.AddSingleton(Substitute.For<IFundProfileTenancyRegistry>());
        });
        var client = app.GetTestClient();

        var run = await client.PostAsJsonAsync(MarginStressRunsRoute,
            new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)], Retain: true));
        var invalid = await client.PostAsJsonAsync(MarginStressRunsRoute,
            new MarginStressRunRequestDto([new MarginStressScenarioDto("Wipeout", -150m)]));
        var list = await client.GetFromJsonAsync<List<MarginStressRunSummaryDto>>(MarginStressRunsRoute, ServerJsonOptions);
        var missing = await client.GetAsync($"{MarginStressRunsRoute}/{Guid.NewGuid():N}");

        run.StatusCode.Should().Be(HttpStatusCode.BadRequest, "no retained account evidence belongs to this caller");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        list.Should().BeEmpty();
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.Exists(Path.Combine(root, "risk", "margin-stress-runs")).Should().BeFalse("a rejected run retains nothing");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_MarginStress_ShouldRunRetainReadAndVerifyAnOwnedAccount()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-stress-endpoint-{Guid.NewGuid():N}");
        try
        {
            // An owned fund account whose broker account U1 holds 150,000 of XYZ on a 50,000 loan.
            var fundAccount = Guid.NewGuid();
            var fund = Guid.NewGuid();
            var asOf = new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.Zero);
            var artifact = new StatementCanonicalEvidenceArtifact(
                ConnectorId: "ib-flex",
                ProfileId: "test",
                RetainedAtUtc: asOf.AddHours(1),
                Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
                Records: [new StatementCanonicalRecord(StatementRecordKind.Position, "U1", "XYZ", 1_000m, 150m, 150_000m, "position", new DateOnly(2026, 12, 4), Currency: "USD")],
                AccountSnapshots:
                [
                    new BrokerageAccountSnapshotDto("ib-flex", "U1", asOf, "USD", "Active", BrokerageMarginRegime.RegulationT,
                        Cash: -50_000m, Equity: 100_000m, BuyingPower: 0m, MarginLoan: 50_000m)
                ],
                ActivityEvents: [],
                ActivityCursors: [],
                TaxLots: [],
                BorrowPositions: [],
                FundAccountId: fundAccount.ToString("D"));
            var path = Path.Combine(root, "reconciliation", "statement-connector-imports", "owned", "canonical-evidence.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));

            var accounts = Substitute.For<IAccountQueryService>();
            accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>(
                [
                    new AccountSummaryDto(fundAccount, AccountTypeDto.Brokerage, null, fund, null, null,
                        "U1", "Synthetic margin account", "USD", "Paper", true, DateTimeOffset.UnixEpoch, null, null, null, null, null)
                ]));
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-alpha", "company-alpha"));
            await using var app = await CreateAppAsync(services =>
            {
                AddStress(services, root);
                services.AddSingleton(accounts);
                services.AddSingleton(owners);
            }, currentUserTenantId: "tenant-alpha", currentUserCompanyId: "company-alpha");
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(MarginStressRunsRoute,
                new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)], Retain: true));

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var run = await response.Content.ReadFromJsonAsync<MarginStressRunDto>(ServerJsonOptions);
            // 150,000 x 0.8 = 120,000 less the unchanged 50,000 loan: equity 70,000.
            run!.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(70_000m);
            var retained = await client.GetFromJsonAsync<MarginStressRunDto>($"{MarginStressRunsRoute}/{run.RunId}", ServerJsonOptions);
            retained!.Baselines.Single().Fingerprint.Should().Be(run.Baselines.Single().Fingerprint);
            var verify = await client.PostAsync($"{MarginStressRunsRoute}/{run.RunId}/verify", content: null);
            verify.StatusCode.Should().Be(HttpStatusCode.OK);
            (await verify.Content.ReadFromJsonAsync<MarginStressRunVerificationDto>(ServerJsonOptions))!
                .ReproductionStatus.Should().Be("Reproduced");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void AddStress(IServiceCollection services, string root)
    {
        var center = new MarginControlCenterReadService(new StatementCanonicalEvidenceReader(root), new MarginCertificationStore(root));
        services.AddSingleton(center);
        services.AddSingleton(new MarginStressScenarioService(new MarginControlStressBaselineSource(center), new MarginStressRunStore(root)));
    }
}
