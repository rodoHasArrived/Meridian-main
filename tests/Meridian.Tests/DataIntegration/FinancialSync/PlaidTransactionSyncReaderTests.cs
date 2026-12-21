using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.FinancialSync;
using NSubstitute;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.DataIntegration.FinancialSync;

public sealed class PlaidTransactionSyncReaderTests
{
    private readonly List<string?> _calls = [];
    private readonly List<FinancialSyncPage> _pages = [];
    private readonly IPlaidClient _client = Substitute.For<IPlaidClient>();

    private Task ReadAsync(params object[] script)
    {
        var queue = new Queue<object>(script);
        _client.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _calls.Add(call.ArgAt<string?>(2));
                var next = queue.Dequeue();
                return next is Exception e ? Task.FromException<PlaidTransactionsSyncResult>(e)
                    : Task.FromResult((PlaidTransactionsSyncResult)next);
            });
        return new PlaidTransactionSyncReader(_client).ReadAsync(new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox),
            "synthetic", new(1, "c1"), 1, (page, _) =>
            {
                _pages.Add(page);
                return Task.CompletedTask;
            }, _ => Task.FromResult(2), _ => Task.CompletedTask, default);
    }

    [Fact]
    public async Task Mutation_AbandonsPreviousPagesAndRestartsFromOriginalCheckpoint()
    {
        var pages = R2;
        await ReadAsync(pages[0], pages[1], new PlaidProviderException(PlaidFailureKind.PaginationMutation), pages[0], pages[1], pages[2]);
        _calls.Should().Equal("c1", "c2", "c3", "c1", "c2", "c3");
        var chosen = _pages.Where(p => p.Evidence.Attempt == 2).ToArray();
        chosen.SelectMany(p => p.Records).Select(r => r.Operation)
            .Should().Equal(FinancialOperation.Removed, FinancialOperation.Added, FinancialOperation.Modified);
        chosen[1].Records.Single().PendingTransactionId.Should().Be("p1");
        chosen.All(p => p.MatchesDigest()).Should().BeTrue();
    }

    [Fact]
    public async Task RepeatedContinuation_StopsBeforeStagingIt()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Page("c2", true), Page("c1", true)));
        _pages.Should().ContainSingle();
    }

    [Fact]
    public async Task RateLimit_RetriesSamePageAndAllowsEmptyTerminal()
    {
        await ReadAsync(new PlaidProviderException(PlaidFailureKind.RateLimited, TimeSpan.Zero), Page("c1"));
        _calls.Should().Equal("c1", "c1");
        _pages.Single().Records.Should().BeEmpty();
    }

    [Fact]
    public async Task AuthenticationFailure_IsNeverRetried()
    {
        await Assert.ThrowsAsync<PlaidProviderException>(() => ReadAsync(new PlaidProviderException(PlaidFailureKind.ConsentRequired)));
        _calls.Should().ContainSingle();
        _pages.Should().BeEmpty();
    }
}
