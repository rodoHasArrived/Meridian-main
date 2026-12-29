using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Storage.Archival;
using Meridian.Storage.FundAccounts;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidPendingLinkTests
{
    [Fact]
    public async Task RepeatedInvestmentProductsNeverRequestExtraBankPermissions()
    {
        await ConfigureAsync();
        PlaidProductDto[] selected = [PlaidProductDto.Investments, PlaidProductDto.Investments];
        await Open().SearchInstitutionsAsync("Bank", selected);
        await _client.Received(1).SearchInstitutionsAsync(Arg.Any<PlaidClientCredentials>(), "Bank",
            Arg.Is<IReadOnlyList<PlaidProductDto>?>(p => p != null && p.Count == 1 && p[0] == PlaidProductDto.Investments),
            Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>());
        await Open().CreateLinkTokenAsync(new(Products: selected));
        await _client.Received(1).CreateLinkTokenAsync(Arg.Any<PlaidClientCredentials>(),
            Arg.Is<PlaidLinkTokenRequest>(r => r.Products != null && r.Products.Count == 1 &&
                r.Products[0] == PlaidProductDto.Investments), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("grant")]
    [InlineData("manager")]
    public async Task RemovalRefusesAuthorityChangesDuringProviderVerification(string change)
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var target = Guid.NewGuid();
        var service = Open([Map(item.ItemId, target)], []);
        _client.GetItemAccessAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item.ItemId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (change == "actor")
                    _caller.RequireIdentity().Returns(("tenant", "company", "different"));
                if (change == "grant")
                    _caller.CanAccessAsync(target, Arg.Any<CancellationToken>(), true).Returns(false);
                if (change == "manager")
                    _caller.CanManageLinks.Returns(false);
                return Task.FromResult(new PlaidItemAccessState(null, DateTimeOffset.UtcNow.AddDays(60)));
            });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RemovePendingAsync(item.ItemId,
            new(item.ItemId, item.LinkedAt), default));
        await Remover.DidNotReceiveWithAnyArgs().RemoveItemAsync(default!, default!, default);
        var repository = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repository.GetItemAsync(item.ItemId))!.Status.Should().Be(PlaidItemStatusDto.PendingMapping);
    }

    [Theory]
    [InlineData("transactions", false)]
    [InlineData("transactions", true)]
    [InlineData("balances", false)]
    [InlineData("balances", true)]
    [InlineData("identity", false)]
    [InlineData("identity", true)]
    public async Task ConfirmedAccessLossBlocksFurtherReadsAndSurvivesBrowserDisconnect(string stream, bool disconnect)
    {
        await ConfigureAsync();
        var id = (await Open().ExchangePublicTokenAsync(_request)).Item.ItemId;
        var service = Open([Map(id, Guid.NewGuid())], []);
        await service.ApproveMappingAsync(id);
        using var browser = new CancellationTokenSource();
        Task<T> Lost<T>()
        {
            if (disconnect)
                browser.Cancel();
            return Task.FromException<T>(new PlaidProviderException(PlaidFailureKind.ConsentRequired) { ItemAccessLost = true });
        }
        var run = new FinancialSyncRun(Guid.NewGuid(), id, "connection", "sandbox", "transactions",
            FinancialSyncStatus.Fetching, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, 0, false, null, null,
            new(), FinancialVerification.Unavailable, 1);
        _sync.HasBaselineAsync(Arg.Any<FinancialSyncScope>(), Arg.Any<CancellationToken>()).Returns(true);
        _sync.BeginAsync(Arg.Any<FinancialSyncRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(call => new FinancialSyncClaim(run, new(call.Arg<FinancialSyncRequest>(), run.RunId, Guid.NewGuid(), 1, 1, new(0, null))));
        _sync.FailAsync(Arg.Any<FinancialSyncLease>(), FinancialSyncStatus.Blocked, FinancialSyncOrchestrator.ConsentRequiredCode,
            Arg.Any<CancellationToken>()).Returns(run with { Status = FinancialSyncStatus.Blocked, FailureCode = FinancialSyncOrchestrator.ConsentRequiredCode });
        _client.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", null, Arg.Any<CancellationToken>())
            .Returns(_ => Lost<PlaidTransactionsSyncResult>());
        _client.GetBalancesForItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", id, Arg.Any<CancellationToken>())
            .Returns(_ => Lost<IReadOnlyList<PlaidBalanceDto>>());
        _client.GetIdentityAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>())
            .Returns(_ => Lost<IReadOnlyList<PlaidIdentitySnapshot>>());

        var request = stream == "transactions" ? new PlaidSyncRequest(id)
            : new PlaidSyncRequest(id, SyncTransactions: false, SyncBalances: stream == "balances");
        if (disconnect)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncItemAsync(request, browser.Token));
        else
        {
            var result = await service.SyncItemAsync(request, browser.Token);
            result.StreamOutcomes![stream].Should().Be(FinancialSyncStatus.Blocked);
            result.StreamOutcomes!["identity"].Should().Be(FinancialSyncStatus.Blocked);
        }
        if (stream != "identity")
            await _client.DidNotReceiveWithAnyArgs().GetIdentityAsync(default!, default!, default);
        if (stream == "transactions")
            await _client.DidNotReceiveWithAnyArgs().GetBalancesForItemAsync(default!, default!, default!, default);
        var repository = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        (await repository.GetItemAsync(id))!.Status.Should().Be(PlaidItemStatusDto.RequiresUpdate);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SyncItemAsync(new(id)));
    }
}
