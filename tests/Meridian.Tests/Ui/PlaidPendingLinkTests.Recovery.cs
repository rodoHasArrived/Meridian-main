using FluentAssertions;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Storage.Archival;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidPendingLinkTests
{
    private IPlaidItemRemovalClient Remover => (IPlaidItemRemovalClient)_client;

    private void CanVerify(PlaidItemDto item)
    {
        _client.GetItemAccessAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item.ItemId, Arg.Any<CancellationToken>())
            .Returns(new PlaidItemAccessState(null, DateTimeOffset.UtcNow.AddDays(60)));
    }

    [Fact]
    public async Task Reloaded_pending_items_show_only_current_authorized_targets_and_require_a_fresh_approval()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var pending = (await Open().ListPendingAsync(default)).Items.Single();
        pending.CanApprove.Should().BeFalse();
        pending.Accounts.Single().TargetId.Should().BeNull();
        var target = Guid.NewGuid();
        var mapped = Open([Map(item.ItemId, target)], []);
        var review = (await mapped.ListPendingAsync(default)).Items.Single();
        review.CanApprove.Should().BeTrue();
        review.Accounts.Single().TargetId.Should().Be(target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mapped.ApproveReviewedMappingAsync(item.ItemId, "outdated", default));
        var approved = await mapped.ApproveReviewedMappingAsync(item.ItemId, review.MappingVersion, default);
        approved.Status.Should().Be(PlaidItemStatusDto.Linked);
        (await mapped.ListPendingAsync(default)).Items.Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            mapped.RemovePendingAsync(item.ItemId, new(item.ItemId, item.LinkedAt), default));
    }

    [Fact]
    public async Task FundOwnershipAndVerifiedDepositsAreRequiredEvenForAnAuthorizedAccount()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var id = Guid.NewGuid();
        var fund = Guid.NewGuid();
        var binding = Map(item.ItemId, id);
        var account = await _accounts.GetAccountAsync(id);
        _accounts.GetAccountAsync(id, Arg.Any<CancellationToken>()).Returns(account! with { FundId = fund });
        _tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant", "different-company"));
        var service = Open([binding], []);
        (await service.ListPendingAsync(default)).Items.Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveMappingAsync(item.ItemId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SyncGovernedAsync(new(item.ItemId), true, null, default));
        _tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant", "company"));
        _client.VerifyDepositsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item.ItemId,
            Arg.Any<IReadOnlySet<string>>(), Arg.Any<CancellationToken>()).Returns(new PlaidDepositVerification(false, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveMappingAsync(item.ItemId));
        (await service.ListPendingAsync(default)).Items.Single().Status.Should().Be("PendingMapping");
    }

    [Fact]
    public async Task Recovery_matches_the_original_item_and_accounts_and_never_enables_sync()
    {
        await ConfigureAsync();
        var result = await Open().ExchangePublicTokenAsync(_request);
        var item = result.Item;
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        await repo.UpsertItemAsync(item with { Status = PlaidItemStatusDto.ExchangeIncomplete }, result.Accounts);
        CanVerify(item);
        _client.GetSharedAccountIdsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item.ItemId, Arg.Any<CancellationToken>())
            .Returns(new[] { "other" }, new[] { "deposit" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RecoverPendingAsync(item.ItemId, default));
        var recovered = await Open().RecoverPendingAsync(item.ItemId, default);
        recovered.Status.Should().Be("PendingMapping");
        (await Open().ListPendingAsync(default)).Items.Single().CanRecover.Should().BeFalse();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().SyncItemAsync(new(item.ItemId)));
        _sync.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Disconnect_after_intent_does_not_cancel_the_only_removal_or_its_receipt()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var request = new PlaidPendingRemovalRequest(item.ItemId, item.LinkedAt);
        CanVerify(item);
        using var browser = new CancellationTokenSource();
        Remover.RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                browser.Cancel();
                var completion = call.Arg<CancellationToken>();
                completion.CanBeCanceled.Should().BeTrue();
                completion.ThrowIfCancellationRequested();
                return Task.FromResult("receipt");
            });

        var result = await Open().RemovePendingAsync(item.ItemId, request, browser.Token);
        result.Status.Should().Be("Removed");
        (await Open().ListPendingAsync(default)).Items.Should().BeEmpty();
        await Remover.Received(1).RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancellation_before_intent_leaves_the_pending_link_unchanged()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var request = new PlaidPendingRemovalRequest(item.ItemId, item.LinkedAt);
        using var browser = new CancellationTokenSource();
        _client.GetItemAccessAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", item.ItemId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                browser.Cancel();
                return Task.FromResult(new PlaidItemAccessState(null, DateTimeOffset.UtcNow.AddDays(60)));
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open().RemovePendingAsync(item.ItemId, request, browser.Token));
        (await Open().ListPendingAsync(default)).Items.Single().Status.Should().Be("PendingMapping");
        await Remover.DidNotReceiveWithAnyArgs().RemoveItemAsync(default!, default!, default);
    }

    [Fact]
    public async Task Removal_requires_confirmation_and_the_original_company_and_preserves_sibling_credentials()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var second = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var request = new PlaidPendingRemovalRequest(item.ItemId, item.LinkedAt);
        CanVerify(item);
        Remover.RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>()).Returns("receipt");
        _client.ClearReceivedCalls();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RemovePendingAsync(item.ItemId,
            request with { ConfirmItemId = "other" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RemovePendingAsync(item.ItemId,
            request with { LinkedAt = item.LinkedAt.AddMinutes(1) }, default));
        _caller.RequireIdentity().Returns(("tenant", "other", "operator"));
        (await Open().ListPendingAsync(default)).Items.Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().RemovePendingAsync(item.ItemId, request, default));
        _client.ReceivedCalls().Should().BeEmpty();
        _caller.RequireIdentity().Returns(("tenant", "company", "operator"));
        var result = await Open().RemovePendingAsync(item.ItemId, request, default);
        result.Status.Should().Be("Removed");
        (await Open().ListPendingAsync(default)).Items.Single().ItemId.Should().Be(second.ItemId);
        var vault = await _vault.ReadScopedAsync("plaid", _scope);
        vault!.Get(item.AccessTokenKey).Should().BeNull();
        vault.Get(second.AccessTokenKey).Should().Be("synthetic-access");
        vault.Get("ClientId").Should().Be("synthetic");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().RemovePendingAsync(item.ItemId, request, default));
        await Remover.Received(1).RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Interrupted_removal_cannot_be_repeated_or_approved_and_confirmed_cleanup_is_local()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var request = new PlaidPendingRemovalRequest(item.ItemId, item.LinkedAt);
        CanVerify(item);
        Remover.RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new TimeoutException()));
        await Assert.ThrowsAsync<TimeoutException>(() => Open().RemovePendingAsync(item.ItemId, request, default));
        var unknown = (await Open().ListPendingAsync(default)).Items.Single();
        unknown.Status.Should().Be("RemovalUncertain");
        unknown.CanRemove.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RemovePendingAsync(item.ItemId, request, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Open([Map(item.ItemId, Guid.NewGuid())], []).ApproveMappingAsync(item.ItemId));
        await Remover.Received(1).RemoveItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<CancellationToken>());
        (await _vault.ReadScopedAsync("plaid", _scope))!.Get(item.AccessTokenKey).Should().Be("synthetic-access");
        var receipt = new PlaidConfirmedRemoval("tenant", "company", "connection", item.ItemId,
            item.LinkedAt, "confirmed-request", "host-operator", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open(confirmations: [receipt with { CompanyId = "other" }]).RecoverPendingAsync(item.ItemId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open(confirmations: [receipt with { VerifiedAt = item.LinkedAt }]).RecoverPendingAsync(item.ItemId, default));
        var confirmed = Open(confirmations: [receipt]);
        (await confirmed.ListPendingAsync(default)).Items.Single().CanRecover.Should().BeTrue();
        _client.ClearReceivedCalls();
        (await confirmed.RecoverPendingAsync(item.ItemId, default)).Status.Should().Be("Removed");
        _client.ReceivedCalls().Should().BeEmpty();
        (await _vault.ReadScopedAsync("plaid", _scope))!.Get(item.AccessTokenKey).Should().BeNull();
    }
}
