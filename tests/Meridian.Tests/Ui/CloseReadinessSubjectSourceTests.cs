using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Tenancy;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class CloseReadinessSubjectSourceTests
{
    [Theory]
    [InlineData(FundStructureNodeKindDto.Account)]
    [InlineData(FundStructureNodeKindDto.Entity)]
    [InlineData(FundStructureNodeKindDto.Fund)]
    [InlineData(FundStructureNodeKindDto.Sleeve)]
    [InlineData(FundStructureNodeKindDto.Vehicle)]
    public async Task RetainedMembership_BindsAccountAndEntityToBook(FundStructureNodeKindDto kind)
    {
        var account = Account();
        var nodeId = kind switch
        {
            FundStructureNodeKindDto.Account => account.AccountId,
            FundStructureNodeKindDto.Entity => account.EntityId!.Value,
            FundStructureNodeKindDto.Fund => account.FundId!.Value,
            FundStructureNodeKindDto.Sleeve => account.SleeveId!.Value,
            _ => account.VehicleId!.Value
        };
        var (service, scope) = Create(account, kind, nodeId);
        var subject = await service.GetSubjectAsync(scope);
        subject!.Status.Should().Be("Ready");
        subject.Scope.Should().Be(scope);
        subject.RecordIds.Should().Contain(account.AccountId.ToString("D"));
        subject.EvidenceVersion.Should().HaveLength(64);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("entity")]
    [InlineData("fund")]
    [InlineData("inactive")]
    [InlineData("expired")]
    [InlineData("unknown-node")]
    public async Task IncorrectOwnership_BlocksThenRetainedRepairRestoresSubject(string defect)
    {
        var retained = Account();
        var current = defect switch
        {
            "account" => retained with { AccountId = Guid.NewGuid() },
            "entity" => retained with { EntityId = Guid.NewGuid() },
            "fund" => retained with { FundId = Guid.NewGuid() },
            "inactive" => retained with { IsActive = false },
            "expired" => retained with { EffectiveTo = DateTimeOffset.UtcNow.AddDays(-1) },
            _ => retained
        };
        var book = new LedgerBookDto(Guid.NewGuid(), "named-fund", retained.FundId!.Value,
            defect == "unknown-node" ? FundStructureNodeKindDto.Organization : FundStructureNodeKindDto.Fund,
            "Primary", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var scope = new CloseReadinessScopeDto(book.FundProfileId, book.LedgerBookId, retained.AccountId,
            retained.EntityId!.Value.ToString("D"), "2026-06");
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(retained.AccountId, Arg.Any<CancellationToken>()).Returns(_ => current);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(_ => book);
        books.GetBookAsOfAsync(book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(_ => book);
        var service = new CloseReadinessSubjectSource(books, accounts);

        var blocked = await service.GetSubjectAsync(scope);
        blocked!.Status.Should().Be("ScopeMismatch");
        current = retained;
        book = book with { FundStructureNodeKind = FundStructureNodeKindDto.Fund };
        var repaired = await service.GetSubjectAsync(scope);
        repaired!.Status.Should().Be("Ready");
        repaired.EvidenceVersion.Should().NotBe(blocked.EvidenceVersion);
    }

    [Fact]
    public async Task MissingAccount_DoesNotAttestEchoedCallerScope()
    {
        var account = Account();
        var (service, scope) = Create(account, FundStructureNodeKindDto.Account, account.AccountId);
        (await service.GetSubjectAsync(scope with { FundAccountId = Guid.NewGuid() })).Should().BeNull();
        (await new CloseReadinessSubjectSource().GetSubjectAsync(scope)).Should().BeNull();
    }

    [Fact]
    public async Task Navigation_RequiresCurrentOwnerAndUnambiguousLedgerPeriod()
    {
        var account = Account();
        var book = new LedgerBookDto(Guid.NewGuid(), "named-fund", account.AccountId, FundStructureNodeKindDto.Account,
            "Primary", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var period = new LedgerPeriodDto(Guid.NewGuid(), book.LedgerBookId, 2026, 6, "June", new(2026, 6, 1),
            new(2026, 6, 30), LedgerPeriodStatusDto.SoftClosed, DateTimeOffset.UnixEpoch, null, 4);
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(account.AccountId, Arg.Any<CancellationToken>()).Returns(account);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(book.FundProfileId, "tenant", "company"));
        var subject = new OperationsCloseSubjectReader(books, accounts, tenancy);
        Task<OperationsCloseSubjectDto?> Read(string tenant = "tenant", string company = "company") =>
            subject.ReadAsync(book.LedgerBookId, account.AccountId, "June", Guid.NewGuid(), null, tenant, company, CancellationToken.None);

        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<LedgerPeriodDto>>([period]));
        (await Read("other")).Should().BeNull();
        (await Read(company: "other")).Should().BeNull();
        var verified = await Read();
        verified!.Scope.EntityId.Should().Be(account.EntityId!.Value.ToString("D"));
        verified.LedgerStatus.Should().Be(LedgerPeriodStatusDto.SoftClosed);
        verified.CanonicalPeriodId.Should().Be(period.PeriodId);
        (await Read(company: "COMPANY")).Should().NotBeNull();
        verified.Certification.Should().BeNull();
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<LedgerPeriodDto>>([period, period with { PeriodId = Guid.NewGuid() }]));
        (await Read()).Should().BeNull();
    }

    [Fact]
    public async Task AnEntityBookCannotAcceptAnAccountFromAnotherFund()
    {
        var account = Account();
        var (service, scope) = Create(account, FundStructureNodeKindDto.Entity, account.EntityId!.Value, Guid.NewGuid().ToString("D"));
        (await service.GetSubjectAsync(scope))!.Status.Should().Be("ScopeMismatch");
    }

    private static (CloseReadinessSubjectSource Service, CloseReadinessScopeDto Scope) Create(
        AccountSummaryDto account, FundStructureNodeKindDto kind, Guid nodeId, string fund = "named-fund")
    {
        var book = new LedgerBookDto(Guid.NewGuid(), fund, nodeId, kind, "Primary", "USD",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(account.AccountId, Arg.Any<CancellationToken>()).Returns(account);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        books.GetBookAsOfAsync(book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(book);
        return (new(books, accounts),
            new(book.FundProfileId, book.LedgerBookId, account.AccountId, account.EntityId!.Value.ToString("D"), "2026-06"));
    }

    private static AccountSummaryDto Account()
        => new(Guid.NewGuid(), default, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "ACCT", "Operating account", "USD", "Custodian", true, DateTimeOffset.UtcNow.AddYears(-1),
            null, null, "primary-book", null, null);
}
