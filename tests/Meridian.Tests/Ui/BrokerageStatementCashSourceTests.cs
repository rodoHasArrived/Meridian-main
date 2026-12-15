using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Only cash from the last scoped broker delivery may enter a statement comparison.</summary>
public sealed class BrokerageStatementCashSourceTests : IDisposable
{
    private const string Provider = "synthetic";
    private const string ExternalAccount = "EXT-A";
    private static readonly DateTimeOffset Capture = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid _id = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-statement-cash", Guid.NewGuid().ToString("N"));
    private readonly TimeProvider _clock = Substitute.For<TimeProvider>();
    private readonly IBrokeragePortfolioSync _portfolio = Substitute.For<IBrokeragePortfolioSync>();
    private readonly IBrokerageActivitySync _activity = Substitute.For<IBrokerageActivitySync>();
    private readonly ServiceProvider _services;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _timeout.Token;

    public BrokerageStatementCashSourceTests()
    {
        _services = new ServiceCollection().AddSingleton(_clock)
            .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
        _clock.GetUtcNow().Returns(Capture.AddMinutes(-1));
        _portfolio.ProviderId.Returns(Provider);
        _activity.ProviderId.Returns(Provider);
        _portfolio.GetPortfolioSnapshotAsync(ExternalAccount, Arg.Any<CancellationToken>()).Returns(
            new BrokeragePortfolioSnapshotDto(
                new(Provider, ExternalAccount, "Test", "active", "USD", Capture),
                new(500m, 500m, 900m, "USD"), [], Capture, IsComplete: true));
        Deliver(new(Provider, ExternalAccount, Capture, [], [],
            [new("fee-1", "fee", -4.375m, "USD", Capture.AddDays(-1))],
            Cursor: new(null, null, 1, 1, IsComplete: false)));
    }

