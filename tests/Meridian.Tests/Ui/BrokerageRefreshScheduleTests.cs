using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class BrokerageRefreshScheduleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("broker-refresh-").FullName;
    private readonly IAccountQueryService _accounts = Substitute.For<IAccountQueryService>();
    private readonly IFundProfileTenancyRegistry _owners = Substitute.For<IFundProfileTenancyRegistry>();
    private readonly IUserAccountStore _users = Substitute.For<IUserAccountStore>();
    private readonly IScopedAuthorizationService _grants = Substitute.For<IScopedAuthorizationService>();
    private readonly Clock _clock = new();
    private readonly Source _source = new();
    private readonly RefreshOwner _operator = new("tenant", "company", "operator");
    private readonly Guid _fund = Guid.NewGuid();
    private UserAccountDto _user;
    private bool _granted = true;

    private Guid Id => _source.Link.FundAccountId;

    public BrokerageRefreshScheduleTests()
    {
        _accounts.GetAccountAsync(Id, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(Id, AccountTypeDto.Brokerage,
            Guid.NewGuid(), _fund, null, null, "001", "Broker", "USD", null, true, DateTimeOffset.UnixEpoch,
            null, null, null, null, null));
        _owners.ResolveAsync(_fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(_fund.ToString("D"), "tenant", "company"));
        const UserPermission permissions = UserPermission.ViewTrades | UserPermission.ManageOrders | UserPermission.ManageDirectLending;
        _user = new("operator", "Operator", null, [], (long)permissions, false, false, _clock.Now, _clock.Now,
            "creator", "creator", CompanyId: "company");
        _users.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => new[] { _user });
        _grants.AuthorizeAsync("operator", Arg.Any<UserPermission>(), AccessScopeKindDto.Account, Id,
                permissions, Arg.Any<CancellationToken>()).Returns(call =>
            new ScopedAuthorizationDecisionDto(_granted, "operator", call.ArgAt<UserPermission>(1), AccessScopeKindDto.Account, Id, "test"));
    }

    private BrokerageRefreshSchedule Open() => new(new(_root, TimeSpan.FromMinutes(30), "synthetic"),
        _source, _accounts, _owners, _users, _grants, _clock, NullLogger<BrokerageRefreshSchedule>.Instance);

    private Task<BrokerageRefreshStatus> SetAsync(string? time, Guid? revision = null) =>
        Open().ChangeAsync(_operator, Id, new(_source.Link.LinkId!.Value, revision, time), default);

    [Fact]
    public async Task DailyReadIsClaimedOnceAcrossRestartsAndWorkers_AndCanBeStopped()
    {
        var saved = await SetAsync("13:30");
        saved.NextAt.Should().Be(_clock.Now.AddMinutes(30));
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(0);
        _clock.Now = _clock.Now.AddMinutes(30);
        await Task.WhenAll(Open().RunDueAsync(default), Open().RunDueAsync(default));
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(1);
        var after = await Open().DescribeAsync(_operator, _source.Link, default);
        after.Outcome.Should().Be("Healthy");
        after.NextAt.Should().Be(_clock.Now.AddDays(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SetAsync(null, saved.Revision));
        await SetAsync(null, after.Revision);
        _clock.Now = _clock.Now.AddDays(1);
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(1);
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull();
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("permission")]
    [InlineData("relink")]
    [InlineData("user")]
    [InlineData("recreated")]
    [InlineData("queue")]
    public async Task LostAuthorityOrChangedLinkStopsTheRead(string reason)
    {
        await SetAsync("13:01");
        if (reason == "owner")
            _owners.ResolveAsync(_fund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(_fund.ToString("D"), "tenant", "another"));
        if (reason == "permission")
            _granted = false;
        if (reason == "relink")
            _source.Link = _source.Link with { LinkId = Guid.NewGuid() };
        if (reason == "user")
            _user = _user with { IsDisabled = true };
        if (reason == "recreated")
            _user = _user with { CreatedAtUtc = _clock.Now.AddSeconds(1) };
        if (reason == "queue")
            _source.WhileWaiting = () => _granted = false;

        _clock.Now = _clock.Now.AddHours(1);
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(0);
        var visible = await Open().DescribeAsync(_operator, _source.Link, default);
        visible.Outcome.Should().NotBe("Healthy");
        if (reason == "relink")
        {
            visible.MatchesLink.Should().BeFalse();
            visible.UtcTime.Should().BeNull();
        }
    }

    [Fact]
    public async Task NoCatchUpForEarlierTime_TimeoutDoesNotRepeatAndReconfigurationKeepsTheClaim()
    {
        var schedule = await SetAsync("09:00");
        schedule.NextAt.Should().Be(_clock.Now.AddHours(20));
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(0);
        _clock.Now = _clock.Now.AddDays(1);
        _source.Fail = true;
        await Open().RunDueAsync(default);
        await Open().RunDueAsync(default);
        var status = await Open().DescribeAsync(_operator, _source.Link, default);
        status.Outcome.Should().Contain("unconfirmed");
        await SetAsync("15:00", status.Revision);
        _clock.Now = _clock.Now.AddHours(3);
        await Open().RunDueAsync(default);
        _source.Reads.Should().Be(1);
    }

    [Fact]
    public async Task SchedulesRequireOneExplicitTimeAndExactLinkAndCompany()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SetAsync("25:00"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open().ChangeAsync(_operator, Id, new(Guid.NewGuid(), null, "14:00"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open().ChangeAsync(_operator with { Company = "other" }, Id, new(_source.Link.LinkId!.Value, null, "14:00"), default));
        _granted = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetAsync("14:00"));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 13, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Source : IBrokerageRefreshSource
    {
        public WorkstationBrokerageAccountLinkDto Link { get; set; } = new(Guid.NewGuid(), "broker", "external",
            "Account", DateTimeOffset.UnixEpoch, ConnectionId: "connection")
        { LinkId = Guid.NewGuid(), Environment = "paper" };
        public int Reads { get; private set; }
        public bool Fail { get; set; }
        public Action? WhileWaiting { get; set; }

        public Task<WorkstationBrokerageAccountLinkDto?> CurrentAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<WorkstationBrokerageAccountLinkDto?>(id == Link.FundAccountId ? Link : null);

        public async Task<WorkstationBrokerageSyncStatusDto> RefreshAsync(WorkstationBrokerageAccountLinkDto link,
            string tenant, string company, string actor, Func<CancellationToken, Task<bool>> authorize, CancellationToken ct)
        {
            WhileWaiting?.Invoke();
            if (!await authorize(ct))
                throw new UnauthorizedAccessException();
            Reads++;
            if (Fail)
                throw new TimeoutException("private details");
            return new(link.FundAccountId, link.ProviderId, link.ExternalAccountId, WorkstationBrokerageSyncHealth.Healthy,
                true, false, null, null, null, 0, 0, 0, 0, 0, [])
            { LinkId = link.LinkId };
        }
    }
}
