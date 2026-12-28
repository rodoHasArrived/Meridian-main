using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class BrokerageContractReviewPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task Review_UsesBrokerValuesAndTermsKnownAtRetrieval_AndDoesNotEditThem()
    {
        var events = new PostgresSecurityMasterEventStore(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var writer = new SecurityMasterService(events, snapshots, store, rebuilder, fixture.Options, NullLogger<SecurityMasterService>.Instance);
        var master = new SecurityMasterQueryService(events, store, rebuilder);
        var terms = new SecurityMasterValidTimeQuery(events);
        var issued = DateTimeOffset.UtcNow.AddDays(-7);
        var root = new string(Guid.NewGuid().ToByteArray().Take(6).Select(v => (char)('A' + v % 26)).ToArray());
        var future = $"{root}Z9";
        var option = $"{root}291221C00100000";
        var underlying = await CreateAsync("Equity", root, SecurityIdentifierKind.Ticker, new { shareClass = "Common" });
        var optionTerms = new
        {
            underlyingId = underlying,
            putCall = "Call",
            strike = 100m,
            expiry = "2029-12-21",
            multiplier = 10m,
            exerciseStyle = "American",
            settlementType = "Physical",
            isAdjusted = true
        };
        var optionId = await CreateAsync("Option", option, SecurityIdentifierKind.OccOptionSymbol, optionTerms);
        await CreateAsync("Future", future, SecurityIdentifierKind.Ticker,
            new { rootSymbol = root, contractMonth = "2029-12", expiry = "2029-12-21", multiplier = 50m, isRollTarget = false });
        var retrievedAt = DateTimeOffset.UtcNow;
        var provider = ProviderAssetClassCodeProviders.InteractiveBrokers;
        var adapter = Substitute.For<IBrokeragePortfolioSync>();
        adapter.ProviderId.Returns(provider);
        var accountId = Guid.NewGuid();
        const string external = "Synthetic";
        var bad = new BrokeragePositionSnapshotDto(option, 10m, 2m, 2.50m, 2500m, 0m, "OPT", Currency: "USD")
        { ValuationBasis = BrokeragePositionValuationBasis.ProviderReported };
        var good = new BrokeragePositionSnapshotDto(future, -1m, 5000m, 5000m, -250000m, 0m, "FUT", Currency: "USD")
        { ValuationBasis = BrokeragePositionValuationBasis.ProviderReported };
        var portfolio = new BrokeragePortfolioSnapshotDto(
            new(provider, external, external, "active", "USD", retrievedAt),
            new(300000m, 50000m, 0m, "USD"),
            [
                bad, good,
                good with { MarketValue = -250000.24m }, // within broker rounding
                bad with { Currency = null }, bad with { Quantity = 0m },
                bad with { ValuationBasis = BrokeragePositionValuationBasis.CostDerived },
                bad with { MarketPrice = 0m }, bad with { MarketValue = -100m },
                bad with { Symbol = "MISSING" }, good with { AssetClass = "STK" }
            ], retrievedAt, IsComplete: true);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var accounts = new InMemoryFundAccountService();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage, external,
                "Test account", "USD", issued, "tests"));
            await using var services = new ServiceCollection().AddSingleton<IFundAccountService>(accounts).BuildServiceProvider();
            var sync = new BrokeragePortfolioSyncService(new(directory.FullName, TimeSpan.FromMinutes(30), provider),
                [], [adapter], [], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            (await sync.ReviewContractMultipliersAsync(accountId, master, terms, default)).Should().BeNull();
            adapter.GetPortfolioSnapshotAsync(external, Arg.Any<CancellationToken>()).Returns(
                portfolio with { Positions = [bad with { Currency = "EUR" }] },
                portfolio with
                {
                    Positions =
                    [
                        bad with { Gaps = BrokeragePositionGaps.MarketPrice },
                        bad with { Gaps = BrokeragePositionGaps.MarketValue }
                    ]
                }, portfolio);
            var invalid = await sync.RunSyncAsync(accountId, new(provider, external, "tests"));
            invalid.PortfolioReceived.Should().NotBeTrue();
            (await sync.ReviewContractMultipliersAsync(accountId, master, terms, default)).Should().BeNull();

            var partial = await sync.RunSyncAsync(accountId, new(provider, external, "tests"));
            partial.PortfolioComplete.Should().BeFalse();
            (await sync.ReviewContractMultipliersAsync(accountId, master, terms, default)).Should().BeNull();
            var missing = await sync.GetActivityForActiveLinkAsync(accountId);
            missing!.Positions.Should().HaveCount(2);
            missing.Positions.Should().ContainSingle(p => p.MarketPrice == null && p.MarketValue == bad.MarketValue);
            missing.Positions.Should().ContainSingle(p => p.MarketPrice == bad.MarketPrice && p.MarketValue == null);
            foreach (var incomplete in missing.Positions)
            {
                var skipped = await BrokeragePortfolioSyncService.CompareContractMultipliersAsync(
                    missing with { Positions = [incomplete] }, retrievedAt, master, terms, default);
                skipped.PositionsScanned.Should().Be(1);
                skipped.ContractsCompared.Should().Be(0);
                skipped.ContractsSkipped.Should().Be(1);
                skipped.Differences.Should().BeEmpty();
            }

            var status = await sync.RunSyncAsync(accountId, new(provider, external, "tests"));
            status.PortfolioReceived.Should().BeTrue(status.LastError);
            status.PortfolioComplete.Should().BeTrue(status.LastError);
            var retained = await sync.GetActivityForActiveLinkAsync(accountId);
            retained.Should().NotBeNull();
            retained!.Status.IsStale.Should().BeFalse();
            retained.PortfolioRetrievedAt.Should().Be(retrievedAt);

            // A later correction must not leak back to the earlier broker observation.
            await writer.AmendTermsAsync(new(optionId, 1, null, JsonSerializer.SerializeToElement(optionTerms with { multiplier = 100m }),
                [], [], issued, "test", "feed", null, "correct multiplier"));
            var review = await sync.ReviewContractMultipliersAsync(accountId, master, terms, default);
            review.Should().NotBeNull();
            review!.RetrievedAt.Should().Be(retrievedAt);
            review.PositionsScanned.Should().Be(10);
            review.ContractsCompared.Should().Be(3);
            review.ContractsSkipped.Should().Be(6);
            var finding = review.Differences.Should().ContainSingle().Which;
            finding.SecurityId.Should().Be(optionId);
            finding.SecurityVersion.Should().Be(1);
            finding.StoredMultiplier.Should().Be(10m);
            finding.ImpliedMultiplier.Should().Be(100m);
            (await master.GetByIdAsync(optionId))!.Version.Should().Be(2);
            (await sync.ReviewContractMultipliersAsync(accountId, master, terms, default)).Should().BeEquivalentTo(review);

            var stale = new BrokeragePortfolioSyncService(new(directory.FullName, TimeSpan.Zero, provider),
                [], [adapter], [], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            (await stale.ReviewContractMultipliersAsync(accountId, master, terms, default)).Should().BeNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task<Guid> CreateAsync(string assetClass, string symbol, SecurityIdentifierKind kind, object assetTerms)
        {
            var id = Guid.NewGuid();
            var common = JsonSerializer.SerializeToElement(new
            {
                displayName = symbol,
                currency = "USD",
                countryOfRisk = "US",
                issuerName = root,
                exchange = "XNAS",
                lotSize = 1,
                tickSize = 0.01m
            });
            await writer.CreateAsync(new(id, assetClass, common, JsonSerializer.SerializeToElement(assetTerms),
                [new(kind, symbol, true, issued)], issued, "test", "feed", null, "create"));
            return id;
        }
    }
}
