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
        var comparison = await app.GetTestClient().PostAsJsonAsync($"{MarginStressRunsRoute}/compare",
            new MarginStressRunComparisonRequestDto(Guid.NewGuid().ToString("N"), "Down", Guid.NewGuid().ToString("N"), "Down"));
        comparison.StatusCode.Should().Be(HttpStatusCode.Forbidden);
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
        var hiddenSource = await client.PostAsJsonAsync(MarginStressRunsRoute,
            new MarginStressRunRequestDto([new MarginStressScenarioDto("Down", -20m)], Retain: true,
                SourceRunId: Guid.NewGuid().ToString("N")));
        var missingComparison = await client.PostAsJsonAsync($"{MarginStressRunsRoute}/compare",
            new MarginStressRunComparisonRequestDto(Guid.NewGuid().ToString("N"), "Down", Guid.NewGuid().ToString("N"), "Down"));

        run.StatusCode.Should().Be(HttpStatusCode.BadRequest, "no retained account evidence belongs to this caller");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        list.Should().BeEmpty();
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenSource.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missingComparison.StatusCode.Should().Be(HttpStatusCode.NotFound);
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

            // A hypothetical deposit over HTTP: -60% leaves -5,000 headroom; with 10,000 more equity it is +5,000.
            var proposal = new MarginStressProposalDto("Deposit 10k", "ib-flex", "U1",
                [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.CashDeposit, Amount: 10_000m)]);
            var compared = await client.PostAsJsonAsync(MarginStressRunsRoute,
                new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -60%", -60m)], Proposals: [proposal]));
            compared.StatusCode.Should().Be(HttpStatusCode.OK);
            var comparedRun = await compared.Content.ReadFromJsonAsync<MarginStressRunDto>(ServerJsonOptions);
            comparedRun!.Scenarios.Single().Accounts.Single().Cure!.CashDepositToRestoreHeadroom.Should().Be(5_000m);
            comparedRun.Proposals!.Single().Comparisons.Single().Proposed.StressedModeledHeadroom.Should().Be(5_000m);
            var refused = await client.PostAsJsonAsync(MarginStressRunsRoute,
                new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -60%", -60m)],
                    Proposals: [proposal with { Adjustments = [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "XYZ", ReducePercent: 0m)] }]));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await File.ReadAllTextAsync(path)).Should().Be(JsonSerializer.Serialize(artifact, options), "a proposal never rewrites the evidence");

            var retainedPath = Path.Combine(root, "risk", "margin-stress-runs", $"{run.RunId}.json");
            var originalRunBytes = await File.ReadAllBytesAsync(retainedPath);
            // A later authorized source refresh changes assets to 180,000 and equity to 130,000.
            var updated = artifact with
            {
                RetainedAtUtc = asOf.AddDays(1).AddHours(1),
                Records = [artifact.Records.Single() with { CashAmount = 180_000m, Price = 180m }],
                AccountSnapshots = [artifact.AccountSnapshots.Single() with { AsOf = asOf.AddDays(1), Equity = 130_000m }]
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(updated, options));
            var updatedEvidence = await File.ReadAllBytesAsync(path);

            var frozenResponse = await client.PostAsJsonAsync(MarginStressRunsRoute,
                new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -30%", -30m)], Retain: true, SourceRunId: run.RunId));
            frozenResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var frozen = (await frozenResponse.Content.ReadFromJsonAsync<MarginStressRunDto>(ServerJsonOptions))!;
            frozen.RunId.Should().NotBe(run.RunId);
            frozen.SourceRunId.Should().Be(run.RunId);
            frozen.Baselines.Single().Fingerprint.Should().Be(run.Baselines.Single().Fingerprint);
            frozen.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(55_000m);
            var reopenedFrozen = await client.GetFromJsonAsync<MarginStressRunDto>($"{MarginStressRunsRoute}/{frozen.RunId}", ServerJsonOptions);
            reopenedFrozen!.SourceRunId.Should().Be(run.RunId);

            var comparisonRequest = new MarginStressRunComparisonRequestDto(run.RunId, "Equity -20%", frozen.RunId, "Equity -30%");
            var comparisonResponse = await client.PostAsJsonAsync($"{MarginStressRunsRoute}/compare", comparisonRequest);
            comparisonResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var comparison = (await comparisonResponse.Content.ReadFromJsonAsync<MarginStressRunComparisonDto>(ServerJsonOptions))!;
            comparison.Status.Should().Be("Comparable");
            comparison.Accounts.Single().StressedEquityChange.Should().Be(-15_000m);
            comparison.Accounts.Single().StressedHeadroomChange.Should().Be(-11_250m);
            comparison.Accounts.Single().StressedFinancingCostChange.Should().BeNull();

            var latestResponse = await client.PostAsJsonAsync(MarginStressRunsRoute,
                new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -30%", -30m)], Retain: true));
            latestResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var latest = (await latestResponse.Content.ReadFromJsonAsync<MarginStressRunDto>(ServerJsonOptions))!;
            latest.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(76_000m);
            var incompatibleResponse = await client.PostAsJsonAsync($"{MarginStressRunsRoute}/compare",
                comparisonRequest with { CandidateRunId = latest.RunId });
            incompatibleResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var incompatible = (await incompatibleResponse.Content.ReadFromJsonAsync<MarginStressRunComparisonDto>(ServerJsonOptions))!;
            incompatible.Status.Should().Be("NotComparable");
            incompatible.Accounts.Should().BeEmpty();
            incompatible.CurrencyTotals.Should().BeEmpty();
            incompatible.Reasons.Should().NotBeEmpty();
            (await File.ReadAllBytesAsync(retainedPath)).Should().Equal(originalRunBytes);
            (await File.ReadAllBytesAsync(path)).Should().Equal(updatedEvidence, "scenario execution and comparison never alter source observations");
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
