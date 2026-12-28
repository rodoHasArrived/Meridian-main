using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class FundAccountEndpointAuthorizationTests
{
    private static readonly DateTimeOffset ReportTime = new(2026, 12, 14, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ChargeDate = new(2026, 12, 15);

    [Theory]
    [InlineData("GBp")]
    [InlineData("ZAr")]
    [InlineData("USd")]
    [InlineData("ZZZ")]
    public void LoanHistoryExcludesUnverifiedOrMinorUnits(string currency)
    {
        var account = Guid.NewGuid();
        var link = Guid.NewGuid();
        var state = new BrokerReportedAccountStateDto(account, "alpaca", "A", null, ReportTime, ReportTime,
            "active", "Cash", false, false, false, false, null, null, [], currency, 0m, 10m, 0m,
            0m, null, null, true, [])
        { Environment = "live", LinkId = link };
        var line = new MarginLoanObservation(account, "alpaca", "A", null, "live", link,
            ReportTime, ReportTime, currency, 10m, -10m, null, 0m, true, "synthetic");
        var date = DateOnly.FromDateTime(ReportTime.UtcDateTime);
        var history = MarginLoanHistory.Build([new(state, [line], false, true, 0)], date, date, ReportTime);
        var day = history.Accounts.Single().Days.Single();
        day.Currency.Should().BeNull();
        day.Loan.Should().BeNull();
        day.CompleteUsdLoanBasis.Should().BeFalse();
    }

    [Theory]
    [InlineData(UserPermission.ViewTrades, true)]
    [InlineData(UserPermission.ViewSecurityMaster, true)]
    [InlineData(UserPermission.ViewSecurityMaster | UserPermission.ViewTrades, false)]
    public async Task InterestEvidenceRequiresBothPermissionsAndTenantScope(UserPermission permission, bool tenant)
    {
        await using var app = await CreateAppAsync([], [], permission, includeTenantScope: tenant);
        var client = app.GetTestClient();
        var query = $"?fundAccountId={Guid.NewGuid()}&linkId={Guid.NewGuid()}&chargedOn=2026-12-15";
        (await client.GetAsync(UiApiRoutes.PortfolioMarginInterestEvents + query)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var request = new MarginRateComparisonRequest(Guid.NewGuid(), Guid.NewGuid(), ChargeDate,
            "debit", ChargeDate.AddDays(-1), ChargeDate.AddDays(-1), true, true);
        (await client.PostAsJsonAsync(UiApiRoutes.PortfolioMarginRateComparison, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InterestReviewRequiresCurrentCommittedEvidenceAndTwoExactPublicDates()
    {
        var root = Directory.CreateTempSubdirectory("margin-review-");
        var fund = Guid.NewGuid();
        var id = Guid.NewGuid();
        var ungranted = Guid.NewGuid();
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        var owner = new FundProfileOwnership(fund.ToString("D"), "tenant-test", "company-test");
        registry.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>()).Returns(_ => owner);
        var clock = new MovableClock(ReportTime.AddHours(-1));
        var imports = new List<CanonicalStatementImport>();
        var workflow = Substitute.For<IStatementRunWorkflowService>();
        workflow.ListImportsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<CanonicalStatementImport>>(imports.ToArray()));
        var correctDuringRead = false;
        var revokeDuringRead = false;
        using var handler = new StubHttpMessageHandler(message =>
        {
            message.RequestUri!.PathAndQuery.Should().EndWith("/secured/sofrai/search.json?startDate=2026-12-14&endDate=2026-12-15");
            message.RequestUri.Host.Should().Be("markets.newyorkfed.org");
            message.Content.Should().BeNull();
            if (correctDuringRead)
                imports.Clear();
            if (revokeDuringRead)
                owner = owner with { TenantId = "another-tenant" };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"refRates":[
                      {"effectiveDate":"2026-12-14","type":"SOFRAI","average30day":9.2,"index":1.2000},
                      {"effectiveDate":"2026-12-15","type":"SOFRAI","average30day":9.3,"index":1.20012}
                    ]}
                    """)
            };
        });
        using var http = new HttpClient(handler);
        try
        {
            await using var app = await CreateAppAsync(
                [
                    new CreateAccountRequest(id, AccountTypeDto.Brokerage, "PA-123", "Test", "USD", ReportTime.AddDays(-1), "tests", FundId: fund),
                    new CreateAccountRequest(ungranted, AccountTypeDto.Brokerage, "PA-456", "Other", "USD", ReportTime.AddDays(-1), "tests", FundId: fund)
                ],
                [(AccessScopeKindDto.Account, id)], UserPermission.ViewSecurityMaster | UserPermission.ViewTrades,
                includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IFundAccountService>(p => p.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(registry);
                    services.AddSingleton(workflow);
                    services.AddSingleton(new FinancingCostReadService(new StatementCanonicalEvidenceReader(root.FullName)));
                    services.AddSingleton(new NewYorkFedReferenceRateProvider(http, clock));
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root.FullName, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [], portfolioAdapters: [new LiveLoanAdapter()], activityAdapters: [new NoActivityAdapter()],
                        services: provider, logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
            var live = new BrokerageAccountLinkRequestDto("alpaca", "PA-123") { Environment = "live" };
            var link = (await sync.LinkAccountAsync(id, live))!;
            clock.Now = ReportTime;
            var status = await sync.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-123", "tests"));
            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            status.LinkId.Should().Be(link.LinkId);
            clock.Now = ReportTime.AddDays(2);
            var client = app.GetTestClient();
            string Charges(Guid accountId) =>
                $"{UiApiRoutes.PortfolioMarginInterestEvents}?fundAccountId={accountId}&linkId={link.LinkId}&chargedOn=2026-12-15";
            var charges = Charges(id);
            var compare = UiApiRoutes.PortfolioMarginRateComparison;
            async Task<MarginChargeSelectionDto> Selection() => (await client.GetFromJsonAsync<MarginChargeSelectionDto>(charges))!;

            var debit = await RetainInterestAsync(root.FullName, id, "debit");
            (await Selection()).Charges.Should().BeEmpty("an orphan sidecar is not a committed import");
            imports.Add(debit with { ExternalAccountId = "another" });
            imports.Add(await RetainInterestAsync(root.FullName, id, "other-source", connector: "other"));
            (await Selection()).Charges.Should().BeEmpty();
            var csvHash = Sha256Digest.ComputeUtf8("direct CSV");
            imports.Add(debit with { ImportId = "direct CSV", SourceFileHash = csvHash, CanonicalArtifactHash = csvHash });
            imports.Add(debit);
            var selected = (await Selection()).Charges.Should().ContainSingle().Subject;
            selected.SignedAmount.Should().Be("-2");
            selected.EvidencePath.Should().StartWith("reconciliation/statement-connector-imports/");
            var request = new MarginRateComparisonRequest(id, link.LinkId!.Value, ChargeDate, selected.Version,
                ChargeDate.AddDays(-1), ChargeDate.AddDays(-1), true, true);
            (await client.GetAsync(Charges(ungranted))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync(compare, request with { FundAccountId = ungranted })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            foreach (var invalid in new[]
            {
                request with { FundAccountId = Guid.NewGuid() }, request with { LinkId = Guid.NewGuid() },
                request with { ConfirmPeriodAndAct360 = false }, request with { ConfirmLiveStatementAccount = false },
                request with { ChargeVersion = "substituted" }, request with { LastDay = ChargeDate }
            })
                (await client.PostAsJsonAsync(compare, invalid)).IsSuccessStatusCode.Should().BeFalse();
            handler.CallCount.Should().Be(0);

            var response = await client.PostAsJsonAsync(compare, request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var result = JsonSerializer.Deserialize<MarginRateComparisonDto>(body, JsonOptions)!;
            result.LoanDaysUsd.Should().Be("12000");
            result.AnnualizedChargePercent.Should().Be("6.000000");
            result.CompoundedSofrPercent.Should().Be("3.600000");
            result.DifferenceBasisPoints.Should().Be("240.0000");
            handler.CallCount.Should().Be(1);

            var correction = await RetainInterestAsync(root.FullName, id, "correction", eventDay: -1, order: 1);
            imports.Add(correction);
            (await Selection()).Charges.Should().BeEmpty("a correction dated before the link supersedes the original debit");
            (await client.PostAsJsonAsync(compare, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            imports.Remove(correction);
            handler.CallCount.Should().Be(1);
            var missing = await RetainInterestAsync(root.FullName, id, "missing-event", eventDay: -1, order: 2, omitEvent: true);
            imports.Add(missing);
            (await client.GetAsync(charges)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            imports.Remove(missing);
            var ambiguous = await RetainInterestAsync(root.FullName, id, "minor", order: 3, statedCurrency: "USd");
            imports.Add(ambiguous);
            (await client.GetAsync(charges)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            imports.Remove(ambiguous);
            revokeDuringRead = true;
            (await client.PostAsJsonAsync(compare, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            handler.CallCount.Should().Be(2);
            revokeDuringRead = false;
            owner = owner with { TenantId = "tenant-test" };
            correctDuringRead = true;
            (await client.PostAsJsonAsync(compare, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            imports.Add(await RetainInterestAsync(root.FullName, id, "altered", retainedAmount: -10m));
            (await client.GetAsync(charges)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var replacement = await sync.LinkAccountAsync(id, live);
            replacement!.LinkId.Should().HaveValue().And.NotBe(link.LinkId!.Value);
            (await client.GetAsync(charges)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.PostAsJsonAsync(compare, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);

            // Once the fund belongs to a different tenant, even the stale-link response is private.
            owner = owner with { TenantId = "another-tenant" };
            (await client.GetAsync(charges)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync(compare, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            handler.CallCount.Should().Be(3);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<CanonicalStatementImport> RetainInterestAsync(string root, Guid fund, string name,
        string connector = "alpaca-activity", int eventDay = 1, int order = 0, decimal retainedAmount = -2m, bool omitEvent = false,
        string statedCurrency = "USD")
    {
        var charged = ReportTime.AddDays(eventDay);
        var retained = ReportTime.AddDays(1).AddMinutes(1 + order);
        var row = new StatementCanonicalRecord(StatementRecordKind.Transaction, "PA-123", "", 0m, 0m,
            -2m, "CASH", DateOnly.FromDateTime(charged.UtcDateTime), Currency: statedCurrency, ExternalTransactionId: "fee-17",
            ActivityCategory: "Interest", ActivitySubtype: "MarginInterest", ProviderActivityCode: "INT");
        var activity = new BrokerageActivityEventDto("fee-17", "INT", BrokerageActivityCategory.Interest,
            BrokerageActivitySubtype.MarginInterest, charged, "USD", retainedAmount,
            Metadata: new Dictionary<string, string> { ["providerActivityCode"] = "INT" });
        var source = Sha256Digest.ComputeUtf8(name);
        var canonical = Sha256Digest.ComputeUtf8(StatementImportService.RenderCanonicalArtifact([row]));
        var evidence = new StatementCanonicalEvidenceArtifact(connector, null, retained,
            new StatementFormatFingerprint("hash", [], "json"), [row], [], omitEvent ? [] : [activity], [], [], [], fund.ToString("D"))
        { ExecutedMappingFingerprint = Sha256Digest.ComputeUtf8("alpaca mapping") };
        var owner = Sha256Digest.ComputeUtf8(fund.ToString("D").ToUpperInvariant())[..16];
        var directory = Path.Combine(root, "reconciliation", "statement-connector-imports", $"sc-{source}-{canonical}-{owner}");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "canonical-evidence.json"),
            JsonSerializer.Serialize(evidence, StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact));
        return new(name, "broker", ChargeDate, retained, "synthetic", source, 1, 1)
        {
            FundAccountId = fund.ToString("D"),
            ExternalAccountId = "PA-123",
            MappingProfileId = StatementMappingProfileRegistry.CanonicalCsvV1ProfileId,
            CanonicalArtifactHash = canonical,
            ExecutedMappingFingerprint = Meridian.DataIntegration.Reconciliation.StatementExecutedMappingEvidence.ForCanonicalSource(
                StatementMappingProfileRegistry.CanonicalCsvV1ProfileId, evidence.ExecutedMappingFingerprint!)
        };
    }

    private sealed class LiveLoanAdapter : IBrokeragePortfolioSync, IBrokerageSyncEnvironment
    {
        public string ProviderId => "alpaca";
        public string SyncEnvironment => "live";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto(ProviderId, externalAccountId, externalAccountId, "active", "USD", ReportTime,
                    new Dictionary<string, string> { ["environment"] = SyncEnvironment }),
                new BrokerageBalanceSnapshotDto(-12_000m, 44_000m, 80_000m, "USD", MarginBalance: 12_000m),
                [], ReportTime, AccountSnapshot: new BrokerageAccountSnapshotDto(ProviderId, externalAccountId,
                    ReportTime, "USD", "active", BrokerageMarginRegime.RegulationT, Cash: -12_000m, Equity: 44_000m, BuyingPower: 80_000m,
                    MarginLoan: 12_000m, ShortMarketValue: 0m), IsComplete: true));
    }
}
