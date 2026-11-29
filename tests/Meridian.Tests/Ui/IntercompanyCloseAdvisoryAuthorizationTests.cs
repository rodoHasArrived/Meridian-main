using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Tests.TestSupport;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class IntercompanyCloseAdvisoryAuthorizationTests
{
    [Fact]
    public async Task CloseReaderWithoutLedgerPermissionNeverReadsAccountingAdvisories()
    {
        using var fixture = new Fixture(UserPermission.ViewSecurityMaster | UserPermission.ManageCompliance);
        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);
        Assert.Equal("Unavailable", result.Status);
        Assert.Null(result.BalanceSchedule);
        Assert.Empty(result.Guarantees);
        Assert.DoesNotContain("Sensitive", Assert.Single(result.Findings).Message);
        fixture.Monitor.ReceivedCalls().Should().BeEmpty();
        fixture.Journals.ReceivedCalls().Should().BeEmpty();
        fixture.Ownership.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task UnconfirmedReciprocalBalancesJoinTheAdvisoryAsWarnings_WithoutChangingItsStatus()
    {
        using var confirmations = await IntercompanyBalanceConfirmationFixture.CreateAsync();
        using var fixture = new Fixture(UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports,
            IntercompanyBalanceConfirmationFixture.LenderBook, confirmations.Service);
        fixture.Grant = (_, _) => true;
        fixture.UseActualScopedAuthority();

        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);

        Assert.Equal(("Current", true), (result.Status, result.IsComplete));
        var finding = Assert.Single(result.Findings, item => item.Code.StartsWith("intercompany.confirmation.", StringComparison.Ordinal));
        Assert.Equal(("intercompany.confirmation.not-proposed", "Warning"), (finding.Code, finding.Severity));
        Assert.Equal(IntercompanyBalanceConfirmationFixture.LenderBook, finding.LedgerBookId);
        Assert.Contains(IntercompanyBalanceConfirmationFixture.Profile.ToString("D"), finding.Message);
    }

    [Fact]
    public async Task UnreadableConfirmationStatusIsReportedAsOneUnavailableWarning()
    {
        using var confirmations = await IntercompanyBalanceConfirmationFixture.CreateAsync();
        // The close book is not one the confirmation authority can resolve, so its status cannot be read.
        using var fixture = new Fixture(UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports, confirmations: confirmations.Service);
        fixture.Grant = (_, _) => true;
        fixture.UseActualScopedAuthority();

        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);

        Assert.Equal("Current", result.Status);
        Assert.Equal("intercompany.confirmation.unavailable",
            Assert.Single(result.Findings, item => item.Code.StartsWith("intercompany.confirmation.", StringComparison.Ordinal)).Code);
    }

    [Fact]
    public async Task ComplianceGrantCannotSubstituteForDeniedLedgerReportingScope()
    {
        using var fixture = new Fixture(UserPermission.ViewSecurityMaster | UserPermission.ManageCompliance | UserPermission.ViewLedgerReports);
        fixture.Grant = (permission, _) => permission == UserPermission.ManageCompliance;
        fixture.UseActualScopedAuthority();
        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);
        Assert.Equal("Unavailable", result.Status);
        Assert.Null(result.BalanceSchedule);
        Assert.DoesNotContain(result.Findings, finding => finding.Message.Contains("Sensitive", StringComparison.Ordinal));
        _ = fixture.Authorization.DidNotReceive().AuthorizeManyAsync(Fixture.Actor, UserPermission.ManageCompliance,
            AccessScopeKindDto.LegalEntity, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<UserPermission>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EitherReportingPermissionCanAuthorizeAUserHoldingBothGlobalPermissions()
    {
        using var fixture = new Fixture(UserPermission.ViewSecurityMaster | UserPermission.ManageCompliance |
            UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports);
        fixture.Grant = (permission, _) => permission == UserPermission.ManageLedgerReports;
        fixture.Http.Items[HttpContextIntercompanyAgreementAccessAuthority.RequiredPermissionKey] = UserPermission.ManageCompliance;
        fixture.UseActualScopedAuthority();
        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);
        Assert.Equal("Current", result.Status);
        Assert.Equal(fixture.Period.EndDate, result.AsOf);
        Assert.Null(result.BalanceSchedule); // The close summary never includes the accounting schedule.
        Assert.Contains(result.Findings, finding => finding.Code == "synthetic.expiring");
        Assert.Equal(new IntercompanyAgreementCallContext(Fixture.Tenant, Fixture.Actor), fixture.CapturedContext);
        Assert.Equal(Fixture.Company, fixture.CapturedCompany);
        Assert.Equal(fixture.Book.LedgerBookId, fixture.CapturedRequest!.LedgerBookId);
        Assert.Equal(UserPermission.ManageCompliance,
            fixture.Http.Items[HttpContextIntercompanyAgreementAccessAuthority.RequiredPermissionKey]);
    }

    [Fact]
    public async Task ReportingGrantsUnionAcrossBothPartiesWithoutUsingOtherPermissions()
    {
        using var fixture = new Fixture(UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports);
        fixture.Grant = (permission, entity) => permission == UserPermission.ViewLedgerReports && entity == fixture.EntityId
            || permission == UserPermission.ManageLedgerReports && entity == fixture.CounterpartyId;
        fixture.UseActualScopedAuthority();
        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);
        Assert.Equal("Current", result.Status);
        Assert.False(fixture.Http.Items.ContainsKey(HttpContextIntercompanyAgreementAccessAuthority.RequiredPermissionKey));
    }

    [Fact]
    public async Task ReportingAdminOverrideStillCannotCrossTenantEntityOwnership()
    {
        using var fixture = new Fixture(UserPermission.AdminMaintenance);
        fixture.Structure.GetNodeTenantsAsync(Arg.Any<CancellationToken>()).Returns(new FundStructureTenantMap(true, new Dictionary<Guid, string>
        { [fixture.EntityId] = Fixture.Tenant, [fixture.CounterpartyId] = "another-tenant" }));
        fixture.UseActualScopedAuthority();
        var result = await fixture.Adapter.GetAsync(fixture.Scope, Fixture.Tenant, Fixture.Company);
        Assert.Equal("Unavailable", result.Status);
        Assert.Null(result.BalanceSchedule);
    }

    private sealed class Fixture : IDisposable
    {
        public const string Tenant = "tenant-a";
        public const string Company = "company-a";
        public const string Actor = "operator-a";
        public Guid EntityId { get; } = Guid.NewGuid();
        public Guid CounterpartyId { get; } = Guid.NewGuid();
        public DefaultHttpContext Http { get; } = new();
        public ILedgerJournalStore Journals { get; } = Substitute.For<ILedgerJournalStore>();
        public IFundProfileTenancyRegistry Ownership { get; } = Substitute.For<IFundProfileTenancyRegistry>();
        public IIntercompanyObligationMonitorService Monitor { get; } = Substitute.For<IIntercompanyObligationMonitorService>();
        public IFundStructureStore Structure { get; } = Substitute.For<IFundStructureStore>();
        public IScopedAuthorizationService Authorization { get; } = Substitute.For<IScopedAuthorizationService>();
        public Func<UserPermission, Guid, bool> Grant { get; set; } = (_, _) => false;
        public LedgerBookRecord Book { get; }
        public LedgerAccountingPeriod Period { get; }
        public IntercompanyCloseAdvisorySource Adapter { get; }
        public HttpContextIntercompanyAgreementAccessAuthority Access { get; }
        public IntercompanyAgreementCallContext? CapturedContext { get; private set; }
        public string? CapturedCompany { get; private set; }
        public IntercompanyObligationMonitorRequestDto? CapturedRequest { get; private set; }
        private readonly ServiceProvider _services;
        public CloseReadinessScopeDto Scope => new(Book.FundProfileId, Book.LedgerBookId, Guid.NewGuid(),
            EntityId.ToString("D"), Period.PeriodId.ToString("D"));

        public Fixture(UserPermission permissions, Guid? bookId = null, IntercompanyBalanceConfirmationService? confirmations = null)
        {
            var now = DateTimeOffset.Parse("2026-11-13T00:00:00Z");
            Book = new(bookId ?? Guid.NewGuid(), "fund-a", EntityId, FundStructureNodeKindDto.Entity, "Synthetic source", "USD", now, now);
            Period = new(Guid.NewGuid(), Book.LedgerBookId, 2026, 11, "November", new(2026, 11, 1), new(2026, 11, 30), "Open", now, null, 1);
            var accessor = new HttpContextAccessor { HttpContext = Http };
            var services = new ServiceCollection();
            services.AddSingleton<IHttpContextAccessor>(accessor);
            services.AddSingleton(Journals);
            services.AddSingleton(Ownership);
            services.AddSingleton(Monitor);
            services.AddSingleton(Authorization);
            if (confirmations is not null)
                services.AddSingleton(confirmations);
            _services = services.BuildServiceProvider();
            Http.RequestServices = _services;
            Http.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            Http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            Http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            Http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            Structure.GetNodeTenantsAsync(Arg.Any<CancellationToken>()).Returns(new FundStructureTenantMap(true, new Dictionary<Guid, string> { [EntityId] = Tenant, [CounterpartyId] = Tenant }));
            Authorization.AuthorizeManyAsync(Actor, Arg.Any<UserPermission>(), AccessScopeKindDto.LegalEntity,
                Arg.Any<IReadOnlyCollection<Guid>>(), permissions, Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var actor = callInfo.ArgAt<string>(0);
                    var permission = callInfo.ArgAt<UserPermission>(1);
                    var kind = callInfo.ArgAt<AccessScopeKindDto>(2);
                    var entities = callInfo.ArgAt<IReadOnlyCollection<Guid>>(3);
                    return (IReadOnlyDictionary<Guid, ScopedAuthorizationDecisionDto>)entities.ToDictionary(id => id,
                        id => new ScopedAuthorizationDecisionDto(Grant(permission, id), actor, permission, kind, id, "Synthetic scoped decision"));
                });
            Access = new(accessor, Structure);
            Adapter = new(_services);
        }

        public void UseActualScopedAuthority()
        {
            Journals.GetLedgerBookAsync(Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Book);
            Journals.GetPeriodAsync(Period.PeriodId, Arg.Any<CancellationToken>()).Returns(Period);
            Ownership.ResolveAsync(Book.FundProfileId, Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(Book.FundProfileId, Tenant, Company));
            Monitor.EvaluateAsync(Arg.Any<IntercompanyAgreementCallContext>(), Company,
                Arg.Any<IntercompanyObligationMonitorRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    var context = callInfo.ArgAt<IntercompanyAgreementCallContext>(0);
                    var company = callInfo.ArgAt<string?>(1);
                    var request = callInfo.ArgAt<IntercompanyObligationMonitorRequestDto>(2);
                    var ct = callInfo.ArgAt<CancellationToken>(3);
                    CapturedContext = context;
                    CapturedCompany = company;
                    CapturedRequest = request;
                    var allowed = await Access.CanAccessEntitiesAsync(context, [EntityId, CounterpartyId], ct);
                    return allowed ? new IntercompanyObligationMonitorDto(request.AsOf, 30, DateTimeOffset.UtcNow, "Current", true,
                        "synthetic-source", [], [new("synthetic.expiring", "Warning", "Sensitive accounting-derived agreement finding")],
                        new(Tenant, Company, Book.FundProfileId, Book.LedgerBookId, request.AsOf, true, [], [], "source"), [])
                        : new(request.AsOf, 30, DateTimeOffset.UtcNow, "Unavailable", false, "", [], [], null, []);
                });
        }
        public void Dispose() => _services.Dispose();
    }
}
