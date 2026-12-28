using Meridian.Execution.Sdk;
using Xunit;
using Xunit.Sdk;

namespace Meridian.Tests.Infrastructure.Providers.Conformance;

public sealed class BrokerageAccountSyncConformanceTests
{
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-04-07T00:00:00Z");
    private readonly BrokerageAccountSyncConformance _kit = new("sample", "account");

    [Fact]
    public void Portfolio_RejectsOmittedAsZeroAndAnAccountFromAnotherLogin()
    {
        var response = new BrokeragePortfolioSnapshotDto(new("sample", "account", "Example", "active", "USD", AsOf),
            new(0m, 0m, 0m, "USD"), [], AsOf);
        _kit.Portfolio(response, 0m, 0m, 0m, "USD");
        Assert.ThrowsAny<XunitException>(() => _kit.Portfolio(response, 0m, null, 0m, "USD"));
        Assert.ThrowsAny<XunitException>(() => _kit.Portfolio(response with
        { Account = response.Account with { AccountId = "ACCOUNT" } }, 0m, 0m, 0m, "USD"));
        Assert.ThrowsAny<XunitException>(() => _kit.Portfolio(response with
        { Account = response.Account with { ProviderId = "other" } }, 0m, 0m, 0m, "USD"));
    }

    [Fact]
    public void Activity_RejectsRepeatedPageBoundaryAndUnsupportedCoverage()
    {
        var cursor = new BrokerageActivityCursorDto("one", AsOf, 2, 2, true);
        var payment = new BrokerageCashTransactionDto("one", "Fee", -1m, "USD", AsOf);
        var response = new BrokerageActivitySnapshotDto("sample", "account", AsOf, [], [], [payment, payment],
            Cursor: cursor)
        { CashTransactionsSupported = true };
        Assert.ThrowsAny<XunitException>(() => _kit.Activity(response, true, cursor, null));
        var window = new BrokerageActivityCoverageDto(AsOf.AddHours(-1), AsOf);
        var claim = response with { CashTransactions = [], CashTransactionsSupported = false, Coverage = window };
        Assert.ThrowsAny<XunitException>(() => _kit.Activity(claim, false, cursor, window));
        var partial = claim with { CashTransactionsSupported = true, Cursor = cursor with { IsComplete = false } };
        Assert.ThrowsAny<XunitException>(() => _kit.Activity(partial, true, partial.Cursor, window));
    }
}
