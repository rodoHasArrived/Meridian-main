using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task BondPositionValuation_HttpPreviewPinRetainAndReopen_PreserveOriginalExplanationAfterCorrection()
    {
        using var fixture = new BondValuationHttpFixture();
        await fixture.Bond.PrepareAccountingEvidenceAsync();
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        var client = app.GetTestClient();
        var request = fixture.Bond.Request with { SelectionReceiptId = null };

        using var previewResponse = await client.GetAsync(BondValuationPreviewRoute(request));
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<AssetPositionMarketValuationDto>(ServerJsonOptions))!;
        preview.Status.Should().Be("Ready");
        preview.AccountId.Should().Be(AssetBondValuationFixture.AccountId)
            .And.NotBe(fixture.Bond.Snapshot.BookPositions.Single().PrimaryAccountId, "the carrying GL mapping is not the financial owner");
        preview.BondExplanation!.CleanMarketValue.Should().Be(980_000m, "one million face times 98 per 100");
        preview.BondExplanation.SettlementAccruedInterest.Should().Be(15_000m, "one million times 6% times 90/360");
        preview.BondExplanation.DirtyMarketValue.Should().Be(995_000m);
        preview.BondExplanation.PrincipalCarryingAmount.Should().Be(970_000m);
        preview.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m);
        preview.BondExplanation.ComparableCarryingValue.Should().Be(985_000m);
        preview.UnrealizedPnl.Should().Be(10_000m).And.NotBe(25_000m);
        using (var json = JsonDocument.Parse(await previewResponse.Content.ReadAsStringAsync()))
        {
            json.RootElement.GetProperty("marketValue").ValueKind.Should().Be(JsonValueKind.String);
            json.RootElement.GetProperty("bondExplanation").GetProperty("marketOverBookDifference")
                .ValueKind.Should().Be(JsonValueKind.String);
        }

        var pinned = request with { SelectionReceiptId = preview.SelectionReceiptId };
        using var savedResponse = await client.PostAsJsonAsync(BondValuationRetainedRoute(request),
            new RetainAssetPositionValuationRequest(pinned, preview.CalculationId!), ServerJsonOptions);
        savedResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var saved = (await savedResponse.Content.ReadFromJsonAsync<RetainedAssetPositionValuationDto>(ServerJsonOptions))!;
        saved.Result.SelectionReceiptId.Should().Be(AssetBondValuationFixture.PriceReceiptId);
        saved.CalculationId.Should().Be(preview.CalculationId);
        using var retryResponse = await client.PostAsJsonAsync(BondValuationRetainedRoute(request),
            new RetainAssetPositionValuationRequest(pinned, preview.CalculationId!), ServerJsonOptions);
        retryResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var retry = (await retryResponse.Content.ReadFromJsonAsync<RetainedAssetPositionValuationDto>(ServerJsonOptions))!;
        retry.VaultId.Should().Be(saved.VaultId);
        retry.DocumentId.Should().Be(saved.DocumentId);

        var correctionReceipt = Guid.Parse("60000000-0000-0000-0000-000000000021");
        fixture.Bond.Selection = fixture.Bond.Selection! with
        {
            GoldenCopyPrice = 99m,
            PriceAsOf = fixture.Bond.Selection.PriceAsOf.AddHours(1),
            SelectionReceiptId = correctionReceipt
        };
        using var correctedResponse = await client.GetAsync(BondValuationPreviewRoute(request));
        correctedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var corrected = (await correctedResponse.Content.ReadFromJsonAsync<AssetPositionMarketValuationDto>(ServerJsonOptions))!;
        corrected.UnrealizedPnl.Should().Be(20_000m, "990,000 clean plus 15,000 accrued less 985,000 compatible carrying");
        corrected.CalculationId.Should().NotBe(preview.CalculationId);
        using var correctedSave = await client.PostAsJsonAsync(BondValuationRetainedRoute(request),
            new RetainAssetPositionValuationRequest(request with { SelectionReceiptId = correctionReceipt }, corrected.CalculationId!), ServerJsonOptions);
        correctedSave.StatusCode.Should().Be(HttpStatusCode.Created);

        fixture.ClearFinancialCalls();
        using var reopenedResponse = await client.GetAsync(BondValuationRetainedRoute(request, preview.CalculationId, includeScope: true));
        reopenedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var reopened = (await reopenedResponse.Content.ReadFromJsonAsync<RetainedAssetPositionValuationDto>(ServerJsonOptions))!;
        reopened.Result.Price.Should().Be(98m);
        reopened.Result.UnrealizedPnl.Should().Be(10_000m);
        reopened.ContentHashSha256.Should().Be(saved.ContentHashSha256);
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(preview, ServerJsonOptions),
            JsonSerializer.SerializeToElement(reopened.Result, ServerJsonOptions)).Should().BeTrue();
        using var historyResponse = await client.GetAsync(BondValuationRetainedRoute(request, includeScope: true));
        historyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var history = (await historyResponse.Content.ReadFromJsonAsync<RetainedAssetPositionValuationDto[]>(ServerJsonOptions))!;
        history.Should().HaveCount(2);
        history.Select(row => row.CalculationId).Should().BeEquivalentTo([preview.CalculationId, corrected.CalculationId]);
        fixture.AssertNoCurrentFinancialReads();
    }

    [Theory]
    [InlineData("changed-expectation")]
    [InlineData("changed-security-version")]
    public async Task BondPositionValuation_ChangedPreviewIdentity_ConflictsBeforeWritingEvidence(string change)
    {
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        using var fixture = new BondValuationHttpFixture(evidence);
        await fixture.Bond.PrepareAccountingEvidenceAsync();
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        var client = app.GetTestClient();
        var preview = (await client.GetFromJsonAsync<AssetPositionMarketValuationDto>(BondValuationPreviewRoute(fixture.Bond.Request), ServerJsonOptions))!;
        var expected = change == "changed-expectation" ? new string('f', 64) : preview.CalculationId!;
        if (change == "changed-security-version")
            fixture.Bond.Security = fixture.Bond.Security with { Version = fixture.Bond.Security.Version + 1 };

        using var response = await client.PostAsJsonAsync(BondValuationRetainedRoute(fixture.Bond.Request),
            new RetainAssetPositionValuationRequest(fixture.Bond.Request, expected), ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Source evidence changed after preview");
        evidence.ReceivedCalls().Should().BeEmpty("a changed explanation must be reviewed before any evidence write");
    }

    [Theory]
    [InlineData("save")]
    [InlineData("list")]
    [InlineData("get")]
    public async Task BondPositionValuation_UnsupportedStoreCapability_ReturnsActionableUnavailable(string operation)
    {
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        evidence.RetainAssetPositionValuationAsync(Arg.Any<AssetPositionMarketValuationDto>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RetainedAssetPositionValuationDto>(new NotSupportedException()));
        evidence.ListAssetPositionValuationsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<RetainedAssetPositionValuationDto>>(new NotSupportedException()));
        evidence.GetAssetPositionValuationAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RetainedAssetPositionValuationDto?>(new NotSupportedException()));
        using var fixture = new BondValuationHttpFixture(evidence);
        await fixture.Bond.PrepareAccountingEvidenceAsync();
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        var client = app.GetTestClient();
        var preview = (await client.GetFromJsonAsync<AssetPositionMarketValuationDto>(
            BondValuationPreviewRoute(fixture.Bond.Request), ServerJsonOptions))!;
        var pinned = fixture.Bond.Request with { SelectionReceiptId = preview.SelectionReceiptId };

        using var response = operation switch
        {
            "save" => await client.PostAsJsonAsync(BondValuationRetainedRoute(pinned),
                new RetainAssetPositionValuationRequest(pinned, preview.CalculationId!), ServerJsonOptions),
            "list" => await client.GetAsync(BondValuationRetainedRoute(pinned, includeScope: true)),
            _ => await client.GetAsync(BondValuationRetainedRoute(pinned, preview.CalculationId, includeScope: true))
        };

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("does not support retained valuation explanations")
            .And.Contain("Configure a store with this capability");
    }

    public static IEnumerable<object[]> BondValuationDeniedRouteCases()
        => from operation in new[] { "preview", "save", "list", "get" }
           from refusal in new[] { "no-session", "no-permission", "foreign-tenant", "foreign-company", "scoped-denial" }
           select new object[] { operation, refusal };

    [Theory]
    [MemberData(nameof(BondValuationDeniedRouteCases))]
    public async Task BondPositionValuation_AuthorizationDenial_PrecedesFinancialAndEvidenceReads(string operation, string refusal)
    {
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        var income = Substitute.For<IBondIncomePreparationEvidenceStore>();
        using var fixture = new BondValuationHttpFixture(evidence, income, refusal);
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: refusal == "no-permission" ? UserPermission.ViewMarketData : UserPermission.ViewLedgerReports,
            currentUserName: refusal == "no-session" ? string.Empty : "synthetic-investment-accountant",
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        fixture.ClearFinancialCalls();

        using var response = await SendBondValuationRequestAsync(app.GetTestClient(), operation, fixture.Bond.Request);

        response.StatusCode.Should().Be(refusal == "no-session" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
            "{0} must reject {1} before consulting financial evidence", operation, refusal);
        fixture.AssertNoCurrentFinancialReads();
        evidence.ReceivedCalls().Should().BeEmpty();
        income.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("preview", "position")]
    [InlineData("preview", "economic-state")]
    [InlineData("preview", "version")]
    [InlineData("preview", "valuation-date")]
    [InlineData("save", "position")]
    [InlineData("save", "account")]
    [InlineData("save", "security-body")]
    [InlineData("list", "book")]
    [InlineData("list", "account")]
    [InlineData("get", "position")]
    [InlineData("get", "calculation-id")]
    public async Task BondPositionValuation_MalformedScope_IsBadRequestBeforeFinancialOrEvidenceReads(string operation, string invalid)
    {
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        var income = Substitute.For<IBondIncomePreparationEvidenceStore>();
        using var fixture = new BondValuationHttpFixture(evidence, income);
        var request = invalid switch
        {
            "position" => fixture.Bond.Request with { PositionId = Guid.Empty },
            "book" => fixture.Bond.Request with { LedgerBookId = Guid.Empty },
            "account" => fixture.Bond.Request with { AccountId = " " },
            "economic-state" => fixture.Bond.Request with { EconomicStateId = Guid.Empty },
            "version" => fixture.Bond.Request with { EconomicStateVersion = 0 },
            "valuation-date" => fixture.Bond.Request with { ValuationDate = default },
            "security-body" => fixture.Bond.Request with { SecurityId = Guid.Parse("60000000-0000-0000-0000-000000000099") },
            _ => fixture.Bond.Request
        };
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        fixture.ClearFinancialCalls();

        using var response = await SendBondValuationRequestAsync(app.GetTestClient(), operation, request,
            invalid == "calculation-id" ? "not-a-calculation-hash" : null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fixture.AssertNoCurrentFinancialReads();
        evidence.ReceivedCalls().Should().BeEmpty();
        income.ReceivedCalls().Should().BeEmpty();
        fixture.Books.ReceivedCalls().Should().BeEmpty("malformed scope does not require resolving book ownership");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BondPositionValuation_SaveWithoutPinnedReceiptOrSettlement_IsBadRequest(bool includeReceipt, bool includeSettlement)
    {
        var evidence = Substitute.For<IEvidenceArtifactStore>();
        using var fixture = new BondValuationHttpFixture(evidence);
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: AssetBondValuationFixture.Tenant,
            currentUserCompanyId: AssetBondValuationFixture.Company);
        fixture.ClearFinancialCalls();
        var request = fixture.Bond.Request with
        {
            SelectionReceiptId = includeReceipt ? AssetBondValuationFixture.PriceReceiptId : null,
            SettlementDate = includeSettlement ? fixture.Bond.Date : null
        };

        using var response = await SendBondValuationRequestAsync(app.GetTestClient(), "save", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Pin the preview's exact retained price receipt and settlement date");
        fixture.AssertNoCurrentFinancialReads();
        evidence.ReceivedCalls().Should().BeEmpty();
        fixture.Books.ReceivedCalls().Should().BeEmpty();
    }

    private static Task<HttpResponseMessage> SendBondValuationRequestAsync(HttpClient client, string operation,
        AssetPositionMarketValuationRequest request, string? calculationId = null)
        => operation switch
        {
            "preview" => client.GetAsync(BondValuationPreviewRoute(request)),
            "save" => client.PostAsJsonAsync($"/api/workstation/assets/{AssetBondValuationFixture.SecurityId:D}/market-valuation/retained",
                new RetainAssetPositionValuationRequest(request, calculationId ?? new string('a', 64)), ServerJsonOptions),
            "list" => client.GetAsync(BondValuationRetainedRoute(request, includeScope: true)),
            "get" => client.GetAsync(BondValuationRetainedRoute(request, calculationId ?? new string('a', 64), includeScope: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    private static string BondValuationPreviewRoute(AssetPositionMarketValuationRequest request)
        => $"/api/workstation/assets/{request.SecurityId:D}/market-valuation?{BondValuationScopeQuery(request)}"
            + $"&valuationDate={request.ValuationDate:yyyy-MM-dd}&economicStateId={request.EconomicStateId:D}&economicStateVersion={request.EconomicStateVersion}"
            + (request.SettlementDate is { } settlement ? $"&settlementDate={settlement:yyyy-MM-dd}" : string.Empty)
            + (request.SelectionReceiptId is { } receipt ? $"&selectionReceiptId={receipt:D}" : string.Empty);

    private static string BondValuationRetainedRoute(AssetPositionMarketValuationRequest request, string? calculationId = null, bool includeScope = false)
        => $"/api/workstation/assets/{request.SecurityId:D}/market-valuation/retained"
            + (calculationId is null ? string.Empty : "/" + Uri.EscapeDataString(calculationId))
            + (includeScope ? "?" + BondValuationScopeQuery(request) : string.Empty);

    private static string BondValuationScopeQuery(AssetPositionMarketValuationRequest request)
        => $"positionId={request.PositionId:D}&ledgerBookId={request.LedgerBookId:D}&accountId={Uri.EscapeDataString(request.AccountId)}";

    private sealed class BondValuationHttpFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-bond-http-test-" + Guid.NewGuid().ToString("N"));
        private readonly IEvidenceArtifactStore _evidence;
        private readonly IBondIncomePreparationEvidenceStore? _income;
        private readonly IFundProfileTenancyRegistry _ownership = Substitute.For<IFundProfileTenancyRegistry>();
        private readonly IScopedAuthorizationService _authorization = Substitute.For<IScopedAuthorizationService>();
        public AssetBondValuationFixture Bond { get; } = new();
        public ILedgerBookService Books { get; } = Substitute.For<ILedgerBookService>();

        public BondValuationHttpFixture(IEvidenceArtifactStore? evidence = null,
            IBondIncomePreparationEvidenceStore? income = null, string? refusal = null)
        {
            _evidence = evidence ?? new FileEvidenceArtifactStore(_root, NullLogger<FileEvidenceArtifactStore>.Instance);
            _income = income;
            Books.GetBookAsync(AssetBondValuationFixture.BookId, Arg.Any<CancellationToken>()).Returns(Bond.Book);
            Books.GetBookAsOfAsync(AssetBondValuationFixture.BookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(Bond.Book);
            _ownership.ResolveAsync(AssetBondValuationFixture.FundId, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(
                AssetBondValuationFixture.FundId,
                refusal == "foreign-tenant" ? "foreign-tenant" : AssetBondValuationFixture.Tenant,
                refusal == "foreign-company" ? "foreign-company" : AssetBondValuationFixture.Company));
            _authorization.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(),
                Arg.Any<Guid?>(), Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(new ScopedAuthorizationDecisionDto(
                    refusal != "scoped-denial", "synthetic-investment-accountant", UserPermission.ViewLedgerReports,
                    AccessScopeKindDto.Account, Bond.Book.FundStructureNodeId, refusal == "scoped-denial" ? "Denied" : "Authorized"));
        }

        public void Configure(IServiceCollection services)
        {
            services.AddSingleton(Books);
            services.AddSingleton(_ownership);
            services.AddSingleton(_authorization);
            services.AddSingleton(Bond.Positions);
            services.AddSingleton(Bond.Securities);
            services.AddSingleton(Bond.Pricing);
            services.AddSingleton(Bond.Ledger);
            services.AddSingleton<IBondIncomePreparationEvidenceStore>(_income ?? Bond.IncomeEvidence);
            services.AddSingleton(_evidence);
            services.AddSingleton<ISecurityValuationModel>(new QuotedPriceValuationModel(Bond.Pricing));
        }

        public void ClearFinancialCalls()
        {
            Bond.Positions.ClearReceivedCalls();
            Bond.Securities.ClearReceivedCalls();
            Bond.Pricing.ClearReceivedCalls();
            Bond.Ledger.ClearReceivedCalls();
            Books.ClearReceivedCalls();
        }

        public void AssertNoCurrentFinancialReads()
        {
            Bond.Positions.ReceivedCalls().Should().BeEmpty();
            Bond.Securities.ReceivedCalls().Should().BeEmpty();
            Bond.Pricing.ReceivedCalls().Should().BeEmpty();
            Bond.Ledger.ReceivedCalls().Should().BeEmpty();
        }

        public void Dispose()
        {
            Bond.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
