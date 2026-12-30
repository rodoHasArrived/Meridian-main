using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class FundAccountEndpointAuthorizationTests
{
    private static string ProfileRoute(Guid id) =>
        UiApiRoutes.FundAccountProfile.Replace("{accountId}", id.ToString("D")) + TreasuryProfile;

    [Fact]
    public async Task PhysicalProfile_ProjectsExactDatedEvidenceAndMasksSensitiveInstructionsWithoutWriting()
    {
        var id = Guid.NewGuid();
        var entity = Guid.NewGuid();
        var account = BuildAccount(id, TreasuryFund, "OPERATING") with
        {
            AccountType = AccountTypeDto.Bank,
            EntityId = entity,
            PortfolioId = "p1",
            LedgerReference = "cash-ledger",
            BankDetails = new("01234567890", "Synthetic Bank", "PRIVATE branch", "PRIVATE iban", "PRIVATE swift",
                "PRIVATE routing", null, null, null, "PRIVATE owner", "PRIVATE address"),
            CustodianDetails = new("XYZ!", "PRIVATE dtc", null, null, null, null, null, "PRIVATE agreement")
        };
        var registry = TreasuryRegistry();
        await using var app = await CreateAppAsync([account],
            [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, id), (AccessScopeKindDto.LegalEntity, entity)],
            includeTenantScope: true, configureServices: services => services.AddSingleton(registry));
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        var selected = await accounts.RecordBalanceSnapshotAsync(new(id, date, "EUR", 9007199254740993.01m, "PRIVATE source",
            PendingSettlement: 0m, ExternalReference: "PRIVATE reference"));
        await accounts.RecordBalanceSnapshotAsync(new(id, date.AddDays(10), "USD", 123m, "PRIVATE future"));
        await accounts.RecordSyncHistoryAsync(new(id, "bank", AccountSyncStatusDto.Failed,
            ExternalAccountId: "PRIVATE external", FailureMessage: "PRIVATE error", RawEvidencePath: "PRIVATE path",
            Warnings: ["PRIVATE warning"]));

        using var response = await app.GetTestClient().GetAsync(ProfileRoute(id));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("PRIVATE").And.NotContain("01234567890").And.NotContain("XYZ!");
        var view = (await response.Content.ReadFromJsonAsync<PhysicalAccountProfileDto>())!;
        view.AccountId.Should().Be(id);
        view.EntityId.Should().Be(entity);
        view.FundId.Should().Be(TreasuryFund);
        view.FundProfileId.Should().Be("treasury-demo");
        view.Institution.Should().Be("Synthetic Bank");
        view.MaskedBankAccount.Should().Be("****7890");
        view.MaskedCustodyAccount.Should().Be("****");
        view.LedgerReference.Should().Be("cash-ledger");
        view.Balance!.Read.SnapshotId.Should().Be(selected.SnapshotId);
        view.Balance.Read.Cash.Should().Be("9007199254740993.01");
        view.Balance.Read.PendingSettlement.Should().Be("0");
        view.Balance.SecuritiesMarketValue.Should().BeNull();
        view.Balance.Read.Currency.Should().Be("EUR");
        view.Balance.Freshness.Should().Be("Stale");
        view.Notices.Should().Contain(n => n.Contains("without conversion"));
        view.Readiness!.Issues.Should().Contain(i => i.Code == "account.sync.failed");
        view.LatestSync!.Status.Should().Be(AccountSyncStatusDto.Failed);
        view.OpenBreaks.Should().Be(0);
        (await accounts.GetBalanceHistoryAsync(id)).Should().HaveCount(2);
        (await accounts.GetReconciliationRunsAsync(id)).Should().BeEmpty();
        await registry.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData("fund")]
    [InlineData("entity")]
    [InlineData("account")]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("unclaimed")]
    [InlineData("alias")]
    [InlineData("other-profile")]
    public async Task PhysicalProfile_RefusesUnprovenScopeBeforeReadingEvidence(string missing)
    {
        var id = Guid.NewGuid();
        var entity = Guid.NewGuid();
        var scopes = new List<(AccessScopeKindDto, Guid)>();
        if (missing != "fund")
            scopes.Add((AccessScopeKindDto.Fund, TreasuryFund));
        if (missing != "account")
            scopes.Add((AccessScopeKindDto.Account, id));
        if (missing != "entity")
            scopes.Add((AccessScopeKindDto.LegalEntity, entity));
        var registry = missing == "unclaimed" ? Substitute.For<IFundProfileTenancyRegistry>()
            : TreasuryRegistry(missing == "company" ? "foreign" : "company-test");
        if (missing == "alias")
            registry.ResolveAsync(TreasuryFund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(TreasuryFund.ToString("D"), "other-tenant", "company-test"));
        var query = Substitute.For<IAccountQueryService>();
        query.GetAccountAsync(id, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(id,
            AccountTypeDto.Bank, entity, TreasuryFund, null, null, "PRIVATE", "PRIVATE", "USD", null, true,
            DateTimeOffset.UnixEpoch, null, null, null, null, null));
        await using var app = await CreateAppAsync([], scopes, includeTenantScope: missing != "tenant",
            configureServices: services => services.AddSingleton(registry).AddSingleton(query));
        var route = missing == "other-profile" ? ProfileRoute(id).Replace("treasury-demo", "another") : ProfileRoute(id);
        using var response = await app.GetTestClient().GetAsync(route);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("PRIVATE");
        await query.DidNotReceiveWithAnyArgs().GetReadinessAsync(default, default);
        await query.DidNotReceiveWithAnyArgs().GetLatestBalanceSnapshotAsync(default, default);
        await registry.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(AccountTypeDto.LedgerControl)]
    [InlineData(AccountTypeDto.Other)]
    public async Task PhysicalProfile_ExcludesInternalAndUnclassifiedAccounts(AccountTypeDto type)
    {
        var id = Guid.NewGuid();
        await using var app = await CreateAppAsync([BuildAccount(id, TreasuryFund, "PRIVATE") with { AccountType = type }],
            [], UserPermission.AdminMaintenance, true, services => services.AddSingleton(TreasuryRegistry()));
        using var result = await app.GetTestClient().GetAsync(ProfileRoute(id));
        result.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await result.Content.ReadAsStringAsync()).Should().NotContain("PRIVATE");
    }

    [Fact]
    public async Task PhysicalProfile_WithoutNamedProfileRequiresTheExactRegisteredFundAndRejectsForeignEvidence()
    {
        var id = Guid.NewGuid();
        var registry = TreasuryRegistry();
        var query = Substitute.For<IAccountQueryService>();
        query.GetAccountAsync(id, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(id,
            AccountTypeDto.PrimeBroker, null, TreasuryFund, null, null, "PRIME", "Fund prime", "USD", null,
            true, DateTimeOffset.UnixEpoch, null, null, null, null, null));
        query.ListOpenBreaksAsync(id, Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountOpenBreakView>());
        await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance, true,
            services => services.AddSingleton(registry).AddSingleton(query));
        var path = UiApiRoutes.FundAccountProfile.Replace("{accountId}", id.ToString("D"));
        using var client = app.GetTestClient();
        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var key = TreasuryFund.ToString("D");
        registry.ResolveAsync(key, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(key, "tenant-test", "company-test"));
        var view = (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(path))!;
        view.FundProfileId.Should().Be(key);
        view.AccountType.Should().Be(AccountTypeDto.PrimeBroker);
        query.GetLatestBalanceSnapshotAsync(id, Arg.Any<CancellationToken>()).Returns(new AccountBalanceSnapshotDto(
            Guid.NewGuid(), Guid.NewGuid(), TreasuryFund, new DateOnly(2025, 1, 1), "USD", 177.23m, null, null,
            null, "PRIVATE", DateTimeOffset.UnixEpoch, null));
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("PRIVATE").And.NotContain("177.23");
        await registry.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task PhysicalProfile_SuspendedAccountWithoutBalanceRemainsInspectableAndCannotImplyTradeAccess()
    {
        var id = Guid.NewGuid();
        var account = BuildAccount(id, TreasuryFund, "HOLD") with { OperationalStatus = AccountOperationalStatusDto.Suspended };
        await using var app = await CreateAppAsync([account],
            [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, id)],
            includeTenantScope: true, configureServices: services => services.AddSingleton(TreasuryRegistry()));
        using var client = app.GetTestClient();
        (await client.GetAsync(ProfileRoute(id) + "&fundProfileId=other")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(ProfileRoute(id) + "&asOf=2020-01-01")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var view = (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!;
        view.OperationalStatus.Should().Be(AccountOperationalStatusDto.Suspended);
        view.Balance.Should().BeNull();
        view.Readiness!.IsReady.Should().BeFalse();
        view.Broker.Should().BeNull();
        view.Margin.Should().BeNull();
        view.Notices.Should().Contain(n => n.Contains("trade viewing access"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalProfile_WithholdsBrokerDetailsWhenAccountScopeChangesDuringReview(bool moved)
    {
        var id = Guid.NewGuid();
        var selected = new AccountSummaryDto(id, AccountTypeDto.Brokerage, null, TreasuryFund, null, null,
            "INV", "Investment", "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
        var query = Substitute.For<IAccountQueryService>();
        query.GetAccountAsync(id, Arg.Any<CancellationToken>()).Returns(selected);
        query.ListOpenBreaksAsync(id, Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountOpenBreakView>());
        query.GetFundAccountsAsync(TreasuryFund, Arg.Any<CancellationToken>()).Returns(
            new FundAccountsDto(TreasuryFund, [], [], moved ? [selected with { EntityId = Guid.NewGuid() }] : [], []));
        var root = Directory.CreateTempSubdirectory("profile-scope-");
        try
        {
            await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance | UserPermission.ViewTrades,
                true, services => services.AddSingleton(TreasuryRegistry()).AddSingleton(query)
                    .AddSingleton(sp => new BrokeragePortfolioSyncService(
                        new(root.FullName, TimeSpan.FromMinutes(30), "alpaca"), [], [], [],
                        sp, NullLogger<BrokeragePortfolioSyncService>.Instance)));
            var view = (await app.GetTestClient().GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!;
            view.AccountId.Should().Be(id);
            view.Broker.Should().BeNull();
            view.Notices.Should().Contain(n => n.Contains("could not be verified"));
            await query.Received(1).GetFundAccountsAsync(TreasuryFund, Arg.Any<CancellationToken>());
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task PhysicalProfile_BrokerEvidenceRequiresTheCurrentExplicitLinkAndPreservesUnknownFlags(bool? blocked)
    {
        var root = Directory.CreateTempSubdirectory("profile-sync-");
        try
        {
            var id = Guid.NewGuid();
            var clock = new MovableClock(new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero));
            var account = BuildAccount(id, TreasuryFund, "BROKER") with
            {
                AccountType = AccountTypeDto.Brokerage,
                EffectiveFrom = clock.Now.AddDays(-1)
            };
            var peer = BuildAccount(Guid.NewGuid(), TreasuryFund, "SECOND") with { AccountType = AccountTypeDto.Margin };
            var provider = Substitute.For<IBrokeragePortfolioSync>();
            provider.ProviderId.Returns("alpaca");
            var retained = await new MarginAccountPortfolioAdapter(clock.Now).GetPortfolioSnapshotAsync("PRIVATE-A");
            provider.GetPortfolioSnapshotAsync("PRIVATE-A", Arg.Any<CancellationToken>()).Returns(retained with
            {
                IsComplete = blocked != true,
                Balance = retained.Balance with { Gaps = blocked == true ? BrokerageBalanceGaps.Cash : default },
                AccountSnapshot = retained.AccountSnapshot! with
                {
                    TransfersBlocked = blocked ?? false,
                    SourceAttributes = new Dictionary<string, string> { ["transferBlockReported"] = blocked.HasValue ? "true" : "false" },
                    SettledCash = blocked == true ? null : retained.AccountSnapshot!.SettledCash,
                    Gaps = blocked == true ? BrokerageBalanceGaps.Cash : default
                }
            });
            await using var app = await CreateAppAsync([account, peer],
                [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, id), (AccessScopeKindDto.Account, peer.AccountId)],
                UserPermission.ManageDirectLending | UserPermission.ViewTrades, true, services =>
                {
                    services.AddSingleton(TreasuryRegistry());
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IFundAccountService>(sp => sp.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(sp => new BrokeragePortfolioSyncService(
                        new(root.FullName, TimeSpan.FromMinutes(30), "alpaca"), [],
                        [provider], [new NoActivityAdapter()],
                        sp, NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
            var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
            using var client = app.GetTestClient();
            (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!.Broker.Should().BeNull();
            await sync.LinkAccountAsync(id, new("alpaca", "PRIVATE-A", AccountKind: BrokerageAccountKindDto.TaxableBrokerage));
            await sync.RunSyncAsync(id, new("alpaca", "PRIVATE-A", "operator"));
            await accounts.RecordMarginSnapshotAsync(new(id, clock.Now, "USD", MarginModelTypeDto.RegT,
                MarginCallStatusDto.Potential, InitialMargin: 0, MaintenanceMargin: 112.25m,
                ExternalAccountId: "PRIVATE-A", SnapshotEvidencePath: "PRIVATE-path", FreshUntil: clock.Now.AddMinutes(5)));
            clock.Now = clock.Now.AddHours(1);

            using var response = await client.GetAsync(ProfileRoute(id));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("PRIVATE");
            var view = (await response.Content.ReadFromJsonAsync<PhysicalAccountProfileDto>())!;
            view.AccountType.Should().Be(AccountTypeDto.Brokerage);
            view.Broker!.AccountKind.Should().Be(BrokerageAccountKindDto.TaxableBrokerage);
            view.Broker.Report.Should().NotBeNull();
            var report = view.Broker.Report!;
            report.Freshness.Should().Be(BrokerObservationFreshnessDto.Stale);
            report.MarginRegime.Should().Be("RegulationT");
            report.SettledCash.Should().Be(blocked == true ? null : "-14000");
            report.TransfersBlocked.Should().Be(blocked);
            if (blocked == true)
            {
                view.Balance.Should().BeNull();
                report.IsComplete.Should().BeFalse();
            }
            report.TradingBlocked.Should().BeNull();
            report.ShortingEnabled.Should().BeNull();
            report.RestrictionCount.Should().BeNull();
            view.Margin!.MarginCallStatus.Should().Be(MarginCallStatusDto.Potential);
            view.Margin.InitialMargin.Should().Be("0");
            view.Margin.MaintenanceMargin.Should().Be("112.25");
            view.Notices.Should().Contain(n => n.Contains("expired"));

            await sync.LinkAccountAsync(peer.AccountId, new("alpaca", "PRIVATE-A"));
            var ambiguous = (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!;
            ambiguous.Broker.Should().BeNull();
            ambiguous.Notices.Should().Contain(n => n.Contains("Multiple accounts"));

            await sync.LinkAccountAsync(id, new("alpaca", "PRIVATE-B"));
            var changed = (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!;
            changed.Broker!.LinkId.Should().NotBe(view.Broker.LinkId);
            changed.Broker.Report.Should().BeNull();
            if (blocked != true)
                changed.Notices.Should().Contain(n => n.Contains("cannot be attributed"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "links", $"{id:N}.json"), "PRIVATE-corrupt");
            var degraded = (await client.GetFromJsonAsync<PhysicalAccountProfileDto>(ProfileRoute(id)))!;
            degraded.AccountCode.Should().Be("BROKER");
            degraded.Broker.Should().BeNull();
            degraded.Notices.Should().Contain(n => n.Contains("could not be verified"));
            await provider.Received(1).GetPortfolioSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            root.Delete(true);
        }
    }
}
