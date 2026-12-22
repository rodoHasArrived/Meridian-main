using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Identity.Auth;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Retained unit register over HTTP: book scope, maker-checker, wire format and refusals.</summary>
public sealed class FundUnitRegisterEndpointsTests : IDisposable
{
    private const string Tenant = "register-tenant";
    private const string Company = "register-company";
    private const string Fund = "register-fund";
    private static readonly Guid BookId = Guid.Parse("4c3f0a52-6a0d-4b57-9d5f-6c1b8a0f7d11");
    private static readonly Guid EntityId = Guid.Parse("b1f2ad7a-08fb-4d0d-8a43-53c5f7a3c0de");
    private static readonly Guid PeriodId = Guid.Parse("0d6f6a55-1a0e-4a53-8f0f-3f1f3b1f7a10");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fund-unit-register-http-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private Task<SharedEndpointGraph.EndpointTestApp> StartAsync(string actor = "maker",
        UserPermission permission = UserPermission.ManageDirectLending, string owner = Tenant, ILedgerJournalStore? ledger = null, bool withJournalQueue = false)
    {
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(BookId, Fund, EntityId, FundStructureNodeKindDto.Entity,
            "Synthetic class book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>()).Returns([new LedgerPeriodDto(PeriodId, BookId, 2026, 1, "2026-01",
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), LedgerPeriodStatusDto.HardClosed, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1)]);
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.ResolveAsync(Fund, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(Fund, owner, Company));
        return SharedEndpointGraph.CreateAsync("fund-unit-register", static () => WebApplication.CreateBuilder(),
            services =>
            {
                services.AddSingleton(books);
                services.AddSingleton(registry);
                var register = new FundUnitRegisterService(new FilePrivateCapitalRecordStore(_root), ledger);
                services.AddSingleton(register);
                services.AddSingleton(new FundCapitalLiquidityService(register));
                if (withJournalQueue)
                    services.AddSingleton(new FundUnitJournalIntakeService(register, new AutomatedJournalDraftIntakeService(Substitute.For<IManualJournalEntryWorkbenchService>(),
                        Substitute.For<IManualJournalEntryDraftStore>(), Substitute.For<IAccountingConfigurationService>()), Substitute.For<IManualJournalEntryDraftStore>()));
            },
            context =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
                context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            },
            static app => app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static string Url(string route, Guid? activity = null) => route.Replace("{shareClassId}", "class-a", StringComparison.Ordinal)
        .Replace("{activityId}", activity?.ToString("D"), StringComparison.Ordinal) + "?ledgerBookId=" + BookId.ToString("D");

    private static object OpenBody() => new
    {
        commandId = Guid.NewGuid(),
        shareClassId = "class-a",
        terms = new { displayName = "Class A", inceptionNavPerUnit = 10m, inceptionDate = "2026-01-02" },
        rationale = "Synthetic class opened"
    };

    private static object Dealing(decimal? netAssets) => new
    {
        dealingDate = "2026-01-02",
        valuationDate = "2026-01-02",
        valuation = new[] { new { lineId = "net-investments", kind = "Asset", amount = netAssets, source = "synthetic" } },
        orders = new[] { new { orderId = "sub-a", investorId = "investor-a", kind = "Subscription", cashAmount = 1_000m, cashStatus = "Confirmed", cashReceiptReference = "receipt-1" } },
        sourceReference = "synthetic dealing sheet"
    };

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task ProposeThenApprove_NeedsTwoOperators_AndReturnsExactDecimalText()
    {
        await using var maker = await StartAsync();
        var client = maker.GetTestClient();
        var opened = await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody());
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        // The scope comes from the selected book, not the request.
        Assert.Equal(Fund, (await BodyAsync(opened)).GetProperty("scope").GetProperty("fundProfileId").GetString());

        var proposed = await BodyAsync(await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealings),
            new { commandId = Guid.NewGuid(), expectedRevision = 1, dealing = Dealing(0m), rationale = "Dealing sheet" }));
        var activity = proposed.GetProperty("activities")[0];
        Assert.False(activity.GetProperty("callerMayApprove").GetBoolean());
        Assert.Equal("0", proposed.GetProperty("unitsOutstanding").GetString());
        var decision = Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDecision, activity.GetProperty("activityId").GetGuid());
        object Approve() => new { commandId = Guid.NewGuid(), expectedRevision = 2, approve = true, rationale = "Agreed to source" };

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(decision, Approve())).StatusCode);
        await using var checker = await StartAsync("checker");
        var approved = await checker.GetTestClient().PostAsJsonAsync(decision, Approve());
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var view = await BodyAsync(approved);
        Assert.Equal("100", view.GetProperty("unitsOutstanding").GetString());
        Assert.Equal("Approved", view.GetProperty("activities")[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await checker.GetTestClient().PostAsJsonAsync(decision, Approve())).StatusCode);
    }

    [Fact]
    public async Task IncompleteValuation_PreviewsAsBlocked_AndProposalConflicts()
    {
        await using var app = await StartAsync();
        var client = app.GetTestClient();
        await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody());

        var preview = await BodyAsync(await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealingPreview), Dealing(null)));
        Assert.Equal("Blocked", preview.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("navPerUnit").ValueKind);

        var proposed = await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealings),
            new { commandId = Guid.NewGuid(), expectedRevision = 1, dealing = Dealing(null), rationale = "Dealing sheet" });
        Assert.Equal(HttpStatusCode.Conflict, proposed.StatusCode);
        Assert.Equal(1, (await BodyAsync(await client.GetAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegister)))).GetProperty("revision").GetInt32());
    }

    [Theory]
    [InlineData(UserPermission.ViewLedgerReports, Tenant)]
    [InlineData(UserPermission.ManageDirectLending, "other-tenant")]
    public async Task UnauthorizedOperatorOrForeignFund_IsForbiddenBeforeAnythingIsStored(UserPermission permission, string owner)
    {
        await using var app = await StartAsync(permission: permission, owner: owner);
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters))).StatusCode);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task UnknownClass_UnverifiableEvidence_AndMissingLedger_AreRefusedDistinctly()
    {
        await using var app = await StartAsync();
        var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegister))).StatusCode);
        await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody());

        // No Evidence Vault is configured here, so a cited document cannot be verified and nothing is proposed.
        var cited = await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDistributions), new
        {
            commandId = Guid.NewGuid(),
            expectedRevision = 1,
            distribution = new { distributionId = "d", recordDate = "2026-01-02", paymentDate = "2026-01-02", declaredAmount = 1m, sourceReference = "s", evidenceLinks = new[] { "evidence://evidence-vault/ev-0123456789abcdef01234567" } },
            rationale = "r"
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cited.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLedgerTieOut))).StatusCode);
    }

    [Fact]
    public async Task Liquidity_ReadsTheRegister_WithExactDecimals_AndRefusesMissingInputsAndAuthority()
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([]);
        await using var app = await StartAsync(ledger: ledger);
        var client = app.GetTestClient();
        await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody());

        var built = await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLiquidity),
            new { asOf = "2026-01-05", horizonEnd = "2026-02-05", settledCash = 1_000.25m, settledCashSource = "synthetic bank" });
        Assert.Equal(HttpStatusCode.OK, built.StatusCode);
        var body = await BodyAsync(built);
        Assert.False(body.GetProperty("commitmentsIncluded").GetBoolean());
        Assert.Equal("1000.25", body.GetProperty("ladder").GetProperty("currencies")[0].GetProperty("settledCash").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLiquidity),
            new { asOf = "2026-01-05", horizonEnd = "2026-02-05", settledCash = 1m })).StatusCode);

        await using var reader = await StartAsync(permission: UserPermission.ViewLedgerReports, ledger: ledger);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetTestClient().PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLiquidity),
            new { asOf = "2026-01-05", horizonEnd = "2026-02-05" })).StatusCode);
    }

    [Theory]
    [InlineData(UserPermission.ViewLedgerReports, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ManageDirectLending, HttpStatusCode.ServiceUnavailable)]
    public async Task DraftRoutes_NeedAuthority_AndSayWhenTheJournalQueueIsNotConfigured(UserPermission permission, HttpStatusCode expected)
    {
        await using var app = await StartAsync(permission: permission);
        var client = app.GetTestClient();
        Assert.Equal(expected, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterJournalDrafts, Guid.NewGuid()), new { periodId = PeriodId })).StatusCode);
        Assert.Equal(expected, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterPaymentDrafts), Payment([]))).StatusCode);
    }

    [Fact]
    public async Task DraftRoutes_RefuseAClosedPeriod_AndAPaymentWithoutVerifiedBankEvidence()
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([]);
        await using var maker = await StartAsync(ledger: ledger, withJournalQueue: true);
        var client = maker.GetTestClient();
        await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisters), OpenBody());
        var proposed = await BodyAsync(await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealings),
            new { commandId = Guid.NewGuid(), expectedRevision = 1, dealing = Dealing(0m), rationale = "Dealing sheet" }));
        var activity = proposed.GetProperty("activities")[0].GetProperty("activityId").GetGuid();

        var closed = await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterJournalDrafts, activity), new { periodId = PeriodId });
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.Contains("open accounting period", await closed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterJournalDrafts, Guid.NewGuid()), new { periodId = PeriodId })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterPaymentDrafts), Payment([]))).StatusCode);
        // No Evidence Vault is configured, so a cited document cannot be verified.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Url(UiApiRoutes.LedgerPrivateCapitalUnitRegisterPaymentDrafts),
            Payment(["evidence://evidence-vault/ev-0123456789abcdef01234567"]))).StatusCode);
    }

    private static object Payment(string[] evidenceLinks) => new
    {
        activityId = Guid.NewGuid(),
        fundEventId = "red-a",
        investorId = "investor-a",
        amount = 1m,
        paymentDate = "2026-01-05",
        paymentReference = "wire",
        periodId = PeriodId,
        evidenceLinks
    };
}
