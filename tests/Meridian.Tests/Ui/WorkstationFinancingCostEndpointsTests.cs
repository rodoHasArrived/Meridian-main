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

    [Theory]
    [InlineData("")]
    [InlineData("?includeEvents=true")]
    public async Task MapWorkstationEndpoints_FinancingCosts_WithoutOwnershipRegistries_ShouldFailClosed(string query)
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-financing-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root))));

        var response = await app.GetTestClient().GetAsync(FinancingCostsRoute + query);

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

            // Owning an account with the same external ID does not authorize this other fund's evidence.
            var fundAccount = Guid.NewGuid();
            var fund = Guid.NewGuid();
            var accounts = Substitute.For<IAccountQueryService>();
            accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>(
                [
                    new AccountSummaryDto(fundAccount, AccountTypeDto.Brokerage, null, fund, null, null,
                        "A1", "Synthetic margin account", "USD", "Paper", true, DateTimeOffset.UnixEpoch, null, null, null, null, null)
                ]));
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-alpha", "company-alpha"));
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root)));
                services.AddSingleton(accounts);
                services.AddSingleton(owners);
            }, currentUserTenantId: "tenant-alpha", currentUserCompanyId: "company-alpha");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = app.GetTestClient();
            const string range = FinancingCostsRoute + "?from=2026-07-01&to=2026-07-31";
            var response = await client.GetAsync(range, timeout.Token);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await response.Content.ReadFromJsonAsync<FinancingCostCenterDto>(ServerJsonOptions);
            payload!.Accounts.Should().BeEmpty("the retained evidence belongs to a fund account the caller does not own");
            payload.CurrencyTotals.Should().BeEmpty();
            payload.UnattributedEventCount.Should().Be(0);
            payload.FromDate.Should().Be(new DateOnly(2026, 7, 1));
            payload.ToDate.Should().Be(new DateOnly(2026, 7, 31));

            var owned = artifact with
            {
                FundAccountId = fundAccount.ToString("D"),
                ActivityEvents =
                [
                    new BrokerageActivityEventDto("owned-fee", "INT", BrokerageActivityCategory.Interest,
                        BrokerageActivitySubtype.MarginInterest, asOf, "USD", -0.000000000000000001m,
                        Metadata: new Dictionary<string, string> { ["providerActivityCode"] = "INT", ["memo"] = "private-memo" })
                ]
            };
            var ownedPath = Path.Combine(root, "reconciliation", "statement-connector-imports", "owned", "canonical-evidence.json");
            Directory.CreateDirectory(Path.GetDirectoryName(ownedPath)!);
            await File.WriteAllTextAsync(ownedPath, JsonSerializer.Serialize(owned, options), timeout.Token);

            var summary = await client.GetStringAsync(range, timeout.Token);
            summary.Should().NotContain("\"evidence\"").And.NotContain("owned-fee");
            var body = await client.GetStringAsync(range + "&includeEvents=true", timeout.Token);
            body.Should().NotContain("a-int-1").And.NotContain("other-tenant").And.NotContain("private-memo");
            var result = JsonSerializer.Deserialize<FinancingCostCenterDto>(body, ServerJsonOptions)!;
            var currency = result.Accounts.Single().Currencies.Single();
            currency.ChargedNet.Should().Be(-0.000000000000000001m);
            var evidence = currency.Evidence!;
            evidence.ChargedNet.Should().Be("-0.000000000000000001");
            var item = evidence.Events.Single();
            item.EventId.Should().Be("owned-fee");
            item.SignedAmount.Should().Be("-0.000000000000000001");
            item.EvidencePath.Should().Be("reconciliation/statement-connector-imports/owned/canonical-evidence.json");
            item.Basis.Should().Be("Charged");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
