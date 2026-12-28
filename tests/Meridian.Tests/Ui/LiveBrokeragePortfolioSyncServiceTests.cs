using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk.Rules;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class LiveBrokeragePortfolioSyncServiceTests
{
    [Fact]
    public async Task AnotherGatewayCanSupplyTheEvidenceWithoutChangingSharedChecks()
    {
        var fixture = new Fixture();
        var source = (IBrokerageReadinessSource)fixture.Gateway;
        fixture.Gateway.GatewayId.Returns("synthetic");
        source.ProviderId.Returns("synthetic");
        var contract = new BrokerageReadinessContract("synthetic", BrokerageReadinessContract.Required, "SHARE", "OPTION");
        source.ReadinessContract.Returns(contract);
        var current = fixture.Current;
        fixture.Current = current with
        {
            Account = current.Account with { ProviderId = "synthetic" },
            Positions = [current.Positions.Single() with { AssetClass = "SHARE" }],
            AccountSnapshot = current.AccountSnapshot! with { ProviderId = "synthetic" }
        };

        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        fixture.Service.SupportsReadiness("synthetic").Should().BeTrue();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "BROKER-A")).IsReady.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        var unrestricted = fixture.Current;
        fixture.Current = unrestricted with { AccountSnapshot = unrestricted.AccountSnapshot! with { Restrictions = ["liquidation only"] } };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.HasUnresolvedRestrictions.Should().BeTrue();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        fixture.Current = unrestricted with
        {
            RetrievedAt = fixture.Clock.Now,
            Account = unrestricted.Account with { RetrievedAt = fixture.Clock.Now },
            AccountSnapshot = unrestricted.AccountSnapshot! with { AsOf = fixture.Clock.Now }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        source.ReadinessContract.Returns(contract with { Evidence = contract.Evidence & ~BrokerageReadinessEvidence.TradingRestrictions });
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        source.ReadinessContract.Returns(contract);
        fixture.Current = fixture.Current with { AccountSnapshot = fixture.Current.AccountSnapshot! with { TradingBlocked = null } };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Current = fixture.Current with { AccountSnapshot = fixture.Current.AccountSnapshot! with { TradingBlocked = false, Cash = 1m } };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AReportedSuspensionCannotBecomeAnUnrestrictedPermissionObservation(bool inSummary, bool missingDetail)
    {
        var fixture = new Fixture();
        fixture.Current = inSummary
            ? fixture.Current with { Account = fixture.Current.Account with { Status = "suspended" } }
            : fixture.Current with { AccountSnapshot = fixture.Current.AccountSnapshot! with { Status = "suspended" } };
        if (missingDetail)
            fixture.Current = fixture.Current with { AccountSnapshot = null };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.HasUnresolvedRestrictions.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedBalanceReadPreservesTheBlockButCannotReplaceTheEconomicSnapshot(bool firstRead)
    {
        var fixture = new Fixture();
        var previous = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        previous.IsReady.Should().BeTrue();
        var blocked = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            {
                TradingBlocked = true,
                Gaps = BrokerageBalanceGaps.Cash
            }
        };
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(firstRead ? blocked : fixture.Current, firstRead ? fixture.Current : blocked);
        var status = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        status.IsReady.Should().BeFalse();
        status.Snapshot.Should().BeSameAs(previous.Snapshot);
        fixture.Service.GetRiskSnapshot(fixture.AccountId).Should().BeSameAs(previous.Snapshot);
        var permissions = fixture.Service.GetPermissions(fixture.AccountId, "AAPL");
        permissions!.TradingBlocked.Should().BeTrue();
        permissions.AvailableUnits.Should().BeNull();
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "replacement");
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Fact]
    public async Task ARefusalSurvivesInterruptedReadsUntilAnEntireReconciliationSucceeds()
    {
        var fixture = new Fixture();
        var blocked = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with { TradingBlocked = true }
        };
        var attempt = 0;
        var restored = false;
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ => restored ? fixture.Current : ++attempt == 1 ? blocked : throw new TimeoutException());
        for (var i = 0; i < 2; i++)
        {
            (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
            fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.TradingBlocked.Should().BeTrue();
        }
        restored = true;
        // A complete but contemporaneous or older read cannot revoke the denial.
        foreach (var delta in new[] { 0, -1 })
        {
            fixture.Current = fixture.Current with
            {
                AccountSnapshot = fixture.Current.AccountSnapshot! with { AsOf = fixture.Clock.Now.AddSeconds(delta) }
            };
            (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
            fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.TradingBlocked.Should().BeTrue();
        }
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        fixture.Current = fixture.Snapshot();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.TradingBlocked.Should().BeFalse();
    }

    [Theory]
    [InlineData("liquidation only", false, false)]
    [InlineData("Transfers blocked", false, false)]
    [InlineData("Transfers blocked", true, true)]
    [InlineData("liquidation only", true, false)]
    public async Task OnlyAnExplicitTransferRestrictionWithIndependentEvidenceCanLeaveTradingReady(
        string restriction, bool transfersBlocked, bool ready)
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with { TransfersBlocked = transfersBlocked, Restrictions = [restriction] }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().Be(ready);
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.HasUnresolvedRestrictions.Should().Be(!ready);
    }

    [Theory]
    [InlineData(false, true, "true")]
    [InlineData(null, true, "true")]
    [InlineData(true, false, null)]
    [InlineData(true, false, "false")]
    public async Task KnownBlockAlwaysReachesAdmissionEvenWhenTheOtherFlagIsUnknown(bool? trading, bool blocked, string? reported)
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            {
                TradingBlocked = trading,
                AccountBlocked = blocked,
                SourceAttributes = reported is null ? null : new Dictionary<string, string> { ["accountBlockReported"] = reported }
            }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        var permissions = fixture.Service.GetPermissions(fixture.AccountId, "AAPL");
        permissions.Should().NotBeNull();
        permissions!.TradingBlocked.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    [InlineData("false")]
    public async Task CannotInferAnUnblockedAccountFromDefaultFalse(string? report)
    {
        var fixture = new Fixture();
        var attributes = new Dictionary<string, string> { ["blocksReported"] = "true" };
        if (report is not null)
            attributes["accountBlockReported"] = report;
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with { SourceAttributes = attributes }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Theory]
    [InlineData(null, 0, false)]
    [InlineData(1, null, true)]
    [InlineData(2, 0, true)]
    public async Task AnIncompletePortfolioStillReportsExplicitOptionLimitsWithoutGrantingOtherPermissions(
        int? approved, int? trading, bool cashMissing)
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            {
                TradingBlocked = null,
                SourceAttributes = null,
                ShortingEnabled = true,
                OptionsApprovedLevel = approved,
                OptionsTradingLevel = trading,
                Gaps = cashMissing ? BrokerageBalanceGaps.Cash : BrokerageBalanceGaps.None
            }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        var limits = fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!;
        limits.IsFresh.Should().BeFalse();
        limits.TradingBlocked.Should().BeNull();
        limits.ShortingEnabled.Should().BeNull();
        limits.AvailableUnits.Should().BeNull();
        limits.OptionsTradingLevel.Should().Be(trading);
        limits.OptionsApprovedLevel.Should().Be(approved);
        fixture.Generation++;
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Fact]
    public async Task LiftingAnAccountBlockDoesNotImplicitlyRestoreShortingOrOptions()
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            {
                TradingBlocked = true,
                OptionsTradingLevel = 0,
                ShortingEnabled = false
            }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        fixture.Current = fixture.Snapshot();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with { OptionsTradingLevel = 0, ShortingEnabled = false }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        var observed = fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!;
        observed.TradingBlocked.Should().BeFalse();
        observed.OptionsTradingLevel.Should().Be(0);
        observed.ShortingEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalDatedInTheFutureStillRequiresALaterTrustworthyReport(bool block)
    {
        var fixture = new Fixture();
        var impossible = fixture.Clock.Now.AddDays(5);
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            { AsOf = impossible, TradingBlocked = block, ShortingEnabled = false }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        var reported = fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!;
        reported.AsOf.Should().Be(impossible);
        reported.IsFresh.Should().BeFalse();
        foreach (var later in new[] { false, true })
        {
            if (later)
                fixture.Clock.Now += TimeSpan.FromSeconds(1);
            var restored = fixture.Snapshot();
            fixture.Current = restored with { AccountSnapshot = restored.AccountSnapshot! with { ShortingEnabled = true } };
            (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().Be(later);
        }
    }

    [Fact]
    public async Task ARegressingPairCannotRollBackTheDateOfANewLimit()
    {
        var fixture = new Fixture();
        BrokeragePortfolioSnapshotDto At(int offset, int trading) => fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            { OptionsTradingLevel = trading, AsOf = fixture.Clock.Now.AddSeconds(offset) }
        };
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(At(0, 0), At(-2, 0), At(-1, 2), At(-1, 2));
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.OptionsTradingLevel.Should().Be(0);
    }

    [Fact]
    public async Task AnIncompleteReportCannotGivePositivePermissions()
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            IsComplete = false,
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            { OptionsApprovedLevel = 3, OptionsTradingLevel = 3, ShortingEnabled = true }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Fact]
    public async Task ReplayingAnOlderLimitCannotMoveTheReinstatementDateBackwards()
    {
        var fixture = new Fixture();
        var initial = fixture.Current;
        async Task<bool> Synchronize(int seconds, int trading)
        {
            fixture.Current = initial with
            {
                AccountSnapshot = initial.AccountSnapshot! with
                { OptionsTradingLevel = trading, AsOf = fixture.Clock.Now.AddSeconds(seconds) }
            };
            return (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady;
        }

        (await Synchronize(0, 0)).Should().BeTrue();
        (await Synchronize(-2, 0)).Should().BeFalse();
        (await Synchronize(-1, 2)).Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.OptionsTradingLevel.Should().Be(0);
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        (await Synchronize(0, 2)).Should().BeTrue();
    }

    [Fact]
    public async Task APartialReadCannotWeakenEarlierLimitsOrClearThemWithOlderEvidence()
    {
        var fixture = new Fixture();
        var valid = fixture.Current;
        fixture.Current = valid with
        {
            AccountSnapshot = valid.AccountSnapshot! with { OptionsTradingLevel = 0, ShortingEnabled = false }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.IsFresh.Should().BeTrue();
        fixture.Current = valid with
        {
            AccountSnapshot = valid.AccountSnapshot! with { TradingBlocked = null, OptionsApprovedLevel = 1, OptionsTradingLevel = 2 }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        var retained = fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!;
        retained.OptionsApprovedLevel.Should().Be(1);
        retained.OptionsTradingLevel.Should().Be(0);
        retained.ShortingEnabled.Should().BeFalse();
        retained.IsFresh.Should().BeFalse();
        retained.AvailableUnits.Should().BeNull();

        var cleared = valid.AccountSnapshot! with { OptionsApprovedLevel = 3, OptionsTradingLevel = 3, ShortingEnabled = true };
        fixture.Current = valid with { AccountSnapshot = cleared };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        fixture.Current = fixture.Snapshot() with { AccountSnapshot = cleared with { AsOf = fixture.Clock.Now, OptionsApprovedLevel = 2 } };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.OptionsApprovedLevel.Should().Be(2);
    }

    [Theory]
    [InlineData("accountBlockReported")]
    [InlineData("blocksReported")]
    public async Task AbsenceMarkersRevokeCompleteEvidenceDespiteCompatibilityDefaults(string name)
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with
            { SourceAttributes = new Dictionary<string, string> { ["accountBlockReported"] = "true", [name] = "false" } }
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Fact]
    public async Task SessionAndExpectedProviderMustStayTheSameEvenWithAnUnchangedGatewayObject()
    {
        var fixture = new Fixture();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a", expectedProviderId: "other")).IsReady.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        var state = (IBrokerageConnectionState)fixture.Gateway;
        state.ScopeIdentity.Returns("replacement");
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        state.VerifiedDispatchAccountId.Returns("account-b");
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
    }

    [Fact]
    public async Task AnAdapterThatDeclaresEvidenceWithoutSessionStateCannotStartRecovery()
    {
        var gateway = Substitute.For<IBrokerageGateway, IBrokerageReadinessSource>();
        gateway.GatewayId.Returns("synthetic");
        var source = (IBrokerageReadinessSource)gateway;
        source.ProviderId.Returns("synthetic");
        source.ReadinessContract.Returns(new BrokerageReadinessContract("synthetic", BrokerageReadinessContract.Required, "equity"));
        var service = new LiveBrokeragePortfolioSyncService(() => gateway, () => Substitute.For<IOrderManager>(),
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance));
        (await service.SynchronizeAsync(Guid.NewGuid(), "example")).IsReady.Should().BeFalse();
        await gateway.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AProviderNameAloneDoesNotAdmitAGateway()
    {
        var fixture = new Fixture();
        ((IBrokerageReadinessSource)fixture.Gateway).ReadinessContract.Returns((BrokerageReadinessContract?)null);
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        await ((IBrokeragePortfolioSync)fixture.Gateway).DidNotReceive()
            .GetPortfolioSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownBrokerOrderAppearingDuringFinalPortfolioRead_RemainsVisiblyBlocked()
    {
        var fixture = new Fixture();
        var originalPortfolio = fixture.Current;
        var reads = 0;
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++reads == 2)
                    fixture.BrokerOrders = [Broker(fixture.Order() with { OrderId = "externally-accepted-order" })];
                return originalPortfolio;
            });

        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        fixture.LocalOrders.Should().BeEmpty("no stream notification has reached the OMS");
        result.Snapshot.Should().BeSameAs(originalPortfolio, "an unfilled broker order leaves holdings and cash unchanged");
        result.IsReady.Should().BeFalse();
        result.IsReconciled.Should().BeFalse();
        result.Reconciliation!.BrokerOpenOrderCount.Should().Be(1);
        result.Reconciliation.Breaks.Should().Contain(breakItem =>
            breakItem.Kind == BrokerageExecutionReconciliationBreakKind.MissingInOrderManager
            && breakItem.ClientOrderId == "externally-accepted-order");
        result.BlockingReasons.Should().Contain(reason => reason.Contains("Broker open orders changed"));
        _ = fixture.Gateway.Received(2).GetOpenOrdersAsync(Arg.Any<CancellationToken>());
        _ = fixture.Gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BrokerOrderPriceChangesDuringFinalPortfolioRead_RemainBlocked()
    {
        var fixture = new Fixture();
        fixture.LocalOrders = [fixture.Order()];
        fixture.BrokerOrders = [Broker(fixture.LocalOrders[0])];
        var reads = 0;
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++reads == 2)
                    fixture.BrokerOrders = [fixture.BrokerOrders[0] with { LimitPrice = 110m }];
                return fixture.Current;
            });

        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        result.IsReady.Should().BeFalse();
        result.IsReconciled.Should().BeFalse();
        result.BlockingReasons.Should().Contain(reason => reason.Contains("Broker open orders changed"));
        fixture.LocalOrders.Single().LimitPrice.Should().Be(100m);
    }

    [Fact]
    public async Task FinalBrokerOrderReadFails_CannotReuseEarlierCleanReconciliation()
    {
        var fixture = new Fixture();
        // The first read is clean; the final read before publication fails as a faulted task.
        fixture.Gateway.GetOpenOrdersAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult<IReadOnlyList<BrokerOrder>>(Array.Empty<BrokerOrder>()),
            _ => Task.FromException<IReadOnlyList<BrokerOrder>>(new HttpRequestException("The final broker observation is unavailable.")));

        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        result.IsReady.Should().BeFalse();
        result.IsReconciled.Should().BeFalse();
        result.LastSuccessfulSyncAt.Should().BeNull();
        result.Reconciliation!.BrokerOrderSnapshotFingerprint.Should().BeNull();
        result.Reconciliation.Breaks.Should().Contain(breakItem =>
            breakItem.Kind == BrokerageExecutionReconciliationBreakKind.BrokerOpenOrderQueryFailed);
    }

    [Fact]
    public async Task StableBrokerOrdersReturnedInDifferentEnumerationOrder_StillReconcile()
    {
        var fixture = new Fixture();
        fixture.LocalOrders = [fixture.Order(), fixture.Order() with { OrderId = "second-order" }];
        var brokerOrders = fixture.LocalOrders.Select(Broker).ToArray();
        var reads = 0;
        fixture.Gateway.GetOpenOrdersAsync(Arg.Any<CancellationToken>())
            .Returns(_ => ++reads == 1 ? brokerOrders : brokerOrders.Reverse().ToArray());

        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        reads.Should().Be(2);
    }

    [Fact]
    public async Task BrokerRefusalBeforeOrderRecoveryRequiresASeparateLaterReconciliation()
    {
        var fixture = new Fixture(typeof(IBrokerageOrderRecoveryGateway), typeof(IExecutionGatewayModeProvider));
        ((IExecutionGatewayModeProvider)fixture.Gateway).ExecutionMode.Returns(ExecutionMode.Paper);
        var reports = Channel.CreateUnbounded<ExecutionReport>();
        fixture.Gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>())
            .Returns(call => reports.Reader.ReadAllAsync(call.ArgAt<CancellationToken>(0)));
        await using var oms = new OrderManagementSystem(fixture.Gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(1000m));
        await oms.StartAsync();
        var service = new LiveBrokeragePortfolioSyncService(() => fixture.Gateway, () => oms,
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance),
            fixture.Clock);
        var blocked = fixture.Current with
        {
            AccountSnapshot = fixture.Current.AccountSnapshot! with { TradingBlocked = true }
        };
        var reads = 0;
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ => ++reads == 1 ? blocked : fixture.Snapshot());

        (await service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        reads.Should().Be(3);
        service.GetPermissions(fixture.AccountId, "AAPL")!.TradingBlocked.Should().BeTrue();
        (await service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        service.GetPermissions(fixture.AccountId, "AAPL")!.TradingBlocked.Should().BeFalse();
        reports.Writer.TryComplete();
    }

    [Fact]
    public async Task AcknowledgedWorkingOrder_MissedTerminalFillIsRecoveredWithoutRestartOrResubmission()
    {
        var fixture = new Fixture(typeof(IBrokerageOrderRecoveryGateway), typeof(IExecutionGatewayModeProvider));
        const string orderId = "acknowledged-before-stream-outage";
        var accepted = new ExecutionReport
        {
            OrderId = orderId,
            ClientOrderId = orderId,
            GatewayOrderId = "broker-accepted-order",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            OrderQuantity = 4m,
            OrderStatus = OrderStatus.Accepted,
            ReportType = ExecutionReportType.New,
            FilledQuantity = 0m,
            Timestamp = fixture.Clock.Now
        };
        var filled = accepted with
        {
            OrderStatus = OrderStatus.Filled,
            ReportType = ExecutionReportType.Fill,
            FilledQuantity = 4m,
            FillPrice = 100m
        };
        var recovery = ((IBrokerageOrderRecoveryGateway)fixture.Gateway);
        recovery.GetOrderForRecoveryAsync(orderId, Arg.Any<CancellationToken>())
            .Returns(filled);
        ((IExecutionGatewayModeProvider)fixture.Gateway).ExecutionMode
            .Returns(ExecutionMode.Paper);
        fixture.Gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(accepted);
        // Keep the normal report consumer alive, but deliver no fill: its notification was lost
        // during the stream outage. Only the original-client-ID lookup can recover that fill.
        var reports = Channel.CreateUnbounded<ExecutionReport>();
        fixture.Gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => { var ct = callInfo.ArgAt<CancellationToken>(0); return reports.Reader.ReadAllAsync(ct); });
        var localPortfolio = new PaperTradingPortfolio(2000m);
        await using var oms = new OrderManagementSystem(fixture.Gateway,
            NullLogger<OrderManagementSystem>.Instance, portfolioState: localPortfolio);
        await oms.StartAsync();
        var synchronization = new LiveBrokeragePortfolioSyncService(() => fixture.Gateway, () => oms,
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance),
            fixture.Clock);
        var request = new OrderRequest
        {
            ClientOrderId = orderId,
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 4m,
            LimitPrice = 100m,
            FundAccountId = fixture.AccountId
        };
        (await oms.PlaceOrderAsync(request)).Success.Should().BeTrue();
        oms.GetOrder(orderId)!.Status.Should().Be(OrderStatus.Accepted);
        oms.GetRecoveryOrders(fixture.AccountId).Should().BeEmpty(
            "the acknowledged order has no unresolved submission; an explicit sync must still query its working state");
        fixture.Current = fixture.Snapshot(quantity: 4m, cash: 1600m);

        var result = await synchronization.SynchronizeAsync(fixture.AccountId, "broker-a");

        result.IsReady.Should().BeTrue();
        _ = recovery.Received(1).GetOrderForRecoveryAsync(orderId, Arg.Any<CancellationToken>());
        oms.GetOrder(orderId)!.Status.Should().Be(OrderStatus.Filled);
        oms.GetOrder(orderId)!.FilledQuantity.Should().Be(4m);
        oms.GetOpenOrders().Should().BeEmpty();
        localPortfolio.Positions["AAPL"].ExactQuantity.Should().Be(4m);
        localPortfolio.Cash.Should().Be(1600m);
        result.Snapshot!.Positions.Single().Quantity.Should().Be(4m);
        var exposure = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => oms, livePortfolioAccessor: () => synchronization);
        exposure.GetSnapshot(fixture.AccountId).GrossExposure.Should().Be(400m);

        (await synchronization.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        (await oms.PlaceOrderAsync(request)).Success.Should().BeFalse();
        localPortfolio.Positions["AAPL"].ExactQuantity.Should().Be(4m);
        localPortfolio.Cash.Should().Be(1600m);
        _ = fixture.Gateway.Received(1).SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, 0.01, true)]
    [InlineData(false, 0.02, false)]
    [InlineData(true, 0.01, true)]
    [InlineData(true, 0.02, false)]
    public async Task MonetaryReconciliation_AllowsOneCentRoundingOnly(bool holdingValue, decimal difference, bool expectedReady)
    {
        var fixture = new Fixture();
        var snapshot = fixture.Current;
        fixture.Current = snapshot with
        {
            Balance = snapshot.Balance with { Equity = snapshot.Balance.Equity + difference },
            AccountSnapshot = snapshot.AccountSnapshot! with { Equity = snapshot.Balance.Equity + difference },
            Positions = holdingValue
                ? [snapshot.Positions[0] with { MarketValue = snapshot.Positions[0].MarketValue + difference }]
                : snapshot.Positions
        };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().Be(expectedReady);
    }

    [Fact]
    public async Task CompleteAccount_PublishesBalancesAndOnlyItsBrokerHoldingsToRisk()
    {
        var fixture = new Fixture();
        var status = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        status.IsReady.Should().BeTrue();
        status.Snapshot!.Balance.Cash.Should().Be(900m);
        status.Snapshot.Balance.BuyingPower.Should().Be(800m);
        status.Snapshot.Balance.Currency.Should().Be("USD");

        var aggregate = Substitute.For<IAggregatePortfolioService>();
        var provider = new AggregatePortfolioExposureProvider(aggregate.AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        var exposure = provider.GetSnapshot(fixture.AccountId);
        exposure.GrossExposure.Should().Be(100m);
        exposure.PortfolioValue.Should().Be(1000m);
        exposure.Cash.Should().Be(900m);
        exposure.IsComplete.Should().BeTrue();
        exposure.GetSymbolExposure("AAPL").AccountNetNotional![fixture.AccountId.ToString("D")].Should().Be(100m);
        provider.GetSnapshot(Guid.NewGuid()).IsComplete.Should().BeFalse();
        provider.GetSnapshot().IsComplete.Should().BeFalse();
        aggregate.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task PartialFill_ReservesOnlyRemainderAndLateFillRevokesReadiness()
    {
        var fixture = new Fixture();
        fixture.LocalOrders = [fixture.Order() with { Quantity = 10m, FilledQuantity = 4m, Status = OrderStatus.PartiallyFilled }];
        fixture.BrokerOrders = [Broker(fixture.LocalOrders[0])];
        fixture.Current = fixture.Snapshot(quantity: 4m, cash: 600m);
        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        result.IsReady.Should().BeTrue();
        var provider = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        provider.GetSnapshot(fixture.AccountId).GrossExposure.Should().Be(1000m, "four held shares plus six still working");

        fixture.LocalOrders = [fixture.LocalOrders[0] with { FilledQuantity = 6m }];
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        provider.GetSnapshot(fixture.AccountId).IsComplete.Should().BeFalse();
        provider.GetSnapshot(fixture.AccountId).GrossExposure.Should().Be(1000m, "the late fill cannot disappear between retained holdings and the unfilled reserve");
        fixture.BrokerOrders = [Broker(fixture.LocalOrders[0])];
        fixture.Current = fixture.Snapshot(quantity: 6m, cash: 400m);
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        provider.GetSnapshot(fixture.AccountId).GrossExposure.Should().Be(1000m);
    }

    [Fact]
    public async Task CompletedLateFill_RequiresResyncAndRestartNeverTrustsCachedPortfolio()
    {
        var fixture = new Fixture();
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        fixture.CompletedOrders = [fixture.Order() with { FilledQuantity = 1m, Status = OrderStatus.Filled }];
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        var provider = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        provider.GetSnapshot(fixture.AccountId).GrossExposure.Should().Be(200m, "the newly completed fill remains reserved until broker holdings include it");
        fixture.CreateService().GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
    }

    [Fact]
    public async Task DisconnectReconnectAndCredentialGeneration_RequireNewSynchronization()
    {
        var fixture = new Fixture();
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        fixture.Connected = false;
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        fixture.Connected = true;
        fixture.Generation++;
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        fixture.Generation++;
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
    }

    [Fact]
    public async Task RegisteredPendingDispatchOrUnscopedAdoptedFill_RevokesSnapshot()
    {
        var fixture = new Fixture();
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        fixture.LocalOrders = [fixture.Order() with { Status = OrderStatus.PendingNew }];
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        fixture.LocalOrders = [];
        fixture.CompletedOrders = [fixture.Order() with { FundAccountId = null, Status = OrderStatus.Filled, FilledQuantity = 1m }];
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
    }

    [Fact]
    public async Task StaleOrFutureEvidence_FailsClosed()
    {
        var fixture = new Fixture();
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        fixture.Clock.Now += TimeSpan.FromSeconds(31);
        fixture.Service.GetStatus(fixture.AccountId).IsFresh.Should().BeFalse();
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL")!.IsFresh.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Current = fixture.Snapshot() with { RetrievedAt = fixture.Clock.Now.AddMinutes(1) };
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BalanceGapInEitherRead_RetainsPreviousObservationButRevokesReadiness(bool firstRead)
    {
        var fixture = new Fixture();
        var previous = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        previous.IsReady.Should().BeTrue();
        // Both reads numerically reconcile USD 0 cash + USD 100 shares to USD 100 equity.
        // One side has no evidence for its zero, so the pair cannot renew readiness.
        var zero = fixture.Snapshot(cash: 0m);
        var gap = firstRead
            ? zero with { Balance = zero.Balance with { Gaps = BrokerageBalanceGaps.Cash } }
            : zero with { AccountSnapshot = zero.AccountSnapshot! with { Gaps = BrokerageBalanceGaps.Cash } };
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(firstRead ? gap : zero, firstRead ? zero : gap);

        var status = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        status.IsReady.Should().BeFalse();
        status.IsComplete.Should().BeFalse();
        status.Snapshot.Should().BeSameAs(previous.Snapshot);
        status.BlockingReasons.Should().Contain(reason => reason.Contains("missing"));
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
        fixture.Service.GetRiskSnapshot(fixture.AccountId).Should().BeSameAs(previous.Snapshot);
        _ = fixture.Gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstObservationCannotBeLostToOrderRecovery(bool comparison)
    {
        var fixture = new Fixture();
        var reports = Channel.CreateUnbounded<ExecutionReport>();
        fixture.Gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>())
            .Returns(call => reports.Reader.ReadAllAsync(call.ArgAt<CancellationToken>(0)));
        await using var oms = new OrderManagementSystem(fixture.Gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(1000m));
        await oms.StartAsync();
        var service = new LiveBrokeragePortfolioSyncService(() => fixture.Gateway, () => oms,
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance), fixture.Clock);
        var valid = fixture.Current;
        var first = comparison ? valid with { ComparisonOnly = true }
            : valid with { Positions = [valid.Positions[0] with { Gaps = BrokeragePositionGaps.MarketPrice }] };
        var reads = 0;
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ => ++reads == 1 ? first : valid);

        var result = await service.SynchronizeAsync(fixture.AccountId, "broker-a");
        result.IsReady.Should().BeFalse();
        result.BlockingReasons.Should().Contain(reason => reason.Contains(comparison ? "comparison" : "position amount"));
        reads.Should().Be(1);
        service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
        _ = fixture.Gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        reports.Writer.TryComplete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingPositionAmountOnEitherRead_CannotReplaceTheLastVerifiedSnapshot(bool firstRead)
    {
        var fixture = new Fixture();
        var previous = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        previous.IsReady.Should().BeTrue();
        var valid = fixture.Current;
        var gap = valid with { Positions = [valid.Positions[0] with { Gaps = BrokeragePositionGaps.UnrealizedPnl }] };
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(firstRead ? gap : valid, firstRead ? valid : gap);

        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        result.IsReady.Should().BeFalse();
        result.Snapshot.Should().BeSameAs(previous.Snapshot);
        result.BlockingReasons.Should().Contain(reason => reason.Contains("position amount"));
        fixture.Service.GetPermissions(fixture.AccountId, "AAPL").Should().BeNull();
        _ = fixture.Gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("cash")]
    [InlineData("currency")]
    [InlineData("duplicate")]
    [InlineData("wrong-account")]
    [InlineData("restricted")]
    public async Task InvalidEvidence_RemainsVisibleAndBlocked(string scenario)
    {
        var fixture = new Fixture();
        var valid = fixture.Current;
        fixture.Current = scenario switch
        {
            "incomplete" => valid with { IsComplete = false },
            "cash" => valid with { Balance = valid.Balance with { Cash = 100000m } },
            "currency" => valid with { Balance = valid.Balance with { Currency = "EUR" } },
            "duplicate" => valid with { Positions = [valid.Positions[0], valid.Positions[0]] },
            "wrong-account" => valid with { Account = valid.Account with { AccountId = "broker-b" } },
            _ => valid with { AccountSnapshot = valid.AccountSnapshot! with { TradingBlocked = true } }
        };
        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        result.IsReady.Should().BeFalse();
        if (scenario == "wrong-account")
            result.Snapshot.Should().BeNull("foreign broker holdings cannot be published under this account");
        else
            result.Snapshot.Should().NotBeNull();
        result.BlockingReasons.Should().NotBeEmpty();
        _ = fixture.Gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void PermissionOverrideRequiresTheGrantedAccountsCurrentExternalBinding()
    {
        var fixture = new Fixture();
        var session = (IBrokerageConnectionState)fixture.Gateway;
        session.VerifiedDispatchAccountId.Returns("broker-a");
        fixture.Service.GetOverrideScope(fixture.AccountId, fixture.Gateway).Should().BeNull();

        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-a");
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-a", committed: false);
        fixture.Service.GetOverrideScope(fixture.AccountId, fixture.Gateway).Should().BeNull();
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-a");
        var scope = fixture.Service.GetOverrideScope(fixture.AccountId, fixture.Gateway);
        scope.Should().NotBeNull();
        fixture.Service.GetOverrideScope(Guid.NewGuid(), fixture.Gateway).Should().BeNull();

        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-b");
        fixture.Service.GetOverrideScope(fixture.AccountId, fixture.Gateway).Should().BeNull();
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-a");
        fixture.Service.GetOverrideScope(fixture.AccountId, fixture.Gateway).Should().NotBe(scope);
    }

    [Fact]
    public async Task BrokerChangesDuringSynchronization_RemainsBlocked()
    {
        var fixture = new Fixture();
        var read = 0;
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ => ++read == 1 ? fixture.Snapshot() : fixture.Snapshot(quantity: 2m, cash: 800m));
        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        result.IsReady.Should().BeFalse();
        result.BlockingReasons.Should().Contain(r => r.Contains("changed during synchronization"));
    }

    [Fact]
    public async Task ExplicitSync_ConnectsSelectedGatewayBeforeReadingPortfolio()
    {
        var fixture = new Fixture { Connected = false };
        fixture.Gateway.ConnectAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask).AndDoes(_ => fixture.Connected = true);
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        _ = fixture.Gateway.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relink_InvalidatesAuthorityAndOldQueuedSyncCannotReactivateIt()
    {
        var fixture = new Fixture();
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-b");
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeFalse();
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-a");
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
    }

    [Fact]
    public async Task RelinkDuringRead_PreventsSnapshotPublicationAsReady()
    {
        var fixture = new Fixture();
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fixture.Service.InvalidateAccountBinding(fixture.AccountId, "alpaca", "broker-b");
                return fixture.Current;
            });
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetStatus(fixture.AccountId).BlockingReasons.Should().Contain(r => r.Contains("binding changed"));
    }

    [Fact]
    public async Task MissingBrokerOrderAndCrossAccountBinding_CannotClearReadiness()
    {
        var fixture = new Fixture();
        fixture.LocalOrders = [fixture.Order()];
        var result = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        result.IsReady.Should().BeFalse();
        result.Reconciliation!.Breaks.Should().Contain(b => b.Kind == BrokerageExecutionReconciliationBreakKind.MissingInBrokerage);
        fixture.LocalOrders = [];
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        (await fixture.Service.SynchronizeAsync(Guid.NewGuid(), "broker-a")).IsReady.Should().BeFalse();
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeTrue();
    }

    [Fact]
    public async Task RiskGate_EnforcesBrokerBuyingPowerWithoutConfiguredCeilings()
    {
        var fixture = new Fixture();
        var provider = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        var rule = new BrokeragePortfolioStateRule(provider);
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 9m,
            LimitPrice = 100m,
            FundAccountId = fixture.AccountId
        };
        (await rule.EvaluateAsync(order)).Code.Should().Be("BROKER_PORTFOLIO_BLOCKED");
        await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        (await rule.EvaluateAsync(order)).Code.Should().Be("BROKER_BUYING_POWER_EXCEEDED");
        (await rule.EvaluateAsync(order with { Quantity = 1m })).IsApproved.Should().BeTrue();
        (await rule.EvaluateAsync(order with { FundAccountId = Guid.NewGuid() })).IsApproved.Should().BeFalse();
        (await rule.EvaluateAsync(order with { Metadata = new Dictionary<string, string> { ["currency"] = "EUR" } })).Code.Should().Be("BROKER_CURRENCY_MISMATCH");
    }

    /// <summary>
    /// Readiness rejects missing balance evidence of any kind, not only cash. Here every numeric
    /// field still reconciles ($900 cash + $100 shares = $1,000 equity, $800 buying power), so only
    /// the buying-power gap flag can block an order the broker's own figures would otherwise allow.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MissingBuyingPower_InEitherBrokerRead_BlocksOtherwiseAffordableOrder(bool firstRead, bool headline)
    {
        var fixture = new Fixture();
        var previous = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");
        previous.IsReady.Should().BeTrue();
        var complete = fixture.Snapshot();
        var gap = headline
            ? complete with { Balance = complete.Balance with { Gaps = BrokerageBalanceGaps.BuyingPower } }
            : complete with { AccountSnapshot = complete.AccountSnapshot! with { Gaps = BrokerageBalanceGaps.BuyingPower } };
        gap.Balance.BuyingPower.Should().Be(800m, "the numeric compatibility field still reports the amount");
        gap.AccountSnapshot!.BuyingPower.Should().Be(800m);
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(firstRead ? gap : complete, firstRead ? complete : gap);

        var status = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a");

        var provider = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        var rule = new BrokeragePortfolioStateRule(provider);
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            FundAccountId = fixture.AccountId
        };
        status.IsReady.Should().BeFalse();
        status.Snapshot.Should().BeSameAs(previous.Snapshot);
        provider.GetSnapshot(fixture.AccountId).IsComplete.Should().BeFalse();
        var decision = await rule.EvaluateAsync(order);
        decision.IsApproved.Should().BeFalse();
        decision.Code.Should().Be("BROKER_PORTFOLIO_BLOCKED");

        // Complete evidence restores the broker's $800 buying power as the exact ceiling.
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>())
            .Returns(_ => fixture.Current);
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        (await rule.EvaluateAsync(order with { Quantity = 8m })).IsApproved.Should().BeTrue();
        (await rule.EvaluateAsync(order with { Quantity = 8m, LimitPrice = 100.00125m })).Code
            .Should().Be("BROKER_BUYING_POWER_EXCEEDED");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CoveredSale_CannotReuseSharesAlreadyReservedByWorkingSell(bool existingSale, bool expectedApproved)
    {
        var fixture = new Fixture();
        fixture.Current = fixture.Current with
        {
            Balance = fixture.Current.Balance with { BuyingPower = 0m },
            AccountSnapshot = fixture.Current.AccountSnapshot! with { BuyingPower = 0m }
        };
        if (existingSale)
        {
            fixture.LocalOrders = [fixture.Order() with { Side = OrderSide.Sell }];
            fixture.BrokerOrders = [Broker(fixture.LocalOrders[0])];
        }
        (await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a")).IsReady.Should().BeTrue();
        var provider = new AggregatePortfolioExposureProvider(Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(),
            orderManagerAccessor: () => fixture.Oms, livePortfolioAccessor: () => fixture.Service);
        var rule = new BrokeragePortfolioStateRule(provider);
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            FundAccountId = fixture.AccountId
        };
        (await rule.EvaluateAsync(order)).IsApproved.Should().Be(expectedApproved);
    }

    private static BrokerOrder Broker(OrderState order) => new()
    {
        OrderId = "broker-" + order.OrderId,
        ClientOrderId = order.OrderId,
        Symbol = order.Symbol,
        Side = order.Side,
        Type = order.Type,
        Quantity = order.Quantity,
        FilledQuantity = order.FilledQuantity,
        Status = order.Status,
        LimitPrice = order.LimitPrice
    };

    /// <summary>
    /// A broker can name one account in two ways (Alpaca: account number and internal UUID). A
    /// link retained under the second name must keep synchronizing, and must not let the same
    /// broker account be bound to two local accounts.
    /// </summary>
    [Fact]
    public async Task SynchronizeAsync_LinkUnderAnAliasOfTheConnectedAccount_IsRecognizedAndCannotBindTwice()
    {
        var fixture = new Fixture(typeof(IBrokerageAccountIdentity));
        ((IBrokerageAccountIdentity)fixture.Gateway).IdentifiesConnectedAccount(Arg.Any<string>())
            .Returns(callInfo => { var id = callInfo.ArgAt<string>(0); return id is "broker-a" or "broker-a-uuid"; });
        // The gateway answers under the name the caller used.
        ((IBrokeragePortfolioSync)fixture.Gateway).GetPortfolioSnapshotAsync("broker-a-uuid", Arg.Any<CancellationToken>())
    .Returns(_ => fixture.Current with
    {
        Account = fixture.Current.Account with { AccountId = "broker-a-uuid" },
        AccountSnapshot = fixture.Current.AccountSnapshot! with { AccountId = "broker-a-uuid" }
    });

        var aliased = await fixture.Service.SynchronizeAsync(fixture.AccountId, "broker-a-uuid");
        var second = await fixture.Service.SynchronizeAsync(Guid.NewGuid(), "broker-a");
        var stranger = await fixture.Service.SynchronizeAsync(Guid.NewGuid(), "someone-else");

        aliased.IsReady.Should().BeTrue("the connected scope is the same account under its other name");
        // Failure reasons are deliberately generic, so the refusals are proven by what was never
        // read: both are rejected before any portfolio evidence is requested for them.
        second.IsReady.Should().BeFalse("two names for one broker account must not bind it twice");
        stranger.IsReady.Should().BeFalse("an identifier the gateway does not recognize is not the connected account");
        var portfolio = ((IBrokeragePortfolioSync)fixture.Gateway);
        _ = portfolio.DidNotReceive().GetPortfolioSnapshotAsync("broker-a", Arg.Any<CancellationToken>());
        _ = portfolio.DidNotReceive().GetPortfolioSnapshotAsync("someone-else", Arg.Any<CancellationToken>());
        fixture.Service.GetStatus(fixture.AccountId).IsReady.Should().BeTrue("the refused attempts leave the first binding intact");
    }

    private sealed class Fixture
    {
        public Guid AccountId { get; } = Guid.NewGuid();
        public TestClock Clock { get; } = new();
        public IBrokerageGateway Gateway { get; }
        public IOrderManager Oms { get; } = Substitute.For<IOrderManager>();
        public BrokeragePortfolioSnapshotDto Current { get; set; }
        public IReadOnlyList<OrderState> LocalOrders { get; set; } = [];
        public IReadOnlyList<OrderState> CompletedOrders { get; set; } = [];
        public IReadOnlyList<BrokerOrder> BrokerOrders { get; set; } = [];
        public bool Connected { get; set; } = true;
        public long Generation { get; set; } = 1;
        public LiveBrokeragePortfolioSyncService Service { get; }

        // Every gateway is portfolio-sync and connection-state capable; tests opt into the other
        // capability interfaces the service probes for, so the rest keep the plain gateway.
        public Fixture(params Type[] extraGatewayInterfaces)
        {
            Gateway = (IBrokerageGateway)Substitute.For(
                [typeof(IBrokerageGateway), typeof(IBrokerageReadinessSource), typeof(IBrokerageConnectionState), .. extraGatewayInterfaces],
                []);
            Current = Snapshot();
            ((IBrokeragePortfolioSync)Gateway).GetPortfolioSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => Current);
            var state = ((IBrokerageConnectionState)Gateway);
            state.ConnectionGeneration.Returns(_ => Generation);
            state.IsExecutionStreamHealthy.Returns(_ => Connected);
            state.ScopeIdentity.Returns("paper:broker-a");
            state.VerifiedDispatchAccountId.Returns("broker-a");
            Gateway.GatewayId.Returns("alpaca");
            ((IBrokerageReadinessSource)Gateway).ReadinessContract.Returns(Meridian.Infrastructure.Adapters.Alpaca.AlpacaBrokerageGateway.PortfolioEvidence);
            ((IBrokeragePortfolioSync)Gateway).ProviderId.Returns("alpaca");
            Gateway.IsConnected.Returns(_ => Connected);
            Gateway.BrokerDisplayName.Returns("Alpaca");
            Gateway.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(BrokerHealthStatus.Healthy());
            Gateway.GetOpenOrdersAsync(Arg.Any<CancellationToken>()).Returns(_ => BrokerOrders);
            Oms.GetOpenOrders().Returns(_ => LocalOrders);
            Oms.GetExposureReservingOrders().Returns(_ => LocalOrders);
            Oms.GetCompletedOrders(Arg.Any<int>()).Returns(_ => CompletedOrders);
            Oms.GetOrder(Arg.Any<string>()).Returns(callInfo => { var id = callInfo.ArgAt<string>(0); return LocalOrders.Concat(CompletedOrders).FirstOrDefault(o => o.OrderId == id); });
            Service = CreateService();
        }

        public LiveBrokeragePortfolioSyncService CreateService() => new(() => Gateway, () => Oms,
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance), Clock);

        public BrokeragePortfolioSnapshotDto Snapshot(decimal quantity = 1m, decimal cash = 900m) => new(
            new("alpaca", "broker-a", "Broker account", "active", "USD", Clock.Now),
            new(cash, cash + quantity * 100m, 800m, "USD"),
            [new("AAPL", quantity, 100m, 100m, quantity * 100m, 0m, "us_equity", Currency: "USD")], Clock.Now,
            new("alpaca", "broker-a", Clock.Now, "USD", "active", BrokerageMarginRegime.RegulationT,
                cash, cash + quantity * 100m, 800m, TradingBlocked: false,
                SourceAttributes: new Dictionary<string, string> { [BrokerageReadinessContract.AccountBlockReportedAttribute] = "true" }), IsComplete: true);

        public OrderState Order() => new()
        {
            OrderId = "local-a",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            Status = OrderStatus.Accepted,
            FundAccountId = AccountId
        };
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
