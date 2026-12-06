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
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string FinancingCostsRoute = "/api/workstation/reconciliation/financing-costs";

    [Theory]
    [InlineData("?from=07/01/2026")]
    [InlineData("?to=yesterday")]
    [InlineData("?from=2026-08-01&to=2026-07-01")]
    public async Task MapWorkstationEndpoints_FinancingCosts_ShouldRejectDatesItCannotRead(string query)
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-financing-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root))));

        var response = await app.GetTestClient().GetAsync(FinancingCostsRoute + query);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_FinancingCosts_WithoutOwnershipRegistries_ShouldFailClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-financing-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root))));

        var response = await app.GetTestClient().GetAsync(FinancingCostsRoute);

        // With nothing to say which fund accounts the caller owns, no retained evidence is theirs.
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_FinancingCosts_ShouldServeOnlyEvidenceForFundAccountsTheCallerOwns()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-financing-endpoint-{Guid.NewGuid():N}");
        try
        {
            // Retained evidence exists, but it was imported for a fund account this caller does not own.
            var asOf = new DateTimeOffset(2026, 7, 31, 21, 0, 0, TimeSpan.Zero);
            var artifact = new StatementCanonicalEvidenceArtifact(
                ConnectorId: "alpaca",
                ProfileId: "test",
                RetainedAtUtc: asOf,
                Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
                Records: [],
                AccountSnapshots:
                [
                    new BrokerageAccountSnapshotDto("alpaca", "A1", asOf, "USD", "Active", BrokerageMarginRegime.RegulationT,
                        Cash: 1m, Equity: 1m, BuyingPower: 1m, MarginLoan: 100_000m)
                ],
                ActivityEvents:
                [
                    new BrokerageActivityEventDto("a-int-1", "INT", BrokerageActivityCategory.Interest, BrokerageActivitySubtype.MarginInterest,
                        asOf, "USD", -610m, Metadata: new Dictionary<string, string> { ["providerActivityCode"] = "INT" })
                ],
                ActivityCursors: [],
                TaxLots: [],
                BorrowPositions: [],
                FundAccountId: Guid.NewGuid().ToString("D"));
            var path = Path.Combine(root, "reconciliation", "statement-connector-imports", "other-tenant", "canonical-evidence.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));

            var accounts = Substitute.For<IAccountQueryService>();
            accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>([]));
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root)));
                services.AddSingleton(accounts);
                services.AddSingleton(Substitute.For<IFundProfileTenancyRegistry>());
            });

            var response = await app.GetTestClient().GetAsync(FinancingCostsRoute + "?from=2026-07-01&to=2026-07-31");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await response.Content.ReadFromJsonAsync<FinancingCostCenterDto>(ServerJsonOptions);
            payload!.Accounts.Should().BeEmpty("the retained evidence belongs to a fund account the caller does not own");
            payload.CurrencyTotals.Should().BeEmpty();
            payload.UnattributedEventCount.Should().Be(0);
            payload.FromDate.Should().Be(new DateOnly(2026, 7, 1));
            payload.ToDate.Should().Be(new DateOnly(2026, 7, 31));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
