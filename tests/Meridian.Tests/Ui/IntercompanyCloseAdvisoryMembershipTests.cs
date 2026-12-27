using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class IntercompanyCloseAdvisoryMembershipTests
{
    [Theory]
    [InlineData(FundStructureNodeKindDto.Entity)]
    [InlineData(FundStructureNodeKindDto.Account)]
    [InlineData(FundStructureNodeKindDto.Fund)]
    [InlineData(FundStructureNodeKindDto.Sleeve)]
    [InlineData(FundStructureNodeKindDto.Vehicle)]
    public async Task RetainedBookMembershipPassesLegalEntityToNativeMonitor(FundStructureNodeKindDto kind)
    {
        using var fixture = new Fixture(kind);
        var result = await fixture.RunAsync();

        Assert.Equal("Partial", result.Status); // No reviewed lifecycle baseline is invented.
        Assert.Contains(result.Findings, x => x.Code == "intercompany.lifecycle.unknown" && x.EntityId == fixture.EntityId);
        Assert.Equal(fixture.EntityId, fixture.CapturedRequest!.EntityId);
        Assert.Equal(fixture.Book.LedgerBookId, fixture.CapturedRequest.LedgerBookId);
        Assert.Equal(fixture.Period.EndDate, result.AsOf);
        Assert.Null(result.BalanceSchedule);
        Assert.Equal(30, result.ExpiryHorizonDays);
        Assert.Contains(result.SourceVersions, x => x.SourceKind == "ledger-book" && x.SourceId == fixture.Book.LedgerBookId.ToString("D"));
        _ = fixture.Agreements.Received(2).ListAsync(new(Fixture.Tenant, Fixture.Actor),
            Arg.Is<IntercompanyAgreementQueryDto>(q => q.EntityId == fixture.EntityId && q.AsOf == fixture.Period.EndDate),
            Arg.Any<CancellationToken>());
        _ = (kind == FundStructureNodeKindDto.Entity ? fixture.Accounts.DidNotReceive() : fixture.Accounts.Received(1))
            .GetAccountAsync(fixture.Account.AccountId, Arg.Any<CancellationToken>());
        Assert.False(fixture.Http.Items.ContainsKey(HttpContextIntercompanyAgreementAccessAuthority.RequiredPermissionKey));
    }

    [Theory]
    [InlineData(FundStructureNodeKindDto.Account)]
    [InlineData(FundStructureNodeKindDto.Fund)]
    [InlineData(FundStructureNodeKindDto.Sleeve)]
    [InlineData(FundStructureNodeKindDto.Vehicle)]
    public async Task UnrelatedRetainedAccountMembershipCannotAuthorizeBook(FundStructureNodeKindDto kind)
    {
        using var fixture = new Fixture(kind);
        fixture.Account = fixture.Account with
        {
            AccountId = Guid.NewGuid(),
            FundId = Guid.NewGuid(),
            SleeveId = Guid.NewGuid(),
            VehicleId = Guid.NewGuid()
        };
        AssertUnavailable(await fixture.RunAsync());
        fixture.Monitor.ReceivedCalls().Should().BeEmpty();
        fixture.Schedules.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("owner-tenant")]
    [InlineData("owner-company")]
    [InlineData("caller-tenant")]
    [InlineData("caller-company")]
    [InlineData("fund")]
    [InlineData("period-book")]
    [InlineData("entity")]
    public async Task ForgedScopeOrOwnershipIsUnavailableBeforeMonitoring(string defect)
    {
        using var fixture = new Fixture(FundStructureNodeKindDto.Sleeve);
        switch (defect)
        {
            case "owner-tenant":
                fixture.Owner = fixture.Owner with { TenantId = "other-tenant" };
                break;
            case "owner-company":
                fixture.Owner = fixture.Owner with { CompanyId = "other-company" };
                break;
            case "caller-tenant":
                fixture.Http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "other-tenant";
                break;
            case "caller-company":
                fixture.Http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "other-company";
                break;
            case "fund":
                fixture.Scope = fixture.Scope with { FundProfileId = "other-fund" };
                break;
            case "period-book":
                fixture.Period = fixture.Period with { LedgerBookId = Guid.NewGuid() };
                break;
            case "entity":
                fixture.Scope = fixture.Scope with { EntityId = Guid.NewGuid().ToString("D") };
                break;
        }
        AssertUnavailable(await fixture.RunAsync());
        fixture.Monitor.ReceivedCalls().Should().BeEmpty();
        fixture.Schedules.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("expired")]
    [InlineData("missing-account")]
    [InlineData("missing-book")]
    [InlineData("missing-account-selection")]
    [InlineData("missing-resolver")]
    [InlineData("subject-scope")]
    [InlineData("subject-status")]
    [InlineData("subject-version")]
    public async Task MissingOrIncompleteMembershipAuthorityIsUnavailable(string defect)
    {
        using var fixture = new Fixture(FundStructureNodeKindDto.Vehicle, registerSubject: defect != "missing-resolver");
        switch (defect)
        {
            case "inactive":
                fixture.Account = fixture.Account with { IsActive = false };
                break;
            case "expired":
                fixture.Account = fixture.Account with { EffectiveTo = DateTimeOffset.UtcNow.AddDays(-1) };
                break;
            case "missing-account":
                fixture.MissingAccount = true;
                break;
            case "missing-book":
                fixture.MissingSubjectBook = true;
                break;
            case "missing-account-selection":
                fixture.Scope = fixture.Scope with { FundAccountId = null };
                break;
            case "subject-scope":
                fixture.TransformSubject = x => x with { Scope = x.Scope with { EntityId = Guid.NewGuid().ToString("D") } };
                break;
            case "subject-status":
                fixture.TransformSubject = x => x with { Status = "Unavailable" };
                break;
            case "subject-version":
                fixture.TransformSubject = x => x with { EvidenceVersion = "" };
                break;
        }
        AssertUnavailable(await fixture.RunAsync());
        fixture.Monitor.ReceivedCalls().Should().BeEmpty();
        fixture.Schedules.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("missing-entity-book")]
    [InlineData("denied-reporting-grant")]
    [InlineData("entity-other-tenant")]
    [InlineData("unpartitioned-authority")]
    public async Task ValidMembershipCannotReplaceNativeEntityAuthority(string defect)
    {
        using var fixture = new Fixture(FundStructureNodeKindDto.Account);
        switch (defect)
        {
            case "missing-entity-book":
                fixture.EntityBookAvailable = false;
                break;
            case "denied-reporting-grant":
                fixture.EntityReportAllowed = false;
                break;
            case "entity-other-tenant":
                fixture.EntityTenant = "other-tenant";
                break;
            case "unpartitioned-authority":
                fixture.Partitioned = false;
                break;
        }
        AssertUnavailable(await fixture.RunAsync());
        Assert.NotNull(fixture.CapturedRequest);
        fixture.Agreements.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(FundStructureNodeKindDto.Organization)]
    [InlineData(FundStructureNodeKindDto.Entity)]
    public async Task UnsupportedOrDifferentEntityBookCannotBorrowAccountMembership(FundStructureNodeKindDto kind)
    {
        using var fixture = new Fixture(kind);
        fixture.Scope = fixture.Scope with { EntityId = Guid.NewGuid().ToString("D") };
        AssertUnavailable(await fixture.RunAsync());
        fixture.Monitor.ReceivedCalls().Should().BeEmpty();
        fixture.Accounts.ReceivedCalls().Should().BeEmpty();
    }

    private static void AssertUnavailable(IntercompanyObligationMonitorDto result)
    {
        Assert.Equal("Unavailable", result.Status);
        Assert.False(result.IsComplete);
        Assert.Null(result.BalanceSchedule);
        Assert.Empty(result.Guarantees);
        Assert.Empty(result.SourceVersions);
        Assert.DoesNotContain(result.Findings, x => x.Message.Contains("other-", StringComparison.Ordinal));
    }

    private sealed class Fixture : IDisposable
    {
        public const string Tenant = "tenant-a";
        public const string Company = "company-a";
        public const string Actor = "operator-a";
        public Guid EntityId { get; } = Guid.NewGuid();
        public AccountSummaryDto Account { get; set; }
        public LedgerBookRecord Book { get; }
        public LedgerAccountingPeriod Period { get; set; }
        public FundProfileOwnership Owner { get; set; }
        public CloseReadinessScopeDto Scope { get; set; }
        public bool MissingAccount { get; set; }
        public bool MissingSubjectBook { get; set; }
        public bool EntityBookAvailable { get; set; } = true;
        public bool EntityReportAllowed { get; set; } = true;
        public string EntityTenant { get; set; } = Tenant;
        public bool Partitioned { get; set; } = true;
        public Func<CloseReadinessSubjectDto, CloseReadinessSubjectDto> TransformSubject { get; set; } = x => x;
        public DefaultHttpContext Http { get; } = new();
        public IAccountQueryService Accounts { get; } = Substitute.For<IAccountQueryService>();
        public IIntercompanyBalanceScheduleSource Schedules { get; } = Substitute.For<IIntercompanyBalanceScheduleSource>();
        public IIntercompanyAgreementService Agreements { get; } = Substitute.For<IIntercompanyAgreementService>();
        public IIntercompanyObligationMonitorService Monitor { get; } = Substitute.For<IIntercompanyObligationMonitorService>();
        public IntercompanyObligationMonitorRequestDto? CapturedRequest { get; private set; }
        private readonly ServiceProvider _services;
        private readonly IntercompanyCloseAdvisorySource _adapter;

        public Fixture(FundStructureNodeKindDto kind, bool registerSubject = true)
        {
            var now = DateTimeOffset.UtcNow;
            Account = new(Guid.NewGuid(), default, EntityId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                "SYNTHETIC", "Synthetic account", "USD", "Synthetic custodian", true, now.AddYears(-1), null, null, null, null, null);
            var accountId = Account.AccountId;
            var nodeId = kind switch
            {
                FundStructureNodeKindDto.Entity => EntityId,
                FundStructureNodeKindDto.Account => accountId,
                FundStructureNodeKindDto.Fund => Account.FundId!.Value,
                FundStructureNodeKindDto.Sleeve => Account.SleeveId!.Value,
                FundStructureNodeKindDto.Vehicle => Account.VehicleId!.Value,
                _ => Guid.NewGuid()
            };
            Book = new(Guid.NewGuid(), "fund-a", nodeId, kind, "Synthetic primary book", "USD", now, now);
            Period = new(Guid.NewGuid(), Book.LedgerBookId, 2026, 11, "November", new(2026, 11, 1), new(2026, 11, 30), "Open", now, null, 1);
            Owner = new(Book.FundProfileId, Tenant, Company);
            Scope = new(Book.FundProfileId, Book.LedgerBookId, accountId, EntityId.ToString("D"), Period.PeriodId.ToString("D"));
            var journals = Substitute.For<ILedgerJournalStore>();
            journals.GetLedgerBookAsync(Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Book);
            journals.GetPeriodAsync(Period.PeriodId, Arg.Any<CancellationToken>()).Returns(_ => Period);
            var entityBook = Book with { LedgerBookId = Guid.NewGuid(), FundStructureNodeId = EntityId, FundStructureNodeKind = FundStructureNodeKindDto.Entity };
            journals.ListLedgerBooksAsync(Book.FundProfileId, null, FundStructureNodeKindDto.Entity, Arg.Any<CancellationToken>())
                .Returns(_ => EntityBookAvailable ? [entityBook] : []);
            var ownership = Substitute.For<IFundProfileTenancyRegistry>();
            ownership.ResolveAsync(Book.FundProfileId, Arg.Any<CancellationToken>()).Returns(_ => Owner);
            var books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(_ => MissingSubjectBook ? null :
                new LedgerBookDto(Book.LedgerBookId, Book.FundProfileId, nodeId, kind, Book.DisplayName, Book.BaseCurrency, now, now));
            Accounts.GetAccountAsync(accountId, Arg.Any<CancellationToken>()).Returns(_ => MissingAccount ? null : Account);
            var nativeSubjects = new CloseReadinessSubjectSource(books, Accounts);
            var subjects = Substitute.For<ICloseReadinessSubjectSource>();
            subjects.GetSubjectAsync(Arg.Any<CloseReadinessScopeDto>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    var scope = callInfo.ArgAt<CloseReadinessScopeDto>(0);
                    var ct = callInfo.ArgAt<CancellationToken>(1);
                    var subject = await nativeSubjects.GetSubjectAsync(scope, ct);
                    return subject is null ? null : TransformSubject(subject);
                });
            var structure = Substitute.For<IFundStructureStore>();
            structure.GetNodeTenantsAsync(Arg.Any<CancellationToken>()).Returns(_ => new FundStructureTenantMap(Partitioned, new Dictionary<Guid, string> { [EntityId] = EntityTenant }));
            var authorization = Substitute.For<IScopedAuthorizationService>();
            authorization.AuthorizeManyAsync(Actor, UserPermission.ViewLedgerReports, AccessScopeKindDto.LegalEntity,
                Arg.Any<IReadOnlyCollection<Guid>>(), UserPermission.ViewLedgerReports, Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var actor = callInfo.ArgAt<string>(0);
                    var permission = callInfo.ArgAt<UserPermission>(1);
                    var scope = callInfo.ArgAt<AccessScopeKindDto>(2);
                    var ids = callInfo.ArgAt<IReadOnlyCollection<Guid>>(3);
                    return (IReadOnlyDictionary<Guid, ScopedAuthorizationDecisionDto>)ids.ToDictionary(id => id,
                        id => new ScopedAuthorizationDecisionDto(EntityReportAllowed && id == EntityId, actor, permission, scope, id, "Synthetic reporting decision"));
                });
            var accessor = new HttpContextAccessor { HttpContext = Http };
            var access = new HttpContextIntercompanyAgreementAccessAuthority(accessor, structure);
            Schedules.GetAsync(Tenant, Company, Book.FundProfileId, Book.LedgerBookId, Period.EndDate, Arg.Any<CancellationToken>())
                .Returns(new IntercompanyBalanceScheduleDto(Tenant, Company, Book.FundProfileId, Book.LedgerBookId, Period.EndDate, true, [], [], "synthetic-source"));
            Agreements.ListAsync(new(Tenant, Actor), Arg.Any<IntercompanyAgreementQueryDto>(), Arg.Any<CancellationToken>())
                .Returns(new IntercompanyAgreementListDto([], null));
            var lifecycle = Substitute.For<IEntityLifecycleService>();
            lifecycle.GetAsync(EntityId, null, Arg.Any<CancellationToken>()).Returns((EntityLifecycleRevisionDto?)null);
            var nativeMonitor = new IntercompanyObligationMonitorService(Schedules, Agreements, lifecycle, journals, access);
            Monitor.EvaluateAsync(new(Tenant, Actor), Company, Arg.Any<IntercompanyObligationMonitorRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var context = callInfo.ArgAt<IntercompanyAgreementCallContext>(0);
                    var company = callInfo.ArgAt<string?>(1);
                    var request = callInfo.ArgAt<IntercompanyObligationMonitorRequestDto>(2);
                    var ct = callInfo.ArgAt<CancellationToken>(3);
                    CapturedRequest = request;
                    return nativeMonitor.EvaluateAsync(context, company, request, ct);
                });
            var services = new ServiceCollection();
            services.AddSingleton<IHttpContextAccessor>(accessor);
            services.AddSingleton(journals);
            services.AddSingleton(ownership);
            services.AddSingleton(Monitor);
            services.AddSingleton(authorization);
            if (registerSubject)
                services.AddSingleton(subjects);
            _services = services.BuildServiceProvider();
            Http.RequestServices = _services;
            Http.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            Http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            Http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            Http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewLedgerReports;
            _adapter = new(_services);
        }

        public Task<IntercompanyObligationMonitorDto> RunAsync() => _adapter.GetAsync(Scope, Tenant, Company);
        public void Dispose() => _services.Dispose();
    }
}
