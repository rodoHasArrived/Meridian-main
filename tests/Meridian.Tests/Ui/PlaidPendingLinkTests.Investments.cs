using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidPendingLinkTests
{
    private readonly IFundProfileTenancyRegistry _tenancy = Substitute.For<IFundProfileTenancyRegistry>();

    private async Task<PlaidInvestmentTarget> LinkInvestmentAsync()
    {
        await ConfigureAsync();
        var result = await Open().ExchangePublicTokenAsync(_request with
        {
            Accounts = [new("investment", "Portfolio", null, "4321", "investment", "brokerage")]
        });
        var account = Guid.NewGuid();
        var fund = Guid.NewGuid();
        _caller.CanViewHoldingsAsync(account).Returns(true);
        _caller.CanAccessAsync(account, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);
        _accounts.GetAccountAsync(account, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(
            account, AccountTypeDto.Brokerage, Guid.NewGuid(), fund, null, null, "BROKER", "Portfolio", "USD", null,
            true, DateTimeOffset.UnixEpoch, null, null, null, null, null));
        _tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>()).Returns(
            new FundProfileOwnership(fund.ToString("D"), "tenant", "company"));
        return new("tenant", "company", "connection", result.Item.ItemId, "investment", account, Guid.NewGuid());
    }

    private PlaidInvestmentReviewService Investments(PlaidInvestmentTarget target, FundAccountBrokerageSyncActivityDto? activity = null,
        bool enabled = true)
    {
        var options = PlaidOptions.Default with { EnableInvestments = enabled };
        var resolver = new PlaidSyncScopeResolver(_config, _vault, _caller, _accounts, options, [], new(true), PlaidLinkTarget.Read(Settings()));
        return new(resolver, _caller, _accounts, _tenancy, _client,
            new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter()), options, [target], (_, _) => Task.FromResult(activity));
    }

    private static InvestmentHoldingObservation Holding(string symbol, decimal quantity, string? currency = "USD") =>
        new(Guid.NewGuid().ToString(), symbol, null, quantity, currency, null, null, null, null);

    private static FundAccountBrokeragePositionDto Position(string symbol, decimal quantity, string? currency = "USD") =>
        new(symbol, quantity, 0, 0, 0, 0, "Stock", null, Currency: currency);

    private static FundAccountBrokerageSyncActivityDto Broker(PlaidInvestmentTarget target)
    {
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        return new(target.FundAccountId,
            new(target.FundAccountId, "test-broker", "external", "Broker", time.AddDays(-1)) { LinkId = target.BrokerLinkId },
            new(target.FundAccountId, "test-broker", "external", WorkstationBrokerageSyncHealth.Healthy, true, false,
                time, time, null, 2, 0, 0, 0, 0, [])
            { LinkId = target.BrokerLinkId, PortfolioReceived = true, PortfolioComplete = true },
            null, [Position("AAA", 1m), Position("BBB", 7m)], [], [], [], time, "private", "private")
        { PortfolioRetrievedAt = time };
    }

    private void ReturnObservation(PlaidInvestmentTarget target, Func<PlaidHoldingRead> read) =>
        ((IPlaidHoldingReader)_client).ReadHoldingsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access",
            target.ItemId, target.PlaidAccountId, Arg.Any<CancellationToken>()).Returns(_ => read());

    private static PlaidHoldingRead Source(PlaidInvestmentTarget target, string receipt) => new(target.ItemId,
        target.PlaidAccountId, receipt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(2),
        [Holding("AAA", 1.000001m), Holding("CCC", 22m, null)]);

    [Fact]
    public async Task ConsentIsForOneReadAndOneRetainedObservation_NoBankAuthorityOrPortfolioWrite()
    {
        var target = await LinkInvestmentAsync();
        var broker = Broker(target);
        var service = Investments(target, broker);
        var version = (await service.ListAsync(default)).Single().Version;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(target.ItemId, new(version, false), false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(target.ItemId, new("stale", true), false, default));
        var count = 0;
        ReturnObservation(target, () => Source(target, (++count).ToString()));
        await service.ApplyAsync(target.ItemId, new(version, true), false, default);
        var reopened = Investments(target, broker);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ApplyAsync(target.ItemId, new(version, true), false, default));
        var view = (await reopened.ListAsync(default)).Single();
        view.Rows.Select(r => r.Classification).Should().Equal("Quantity differs (symbol only)", "Plaid observation only", "Broker observation only");
        view.Broker.Should().Be("test-broker");
        view.BrokerStatus.Should().Contain("Stale").And.Contain("30 minutes apart");
        view.Rows[1].Plaid!.Currency.Should().BeNull();
        view.Rows[1].BrokerQuantity.Should().BeNull();
        view.RequestId.Should().Be("1");
        (await Open().ListItemsAsync()).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().SyncItemAsync(new(target.ItemId)));
        var other = Broker(target with { BrokerLinkId = Guid.NewGuid() });
        (await Investments(target, other).ListAsync(default)).Single().Rows.Should().OnlyContain(r => r.BrokerQuantity == null);
        await reopened.ApplyAsync(target.ItemId, new(view.Version, true), false, default);
        var second = (await reopened.ListAsync(default)).Single();
        second.RequestId.Should().Be("2");
        second.Rows.Count.Should().Be(3);
        count.Should().Be(2);
        _sync.ReceivedCalls().Should().BeEmpty();
        _accounts.ReceivedCalls().Should().OnlyContain(c => c.GetMethodInfo().Name == "GetAccountAsync");
        await reopened.ApplyAsync(target.ItemId, new(second.Version, true), true, default);
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repo.GetInvestmentCaptureAsync(target.ItemId, default)).Should().BeNull();
        (await repo.GetItemAsync(target.ItemId))!.Status.Should().Be(PlaidItemStatusDto.PendingMapping);
        (await repo.ListAccountsAsync(target.ItemId)).Single().MeridianAccountId.Should().BeNull();
    }

    [Fact]
    public async Task CredentialManagementAloneCannotReadEitherPositionsSource()
    {
        var target = await LinkInvestmentAsync();
        var service = Investments(target, Broker(target));
        var version = (await service.ListAsync(default)).Single().Version;
        ReturnObservation(target, () => Source(target, "approved"));
        await service.ApplyAsync(target.ItemId, new(version, true), false, default);
        _caller.CanViewHoldingsAsync(target.FundAccountId).Returns(false);
        var restricted = (await service.ListAsync(default)).Single();
        restricted.CanRead.Should().BeFalse();
        restricted.RequestId.Should().BeNull();
        restricted.Rows.Should().BeEmpty();
        restricted.Broker.Should().BeNull();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ApplyAsync(target.ItemId, new(restricted.Version, true), false, default));
        await service.ApplyAsync(target.ItemId, new(restricted.Version, true), true, default);
    }

    [Fact]
    public async Task ReviewRequiresCorrectOwnershipAndAccessBeforeAndAfterReading()
    {
        var target = await LinkInvestmentAsync();
        var service = Investments(target);
        var version = (await service.ListAsync(default)).Single().Version;
        (await Investments(target with { PlaidAccountId = "wrong" }).ListAsync(default)).Should().BeEmpty();
        _caller.RequireIdentity().Returns(("tenant", "wrong", "operator"));
        (await service.ListAsync(default)).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyAsync(target.ItemId, new(version, true), false, default));
        _caller.RequireIdentity().Returns(("tenant", "company", "operator"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Investments(target, enabled: false).ApplyAsync(target.ItemId, new(version, true), false, default));
        ReturnObservation(target, () =>
        {
            _caller.CanAccessAsync(target.FundAccountId, Arg.Any<CancellationToken>(), true).Returns(false);
            return Source(target, "late");
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyAsync(target.ItemId, new(version, true), false, default));
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repo.GetInvestmentCaptureAsync(target.ItemId, default)).Should().BeNull();
    }

    [Fact]
    public async Task VerifiedItemErrorDuringRefreshInvalidatesPriorObservationAcrossRestart()
    {
        var target = await LinkInvestmentAsync();
        var service = Investments(target);
        var version = (await service.ListAsync(default)).Single().Version;
        var reads = 0;
        ReturnObservation(target, () => ++reads == 1 ? Source(target, "first") with { ConsentExpiresAt = null } :
            throw new PlaidProviderException(PlaidFailureKind.ConsentRequired) { ItemAccessLost = true });
        await service.ApplyAsync(target.ItemId, new(version, true), false, default);
        var first = (await service.ListAsync(default)).Single();
        first.Rows.Should().NotBeEmpty();
        await Assert.ThrowsAsync<PlaidProviderException>(() =>
            service.ApplyAsync(target.ItemId, new(first.Version, true), false, default));
        var reopened = (await Investments(target).ListAsync(default)).Single();
        reopened.CanRead.Should().BeFalse();
        reopened.Rows.Should().BeEmpty();
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repo.GetInvestmentCaptureAsync(target.ItemId, default)).Should().BeNull();
    }

    [Fact]
    public async Task RevocationClearsRetainedHoldingsAndAllowsLocalCleanupWithoutRenewal()
    {
        var target = await LinkInvestmentAsync();
        var service = Investments(target);
        var version = (await service.ListAsync(default)).Single().Version;
        ReturnObservation(target, () => Source(target, "first"));
        await service.ApplyAsync(target.ItemId, new(version, true), false, default);
        await Open().RecordWebhookAsync(new("event", target.ItemId, "ITEM", "USER_PERMISSION_REVOKED", DateTimeOffset.UtcNow));
        var revoked = (await service.ListAsync(default)).Single();
        revoked.Rows.Should().BeEmpty();
        revoked.CanRead.Should().BeFalse();
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repo.GetInvestmentCaptureAsync(target.ItemId, default)).Should().BeNull();
        await service.ApplyAsync(target.ItemId, new(revoked.Version, true), true, default);
        (await repo.GetItemAsync(target.ItemId))!.Status.Should().Be(PlaidItemStatusDto.Revoked);
    }

    [Theory]
    [InlineData("GBp", "GBP")]
    [InlineData("ZAR", "ZAr")]
    [InlineData("ZZZ", "ZZZ")]
    public void ComparisonDoesNotFoldUnverifiedUnitsToMajorCurrencies(string source, string broker)
    {
        var row = InvestmentComparison.Compare([Holding("A", 1m, source)], [Position("A", 1m, broker)]).Single();
        row.Classification.Should().Contain("ambiguous");
        (row.Plaid!.Currency is null || row.BrokerCurrency is null).Should().BeTrue();
    }

    [Fact]
    public void ComparisonKeepsUnknownsDistinctAndAvoidsGuessingAcrossIdentifiers()
    {
        var reference = new WorkstationSecurityReference(Guid.NewGuid(), "Security", "Stock", "USD", SecurityStatusDto.Active,
            null, MatchedIdentifierKind: "ISIN", MatchedIdentifierValue: "ISIN1");
        var rows = InvestmentComparison.Compare(
            [Holding("A", 0m, null), Holding("B", 1m), Holding("C", 3m), Holding("C", 4m),
                Holding("D", 3m) with { Isin = "ISIN1" }, Holding("E", 6m) with { Isin = "OTHER" }],
            [Position("A", 0m), Position("B", 1m, "CAD"), Position("C", 7m),
                Position("RENAMED", 3m) with { Security = reference },
                Position("E", 6m) with { Security = reference with { MatchedIdentifierValue = "ISIN2" } }]);
        rows[0].Classification.Should().Contain("Currency not reported");
        rows[1].Classification.Should().Contain("Currency differs");
        rows[2].Classification.Should().Contain("Ambiguous");
        rows[2].BrokerQuantity.Should().BeNull();
        rows[4].Classification.Should().Be("Same quantity");
        rows[5].Classification.Should().Be("Conflicting identifiers");
        rows[5].BrokerQuantity.Should().BeNull();
    }
}
