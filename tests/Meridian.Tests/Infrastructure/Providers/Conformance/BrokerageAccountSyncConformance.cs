using System.Net;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Conformance;

/// <summary>
/// Reusable assertions against independent wire expectations. Supply a fixture with an omitted
/// figure and a reported zero, plus a multi-page fixture for feeds that support paging.
/// </summary>
internal sealed class BrokerageAccountSyncConformance(string provider, string account)
{
    private void Identity(string source, string id)
    {
        Assert.False(string.IsNullOrWhiteSpace(provider));
        Assert.False(string.IsNullOrWhiteSpace(account));
        Assert.Equal(provider, source);
        Assert.Equal(account, id);
    }

    internal void Portfolio(BrokeragePortfolioSnapshotDto read, decimal? cash, decimal? equity,
        decimal? buyingPower, string? currency)
    {
        Identity(read.Account.ProviderId, read.Account.AccountId);
        var expected = BrokerageBalanceGaps.None;
        if (cash is null)
            expected |= BrokerageBalanceGaps.Cash;
        if (equity is null)
            expected |= BrokerageBalanceGaps.Equity;
        if (buyingPower is null)
            expected |= BrokerageBalanceGaps.BuyingPower;
        if (currency is null)
            expected |= BrokerageBalanceGaps.Currency;
        Assert.Equal(expected, read.Balance.Gaps);
        Assert.Equal(currency, read.Balance.ReportedCurrency);
        Assert.Equal(currency is null ? null : cash, read.Balance.ReportedCash);
        Assert.Equal(currency is null ? null : equity, read.Balance.ReportedEquity);
        Assert.Equal(currency is null ? null : buyingPower, read.Balance.ReportedBuyingPower);
        if (expected != BrokerageBalanceGaps.None)
            Assert.False(read.IsComplete);
        if (read.AccountSnapshot is { } accountState)
        {
            Identity(accountState.ProviderId, accountState.AccountId);
            Assert.Equal(read.Balance.ReportedCurrency, accountState.ReportedCurrency);
            Assert.Equal(read.Balance.ReportedCash, accountState.ReportedCash);
            Assert.Equal(read.Balance.ReportedEquity, accountState.ReportedEquity);
            Assert.Equal(read.Balance.ReportedBuyingPower, accountState.ReportedBuyingPower);
        }
    }

    /// <summary>A comparison read with missing information must carry gaps and stay out of live readiness.</summary>
    internal void PartialComparison(BrokeragePortfolioSnapshotDto read, decimal? cash, decimal? equity,
        decimal? buyingPower, string? currency)
    {
        Portfolio(read, cash, equity, buyingPower, currency);
        Assert.True(read.ComparisonOnly);
        Assert.False(read.IsComplete);
        Assert.NotEmpty(read.CompletenessIssues ?? []);
        Assert.True(read.Balance.Gaps != BrokerageBalanceGaps.None ||
            read.Positions.Any(position => position.Gaps != BrokeragePositionGaps.None));
    }

    /// <summary>Revoked or expired access cannot yield a snapshot, leak a response or retry another account.</summary>
    internal async Task RefusedPortfolioAsync(IBrokeragePortfolioSync reader, HttpStatusCode expected,
        IReadOnlyList<HttpMethod> attempts, int expectedAttempts, string sensitiveText)
    {
        Assert.Equal(provider, reader.ProviderId);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => reader.GetPortfolioSnapshotAsync(account));
        Assert.Equal(expected, error.StatusCode);
        Assert.DoesNotContain(sensitiveText, error.ToString());
        Assert.DoesNotContain(account, error.ToString());
        Assert.Equal(expectedAttempts, attempts.Count);
        Assert.All(attempts, method => Assert.Equal(HttpMethod.Get, method));
    }

    internal void Activity(BrokerageActivitySnapshotDto read, bool? cashSupported,
        BrokerageActivityCursorDto? cursor, BrokerageActivityCoverageDto? coverage)
    {
        Identity(read.ProviderId, read.AccountId);
        Assert.Equal(cashSupported, read.CashTransactionsSupported);
        Assert.Equal(cursor, read.Cursor);
        Assert.Equal(coverage, read.Coverage);
        Unique(read.Fills.Select(f => f.FillId));
        Unique(read.Orders.Select(o => o.OrderId));
        Unique(read.CashTransactions.Select(c => c.TransactionId));
        Unique((read.Activities ?? []).Select(e => e.EventId));
        Unique((read.CorporateActions ?? []).Select(e => e.EventId));
        if (cashSupported == false)
        {
            Assert.Empty(read.CashTransactions);
            Assert.Null(read.Coverage);
        }
        if (cursor is not null)
        {
            Assert.True(cursor.PageCount > 0);
            Assert.True(cursor.SourceRecordCount >= (read.Activities?.Count ?? 0));
            if (!cursor.IsComplete)
                Assert.Null(read.Coverage);
        }
        if (coverage is not null)
        {
            Assert.True(coverage.FromInclusive < coverage.UntilExclusive);
            foreach (var item in read.Activities ?? [])
                Assert.True(item.EffectiveAt >= coverage.FromInclusive && item.EffectiveAt < coverage.UntilExclusive);
        }
    }

    private static void Unique(IEnumerable<string> ids)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            Assert.False(string.IsNullOrWhiteSpace(id));
            Assert.True(seen.Add(id), "Repeated source identifier, possibly an overlapping page boundary.");
        }
    }
}
