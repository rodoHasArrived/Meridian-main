using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Tenancy;
using NSubstitute;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Tests.Ui;

public sealed class FundAccountEndpointAuthorizationTests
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
        await using var app = await CreateAppAsync(requests, grants, includeTenantScope: true, registry: registry);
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
            includeTenantScope: tenant, registry: TreasuryRegistry(company));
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
        await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance, true, registry);
        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TreasuryEvidence_NeverSamplesOversizedFunds()
    {
        var accounts = Enumerable.Range(1, 501).Select(i => BuildAccount(Guid.NewGuid(), TreasuryFund, $"A{i}")).ToArray();
        await using var app = await CreateAppAsync(accounts, [], UserPermission.AdminMaintenance, true, TreasuryRegistry());
        using var response = await app.GetTestClient().GetAsync(TreasuryRoute);
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task TreasuryEvidence_RequiresSingleBoundProfileAndAccountReadPermission()
    {
        await using var app = await CreateAppAsync([], [], UserPermission.AdminMaintenance, true, TreasuryRegistry());
        using var client = app.GetTestClient();
        (await client.GetAsync(TreasuryRoute + "&fundProfileId=other")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(TreasuryRoute + "-unbound")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetFromJsonAsync<TreasuryEvidenceDto>(TreasuryRoute))!.Currencies.Should().BeEmpty();
        await using var reporting = await CreateAppAsync([], [], UserPermission.ViewReporting, true, TreasuryRegistry());
        (await reporting.GetTestClient().GetAsync(TreasuryRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task<WebApplication> CreateAppAsync(
        IReadOnlyList<CreateAccountRequest> accounts,
        IReadOnlyCollection<(AccessScopeKindDto Kind, Guid Id)> allowedScopes,
        UserPermission permissions = UserPermission.ManageDirectLending,
        bool includeTenantScope = false,
        IFundProfileTenancyRegistry? registry = null)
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
        if (registry is not null)
        {
            builder.Services.AddSingleton(registry);
        }

        builder.Services.AddSingleton(accountService);
        builder.Services.AddSingleton<IAccountManagementService>(accountService);
        builder.Services.AddSingleton<IAccountQueryService>(accountService);
        builder.Services.AddSingleton<IScopedAuthorizationService>(
            new TestScopedAuthorizationService(allowedScopes));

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