    [Fact]
    public async Task ReadStatementCashAsync_AfterRestart_PreservesSignedFeePartialCursorAndAgeWithoutRefetch()
    {
        var sync = await SyncAsync();
        var projection = (await sync.GetActivityAsync(_id, Token))!;
        var link = (await sync.GetLinkHistoryAsync(_id, Token))!.Links.Single().Record;
        var restarted = Service();

        var source = await ReadAsync(restarted);

        source.LinkId.Should().Be(link.LinkId);
        source.ContentHash.Should().Be(projection.AmountPassportSnapshot!.ContentHash);
        source.CapturedAt.Should().Be(Capture);
        source.Activity.Cursor!.IsComplete.Should().BeFalse();
        source.Activity.CashTransactions.Should().ContainSingle()
            .Which.Should().Be(new BrokerageCashTransactionDto("fee-1", "fee", -4.375m, "USD", Capture.AddDays(-1)));
        source.IsStale.Should().BeFalse();

        _clock.GetUtcNow().Returns(Capture.AddMinutes(31));
        (await ReadAsync(restarted)).IsStale.Should().BeTrue();
        await _activity.Received(1).GetActivitySnapshotAsync(ExternalAccount, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReadStatementCashAsync_EmptyIncrementalDelivery_DoesNotReusePriorCash()
    {
        var sync = await SyncAsync();
        _clock.GetUtcNow().Returns(Capture.AddMinutes(1));
        Deliver(new(Provider, ExternalAccount, Capture.AddMinutes(1), [], [], []));
        await sync.RunSyncAsync(_id, null, Token, "tenant", "company");

        (await sync.GetCashTransactionHistoryAsync(_id, Token)).Should().ContainSingle();
        (await ReadAsync(sync)).Activity.CashTransactions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("foreign", "company", Provider, ExternalAccount)]
    [InlineData("tenant", "foreign", Provider, ExternalAccount)]
    [InlineData("tenant", "company", "another", ExternalAccount)]
    [InlineData("tenant", "company", Provider, "ext-a")]
    public async Task ReadStatementCashAsync_ForeignScope_IsRejected(
        string tenant, string company, string provider, string external)
    {
        var sync = await SyncAsync();
        await AssertUnavailableAsync(() => sync.ReadStatementCashAsync(_id, tenant, company, provider, external, Token));
    }

    [Theory]
    [InlineData("conn-2")]
    [InlineData(null)]
    public async Task ReadStatementCashAsync_SameAccountRelink_RequiresNewDelivery(string? connectionId)
    {
        var sync = await SyncAsync();
        _clock.GetUtcNow().Returns(Capture.AddMinutes(1));
        await sync.LinkAccountAsync(_id, new(Provider, ExternalAccount, ConnectionId: connectionId), Token);

        await AssertUnavailableAsync(() => ReadAsync(sync));

        if (connectionId is not null)
            await sync.LinkAccountAsync(_id, new(Provider, ExternalAccount), Token);
        _clock.GetUtcNow().Returns(Capture.AddMinutes(2));
        await sync.RunSyncAsync(_id, null, Token, "tenant", "company");
        // Capturing a cached delivery under a new link must not reattribute the old activity.
        await AssertUnavailableAsync(() => ReadAsync(sync));
        _clock.GetUtcNow().Returns(Capture.AddMinutes(3));
        Deliver(new(Provider, ExternalAccount, Capture.AddMinutes(3), [], [],
            [new("historical", "fee", -4m, "USD", Capture.AddDays(-3))]));
        await sync.RunSyncAsync(_id, null, Token, "tenant", "company");
        var history = (await sync.GetLinkHistoryAsync(_id, Token))!.Links;
        (await ReadAsync(sync)).LinkId.Should().Be(history[^1].Record.LinkId);
    }

    [Fact]
    public async Task ReadStatementCashAsync_LostLinkHistory_DoesNotSeedOrTrustLegacyPointer()
    {
        var sync = await SyncAsync();
        var directory = Path.Combine(_root, "links", _id.ToString("N"), "history");
        Directory.Delete(directory, recursive: true);

        await AssertUnavailableAsync(() => ReadAsync(sync));

        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public async Task ReadStatementCashAsync_RawBytesChanged_RejectsReadableProjection()
    {
        var sync = await SyncAsync();
        var projection = (await sync.GetActivityAsync(_id, Token))!;
        await File.AppendAllTextAsync(projection.RawSnapshotPath, " ", Token);

        await AssertUnavailableAsync(() => ReadAsync(sync));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReadStatementCashAsync_MissingPassportOrExplicitLink_RejectsInferredScope(bool scoped, bool linked)
    {
        var sync = await SyncAsync(scoped, linked);
        await AssertUnavailableAsync(() => ReadAsync(sync));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadStatementCashAsync_PartialFailure_RejectsCarriedEvidence(bool portfolioFailed)
    {
        var sync = await SyncAsync();
        _clock.GetUtcNow().Returns(Capture.AddMinutes(1));
        var failure = new IOException("Provider failure " + ExternalAccount);
        if (portfolioFailed)
            _portfolio.GetPortfolioSnapshotAsync(ExternalAccount, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<BrokeragePortfolioSnapshotDto>(failure));
        else
            _activity.GetActivitySnapshotAsync(ExternalAccount, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<BrokerageActivitySnapshotDto>(failure));
        await sync.RunSyncAsync(_id, null, Token, "tenant", "company");

        (await sync.GetActivityAsync(_id, Token))!.CashTransactions.Should().ContainSingle();
        await AssertUnavailableAsync(() => ReadAsync(sync));
    }

    [Fact]
    public async Task ReadStatementCashAsync_ActivityEventNamesAnotherAccount_RejectsEntireDelivery()
    {
        Deliver(new(Provider, ExternalAccount, Capture, [], [],
            [new("fee-2", "fee", -1m, "USD", Capture)],
            Activities: [new("fee-2", "FEE", BrokerageActivityCategory.Fee, BrokerageActivitySubtype.Fee,
                Capture, "USD", -1m, Metadata: new Dictionary<string, string> { [BrokerageActivityMetadataKeys.AccountId] = "EXT-B" })]));
        var sync = await SyncAsync();

        await AssertUnavailableAsync(() => ReadAsync(sync));
    }

    [Fact]
    public async Task ReadStatementCashAsync_Cancelled_PropagatesCancellation()
    {
        var sync = Service();
        await _timeout.CancelAsync();
        await FluentActions.Awaiting(() => ReadAsync(sync)).Should().ThrowAsync<OperationCanceledException>();
    }

    private BrokeragePortfolioSyncService Service() =>
        new(new(_root, TimeSpan.FromMinutes(30), Provider), [], [_portfolio], [_activity], _services,
            NullLogger<BrokeragePortfolioSyncService>.Instance);

    private void Deliver(BrokerageActivitySnapshotDto snapshot) =>
        _activity.GetActivitySnapshotAsync(ExternalAccount, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(snapshot);

    private async Task<BrokeragePortfolioSyncService> SyncAsync(bool scoped = true, bool linked = true)
    {
        var sync = Service();
        await _services.GetRequiredService<IFundAccountService>().CreateAccountAsync(
            new(_id, AccountTypeDto.Brokerage, ExternalAccount, "Test broker", "USD", Capture.AddDays(-60),
                "tester", Institution: Provider, FundId: Guid.NewGuid()), Token);
        if (linked)
            await sync.LinkAccountAsync(_id, new(Provider, ExternalAccount), Token);
        _clock.GetUtcNow().Returns(Capture);
        await sync.RunSyncAsync(_id, null, Token, scoped ? "tenant" : null, scoped ? "company" : null);
        return sync;
    }

    private Task<BrokerageStatementCashSource> ReadAsync(BrokeragePortfolioSyncService sync) =>
        sync.ReadStatementCashAsync(_id, "tenant", "company", Provider, ExternalAccount, Token);

    private static async Task AssertUnavailableAsync(Func<Task<BrokerageStatementCashSource>> read)
    {
        var error = await FluentActions.Awaiting(read).Should().ThrowAsync<InvalidOperationException>();
        error.Which.Message.Should().NotContain(ExternalAccount);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _services.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
