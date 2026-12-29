using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.AssetOperations;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly DateTimeOffset OversightObservedAt = new(2026, 5, 31, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly OversightDate = new(2026, 5, 31);
    private const UserPermission OversightWritePermissions = UserPermission.ManageLedgerReports | UserPermission.ModifySecurityMaster;
    private static readonly JsonSerializerOptions OversightResponseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData(UserPermission.ViewLedgerReports, false, false, false, false)]
    [InlineData(UserPermission.ViewLedgerReports | UserPermission.ViewSecurityMaster, false, true, false, false)]
    [InlineData(OversightWritePermissions, true, true, true, false)]
    [InlineData(UserPermission.AdminMaintenance | UserPermission.ModifySecurityMaster, true, true, true, true)]
    public async Task AccountOversight_ContextUsesSessionPermissionsAndRetainedAccountBook(
        UserPermission permissions, bool canWrite, bool canReadPrices, bool canManagePrices, bool canProvision)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var book = OversightBook(bookId, accountId);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, book));
            services.AddSingleton(OversightOwnership(new("oversight-fund", "tenant-alpha", "company-alpha")));
        }, currentUserPermissions: permissions, currentUserTenantId: "tenant-alpha", currentUserCompanyId: "company-alpha",
            currentUserName: "reviewer-session", mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(OversightBaseRoute(bookId, accountId)
            + "/oversight/context?actor=forged&canWrite=true&canProvision=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var context = await response.Content.ReadFromJsonAsync<AccountOversightContextDto>();
        context.Should().Be(new AccountOversightContextDto(accountId.ToString("D"), bookId.ToString("D"),
            book.BaseCurrency, book.DisplayName, "reviewer-session", canWrite, canReadPrices, canManagePrices, canProvision));
    }

    [Fact]
    public async Task AccountOversight_ClosePriceHistoryUsesExactRouteScopeAndRequiresPriceReadPermission()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var retained = new SecurityClosePriceSetDto(new SecurityClosePriceSnapshotDto(Guid.NewGuid(),
            accountId.ToString("D"), bookId.ToString("D"), OversightDate, 1, null, null,
            OversightObservedAt, OversightObservedAt, 2m, "preparer", OversightObservedAt, [], []), null);
        pricing.GetClosePriceSetsAsync(accountId.ToString("D"), bookId.ToString("D"),
            OversightDate, Arg.Any<CancellationToken>()).Returns([retained]);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(pricing);
        }, currentUserPermissions: UserPermission.ViewLedgerReports | UserPermission.ViewSecurityMaster, mapLedgerApi: true);
        var client = app.GetTestClient();
        var route = OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31";

        using var response = await client.GetAsync(route + "?accountId=foreign&bookId=foreign");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var results = await response.Content.ReadFromJsonAsync<SecurityClosePriceSetDto[]>();
        results.Should().ContainSingle().Which.Snapshot.SnapshotId.Should().Be(retained.Snapshot.SnapshotId);
        var deniedBooks = Substitute.For<ILedgerBookService>();
        await using var readOnlyApp = await CreateAppAsync(services =>
        {
            services.AddSingleton(deniedBooks);
            services.AddSingleton(pricing);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        using var denied = await readOnlyApp.GetTestClient().GetAsync(route);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        deniedBooks.ReceivedCalls().Should().BeEmpty();
        _ = pricing.Received(1).GetClosePriceSetsAsync(accountId.ToString("D"), bookId.ToString("D"),
            OversightDate, Arg.Any<CancellationToken>());
        pricing.ReceivedCalls().Should().HaveCount(1, "no calls beyond those verified above are expected");
    }

    [Fact]
    public async Task AccountOversight_DecimalTextInputAndResponsePreserveEveryDigitWithoutChangingDomainEvidence()
    {
        const string exact = "999999999999999999.123456789";
        const decimal amount = 999999999999999999.123456789m;
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var securityId = Guid.NewGuid();
        var manual = new SecurityClosePriceOverrideDto(amount, SecurityPriceUnit.CurrencyPerUnit, "Exact source quote", "dealer/row-1");
        var retained = new SecurityClosePriceSetDto(new SecurityClosePriceSnapshotDto(Guid.NewGuid(),
            accountId.ToString("D"), bookId.ToString("D"), OversightDate, 1, null, null,
            OversightObservedAt, OversightObservedAt, amount, "preparer-session", OversightObservedAt,
            [new(securityId, null, [new("dealer", amount, OversightObservedAt, SecurityPriceUnit.CurrencyPerUnit)],
                manual, amount, SecurityPriceUnit.CurrencyPerUnit)], []), null);
        var digest = SecurityClosePriceEvidence.Digest(retained.Snapshot);
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        pricing.CreateClosePriceSetAsync(Arg.Any<CreateSecurityClosePriceSetRequest>(), Arg.Any<CancellationToken>())
            .Returns(retained);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(pricing);
        }, currentUserPermissions: OversightWritePermissions, currentUserName: "preparer-session", mapLedgerApi: true);

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31", new
            {
                accountId = accountId.ToString("D"),
                bookId = bookId.ToString("D"),
                valuationDate = "2026-05-31",
                evaluatedAsOf = OversightObservedAt,
                maxSourceDispersionPercent = exact,
                createdBy = "forged",
                securities = new[] { new { securityId, @override = new { price = exact, unit = "CurrencyPerUnit",
                    rationale = "Exact source quote", evidenceReference = "dealer/row-1" } } }
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var snapshot = json.RootElement.GetProperty("snapshot");
        snapshot.GetProperty("version").GetInt32().Should().Be(1);
        snapshot.GetProperty("maxSourceDispersionPercent").GetString().Should().Be(exact);
        var line = snapshot.GetProperty("lines")[0];
        line.GetProperty("closePrice").GetString().Should().Be(exact);
        line.GetProperty("observations")[0].GetProperty("price").GetString().Should().Be(exact);
        line.GetProperty("override").GetProperty("price").GetString().Should().Be(exact);
        _ = pricing.Received(1).CreateClosePriceSetAsync(Arg.Is<CreateSecurityClosePriceSetRequest>(request =>
            request.MaxSourceDispersionPercent == amount && request.Securities[0].Override!.Price == amount
            && request.CreatedBy == "preparer-session"), Arg.Any<CancellationToken>());
        SecurityClosePriceEvidence.Digest(retained.Snapshot).Should().Be(digest);
    }

    [Theory]
    [InlineData("missing-book")]
    [InlineData("foreign-book")]
    [InlineData("foreign-account")]
    [InlineData("fund-node")]
    [InlineData("empty-account")]
    public async Task AccountOversight_ReadsRejectNonMatchingAccountBookBeforeEvidenceAccess(string mismatch)
    {
        var bookId = Guid.NewGuid();
        var accountId = mismatch == "empty-account" ? Guid.Empty : Guid.NewGuid();
        LedgerBookDto? book = OversightBook(bookId, accountId);
        book = mismatch switch
        {
            "missing-book" => null,
            "foreign-book" => book with { LedgerBookId = Guid.NewGuid() },
            "foreign-account" => book with { FundStructureNodeId = Guid.NewGuid() },
            "fund-node" => book with { FundStructureNodeKind = FundStructureNodeKindDto.Fund },
            _ => book
        };
        var books = OversightBooks(bookId, book);
        var ownership = Substitute.For<IFundProfileTenancyRegistry>();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        using var cash = new OversightCashFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(ownership);
            services.AddSingleton(pricing);
            services.AddSingleton(forecasts);
            services.AddSingleton(cash.Service);
        }, currentUserPermissions: OversightWritePermissions, mapLedgerApi: true);

        foreach (var route in OversightReadRoutes(bookId, accountId))
        {
            using var response = await app.GetTestClient().GetAsync(route);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        ownership.ReceivedCalls().Should().BeEmpty();
        pricing.ReceivedCalls().Should().BeEmpty();
        forecasts.ReceivedCalls().Should().BeEmpty();
        Directory.Exists(cash.Root).Should().BeFalse("scope rejection must precede cash-store access");
    }

    [Theory]
    [InlineData("unowned")]
    [InlineData("foreign-tenant")]
    [InlineData("foreign-company")]
    [InlineData("missing-company")]
    public async Task AccountOversight_ReadsRequireRetainedTenantAndCompanyOwnership(string mismatch)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var books = OversightBooks(bookId, OversightBook(bookId, accountId));
        FundProfileOwnership? owner = mismatch switch
        {
            "unowned" => null,
            "foreign-tenant" => new("oversight-fund", "tenant-other", "company-alpha"),
            "foreign-company" => new("oversight-fund", "tenant-alpha", "company-other"),
            _ => new("oversight-fund", "tenant-alpha", null)
        };
        var ownership = OversightOwnership(owner);
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        using var cash = new OversightCashFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(ownership);
            services.AddSingleton(pricing);
            services.AddSingleton(forecasts);
            services.AddSingleton(cash.Service);
        }, currentUserPermissions: OversightWritePermissions, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);

        foreach (var route in OversightReadRoutes(bookId, accountId))
        {
            using var response = await app.GetTestClient().GetAsync(route);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        _ = ownership.Received(6).ResolveAsync("oversight-fund", Arg.Any<CancellationToken>());
        ownership.ReceivedCalls().Should().HaveCount(6, "no calls beyond those verified above are expected");
        pricing.ReceivedCalls().Should().BeEmpty();
        forecasts.ReceivedCalls().Should().BeEmpty();
        Directory.Exists(cash.Root).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, null, "ops-user", HttpStatusCode.Forbidden)]
    [InlineData(null, "tenant-alpha", "ops-user", HttpStatusCode.Forbidden)]
    [InlineData("company-alpha", "tenant-alpha", "", HttpStatusCode.Unauthorized)]
    public async Task AccountOversight_MissingSessionScopeDeniesBeforeBookLookup(
        string? companyId, string? tenantId, string actor, HttpStatusCode expectedStatus)
    {
        var books = Substitute.For<ILedgerBookService>();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(forecasts);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, currentUserCompanyId: companyId,
            currentUserTenantId: tenantId, currentUserName: actor, mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(OversightBaseRoute(Guid.NewGuid(), Guid.NewGuid()) + "/cash-forecasts");

        response.StatusCode.Should().Be(expectedStatus);
        books.ReceivedCalls().Should().BeEmpty();
        forecasts.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AccountOversight_ReadOnlyLedgerPermissionCannotMutateAnyEvidenceLane()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var books = Substitute.For<ILedgerBookService>();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        using var cash = new OversightCashFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(pricing);
            services.AddSingleton(forecasts);
            services.AddSingleton(cash.Service);
        }, currentUserPermissions: UserPermission.ViewLedgerReports | UserPermission.ModifySecurityMaster, mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId);
        var scope = new AccountCashReconciliationScope("tenant-test", "tenant-test", accountId.ToString("D"), bookId);
        var snapshotId = Guid.NewGuid();
        var requests = new (string Route, object Body)[]
        {
            (route + "/cash-reconciliation/runs", OversightCashRequest(scope)),
            (route + "/cash-reconciliation/cases/case-one/assignments", new AssignAccountCashCaseRequest(1, "owner", "Reviewed")),
            (route + "/close-price-sets/2026-05-31", OversightCreatePriceRequest(bookId, accountId)),
            ($"{route}/close-price-sets/2026-05-31/{snapshotId:D}/approval", new ApproveSecurityClosePriceSetRequest(
                accountId.ToString("D"), bookId.ToString("D"), OversightDate, snapshotId, "forged-reviewer", "Reviewed")),
            (route + "/cash-forecasts", OversightForecastRequest(bookId, accountId))
        };

        foreach (var request in requests)
        {
            using var response = await app.GetTestClient().PostAsJsonAsync(request.Route, request.Body);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        books.ReceivedCalls().Should().BeEmpty();
        pricing.ReceivedCalls().Should().BeEmpty();
        forecasts.ReceivedCalls().Should().BeEmpty();
        Directory.Exists(cash.Root).Should().BeFalse();
    }

    [Fact]
    public async Task AccountOversight_ProvisionRequiresAdminBeforeBookLookup()
    {
        var books = Substitute.For<ILedgerBookService>();
        using var cash = new OversightCashFixture();
        var forecastStore = new FileAccountCashForecastStore(cash.Root);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(cash.Store);
            services.AddSingleton<IAccountCashForecastStore>(forecastStore);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);

        using var response = await app.GetTestClient().PostAsync(
            OversightBaseRoute(Guid.NewGuid(), Guid.NewGuid()) + "/oversight/provision", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        books.ReceivedCalls().Should().BeEmpty();
        Directory.Exists(cash.Root).Should().BeFalse();
    }

    [Fact]
    public async Task AccountOversight_AdminProvisionRequiresExactAccountAndInitializesBothStores()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        using var cash = new OversightCashFixture();
        var forecastStore = new FileAccountCashForecastStore(cash.Root);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(cash.Store);
            services.AddSingleton<IAccountCashForecastStore>(forecastStore);
        }, currentUserPermissions: UserPermission.AdminMaintenance, mapLedgerApi: true);

        using var foreign = await app.GetTestClient().PostAsync(
            OversightBaseRoute(bookId, Guid.NewGuid()) + "/oversight/provision", null);
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Directory.Exists(cash.Root).Should().BeFalse();
        using var provisioned = await app.GetTestClient().PostAsync(OversightBaseRoute(bookId, accountId) + "/oversight/provision", null);

        provisioned.StatusCode.Should().Be(HttpStatusCode.OK);
        (await cash.Service.GetCasesAsync(new("tenant-test", "tenant-test", accountId.ToString("D"), bookId))).Should().BeEmpty();
        (await forecastStore.GetHistoryAsync(new("tenant-test", "tenant-test", accountId.ToString("D"), bookId.ToString("D"), "USD"))).Should().BeEmpty();
        File.Exists(Path.Combine(cash.Root, "reconciliation", "account-cash-continuity", "initialized")).Should().BeTrue();
        File.Exists(Path.Combine(cash.Root, "asset-operations", "account-cash-forecasts", "initialized")).Should().BeTrue();
    }

    [Theory]
    [InlineData("cash", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("cash", true, HttpStatusCode.ServiceUnavailable)]
    [InlineData("forecast", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("forecast", true, HttpStatusCode.ServiceUnavailable)]
    public async Task AccountOversight_ProvisionNeverResetsMissingOrCorruptInitializedState(
        string storeKind, bool missing, HttpStatusCode expectedStatus)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        using var cash = new OversightCashFixture();
        var forecastStore = new FileAccountCashForecastStore(cash.Root);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(cash.Store);
            services.AddSingleton<IAccountCashForecastStore>(forecastStore);
        }, currentUserPermissions: UserPermission.AdminMaintenance, mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + "/oversight/provision";
        using var initial = await app.GetTestClient().PostAsync(route, null);
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        var cashDirectory = Path.Combine(cash.Root, "reconciliation", "account-cash-continuity");
        var forecastDirectory = Path.Combine(cash.Root, "asset-operations", "account-cash-forecasts");
        // Provisioning registers no scopes yet, so the scope index is the only retained state file.
        var invalidStatePath = Path.Combine(storeKind == "cash" ? cashDirectory : forecastDirectory, "scope-index.json");
        var unaffectedStatePath = Path.Combine(storeKind == "cash" ? forecastDirectory : cashDirectory, "scope-index.json");
        var retainedUnaffectedState = await File.ReadAllBytesAsync(unaffectedStatePath);
        var markerPath = Path.Combine(storeKind == "cash" ? cashDirectory : forecastDirectory, "initialized");
        var retainedMarker = await File.ReadAllBytesAsync(markerPath);
        if (missing)
            File.Delete(invalidStatePath);
        else
            await File.WriteAllTextAsync(invalidStatePath, "{}");

        using var retry = await app.GetTestClient().PostAsync(route, null);

        retry.StatusCode.Should().Be(expectedStatus);
        if (missing)
            File.Exists(invalidStatePath).Should().BeFalse("provisioning must not replace missing initialized history");
        else
            (await File.ReadAllTextAsync(invalidStatePath)).Should().Be("{}", "provisioning must not reset invalid retained bytes");
        (await File.ReadAllBytesAsync(markerPath)).Should().Equal(retainedMarker);
        (await File.ReadAllBytesAsync(unaffectedStatePath)).Should().Equal(retainedUnaffectedState);
    }

    [Fact]
    public async Task AccountOversight_FutureForecastRecordingTimeRejectsBeforeEvidenceOrForecastCalls()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(forecasts);
            services.AddSingleton(evidence);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);
        var request = OversightForecastRequest(bookId, accountId) with { RecordedAtUtc = DateTimeOffset.UtcNow.AddDays(1) };

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts", request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        forecasts.ReceivedCalls().Should().BeEmpty();
        evidence.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("flow")]
    [InlineData("fx")]
    public async Task AccountOversight_NullForecastEntriesRejectBeforeEvidenceOrForecastCalls(string collection)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var forecasts = Substitute.For<IAccountCashForecastService>();
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(forecasts);
            services.AddSingleton(evidence);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);
        var request = OversightForecastRequest(bookId, accountId);
        request = collection == "flow" ? request with { Flows = [null!] }
            : request with { FxConversions = [null!] };

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts", request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("cannot contain null entries");
        forecasts.ReceivedCalls().Should().BeEmpty();
        evidence.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("account")]
    [InlineData("book")]
    [InlineData("date")]
    public async Task AccountOversight_ClosePricePayloadCannotChangeRouteScope(string mismatch)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(pricing);
        }, currentUserPermissions: OversightWritePermissions, mapLedgerApi: true);
        var create = OversightCreatePriceRequest(bookId, accountId);
        create = mismatch switch
        {
            "account" => create with { AccountId = Guid.NewGuid().ToString("D") },
            "book" => create with { BookId = Guid.NewGuid().ToString("D") },
            _ => create with { ValuationDate = OversightDate.AddDays(1) }
        };
        var snapshotId = Guid.NewGuid();
        var approval = new ApproveSecurityClosePriceSetRequest(create.AccountId, create.BookId,
            create.ValuationDate, snapshotId, "forged-reviewer", "Reviewed");
        var route = OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31";

        using var createResponse = await app.GetTestClient().PostAsJsonAsync(route, create);
        using var approvalResponse = await app.GetTestClient().PostAsJsonAsync($"{route}/{snapshotId:D}/approval", approval);

        createResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        approvalResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        pricing.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AccountOversight_ClosePriceApprovalCannotReplaceRouteSnapshot()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(pricing);
        }, currentUserPermissions: OversightWritePermissions, mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + $"/close-price-sets/2026-05-31/{Guid.NewGuid():D}/approval";
        var request = new ApproveSecurityClosePriceSetRequest(accountId.ToString("D"), bookId.ToString("D"),
            OversightDate, Guid.NewGuid(), "forged-reviewer", "Reviewed");

        using var response = await app.GetTestClient().PostAsJsonAsync(route, request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        pricing.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("account")]
    [InlineData("book")]
    public async Task AccountOversight_CashPayloadCannotChangeRouteAccountBook(string mismatch)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        using var cash = new OversightCashFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(cash.Service);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);
        var scope = new AccountCashReconciliationScope("tenant-test", "tenant-test", accountId.ToString("D"), bookId);
        scope = mismatch == "account" ? scope with { AccountId = Guid.NewGuid().ToString("D") }
            : scope with { LedgerBookId = Guid.NewGuid() };

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/cash-reconciliation/runs", OversightCashRequest(scope));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Directory.Exists(cash.Root).Should().BeFalse();
    }

    [Fact]
    public async Task AccountOversight_ClosePriceActorsComeFromAuthenticatedSession()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var snapshotId = Guid.NewGuid();
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var retained = new SecurityClosePriceSetDto(new SecurityClosePriceSnapshotDto(snapshotId,
            accountId.ToString("D"), bookId.ToString("D"), OversightDate, 1, null, null,
            OversightObservedAt, OversightObservedAt, 2m, "preparer-session", OversightObservedAt, [], []), null);
        pricing.CreateClosePriceSetAsync(Arg.Any<CreateSecurityClosePriceSetRequest>(), Arg.Any<CancellationToken>())
            .Returns(retained);
        pricing.ApproveClosePriceSetAsync(Arg.Any<ApproveSecurityClosePriceSetRequest>(), Arg.Any<CancellationToken>())
            .Returns(retained);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(pricing);
        }, currentUserPermissions: OversightWritePermissions, currentUserName: "preparer-session", mapLedgerApi: true);
        var client = app.GetTestClient();
        var route = OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31";

        using var created = await client.PostAsJsonAsync(route, OversightCreatePriceRequest(bookId, accountId));
        client.DefaultRequestHeaders.Add("X-Meridian-Test-User", "reviewer-session");
        using var approved = await client.PostAsJsonAsync($"{route}/{snapshotId:D}/approval",
            new ApproveSecurityClosePriceSetRequest(accountId.ToString("D"), bookId.ToString("D"), OversightDate,
                snapshotId, "forged-reviewer", "Independent review"));

        created.StatusCode.Should().Be(HttpStatusCode.OK);
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = pricing.Received(1).CreateClosePriceSetAsync(Arg.Is<CreateSecurityClosePriceSetRequest>(request =>
            request.CreatedBy == "preparer-session" && request.AccountId == accountId.ToString("D") && request.BookId == bookId.ToString("D")),
            Arg.Any<CancellationToken>());
        _ = pricing.Received(1).ApproveClosePriceSetAsync(Arg.Is<ApproveSecurityClosePriceSetRequest>(request =>
            request.Reviewer == "reviewer-session" && request.SnapshotId == snapshotId), Arg.Any<CancellationToken>());
        pricing.ReceivedCalls().Should().HaveCount(1 + 1, "no calls beyond those verified above are expected");
    }

    [Fact]
    public async Task AccountOversight_ReceiptStressReadsRetainedCashWithoutPosting()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var request = OversightForecastRequest(bookId, accountId);
        var scope = request.Scope;
        var hash = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8("synthetic");
        var observation = new AccountCashProvenanceDto("Bank", "row", hash, AccountCashEvidenceRole.Observation,
            new("id", "https://example.test/row", hash, "Bank", "row", "Accepted", "reviewer",
                OversightObservedAt.AddHours(-2), OversightDate, 1, OversightObservedAt.AddHours(-1),
                "retainer", "AccountCash", scope.AccountId));
        var baseline = AccountCashForecastEngine.Build(request with
        {
            CalculationVersion = AccountCashForecastEngine.NativeEngineVersion,
            OpeningCash = new(scope.AccountId, scope.BookId, OversightDate, 100m, "USD", true, observation),
            Flows = [new("due", "v1", scope.AccountId, scope.BookId, AccountCashFlowStatus.Expected,
                "Coupon", 120.05m, "USD", OversightDate, OversightDate, OversightDate,
                observation with { Role = AccountCashEvidenceRole.Projection })]
        });
        using var cash = new OversightCashFixture();
        var store = new FileAccountCashForecastStore(cash.Root);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        await service.CaptureAsync(baseline.Inputs);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton<IAccountCashForecastService>(service);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + "/cash-forecasts/" + baseline.SnapshotId + "/receipt-stress";
        using var response = await app.GetTestClient().GetAsync(route + "?tenantId=forged");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = await response.Content.ReadFromJsonAsync<ReceiptStressDto>(OversightResponseJsonOptions);
        report!.Scope.Should().Be(scope);
        report.Currencies.Single().Receipts.Single().Amount.Should().Be(120.05m);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"amount\":\"120.05\"");
        (await service.GetHistoryAsync(scope)).Should().ContainSingle();
    }

    [Fact]
    public async Task AccountOversight_ArrangementOverlayUsesTheScopedForecastAndRefusesUnknownTerms()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var request = OversightForecastRequest(bookId, accountId);
        var scope = request.Scope;
        var hash = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8("synthetic");
        var observation = new AccountCashProvenanceDto("Bank", "row", hash, AccountCashEvidenceRole.Observation,
            new("id", "https://example.test/row", hash, "Bank", "row", "Accepted", "reviewer",
                OversightObservedAt.AddHours(-2), OversightDate, 1, OversightObservedAt.AddHours(-1),
                "retainer", "AccountCash", scope.AccountId));
        var baseline = AccountCashForecastEngine.Build(request with
        {
            CalculationVersion = AccountCashForecastEngine.NativeEngineVersion,
            OpeningCash = new(scope.AccountId, scope.BookId, OversightDate, 1000m, "USD", true, observation),
            Flows = []
        });
        var forecasts = Substitute.For<IAccountCashForecastService>();
        forecasts.GetAsync(scope, baseline.SnapshotId, Arg.Any<CancellationToken>()).Returns(baseline);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(forecasts);
            services.AddSingleton<Meridian.Application.SecurityMaster.CashFlow.IFinancialArrangementWorkbenchService>(
                new Meridian.Application.SecurityMaster.CashFlow.FinancialArrangementWorkbenchService());
        }, currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        var client = app.GetTestClient();
        var repaid = baseline.Inputs.PeriodEnd;
        // 1,000 borrowed for a year at 6% is repaid with 1,060 against 1,000 of cash.
        var terms = $$"""{"templateId":"fixed-rate-bullet","name":"Loan","currency":"USD","startDate":"{{repaid.AddYears(-1):yyyy-MM-dd}}","maturityDate":"{{repaid:yyyy-MM-dd}}","principal":"1000","paymentMonths":12,"dayCount":"Thirty360","rateUnit":"Percent","fixedRate":"6","repayment":{"kind":"Bullet"},"perspective":"Borrower"}""";
        async Task<HttpResponseMessage> Post(Guid account, string definition) => await client.PostAsync(OversightBaseRoute(bookId, account) + $"/cash-forecasts/{baseline.SnapshotId}/arrangement-overlay",
            new StringContent($$"""[{"definition":{{definition}}}]""", System.Text.Encoding.UTF8, "application/json"));

        using var response = await Post(accountId, terms);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().Contain("\"minimumCash\":\"-60\"").And.Contain("\"changesForecast\":false");
        using var unknown = await Post(accountId, terms.Replace("\"name\"", "\"rateRevision\":[],\"name\"", StringComparison.Ordinal));
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // A ledger reader without curve access cannot read forward rates back through projected interest.
        using var pinned = await client.PostAsync(OversightBaseRoute(bookId, accountId) + $"/cash-forecasts/{baseline.SnapshotId}/arrangement-overlay", new StringContent(
            $$"""[{"definition":{{terms}},"curvePins":[{"benchmarkKey":"X","curveId":"{{Guid.NewGuid()}}","curveVersionId":"{{Guid.NewGuid()}}"}]}]""", System.Text.Encoding.UTF8, "application/json"));
        pinned.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var foreign = await Post(Guid.NewGuid(), terms);
        foreign.IsSuccessStatusCode.Should().BeFalse();
        await forecasts.DidNotReceive().CaptureAsync(Arg.Any<AccountCashForecastRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AccountOversight_PreviewUsesOnlyScopedRetainedInputs()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var request = OversightForecastRequest(bookId, accountId);
        var scope = request.Scope;
        var hash = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8("synthetic");
        var observation = new AccountCashProvenanceDto("Bank", "row", hash, AccountCashEvidenceRole.Observation,
            new("id", "https://example.test/row", hash, "Bank", "row", "Accepted", "reviewer",
                OversightObservedAt.AddHours(-2), OversightDate, 1, OversightObservedAt.AddHours(-1),
                "retainer", "AccountCash", scope.AccountId));
        var baseline = AccountCashForecastEngine.Build(request with
        {
            CalculationVersion = AccountCashForecastEngine.NativeEngineVersion,
            OpeningCash = new(scope.AccountId, scope.BookId, OversightDate, 100m, "USD", true, observation),
            Flows = [new("due", "v1", scope.AccountId, scope.BookId, AccountCashFlowStatus.Expected,
                "Coupon", -120m, "USD", OversightDate, OversightDate, OversightDate.AddDays(-1),
                observation with { Role = AccountCashEvidenceRole.Projection })]
        });
        var forecasts = Substitute.For<IAccountCashForecastService>();
        forecasts.GetAsync(scope, baseline.SnapshotId, Arg.Any<CancellationToken>()).Returns(baseline);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(forecasts);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + "/cash-forecasts/" + baseline.SnapshotId + "?tenantId=forged";
        using var invalid = await app.GetTestClient().PostAsJsonAsync(route, new { });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        forecasts.ReceivedCalls().Should().BeEmpty();

        using var response = await app.GetTestClient().PostAsJsonAsync(route,
            new[] { new AccountCashTimingDto("due", OversightDate) });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<AccountFundingPreviewDto>(OversightResponseJsonOptions);
        preview!.SnapshotId.Should().Be(baseline.SnapshotId);
        preview.CurrencyLadders.Single().Liquidity!.AdditionalFundingRequired.Should().Be(20m);
        forecasts.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task AccountOversight_ImpactReadsOnlyOwnedHistoryAndPeriods()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var scope = new AccountCashForecastScopeDto("tenant-alpha", "company-alpha", accountId.ToString("D"), bookId.ToString("D"), "USD");
        var evidence = new RetainedEvidenceIdentityDto("id", "vault://source", new string('a', 64), "servicer", "factor",
            "Accepted", "reviewer", OversightObservedAt, OversightDate, 1, OversightObservedAt, "ops", "account", scope.AccountId);
        var flow = new AccountCashFlowDto("pool", "v1", scope.AccountId, scope.BookId, AccountCashFlowStatus.Expected,
            "FactorPaydown", 100m, "USD", OversightDate, OversightDate, OversightDate,
            new("servicer", "factor", evidence.ContentHashSha256, AccountCashEvidenceRole.Projection, evidence),
            Guid.NewGuid(), Guid.NewGuid(), "engine", FactorReceipt: new(Guid.NewGuid(), 1, 1000m, .8m, .7m, 700m, OversightObservedAt));
        var snapshot = Meridian.Instruments.AssetOperations.AccountCashForecastEngine.Build(
            OversightForecastRequest(bookId, accountId) with { Scope = scope, Flows = [flow] });
        var forecasts = Substitute.For<IAccountCashForecastService>();
        forecasts.GetHistoryAsync(scope, Arg.Any<CancellationToken>()).Returns(new[] { snapshot });
        var books = OversightBooks(bookId, OversightBook(bookId, accountId) with { BaseCurrency = "USD" });
        books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: bookId), Arg.Any<CancellationToken>())
            .Returns(new[] { new LedgerPeriodDto(Guid.NewGuid(), bookId, 2026, 1, "Period one", OversightDate,
                OversightDate, LedgerPeriodStatusDto.Open, OversightObservedAt, null, 1) });
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(books);
            services.AddSingleton(OversightOwnership(new("oversight-fund", "tenant-alpha", "company-alpha")));
            services.AddSingleton(forecasts);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + $"/cash-forecasts/{snapshot.SnapshotId}/impact?versionId=v1&tenantId=forged";
        using var response = await app.GetTestClient().GetAsync(route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Server-Timing").Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("firstAffectedPeriod").GetProperty("label").GetString().Should().Be("Period one");
        result.GetProperty("confirmed")[0].GetProperty("expectation").GetProperty("factorReceipt")
            .GetProperty("currentFace").GetString().Should().Be("700");
        result.GetProperty("canPost").GetBoolean().Should().BeFalse();
        _ = forecasts.Received(1).GetHistoryAsync(scope, Arg.Any<CancellationToken>());
        forecasts.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task AccountOversight_ForecastHistoryUsesServerTenantCompanyAndBookCurrency()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var expectedScope = new AccountCashForecastScopeDto("tenant-alpha", "company-alpha", accountId.ToString("D"), bookId.ToString("D"), "EUR");
        var forecasts = Substitute.For<IAccountCashForecastService>();
        forecasts.GetHistoryAsync(expectedScope, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<AccountCashForecastSnapshotDto>());
        forecasts.GetAsync(expectedScope, "retained-snapshot", Arg.Any<CancellationToken>())
            .Returns((AccountCashForecastSnapshotDto?)null);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId) with { BaseCurrency = "EUR" }));
            services.AddSingleton(OversightOwnership(new("oversight-fund", "tenant-alpha", "company-alpha")));
            services.AddSingleton(forecasts);
        }, currentUserPermissions: UserPermission.ViewLedgerReports, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);
        var route = OversightBaseRoute(bookId, accountId) + "/cash-forecasts";
        const string forgedQuery = "?tenantId=forged&companyId=forged&baseCurrency=USD";

        using var listed = await app.GetTestClient().GetAsync(route + forgedQuery);
        using var retrieved = await app.GetTestClient().GetAsync(route + "/retained-snapshot" + forgedQuery);

        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        retrieved.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = forecasts.Received(1).GetHistoryAsync(expectedScope, Arg.Any<CancellationToken>());
        _ = forecasts.Received(1).GetAsync(expectedScope, "retained-snapshot", Arg.Any<CancellationToken>());
        forecasts.ReceivedCalls().Should().HaveCount(1 + 1, "no calls beyond those verified above are expected");
    }

    [Fact]
    public async Task AccountOversight_CashRunAndAssignmentRetainServerScopeAndActor()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var scope = new AccountCashReconciliationScope("tenant-alpha", "company-alpha", accountId.ToString("D"), bookId);
        using var cash = new OversightCashFixture();
        await cash.Store.InitializeAsync();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton(OversightOwnership(new("oversight-fund", "tenant-alpha", "company-alpha")));
            services.AddSingleton(cash.Service);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", currentUserName: "authenticated-assigner", mapLedgerApi: true);
        var request = OversightCashRequest(scope with { TenantId = "forged-tenant", CompanyId = "forged-company" });
        var route = OversightBaseRoute(bookId, accountId) + "/cash-reconciliation";

        // Match the host's Web request options, including numeric unannotated source enums.
        using var runResponse = await app.GetTestClient().PostAsJsonAsync(route + "/runs", request);
        runResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var retainedRun = await runResponse.Content.ReadFromJsonAsync<AccountCashReconciliationRun>(OversightResponseJsonOptions);
        retainedRun!.Input.Scope.Should().Be(scope);
        var retainedCase = (await cash.Service.GetCasesAsync(scope)).Should().ContainSingle().Subject;
        using var assignmentResponse = await app.GetTestClient().PostAsJsonAsync($"{route}/cases/{retainedCase.CaseId}/assignments",
            new AssignAccountCashCaseRequest(retainedCase.Version, "new-owner", "Investigated source discrepancy"));

        assignmentResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var assigned = await assignmentResponse.Content.ReadFromJsonAsync<AccountCashReconciliationCase>(OversightResponseJsonOptions);
        assigned!.Scope.Should().Be(scope);
        assigned.Owner.Should().Be("new-owner");
        assigned.Assignments.Should().ContainSingle().Which.Actor.Should().Be("authenticated-assigner");
        (await cash.Service.GetCasesAsync(request.Scope)).Should().BeEmpty();
    }

    [Fact]
    public async Task AccountOversight_UnconfiguredSecurityMasterReportsClosePricesUnavailableInsteadOfEmptyHistory()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton<ISecurityMasterPricingService>(new Meridian.Application.SecurityMaster.NullSecurityMasterPricingService());
        }, currentUserPermissions: OversightWritePermissions, currentUserName: "preparer-session", mapLedgerApi: true);
        var client = app.GetTestClient();
        var route = OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31";

        using var history = await client.GetAsync(route);
        using var single = await client.GetAsync($"{route}/{Guid.NewGuid():D}");
        using var created = await client.PostAsJsonAsync(route, OversightCreatePriceRequest(bookId, accountId));

        history.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        single.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        created.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await history.Content.ReadAsStringAsync()).Should().Contain("not configured");
    }

    [Fact]
    public async Task AccountOversight_NonUtcForecastRecordingTimeIsRejectedAsValidationBeforeRetention()
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        using var cash = new OversightCashFixture();
        var store = new FileAccountCashForecastStore(cash.Root);
        await store.InitializeAsync();
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton<IAccountCashForecastService>(new Meridian.Instruments.AssetOperations.AccountCashForecastService(store));
            services.AddSingleton(evidence);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);
        var request = OversightForecastRequest(bookId, accountId) with { RecordedAtUtc = OversightObservedAt.ToOffset(TimeSpan.FromHours(2)) };

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts", request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("UTC");
        (await store.GetHistoryAsync(request.Scope)).Should().BeEmpty();
        evidence.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public async Task AccountOversight_NonUtcOrMissingForecastRecordingTimeWithEvidenceIsRejectedBeforeEvidenceVerification(int? offsetHours)
    {
        var bookId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        using var cash = new OversightCashFixture();
        var store = new FileAccountCashForecastStore(cash.Root);
        await store.InitializeAsync();
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(OversightBooks(bookId, OversightBook(bookId, accountId)));
            services.AddSingleton<IAccountCashForecastService>(new Meridian.Instruments.AssetOperations.AccountCashForecastService(store));
            services.AddSingleton(evidence);
        }, currentUserPermissions: UserPermission.ManageLedgerReports, mapLedgerApi: true);
        var reviewed = OversightObservedAt.AddHours(-1);
        var provenance = new AccountCashProvenanceDto("bank", "coupon-1.actual.v1", new string('a', 64), AccountCashEvidenceRole.Observation,
            new RetainedEvidenceIdentityDto("doc-1", EvidenceVaultReference.CanonicalPrefix + Guid.NewGuid().ToString("D"), new string('a', 64),
                "bank", "coupon-1.actual.v1", "Accepted", "reviewer", reviewed, OversightDate, 1, reviewed, "reviewer", "account", accountId.ToString("D")));
        var flow = new AccountCashFlowDto("coupon-1", "coupon-1.actual.v1", accountId.ToString("D"), bookId.ToString("D"), AccountCashFlowStatus.Actual,
            "Coupon", 10m, "USD", OversightDate, OversightDate, OversightDate, provenance);
        var request = OversightForecastRequest(bookId, accountId) with
        {
            Flows = [flow],
            RecordedAtUtc = offsetHours is { } hours ? OversightObservedAt.ToOffset(TimeSpan.FromHours(hours)) : default
        };

        using var response = await app.GetTestClient().PostAsJsonAsync(
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts", request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("UTC");
        (await store.GetHistoryAsync(request.Scope)).Should().BeEmpty();
        evidence.ReceivedCalls().Should().BeEmpty();
    }

    private static LedgerBookDto OversightBook(Guid bookId, Guid accountId)
        => new(bookId, "oversight-fund", accountId, FundStructureNodeKindDto.Account, "Account book", "USD", OversightObservedAt, OversightObservedAt);

    private static ILedgerBookService OversightBooks(Guid bookId, LedgerBookDto? book)
    {
        var service = Substitute.For<ILedgerBookService>();
        service.GetBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(book);
        service.GetBookAsOfAsync(bookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(book);
        return service;
    }

    private static IFundProfileTenancyRegistry OversightOwnership(FundProfileOwnership? owner)
    {
        var service = Substitute.For<IFundProfileTenancyRegistry>();
        service.ResolveAsync("oversight-fund", Arg.Any<CancellationToken>()).Returns(owner);
        return service;
    }

    private static string OversightBaseRoute(Guid bookId, Guid accountId) => $"/api/ledger/books/{bookId:D}/accounts/{accountId:D}";

    private static string[] OversightReadRoutes(Guid bookId, Guid accountId)
        => [OversightBaseRoute(bookId, accountId) + "/cash-reconciliation/cases",
            OversightBaseRoute(bookId, accountId) + "/oversight/context",
            OversightBaseRoute(bookId, accountId) + "/close-price-sets/2026-05-31",
            OversightBaseRoute(bookId, accountId) + $"/close-price-sets/2026-05-31/{Guid.NewGuid():D}",
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts",
            OversightBaseRoute(bookId, accountId) + "/cash-forecasts/test/receipt-stress"];

    private static CreateSecurityClosePriceSetRequest OversightCreatePriceRequest(Guid bookId, Guid accountId)
        => new(accountId.ToString("D"), bookId.ToString("D"), OversightDate, OversightObservedAt,
            [new(Guid.NewGuid())], 2m, "forged-preparer");

    private static AccountCashForecastRequestDto OversightForecastRequest(Guid bookId, Guid accountId)
        => new("forecast-one", new("tenant-test", "tenant-test", accountId.ToString("D"), bookId.ToString("D"), "USD"),
            OversightDate, OversightDate, null, null, [], [], OversightObservedAt);

    private static AccountCashReconciliationRequest OversightCashRequest(AccountCashReconciliationScope scope)
    {
        AccountCashBalanceSource Source(string sourceId, ReconciliationSourceType sourceType, decimal amount)
            => new(sourceId, sourceType, "source-v1", "retained:" + sourceId, OversightObservedAt.AddHours(-1), true,
                [new(new NormalizedCashEntry(sourceId + ":USD:balance", scope.AccountId, amount, "USD", amount, "USD",
                    OversightObservedAt.AddHours(-2), OversightDate, sourceId + ":row-one", "settled-balance", "balance-check", "Balance observation"),
                    "{\"retainedBalance\":" + amount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}")]);
        return new("run-one", scope, OversightDate, OversightObservedAt,
            Source("accounting-ledger", ReconciliationSourceType.InternalLedger, 1000m),
            Source("custodian", ReconciliationSourceType.Custodian, 990m), StatementToleranceProfile.Default, "initial-owner");
    }

    private sealed class OversightCashFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "meridian-tests", "account-oversight", Guid.NewGuid().ToString("N"));
        public FileAccountCashReconciliationStore Store { get; }
        public AccountCashReconciliationService Service { get; }

        public OversightCashFixture()
        {
            Store = new(Root);
            Service = new(Store);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
