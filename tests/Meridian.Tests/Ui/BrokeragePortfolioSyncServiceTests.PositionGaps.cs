using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class BrokeragePortfolioSyncServiceTests
{
    [Fact]
    public async Task OmittedPositionAmounts_RemainAbsentAcrossStorageHouseholdAndSourceEvidence()
    {
        var root = CreateTempRoot();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var adapter = Substitute.For<IBrokeragePortfolioSync>();
            adapter.ProviderId.Returns("alpaca");
            var (service, services) = CreateService(root, adapter, new SequencedCashActivityAdapter("alpaca"),
                includeSecurityLookup: false, timeProvider: new FixedTimeProvider(now));
            await using var provider = services;
            var id = Guid.NewGuid();
            const string external = "TEST-ACCOUNT";
            await services.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(id, AccountTypeDto.Brokerage, external, "Synthetic brokerage", "USD", now.AddDays(-1), "tests"));
            var position = new BrokeragePositionSnapshotDto("EXAMPLE", 2m, 0m, 0m, 0m, 0m, "us_equity", Currency: "USD")
            {
                ValuationBasis = BrokeragePositionValuationBasis.ProviderReported,
                Gaps = BrokeragePositionGaps.AverageEntryPrice | BrokeragePositionGaps.MarketValue | BrokeragePositionGaps.UnrealizedPnl
            };
            var snapshot = new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto("alpaca", external, external, "active", "USD", now),
                new BrokerageBalanceSnapshotDto(25m, 25m, 25m, "USD"), [position], now, IsComplete: true);
            adapter.GetPortfolioSnapshotAsync(external, Arg.Any<CancellationToken>()).Returns(snapshot);
            await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"),
                passportTenantId: "tenant", passportCompanyId: "company");

            var retained = (await service.GetActivityAsync(id))!.Positions.Single();
            retained.AverageEntryPrice.Should().BeNull();
            retained.MarketPrice.Should().Be(0m);
            retained.MarketValue.Should().BeNull();
            retained.UnrealizedPnl.Should().BeNull();
            var household = await service.GetHouseholdAsync("alpaca", (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()),
                passportTenantId: "tenant", passportCompanyId: "company");
            var row = household.Positions.Single();
            row.MarketPriceValue!.ExactValue.Should().Be("0");
            row.AverageEntryPriceValue!.ExactValue.Should().BeNull();
            row.MarketValueAmount!.ExactValue.Should().BeNull();
            row.UnrealizedPnlValue!.ExactValue.Should().BeNull();
            row.AmountPassports!["mark"].IsZero.Should().BeTrue();
            foreach (var field in new[] { "market-value", "unrealized-pnl", "average-price" })
            {
                var evidence = row.AmountPassports[field];
                evidence.Origin.Should().Be("unavailable");
                evidence.IsZero.Should().BeFalse();
                (await service.GetPositionPassportAsync(evidence.Identity, default))!.ExactValue.Should().BeNull();
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }
}
