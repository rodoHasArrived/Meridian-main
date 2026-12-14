using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using NSubstitute;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

public sealed class PostgresFundAccountServiceTests
{
    [Fact]
    public async Task CreateAccountAsync_AtomicCreateRefused_ThrowsWithoutUpserting()
    {
        var store = Substitute.For<IFundAccountStore>();
        var request = MakeAccountRequest();
        store.TryCreateAccountAsync(Arg.Is<AccountSummaryDto>(a => a.AccountId == request.AccountId), default)
            .Returns(false);
        var service = new PostgresFundAccountService(store);

        var act = () => service.CreateAccountAsync(request);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"Account {request.AccountId} already exists.");
        _ = store.Received(1).TryCreateAccountAsync(Arg.Is<AccountSummaryDto>(a => a.AccountId == request.AccountId), default);
        store.ReceivedCalls().Should().HaveCount(1, "nothing is upserted after the atomic create is refused");
    }

    [Fact]
    public async Task RecordBalanceSnapshotAsync_FundAccount_RetainsFundScope()
    {
        var store = Substitute.For<IFundAccountStore>();
        var account = MakeAccount();
        store.GetAccountAsync(account.AccountId, default).Returns(account);
        store.InsertBalanceSnapshotAsync(Arg.Is<AccountBalanceSnapshotDto>(snapshot => snapshot.FundId == account.FundId), default)
            .Returns(Task.CompletedTask);
        var service = new PostgresFundAccountService(store);

        var snapshot = await service.RecordBalanceSnapshotAsync(new(account.AccountId, new(2026, 10, 7), "USD", 125m, "manual"));

        snapshot.FundId.Should().Be(account.FundId);
        _ = store.Received().GetAccountAsync(account.AccountId, default);
        _ = store.Received().InsertBalanceSnapshotAsync(Arg.Is<AccountBalanceSnapshotDto>(snapshot => snapshot.FundId == account.FundId), default);
    }

    [Theory]
    [InlineData("balance")]
    [InlineData("custodian")]
    [InlineData("bank")]
    [InlineData("reconcile")]
    [InlineData("sync")]
    [InlineData("margin")]
    public async Task ChildMutation_UnknownAccount_RejectsBeforeWriting(string operation)
    {
        var store = Substitute.For<IFundAccountStore>();
        var accountId = Guid.NewGuid();
        store.GetAccountAsync(accountId, default).Returns((AccountSummaryDto?)null);
        var service = new PostgresFundAccountService(store);

        var act = () => MutateAsync(service, operation, accountId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"Account {accountId} not found.");
        _ = store.Received(1).GetAccountAsync(accountId, default);
        store.ReceivedCalls().Should().HaveCount(1, "nothing is written for an unknown account");
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update-custodian")]
    [InlineData("update-bank")]
    [InlineData("deactivate")]
    [InlineData("balance")]
    [InlineData("custodian")]
    [InlineData("bank")]
    [InlineData("reconcile")]
    [InlineData("sync")]
    [InlineData("margin")]
    public async Task Mutation_PreCancelledToken_DoesNotAccessStore(string operation)
    {
        var store = Substitute.For<IFundAccountStore>();
        var service = new PostgresFundAccountService(store);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var act = () => MutateAsync(service, operation, Guid.NewGuid(), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task IngestBankStatementAsync_ForeignAccountLine_RejectsBeforeAccessingStore()
    {
        var store = Substitute.For<IFundAccountStore>();
        var service = new PostgresFundAccountService(store);
        var batchId = Guid.NewGuid();
        var date = new DateOnly(2026, 10, 7);
        var line = new BankStatementLineDto(Guid.NewGuid(), batchId, Guid.NewGuid(), date, date, 50m, "USD", "credit", "Deposit", null, null);

        var act = () => service.IngestBankStatementAsync(new(batchId, Guid.NewGuid(), date, "Bank", null, [line], "ops"));

        await act.Should().ThrowAsync<ArgumentException>();
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task GetSyncHistoryAsync_CapabilityWithWhitespace_PassesNormalizedFilter()
    {
        var store = Substitute.For<IFundAccountStore>();
        var accountId = Guid.NewGuid();
        store.GetSyncHistoryAsync(accountId, "balances", default).Returns(Array.Empty<AccountSyncHistoryEntryDto>());
        var service = new PostgresFundAccountService(store);

        await service.GetSyncHistoryAsync(accountId, " balances ");
        await service.GetLatestSyncHistoryAsync(accountId, " balances ");

        _ = store.Received(2).GetSyncHistoryAsync(accountId, "balances", default);
        store.ReceivedCalls().Should().HaveCount(2, "no calls beyond those verified above are expected");
    }

    private static Task MutateAsync(PostgresFundAccountService service, string operation, Guid accountId, CancellationToken ct = default)
        => operation switch
        {
            "create" => service.CreateAccountAsync(MakeAccountRequest() with { AccountId = accountId }, ct),
            "update-custodian" => service.UpdateCustodianDetailsAsync(accountId, new(new(null, null, null, null, null, null, null, null), "ops"), ct),
            "update-bank" => service.UpdateBankDetailsAsync(accountId, new(new(null, null, null, null, null, null, null, null, null, null, null), "ops"), ct),
            "deactivate" => service.DeactivateAccountAsync(accountId, "ops", ct),
            "balance" => service.RecordBalanceSnapshotAsync(new(accountId, new(2026, 10, 7), "USD", 125m, "manual"), ct),
            "custodian" => service.IngestCustodianStatementAsync(new(Guid.NewGuid(), accountId, new(2026, 10, 7), "Custodian", "csv", null, [], "ops"), ct),
            "bank" => IngestOneBankLineAsync(service, accountId, ct),
            "reconcile" => service.ReconcileAccountAsync(new(accountId, new(2026, 10, 7), "ops"), ct),
            "sync" => service.RecordSyncHistoryAsync(new(accountId, "balances", AccountSyncStatusDto.Succeeded), ct),
            "margin" => service.RecordMarginSnapshotAsync(new(accountId, DateTimeOffset.UtcNow, "USD", MarginModelTypeDto.RegT), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    // A bank statement revision requires at least one line, so the mutation carries one valid line.
    private static Task IngestOneBankLineAsync(PostgresFundAccountService service, Guid accountId, CancellationToken ct)
    {
        var batchId = Guid.NewGuid();
        var date = new DateOnly(2026, 10, 7);
        BankStatementLineDto line = new(Guid.NewGuid(), batchId, accountId, date, date, 10m, "USD", "CREDIT",
            "Wire transfer", null, null);
        return service.IngestBankStatementAsync(new(batchId, accountId, date, "Bank", null, [line], "ops"), ct);
    }

    private static CreateAccountRequest MakeAccountRequest()
        => new(Guid.NewGuid(), AccountTypeDto.Custody, $"CUST-{Guid.NewGuid():N}", "Custody", "USD", DateTimeOffset.UtcNow, "ops");

    private static AccountSummaryDto MakeAccount()
        => new(Guid.NewGuid(), AccountTypeDto.Custody, null, Guid.NewGuid(), null, null, "CUST-001", "Custody", "USD", "Custodian", true, DateTimeOffset.UtcNow, null, null, null, null, null);
}
