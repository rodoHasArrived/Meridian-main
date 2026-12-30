using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Tests.Infrastructure.Providers.Brokerage.BrokerageSnapshotSamples;

namespace Meridian.Tests.Application.ProviderRouting;

// A read-only observation counts only after someone accepts that one observation.
public sealed partial class HostedSnapshotBrokerageTests
{
    [Fact]
    public async Task ObservedBalance_CountsOnlyTheAcceptedRead_Once()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var (sync, accounts, id) = await ObserveAsync(host, "schwab", "1234", "USD");
        var asOf = (await sync.GetStatusAsync(id, default, Tenant, Company)).ComparisonAsOf!.Value;

        var review = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "owner"))!;

        review.Status.Should().Be(ObservedBalanceReviewStatus.Ready);
        (review.Cash, review.Securities, review.Total, review.Currency).Should().Be((-25.11m, 357.33m, 332.22m, "USD"));
        review.AsOfDate.Should().Be(DateOnly.FromDateTime(asOf.UtcDateTime));
        (review.Change, review.BecomesCurrent).Should().Be((332.22m, true));
        review.Positions.Should().ContainSingle().Which.Should().Be(new ObservedPositionDto("HOLD", -2.5m, -32.5m));
        review.Cautions.Should().ContainSingle().Which.Should().Contain("389.83 USD of the securities value unexplained");
        review.Attestation.Should().StartWith("Self-attested");
        (await accounts.GetLatestBalanceSnapshotAsync(id)).Should().BeNull("a read, and a review of it, counts nothing");

        (await sync.ReviewObservedBalanceAsync(id, "other", Company, "owner")).Should().BeNull();
        (await sync.AcceptObservedBalanceAsync(id, Tenant, "other", review.ReviewToken!, "owner")).Should().BeNull();
        await sync.Awaiting(service => service.AcceptObservedBalanceAsync(id, Tenant, Company, "wrong", "owner"))
            .Should().ThrowAsync<ObservedBalanceReviewException>();
        (await accounts.GetLatestBalanceSnapshotAsync(id)).Should().BeNull();

        var accepts = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => sync.AcceptObservedBalanceAsync(id, Tenant, Company, review.ReviewToken!, "owner")));

        accepts.Should().OnlyContain(row => row!.Status == ObservedBalanceReviewStatus.Accepted && row.AcceptedBy == "owner" && row.ReviewToken == null);
        var counted = (await accounts.GetBalanceHistoryAsync(id)).Should().ContainSingle().Which;
        (counted.Source, counted.CashBalance, counted.SecuritiesMarketValue).Should().Be((ObservedBalanceSource.For("schwab"), -25.11m, 357.33m));
        counted.ExternalReference.Should().NotContain("1234", "the broker's account number is not needed to find the read again");
        (await sync.GetAccountingEvidenceAsync(id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ObservedBalance_HasNoStandingApproval_AndKeepsItsOwnPositions()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var (sync, accounts, id) = await ObserveAsync(host, "schwab", "1234", "USD");
        var first = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "someone else"))!;
        first.Attestation.Should().NotContain("Self-attested");
        await sync.AcceptObservedBalanceAsync(id, Tenant, Company, first.ReviewToken!, "owner");
        var counted = (await accounts.GetLatestBalanceSnapshotAsync(id))!;

        await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);

        (await accounts.GetLatestBalanceSnapshotAsync(id)).Should().Be(counted, "the next read needs its own review");
        var next = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "owner"))!;
        next.Status.Should().Be(ObservedBalanceReviewStatus.Ready);
        next.Change.Should().Be(0m);
        next.Cautions.Should().Contain(text => text.StartsWith("The account already has a balance for this date."));
        await sync.Awaiting(service => service.AcceptObservedBalanceAsync(id, Tenant, Company, first.ReviewToken!, "owner"))
            .Should().ThrowAsync<ObservedBalanceReviewException>();

        var held = await sync.ReadRecordedPositionsAsync(id, counted, default);
        held!.Positions.Should().ContainSingle().Which.Should().Match<Meridian.Application.Integrations.RecordedPosition>(
            row => row.Symbol == "HOLD" && row.Quantity == -2.5m && row.MarketValue == -32.5m);
        (await sync.ReadRecordedPositionsAsync(id, counted with { CashBalance = 1m }, default)).Should().BeNull();
        (await sync.ReadRecordedPositionsAsync(id, counted with { ExternalReference = "../../elsewhere" }, default)).Should().BeNull();

        var kept = Directory.EnumerateFiles(Path.Combine(_root, "sync", "raw", "scoped", id.ToString("N")), $"*-{counted.ExternalReference}.json").Single();
        await File.AppendAllTextAsync(kept, " ");
        (await sync.ReadRecordedPositionsAsync(id, counted, default)).Should().BeNull("an altered read proves nothing");
    }

    [Theory]
    [InlineData("snaptrade", SnapAccount, "live", "2026-06-05")]
    [InlineData("ibkr-web", "U1", "gateway", "2025-08-11")]
    public async Task ObservedBalance_RefusesAStaleReadHoweverRecentlyItWasSynced(string provider, string account, string environment, string date)
    {
        await using var host = await HostAsync(provider, account, environment);
        var (sync, accounts, id) = await ObserveAsync(host, provider, account, "USD");

        var review = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "owner"))!;

        review.Status.Should().Be(ObservedBalanceReviewStatus.Refused);
        review.ReviewToken.Should().BeNull();
        review.Refusals.Should().Contain(text => text.Contains(date) && text.Contains("more than 2 days ago"));
        review.Refusals.Any(text => text.Contains("CAD")).Should().Be(provider == "snaptrade", "amounts are never converted");
        await sync.Awaiting(service => service.AcceptObservedBalanceAsync(id, Tenant, Company, "any", "owner"))
            .Should().ThrowAsync<ObservedBalanceReviewException>();
        (await accounts.GetLatestBalanceSnapshotAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task ObservedBalance_AddsHistoryBehindANewerBalance_AndABalanceRecordedSinceNeedsANewReview()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var (sync, accounts, id) = await ObserveAsync(host, "schwab", "1234", "USD");
        var before = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "owner"))!;
        await accounts.RecordBalanceSnapshotAsync(new(id, before.AsOfDate.AddDays(1), "USD", 7m, "manual"));

        await sync.Awaiting(service => service.AcceptObservedBalanceAsync(id, Tenant, Company, before.ReviewToken!, "owner"))
            .Should().ThrowAsync<ObservedBalanceReviewException>();
        var review = (await sync.ReviewObservedBalanceAsync(id, Tenant, Company, "owner"))!;
        (review.BecomesCurrent, review.Change).Should().Be((false, null));
        review.Cautions.Should().Contain(text => text.Contains("already has a newer balance"));

        (await sync.AcceptObservedBalanceAsync(id, Tenant, Company, review.ReviewToken!, "owner"))!.Status
            .Should().Be(ObservedBalanceReviewStatus.Accepted);
        (await accounts.GetLatestBalanceSnapshotAsync(id))!.CashBalance.Should().Be(7m);
    }

    private static async Task<(BrokeragePortfolioSyncService Sync, IFundAccountService Accounts, Guid Id)> ObserveAsync(
        ServiceProvider host, string provider, string account, string currency)
    {
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var accounts = host.GetRequiredService<IFundAccountService>();
        var id = Guid.NewGuid();
        await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage, id.ToString("N"), "Synthetic account", currency,
            DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        (await sync.LinkAccountAsync(id, new(provider, account, LinkedBy: "owner", ConnectionId: Connection), default, Tenant, Company)).Should().NotBeNull();
        if (provider != "ibkr-web")
            await SaveAsync(host.GetRequiredService<ProviderConnectionLifecycleService>().ForConnection(Connection, Tenant, provider), provider);
        (await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company)).PortfolioReceived.Should().BeTrue();
        return (sync, accounts, id);
    }
}
