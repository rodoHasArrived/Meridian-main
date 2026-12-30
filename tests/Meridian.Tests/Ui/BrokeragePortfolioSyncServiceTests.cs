using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Guards the fund-ops brokerage sync lane against account drift, credential outages, and
/// operator-cancelled provider calls.
/// </summary>
public sealed partial class BrokeragePortfolioSyncServiceTests
{
    [Fact]
    public async Task GetHouseholdAsync_PreservesInstrumentUnitsAndExactAmountsAcrossCurrencies()
    {
        var root = CreateTempRoot();
        try
        {
            var now = new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);
            var adapter = Substitute.For<IBrokeragePortfolioSync>();
            adapter.ProviderId.Returns("alpaca");
            var (service, services) = CreateService(root, adapter, new ThrowingActivityAdapter("alpaca", "activity unavailable"),
                includeSecurityLookup: false, timeProvider: new FixedTimeProvider(now));
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();

            foreach (var currency in new[] { "USD", "EUR" })
            {
                var id = Guid.NewGuid();
                var external = $"TEST-{currency}";
                await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage, external,
                    "Synthetic brokerage", currency, now.AddDays(-1), "tests"));
                var snapshot = new BrokeragePortfolioSnapshotDto(
                    new BrokerageExternalAccountDto("alpaca", external, external, "active", currency, now),
                    new BrokerageBalanceSnapshotDto(currency == "EUR" ? -12500.75m : 0m, 20000m, 0m, currency),
                    currency == "USD" ?
                    [
                        new BrokeragePositionSnapshotDto("EQUITY", 10.125m, 2m, 2m, 20.25m, 0m, "us_equity", Currency: "USD"),
                        new BrokeragePositionSnapshotDto("OPTION", 2m, 4m, 4.25m, 850m, 50m, "us_option", Currency: "USD")
                        {
                            ValuationBasis = BrokeragePositionValuationBasis.ProviderReported
                        },
                        new BrokeragePositionSnapshotDto("OTHER", 1m, 10m, 10m, 10m, 0m, "unknown")
                    ] : [],
                    now, IsComplete: true);
                adapter.GetPortfolioSnapshotAsync(external, Arg.Any<CancellationToken>()).Returns(snapshot);
                await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));
            }

            var household = await service.GetHouseholdAsync("alpaca",
                (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()));
            var equity = household.Positions.Single(p => p.Symbol == "EQUITY");
            equity.QuantityUnit.Should().Be("shares");
            equity.QuantityValue!.ExactValue.Should().Be("10.125");
            var option = household.Positions.Single(p => p.Symbol == "OPTION");
            option.QuantityUnit.Should().Be("contracts");
            option.QuantityValue!.ExactValue.Should().Be("2");
            option.MarketValueAmount!.ExactValue.Should().Be("850", "the provider already valued the contracts");
            var unknown = household.Positions.Single(p => p.Symbol == "OTHER");
            unknown.QuantityUnit.Should().BeNull();
            unknown.AverageEntryPriceValue!.Currency.Should().BeNull();
            unknown.MarketValueAmount!.ExactValue.Should().BeNull("an undeclared valuation basis establishes no market value");
            household.CurrencyTotals.Select(t => t.Currency).Should().Equal("EUR", "USD");
            household.CurrencyTotals[0].CashValue!.ExactValue.Should().Be("-12500.75");
            household.CurrencyTotals[1].CashValue!.ExactValue.Should().Be("0");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task AmountPassport_RetainsTheExactBrokerObservationAndItsSuccessor()
    {
        var root = CreateTempRoot();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var time = new FixedTimeProvider(now);
            var adapter = new PassportPortfolioAdapter(time);
            var (service, services) = CreateService(root, adapter, new SequencedCashActivityAdapter("alpaca"),
                includeSecurityLookup: false, timeProvider: time);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var accountId = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "PASSPORT-ACCOUNT", "Test brokerage", "USD", now.AddDays(-1), "tests"));
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PASSPORT-ACCOUNT", "tests");
            await service.RunSyncAsync(accountId, request, passportTenantId: "tenant", passportCompanyId: "company");
            var original = await GetPositionAsync();
            var valueAddress = original.AmountPassports!["market-value"].Identity;
            original.AmountPassports["average-price"].Origin.Should().Be("unavailable", "the incomplete feed used a zero placeholder");
            original.AmountPassports["average-price"].IsZero.Should().BeFalse();

            time.UtcNow = now.AddHours(1);
            adapter.MarketValue = 20_000m;
            await service.RunSyncAsync(accountId, request, passportTenantId: "tenant", passportCompanyId: "company");
            var current = await GetPositionAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(service);
            builder.Services.AddSingleton<IAccountQueryService>((IAccountQueryService)accounts);
            await using var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewTrades | UserPermission.AdminMaintenance;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
                await next();
            });
            app.MapEvidenceEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await app.StartAsync();
            var client = app.GetTestClient();
            var passport = (await client.GetFromJsonAsync<AmountPassportDto>(AmountPassportTestRoutes.PassportRoute(valueAddress)))!;
            passport.ExactValue.Should().Be("18750.125", "the retained provider mark is read at full precision without recomputing quantity times price");
            passport.Reference.Currency.Should().BeNull("the position currency was not retained");
            passport.Status.Should().Be("stale");
            passport.Freshness.AgeMinutes.Should().Be(60);
            passport.History.Should().ContainSingle(item => item.Kind == "successor" &&
                item.Passport == current.AmountPassports!["market-value"].Identity);
            passport.Gaps.Should().Contain(gap => gap.Contains("underlying mark observation timestamp", StringComparison.Ordinal));
            (await client.GetAsync(AmountPassportTestRoutes.PassportRoute(valueAddress with { Revision = new string('c', 64) })))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync(AmountPassportTestRoutes.PassportRoute(valueAddress with
            {
                Scope = valueAddress.Scope with { TenantId = "other-tenant" }
            }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // The same provider, account and position identifiers may recur on a replacement link.
            time.UtcNow = now.AddHours(2);
            await service.LinkAccountAsync(accountId, new("alpaca", "PASSPORT-ACCOUNT"));
            await service.RunSyncAsync(accountId, request, passportTenantId: "tenant", passportCompanyId: "company");
            var historical = await client.GetFromJsonAsync<AmountPassportDto>(AmountPassportTestRoutes.PassportRoute(valueAddress));
            historical!.ExactValue.Should().Be("18750.125");
            historical.History.Should().ContainSingle().Which.Kind.Should().Be("original");

            async Task<BrokerageHouseholdPositionDto> GetPositionAsync() =>
                (await service.GetHouseholdAsync("alpaca", (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()),
                    passportTenantId: "tenant", passportCompanyId: "company")).Positions.Single();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }
    [Theory]
    [InlineData(125, "brokerage-sync:alpaca")]
    [InlineData(-125, "brokerage-sync:alpaca")]
    [InlineData(0, "brokerage-sync:alpaca")]
    [InlineData(125, "manual:disjoint-components-v2")]
    [InlineData(-125, "manual:disjoint-components-v2")]
    [InlineData(125, "brokerage-sync::disjoint-components-v2")]
    [InlineData(125, "statement:csv-mapped", 125)]
    public async Task RunSyncAsync_SeparatesNativeAccrualWithoutChangingProviderEquityOrPositionEvidence(int accrued, string legacySource, int separatelyStated = 0)
    {
        var root = CreateTempRoot();
        try
        {
            var now = SyntheticDayEnd.AddSeconds(-1);
            var adapter = new AccruedPortfolioAdapter("alpaca", accrued, "USD");
            var (service, services) = CreateService(root, adapter, new CashWindowAdapter
            {
                RetrievedAt = SyntheticDayEnd,
                Window = new(SyntheticDayEnd.AddDays(-2), SyntheticDayEnd)
            },
                includeSecurityLookup: true, timeProvider: new FixedTimeProvider(now));
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var accountId = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "AI-NATIVE", "Native accrued-interest account", "USD", now.AddDays(-10), "tests"));
            var legacy = await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                accountId, DateOnly.FromDateTime(now.AddDays(-1).UtcDateTime), "USD", 50_000m,
                legacySource, SecuritiesMarketValue: 75_000m, AccruedInterest: accrued));

            await service.RunSyncAsync(accountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "AI-NATIVE", "tests"));

            var snapshot = await accounts.GetLatestBalanceSnapshotAsync(accountId);
            snapshot.Should().NotBeNull();
            snapshot!.CashBalance.Should().Be(50_000m);
            snapshot.Source.Should().Be("brokerage-sync:alpaca:disjoint-components-v2");
            snapshot.AccruedInterest.Should().Be(accrued);
            snapshot.SecuritiesMarketValue.Should().Be(75_000m - accrued);
            (snapshot.CashBalance + snapshot.SecuritiesMarketValue + snapshot.AccruedInterest + snapshot.PendingSettlement)
                .Should().Be(125_000m, "native components must reproduce the provider equity exactly once for either accrual sign");
            var positions = await service.GetPositionsAsync(accountId);
            var retained = positions.Should().ContainSingle(position => position.Symbol == "AAPL").Subject;
            retained.Quantity.Should().Be(100_000m);
            retained.MarketPrice.Should().Be(101m);
            retained.MarketValue.Should().Be(18_750m, "the provider mark is not reconstructed from quantity and price");
            retained.AccruedInterest.Should().Be(accrued);
            retained.ValuationBasis.Should().Be(nameof(BrokeragePositionValuationBasis.CostDerived));
            var raw = await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(root, "raw", "alpaca", "AI-NATIVE"), "*.json").Single());
            using (var document = JsonDocument.Parse(raw))
            {
                var position = document.RootElement.GetProperty("portfolio").GetProperty("positions")[0];
                position.GetProperty("marketValue").GetDecimal().Should().Be(18_750m);
                position.GetProperty("accruedInterest").GetDecimal().Should().Be(accrued);
            }

            var performance = await service.GetPerformanceAsync(accountId, null, null);
            performance.BeginningEquity.Should().Be(125_000m + separatelyStated,
                "existing source rows retain their prior cash-plus-securities performance arithmetic, and only a statement keeps interest apart");
            performance.EndingEquity.Should().Be(125_000m);
            performance.CashAdjustedReturn.Should().Be(-separatelyStated, "separating an existing accrual is not an economic return");
            (await accounts.GetBalanceHistoryAsync(accountId)).Single(row => row.SnapshotId == legacy.SnapshotId)
                .Should().Be(legacy, "legacy retained component and source bytes are not rewritten");
            // The synced row is the broker's own balance, so reconciliation needs an independent one.
            await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(accountId, snapshot.AsOfDate, "USD",
                snapshot.CashBalance, "internal-ledger", SecuritiesMarketValue: snapshot.SecuritiesMarketValue,
                AccruedInterest: snapshot.AccruedInterest, PendingSettlement: 0m));
            var reconciliation = new ProviderLedgerReconciliationService(service, accounts,
                new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                NullLogger<ProviderLedgerReconciliationService>.Instance);
            var detail = await reconciliation.RunAsync(accountId);
            detail.Checks.Should().ContainSingle(check => check.CheckId == "total-equity"
                && check.Status == ProviderLedgerReconciliationCheckStatusDto.Matched
                && check.ExpectedAmount == 125_000m && check.ActualAmount == 125_000m && check.Variance == 0m);
            detail.Breaks.Should().NotContain(row => row.Code == "TOTAL_EQUITY_MISMATCH");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("GBp", "GBp", "GBp")]
    [InlineData("GBP", "GBp", "GBP")]
    [InlineData("GBP", "GBP", "GBp")]
    [InlineData("GBX", "GBX", "GBX")]
    public async Task RunSyncAsync_PencePortfolioOnAPoundsBook_IsNotCaptured(string account, string balance, string position)
    {
        var root = CreateTempRoot();
        try
        {
            var adapter = new PencePortfolioAdapter(account, balance, position);
            var (service, services) = CreateService(root, adapter, new FixedActivityAdapter("alpaca"), includeSecurityLookup: true);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var accountId = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "PENCE", "Pence portfolio", "GBP", DateTimeOffset.UtcNow.AddDays(-10), "tests"));

            var status = await service.RunSyncAsync(accountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PENCE", "tests"));

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            status.LastError.Should().Contain("minor unit such as pence").And.Contain("sync again")
                .And.Contain("still appear in other views");
            (await accounts.GetLatestBalanceSnapshotAsync(accountId)).Should().BeNull("250 pence must not open the book at GBP 250");
            (await service.GetPositionsAsync(accountId)).Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_PenceRefusal_WithdrawsFiguresAnEarlierSyncReadAsPounds()
    {
        var root = CreateTempRoot();
        try
        {
            // The earlier version folded the broker's GBp to GBP, so its retained projection says GBP 250.
            var adapter = new SwitchingPortfolioAdapter(new PencePortfolioAdapter("GBP", "GBP", "GBP"));
            var (service, services) = CreateService(root, adapter, new FixedActivityAdapter("alpaca"), includeSecurityLookup: true);
            await using var provider = services;
            var accountId = Guid.NewGuid();
            await provider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(accountId,
                AccountTypeDto.Brokerage, "PENCE", "Pence portfolio", "GBP", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PENCE", "tests");
            await service.RunSyncAsync(accountId, request);
            (await service.GetPositionsAsync(accountId)).Should().ContainSingle();

            adapter.Current = new PencePortfolioAdapter("GBP", "GBP", "GBp");
            var refused = await service.RunSyncAsync(accountId, request);

            refused.IsStale.Should().BeTrue();
            refused.Warnings.Should().Contain(warning => warning.Contains("1 position(s) in a minor unit"))
                .And.NotContain(warning => warning.Contains("Positions and balance are carried forward"));
            var view = await service.GetViewAsync(accountId);
            view!.Balance.Should().BeNull();
            view.Positions.Should().BeEmpty();

            // A later outage must not bring them back.
            adapter.Current = null;
            await service.RunSyncAsync(accountId, request);
            (await service.GetPositionsAsync(accountId)).Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class SwitchingPortfolioAdapter(IBrokeragePortfolioSync? current) : IBrokeragePortfolioSync
    {
        public IBrokeragePortfolioSync? Current { get; set; } = current;

        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Current?.GetPortfolioSnapshotAsync(externalAccountId, ct) ?? throw new HttpRequestException("offline");
    }

    private sealed class PencePortfolioAdapter(string account, string balance, string position) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Task.FromResult(new BrokeragePortfolioSnapshotDto(
                BuildExternalAccount(ProviderId, externalAccountId) with { Currency = account },
                new BrokerageBalanceSnapshotDto(0m, 250m, 0m, balance),
                [new BrokeragePositionSnapshotDto("LSEG", 1m, 250m, 250m, 250m, 0m, "equity", Currency: position)],
                DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("missing-value")]
    [InlineData("missing-currency")]
    public async Task RunSyncAsync_UnknownAccrualAllocationKeepsTheFullProviderEquityRemainder(string missing)
    {
        var root = CreateTempRoot();
        try
        {
            var adapter = new AccruedPortfolioAdapter("alpaca", missing == "missing-value" ? null : 125m,
                missing == "missing-currency" ? null : "USD");
            var (service, services) = CreateService(root, adapter, new FixedActivityAdapter("alpaca"), includeSecurityLookup: true);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var accountId = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "AI-UNKNOWN", "Unknown accrued-interest allocation", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));

            await service.RunSyncAsync(accountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "AI-UNKNOWN", "tests"));

            var snapshot = await accounts.GetLatestBalanceSnapshotAsync(accountId);
            snapshot.Should().NotBeNull();
            snapshot!.AccruedInterest.Should().BeNull("neither a missing amount nor its currency can be inferred");
            snapshot.SecuritiesMarketValue.Should().Be(75_000m);
            (snapshot.CashBalance + snapshot.SecuritiesMarketValue).Should().Be(125_000m);
            var positions = await service.GetPositionsAsync(accountId);
            var position = positions.Should().ContainSingle(row => row.Symbol == "AAPL").Subject;
            position.AccruedInterest.Should().Be(adapter.AccruedInterest);
            position.Currency.Should().Be(adapter.PositionCurrency);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunSyncAsync_DuplicateDetectionRetainsKnownZeroVersusUnknownAccrualChanges(bool knownFirst)
    {
        var root = CreateTempRoot();
        try
        {
            var adapter = new AccruedPortfolioAdapter("alpaca", knownFirst ? 0m : null, "USD");
            var (service, services) = CreateService(root, adapter, new FixedActivityAdapter("alpaca"), includeSecurityLookup: true);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var accountId = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "AI-REFRESH", "Accrual evidence refresh", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
            await service.RunSyncAsync(accountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "AI-REFRESH", "tests"));
            adapter.AccruedInterest = knownFirst ? null : 0m;

            await service.RunSyncAsync(accountId);
            await service.RunSyncAsync(accountId);

            var history = await accounts.GetBalanceHistoryAsync(accountId);
            history.Should().HaveCount(2, "an evidence-state change is retained, while its exact repeated components are not appended again");
            history.Should().ContainSingle(row => row.AccruedInterest == 0m);
            history.Should().ContainSingle(row => row.AccruedInterest == null);
            history.Should().OnlyContain(row => row.SecuritiesMarketValue == 75_000m && row.CashBalance == 50_000m
                && row.Source == "brokerage-sync:alpaca:disjoint-components-v2");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }
    // Recreating an adapter changes receipt time, not the business facts of an existing source ID.
    private static readonly DateTimeOffset ActivityEconomicTime = DateTimeOffset.UtcNow;

    [Fact]
    public async Task RunSyncAsync_SuccessfulPortfolioCapturePublishesProductionAccountingSnapshot()
    {
        var root = CreateTempRoot();
        try
        {
            var capture = Substitute.For<IAccountingPositionSnapshotCaptureService>();
            capture.CaptureBrokerageSyncAsync(
                    Arg.Any<FundAccountBrokerageSyncActivityDto>(),
                    Arg.Any<DateTimeOffset>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(1));
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca", complete: true, unrealizedPnl: 0m),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                accountingSnapshotCapture: capture);
            var fundAccountId = Guid.NewGuid();
            var accountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await accountService.CreateAccountAsync(new CreateAccountRequest(
                fundAccountId,
                AccountTypeDto.Brokerage,
                "BRK-SNAPSHOT",
                "Accounting snapshot brokerage",
                "USD",
                DateTimeOffset.UtcNow.AddDays(-10),
                "tests"));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-SNAPSHOT", "ops-review"),
                passportTenantId: "tenant", passportCompanyId: "company");

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            var household = await service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId }),
                passportTenantId: "tenant", passportCompanyId: "company");
            var position = household.Positions.Single();
            position.MarketValueAmount!.ExactValue.Should().Be("18750");
            position.MarketValueAmount.ObservedAtUtc.Should().BeNull("a sync time is not a mark observation");
            foreach (var (tenant, company) in new[] { ("other", "company"), ("tenant", "other") })
            {
                var outsideScope = await service.GetHouseholdAsync("alpaca",
                    (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId }),
                    passportTenantId: tenant, passportCompanyId: company);
                outsideScope.Accounts.Should().BeEmpty();
                outsideScope.Positions.Should().BeEmpty();
                outsideScope.CurrencyTotals.Should().BeEmpty();
            }
            position.UnrealizedPnlValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            position.UnrealizedPnlValue.ExactValue.Should().BeNull();
            var pnlReference = position.AmountPassports!["unrealized-pnl"];
            pnlReference.Origin.Should().Be("unavailable");
            pnlReference.IsZero.Should().BeFalse();
            (await service.GetPositionPassportAsync(pnlReference.Identity, CancellationToken.None))!.ExactValue.Should().BeNull();
            await capture.Received(1).CaptureBrokerageSyncAsync(
                Arg.Is<FundAccountBrokerageSyncActivityDto>(projection =>
                    projection.FundAccountId == fundAccountId &&
                    projection.Positions.Count == 1 &&
                    projection.Positions[0].Symbol == "AAPL"),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_PortfolioFailureDoesNotAppendEmptyAccountingSnapshot()
    {
        var root = CreateTempRoot();
        try
        {
            var capture = Substitute.For<IAccountingPositionSnapshotCaptureService>();
            var (service, serviceProvider) = CreateService(
                root,
                new ThrowingPortfolioAdapter("alpaca", "portfolio unavailable"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                accountingSnapshotCapture: capture);
            var fundAccountId = Guid.NewGuid();
            var accountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await accountService.CreateAccountAsync(new CreateAccountRequest(
                fundAccountId,
                AccountTypeDto.Brokerage,
                "BRK-NO-SNAPSHOT",
                "No snapshot brokerage",
                "USD",
                DateTimeOffset.UtcNow.AddDays(-10),
                "tests"));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-NO-SNAPSHOT", "ops-review"));

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            var household = await service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId }));
            var cash = household.Accounts.Single().CashValue!;
            cash.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            cash.ExactValue.Should().BeNull();
            cash.Currency.Should().BeNull();
            household.CurrencyTotals.Should().BeEmpty();
            await capture.DidNotReceive().CaptureBrokerageSyncAsync(
                Arg.Any<FundAccountBrokerageSyncActivityDto>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_ProviderFailureLogsDoNotContainExternalAccountIdentifier()
    {
        const string sensitiveIban = "GB82WEST12345698765432";
        var root = CreateTempRoot();
        try
        {
            var logger = new RecordingLogger<BrokeragePortfolioSyncService>();
            var (service, serviceProvider) = CreateService(
                root,
                new EchoingAccountPortfolioAdapter("alpaca"),
                new EchoingAccountActivityAdapter("alpaca"),
                includeSecurityLookup: false,
                logger: logger);

            var fundAccountId = Guid.NewGuid();
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-SENSITIVE-LOG",
                    "Sensitive log regression",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests"));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", sensitiveIban, "ops-review"));

            status.Warnings.Should().OnlyContain(warning =>
                !warning.Contains(sensitiveIban, StringComparison.Ordinal));
            logger.Entries.Should().HaveCount(2);
            logger.Entries.Should().OnlyContain(entry =>
                !entry.Message.Contains(sensitiveIban, StringComparison.Ordinal) &&
                (entry.Exception == null || !entry.Exception.ToString().Contains(sensitiveIban, StringComparison.Ordinal)));
            logger.Entries.Should().OnlyContain(entry => entry.Exception == null,
                "provider exceptions may echo sensitive account identifiers and must not be attached to logs");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_AccountingCaptureFailureLogDoesNotContainExternalAccountIdentifier()
    {
        const string sensitiveIban = "GB82WEST12345698765432";
        var root = CreateTempRoot();
        try
        {
            var logger = new RecordingLogger<BrokeragePortfolioSyncService>();
            var capture = new EchoingAccountCaptureService(sensitiveIban);
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                accountingSnapshotCapture: capture,
                logger: logger);
            var fundAccountId = Guid.NewGuid();
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-REDACT",
                    "Redaction test brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-1),
                    "tests"));

            await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", sensitiveIban, "ops-review"));

            var entry = logger.Entries.Should().ContainSingle().Subject;
            entry.Message.Should().NotContain(sensitiveIban);
            (entry.Exception?.ToString() ?? string.Empty).Should().NotContain(sensitiveIban);
            entry.Exception.Should().BeNull(
                "capture exceptions may echo sensitive account identifiers and must not be attached to logs");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("account")]
    [InlineData("account-currency")]
    [InlineData("position-currency")]
    public async Task RunSyncAsync_PortfolioScopeMismatchDegradesAndDoesNotCaptureAccountingHistory(
        string mismatch)
    {
        var root = CreateTempRoot();
        try
        {
            var capture = Substitute.For<IAccountingPositionSnapshotCaptureService>();
            var (service, serviceProvider) = CreateService(
                root,
                new MismatchedPortfolioAdapter("alpaca", mismatch),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                accountingSnapshotCapture: capture);
            var fundAccountId = Guid.NewGuid();
            var accountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await accountService.CreateAccountAsync(new CreateAccountRequest(
                fundAccountId,
                AccountTypeDto.Brokerage,
                "BRK-SCOPE-MISMATCH",
                "Scope mismatch brokerage",
                "USD",
                DateTimeOffset.UtcNow.AddDays(-10),
                "tests"));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-EXPECTED", "ops-review"));

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            status.PositionCount.Should().Be(0);
            status.LastError.Should().Contain("Portfolio snapshot failed");
            await capture.DidNotReceive().CaptureBrokerageSyncAsync(
                Arg.Any<FundAccountBrokerageSyncActivityDto>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_FarFuturePortfolioTimestampDoesNotCaptureOrPoisonAccountingHistory()
    {
        var root = CreateTempRoot();
        try
        {
            var serverSyncedAt = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);
            var providerRetrievedAt = serverSyncedAt.AddMinutes(5).AddTicks(1);
            var capture = Substitute.For<IAccountingPositionSnapshotCaptureService>();
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca", providerRetrievedAt),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                accountingSnapshotCapture: capture,
                timeProvider: new FixedTimeProvider(serverSyncedAt));
            var fundAccountId = Guid.NewGuid();
            var accountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await accountService.CreateAccountAsync(new CreateAccountRequest(
                fundAccountId,
                AccountTypeDto.Brokerage,
                "BRK-FUTURE-TIMESTAMP",
                "Future timestamp brokerage",
                "USD",
                serverSyncedAt.AddDays(-10),
                "tests"));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-FUTURE", "ops-review"));

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            status.PositionCount.Should().Be(0);
            status.LastError.Should().Contain("more than five minutes after server projection sync time");
            status.LastSuccessfulSyncAt.Should().Be(serverSyncedAt,
                "retained projection time must come from the server clock, not a rejected provider timestamp");
            await capture.DidNotReceive().CaptureBrokerageSyncAsync(
                Arg.Any<FundAccountBrokerageSyncActivityDto>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>());

            var projection = await service.GetActivityAsync(fundAccountId);
            projection.Should().NotBeNull();
            projection!.SyncedAt.Should().Be(serverSyncedAt);
            projection.Positions.Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_MultiAccountAllocation_BrokerageSyncPersistsProjectionCursorRawSnapshotAndCoverage()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-001",
                    "Primary Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-123", "ops-review"),
                cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            status.IsLinked.Should().BeTrue();
            status.PositionCount.Should().Be(1);
            status.OpenOrderCount.Should().Be(1);
            status.FillCount.Should().Be(1);
            status.CashTransactionCount.Should().Be(1);
            status.SecurityMissingCount.Should().Be(0);

            var projectionPath = Path.Combine(root, "projections", fundAccountId.ToString("N"), "current.json");
            var cursorPath = Path.Combine(root, "cursors", $"{fundAccountId:N}.json");
            File.Exists(projectionPath).Should().BeTrue("operators need durable brokerage projections after restart");
            File.Exists(cursorPath).Should().BeTrue("re-sync should resume from a durable cursor");
            Directory.GetFiles(Path.Combine(root, "raw", "alpaca", "PA-123"), "*.json").Should().ContainSingle();

            var positions = await service.GetPositionsAsync(fundAccountId, cts.Token);
            positions.Should().ContainSingle(position =>
                position.Symbol == "AAPL" &&
                position.Security != null &&
                position.MarketValue == 18750m);

            var view = await service.GetActivityAsync(fundAccountId, cts.Token);
            view.Should().NotBeNull();
            view!.Orders.Should().ContainSingle(order => order.OrderId == "ord-open-1");
            view.Fills.Should().ContainSingle(fill => fill.OrderId == "ord-fill-1" && fill.RealizedPnl == 125m);
            view.CashTransactions.Should().ContainSingle(cash => cash.TransactionType == "DIV");
            view.CorporateActions.Should().NotBeNull().And.ContainSingle(action =>
                action.EventId == "corp-div-aapl" &&
                action.EventType == "Dividend" &&
                action.Symbol == "AAPL" &&
                action.Amount == 0.24m);

            var restoredStatus = await service.GetStatusAsync(fundAccountId, cts.Token);
            restoredStatus.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            restoredStatus.LastSuccessfulSyncAt.Should().Be(status.LastSuccessfulSyncAt);

            var latestBalance = await fundAccountService.GetLatestBalanceSnapshotAsync(fundAccountId, cts.Token);
            latestBalance.Should().NotBeNull();
            latestBalance!.CashBalance.Should().Be(50000m);
            latestBalance.SecuritiesMarketValue.Should().Be(75000m);

            var reconciliationRuns = await fundAccountService.GetReconciliationRunsAsync(fundAccountId, cts.Token);
            reconciliationRuns.Should().ContainSingle();
            reconciliationRuns[0].Status.Should().NotBeNullOrWhiteSpace();

            var reconciliationResults = await fundAccountService.GetReconciliationResultsAsync(reconciliationRuns[0].ReconciliationRunId, cts.Token);
            reconciliationResults.Should().Contain(result => result.Category == "Cash");

            await service.LinkAccountAsync(fundAccountId,
                new BrokerageAccountLinkRequestDto("alpaca", "PA-RELINKED", "Relinked account", "tests"), cts.Token);
            var relinkedStatus = await service.GetStatusAsync(fundAccountId, cts.Token);
            relinkedStatus.ExternalAccountId.Should().Be("PA-RELINKED");
            relinkedStatus.Health.Should().Be(WorkstationBrokerageSyncHealth.Stale,
                "an explicit relink must not reuse the previous broker account's projection");
            relinkedStatus.LastSuccessfulSyncAt.Should().BeNull();
            var household = await service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId }), cts.Token);
            household.Accounts.Should().BeEmpty();
            household.Positions.Should().BeEmpty();
            household.CurrencyTotals.Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RunSyncAsync_RetainsDeduplicatedActivityHistoryAcrossSyncs()
    {
        var root = CreateTempRoot();
        try
        {
            var activity = new SequencedCashActivityAdapter("alpaca");
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                activity,
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-001",
                    "Primary Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests"),
                cts.Token);
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-123", "ops-review");

            // The provider's window moves on: the second sync repeats "cash-2" and no longer
            // returns "cash-1".
            activity.CashTransactionIds = ["cash-1", "cash-2"];
            (await service.RunSyncAsync(fundAccountId, request, cts.Token)).Health
                .Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            activity.CashTransactionIds = ["cash-2", "cash-3"];
            (await service.RunSyncAsync(fundAccountId, request, cts.Token)).Health
                .Should().Be(WorkstationBrokerageSyncHealth.Healthy);

            (await service.GetActivityForActiveLinkAsync(fundAccountId, cts.Token)).Should().NotBeNull();
            var history = await service.GetCashTransactionHistoryAsync(fundAccountId, cts.Token);
            history.Select(static cash => cash.TransactionId).Should().BeEquivalentTo(["cash-1", "cash-2", "cash-3"]);
            (await service.GetActivityAsync(fundAccountId, cts.Token))!.CashTransactions
                .Select(static cash => cash.TransactionId)
                .Should().BeEquivalentTo(["cash-2", "cash-3"], "the projection stays the latest provider snapshot");
            (await service.GetCashTransactionHistoryAsync(Guid.NewGuid(), cts.Token)).Should().BeEmpty();

            // Rebuild supplementary history from the accepted inbox after an interrupted or
            // lost history projection, even when the provider's current window is empty.
            File.Delete(Path.Combine(root, "activity-history", $"{fundAccountId:N}.json"));
            activity.CashTransactionIds = [];
            (await service.RunSyncAsync(fundAccountId, request, cts.Token)).Health
                .Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            (await service.GetActivityAsync(fundAccountId, cts.Token))!.CashTransactions.Should().BeEmpty();
            (await service.GetCashTransactionHistoryAsync(fundAccountId, cts.Token))
                .Select(static cash => cash.TransactionId)
                .Should().BeEquivalentTo(["cash-1", "cash-2", "cash-3"]);

            var beforeRelink = (await service.GetActivityAsync(fundAccountId, cts.Token))!;
            var retained = await File.ReadAllBytesAsync(beforeRelink.ProjectionPath, cts.Token);

            // After a relink the retained rows belong to the previous external account and must
            // not be served as the new account's activity.
            await service.LinkAccountAsync(fundAccountId,
                new BrokerageAccountLinkRequestDto("alpaca", "PA-RELINKED", "Relinked account", "tests"), cts.Token);
            (await service.GetCashTransactionHistoryAsync(fundAccountId, cts.Token)).Should().BeEmpty();
            (await service.GetFillHistoryAsync(fundAccountId, cts.Token)).Should().BeEmpty();
            // The underlying snapshot survives, but neither current read may serve it for the new link.
            (await File.ReadAllBytesAsync(beforeRelink.ProjectionPath, cts.Token)).Should().Equal(retained);
            (await service.GetActivityAsync(fundAccountId, cts.Token)).Should().BeNull();
            (await service.GetActivityForActiveLinkAsync(fundAccountId, cts.Token)).Should().BeNull();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_BrokerageSyncSuccess_RecordsSharedAccountSyncHistoryWithEvidence()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-HISTORY",
                    "History Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests",
                    Institution: "alpaca",
                    LedgerReference: "BROKERAGE-CASH"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-HISTORY", "ops-review"),
                cts.Token);
            var history = await fundAccountService.GetSyncHistoryAsync(fundAccountId, "brokerage-sync", cts.Token);
            var latest = await fundAccountService.GetLatestSyncHistoryAsync(fundAccountId, "brokerage-sync", cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            history.Should().ContainSingle();
            latest.Should().NotBeNull();
            latest!.Status.Should().Be(AccountSyncStatusDto.Succeeded);
            latest.ProviderLinkStatus.Should().Be(AccountProviderLinkStatusDto.Verified);
            latest.ProviderId.Should().Be("alpaca");
            latest.ExternalAccountId.Should().Be("PA-HISTORY");
            latest.FailureKind.Should().Be(AccountSyncFailureKindDto.None);
            latest.RawEvidencePath.Should().NotBeNullOrWhiteSpace();
            latest.RawEvidencePath.Should().Contain(Path.Combine("raw", "alpaca", "PA-HISTORY"));
            latest.ProjectionEvidencePath.Should().EndWith(Path.Combine("projections", fundAccountId.ToString("N"), "current.json"));
            latest.FreshUntil.Should().BeAfter(latest.CompletedAt!.Value);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_BrokerageSyncCredentialFailure_RecordsStructuredFailureHistory()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new ThrowingPortfolioAdapter("alpaca", "Alpaca credentials are missing."),
                new ThrowingActivityAdapter("alpaca", "Alpaca credentials are missing."),
                includeSecurityLookup: false);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-CREDS",
                    "Credential Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests",
                    Institution: "alpaca",
                    LedgerReference: "BROKERAGE-CASH"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-CREDS", "ops-review"),
                cts.Token);
            var latest = await fundAccountService.GetLatestSyncHistoryAsync(fundAccountId, "brokerage-sync", cts.Token);
            var readiness = await fundAccountService.GetReadinessAsync(fundAccountId, cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            latest.Should().NotBeNull();
            latest!.Status.Should().Be(AccountSyncStatusDto.Failed);
            latest.FailureKind.Should().Be(AccountSyncFailureKindDto.CredentialMissing);
            latest.ProviderLinkStatus.Should().Be(AccountProviderLinkStatusDto.Expired);
            latest.FailureMessage.Should().Contain("Alpaca credentials are missing.");
            readiness.Should().NotBeNull();
            readiness!.Issues.Should().Contain(issue => issue.Code == "account.sync.failed");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_BrokerageSyncSecurityCoverageGap_RecordsReadinessIssue()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: false);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-SECM",
                    "Security Coverage Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests",
                    Institution: "alpaca",
                    LedgerReference: "BROKERAGE-CASH"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-SECM", "ops-review"),
                cts.Token);
            var latest = await fundAccountService.GetLatestSyncHistoryAsync(fundAccountId, "brokerage-sync", cts.Token);
            var readiness = await fundAccountService.GetReadinessAsync(fundAccountId, cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            latest.Should().NotBeNull();
            latest!.Status.Should().Be(AccountSyncStatusDto.Degraded);
            latest.SecurityMissingCount.Should().Be(1);
            readiness.Should().NotBeNull();
            readiness!.Issues.Should().Contain(issue =>
                issue.Code == "account.security_master.coverage_missing"
                && issue.ProviderId == "alpaca"
                && issue.ExternalAccountId == "PA-SECM");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }


    [Theory]
    [InlineData("ibkr", "DU-7001")]
    [InlineData("robinhood", "RH-9001")]
    [InlineData("stocksharp", "SS-3001")]
    public async Task Scenario_BrokerageSyncDegradedSecurityCoverage_ProjectsProviderSpecificReadinessClaims(
        string providerId,
        string externalAccountId)
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter(providerId),
                new FixedActivityAdapter(providerId),
                includeSecurityLookup: false);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    $"BRK-{providerId.ToUpperInvariant()}",
                    $"{providerId} Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-10),
                    "tests",
                    Institution: providerId,
                    LedgerReference: "BROKERAGE-CASH"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto(providerId, externalAccountId, "ops-review"),
                cts.Token);
            var latest = await fundAccountService.GetLatestSyncHistoryAsync(fundAccountId, "brokerage-sync", cts.Token);
            var readiness = await fundAccountService.GetReadinessAsync(fundAccountId, cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            latest.Should().NotBeNull();
            latest!.Status.Should().Be(AccountSyncStatusDto.Degraded);
            latest.ProviderId.Should().Be(providerId);
            latest.ExternalAccountId.Should().Be(externalAccountId);
            latest.SecurityMissingCount.Should().BeGreaterThan(0);
            readiness.Should().NotBeNull();
            readiness!.Issues.Should().Contain(issue =>
                issue.Code == "account.security_master.coverage_missing"
                && issue.ProviderId == providerId
                && issue.ExternalAccountId == externalAccountId);
            readiness.Issues.Should().NotContain(issue => issue.Code == "account.sync.failed");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_LinkedFundAccount_BrokerageStatusUsesStatusDtoBeforeLegacyProjectionExists()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-LINKED",
                    "Linked Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-1),
                    "tests",
                    Institution: "alpaca",
                    PortfolioId: "portfolio-linked",
                    CustodianDetails: new CustodianAccountDetailsDto(
                        "PA-LINKED",
                        DtcParticipantCode: null,
                        CrestMemberCode: null,
                        EuroclearAccountNumber: null,
                        ClearstreamAccountNumber: null,
                        PrimebrokerGiveupCode: null,
                        SafekeepingLocation: null,
                        ServiceAgreementReference: null)),
                cts.Token);

            var status = await service.GetStatusAsync(fundAccountId, cts.Token);

            status.FundAccountId.Should().Be(fundAccountId);
            status.ProviderId.Should().Be("alpaca");
            status.ExternalAccountId.Should().Be("PA-LINKED");
            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Stale);
            status.IsLinked.Should().BeTrue();
            status.IsStale.Should().BeTrue();
            status.LastSuccessfulSyncAt.Should().BeNull();
            status.Warnings.Should().Contain("Brokerage account is linked, but no sync has been run.");
            File.Exists(Path.Combine(root, "projections", fundAccountId.ToString("N"), "current.json"))
                .Should().BeFalse("status readiness must not depend on the deprecated standalone projection before first sync");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_ProviderAccountIdWithPathCharacters_BrokerageSyncUsesPortableRawSnapshotPath()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-PORTABLE",
                    "Portable Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-1),
                    "tests"),
                cts.Token);

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA:123/OPS?", "ops-review"),
                cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            Directory.GetFiles(Path.Combine(root, "raw", "alpaca", "PA_123_OPS_"), "*.json")
                .Should()
                .ContainSingle("raw brokerage evidence paths must be stable across Windows, Linux, and macOS");
            Directory.Exists(Path.Combine(root, "raw", "alpaca", "PA:123"))
                .Should()
                .BeFalse("provider account ids must not create OS-specific nested raw snapshot folders");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_BrokerageCredentialOutage_BrokerageSyncReportsFailedProjectionAndWarnings()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, _) = CreateService(
                root,
                new ThrowingPortfolioAdapter("alpaca", "Alpaca credentials are missing."),
                new ThrowingActivityAdapter("alpaca", "Alpaca credentials are missing."),
                includeSecurityLookup: false);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-404", "ops-review"),
                cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            status.LastSuccessfulSyncAt.Should().BeNull();
            status.LastError.Should().Contain("Alpaca credentials are missing.");
            status.Warnings.Should().Contain(warning => warning.Contains("Portfolio snapshot failed", StringComparison.OrdinalIgnoreCase));
            status.Warnings.Should().Contain(warning => warning.Contains("Activity snapshot failed", StringComparison.OrdinalIgnoreCase));

            var projectionPath = Path.Combine(root, "projections", fundAccountId.ToString("N"), "current.json");
            File.Exists(projectionPath).Should().BeTrue("failed sync status must survive restart for the operator");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_BrokerageFreshnessWindow_ExpiredProjectionReturnsStaleStatusWarning()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true,
                staleAfter: TimeSpan.Zero);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-STALE",
                    "Stale Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-2),
                    "tests"),
                cts.Token);

            var synced = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-STALE", "ops-review"),
                cts.Token);
            synced.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            synced.IsStale.Should().BeFalse();

            var restored = await service.GetStatusAsync(fundAccountId, cts.Token);

            restored.Health.Should().Be(WorkstationBrokerageSyncHealth.Stale);
            restored.IsStale.Should().BeTrue();
            restored.LastSuccessfulSyncAt.Should().Be(synced.LastSuccessfulSyncAt);
            restored.Warnings.Should().Contain("Brokerage sync is stale.");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_ProviderFeedInterruption_BrokerageSyncHonorsCancellationBeforePersistence()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, _) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            Func<Task> act = async () => await service.RunSyncAsync(
                    Guid.NewGuid(),
                    new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-CANCEL", "ops-review"),
                    cts.Token)
                .ConfigureAwait(false);

            await act.Should().ThrowAsync<OperationCanceledException>();
            Directory.Exists(Path.Combine(root, "projections")).Should().BeFalse();
            Directory.Exists(Path.Combine(root, "raw")).Should().BeFalse();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_RunDerivedAndAccountSyncSnapshots_ContinuityDeltaIsEmitted()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-CONT",
                    "Continuity Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-2),
                    "tests"),
                cts.Token);
            await fundAccountService.RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(
                    fundAccountId,
                    DateOnly.FromDateTime(DateTime.UtcNow),
                    "USD",
                    CashBalance: 49900m,
                    Source: "run-derived:paper",
                    RecordedBy: "tests"),
                cts.Token);

            _ = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-CONT", "ops-review"),
                cts.Token);

            var runs = await fundAccountService.GetReconciliationRunsAsync(fundAccountId, cts.Token);
            var results = await fundAccountService.GetReconciliationResultsAsync(runs[0].ReconciliationRunId, cts.Token);
            results.Should().ContainSingle(r => r.CheckLabel == "RunVsAccountSyncCashContinuity" && r.Category == "Continuity" && r.IsMatch == false);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_NullSourceSnapshotPresent_ReconciliationStillCompletes()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();
            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "BRK-NULLSRC",
                    "Null Source Brokerage",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-2),
                    "tests"),
                cts.Token);

            var snapshotBody = $$"""
                                 {
                                   "accountId": "{{fundAccountId}}",
                                   "asOfDate": "{{DateOnly.FromDateTime(DateTime.UtcNow):yyyy-MM-dd}}",
                                   "currency": "USD",
                                   "cashBalance": 49900,
                                   "source": null,
                                   "recordedBy": "tests"
                                 }
                                 """;
            var request = JsonSerializer.Deserialize(
                snapshotBody,
                FundStructureContractsJsonContext.Default.RecordAccountBalanceSnapshotRequest);
            request.Should().NotBeNull();

            await fundAccountService.RecordBalanceSnapshotAsync(request!, cts.Token);
            var status = await service.RunSyncAsync(
                fundAccountId,
                new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-NULLSRC", "ops-review"),
                cts.Token);

            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            var reconciliationRuns = await fundAccountService.GetReconciliationRunsAsync(fundAccountId, cts.Token);
            reconciliationRuns.Should().ContainSingle(run => run.ReconciliationRunId != Guid.Empty);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task DiscoverAccountsAsync_ShouldIncludeAFundAccountLinkedOnlyByItsMetadata()
    {
        var root = CreateTempRoot();
        try
        {
            // A link need not be persisted to exist: ResolveLinkAsync falls back to the account's
            // Institution, or the configured default provider, with its SubAccountNumber, PortfolioId
            // or AccountCode. Building the candidate list from links/*.json alone made discovery
            // disagree with the status and sync routes, which treat such an account as linked -- so an
            // authorized caller saw no matching account at all.
            var providerId = "alpaca";
            var inferredExternalAccountId = "AL-INFERRED";
            var catalog = new FixedAccountCatalog(
                providerId,
                [BuildExternalAccount(providerId, inferredExternalAccountId)]);
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter(providerId),
                new FixedActivityAdapter(providerId),
                includeSecurityLookup: true,
                catalogs: [catalog]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var fundAccountId = Guid.NewGuid();
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    inferredExternalAccountId,
                    inferredExternalAccountId,
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-1),
                    "tests"),
                cts.Token);

            // Deliberately no LinkAccountAsync: the account code is the whole link.
            IReadOnlyCollection<Guid>? candidates = null;
            var discovered = await service.DiscoverAccountsAsync(
                (fundAccountIds, _) =>
                {
                    candidates = fundAccountIds.ToArray();
                    return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId });
                },
                ct: cts.Token);

            candidates.Should().Contain(fundAccountId, "an account linked by metadata is still a candidate");
            discovered.Should().ContainSingle().Which.AccountId.Should().Be(inferredExternalAccountId);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task DiscoverAccountsAsync_LinkRetainedUnderAProviderAlias_StillMatchesItsCatalogEntry()
    {
        var root = CreateTempRoot();
        try
        {
            const string providerId = "alpaca";
            const string accountNumber = "PA3ALPACA01";
            const string retainedUuid = "d23b8f95-7654-4c6e-8bf8-b0d4ed1796c2";
            // The catalog names the account by its account number and declares the UUID an alias.
            var catalog = new FixedAccountCatalog(providerId,
            [
                BuildExternalAccount(providerId, accountNumber) with
                {
                    Metadata = new Dictionary<string, string> { [BrokerageExternalAccountMetadata.AccountIdAliases] = retainedUuid }
                },
                BuildExternalAccount(providerId, "PA9SOMEONEELSE") with
                {
                    Metadata = new Dictionary<string, string> { [BrokerageExternalAccountMetadata.AccountIdAliases] = "another-uuid" }
                }
            ]);
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter(providerId),
                new FixedActivityAdapter(providerId),
                includeSecurityLookup: true,
                catalogs: [catalog]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountId = Guid.NewGuid();
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(fundAccountId, AccountTypeDto.Brokerage, "BRK-ALIAS", "BRK-ALIAS", "USD",
                    DateTimeOffset.UtcNow.AddDays(-1), "tests"),
                cts.Token);
            await service.LinkAccountAsync(
                fundAccountId,
                new BrokerageAccountLinkRequestDto(providerId, retainedUuid, "Retained under the UUID", "tests"),
                cts.Token);

            var authorized = await service.DiscoverAccountsAsync(
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { fundAccountId }), ct: cts.Token);
            var unauthorized = await service.DiscoverAccountsAsync(
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), ct: cts.Token);

            authorized.Should().ContainSingle("only the account behind the caller's own link is visible")
                .Which.AccountId.Should().Be(accountNumber);
            unauthorized.Should().BeEmpty("an alias never widens the authorization filter");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task DiscoverAccountsAsync_ReturnsOnlyAuthorizedLinkedAccountsInOneBatch()
    {
        var root = CreateTempRoot();
        try
        {
            var providerId = "robinhood";
            var allowedExternalAccountId = "RH-ALLOWED";
            var deniedExternalAccountId = "RH-DENIED";
            var unlinkedExternalAccountId = "RH-UNLINKED";
            var otherProviderExternalAccountId = "PA-UNLINKED";
            var catalog = new FixedAccountCatalog(
                providerId,
                [
                    BuildExternalAccount(providerId, allowedExternalAccountId),
                    BuildExternalAccount(providerId, deniedExternalAccountId),
                    BuildExternalAccount(providerId, unlinkedExternalAccountId)
                ]);
            var otherProviderCatalog = new FixedAccountCatalog(
                "alpaca",
                [BuildExternalAccount("alpaca", otherProviderExternalAccountId)]);
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter(providerId),
                new FixedActivityAdapter(providerId),
                includeSecurityLookup: true,
                catalogs: [catalog, otherProviderCatalog]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();
            var allowedFundAccountId = Guid.NewGuid();
            var deniedFundAccountId = Guid.NewGuid();
            foreach (var account in new[]
                     {
                         (Id: allowedFundAccountId, Code: "BRK-DISC-ALLOWED"),
                         (Id: deniedFundAccountId, Code: "BRK-DISC-DENIED")
                     })
            {
                await fundAccountService.CreateAccountAsync(
                    new CreateAccountRequest(
                        account.Id,
                        AccountTypeDto.Brokerage,
                        account.Code,
                        account.Code,
                        "USD",
                        DateTimeOffset.UtcNow.AddDays(-1),
                        "tests"),
                    cts.Token);
            }

            await service.LinkAccountAsync(
                allowedFundAccountId,
                new BrokerageAccountLinkRequestDto(providerId, allowedExternalAccountId, "Allowed", "tests"),
                cts.Token);
            await service.LinkAccountAsync(
                deniedFundAccountId,
                new BrokerageAccountLinkRequestDto(providerId, deniedExternalAccountId, "Denied", "tests"),
                cts.Token);

            var authorizationCalls = 0;
            IReadOnlyCollection<Guid>? authorizationCandidates = null;
            var discovered = await service.DiscoverAccountsAsync(
                (fundAccountIds, _) =>
                {
                    authorizationCalls++;
                    authorizationCandidates = fundAccountIds.ToArray();
                    return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { allowedFundAccountId });
                },
                ct: cts.Token);

            authorizationCalls.Should().Be(1);
            authorizationCandidates.Should().BeEquivalentTo([allowedFundAccountId, deniedFundAccountId]);
            discovered.Should().ContainSingle().Which.AccountId.Should().Be(allowedExternalAccountId);
            catalog.GetAccountsCalls.Should().Be(1);
            otherProviderCatalog.GetAccountsCalls.Should().Be(0, "scoped discovery should not enumerate a provider with no authorized links");

            var adminDiscovery = await service.DiscoverAccountsAsync(
                (_, _) =>
                {
                    authorizationCalls++;
                    return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
                },
                includeUnlinkedAccounts: true,
                ct: cts.Token);

            authorizationCalls.Should().Be(1, "the explicit administrator view does not need scoped link authorization");
            adminDiscovery.Select(static account => account.AccountId).Should().BeEquivalentTo(
                [allowedExternalAccountId, deniedExternalAccountId, unlinkedExternalAccountId, otherProviderExternalAccountId]);
            otherProviderCatalog.GetAccountsCalls.Should().Be(1);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scenario_RobinhoodThreeAccountLinks_BrokerageSyncPreservesAccountKindsAndHouseholdRollup(bool complete)
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("robinhood", complete: complete),
                new FixedActivityAdapter("robinhood"),
                includeSecurityLookup: true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();
            var accountSpecs = new[]
            {
                new { AccountId = Guid.NewGuid(), Code = "RH-ROTH", Name = "Robinhood Roth IRA", Kind = BrokerageAccountKindDto.RothIra },
                new { AccountId = Guid.NewGuid(), Code = "RH-TRAD", Name = "Robinhood Traditional IRA", Kind = BrokerageAccountKindDto.TraditionalIra },
                new { AccountId = Guid.NewGuid(), Code = "RH-TAX", Name = "Robinhood Brokerage", Kind = BrokerageAccountKindDto.TaxableBrokerage }
            };

            foreach (var spec in accountSpecs)
            {
                await fundAccountService.CreateAccountAsync(
                    new CreateAccountRequest(
                        spec.AccountId,
                        AccountTypeDto.Brokerage,
                        spec.Code,
                        spec.Name,
                        "USD",
                        DateTimeOffset.UtcNow.AddDays(-30),
                        "tests"),
                    cts.Token);

                var link = await service.LinkAccountAsync(
                    spec.AccountId,
                    new BrokerageAccountLinkRequestDto("robinhood", spec.Code, spec.Name, "ops-review", spec.Kind),
                    cts.Token);

                link.Should().NotBeNull();
                link!.AccountKind.Should().Be(spec.Kind);

                var preSyncStatus = await service.GetStatusAsync(spec.AccountId, cts.Token);
                preSyncStatus.ProviderId.Should().Be("robinhood");
                preSyncStatus.ExternalAccountId.Should().Be(spec.Code);
                preSyncStatus.AccountKind.Should().Be(spec.Kind);

                var status = await service.RunSyncAsync(spec.AccountId, request: null, cts.Token);
                status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
                status.AccountKind.Should().Be(spec.Kind);
            }

            var authorizationCalls = 0;
            IReadOnlyCollection<Guid>? authorizationCandidates = null;
            var household = await service.GetHouseholdAsync(
                "robinhood",
                (fundAccountIds, _) =>
                {
                    authorizationCalls++;
                    authorizationCandidates = fundAccountIds.ToArray();
                    return Task.FromResult<IReadOnlySet<Guid>>(fundAccountIds.ToHashSet());
                },
                cts.Token);

            authorizationCalls.Should().Be(1);
            authorizationCandidates.Should().BeEquivalentTo(accountSpecs.Select(static spec => spec.AccountId));
            household.ProviderId.Should().Be("robinhood");
            household.Accounts.Should().HaveCount(3);
            household.Accounts.Select(static account => account.AccountKind).Should().BeEquivalentTo([
                BrokerageAccountKindDto.RothIra,
                BrokerageAccountKindDto.TraditionalIra,
                BrokerageAccountKindDto.TaxableBrokerage
            ]);
            var total = household.CurrencyTotals.Should().ContainSingle().Which;
            total.Currency.Should().Be("USD");
            total.Cash.Should().Be(150000m);
            total.Equity.Should().Be(375000m);
            total.AccountCount.Should().Be(3);
            household.Positions.Should().HaveCount(3);
            total.CashValue!.CoveredCount.Should().Be(complete ? 3 : 0);
            total.CashValue.TotalCount.Should().Be(3);
            if (complete)
            {
                household.Accounts.Should().OnlyContain(a => a.CashValue!.ExactValue == "50000"
                    && a.CashValue.Currency == "USD" && a.EquityValue!.ExactValue == "125000"
                    && a.BuyingPowerValue!.ExactValue == "95000");
                total.CashValue.ExactValue.Should().Be("150000");
                total.EquityValue!.ExactValue.Should().Be("375000");
                household.Positions.Should().OnlyContain(p => p.QuantityValue!.ExactValue == "100"
                    && p.MarketPriceValue!.ExactValue == "187.50" && p.AverageEntryPriceValue!.ExactValue == "180"
                    && p.MarketValueAmount!.ExactValue == "18750" && p.MarketValueAmount.Currency == "USD"
                    && p.UnrealizedPnlValue!.ExactValue == "750");
            }
            else
            {
                household.Accounts.Should().OnlyContain(a => a.CashValue!.Availability == WorkstationFinancialAvailability.Unavailable
                    && a.EquityValue!.ExactValue == null && a.BuyingPowerValue!.ExactValue == null);
                total.CashValue.ExactValue.Should().BeNull();
                total.EquityValue!.ExactValue.Should().BeNull();
                household.Positions.Should().OnlyContain(p => p.QuantityValue!.ExactValue == null
                    && p.MarketPriceValue!.ExactValue == null && p.MarketValueAmount!.ExactValue == null);
            }

            var allowedAccountId = accountSpecs[0].AccountId;
            var scopedHousehold = await service.GetHouseholdAsync(
                "robinhood",
                (fundAccountIds, _) =>
                {
                    authorizationCalls++;
                    authorizationCandidates = fundAccountIds.ToArray();
                    return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { allowedAccountId });
                },
                cts.Token);

            authorizationCalls.Should().Be(2, "each household request authorizes its projection candidates once");
            authorizationCandidates.Should().BeEquivalentTo(accountSpecs.Select(static spec => spec.AccountId));
            scopedHousehold.Accounts.Should().ContainSingle(account => account.FundAccountId == allowedAccountId);
            scopedHousehold.Positions.Should().OnlyContain(position => position.FundAccountId == allowedAccountId);
            var scoped = scopedHousehold.CurrencyTotals.Should().ContainSingle().Which;
            scoped.Currency.Should().Be("USD");
            scoped.Cash.Should().Be(50000m);
            scoped.Equity.Should().Be(125000m);
            scoped.AccountCount.Should().Be(1);
            scoped.CashValue!.ExactValue.Should().Be(complete ? "50000" : null);
            scoped.EquityValue!.ExactValue.Should().Be(complete ? "125000" : null);
            scoped.CashValue.TotalCount.Should().Be(1);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void HouseholdCurrencyTotals_GroupByCurrencyAndNeverCountUnknownBalancesAsZero()
    {
        static BrokerageHouseholdAccountDto Account(string? currency, decimal? cash, decimal? equity, decimal? buyingPower)
            => new(Guid.NewGuid(), "alpaca", "ext", "Account", BrokerageAccountKindDto.TaxableBrokerage,
                WorkstationBrokerageSyncHealth.Healthy, cash, equity, buyingPower, currency,
                DateTimeOffset.UtcNow, 0, 0, [],
                CashValue: WorkstationFinancialValueDto.FromDecimal(cash, "Cash", currency),
                EquityValue: WorkstationFinancialValueDto.FromDecimal(equity, "Equity", currency));

        var totals = BrokeragePortfolioSyncService.BuildCurrencyTotals([
            Account("USD", 100m, 1000m, 4000m),
            Account("USD", 50m, 500m, 100m),
            Account("EUR", 10m, null, 20m),
            Account("EUR", 5m, 60m, null),
            Account(null, 999m, 999m, 999m)
        ]);

        totals.Select(t => (t.Currency, t.Cash, t.Equity, t.AccountCount)).Should().Equal(
            ("EUR", 15m, null, 2), ("USD", 150m, 1500m, 2));
        totals[0].CashValue!.ExactValue.Should().Be("15");
        totals[0].CashValue!.Currency.Should().Be("EUR");
        totals[0].EquityValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        totals[0].EquityValue!.CoveredCount.Should().Be(1);
        totals[0].EquityValue!.TotalCount.Should().Be(2);
        totals[1].EquityValue!.ExactValue.Should().Be("1500");
        totals[1].EquityValue!.Currency.Should().Be("USD");
    }

    [Fact]
    public async Task Scenario_RobinhoodCashFlowAndPerformance_BrokerageSyncReportsCashAdjustedHistory()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("robinhood"),
                new FixedActivityAdapter("robinhood", attestWindow: true),
                includeSecurityLookup: true, timeProvider: new FixedTimeProvider(SyntheticDayEnd.AddSeconds(-1)));
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "RH-ROTH",
                    "Robinhood Roth IRA",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-30),
                    "tests"),
                cts.Token);
            await service.LinkAccountAsync(
                fundAccountId,
                new BrokerageAccountLinkRequestDto("robinhood", "RH-ROTH", "Robinhood Roth IRA", "ops-review", BrokerageAccountKindDto.RothIra),
                cts.Token);
            await fundAccountService.RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(
                    fundAccountId,
                    DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)),
                    "USD",
                    CashBalance: 49000m,
                    SecuritiesMarketValue: 71000m,
                    Source: "brokerage-sync:robinhood",
                    RecordedBy: "tests",
                    ExternalReference: "RH-ROTH"),
                cts.Token);

            _ = await service.RunSyncAsync(fundAccountId, request: null, cts.Token);

            var cashFlow = await service.GetCashFlowAsync(fundAccountId, null, null, cts.Token);
            cashFlow.AccountKind.Should().Be(BrokerageAccountKindDto.RothIra);
            cashFlow.TransactionCount.Should().Be(1);
            cashFlow.NetCashFlow.Should().Be(42.50m);
            cashFlow.Entries.Should().ContainSingle(entry => entry.Category == "Dividend");

            var performance = await service.GetPerformanceAsync(fundAccountId, null, null, cts.Token);
            performance.HasSufficientHistory.Should().BeTrue();
            performance.BeginningEquity.Should().Be(120000m);
            performance.EndingEquity.Should().Be(125000m);
            performance.NetCashFlow.Should().Be(42.50m);
            performance.CashAdjustedReturn.Should().Be(4957.50m);
            var timeWeighted = performance.ReturnFigures.Should()
                .ContainSingle(figure => figure.Convention == "TimeWeighted").Subject;
            timeWeighted.Status.Should().Be("Reported");
            // 125,000 / 120,000 − 1: the 42.50 dividend is income inside the return, not capital.
            timeWeighted.Value.Should().Be(0.0416666667m);
            timeWeighted.Source.Should().Be(PerformanceReturnFigures.BrokerageSource);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_CashOnlyBalanceHistory_BrokeragePerformanceIncludesHistoryWithoutSecuritiesValue()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, serviceProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("robinhood"),
                new CashWindowAdapter("robinhood")
                {
                    RetrievedAt = SyntheticDayEnd,
                    Window = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), SyntheticDayEnd)
                },
                includeSecurityLookup: true, timeProvider: new FixedTimeProvider(SyntheticDayEnd.AddSeconds(-1)));
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fundAccountService = serviceProvider.GetRequiredService<IFundAccountService>();

            await fundAccountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "RH-CASHONLY",
                    "Robinhood Cash History",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-30),
                    "tests"),
                cts.Token);
            await service.LinkAccountAsync(
                fundAccountId,
                new BrokerageAccountLinkRequestDto("robinhood", "RH-CASHONLY", "Robinhood Cash History", "ops-review", BrokerageAccountKindDto.TaxableBrokerage),
                cts.Token);
            await fundAccountService.RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(
                    fundAccountId,
                    new DateOnly(2026, 1, 1),
                    "USD",
                    CashBalance: 10000m,
                    Source: "manual-opening-balance",
                    RecordedBy: "tests"),
                cts.Token);
            await fundAccountService.RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(
                    fundAccountId,
                    new DateOnly(2026, 2, 1),
                    "USD",
                    CashBalance: 11000m,
                    SecuritiesMarketValue: 14000m,
                    Source: "brokerage-sync:robinhood",
                    RecordedBy: "tests",
                    ExternalReference: "RH-CASHONLY"),
                cts.Token);

            AssertPerformanceUnavailable(await service.GetPerformanceAsync(fundAccountId, null, null, cts.Token));
            await service.RunSyncAsync(fundAccountId, request: null, cts.Token);

            var performance = await service.GetPerformanceAsync(
                fundAccountId,
                new DateOnly(2026, 1, 1),
                new DateOnly(2026, 2, 1),
                cts.Token);

            performance.HasSufficientHistory.Should().BeTrue();
            performance.Points.Should().HaveCount(2);
            performance.Points[0].Equity.Should().Be(10000m, "cash-only history snapshots should still contribute usable beginning equity");
            performance.Points[1].Equity.Should().Be(25000m);
            performance.BeginningEquity.Should().Be(10000m);
            performance.EndingEquity.Should().Be(25000m);
            performance.CashAdjustedReturn.Should().Be(15000m);
            performance.Warnings.Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_AccountReadModelContracts_BrokerageSyncUsesSplitQueryAndManagementContracts()
    {
        var root = CreateTempRoot();
        try
        {
            var accountService = new InMemoryFundAccountService();
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(SyntheticDayEnd.AddSeconds(-1)));
            services.AddSingleton<IAccountQueryService>(accountService);
            services.AddSingleton<IAccountManagementService>(accountService);
            services.AddSingleton<ISecurityReferenceLookup>(new StaticSecurityReferenceLookup());
            await using var serviceProvider = services.BuildServiceProvider();
            var service = new BrokeragePortfolioSyncService(
                new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "robinhood"),
                catalogs: [],
                portfolioAdapters: [new FixedPortfolioAdapter("robinhood")],
                activityAdapters: [new FixedActivityAdapter("robinhood", attestWindow: true)],
                services: serviceProvider,
                logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await accountService.CreateAccountAsync(
                new CreateAccountRequest(
                    fundAccountId,
                    AccountTypeDto.Brokerage,
                    "RH-QRY",
                    "Robinhood query-only account",
                    "USD",
                    DateTimeOffset.UtcNow.AddDays(-30),
                    "tests"),
                cts.Token);
            await accountService.RecordBalanceSnapshotAsync(
                new RecordAccountBalanceSnapshotRequest(
                    fundAccountId,
                    DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)),
                    "USD",
                    CashBalance: 100000m,
                    Source: "import:cash-only",
                    RecordedBy: "tests"),
                cts.Token);

            var link = await service.LinkAccountAsync(
                fundAccountId,
                new BrokerageAccountLinkRequestDto("robinhood", "RH-QRY", "Robinhood query-only account", "ops-review", BrokerageAccountKindDto.TaxableBrokerage),
                cts.Token);
            var status = await service.RunSyncAsync(fundAccountId, request: null, cts.Token);
            var latestSnapshot = await accountService.GetLatestBalanceSnapshotAsync(fundAccountId, cts.Token);
            var performance = await service.GetPerformanceAsync(fundAccountId, null, null, cts.Token);
            var reconciliationRuns = await accountService.GetReconciliationRunsAsync(fundAccountId, cts.Token);

            link.Should().NotBeNull("brokerage links should resolve accounts through the query contract");
            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            latestSnapshot.Should().NotBeNull("brokerage sync should record account snapshots through the management contract");
            latestSnapshot!.SecuritiesMarketValue.Should().Be(75000m);
            performance.HasSufficientHistory.Should().BeTrue("performance should read balance history from the query contract");
            performance.BeginningEquity.Should().Be(100000m, "cash-only history must treat missing securities value as zero");
            performance.EndingEquity.Should().Be(125000m);
            reconciliationRuns.Should().ContainSingle("snapshot enrichment should still trigger account reconciliation through the management contract");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunSyncAsync_FailedOrPartialSyncKeepsLastGoodPositionsAndSuccessTimestamp(
        bool portfolioFails, bool activityFails)
    {
        var root = CreateTempRoot();
        try
        {
            var fundAccountId = Guid.NewGuid();
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-KEEP", "ops-review");
            var (goodService, goodProvider) = CreateService(
                root,
                new FixedPortfolioAdapter("alpaca"),
                new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            await goodProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
                fundAccountId,
                AccountTypeDto.Brokerage,
                "BRK-KEEP",
                "Keep last good brokerage",
                "USD",
                DateTimeOffset.UtcNow.AddDays(-10),
                "tests"));
            var good = await goodService.RunSyncAsync(fundAccountId, request);
            var goodPositions = await goodService.GetPositionsAsync(fundAccountId);
            goodPositions.Should().NotBeEmpty();
            good.LastSuccessfulSyncAt.Should().NotBeNull();

            var (failingService, _) = CreateService(
                root,
                portfolioFails ? new ThrowingPortfolioAdapter("alpaca", "portfolio unavailable") : new FixedPortfolioAdapter("alpaca"),
                activityFails ? new ThrowingActivityAdapter("alpaca", "activity unavailable") : new FixedActivityAdapter("alpaca"),
                includeSecurityLookup: true);
            var status = await failingService.RunSyncAsync(fundAccountId, request);

            status.Health.Should().Be(activityFails
                ? WorkstationBrokerageSyncHealth.Failed
                : WorkstationBrokerageSyncHealth.Degraded);
            var view = await failingService.GetViewAsync(fundAccountId);
            view!.Positions.Select(static position => position.Symbol)
                .Should().Equal(goodPositions.Select(static position => position.Symbol),
                    "a failed portfolio fetch is not evidence that the account holds nothing");
            view.Balance.Should().NotBeNull();
            status.PositionCount.Should().Be(goodPositions.Count);
            status.Warnings.Should().Contain(warning => warning.Contains("carried forward", StringComparison.OrdinalIgnoreCase));
            // Reconciliation judges provider freshness from the sync time and this flag alone,
            // so carried-forward state must not look like a new observation.
            good.IsStale.Should().BeFalse();
            status.IsStale.Should().BeTrue("carried-forward balances and positions are not a fresh provider observation");
            view.Status.IsStale.Should().BeTrue();
            if (activityFails)
            {
                status.LastSuccessfulSyncAt.Should().Be(good.LastSuccessfulSyncAt,
                    "a fully failed attempt must not erase when the account last synced");
                view.Fills.Should().NotBeEmpty();
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    // The broker's statement about the account travels with the retained view, and is listed only for
    // fund accounts the caller is authorized to see.
    [Fact]
    public async Task ReportedAccountState_IsRetainedWithTheView_AndListedOnlyForAuthorizedAccounts()
    {
        var root = CreateTempRoot();
        try
        {
            var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
            var time = new FixedTimeProvider(now);
            var (service, services) = CreateService(root, new AccountStatePortfolioAdapter(now.AddMinutes(-1)),
                new SequencedCashActivityAdapter("alpaca"), includeSecurityLookup: false, timeProvider: time);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var visible = Guid.NewGuid();
            var hidden = Guid.NewGuid();
            foreach (var (id, external) in new[] { (visible, "PA-VISIBLE"), (hidden, "PA-HIDDEN") })
            {
                await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                    external, "Test brokerage", "USD", now.AddDays(-1), "tests"));
                await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));
            }

            var view = await service.GetViewAsync(visible);
            var listed = await service.GetReportedAccountStatesAsync(
                (candidates, _) => Task.FromResult<IReadOnlySet<Guid>>(candidates.Where(id => id == visible).ToHashSet()));
            var none = await service.GetReportedAccountStatesAsync(
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

            var state = view!.AccountState!;
            state.ExternalAccountId.Should().Be("PA-VISIBLE");
            state.ReportedAt.Should().Be(now.AddMinutes(-1));
            state.Status.Should().Be("active");
            state.MarginRegime.Should().Be("RegulationT");
            state.ShortingEnabled.Should().BeFalse("the broker said short selling is not enabled");
            state.TradingBlocked.Should().BeFalse();
            state.OptionsTradingLevel.Should().Be(1);
            state.Restrictions.Should().Equal("pattern_day_trader");
            state.Cash.Should().Be(-12_500m);
            state.BuyingPower.Should().Be(400_000m);
            state.MarginDebit.Should().Be(12_500m, "the debit cash balance is what is borrowed; buying power is not");
            listed.Should().ContainSingle().Which.Should().BeEquivalentTo(state);
            none.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A failed read keeps the last good balance; the broker's account statement stays with it, dated
    // by when the broker was actually read, so the two never disagree.
    [Fact]
    public async Task ReportedAccountState_AfterAFailedPortfolioRead_IsCarriedWithTheBalanceItBelongsTo()
    {
        var root = CreateTempRoot();
        try
        {
            var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
            var time = new FixedTimeProvider(now);
            var adapter = new AccountStatePortfolioAdapter(now.AddMinutes(-1));
            var (service, services) = CreateService(root, adapter, new SequencedCashActivityAdapter("alpaca"),
                includeSecurityLookup: false, timeProvider: time);
            await using var provider = services;
            var accountId = Guid.NewGuid();
            await provider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
                accountId, AccountTypeDto.Brokerage, "PA-1", "Test brokerage", "USD", now.AddDays(-1), "tests"));
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-1", "tests");
            await service.RunSyncAsync(accountId, request);

            time.UtcNow = now.AddHours(2);
            adapter.Fail = true;
            await service.RunSyncAsync(accountId, request);
            var view = await service.GetViewAsync(accountId);
            var state = await service.GetReportedAccountStateAsync(accountId);

            view!.Balance!.Cash.Should().Be(-12_500m, "the last good balance is carried forward");
            state.Should().NotBeNull();
            state!.ReportedAt.Should().Be(now.AddMinutes(-1), "the broker was last read before the failure");
            state.MarginDebit.Should().Be(12_500m);
            state.Cash.Should().Be(view.Balance.Cash);

            var household = await service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { accountId }));
            var cash = household.Accounts.Single().CashValue!;
            cash.Availability.Should().Be(WorkstationFinancialAvailability.Stale);
            cash.ExactValue.Should().Be("-12500");
            cash.ObservedAtUtc.Should().Be(now.AddMinutes(-1));
            household.CurrencyTotals.Single().CashValue!.Availability.Should().Be(WorkstationFinancialAvailability.Stale);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Household_RelinkSameProviderAccount_DropsPreviousConnectionEvenIfNextSyncFails()
    {
        var root = CreateTempRoot();
        try
        {
            var time = new FixedTimeProvider(ScopeTime);
            var adapter = new ScopedBroker { ReportedCash = -12_500m };
            var (container, runtime, tracker) = await CreatePaperConnectionsAsync(root, time);
            await using var provider = container;
            var service = new BrokeragePortfolioSyncService(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [adapter], [adapter], provider, NullLogger<BrokeragePortfolioSyncService>.Instance);
            var id = Guid.NewGuid();
            await AddScopedAccountAsync(provider.GetRequiredService<IFundAccountService>(), id);
            var link = new BrokerageAccountLinkRequestDto("alpaca", ScopeAccount, ConnectionId: "first");
            await runtime.BindAsync("alpaca", "first", "tenant");
            tracker.MarkApplied("alpaca");
            await service.LinkAccountAsync(id, link);
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", ScopeAccount, "tests");
            await service.RunSyncAsync(id, request, passportTenantId: "tenant");
            (await service.GetReportedAccountStateAsync(id))!.ConnectionId.Should().Be("first");
            (await Read()).Accounts.Single().CashValue!.ExactValue.Should().Be("-12500");

            time.UtcNow = ScopeTime.AddMinutes(1);
            await runtime.BindAsync("alpaca", "second", "tenant");
            tracker.MarkApplied("alpaca");
            await service.LinkAccountAsync(id, link with { ConnectionId = "second" });
            (await Read()).Accounts.Should().BeEmpty();
            (await service.GetStatusAsync(id)).LastSuccessfulSyncAt.Should().BeNull();
            (await service.GetActivityForActiveLinkAsync(id)).Should().BeNull();
            (await service.GetReportedAccountStateAsync(id)).Should().BeNull();

            adapter.FailPortfolio = true;
            await service.RunSyncAsync(id, request, passportTenantId: "tenant");
            var current = await Read();
            current.Accounts.Single().Cash.Should().BeNull("a failed read must not inherit the old connection's cash");
            current.Accounts.Single().CashValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            current.CurrencyTotals.Should().BeEmpty();

            adapter.FailPortfolio = false;
            var reads = adapter.Reads;
            var refused = await service.RunSyncAsync(id, request with { ExternalAccountId = "PA-DIFFERENT" },
                passportTenantId: "tenant");
            refused.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            adapter.Reads.Should().Be(reads, "a changed external account cannot use the selected credentials");
            (await service.GetViewAsync(id))!.Link.ConnectionId.Should().Be("second");
            (await Read()).Accounts.Single().Cash.Should().BeNull("the refused request cannot replace the active link");

            Task<BrokerageHouseholdPortfolioDto> Read() => service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { id }));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(-60, 0, WorkstationFinancialAvailability.Stale)]
    [InlineData(0, -60, WorkstationFinancialAvailability.Stale)]
    [InlineData(0, -60, WorkstationFinancialAvailability.Stale, false)]
    [InlineData(10, 0, WorkstationFinancialAvailability.Unavailable)]
    public async Task Household_RecentSyncDoesNotRefreshOldOrInvalidBalanceObservation(
        int sourceOffsetMinutes, int snapshotOffsetMinutes, WorkstationFinancialAvailability expected, bool scoped = true)
    {
        var root = CreateTempRoot();
        try
        {
            var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
            var source = now.AddMinutes(sourceOffsetMinutes);
            var (service, services) = CreateService(root, new AccountStatePortfolioAdapter(source, now.AddMinutes(snapshotOffsetMinutes)),
                new SequencedCashActivityAdapter("alpaca"), includeSecurityLookup: false, timeProvider: new FixedTimeProvider(now));
            await using var provider = services;
            var id = Guid.NewGuid();
            await provider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
                id, AccountTypeDto.Brokerage, "PA-1", "Test brokerage", "USD", now.AddDays(-1), "tests"));
            await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-1", "tests"),
                passportTenantId: scoped ? "tenant" : null, passportCompanyId: scoped ? "company" : null);

            var household = await service.GetHouseholdAsync("alpaca",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { id }),
                passportTenantId: "tenant", passportCompanyId: "company");
            var cash = household.Accounts.Single().CashValue!;
            cash.Availability.Should().Be(expected);
            cash.ExactValue.Should().Be(expected == WorkstationFinancialAvailability.Stale ? "-12500" : null);
            household.CurrencyTotals.Single().CashValue!.Availability.Should().Be(expected);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Household_RobinhoodRetainedZerosDoNotProvePositionFieldsWereReported()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, services) = CreateService(root,
                new FixedPortfolioAdapter("robinhood", complete: true, unrealizedPnl: 0m, averagePrice: 0m),
                new SequencedCashActivityAdapter("robinhood"), includeSecurityLookup: false);
            await using var provider = services;
            var id = Guid.NewGuid();
            await provider.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
                id, AccountTypeDto.Brokerage, "RH-1", "Test brokerage", "USD", DateTimeOffset.UtcNow.AddDays(-1), "tests"));
            await service.RunSyncAsync(id, new WorkstationBrokerageSyncRunRequestDto("robinhood", "RH-1", "tests"),
                passportTenantId: "tenant", passportCompanyId: "company");
            var household = await service.GetHouseholdAsync("robinhood",
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { id }),
                passportTenantId: "tenant", passportCompanyId: "company");
            var position = household.Positions.Single();
            position.QuantityValue!.ExactValue.Should().Be("100");
            position.AverageEntryPriceValue!.ExactValue.Should().BeNull();
            position.UnrealizedPnlValue!.ExactValue.Should().BeNull();
            foreach (var field in new[] { "average-price", "unrealized-pnl" })
            {
                var reference = position.AmountPassports![field];
                reference.Origin.Should().Be("unavailable");
                reference.IsZero.Should().BeFalse();
                (await service.GetPositionPassportAsync(reference.Identity, CancellationToken.None))!.ExactValue.Should().BeNull();
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ReportedAccountState_ForAnAccountNeverSynced_IsNoObservation()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, services) = CreateService(root, new AccountStatePortfolioAdapter(DateTimeOffset.UtcNow),
                new SequencedCashActivityAdapter("alpaca"), includeSecurityLookup: false);
            await using var provider = services;

            (await service.GetReportedAccountStateAsync(Guid.NewGuid())).Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class AccountStatePortfolioAdapter(DateTimeOffset asOf, DateTimeOffset? retrievedAt = null) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";
        public bool Fail { get; set; }

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Fail ? Task.FromException<BrokeragePortfolioSnapshotDto>(new InvalidOperationException("Broker unavailable.")) : Task.FromResult(new BrokeragePortfolioSnapshotDto(
                BuildExternalAccount(ProviderId, externalAccountId),
                new BrokerageBalanceSnapshotDto(-12_500m, 250_000m, 400_000m, "USD", MarginBalance: 12_500m),
                [],
                retrievedAt ?? asOf,
                AccountSnapshot: new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, asOf, "USD", "active",
                    BrokerageMarginRegime.RegulationT, Cash: -12_500m, Equity: 250_000m, BuyingPower: 400_000m,
                    MaintenanceMargin: 60_000m, MarginLoan: 12_500m, TradingBlocked: false, ShortingEnabled: false,
                    OptionsApprovedLevel: 2, OptionsTradingLevel: 1, Restrictions: ["pattern_day_trader"]),
                IsComplete: true));
    }

    private static (BrokeragePortfolioSyncService Service, ServiceProvider Provider) CreateService(
        string root,
        IBrokeragePortfolioSync portfolioAdapter,
        IBrokerageActivitySync activityAdapter,
        bool includeSecurityLookup,
        TimeSpan? staleAfter = null,
        IReadOnlyList<IBrokerageAccountCatalog>? catalogs = null,
        IAccountingPositionSnapshotCaptureService? accountingSnapshotCapture = null,
        TimeProvider? timeProvider = null,
        ILogger<BrokeragePortfolioSyncService>? logger = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        if (includeSecurityLookup)
        {
            services.AddSingleton<ISecurityReferenceLookup>(new StaticSecurityReferenceLookup());
        }
        if (accountingSnapshotCapture is not null)
        {
            services.AddSingleton(accountingSnapshotCapture);
        }
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }
        var serviceProvider = services.BuildServiceProvider();

        var syncService = new BrokeragePortfolioSyncService(
            new BrokeragePortfolioSyncOptions(root, staleAfter ?? TimeSpan.FromMinutes(30), "alpaca"),
            catalogs: catalogs ?? [],
            portfolioAdapters: [portfolioAdapter],
            activityAdapters: [activityAdapter],
            services: serviceProvider,
            logger: logger ?? NullLogger<BrokeragePortfolioSyncService>.Instance);
        return (syncService, serviceProvider);
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "meridian-brokerage-sync-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static BrokerageExternalAccountDto BuildExternalAccount(string providerId, string accountId)
        => new(
            providerId,
            accountId,
            accountId,
            "active",
            "USD",
            DateTimeOffset.UtcNow);

    private sealed class FixedAccountCatalog(
        string providerId,
        IReadOnlyList<BrokerageExternalAccountDto> accounts) : IBrokerageAccountCatalog
    {
        public int GetAccountsCalls { get; private set; }

        public string ProviderId { get; } = providerId;

        public string ProviderDisplayName { get; } = providerId;

        public Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            GetAccountsCalls++;
            return Task.FromResult(accounts);
        }
    }

    private sealed class AccruedPortfolioAdapter(string providerId, decimal? accruedInterest, string? positionCurrency) : IBrokeragePortfolioSync
    {
        public string ProviderId { get; } = providerId;
        public decimal? AccruedInterest { get; set; } = accruedInterest;
        public string? PositionCurrency { get; } = positionCurrency;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                BuildExternalAccount(ProviderId, externalAccountId),
                new BrokerageBalanceSnapshotDto(50_000m, 125_000m, 95_000m, "USD"),
                [
                    new BrokeragePositionSnapshotDto("AAPL", 100_000m, 99m, 101m, 18_750m, 750m, "bond", Currency: PositionCurrency)
                    {
                        AccruedInterest = AccruedInterest,
                        ValuationBasis = BrokeragePositionValuationBasis.CostDerived
                    },
                    new BrokeragePositionSnapshotDto("MSFT", -100m, 105m, 100m, -10_000m, 500m, "equity", Currency: "USD")
                    {
                        AccruedInterest = 0m,
                        ValuationBasis = BrokeragePositionValuationBasis.ProviderReported
                    }
                ],
                DateTimeOffset.UtcNow));
        }
    }

    private sealed class FixedPortfolioAdapter(
        string providerId, DateTimeOffset? retrievedAt = null, bool complete = false, decimal unrealizedPnl = 750m, decimal averagePrice = 180m,
        decimal equity = 125000m) : IBrokeragePortfolioSync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var account = new BrokerageExternalAccountDto(
                ProviderId,
                externalAccountId,
                "Alpaca Paper PA-123",
                "active",
                "USD",
                DateTimeOffset.UtcNow);

            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                account,
                new BrokerageBalanceSnapshotDto(50000m, equity, 95000m, "USD"),
                [
                    new BrokeragePositionSnapshotDto(
                        "AAPL",
                        100m,
                        averagePrice,
                        187.50m,
                        18750m,
                        unrealizedPnl,
                        "equity",
                        Description: "Apple Inc.",
                        PositionId: "pos-aapl",
                        Currency: "USD")
                    {
                        ValuationBasis = BrokeragePositionValuationBasis.ProviderReported
                    }
                ],
                retrievedAt ?? DateTimeOffset.UtcNow, IsComplete: complete));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class PassportPortfolioAdapter(TimeProvider time) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";
        public decimal MarketValue { get; set; } = 18750.125m;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Task.FromResult(new BrokeragePortfolioSnapshotDto(
                BuildExternalAccount(ProviderId, externalAccountId),
                new BrokerageBalanceSnapshotDto(50_000m, 125_000m, 95_000m, "USD"),
                [new BrokeragePositionSnapshotDto("AAPL", 100m, 0m, 190m, MarketValue, 0m,
                    "equity", PositionId: "pos-aapl")
                {
                    ValuationBasis = BrokeragePositionValuationBasis.ProviderReported
                }],
                time.GetUtcNow(), IsComplete: false, CompletenessIssues: ["Average entry price is unavailable."]));
    }

    private sealed class MismatchedPortfolioAdapter(string providerId, string mismatch) : IBrokeragePortfolioSync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var account = new BrokerageExternalAccountDto(
                mismatch == "provider" ? "different-provider" : ProviderId,
                mismatch == "account" ? "PA-DIFFERENT" : externalAccountId,
                "Mismatched account",
                "active",
                mismatch == "account-currency" ? "EUR" : "USD",
                DateTimeOffset.UtcNow);
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                account,
                new BrokerageBalanceSnapshotDto(50_000m, 125_000m, 95_000m, "USD"),
                [
                    new BrokeragePositionSnapshotDto(
                        "AAPL",
                        100m,
                        180m,
                        187.50m,
                        18_750m,
                        750m,
                        "equity",
                        Currency: mismatch == "position-currency" ? "EUR" : "USD")
                ],
                DateTimeOffset.UtcNow));
        }
    }

    private sealed class SequencedCashActivityAdapter(string providerId) : IBrokerageActivitySync
    {
        public string ProviderId { get; } = providerId;

        public IReadOnlyList<string> CashTransactionIds { get; set; } = [];

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokerageActivitySnapshotDto(
                ProviderId,
                externalAccountId,
                DateTimeOffset.UtcNow,
                [],
                [],
                CashTransactionIds
                    .Select(static id => new BrokerageCashTransactionDto(
                        id,
                        "DIV",
                        12m,
                        "USD",
                        ActivityEconomicTime.AddHours(-1),
                        "AAPL"))
                    .ToArray()));
        }
    }

    private static readonly DateTimeOffset SyntheticDayEnd = new(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);

    private sealed class FixedActivityAdapter(string providerId, bool attestWindow = false) : IBrokerageActivitySync
    {
        private readonly DateTimeOffset _sourceTime = ActivityEconomicTime;
        public string ProviderId { get; } = providerId;

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokerageActivitySnapshotDto(
                ProviderId,
                externalAccountId,
                attestWindow ? SyntheticDayEnd : DateTimeOffset.UtcNow,
                [
                    new BrokerageOrderSnapshotDto(
                        "ord-open-1",
                        "client-open-1",
                        "AAPL",
                        OrderSide.Buy,
                        OrderType.Limit,
                        OrderStatus.Accepted,
                        25m,
                        0m,
                        185m,
                        null,
                        _sourceTime.AddMinutes(-8))
                ],
                [
                    new BrokerageFillSnapshotDto(
                        "fill-1",
                        "ord-fill-1",
                        "AAPL",
                        OrderSide.Buy,
                        10m,
                        184.25m,
                        _sourceTime.AddMinutes(-12),
                        "XNAS",
                        0m,
                        125m)
                ],
                [
                    new BrokerageCashTransactionDto(
                        "cash-1",
                        "DIV",
                        42.50m,
                        "USD",
                        _sourceTime.AddDays(-1),
                        "AAPL",
                        "Dividend")
                ],
                CorporateActions:
                [
                    new BrokerageCorporateActionSnapshotDto(
                        "corp-div-aapl",
                        "Dividend",
                        "AAPL",
                        DateOnly.FromDateTime(_sourceTime.UtcDateTime.Date),
                        DateOnly.FromDateTime(_sourceTime.UtcDateTime.Date.AddDays(-2)),
                        Amount: 0.24m,
                        Currency: "USD",
                        Description: "AAPL dividend")
                ], Cursor: attestWindow ? new(null, null, 1, 3, true) : null)
            {
                CashTransactionsSupported = attestWindow ? true : null,
                Coverage = attestWindow ? new(SyntheticDayEnd.AddDays(-3), SyntheticDayEnd) : null
            });
        }
    }

    private sealed class ThrowingPortfolioAdapter(string providerId, string message) : IBrokeragePortfolioSync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ThrowingActivityAdapter(string providerId, string message) : IBrokerageActivitySync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(message);
        }
    }

    private sealed class EchoingAccountPortfolioAdapter(string providerId) : IBrokeragePortfolioSync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Portfolio request for account {externalAccountId} failed.");
        }
    }

    private sealed class EchoingAccountActivityAdapter(string providerId) : IBrokerageActivitySync
    {
        public string ProviderId { get; } = providerId;

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Activity request for account {externalAccountId} failed.");
        }
    }

    private sealed class EchoingAccountCaptureService(string externalAccountId)
        : IAccountingPositionSnapshotCaptureService
    {
        public Task<int> CaptureBrokerageSyncAsync(
            FundAccountBrokerageSyncActivityDto projection,
            DateTimeOffset sourceAsOfUtc,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Capture for account {externalAccountId} failed.");
        }
    }

    private sealed class StaticSecurityReferenceLookup : ISecurityReferenceLookup
    {
        public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<WorkstationSecurityReference?>(string.Equals(symbol, "AAPL", StringComparison.OrdinalIgnoreCase)
                ? new WorkstationSecurityReference(
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    "Apple Inc.",
                    "equity",
                    "USD",
                    SecurityStatusDto.Active,
                    "AAPL")
                : null);
        }
    }
}
