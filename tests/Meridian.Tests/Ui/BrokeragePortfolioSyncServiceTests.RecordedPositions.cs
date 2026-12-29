using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class BrokeragePortfolioSyncServiceTests
{
    /// <summary>
    /// A statement arrives days after the date it describes. By then later syncs have replaced the current
    /// positions, so the check needs the ones retained with that day's balance.
    /// </summary>
    [Theory]
    [InlineData("tenant")]
    [InlineData(null)]
    public async Task RecordedPositions_AreReadBackForAnEarlierBalance(string? tenant)
    {
        var root = CreateTempRoot();
        try
        {
            var clock = Substitute.For<TimeProvider>();
            var monthEnd = new DateTimeOffset(2026, 11, 30, 21, 30, 0, TimeSpan.Zero);
            var adapter = Substitute.For<IBrokeragePortfolioSync>();
            adapter.ProviderId.Returns("alpaca");
            var (service, services) = CreateService(root, adapter, new SequencedCashActivityAdapter("alpaca"),
                includeSecurityLookup: false, timeProvider: clock);
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            var id = Guid.NewGuid();
            const string external = "TEST-ACCOUNT";
            await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage, external,
                "Synthetic brokerage", "USD", monthEnd.AddDays(-30), "tests"));

            async Task SyncAsync(DateTimeOffset at, decimal cash, decimal quantity)
            {
                clock.GetUtcNow().Returns(at);
                adapter.GetPortfolioSnapshotAsync(external, Arg.Any<CancellationToken>()).Returns(new BrokeragePortfolioSnapshotDto(
                    new BrokerageExternalAccountDto("alpaca", external, external, "active", "USD", at),
                    new BrokerageBalanceSnapshotDto(cash, cash + quantity * 10m, cash, "USD"),
                    [new BrokeragePositionSnapshotDto("EXAMPLE", quantity, 9m, 10m, quantity * 10m, quantity, "us_equity", Currency: "USD")],
                    at, IsComplete: true));
                await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"),
                    passportTenantId: tenant, passportCompanyId: tenant is null ? null : "company");
            }

            await SyncAsync(monthEnd.AddHours(-3), 500m, 1m);
            await SyncAsync(monthEnd, 400m, 11m);
            await SyncAsync(monthEnd.AddDays(4), 50m, 40m);

            var date = DateOnly.FromDateTime(monthEnd.UtcDateTime);
            var balance = (await accounts.GetBalanceHistoryAsync(id, date, date)).Single(row => row.CashBalance == 400m);
            var recorded = await service.ReadRecordedPositionsAsync(id, balance);

            recorded!.Positions.Select(row => (row.Symbol, row.Quantity)).Should().Equal(("EXAMPLE", 11m));
            recorded.IsComplete.Should().BeTrue();
            recorded.ReadAt.Should().Be(monthEnd);
            (await service.ReadRecordedPositionsAsync(id, balance with { CashBalance = 401m })).Should().BeNull("it describes another moment");
            (await service.ReadRecordedPositionsAsync(id, balance with { ExternalReference = "OTHER" })).Should().BeNull();
            (await service.ReadRecordedPositionsAsync(id, balance with { Source = "custodian" })).Should().BeNull();
            (await service.ReadRecordedPositionsAsync(Guid.NewGuid(), balance)).Should().BeNull();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }
}
