using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Identity;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class FundAccountEndpointAuthorizationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task BankBalanceReview_NonBankAccount_ReturnsJsonNullForBothWorkstations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync([BuildAccount(accountId, Guid.NewGuid(), "BROKER")],
            [(AccessScopeKindDto.Account, accountId)]);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/fund-accounts/{accountId}/bank-balance-review", timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(timeout.Token)).Should().Be("null");
    }

    [Fact]
    public async Task BankBalanceReview_StaleDepositAndMatchingStatement_ReturnsExactEvidenceWithoutWriting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accountId = Guid.NewGuid();
        var request = BuildAccount(accountId, Guid.NewGuid(), "BANK-REVIEW") with { AccountType = AccountTypeDto.Bank };
        await using var app = await CreateAppAsync([request], [(AccessScopeKindDto.Account, accountId)]);
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var observedDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        var snapshot = await accounts.RecordBalanceSnapshotAsync(new(accountId, observedDate, "USD", 104.125m, "PlaidCurrentDepositV1"), timeout.Token);
        await accounts.RecordBalanceSnapshotAsync(new(accountId, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2), "USD", 0m, "Manual"), timeout.Token);
        var statement = BuildBankStatement(accountId, observedDate);
        await accounts.IngestBankStatementAsync(statement, timeout.Token);
        await accounts.IngestBankStatementAsync(BuildBankStatement(accountId, observedDate.AddDays(1)), timeout.Token);

        using var client = app.GetTestClient();
        var result = await client.GetFromJsonAsync<JsonElement>($"/api/fund-accounts/{accountId}/bank-balance-review", timeout.Token);

        result.GetProperty("observationStatus").GetString().Should().Be("Stale");
        result.GetProperty("observation").GetProperty("snapshotId").GetGuid().Should().Be(snapshot.SnapshotId);
        result.GetProperty("observation").GetProperty("amount").GetString().Should().Be("104.125");
        result.GetProperty("statement").GetProperty("batchId").GetGuid().Should().Be(statement.BatchId);
        result.GetProperty("difference").GetString().Should().Be("4.125");
        result.GetProperty("comparisonStatus").GetString().Should().Contain("the bank did not say when it was last updated");
        (await accounts.GetReconciliationRunsAsync(accountId, timeout.Token)).Should().BeEmpty();
        (await accounts.GetBalanceHistoryAsync(accountId, ct: timeout.Token)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("PlaidBalance")]
    [InlineData("PlaidCachedBalance")]
    [InlineData("PlaidTestDepositV1")]
    [InlineData(null)]
    public async Task BankBalanceReview_UnverifiedOrMissingObservation_WithholdsDifference(string? source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accountId = Guid.NewGuid();
        var request = BuildAccount(accountId, Guid.NewGuid(), "BANK-REVIEW") with { AccountType = AccountTypeDto.Bank };
        await using var app = await CreateAppAsync([request], [(AccessScopeKindDto.Account, accountId)]);
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        if (source is not null)
            await accounts.RecordBalanceSnapshotAsync(new(accountId, date, "USD", 104m, source), timeout.Token);
        await accounts.IngestBankStatementAsync(BuildBankStatement(accountId, date), timeout.Token);

        using var client = app.GetTestClient();
        var review = await client.GetFromJsonAsync<BankBalanceReviewDto>($"/api/fund-accounts/{accountId}/bank-balance-review", JsonOptions, timeout.Token);

        review!.Difference.Should().BeNull();
        review.ObservationStatus.Should().Be(source is null ? "Missing" : "Stale");
        review.Statement!.Amount.Should().Be(100m);
    }

    [Fact]
    public async Task BankBalanceReview_FinalStatementRowHasNoBalance_WithholdsDifferenceAndRejectsManualProviderLabel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accountId = Guid.NewGuid();
        var request = BuildAccount(accountId, Guid.NewGuid(), "BANK-REVIEW") with { AccountType = AccountTypeDto.Bank };
        await using var app = await CreateAppAsync([request], [(AccessScopeKindDto.Account, accountId)]);
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var observed = await accounts.RecordBalanceSnapshotAsync(new(accountId, date, "USD", 75m, "PlaidCurrentDepositV1"), timeout.Token);
        var statement = BuildBankStatement(accountId, date);
        var final = statement.Lines[0] with { LineId = Guid.NewGuid(), Amount = -25m, ClosingBalance = null };
        await accounts.IngestBankStatementAsync(statement with { Lines = [statement.Lines[0], final] }, timeout.Token);

        using var client = app.GetTestClient();
        using var manual = await client.PostAsJsonAsync($"/api/fund-accounts/{accountId}/balance-snapshots",
            new RecordAccountBalanceSnapshotRequest(accountId, date, "USD", 0m, " plaidcurrentdepositv1 "), timeout.Token);
        manual.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var claimed = await client.PostAsJsonAsync($"/api/fund-accounts/{accountId}/balance-snapshots",
            new RecordAccountBalanceSnapshotRequest(accountId, date.AddDays(-1), "USD", 1m, "Manual",
                ProviderBalanceAt: DateTimeOffset.UtcNow, FetchedAt: DateTimeOffset.UtcNow), timeout.Token);
        var typedIn = await claimed.Content.ReadFromJsonAsync<AccountBalanceSnapshotDto>(timeout.Token);
        (typedIn!.ProviderBalanceAt, typedIn.FetchedAt).Should().Be((null, null), "only provider ingestion can supply these times");
        var review = await client.GetFromJsonAsync<BankBalanceReviewDto>($"/api/fund-accounts/{accountId}/bank-balance-review", JsonOptions, timeout.Token);

        review!.Observation!.Amount.Should().Be(75m);
        review.Statement.Should().BeNull();
        review.Difference.Should().BeNull();

        var account = await accounts.GetAccountAsync(accountId, timeout.Token);
        var mixedOrdering = BankBalanceEvidence.Build(account!, observed,
            [statement.Lines[0] with { StatementAsOfDate = date, LineSequence = 1, ValueDate = date.AddDays(1) },
                final with { StatementAsOfDate = date }], date);
        mixedOrdering.Difference.Should().BeNull();
    }

    [Theory]
    [InlineData("EUR", 0, "Currencies differ")]
    [InlineData("USD", -1, "Evidence dates differ")]
    public async Task BankBalanceReview_IncompatibleEvidence_ShowsBothAmountsWithoutDifference(string currency, int statementOffset, string status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accountId = Guid.NewGuid();
        var request = BuildAccount(accountId, Guid.NewGuid(), "BANK-REVIEW") with { AccountType = AccountTypeDto.Bank };
        await using var app = await CreateAppAsync([request], [(AccessScopeKindDto.Account, accountId)]);
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        await accounts.RecordBalanceSnapshotAsync(new(accountId, date, currency, 104m, "PlaidCurrentDepositV1"), timeout.Token);
        await accounts.IngestBankStatementAsync(BuildBankStatement(accountId, date.AddDays(statementOffset)), timeout.Token);

        using var client = app.GetTestClient();
        var review = await client.GetFromJsonAsync<BankBalanceReviewDto>($"/api/fund-accounts/{accountId}/bank-balance-review", JsonOptions, timeout.Token);

        review!.Observation!.Amount.Should().Be(104m);
        review.Statement!.Amount.Should().Be(100m);
        review.Difference.Should().BeNull();
        review.ComparisonStatus.Should().Be(status);
    }

    [Fact]
    public async Task ReconciliationQueue_UsesActiveBreaksAcrossDatesAndDoesNotCountUnverifiedEvidence()
    {
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync([BuildAccount(accountId, Guid.NewGuid(), "QUEUE-ACTIVE")],
            [(AccessScopeKindDto.Account, accountId)]);
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var client = app.GetTestClient();
        var date = new DateOnly(2026, 10, 15);
        await accounts.RecordBalanceSnapshotAsync(new(accountId, date, "USD", 100m, "internal"));
        await accounts.ReconcileAccountAsync(new(accountId, date, "ops"));
        var unverified = await client.GetFromJsonAsync<JsonElement>($"/api/fund-accounts/{accountId}/reconciliation-queue-status");
        unverified.GetProperty("unresolvedBreakCount").GetInt32().Should().Be(0);
        unverified.GetProperty("signOffReady").GetBoolean().Should().BeFalse();

        // An older-date break remains visible even when the latest date is verified and matched.
        var previous = date.AddDays(-1);
        await accounts.RecordBalanceSnapshotAsync(new(accountId, previous, "USD", 100m, "internal"));
        var olderStatement = BuildBankStatement(accountId, previous);
        await accounts.IngestBankStatementAsync(olderStatement with
        {
            Lines = olderStatement.Lines.Select(line => line with { ClosingBalance = 90m }).ToArray()
        });
        var original = await accounts.ReconcileAccountAsync(new(accountId, previous, "ops"));
        await accounts.IngestBankStatementAsync(BuildBankStatement(accountId, date));
        await accounts.ReconcileAccountAsync(new(accountId, date, "ops"));
        var blocked = await client.GetFromJsonAsync<JsonElement>($"/api/fund-accounts/{accountId}/reconciliation-queue-status");
        blocked.GetProperty("unresolvedBreakCount").GetInt32().Should().Be(1);
        blocked.GetProperty("signOffReady").GetBoolean().Should().BeFalse();

        await accounts.RecordBalanceSnapshotAsync(new(accountId, previous, "USD", 90m, "internal"));
        await accounts.ReconcileAccountAsync(new(accountId, previous, "ops"));
        var corrected = await client.GetFromJsonAsync<JsonElement>($"/api/fund-accounts/{accountId}/reconciliation-queue-status");
        corrected.GetProperty("unresolvedBreakCount").GetInt32().Should().Be(0);
        corrected.GetProperty("signOffReady").GetBoolean().Should().BeTrue();
        (await accounts.GetReconciliationRunsAsync(accountId)).Single(run => run.ReconciliationRunId == original.ReconciliationRunId)
            .TotalBreaks.Should().Be(1);
    }

    [Fact]
    public async Task FundAccountFundRoute_ShouldRequireScopedFundAccess()
    {
        var allowedFundId = Guid.NewGuid();
        var deniedFundId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [
                BuildAccount(Guid.NewGuid(), allowedFundId, "ALLOWED-CASH"),
                BuildAccount(Guid.NewGuid(), deniedFundId, "DENIED-CASH")
            ],
            [(AccessScopeKindDto.Fund, allowedFundId)]);

        var client = app.GetTestClient();

        var allowed = await client.GetAsync($"/api/fund-accounts/fund/{allowedFundId:D}");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);

        var denied = await client.GetAsync($"/api/fund-accounts/fund/{deniedFundId:D}");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task FundAccountQuery_ShouldDenyUnscopedListForNonAdmin()
    {
        var fundId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [BuildAccount(Guid.NewGuid(), fundId, "TENANT-CASH")],
            [(AccessScopeKindDto.Fund, fundId)]);

        var response = await app.GetTestClient().GetAsync("/api/fund-accounts");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task FundAccountQuery_ShouldRequireScopedFundAccessForFundFilter()
    {
        var allowedFundId = Guid.NewGuid();
        var deniedFundId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [
                BuildAccount(Guid.NewGuid(), allowedFundId, "ALLOWED-CASH"),
                BuildAccount(Guid.NewGuid(), deniedFundId, "DENIED-CASH")
            ],
            [(AccessScopeKindDto.Fund, allowedFundId)]);

        var client = app.GetTestClient();

        var allowed = await client.GetFromJsonAsync<AccountSummaryDto[]>(
            $"/api/fund-accounts?fundId={allowedFundId:D}",
            JsonOptions);
        allowed.Should().ContainSingle(account => account.FundId == allowedFundId);

        var denied = await client.GetAsync($"/api/fund-accounts?fundId={deniedFundId:D}");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerageSyncAccountRoute_ShouldRequireScopedAccountAccess()
    {
        var fundId = Guid.NewGuid();
        var allowedAccountId = Guid.NewGuid();
        var deniedAccountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [
                BuildAccount(allowedAccountId, fundId, "ALLOWED-BROKERAGE"),
                BuildAccount(deniedAccountId, fundId, "DENIED-BROKERAGE")
            ],
            [(AccessScopeKindDto.Account, allowedAccountId)],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades);

        var client = app.GetTestClient();

        var allowed = await client.GetAsync($"/api/fund-accounts/{allowedAccountId:D}/brokerage-sync/status");
        allowed.StatusCode.Should().Be(HttpStatusCode.NotImplemented);

        var denied = await client.GetAsync($"/api/fund-accounts/{deniedAccountId:D}/brokerage-sync/status");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerReviewRequiresAccountReadPermissionAndCompanyScope()
    {
        await using var unscoped = await CreateAppAsync([], [], UserPermission.ViewTrades);
        await using var credentials = await CreateAppAsync([], [], UserPermission.ManageCredentials, includeTenantScope: true);
        await using var reader = await CreateAppAsync([], [], UserPermission.ViewTrades, includeTenantScope: true);
        const string path = "/api/fund-accounts/brokerage-sync/review";
        (await unscoped.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await credentials.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.GetTestClient().GetAsync(path + "?intent=send")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await reader.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task DailyBrokerRefreshRequiresWriteAccessToTheSpecificAccount()
    {
        var fundId = Guid.NewGuid();
        var account = BuildAccount(Guid.NewGuid(), fundId, "PORTFOLIO") with { AccountType = AccountTypeDto.Brokerage };
        var path = $"/api/fund-accounts/{account.AccountId:D}/brokerage-sync/refresh-schedule";
        var change = new BrokerageRefreshChange(Guid.NewGuid(), null, "02:30");
        await using var reader = await CreateAppAsync([account], [(AccessScopeKindDto.Account, account.AccountId)],
            UserPermission.ViewTrades, includeTenantScope: true);
        await using var other = await CreateAppAsync([account], [(AccessScopeKindDto.Account, Guid.NewGuid())],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades | UserPermission.ManageOrders, includeTenantScope: true);
        await using var manager = await CreateAppAsync([account], [(AccessScopeKindDto.Account, account.AccountId)],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades | UserPermission.ManageOrders, includeTenantScope: true);
        (await manager.GetTestClient().PutAsJsonAsync(path, change)).StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        (await reader.GetTestClient().PutAsJsonAsync(path, change)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await other.GetTestClient().PutAsJsonAsync(path, change)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerageSyncDiscoveryRoute_ShouldAcceptViewTradesWithoutManagementPermission()
    {
        await using var app = await CreateAppAsync(
            [],
            [],
            UserPermission.ViewTrades,
            includeTenantScope: true);

        var response = await app.GetTestClient()
            .GetAsync("/api/fund-accounts/brokerage-sync/accounts");

        response.StatusCode.Should().Be(
            HttpStatusCode.NotImplemented,
            "the discovery handler should be reached even when the caller has no fund-account management permission");
    }

    [Fact]
    public async Task BrokerageSyncDiscoveryRoute_ShouldRequireTenantAndCompanyScope()
    {
        await using var app = await CreateAppAsync(
            [],
            [],
            UserPermission.ViewTrades);

        var response = await app.GetTestClient()
            .GetAsync("/api/fund-accounts/brokerage-sync/accounts");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "brokerage discovery must not expose provider accounts without server-resolved tenant and company scope");
    }

    // The entitlement report joins connection configuration with broker-reported account state, so
    // it needs the permission for each, and tenant and company scope.
    [Theory]
    [InlineData(UserPermission.ViewTrades)]
    [InlineData(UserPermission.ManageCredentials)]
    [InlineData(UserPermission.ManageDirectLending)]
    public async Task ConnectionEntitlementsRoute_ShouldRequireBothCredentialAdministrationAndTradeViewing(UserPermission permissions)
    {
        await using var app = await CreateAppAsync([], [], permissions, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(Meridian.Contracts.Api.UiApiRoutes.ProviderRoutingConnectionEntitlements);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConnectionEntitlementsRoute_ShouldRequireTenantAndCompanyScope()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ManageCredentials | UserPermission.ViewTrades);

        var response = await app.GetTestClient().GetAsync(Meridian.Contracts.Api.UiApiRoutes.ProviderRoutingConnectionEntitlements);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConnectionEntitlementsRoute_WithBothPermissionsAndScope_ReachesTheHandler()
    {
        await using var app = await CreateAppAsync(
            [], [], UserPermission.ManageCredentials | UserPermission.ViewTrades, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(Meridian.Contracts.Api.UiApiRoutes.ProviderRoutingConnectionEntitlements);

        response.StatusCode.Should().Be(
            HttpStatusCode.NotImplemented,
            "this host registers no brokerage sync, and the handler says so instead of returning an empty report");
    }

    [Fact]
    public async Task BrokerFinancingCapacityRoute_ShouldRequireTradeViewing()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ManageCredentials, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerFinancingCapacity);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerFinancingCapacityRoute_ShouldRequireTenantAndCompanyScope()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerFinancingCapacity);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerFinancingCapacityRoute_WithoutBrokerageSync_SaysSoInsteadOfReportingNoBorrowing()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerFinancingCapacity);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    // One of the fund's two broker accounts is synced through the real sync service. Its margin debit
    // is shown beside the outside loan, and the account with no report is counted, not taken as zero.
    [Fact]
    public async Task ExternalLiabilityTotals_ShowBrokerMarginBesideOutsideBorrowingWithoutAddingThem()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-external-liability-{Guid.NewGuid():N}");
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
            var synced = BuildAccount(Guid.NewGuid(), TreasuryFund, "PA-SYNCED") with { AccountType = AccountTypeDto.Brokerage };
            var unreported = BuildAccount(Guid.NewGuid(), TreasuryFund, "PA-UNREPORTED") with { AccountType = AccountTypeDto.Brokerage };
            var registry = TreasuryRegistry();
            registry.IsAccessibleAsync(TreasuryFund.ToString("D"), "tenant-test", "company-test", Arg.Any<CancellationToken>()).Returns(true);
            await using var app = await CreateAppAsync([synced, unreported],
                [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, synced.AccountId), (AccessScopeKindDto.Account, unreported.AccountId)],
                UserPermission.ManageDirectLending | UserPermission.ViewTrades,
                includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton(registry);
                    services.AddSingleton<TimeProvider>(new FixedClock(now));
                    services.AddSingleton(new Meridian.FinancialOperations.Banking.ExternalLiabilityService(
                        new Meridian.Storage.FundAccounts.FilePrivateCapitalRecordStore(root), new FixedClock(now)));
                    services.AddSingleton<IFundAccountService>(provider => provider.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [],
                        portfolioAdapters: [new MarginAccountPortfolioAdapter(now.AddMinutes(-1))],
                        activityAdapters: [new NoActivityAdapter()],
                        services: provider,
                        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            await app.Services.GetRequiredService<BrokeragePortfolioSyncService>()
                .RunSyncAsync(synced.AccountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-SYNCED", "tests"));
            using var client = app.GetTestClient();
            using var recorded = await client.PostAsJsonAsync(UiApiRoutes.FundAccountExternalLiabilities + "?fundProfileId=treasury-demo",
                new { lenderName = "First Bank", facilityKind = "CreditLine", currency = "USD", asOfDate = "2026-12-20", source = "Manual", principalOutstanding = "100" });
            recorded.StatusCode.Should().Be(HttpStatusCode.Created);

            var totals = await client.GetFromJsonAsync<JsonElement>(UiApiRoutes.FundAccountExternalLiabilityTotals + "?fundProfileId=treasury-demo");

            totals.GetProperty("externalLiabilities").EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("principalOutstanding").GetString().Should().Be("100");
            totals.GetProperty("brokerMargin").EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("borrowed").GetDecimal().Should().Be(12_500m);
            totals.GetProperty("brokerMarginAccountsNotReported").GetInt32().Should().Be(1);
            totals.GetRawText().Should().NotContain("12600");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // Two accounts are synced through the real sync service; the caller may see one. The route
    // returns that account's retained figures and totals nothing from the other.
    [Fact]
    public async Task BrokerFinancingCapacityRoute_ReturnsSyncedFiguresForVisibleAccountsOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-financing-capacity-{Guid.NewGuid():N}");
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
            var visible = Guid.NewGuid();
            var hidden = Guid.NewGuid();
            CreateAccountRequest Brokerage(Guid id, string code) => new(
                id, AccountTypeDto.Brokerage, code, "Test brokerage", "USD", now.AddDays(-1), "tests");
            await using var app = await CreateAppAsync(
                [Brokerage(visible, "PA-VISIBLE"), Brokerage(hidden, "PA-HIDDEN")],
                [(AccessScopeKindDto.Account, visible)],
                UserPermission.ViewTrades,
                includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedClock(now));
                    services.AddSingleton<IFundAccountService>(provider => provider.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [],
                        portfolioAdapters: [new MarginAccountPortfolioAdapter(now.AddMinutes(-1))],
                        activityAdapters: [new NoActivityAdapter()],
                        services: provider,
                        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
            foreach (var (id, external) in new[] { (visible, "PA-VISIBLE"), (hidden, "PA-HIDDEN") })
                await sync.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));

            var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerFinancingCapacity);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var report = document.RootElement;
            report.GetProperty("staleAfterMinutes").GetInt32().Should().Be(30);
            var account = report.GetProperty("accounts").EnumerateArray().Should().ContainSingle().Subject;
            account.GetProperty("externalAccountId").GetString().Should().Be("PA-VISIBLE");
            account.GetProperty("freshness").GetString().Should().Be("Current");
            account.GetProperty("borrowed").GetDecimal().Should().Be(12_500m);
            account.GetProperty("settledCash").GetDecimal().Should().Be(-14_000m, "the settled figure survives the retained view");
            account.GetProperty("initialMargin").GetDecimal().Should().Be(90_000m);
            account.GetProperty("regTBuyingPower").GetDecimal().Should().Be(320_000m);
            account.GetProperty("buyingPower").GetDecimal().Should().Be(400_000m);
            account.GetProperty("maintenanceHeadroom").GetDecimal().Should().Be(190_000m, "250,000 equity less 60,000 maintenance");
            account.GetProperty("headroomBasis").GetString().Should().Be("EquityLessMaintenanceMargin");
            var total = report.GetProperty("currencies").EnumerateArray().Should().ContainSingle().Subject;
            total.GetProperty("currency").GetString().Should().Be("USD");
            total.GetProperty("accountCount").GetInt32().Should().Be(1);
            total.GetProperty("borrowed").GetDecimal().Should().Be(12_500m, "the hidden account's 12,500 is not the caller's to see");

            var states = await app.GetTestClient().GetFromJsonAsync<BrokerReportedAccountStateDto[]>(
                UiApiRoutes.PortfolioBrokerReportedAccounts, JsonOptions);
            states.Should().ContainSingle().Which.SpecialMemorandumAccount.Should().Be(160_000m);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BrokerAccountChangesRoute_ShouldRequireTradeViewing()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ManageCredentials, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerAccountChanges);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerAccountChangesRoute_ShouldRequireTenantAndCompanyScope()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerAccountChanges);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrokerAccountChangesRoute_WithoutBrokerageSync_SaysSoInsteadOfReportingNoChanges()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades, includeTenantScope: true);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerAccountChanges);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    // Two accounts are synced twice through the real sync service, and both lose short selling on
    // the second sync. The caller may see one, and is told of that account's change only.
    [Fact]
    public async Task BrokerAccountChangesRoute_ReturnsChangesForVisibleAccountsOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-account-changes-{Guid.NewGuid():N}");
        try
        {
            var start = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
            var clock = new MovableClock(start);
            var adapter = new ShortingPermissionAdapter(clock);
            var visible = Guid.NewGuid();
            var hidden = Guid.NewGuid();
            CreateAccountRequest Brokerage(Guid id, string code) => new(
                id, AccountTypeDto.Brokerage, code, "Test brokerage", "USD", start.AddDays(-1), "tests");
            await using var app = await CreateAppAsync(
                [Brokerage(visible, "PA-VISIBLE"), Brokerage(hidden, "PA-HIDDEN")],
                [(AccessScopeKindDto.Account, visible)],
                UserPermission.ViewTrades,
                includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IFundAccountService>(provider => provider.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [],
                        portfolioAdapters: [adapter],
                        activityAdapters: [new NoActivityAdapter()],
                        services: provider,
                        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
            foreach (var shortingEnabled in new[] { true, false })
            {
                adapter.ShortingEnabled = shortingEnabled;
                foreach (var (id, external) in new[] { (visible, "PA-VISIBLE"), (hidden, "PA-HIDDEN") })
                    await sync.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));
                clock.Now = clock.Now.AddMinutes(15);
            }

            var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioBrokerAccountChanges);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var log = document.RootElement;
            log.GetProperty("attentionCount").GetInt32().Should().Be(1);
            log.GetProperty("accounts").EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("externalAccountId").GetString().Should().Be("PA-VISIBLE");
            var transition = log.GetProperty("transitions").EnumerateArray().Should().ContainSingle().Subject;
            transition.GetProperty("externalAccountId").GetString().Should().Be("PA-VISIBLE");
            transition.GetProperty("previousConfirmedAt").GetDateTimeOffset().Should().Be(start);
            transition.GetProperty("reportedAt").GetDateTimeOffset().Should().Be(start.AddMinutes(15));
            var change = transition.GetProperty("changes").EnumerateArray().Should().ContainSingle().Subject;
            change.GetProperty("subject").GetString().Should().Be("Short selling");
            change.GetProperty("kind").GetString().Should().Be("Narrowed");
            change.GetProperty("needsAttention").GetBoolean().Should().BeTrue();
            (await response.Content.ReadAsStringAsync()).Should().NotContain("PA-HIDDEN");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MarginLoanHistoryRoute_ShouldRequireTradeViewing()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ManageCredentials, includeTenantScope: true);

        (await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioMarginLoanHistory)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MarginLoanHistoryRoute_ShouldRequireTenantAndCompanyScope()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades);

        (await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioMarginLoanHistory)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // Valid dates reach the missing service (501), so a 400 here can only come from the dates.
    [Theory]
    [InlineData("", HttpStatusCode.NotImplemented)]
    [InlineData("?from=2026-01-01&to=2027-01-01", HttpStatusCode.NotImplemented)]
    [InlineData("?to=0001-01-02", HttpStatusCode.NotImplemented)]
    [InlineData("?from=2026-01-01&to=2027-01-02", HttpStatusCode.BadRequest)]
    [InlineData("?from=2026-12-02&to=2026-12-01", HttpStatusCode.BadRequest)]
    [InlineData("?from=12/01/2026", HttpStatusCode.BadRequest)]
    [InlineData("?from=2026-02-30", HttpStatusCode.BadRequest)]
    [InlineData("?to=", HttpStatusCode.BadRequest)]
    public async Task MarginLoanHistoryRoute_RefusesUnusableDates_AndSaysWhenSyncIsUnavailable(string query, HttpStatusCode expected)
    {
        await using var app = await CreateAppAsync([], [], UserPermission.ViewTrades, includeTenantScope: true);

        (await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioMarginLoanHistory + query)).StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task MarginLoanHistoryRoute_ReturnsVisibleAccountsOnly_WithExactAmountsAndNoRate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-margin-loans-{Guid.NewGuid():N}");
        try
        {
            var start = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
            var visible = Guid.NewGuid();
            var hidden = Guid.NewGuid();
            CreateAccountRequest Brokerage(Guid id, string code) => new(
                id, AccountTypeDto.Brokerage, code, "Test brokerage", "USD", start.AddDays(-1), "tests");
            await using var app = await CreateAppAsync(
                [Brokerage(visible, "PA-VISIBLE"), Brokerage(hidden, "PA-HIDDEN")],
                [(AccessScopeKindDto.Account, visible)],
                UserPermission.ViewTrades,
                includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(new MovableClock(start));
                    services.AddSingleton<IFundAccountService>(provider => provider.GetRequiredService<InMemoryFundAccountService>());
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [],
                        portfolioAdapters: [new MarginAccountPortfolioAdapter(start)],
                        activityAdapters: [new NoActivityAdapter()],
                        services: provider,
                        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
            foreach (var (id, external) in new[] { (visible, "PA-VISIBLE"), (hidden, "PA-HIDDEN") })
                await sync.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));

            var response = await app.GetTestClient().GetAsync(UiApiRoutes.PortfolioMarginLoanHistory);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("PA-HIDDEN");
            using var document = JsonDocument.Parse(body);
            var history = document.RootElement;
            history.GetProperty("from").GetString().Should().Be("2026-09-21", "the default is 92 days ending today");
            history.GetProperty("to").GetString().Should().Be("2026-12-21");
            history.GetProperty("rateUnavailableReason").GetString().Should().StartWith("No borrowing rate is shown.");
            history.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
                "generatedAt", "from", "to", "accounts", "rateUnavailableReason", "notes");
            var account = history.GetProperty("accounts").EnumerateArray().Should().ContainSingle().Subject;
            account.GetProperty("externalAccountId").GetString().Should().Be("PA-VISIBLE");
            account.GetProperty("daysRecorded").GetInt32().Should().Be(1);
            var day = account.GetProperty("days").EnumerateArray().Should().ContainSingle().Subject;
            day.GetProperty("loan").GetString().Should().Be("12500", "amounts are exact text, not JSON numbers");
            day.GetProperty("currency").GetString().Should().Be("USD");
            day.GetProperty("reportedAt").GetDateTimeOffset().Should().Be(start);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class MovableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ShortingPermissionAdapter(MovableClock clock) : IBrokeragePortfolioSync
    {
        public bool ShortingEnabled { get; set; }

        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto(ProviderId, externalAccountId, externalAccountId, "active", "USD", clock.Now),
                new BrokerageBalanceSnapshotDto(1_000m, 5_000m, 10_000m, "USD"),
                [],
                clock.Now,
                AccountSnapshot: new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, clock.Now, "USD", "active",
                    BrokerageMarginRegime.RegulationT, Cash: 1_000m, Equity: 5_000m, BuyingPower: 10_000m,
                    ShortingEnabled: ShortingEnabled),
                IsComplete: true));
    }

    private sealed class MarginAccountPortfolioAdapter(DateTimeOffset asOf) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto(ProviderId, externalAccountId, externalAccountId, "active", "USD", asOf),
                new BrokerageBalanceSnapshotDto(-12_500m, 250_000m, 400_000m, "USD", MarginBalance: 12_500m),
                [],
                asOf,
                AccountSnapshot: new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, asOf, "USD", "active",
                    BrokerageMarginRegime.RegulationT, Cash: -12_500m, Equity: 250_000m, BuyingPower: 400_000m,
                    SettledCash: -14_000m, UnsettledCash: 1_500m, RegTBuyingPower: 320_000m, InitialMargin: 90_000m,
                    MaintenanceMargin: 60_000m, SpecialMemorandumAccount: 160_000m, MarginLoan: 12_500m),
                IsComplete: true));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoActivityAdapter : IBrokerageActivitySync
    {
        public string ProviderId => "alpaca";

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, DateTimeOffset.UnixEpoch, [], [], []));
    }

    [Fact]
    public async Task BrokerageHouseholdRoute_ShouldRequireTenantAndCompanyScope()
    {
        var fundId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "HOUSEHOLD-BROKERAGE")],
            [(AccessScopeKindDto.Account, accountId)],
            UserPermission.ViewTrades);

        var response = await app.GetTestClient().GetAsync("/api/portfolio/household");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "a cross-account projection must not run without server-resolved tenant and company scope");
    }

    [Fact]
    public async Task OperationalAccountRoutes_ShouldRequireScopedAccountAccess()
    {
        var fundId = Guid.NewGuid();
        var allowedAccountId = Guid.NewGuid();
        var deniedAccountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [
                BuildAccount(allowedAccountId, fundId, "ALLOWED-OPS"),
                BuildAccount(deniedAccountId, fundId, "DENIED-OPS")
            ],
            [(AccessScopeKindDto.Account, allowedAccountId)]);

        var client = app.GetTestClient();
        var managementService = app.Services.GetRequiredService<IAccountManagementService>();
        var deniedRun = await managementService.ReconcileAccountAsync(new ReconcileAccountRequest(
            deniedAccountId,
            new DateOnly(2026, 6, 16),
            "endpoint-auth-test"));
        var deniedRoutes = new[]
        {
            $"/api/fund-accounts/{deniedAccountId:D}/close-readiness",
            $"/api/fund-accounts/{deniedAccountId:D}/balance-snapshots",
            $"/api/fund-accounts/{deniedAccountId:D}/balance-snapshots/latest",
            $"/api/fund-accounts/{deniedAccountId:D}/bank-balance-review",
            $"/api/fund-accounts/{deniedAccountId:D}/sync-history",
            $"/api/fund-accounts/{deniedAccountId:D}/readiness",
            $"/api/fund-accounts/{deniedAccountId:D}/custodian-positions?asOfDate=2026-06-16",
            $"/api/fund-accounts/{deniedAccountId:D}/bank-statement-lines",
            $"/api/fund-accounts/{deniedAccountId:D}/reconciliation-runs",
            $"/api/fund-accounts/{deniedAccountId:D}/reconciliation-queue-status",
            $"/api/fund-accounts/reconciliation-runs/{deniedRun.ReconciliationRunId:D}/results"
        };

        foreach (var route in deniedRoutes)
        {
            using var response = await client.GetAsync(route);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, route);
        }
    }

    [Fact]
    public async Task OperationalWriteRoutes_ShouldRejectMismatchedBodyAccountId()
    {
        var fundId = Guid.NewGuid();
        var routeAccountId = Guid.NewGuid();
        var bodyAccountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [BuildAccount(routeAccountId, fundId, "ROUTE-OPS")],
            [(AccessScopeKindDto.Account, routeAccountId)]);
        var client = app.GetTestClient();

        var balance = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{routeAccountId:D}/balance-snapshots",
            new RecordAccountBalanceSnapshotRequest(
                bodyAccountId,
                new DateOnly(2026, 6, 16),
                "USD",
                100m,
                "endpoint-auth-test"));
        var custodian = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{routeAccountId:D}/custodian-statements",
            new IngestCustodianStatementRequest(
                Guid.NewGuid(),
                bodyAccountId,
                new DateOnly(2026, 6, 16),
                "Custodian",
                "csv",
                null,
                [
                    new CustodianPositionLineDto(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        bodyAccountId,
                        new DateOnly(2026, 6, 16),
                        "AAPL",
                        "Ticker",
                        10m,
                        1_000m,
                        "USD",
                        "Apple Inc.",
                        "Equity",
                        IsShort: false)
                ],
                "endpoint-auth-test"));
        var bank = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{routeAccountId:D}/bank-statements",
            new IngestBankStatementRequest(
                Guid.NewGuid(),
                bodyAccountId,
                new DateOnly(2026, 6, 16),
                "Bank",
                null,
                [
                    new BankStatementLineDto(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        bodyAccountId,
                        new DateOnly(2026, 6, 16),
                        new DateOnly(2026, 6, 16),
                        100m,
                        "USD",
                        "Deposit",
                        "Capital contribution",
                        "BANK-001",
                        100m)
                ],
                "endpoint-auth-test"));
        var reconcile = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{routeAccountId:D}/reconcile",
            new ReconcileAccountRequest(
                bodyAccountId,
                new DateOnly(2026, 6, 16),
                "endpoint-auth-test"));

        balance.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        custodian.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        bank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        reconcile.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("null-lines")]
    [InlineData("null-line")]
    [InlineData("line-account")]
    [InlineData("line-batch")]
    [InlineData("line-date")]
    public async Task CustodianStatementRoute_ShouldRejectInvalidLinesWithoutRetainingEvidence(string invalidInput)
    {
        var accountId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var asOfDate = new DateOnly(2026, 6, 16);
        var request = BuildCustodianStatement(accountId, asOfDate);
        var line = request.Lines[0];
        request = request with
        {
            Lines = invalidInput switch
            {
                "null-lines" => null!,
                "null-line" => [line, null!],
                "line-account" => [line, line with { LineId = Guid.NewGuid(), AccountId = Guid.NewGuid() }],
                "line-batch" => [line, line with { LineId = Guid.NewGuid(), BatchId = Guid.NewGuid() }],
                "line-date" => [line, line with { LineId = Guid.NewGuid(), AsOfDate = asOfDate.AddDays(1) }],
                _ => throw new ArgumentOutOfRangeException(nameof(invalidInput))
            }
        };
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "CUSTODIAN-INTAKE")],
            [(AccessScopeKindDto.Account, accountId)]);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/custodian-statements", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetCustodianPositionsAsync(accountId, asOfDate)).Should().BeEmpty();
        (await query.GetCustodianPositionsAsync(accountId, asOfDate.AddDays(1))).Should().BeEmpty();
        var management = app.Services.GetRequiredService<IAccountManagementService>();
        var reconciliation = await management.ReconcileAccountAsync(new ReconcileAccountRequest(
            accountId, asOfDate, "endpoint-auth-test"));
        reconciliation.TotalChecks.Should().Be(0, "rejected intake must not retain a statement batch header");
    }

    [Fact]
    public async Task PenceAmounts_AreRefusedByTheBankStatementAndBalanceRoutes()
    {
        var accountId = Guid.NewGuid();
        var date = new DateOnly(2026, 6, 16);
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, Guid.NewGuid(), "PENCE-INTAKE")],
            [(AccessScopeKindDto.Account, accountId)]);
        var client = app.GetTestClient();
        var statement = BuildBankStatement(accountId, date);

        var bank = await client.PostAsJsonAsync($"/api/fund-accounts/{accountId:D}/bank-statements",
            statement with { Lines = [statement.Lines[0] with { Amount = 250m, Currency = "GBp" }] });
        var balance = await client.PostAsJsonAsync($"/api/fund-accounts/{accountId:D}/balance-snapshots",
            new RecordAccountBalanceSnapshotRequest(accountId, date, "GBp", 250m, "endpoint-test"));

        foreach (var response in new[] { bank, balance })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("pence sterling");
        }
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
        (await query.GetLatestBalanceSnapshotAsync(accountId)).Should().BeNull();
    }

    [Theory]
    [InlineData("null-lines")]
    [InlineData("null-line")]
    [InlineData("line-account")]
    [InlineData("line-batch")]
    public async Task BankStatementRoute_ShouldRejectInvalidLinesWithoutRetainingEvidence(string invalidInput)
    {
        var accountId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var request = BuildBankStatement(accountId, new DateOnly(2026, 6, 16));
        var line = request.Lines[0];
        request = request with
        {
            Lines = invalidInput switch
            {
                "null-lines" => null!,
                "null-line" => [line, null!],
                "line-account" => [line, line with { LineId = Guid.NewGuid(), AccountId = Guid.NewGuid() }],
                "line-batch" => [line, line with { LineId = Guid.NewGuid(), BatchId = Guid.NewGuid() }],
                _ => throw new ArgumentOutOfRangeException(nameof(invalidInput))
            }
        };
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "BANK-INTAKE")],
            [(AccessScopeKindDto.Account, accountId)]);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/bank-statements", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("custodian-statements")]
    [InlineData("bank-statements")]
    public async Task StatementRoutes_ShouldRejectInvalidJsonFieldsWithoutRetainingEvidence(string statementRoute)
    {
        var accountId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "INVALID-STATEMENT")],
            [(AccessScopeKindDto.Account, accountId)]);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/{statementRoute}",
            new { accountId, batchId = "not-a-guid", lines = Array.Empty<object>() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetCustodianPositionsAsync(accountId, new DateOnly(2026, 6, 16))).Should().BeEmpty();
        (await query.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("custodian-statements")]
    [InlineData("bank-statements")]
    public async Task StatementRoutes_ShouldAuthorizeAccountBeforeValidatingLines(string statementRoute)
    {
        var accountId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "DENIED-STATEMENT")],
            []);
        object request = statementRoute == "custodian-statements"
            ? BuildCustodianStatement(accountId, new DateOnly(2026, 6, 16)) with { Lines = null! }
            : BuildBankStatement(accountId, new DateOnly(2026, 6, 16)) with { Lines = null! };

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/{statementRoute}", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetCustodianPositionsAsync(accountId, new DateOnly(2026, 6, 16))).Should().BeEmpty();
        (await query.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
    }

    [Fact]
    public async Task StatementRoutes_ShouldRetainAuthorizedMatchingLines()
    {
        var accountId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var asOfDate = new DateOnly(2026, 6, 16);
        await using var app = await CreateAppAsync(
            [BuildAccount(accountId, fundId, "VALID-STATEMENT")],
            [(AccessScopeKindDto.Account, accountId)]);
        var custodianRequest = BuildCustodianStatement(accountId, asOfDate);
        var bankRequest = BuildBankStatement(accountId, asOfDate);
        var client = app.GetTestClient();

        var custodianResponse = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/custodian-statements", custodianRequest);
        var bankResponse = await client.PostAsJsonAsync(
            $"/api/fund-accounts/{accountId:D}/bank-statements", bankRequest);

        custodianResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        bankResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var query = app.Services.GetRequiredService<IAccountQueryService>();
        (await query.GetCustodianPositionsAsync(accountId, asOfDate)).Should().Equal(custodianRequest.Lines);
        (await query.GetBankStatementLinesAsync(accountId)).Should().Equal(
            bankRequest.Lines.Select((line, index) => line with
            {
                LineSequence = line.LineSequence ?? index + 1,
                StatementRevision = bankRequest.StatementRevision,
                StatementAsOfDate = bankRequest.StatementDate
            }));
    }

    private static IngestCustodianStatementRequest BuildCustodianStatement(Guid accountId, DateOnly asOfDate)
    {
        var batchId = Guid.NewGuid();
        return new IngestCustodianStatementRequest(
            batchId, accountId, asOfDate, "Custodian", "csv", null,
            [new CustodianPositionLineDto(
                Guid.NewGuid(), batchId, accountId, asOfDate, "AAPL", "Ticker", 10m, 1_000m,
                "USD", "Apple Inc.", "Equity", IsShort: false)],
            "endpoint-auth-test");
    }

    private static IngestBankStatementRequest BuildBankStatement(Guid accountId, DateOnly statementDate)
    {
        var batchId = Guid.NewGuid();
        return new IngestBankStatementRequest(
            batchId, accountId, statementDate, "Bank", null,
            [new BankStatementLineDto(
                Guid.NewGuid(), batchId, accountId, statementDate, statementDate, 100m, "USD", "Deposit",
                "Capital contribution", "BANK-001", 100m)],
            "endpoint-auth-test");
    }

    private const string TreasuryRoute = "/api/fund-accounts/treasury-evidence?fundProfileId=treasury-demo";
    private static readonly Guid TreasuryFund = Guid.Parse("ba2b79db-e639-f407-8ef8-1a8517a635c6");

    private static IFundProfileTenancyRegistry TreasuryRegistry(string company = "company-test")
    {
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.ResolveAsync("treasury-demo", Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("treasury-demo", "tenant-test", company));
        return registry;
    }

    [Fact]
    public async Task TreasuryEvidence_UsesLatestNativeBalancesAndIndependentSettlementCoverage()
    {
        var requests = new[] { "A", "B", "C", "D", "E" }
            .Select(code => BuildAccount(Guid.NewGuid(), TreasuryFund, code)).ToArray();
        var registry = TreasuryRegistry();
        var grants = requests.Select(account => (AccessScopeKindDto.Account, account.AccountId))
            .Append((AccessScopeKindDto.Fund, TreasuryFund)).ToArray();
        await using var app = await CreateAppAsync(requests, grants, includeTenantScope: true,
            configureServices: services => services.AddSingleton(registry));
        var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
        var date = new DateOnly(2026, 10, 12);
        await accounts.RecordBalanceSnapshotAsync(new(requests[0].AccountId, date.AddDays(-1), "USD", 88m, "prior", PendingSettlement: 14m));
        var first = await accounts.RecordBalanceSnapshotAsync(new(requests[0].AccountId, date, "USD", 0m, "bank", PendingSettlement: 0m));
        await accounts.RecordBalanceSnapshotAsync(new(requests[1].AccountId, date.AddDays(1), " usd ", -12.3456m, "brokerage-sync:demo:disjoint-components-v2", PendingSettlement: 0m));
        await accounts.RecordBalanceSnapshotAsync(new(requests[3].AccountId, date, "EUR", 9007199254740993.01m, "custody",
            PendingSettlement: -5.10m, ExternalReference: "private-identifier"));
        await accounts.RecordBalanceSnapshotAsync(new(requests[4].AccountId, date, "", 15m, "unknown"));

        using var client = app.GetTestClient();
        using var result = await client.GetAsync(TreasuryRoute);
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await result.Content.ReadAsStringAsync()).Should().NotContain("private-identifier");
        var evidence = await result.Content.ReadFromJsonAsync<TreasuryEvidenceDto>();
        evidence!.FundProfileId.Should().Be("treasury-demo");
        var usd = evidence.Currencies.Single(c => c.Currency == "USD");
        usd.Accounts.Should().HaveCount(3);
        usd.CashCount.Should().Be(2);
        usd.SettlementCount.Should().Be(1);
        usd.Cash.Should().Be("-12.3456");
        usd.PendingSettlement.Should().Be("0");
        usd.OldestObservationDate.Should().Be(date);
        usd.LatestObservationDate.Should().Be(date.AddDays(1));
        usd.OldestSettlementDate.Should().Be(date);
        usd.LatestSettlementDate.Should().Be(date);
        usd.Accounts[0].SnapshotId.Should().Be(first.SnapshotId);
        usd.Accounts[0].Source.Should().Be("bank");
        usd.Accounts[1].PendingSettlement.Should().BeNull();
        usd.Accounts[2].Cash.Should().BeNull();
        var eur = evidence.Currencies.Single(c => c.Currency == "EUR");
        eur.Cash.Should().Be("9007199254740993.01");
        eur.PendingSettlement.Should().Be("-5.10");
        evidence.Currencies.Single(c => c.Currency == "UNSPECIFIED").Cash.Should().BeNull();
        await registry.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task TreasuryEvidence_ListsEveryAccountButTotalsOnlyTheOnesTheWorkspaceCounts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-treasury-evidence-{Guid.NewGuid():N}");
        try
        {
            var bank = BuildAccount(Guid.NewGuid(), TreasuryFund, "BANK") with { AccountType = AccountTypeDto.Bank };
            var paper = BuildAccount(Guid.NewGuid(), TreasuryFund, "PAPER") with { AccountType = AccountTypeDto.Brokerage };
            await using var app = await CreateAppAsync([bank, paper],
                [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, bank.AccountId), (AccessScopeKindDto.Account, paper.AccountId)],
                includeTenantScope: true, configureServices: services =>
                {
                    services.AddSingleton(TreasuryRegistry());
                    services.AddSingleton(provider => new BrokeragePortfolioSyncService(
                        new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                        catalogs: [], portfolioAdapters: [], activityAdapters: [], services: provider,
                        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance));
                });
            var link = (await app.Services.GetRequiredService<BrokeragePortfolioSyncService>().LinkAccountAsync(
                paper.AccountId, new BrokerageAccountLinkRequestDto("alpaca", "private-account-number") { Environment = "paper" }))!;
            var accounts = app.Services.GetRequiredService<InMemoryFundAccountService>();
            var date = new DateOnly(2026, 12, 23);
            await accounts.RecordBalanceSnapshotAsync(new(bank.AccountId, date, "USD", 40_000m, "bank"));
            await accounts.RecordBalanceSnapshotAsync(new(paper.AccountId, date.AddDays(-1), "USD", 100_000m,
                $"brokerage-sync:alpaca:{link.LinkId:N}:disjoint-components-v2", ExternalReference: link.ExternalAccountId));

            using var response = await app.GetTestClient().GetAsync(TreasuryRoute);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("private-account-number");
            var evidence = (await response.Content.ReadFromJsonAsync<TreasuryEvidenceDto>())!;
            evidence.Notes.Should().Equal("1 paper or test account(s) are left out of the totals: PAPER.");
            var usd = evidence.Currencies.Should().ContainSingle().Which;
            usd.Cash.Should().Be("40000");
            usd.CashCount.Should().Be(1);
            usd.OldestObservationDate.Should().Be(date);
            usd.Accounts.Select(static account => (account.AccountCode, account.Cash, account.LeftOutReason)).Should().Equal(
                ("BANK", "40000", null), ("PAPER", "100000", "Paper or test balance, kept apart from real money."));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, true, true, "company-test")]
    [InlineData(true, false, true, "company-test")]
    [InlineData(true, true, false, "company-test")]
    [InlineData(true, true, true, "other-company")]
    public async Task TreasuryEvidence_RejectsIncompleteAccessWithoutRevealingPartialBalances(
        bool tenant, bool fund, bool account, string company)
    {
        var id = Guid.NewGuid();
        var grants = new List<(AccessScopeKindDto, Guid)>();
        if (fund)
        {
            grants.Add((AccessScopeKindDto.Fund, TreasuryFund));
        }

        if (account)
        {
            grants.Add((AccessScopeKindDto.Account, id));
        }

        await using var app = await CreateAppAsync([BuildAccount(id, TreasuryFund, "RESTRICTED")], grants,
            includeTenantScope: tenant, configureServices: services => services.AddSingleton(TreasuryRegistry(company)));
        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("RESTRICTED");
    }

    [Fact]
    public async Task TreasuryEvidence_ConflictingAccountFundOwnershipBlocksEvenAdministrators()
    {
        var registry = TreasuryRegistry();
        registry.ResolveAsync(TreasuryFund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(TreasuryFund.ToString("D"), "foreign-tenant", "company-test"));
        await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance, true,
            services => services.AddSingleton(registry));
        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TreasuryEvidence_NeverSamplesOversizedFunds()
    {
        var accounts = Enumerable.Range(1, 501).Select(i => BuildAccount(Guid.NewGuid(), TreasuryFund, $"A{i}")).ToArray();
        await using var app = await CreateAppAsync(accounts, [], UserPermission.AdminMaintenance, true,
            services => services.AddSingleton(TreasuryRegistry()));
        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task TreasuryEvidence_PartialAccountGrantBlocksEveryBalanceRead()
    {
        var first = Guid.NewGuid();
        var accounts = new InMemoryFundAccountService();
        await accounts.CreateAccountAsync(BuildAccount(first, TreasuryFund, "A"));
        await accounts.CreateAccountAsync(BuildAccount(Guid.NewGuid(), TreasuryFund, "B"));
        var population = await accounts.GetFundAccountsAsync(TreasuryFund);
        var query = Substitute.For<IAccountQueryService>();
        query.GetFundAccountsAsync(TreasuryFund, Arg.Any<CancellationToken>()).Returns(population);
        await using var app = await CreateAppAsync([],
            [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, first)],
            includeTenantScope: true, configureServices: services =>
            {
                services.AddSingleton(TreasuryRegistry());
                services.AddSingleton(query);
            });

        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await query.DidNotReceiveWithAnyArgs().GetLatestBalanceSnapshotAsync(default, default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?fundProfileId=%20")]
    [InlineData("?fundProfileId=treasury-demo&fundProfileId=other")]
    public async Task TreasuryEvidence_InvalidProfileStopsBeforeAccountLookup(string queryString)
    {
        var query = Substitute.For<IAccountQueryService>();
        await using var app = await CreateAppAsync([], [], includeTenantScope: true, configureServices: services =>
        {
            services.AddSingleton(TreasuryRegistry());
            services.AddSingleton(query);
        });

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.FundAccountTreasuryEvidence + queryString);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        query.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task TreasuryEvidence_RequiresSingleBoundProfileAndAccountReadPermission()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance, true,
            services => services.AddSingleton(TreasuryRegistry()));
        using var client = app.GetTestClient();
        (await client.GetAsync(TreasuryRoute + "&fundProfileId=other")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(TreasuryRoute + "-unbound")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetFromJsonAsync<TreasuryEvidenceDto>(TreasuryRoute))!.Currencies.Should().BeEmpty();
        await using var reporting = await CreateAppAsync([], [], UserPermission.ViewReporting, true,
            services => services.AddSingleton(TreasuryRegistry()));
        (await reporting.GetTestClient().GetAsync(TreasuryRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Discovery_ReportsOnlyAuthorizedCatalogOutcomes_AndKeepsOtherProvidersUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var linked = new[]
        {
            BrokerLink("first", "PA-01"), BrokerLink("first", "PA-02"),
            BrokerLink("offline", "PB-01"), BrokerLink("absent", "PC-01"),
            BrokerLink("empty", "PD-01"), BrokerLink("other", "HIDDEN")
        };
        var first = Catalog("first", [Row("first", "PA-01"), Row("first", "pa-02"), Row("first", "HIDDEN")]);
        var offline = Catalog("offline", []);
        offline.GetAccountsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<BrokerageExternalAccountDto>>(new TaskCanceledException("private-provider-message")));
        var other = Catalog("other", [Row("other", "HIDDEN")]);
        var portfolio = Substitute.For<IBrokeragePortfolioSync>();
        portfolio.ProviderId.Returns("first");
        await using var app = await CreateAppAsync(linked,
            linked.Take(5).Select(account => (AccessScopeKindDto.Account, account.AccountId)).ToArray(),
            UserPermission.ViewTrades, includeTenantScope: true,
            configureServices: services =>
            {
                RegisterDiscovery(services, first, offline, other, Catalog("empty", []));
                services.AddSingleton(portfolio);
            });
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        body.Should().NotContain("private-provider-message").And.NotContain("HIDDEN").And.NotContain("pa-02");
        var result = JsonSerializer.Deserialize<BrokerageAccountDiscoveryDto>(body, JsonOptions)!;
        result.IsComplete.Should().BeFalse();
        result.Accounts.Should().ContainSingle().Which.AccountId.Should().Be("PA-01");
        result.Providers.Should().Equal(
            new BrokerageCatalogOutcomeDto("absent", BrokerageDiscoveryStatusDto.NotRegistered, 0, false, false),
            new BrokerageCatalogOutcomeDto("empty", BrokerageDiscoveryStatusDto.NoVisibleAccounts, 0, false, false),
            new BrokerageCatalogOutcomeDto("first", BrokerageDiscoveryStatusDto.Partial, 1, true, false),
            new BrokerageCatalogOutcomeDto("offline", BrokerageDiscoveryStatusDto.Unavailable, 0, false, false));

        var legacy = await client.GetFromJsonAsync<WorkstationBrokerageAccountDto[]>(UiApiRoutes.FundAccountBrokerageSyncAccounts, timeout.Token);
        legacy.Should().Equal(result.Accounts);
        await other.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        await portfolio.DidNotReceive().GetPortfolioSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Discovery_ForeignFundIsExcludedBeforeProviderReadsEvenWithAnAccountGrant()
    {
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", [Row("first", "PA-01")]);
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.IsAccessibleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(false);
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)], UserPermission.ViewTrades, true,
            services =>
            {
                RegisterDiscovery(services, catalog);
                services.AddSingleton(registry);
            });
        var client = app.GetTestClient();
        var result = await client.GetFromJsonAsync<BrokerageAccountDiscoveryDto>(UiApiRoutes.FundAccountBrokerageSyncDiscovery);
        result!.Providers.Should().BeEmpty();
        result.Accounts.Should().BeEmpty();
        (await client.GetAsync($"/api/fund-accounts/{link.AccountId}/brokerage-sync/status")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await catalog.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        await registry.DidNotReceive().BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, UserPermission.ViewTrades)]
    [InlineData(true, UserPermission.ManageDirectLending)]
    public async Task Discovery_WithoutTenantOrReadPermission_NeverCallsProvider(bool tenant, UserPermission permission)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", [Row("first", "PA-01")]);
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            permission, tenant, services => RegisterDiscovery(services, catalog));

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await catalog.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("foreign-provider")]
    [InlineData("ambiguous-alias")]
    [InlineData("duplicate-primary-first")]
    [InlineData("duplicate-primary-last")]
    [InlineData("valid-alias")]
    public async Task Discovery_ValidatesProviderAndAccountIdentityBeforeReturningRows(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "UUID-01");
        var row = Row(scenario == "foreign-provider" ? "second" : "first", "PA-01") with
        {
            Metadata = new Dictionary<string, string> { [BrokerageExternalAccountMetadata.AccountIdAliases] = "UUID-01" }
        };
        var catalog = Catalog("first", scenario switch
        {
            "ambiguous-alias" => [row, row with { AccountId = "PA-02" }],
            "duplicate-primary-first" => [Row("first", "PA-01"), row],
            "duplicate-primary-last" => [row, Row("first", "PA-01")],
            _ => [row]
        });
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, catalog));

        var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
            UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        if (scenario == "valid-alias")
        {
            result!.IsComplete.Should().BeTrue();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Success);
            result.Accounts.Should().ContainSingle().Which.AccountId.Should().Be("PA-01");
        }
        else
        {
            result!.IsComplete.Should().BeFalse();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.InvalidResponse);
            result.Accounts.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    public async Task Discovery_UnreadableAndMismatchedConnectionLinks_DoNotFallBackToTheDefaultCatalog(string brokenLink)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var missing = BrokerLink("first", "PA-01");
        var otherConnection = BrokerLink("second", "PB-01");
        var first = Catalog("first", [Row("first", "PA-01")]);
        var second = Catalog("second", [Row("second", "PB-01")]);
        await using var app = await CreateAppAsync([missing, otherConnection],
            [(AccessScopeKindDto.Account, missing.AccountId), (AccessScopeKindDto.Account, otherConnection.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, first, second));
        var root = app.Services.GetRequiredService<BrokeragePortfolioSyncOptions>().RootDirectory;
        try
        {
            var links = Directory.CreateDirectory(Path.Combine(root, "links"));
            await File.WriteAllTextAsync(Path.Combine(links.FullName, $"{missing.AccountId:N}.json"), brokenLink, timeout.Token);
            var retained = new WorkstationBrokerageAccountLinkDto(otherConnection.AccountId, "second", "PB-01",
                "Broker", DateTimeOffset.UnixEpoch, ConnectionId: "retired-connection");
            await File.WriteAllTextAsync(Path.Combine(links.FullName, $"{otherConnection.AccountId:N}.json"),
                JsonSerializer.Serialize(retained, JsonOptions), timeout.Token);
            var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
                UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);

            result!.IsComplete.Should().BeFalse();
            result.UnverifiedLinks.Should().Be(1);
            result.Accounts.Should().BeEmpty();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Unavailable);
            await first.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
            await second.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("live", false, BrokerageDiscoveryStatusDto.InvalidResponse)]
    [InlineData("paper", true, BrokerageDiscoveryStatusDto.Unavailable)]
    [InlineData("paper", false, BrokerageDiscoveryStatusDto.Success)]
    public async Task Discovery_ValidatesCatalogEnvironmentAcrossTheEntireRead(
        string rowEnvironment, bool changeDuringRead, BrokerageDiscoveryStatusDto expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Substitute.For<IBrokerageAccountCatalog, IBrokerageSyncEnvironment>();
        catalog.ProviderId.Returns("first");
        var environment = "paper";
        ((IBrokerageSyncEnvironment)catalog).SyncEnvironment.Returns(_ => environment);
        var row = Row("first", "PA-01") with { Metadata = new Dictionary<string, string> { ["environment"] = rowEnvironment } };
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (changeDuringRead)
                environment = "live";
            return Task.FromResult<IReadOnlyList<BrokerageExternalAccountDto>>([row]);
        });
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, catalog));
        var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
            UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        result!.Providers.Should().ContainSingle().Which.Status.Should().Be(expected);
        result.IsComplete.Should().Be(expected == BrokerageDiscoveryStatusDto.Success);
        result.Accounts.Should().HaveCount(expected == BrokerageDiscoveryStatusDto.Success ? 1 : 0);
    }

    [Fact]
    public async Task Discovery_ProviderCancelsCaller_DoesNotReturnAnEmptySuccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", []);
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            timeout.Cancel();
            return Task.FromResult<IReadOnlyList<BrokerageExternalAccountDto>>([]);
        });
        await using var app = await CreateAppAsync([link], [], configureServices: services => RegisterDiscovery(services, catalog));
        var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
        var attempt = () => sync.DiscoverAccountDiagnosticsAsync(
            (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()), ct: timeout.Token);
        await attempt.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("from=2026-02-29")]
    [InlineData("from=2026-01-01&from=2026-01-01")]
    [InlineData("to=")]
    [InlineData("to=9999-12-31")]
    [InlineData("from=2026-07-02&to=2026-07-01")]
    public async Task BrokerageDateFilters_InvalidBoundsNeverWidenReadsOrExposeAnotherAccount(string query)
    {
        var link = BrokerLink("first", "PA-01");
        var hidden = BrokerLink("first", "PA-02");
        await using var app = await CreateAppAsync([link, hidden], [(AccessScopeKindDto.Account, link.AccountId)],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades, true, services => RegisterDiscovery(services));
        using var client = app.GetTestClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var suffix in new[] { "cash-flow", "performance", "value-bridge" })
        {
            var denied = await client.GetAsync($"/api/fund-accounts/{hidden.AccountId:D}/{suffix}?{query}", timeout.Token);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var route = $"/api/fund-accounts/{link.AccountId:D}/{suffix}";
            var invalid = await client.GetAsync($"{route}?{query}", timeout.Token);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var result = await client.GetFromJsonAsync<JsonElement>($"{route}?from=2026-07-01&to=2026-07-03", timeout.Token);
            var coverage = result.GetProperty("coverage");
            coverage.GetProperty("status").GetString().Should().Be("Incomplete");
            coverage.GetProperty("untilExclusive").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 7, 4, 0, 0, 0, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task StatementTieOut_IsScopedToTheAccount_AndRecordsUnderTheSignedInUser()
    {
        var account = BrokerLink("first", "TIE-01");
        var hidden = BrokerLink("first", "TIE-02");
        await using var app = await CreateAppAsync([account, hidden], [(AccessScopeKindDto.Account, account.AccountId)],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades, true, services =>
            {
                services.AddSingleton(sp => new StatementTieOutService(sp.GetRequiredService<InMemoryFundAccountService>(),
                    (_, _, _) => Task.FromResult<RecordedPositions?>(null)));
                services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
                    _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test")));
            });
        using var client = app.GetTestClient();
        static string Route(Guid id) => $"/api/fund-accounts/{id:D}/statement-tie-out";
        var command = new StatementTieOutCommand(new DateOnly(2026, 11, 30));

        (await client.GetAsync(Route(hidden.AccountId))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(Route(hidden.AccountId), command)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"{Route(account.AccountId)}?date=30-11-2026")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Route(account.AccountId), new StatementTieOutCommand(DateOnly.MaxValue)))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var review = await client.GetFromJsonAsync<JsonElement>($"{Route(account.AccountId)}?date=2026-11-30");
        review.GetProperty("status").GetString().Should().Be("StatementMissing");
        review.GetProperty("canRecord").GetBoolean().Should().BeTrue();
        var recorded = await client.PostAsJsonAsync(Route(account.AccountId), command);
        recorded.StatusCode.Should().Be(HttpStatusCode.OK);
        (await recorded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lastRecorded").GetProperty("recordedBy").GetString()
            .Should().Be("fund-ops-user");
    }

    [Fact]
    public async Task ObservedBalance_IsScopedToTheAccount_AndItsSourceCannotBeTypedByHand()
    {
        var account = BrokerLink("first", "OBS-01");
        var hidden = BrokerLink("first", "OBS-02");
        await using var app = await CreateAppAsync([account, hidden], [(AccessScopeKindDto.Account, account.AccountId)],
            UserPermission.ManageDirectLending | UserPermission.ViewTrades, true, services =>
            {
                RegisterDiscovery(services);
                services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
                    _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test")));
            });
        using var client = app.GetTestClient();
        static string Route(Guid id) => $"/api/fund-accounts/{id:D}/brokerage-sync/observed-balance";
        var accept = new AcceptObservedBalanceRequest("token");

        (await client.GetAsync(Route(hidden.AccountId))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(Route(hidden.AccountId), accept)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Route(account.AccountId))).StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing was observed for this account");
        (await client.PostAsJsonAsync(Route(account.AccountId), accept)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var typed = await client.PostAsJsonAsync($"/api/fund-accounts/{account.AccountId:D}/balance-snapshots",
            new RecordAccountBalanceSnapshotRequest(account.AccountId, new DateOnly(2026, 11, 30), "USD", 1m, " Read-Only:schwab"));
        typed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await typed.Content.ReadAsStringAsync()).Should().Contain("reserved for a reviewed read-only balance");
    }

    private static void RegisterDiscovery(IServiceCollection services, params IBrokerageAccountCatalog[] catalogs)
    {
        services.AddSingleton(new BrokeragePortfolioSyncOptions(
            Path.Combine(Path.GetTempPath(), $"broker-discovery-{Guid.NewGuid():N}"), TimeSpan.FromMinutes(30), "first"));
        foreach (var catalog in catalogs)
            services.AddSingleton(catalog);
        services.AddSingleton<BrokeragePortfolioSyncService>();
    }

    private static CreateAccountRequest BrokerLink(string provider, string code)
        => BuildAccount(Guid.NewGuid(), Guid.NewGuid(), code) with { AccountType = AccountTypeDto.Brokerage, Institution = provider };

    private static IBrokerageAccountCatalog Catalog(string id, IReadOnlyList<BrokerageExternalAccountDto> rows)
    {
        var catalog = Substitute.For<IBrokerageAccountCatalog>();
        catalog.ProviderId.Returns(id);
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(rows));
        return catalog;
    }

    private static BrokerageExternalAccountDto Row(string provider, string account)
        => new(provider, account, account, "ACTIVE", "EUR", new DateTimeOffset(2026, 11, 24, 14, 0, 0, TimeSpan.Zero));

    private static async Task<WebApplication> CreateAppAsync(
        IReadOnlyList<CreateAccountRequest> accounts,
        IReadOnlyCollection<(AccessScopeKindDto Kind, Guid Id)> allowedScopes,
        UserPermission permissions = UserPermission.ManageDirectLending,
        bool includeTenantScope = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var accountService = new InMemoryFundAccountService();
        foreach (var account in accounts)
        {
            await accountService.CreateAccountAsync(account);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(accountService);
        builder.Services.AddSingleton<IAccountManagementService>(accountService);
        builder.Services.AddSingleton<IAccountQueryService>(accountService);
        builder.Services.AddSingleton<IScopedAuthorizationService>(
            new TestScopedAuthorizationService(allowedScopes));

        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "fund-ops-user";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (includeTenantScope)
            {
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-test";
            }

            await next();
        });
        app.MapFundAccountEndpoints(JsonOptions);
        await app.StartAsync();
        return app;
    }

    private static CreateAccountRequest BuildAccount(Guid accountId, Guid fundId, string accountCode)
        => new(
            accountId,
            AccountTypeDto.Custody,
            accountCode,
            $"{accountCode} account",
            "USD",
            DateTimeOffset.UtcNow,
            "test-operator",
            FundId: fundId);

    private sealed class TestScopedAuthorizationService : IScopedAuthorizationService
    {
        private readonly HashSet<(AccessScopeKindDto Kind, Guid Id)> _allowedScopes;

        public TestScopedAuthorizationService(IReadOnlyCollection<(AccessScopeKindDto Kind, Guid Id)> allowedScopes)
        {
            _allowedScopes = allowedScopes.ToHashSet();
        }

        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(
            string actor,
            UserPermission requiredPermission,
            AccessScopeKindDto scopeKind,
            Guid? scopeId,
            UserPermission globalPermissions,
            CancellationToken ct = default)
        {
            var allowed = scopeId.HasValue && _allowedScopes.Contains((scopeKind, scopeId.Value));
            return Task.FromResult(new ScopedAuthorizationDecisionDto(
                allowed,
                actor,
                requiredPermission,
                scopeKind,
                scopeId,
                allowed ? "Test scope grants access." : "Test scope denies access."));
        }
    }
}
