using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.PortfolioRecords.PrivateCapital;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// No institution reports a private asset, so its value is only as good as its date, its method and the document
/// behind it. These scenarios pin that no value exists without a document and that an aged value is flagged.
/// </summary>
public sealed class PrivateAssetValuationTests : IDisposable
{
    private static readonly PrivateCapitalScope Scope = new("tenant-a", "company-a");
    private static readonly Guid Asset = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "private-valuations-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new() { Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero) };

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private PrivateAssetValuationService Service() => new(new FilePrivateCapitalRecordStore(_root),
        new PrivateAssetValuationDocuments(new FileEvidenceArtifactStore(_root, NullLogger<FileEvidenceArtifactStore>.Instance)), _clock);

    private static RecordPrivateAssetValuationRequest Value(string value, string date = "2026-12-01", string content = "Synthetic appraisal",
        string currency = "USD", Guid? corrects = null, string? note = null)
        => new(Guid.NewGuid(), date, currency, value, "Independent appraisal", "appraisal.txt",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), note, corrects);

    private async Task<PrivateAssetValuationStanding> StandingAsync(Guid? asset = null, PrivateCapitalScope? scope = null)
        => (await Service().ReadAsync(scope ?? Scope, [asset ?? Asset]))[asset ?? Asset];

    [Fact]
    public async Task AValueWithoutADocument_IsRefusedAndNothingIsKept()
    {
        var complete = Value("1000");
        RecordPrivateAssetValuationRequest[] refused =
        [
            complete with { DocumentBase64 = null },
            complete with { DocumentBase64 = "" },
            complete with { DocumentName = null },
            complete with { DocumentBase64 = "not base64!" },
            complete with { DocumentName = "appraisal.html" },
            complete with { DocumentName = "appraisal.pdf" },
            complete with { DocumentName = "large.txt", DocumentBase64 = Convert.ToBase64String(new byte[PrivateAssetValuationPolicy.MaxDocumentBytes + 1]) },
            complete with { Method = " " },
            complete with { Value = null },
            complete with { Value = "-1" },
            complete with { Value = "1,000" },
            complete with { Currency = "ZZZ" },
            complete with { ValuationDate = "2026-12-30" },
            complete with { ValuationDate = null }
        ];
        foreach (var request in refused)
        {
            var act = () => Service().RecordAsync(Scope, Asset, "owner", request);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        (await StandingAsync()).Should().Be(PrivateAssetValuationStanding.None);
        Directory.Exists(Path.Combine(_root, "workstation", "evidence", "_vault")).Should().BeFalse("a refused value leaves no document behind");
    }

    [Fact]
    public async Task TheLatestValuationDateCounts_NotTheLatestEntry()
    {
        var september = await Service().RecordAsync(Scope, Asset, "owner", Value("1000.50", "2026-09-30"));
        _clock.Now = _clock.Now.AddMinutes(5);
        await Service().RecordAsync(Scope, Asset, "owner", Value("900", "2026-06-30"));

        var standing = await StandingAsync();

        standing.Current!.ValuationId.Should().Be(september.ValuationId);
        standing.Current.Value.Should().Be("1000.5");
        standing.Current.Method.Should().Be("Independent appraisal");
        standing.Current.RecordedBy.Should().Be("owner");
        standing.History.Should().HaveCount(2);
        (await StandingAsync(scope: new("tenant-a", "company-b"))).Should().Be(PrivateAssetValuationStanding.None);
        (await StandingAsync(Guid.NewGuid())).Should().Be(PrivateAssetValuationStanding.None);
    }

    [Theory]
    [InlineData(100, PrivateAssetValuationStates.Current)]
    [InlineData(101, PrivateAssetValuationStates.Stale)]
    public async Task AgeRunsFromTheValuationDate_AndAnAgedValueStillCounts(int days, string state)
    {
        var date = DateOnly.FromDateTime(_clock.Now.UtcDateTime).AddDays(-days);
        // Entered today: that does not make an old value new.
        await Service().RecordAsync(Scope, Asset, "owner", Value("1000", date.ToString("yyyy-MM-dd")));

        var standing = await StandingAsync();

        standing.State.Should().Be(state);
        standing.AgeDays.Should().Be(days);
        standing.CountsInTotal("USD").Should().BeTrue();
        standing.CountsInTotal("EUR").Should().BeFalse("nothing is converted");
    }

    [Fact]
    public async Task ACorrection_ReplacesTheValueAndKeepsWhatItReplaced()
    {
        var first = await Service().RecordAsync(Scope, Asset, "owner", Value("1000"));
        var sameDate = () => Service().RecordAsync(Scope, Asset, "owner", Value("1100"));
        (await sameDate.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Correct that one instead*");
        var unexplained = () => Service().RecordAsync(Scope, Asset, "owner", Value("1100", corrects: first.ValuationId));
        await unexplained.Should().ThrowAsync<ArgumentException>();
        var elsewhere = () => Service().RecordAsync(Scope, Guid.NewGuid(), "owner", Value("1100", corrects: first.ValuationId, note: "Typo"));
        await elsewhere.Should().ThrowAsync<ArgumentException>();

        var second = await Service().RecordAsync(Scope, Asset, "owner", Value("1100", corrects: first.ValuationId, note: "Typo"));

        var standing = await StandingAsync();
        standing.Current!.ValuationId.Should().Be(second.ValuationId);
        standing.History.Single(row => row.ValuationId == first.ValuationId).SupersededByValuationId.Should().Be(second.ValuationId);
        var again = () => Service().RecordAsync(Scope, Asset, "owner", Value("1200", corrects: first.ValuationId, note: "Again"));
        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ARepeatedRequest_RecordsOnce_AndReusedIdentityWithOtherContentIsRefused()
    {
        var request = Value("1000");
        var first = await Service().RecordAsync(Scope, Asset, "owner", request);
        _clock.Now = _clock.Now.AddMinutes(1);

        (await Service().RecordAsync(Scope, Asset, "owner", request)).Should().Be(first);
        (await StandingAsync()).History.Should().ContainSingle();
        var otherValue = () => Service().RecordAsync(Scope, Asset, "owner", request with { Value = "2000" });
        await otherValue.Should().ThrowAsync<InvalidOperationException>();
        var otherDocument = () => Service().RecordAsync(Scope, Asset, "owner", request with { DocumentBase64 = Convert.ToBase64String("Other"u8) });
        await otherDocument.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ADocumentThatChangesLater_StopsItsValueFromCounting()
    {
        // Larger than the vault's parsing limit: an ordinary appraisal is.
        var recorded = await Service().RecordAsync(Scope, Asset, "owner", Value("1000", content: new string('a', 2 * 1024 * 1024)));
        (await Service().OpenDocumentAsync(Scope, Asset, recorded.ValuationId))!.Value.Content.Should().HaveCount(2 * 1024 * 1024);
        (await Service().OpenDocumentAsync(Scope, Guid.NewGuid(), recorded.ValuationId)).Should().BeNull();

        var kept = Directory.GetFiles(_root, "appraisal*.txt", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        await File.WriteAllTextAsync(kept, new string('b', 2 * 1024 * 1024));

        var standing = await StandingAsync();
        standing.State.Should().Be(PrivateAssetValuationStates.DocumentUnavailable);
        standing.CountsInTotal("USD").Should().BeFalse();
        (await Service().OpenDocumentAsync(Scope, Asset, recorded.ValuationId))!.Value.Content.Should().BeNull();
    }

    [Fact]
    public async Task HouseholdTotal_CountsDocumentedValues_AndNamesEveryOtherAsset()
    {
        var household = await Household.CreateAsync(_clock.Now);
        var current = await household.AddAsync("Current");
        var before = await household.ReadAsync(_clock, Service());
        before.BalanceSheet.NetWorth.Should().Be(500m);
        before.PrivateAssets.Single().ValuationState.Should().Be(PrivateAssetValuationStates.NoValuation);
        before.PrivateAssets.Single().ValuationDate.Should().BeNull();
        before.Readiness.Blockers.Should().Contain(text => text.StartsWith("1 private asset(s) have no documented valuation"));

        await Service().RecordAsync(Scope, current, "owner", Value("1500"));
        var documented = await household.ReadAsync(_clock, Service());
        documented.BalanceSheet.NetWorth.Should().Be(2_000m);
        documented.BalanceSheet.PrivateAssets.Should().Be(1_500m);
        documented.PublicAssets.Sum(row => row.PercentOfNetWorth).Should().Be(20m, "400 of securities in a household of 2,000");
        documented.PrivateAssets.Single().Should().Match<PrivateAssetSummaryDto>(row => row.EvidenceCompleteness == "Complete"
            && row.ReconciliationStatus == "Documented" && row.IsInTotal && row.ValuationMethod == "Independent appraisal");
        documented.Readiness.Blockers.Should().NotContain(text => text.Contains("private asset(s)") || text.Contains("private asset valuation(s)"));

        var stale = await household.AddAsync("Stale");
        var euro = await household.AddAsync("Euro");
        await Service().RecordAsync(Scope, stale, "owner", Value("250", "2026-06-30"));
        await Service().RecordAsync(Scope, euro, "owner", Value("9000", currency: "EUR"));
        var mixed = await household.ReadAsync(_clock, Service());

        mixed.BalanceSheet.NetWorth.Should().Be(2_250m, "an old value stays in the total, and euros are not dollars");
        mixed.BalanceSheet.EvidenceCompleteness.Should().Be("Partial");
        mixed.PrivateAssets.Single(row => row.DisplayName == "Stale").Should().Match<PrivateAssetSummaryDto>(row => row.IsInTotal
            && row.ValuationState == PrivateAssetValuationStates.Stale && row.ValuationAgeDays == 182);
        mixed.PrivateAssets.Single(row => row.DisplayName == "Euro").IsInTotal.Should().BeFalse();
        mixed.Readiness.Blockers.Should().Contain(text => text.StartsWith("1 private asset valuation(s) are more than 100 days old"))
            .And.Contain(text => text.StartsWith("1 private asset(s) are valued in EUR"));
    }

    [Fact]
    public async Task UnreadableValuations_LeaveTheRestOfTheHouseholdStanding()
    {
        var household = await Household.CreateAsync(_clock.Now);
        await household.AddAsync("Any");

        var overview = await household.ReadAsync(_clock, (_, _) => throw new InvalidDataException("damaged"));

        overview.BalanceSheet.NetWorth.Should().Be(500m);
        overview.Readiness.Blockers.Should().Contain(text => text.StartsWith("Private asset valuations could not be read"));
    }

    [Fact]
    public async Task Endpoints_AddAnAssetRecordItsValueAndReturnTheDocument()
    {
        var household = await Household.CreateAsync(_clock.Now);
        await using var app = await AppAsync(household, UserPermission.ManagePrivateCapitalRecords | UserPermission.ManageFundStructure);
        var client = app.GetTestClient();
        var assets = $"/api/workstation/family-office/{household.ClientId}/private-assets";
        var id = Guid.NewGuid();

        (await client.PostAsJsonAsync(assets, new AddPrivateAssetRequest(id, household.ClientId, " Synthetic building "))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync(assets, new AddPrivateAssetRequest(id, household.ClientId, "Synthetic building"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync(assets, new AddPrivateAssetRequest(Guid.NewGuid(), household.ClientId, "synthetic BUILDING"))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(assets, new AddPrivateAssetRequest(Guid.NewGuid(), Guid.NewGuid(), "Elsewhere"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var refused = await client.PostAsJsonAsync($"{assets}/{id}/valuations", Value("1000") with { DocumentBase64 = null });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("needs its document");
        var recorded = await client.PostAsJsonAsync($"{assets}/{id}/valuations", Value("1000"));
        recorded.StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync($"{assets}/{Guid.NewGuid()}/valuations", Value("1000"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var register = JsonDocument.Parse(await client.GetStringAsync(assets));
        var row = register.RootElement.GetProperty("assets").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("state").GetString().Should().Be("Current");
        row.GetProperty("displayName").GetString().Should().Be("Synthetic building");
        row.GetProperty("current").GetProperty("value").GetString().Should().Be("1000");
        register.RootElement.GetProperty("canRecord").GetBoolean().Should().BeTrue();
        register.RootElement.GetProperty("canAddAsset").GetBoolean().Should().BeTrue();

        var valuation = row.GetProperty("current").GetProperty("valuationId").GetGuid();
        var document = await client.GetAsync($"{assets}/{id}/valuations/{valuation}/document");
        document.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        document.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await document.Content.ReadAsStringAsync()).Should().Be("Synthetic appraisal");

        client.DefaultRequestHeaders.Add("X-Test-Company", "company-b");
        (await client.GetAsync($"{assets}/{id}/valuations/{valuation}/document")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/workstation/family-office/{Guid.NewGuid()}/private-assets")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Endpoints_KeepReadersFromWriting_AndHideAssetsOutsideTheCallersGrant()
    {
        var household = await Household.CreateAsync(_clock.Now);
        var id = await household.AddAsync("Synthetic building");
        var recorded = await Service().RecordAsync(Scope, id, "owner", Value("1000"));
        var assets = $"/api/workstation/family-office/{household.ClientId}/private-assets";

        await using (var app = await AppAsync(household, UserPermission.ViewPrivateCapitalRecords))
        {
            var reader = app.GetTestClient();
            using var register = JsonDocument.Parse(await reader.GetStringAsync(assets));
            register.RootElement.GetProperty("canRecord").GetBoolean().Should().BeFalse();
            register.RootElement.GetProperty("canAddAsset").GetBoolean().Should().BeFalse();
            (await reader.PostAsJsonAsync($"{assets}/{id}/valuations", Value("2000", "2026-12-02"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reader.PostAsJsonAsync(assets, new AddPrivateAssetRequest(Guid.NewGuid(), household.ClientId, "New"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        await using (var app = await AppAsync(household, UserPermission.ManagePrivateCapitalRecords, granted: false))
        {
            var outsider = app.GetTestClient();
            using var register = JsonDocument.Parse(await outsider.GetStringAsync(assets));
            register.RootElement.GetProperty("assets").EnumerateArray().Should().BeEmpty();
            register.RootElement.GetProperty("withheldCount").GetInt32().Should().Be(1);
            (await outsider.PostAsJsonAsync($"{assets}/{id}/valuations", Value("2000", "2026-12-02"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await outsider.GetAsync($"{assets}/{id}/valuations/{recorded.ValuationId}/document")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using (var app = await AppAsync(household, UserPermission.ManagePrivateCapitalRecords, person: false))
        {
            var key = app.GetTestClient();
            (await key.PostAsJsonAsync($"{assets}/{id}/valuations", Value("2000", "2026-12-02"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        (await StandingAsync(id)).History.Should().ContainSingle();
    }

    private async Task<WebApplication> AppAsync(Household household, UserPermission permissions, bool granted = true, bool person = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMutationRateLimiter();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton(Service());
        builder.Services.AddSingleton<IFundStructureService>(household.Structure);
        builder.Services.AddSingleton(new FamilyOfficeReadService(household.Structure, household.Accounts, timeProvider: _clock));
        builder.Services.AddSingleton<IScopedAuthorizationService>(new Grants(granted));
        var app = builder.Build();
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = context.Request.Headers["X-Test-Company"].FirstOrDefault() ?? "company-a";
            if (!person)
                context.Items[ApiKeyMiddleware.ApiKeyPrincipalKey] = true;
            await next(context);
        });
        app.MapWorkstationEndpoints(new(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    private sealed class Household(InMemoryFundStructureService structure, InMemoryFundAccountService accounts, Guid client, DateTimeOffset now)
    {
        public Guid ClientId => client;
        public InMemoryFundStructureService Structure => structure;
        public InMemoryFundAccountService Accounts => accounts;

        /// <summary>One account with 100 of cash and 400 of securities.</summary>
        public static async Task<Household> CreateAsync(DateTimeOffset now)
        {
            var accounts = new InMemoryFundAccountService();
            var structure = new InMemoryFundStructureService(accounts);
            var (organization, business, client, portfolio, account) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var start = now.AddYears(-1);
            await structure.CreateOrganizationAsync(new(organization, "ORG", "Office", "USD", start, "test"));
            await structure.CreateBusinessAsync(new(business, organization, BusinessKindDto.Hybrid, "BUS", "Office", "USD", start, "test"));
            await structure.CreateClientAsync(new(client, business, "CLI", "Household", "USD", start, "test", ClientSegmentKind: ClientSegmentKind.FamilyOffice));
            await structure.CreateInvestmentPortfolioAsync(new(portfolio, business, "PORT", "Portfolio", "USD", start, "test", ClientId: client));
            await accounts.CreateAccountAsync(new(account, AccountTypeDto.Custody, "ACCT", "Custody", "USD", start, "test", PortfolioId: portfolio.ToString("D")));
            await accounts.RecordBalanceSnapshotAsync(new(account, DateOnly.FromDateTime(now.UtcDateTime), "USD", 100m, "custodian",
                SecuritiesMarketValue: 400m, ExternalReference: "statement"));
            return new Household(structure, accounts, client, now);
        }

        public async Task<Guid> AddAsync(string name)
        {
            var id = Guid.NewGuid();
            await structure.AssignNodeAsync(new(id, client, FamilyOfficeReadService.PrivateAssetAssignmentType, name, now.AddDays(-1), "test"));
            return id;
        }

        public Task<FamilyOfficeOverviewDto> ReadAsync(TimeProvider clock, PrivateAssetValuationService valuations)
            => ReadAsync(clock, (ids, ct) => valuations.ReadAsync(Scope, ids, ct));

        public Task<FamilyOfficeOverviewDto> ReadAsync(TimeProvider clock, PrivateAssetValuationReader reader)
            => new FamilyOfficeReadService(structure, accounts, timeProvider: clock, privateValuations: reader).GetOverviewAsync();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Grants(bool allowed) : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(string actor, UserPermission requiredPermission,
            AccessScopeKindDto scopeKind, Guid? scopeId, UserPermission globalPermissions, CancellationToken ct = default)
            => Task.FromResult(new ScopedAuthorizationDecisionDto(allowed, actor, requiredPermission, scopeKind, scopeId, "Synthetic grant."));
    }
}
