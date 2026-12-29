using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class MarginControlCenterReadServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-margin-control-{Guid.NewGuid():N}");

    [Fact]
    public async Task GetAndCertify_MultiPrimeEvidence_SeparatesProviderAndShadowAndPersistsCertification()
    {
        var asOf = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        await WriteArtifactAsync("ib", Artifact(
            "ib-flex", "U1", asOf, providerMaintenance: 10000m, providerExcess: 40000m,
            positions:
            [
                Position("U1", "AAPL", 100m, 10000m),
                Position("U1", "GME", -50m, -5000m)
            ]));
        await WriteArtifactAsync("alpaca", Artifact(
            "alpaca", "A1", asOf, providerMaintenance: 2500m, providerExcess: 20000m,
            positions: [Position("A1", "MSFT", 25m, 10000m)]));
        var service = CreateService();

        var center = await service.GetAsync();

        center.ProviderCount.Should().Be(2);
        center.AccountCount.Should().Be(2);
        center.PrimeSummaries.Should().Contain(item => item.ProviderId == "ib-flex" && item.AccountCount == 1);
        var ib = center.Accounts.Single(item => item.ProviderId == "ib-flex");
        ib.ProviderMaintenanceMargin.Should().Be(10000m);
        ib.ShadowModelName.Should().Contain("Reg T");
        ib.ShadowInitialMargin.Should().Be(12500m);
        ib.ShadowMaintenanceMargin.Should().Be(9000m);
        ib.MaintenanceVariance.Should().Be(1000m);
        ib.BorrowPositionCount.Should().Be(1);
        ib.TaxLotCount.Should().Be(1);
        ib.OptionLifecycleEventCount.Should().Be(1);
        ib.PositionContributions.Should().OnlyContain(position =>
            position.SecurityId == null && position.SecurityMasterSource == "ProviderStatementSymbolUnresolved");
        ib.CertificationState.Should().Be("AwaitingOperatorCertification");

        var certified = await service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                ib.ProviderId, ib.AccountId, ib.AsOf, ib.EvidencePath, "Reviewed provider EOD statement and activity completeness."),
            "fund-controller");
        certified.Status.Should().Be("Certified");

        var refreshed = await service.GetAsync();
        refreshed.Accounts.Single(item => item.ProviderId == "ib-flex").Should().Match<Meridian.Contracts.Workstation.MarginControlAccountDto>(item =>
            item.CertificationState == "Certified" && item.CertifiedBy == "fund-controller");
    }

    [Fact]
    public async Task GetAsync_MultiCurrencyPrime_ShowsCompleteVisibleSubtotalsInTheirReportedCurrency()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var asOf = new DateTimeOffset(2026, 7, 17, 20, 0, 0, TimeSpan.Zero);
        await WriteMarginAccountAsync("US1", "USD", asOf, 1500.37m, 250m, 0m);
        await WriteMarginAccountAsync("US2", " usd ", asOf, 499.63m, null, 0m);
        await WriteMarginAccountAsync("EU1", "EUR", asOf, 900m, 0m, -10.50m);
        await WriteMarginAccountAsync("HIDDEN", "EUR", asOf, 700m, 15m, -40m);

        var center = await CreateService().GetAsync(owner => owner.AccountId != "HIDDEN", timeout.Token);

        center.ProviderCount.Should().Be(1);
        center.AccountCount.Should().Be(3);
        center.PrimeSummaries.Should().HaveCount(2);
        var usd = center.PrimeSummaries.Single(row => row.Currency == "USD");
        usd.AccountCount.Should().Be(2);
        usd.TotalEquity.Should().Be(2000m);
        usd.ProviderMaintenanceMargin.Should().BeNull("one visible USD account omitted its requirement");
        usd.ProviderExcessLiquidity.Should().Be(0m);
        usd.CriticalAccountCount.Should().Be(0);

        var eur = center.PrimeSummaries.Single(row => row.Currency == "EUR");
        eur.AccountCount.Should().Be(1);
        eur.TotalEquity.Should().Be(900m);
        eur.ProviderMaintenanceMargin.Should().Be(0m);
        eur.ProviderExcessLiquidity.Should().Be(-10.50m);
        eur.CriticalAccountCount.Should().Be(1);
    }

    [Fact]
    public async Task GetAsync_MissingReportingCurrency_CountsAccountAndSuppressesMonetarySubtotals()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var asOf = new DateTimeOffset(2026, 7, 17, 20, 0, 0, TimeSpan.Zero);
        await WriteMarginAccountAsync("UNSCOPED", " ", asOf, 100m, 50m, 0m);

        var center = await CreateService().GetAsync(ct: timeout.Token);

        var summary = center.PrimeSummaries.Should().ContainSingle().Which;
        summary.Currency.Should().BeNull();
        summary.AccountCount.Should().Be(1);
        summary.TotalEquity.Should().BeNull();
        summary.ProviderMaintenanceMargin.Should().BeNull();
        summary.ProviderExcessLiquidity.Should().BeNull();
        center.Accounts.Should().ContainSingle().Which.Equity.Should().Be(100m);
    }

    [Fact]
    public async Task CertifyAsync_IntradaySnapshot_IsRejected()
    {
        var asOf = DateTimeOffset.UtcNow;
        await WriteArtifactAsync("alpaca", Artifact(
            "alpaca", "A1", asOf, providerMaintenance: 2500m, providerExcess: 20000m,
            positions: [Position("A1", "MSFT", 25m, 10000m)]));
        var service = CreateService();
        var account = (await service.GetAsync()).Accounts.Single();

        var act = () => service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, "Attempted intraday certification."),
            "operator");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Intraday*");
    }

    [Fact]
    public async Task CertifyAsync_StaleSnapshot_IsRejectedAndAlerted()
    {
        var asOf = DateTimeOffset.UtcNow.AddDays(-4);
        await WriteArtifactAsync("stale", Artifact(
            "ib-flex", "U-STALE", asOf, providerMaintenance: 2500m, providerExcess: 20000m,
            positions: [Position("U-STALE", "MSFT", 25m, 10000m)]));
        var service = CreateService();
        var center = await service.GetAsync();
        var account = center.Accounts.Single();

        account.CertificationState.Should().Be("StaleEvidence");
        center.Alerts.Should().ContainSingle(alert => alert.Code == "EVIDENCE_STALE");

        var act = () => service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, "Attempted stale certification."),
            "operator");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*stale*");
    }

    [Fact]
    public async Task GetAndCertify_WithVisibilityFilter_HidesOtherTenantsAccounts()
    {
        var asOf = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        await WriteArtifactAsync("ib", Artifact(
            "ib-flex", "U1", asOf, providerMaintenance: 10000m, providerExcess: 40000m,
            positions: [Position("U1", "AAPL", 100m, 10000m)]));
        await WriteArtifactAsync("alpaca", Artifact(
            "alpaca", "A1", asOf, providerMaintenance: 2500m, providerExcess: 20000m,
            positions: [Position("A1", "MSFT", 25m, 10000m)]));
        var service = CreateService();
        Func<MarginEvidenceOwner, bool> onlyA1 = owner => owner.AccountId == "A1";

        var center = await service.GetAsync(onlyA1);

        center.Accounts.Should().ContainSingle().Which.AccountId.Should().Be("A1");
        center.PrimeSummaries.Should().ContainSingle().Which.ProviderId.Should().Be("alpaca");
        center.Alerts.Should().OnlyContain(alert => alert.AccountId == "A1");

        var hidden = (await service.GetAsync()).Accounts.Single(item => item.AccountId == "U1");
        var act = () => service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                hidden.ProviderId, hidden.AccountId, hidden.AsOf, hidden.EvidencePath, "Reviewed."),
            "fund-controller",
            onlyA1);
        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task GetAndCertify_SameExternalIdUnderAnotherProvider_StaysWithItsImportingFundAccount()
    {
        // Tenant A's fund account is bound to (alpaca, SHARED); tenant B imported (ib-flex, SHARED)
        // for its own fund account. External ids are unique only within a provider, so the shared
        // id must not admit B's evidence for A.
        var asOf = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        var tenantAFundAccount = Guid.NewGuid();
        var tenantBFundAccount = Guid.NewGuid();
        await WriteArtifactAsync("a-alpaca", Artifact(
            "alpaca", "SHARED", asOf, providerMaintenance: 2500m, providerExcess: 20000m,
            positions: [Position("SHARED", "MSFT", 25m, 10000m)]) with
        { FundAccountId = tenantAFundAccount.ToString("D") });
        await WriteArtifactAsync("b-ib", Artifact(
            "ib-flex", "SHARED", asOf, providerMaintenance: 10000m, providerExcess: 40000m,
            positions: [Position("SHARED", "AAPL", 100m, 10000m)]) with
        { FundAccountId = tenantBFundAccount.ToString("D") });
        await WriteArtifactAsync("legacy", Artifact(
            "alpaca", "SHARED-LEGACY", asOf, providerMaintenance: 1000m, providerExcess: 5000m,
            positions: [Position("SHARED-LEGACY", "IBM", 5m, 1000m)]));
        var service = CreateService();
        var tenantAOwns = new Dictionary<Guid, HashSet<string>>
        {
            [tenantAFundAccount] = new(StringComparer.OrdinalIgnoreCase) { "SHARED", "SHARED-LEGACY" }
        };
        Func<MarginEvidenceOwner, bool> tenantA = owner => ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(tenantAOwns, owner);

        var center = await service.GetAsync(tenantA);

        center.Accounts.Should().ContainSingle().Which.ProviderId.Should().Be("alpaca",
            "tenant B's ib-flex evidence and evidence with no recorded fund account must stay hidden");

        var tenantBAccount = (await service.GetAsync()).Accounts.Single(item => item.ProviderId == "ib-flex");
        var act = () => service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                tenantBAccount.ProviderId, tenantBAccount.AccountId, tenantBAccount.AsOf, tenantBAccount.EvidencePath, "Reviewed."),
            "tenant-a-controller",
            tenantA);
        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task GetAsync_ShortBookWithRecalls_SurfacesDueAndScheduledRecallsUnborrowedShortsAndReportedCost()
    {
        // Snapshot dated 2026-07-17: TSLA recall date has passed, NVDA is recalled within the 5-day notice
        // window, AMC is outside it, and RIVN is a short with no borrow row at all.
        var asOf = new DateTimeOffset(2026, 7, 17, 20, 0, 0, TimeSpan.Zero);
        var artifact = Artifact("alpaca", "S1", asOf, providerMaintenance: 5000m, providerExcess: 30000m,
            positions:
            [
                Position("S1", "TSLA", -100m, -25000m),
                Position("S1", "NVDA", -40m, -4000m),
                Position("S1", "AMC", -1000m, -4000m),
                Position("S1", "RIVN", -200m, -2400m),
                Position("S1", "AAPL", 100m, 10000m)
            ]) with
        {
            BorrowPositions =
            [
                Borrow("TSLA", -100m, BrokerageBorrowStatus.HardToBorrow, dailyCost: 12.50m, collateral: 26250m, recall: new DateOnly(2026, 7, 16)),
                Borrow("NVDA", -40m, BrokerageBorrowStatus.EasyToBorrow, dailyCost: 0.30m, collateral: 4200m, recall: new DateOnly(2026, 7, 21)),
                Borrow("AMC", -1000m, BrokerageBorrowStatus.HardToBorrow, dailyCost: 7.20m, collateral: 4200m, recall: new DateOnly(2026, 7, 30))
            ]
        };
        await WriteArtifactAsync("short-book", artifact);

        var center = await CreateService().GetAsync();

        var account = center.Accounts.Single();
        var borrow = account.BorrowFinancing.Should().NotBeNull().And.Subject.As<Meridian.Contracts.Workstation.MarginBorrowFinancingDto>();
        borrow.Currency.Should().Be("USD");
        borrow.BorrowPositionCount.Should().Be(3);
        borrow.ReportedDailyBorrowCost.Should().Be(20.00m, "12.50 + 0.30 + 7.20");
        borrow.ReportedBorrowCollateral.Should().Be(34650m, "26,250 + 4,200 + 4,200");
        borrow.UnpricedBorrowCount.Should().Be(0);
        borrow.ProviderReportsBorrows.Should().BeTrue();
        borrow.ShortSymbolsWithoutBorrow.Should().Equal("RIVN");
        borrow.RecallsAndUnavailable.Select(recall => (recall.Symbol, recall.Urgency, recall.Quantity))
            .Should().Equal(("TSLA", "Due", 100m), ("NVDA", "Upcoming", 40m));

        account.RiskLevel.Should().Be("Warning", "a due recall needs attention but is not a provider margin deficit");
        center.Alerts.Should().ContainSingle(alert => alert.Code == "BORROW_RECALLED" && alert.Severity == "Critical")
            .Which.Message.Should().Contain("TSLA").And.Contain("2026-07-16");
        center.Alerts.Should().ContainSingle(alert => alert.Code == "BORROW_RECALL_SCHEDULED" && alert.Severity == "Warning")
            .Which.Message.Should().Contain("NVDA");
        center.Alerts.Should().ContainSingle(alert => alert.Code == "SHORT_WITHOUT_BORROW" && alert.Severity == "Warning")
            .Which.Message.Should().Contain("RIVN").And.NotContain("TSLA");
        center.Alerts.Should().NotContain(alert => alert.Code == "BORROW_COST_INCOMPLETE");
        center.Alerts.Should().OnlyContain(alert => !alert.SuggestedAction.Contains("liquidat") || alert.SuggestedAction.Contains("will not"));
    }

    [Fact]
    public async Task GetAsync_UnpricedOrMixedCurrencyBorrows_ReportsCostAsUnknownNotZero()
    {
        var asOf = new DateTimeOffset(2026, 7, 17, 20, 0, 0, TimeSpan.Zero);
        await WriteArtifactAsync("unpriced", Artifact("ib-flex", "U-UNPRICED", asOf, 1000m, 9000m,
            positions: [Position("U-UNPRICED", "GME", -50m, -5000m)]) with
        {
            BorrowPositions =
            [
                Borrow("GME", -50m, BrokerageBorrowStatus.HardToBorrow, dailyCost: null, collateral: 5250m, account: "U-UNPRICED"),
                Borrow("BBBY", -10m, BrokerageBorrowStatus.LocateRequired, dailyCost: 0m, collateral: null, account: "U-UNPRICED")
            ]
        });
        await WriteArtifactAsync("mixed", Artifact("ib-flex", "U-MIXED", asOf, 1000m, 9000m,
            positions: [Position("U-MIXED", "SAP", -10m, -1800m)]) with
        {
            BorrowPositions =
            [
                Borrow("SAP", -10m, BrokerageBorrowStatus.EasyToBorrow, dailyCost: 0.10m, collateral: 1900m, account: "U-MIXED", currency: "EUR"),
                Borrow("ASML", -5m, BrokerageBorrowStatus.EasyToBorrow, dailyCost: 0.20m, collateral: 3600m, account: "U-MIXED")
            ]
        });

        var center = await CreateService().GetAsync();

        var unpriced = center.Accounts.Single(item => item.AccountId == "U-UNPRICED").BorrowFinancing!;
        unpriced.ReportedDailyBorrowCost.Should().BeNull("GME reported no daily cost; the zero BBBY cost must not stand in for the total");
        unpriced.ReportedBorrowCollateral.Should().BeNull("BBBY reported no collateral");
        unpriced.UnpricedBorrowCount.Should().Be(1);
        unpriced.RecallsAndUnavailable.Should().ContainSingle().Which.Should().Match<Meridian.Contracts.Workstation.MarginBorrowRecallDto>(
            recall => recall.Symbol == "BBBY" && recall.Urgency == "Unavailable" && recall.Status == "LocateRequired");
        center.Alerts.Should().ContainSingle(alert => alert.AccountId == "U-UNPRICED" && alert.Code == "BORROW_COST_INCOMPLETE")
            .Which.Message.Should().Contain("1 of 2");
        center.Alerts.Should().ContainSingle(alert => alert.AccountId == "U-UNPRICED" && alert.Code == "BORROW_UNAVAILABLE");

        var mixed = center.Accounts.Single(item => item.AccountId == "U-MIXED").BorrowFinancing!;
        mixed.Currency.Should().Be(Meridian.Contracts.Workstation.MarginPositionCurrencies.Mixed);
        mixed.ReportedDailyBorrowCost.Should().BeNull("EUR and USD borrow costs are not added together");
        mixed.ReportedBorrowCollateral.Should().BeNull();
        center.Alerts.Should().ContainSingle(alert => alert.AccountId == "U-MIXED" && alert.Code == "BORROW_COST_INCOMPLETE")
            .Which.Message.Should().Contain("more than one currency");
    }

    [Fact]
    public async Task GetAsync_ShortsWithNoBorrowSection_AreUnverifiedNotMissingAndLongOnlyAccountsHaveNoBorrowView()
    {
        var asOf = new DateTimeOffset(2026, 7, 17, 20, 0, 0, TimeSpan.Zero);
        await WriteArtifactAsync("no-section", Artifact("ib-flex", "U-NOSECTION", asOf, 1000m, 9000m,
            positions: [Position("U-NOSECTION", "GME", -30m, -3000m), Position("U-NOSECTION", "GME", 10m, 1000m)]) with
        { BorrowPositions = [] });
        await WriteArtifactAsync("long-only", Artifact("ib-flex", "U-LONG", asOf, 1000m, 9000m,
            positions: [Position("U-LONG", "MSFT", 10m, 4000m)]) with
        { BorrowPositions = [] });

        var center = await CreateService().GetAsync();

        var noSection = center.Accounts.Single(item => item.AccountId == "U-NOSECTION").BorrowFinancing!;
        noSection.ProviderReportsBorrows.Should().BeFalse();
        noSection.ShortSymbolsWithoutBorrow.Should().Equal(["GME"], "the net GME position is -20");
        noSection.ReportedDailyBorrowCost.Should().BeNull();
        center.Alerts.Should().ContainSingle(alert => alert.AccountId == "U-NOSECTION" && alert.Code == "BORROW_NOT_REPORTED" && alert.Severity == "Info");
        center.Alerts.Should().NotContain(alert => alert.Code == "SHORT_WITHOUT_BORROW");

        center.Accounts.Single(item => item.AccountId == "U-LONG").BorrowFinancing.Should().BeNull();
        center.Alerts.Should().NotContain(alert => alert.AccountId == "U-LONG" && alert.Code.StartsWith("BORROW", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CertifyAsync_AccountWithDueRecall_RemainsCertifiable()
    {
        // The recall is an operating alert; it must not turn into a provider margin deficit that blocks EOD certification.
        var asOf = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        await WriteArtifactAsync("recall", Artifact("ib-flex", "U-RECALL", asOf, 1000m, 9000m,
            positions: [Position("U-RECALL", "GME", -50m, -5000m)]) with
        {
            BorrowPositions = [Borrow("GME", -50m, BrokerageBorrowStatus.Recalled, dailyCost: 2m, collateral: 5250m, account: "U-RECALL")]
        });
        var service = CreateService();
        var account = (await service.GetAsync()).Accounts.Single();
        account.RiskLevel.Should().Be("Warning");

        var result = await service.CertifyAsync(
            new Meridian.Contracts.Workstation.MarginCertificationRequestDto(
                account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, "Recall acknowledged with broker."),
            "fund-controller");

        result.Status.Should().Be("Certified");
    }

    [Fact]
    public async Task GetAsync_PublishesTheCertificationRuleTheCommandEnforces()
    {
        var endOfDay = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        await WriteArtifactAsync("ready", Artifact("ib-flex", "U-READY", endOfDay, 2500m, 20000m,
            positions: [Position("U-READY", "MSFT", 25m, 10000m)]));
        // A negative provider excess is a provider margin deficit: Critical, yet still awaiting EOD certification.
        await WriteArtifactAsync("deficit", Artifact("ib-flex", "U-DEFICIT", endOfDay, 2500m, -1200m,
            positions: [Position("U-DEFICIT", "MSFT", 25m, 10000m)]));
        await WriteArtifactAsync("paging", Artifact("ib-flex", "U-PAGING", endOfDay, 2500m, 20000m,
            positions: [Position("U-PAGING", "MSFT", 25m, 10000m)]) with
        {
            ActivityCursors = [new BrokerageActivityCursorDto("event-1", endOfDay, 1, 50, false)]
        });
        await WriteArtifactAsync("intraday", Artifact("alpaca", "A-NOW", DateTimeOffset.UtcNow, 2500m, 20000m,
            positions: [Position("A-NOW", "MSFT", 25m, 10000m)]));
        await WriteArtifactAsync("stale", Artifact("alpaca", "A-OLD", DateTimeOffset.UtcNow.AddDays(-4), 2500m, 20000m,
            positions: [Position("A-OLD", "MSFT", 25m, 10000m)]));
        var service = CreateService();

        var center = await service.GetAsync();

        Readiness(center, "U-READY").Should().Match<MarginCertificationReadinessDto>(r =>
            r.CanCertify && r.Code == MarginCertificationReadinessCodes.Ready);
        Readiness(center, "U-DEFICIT").Should().Match<MarginCertificationReadinessDto>(r =>
            !r.CanCertify && r.Code == MarginCertificationReadinessCodes.CriticalProviderCondition && r.NextStep.Length > 0);
        Readiness(center, "U-PAGING").Code.Should().Be(MarginCertificationReadinessCodes.IncompleteActivity);
        Readiness(center, "A-NOW").Code.Should().Be(MarginCertificationReadinessCodes.IntradayProvisional);
        Readiness(center, "A-OLD").Code.Should().Be(MarginCertificationReadinessCodes.StaleEvidence);
        center.Accounts.Single(a => a.AccountId == "U-DEFICIT").CertificationState.Should()
            .Be("AwaitingOperatorCertification", "the deficit account is an EOD snapshot, yet the rule still blocks it");
        center.EndOfDayCertificationCandidateCount.Should().Be(2, "U-READY and U-DEFICIT are both awaiting EOD certification");
        center.CertificationReadyAccountCount.Should().Be(1, "only U-READY would be accepted");

        foreach (var blocked in center.Accounts.Where(a => a.CertificationReadiness!.CanCertify == false))
        {
            var act = () => service.CertifyAsync(
                new MarginCertificationRequestDto(blocked.ProviderId, blocked.AccountId, blocked.AsOf, blocked.EvidencePath, "Attempted."),
                "fund-controller");
            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Be(blocked.CertificationReadiness!.Reason, $"{blocked.AccountId} must be refused with the reason it was shown");
        }

        (await service.GetAsync()).Accounts.Should().NotContain(a => a.CertificationState == "Certified",
            "no refused attempt may retain a certification");
    }

    [Fact]
    public async Task CertifyAsync_AlreadyCertifiedSnapshot_IsRefusedAndKeepsTheOriginalCertification()
    {
        var endOfDay = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
        await WriteArtifactAsync("ready", Artifact("ib-flex", "U-ONCE", endOfDay, 2500m, 20000m,
            positions: [Position("U-ONCE", "MSFT", 25m, 10000m)]));
        var service = CreateService();
        var account = (await service.GetAsync()).Accounts.Single();
        await service.CertifyAsync(
            new MarginCertificationRequestDto(account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, "First review."),
            "fund-controller");

        var certified = (await service.GetAsync()).Accounts.Single();
        certified.CertificationReadiness!.Code.Should().Be(MarginCertificationReadinessCodes.AlreadyCertified);
        var again = () => service.CertifyAsync(
            new MarginCertificationRequestDto(account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, "Second review."),
            "another-operator");

        await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already certified*");
        var retained = (await service.GetAsync()).Accounts.Single();
        retained.CertifiedBy.Should().Be("fund-controller");
        retained.CertificationNote.Should().Be("First review.");
    }

    [Fact]
    public async Task GetAsync_NoAuxiliaryEvidence_PreservesContributionsAndOrdering()
    {
        var artifact = Artifact("ib-flex", "U1", DateTimeOffset.UtcNow, 500m, 1000m,
            [Position("U1", "B", 1m, 100m), Position("U1", "A", 1m, 100m), Position("U1", "C", 1m, 200m)]);
        await WriteArtifactAsync("ib", artifact with { TaxLots = [], ActivityEvents = [], BorrowPositions = [] });

        var account = (await CreateService().GetAsync()).Accounts.Single();

        account.PositionContributions.Select(item => item.Symbol).Should().Equal("C", "A", "B");
        account.PositionContributions.Should().OnlyContain(item =>
            item.TaxLotCount == 0 && item.OptionLifecycleEventCount == 0 &&
            item.BorrowStatus == null && item.BorrowRate == null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    public async Task GetAsync_ContributionEvidence_PreservesAccountScopeMultiplicityAndFirstBorrow(int extraSymbols)
    {
        var positions = new List<StatementCanonicalRecord>
        {
            Position("U1", "AaPl", -8m, -810m),
            Position("u1", "AAPL", -2m, -202.50m),
            Position("other", "AAPL", 10m, 1000m)
        };
        for (var i = 0; i < extraSymbols; i++)
            positions.Add(Position("U1", $"OTHER{i}", 1m, 10m));

        var artifact = Artifact("ib-flex", "U1", DateTimeOffset.UtcNow, 500m, 1000m, positions);
        var lot = artifact.TaxLots!.Single() with { Symbol = "aapl" };
        var activity = artifact.ActivityEvents!.Single();
        var borrow = artifact.BorrowPositions!.Single() with { Symbol = "Aapl" };
        await WriteArtifactAsync("ib", artifact with
        {
            TaxLots = [lot, lot, lot with { AccountId = "other" }, lot with { Symbol = "UNHELD" }],
            ActivityEvents =
            [
                activity, activity with { Metadata = null }, activity with { Option = null },
                activity with { Metadata = new Dictionary<string, string> { ["accountId"] = "other" } }
            ],
            BorrowPositions =
            [
                borrow with { AccountId = "other" },
                borrow with { AccountId = " ", BorrowRate = null },
                borrow
            ]
        });

        var account = (await CreateService().GetAsync()).Accounts.Single();
        account.TaxLotCount.Should().Be(3);
        account.BorrowPositionCount.Should().Be(2);
        account.OptionLifecycleEventCount.Should().Be(2);
        account.PositionContributions.Should().HaveCount(extraSymbols + 1);
        var first = account.PositionContributions.First();
        first.Symbol.Should().Be("AaPl");
        first.Quantity.Should().Be(-10m);
        first.ShadowInitialMargin.Should().Be(1518.75m);
        first.ShadowMaintenanceMargin.Should().Be(1316.25m);
        first.TaxLotCount.Should().Be(2);
        first.OptionLifecycleEventCount.Should().Be(2);
        first.BorrowStatus.Should().Be("HardToBorrow");
        first.BorrowRate.Should().BeNull();
        foreach (var other in account.PositionContributions.Skip(1))
        {
            other.TaxLotCount.Should().Be(0);
            other.OptionLifecycleEventCount.Should().Be(0);
            other.BorrowStatus.Should().BeNull();
        }
    }

    private static MarginCertificationReadinessDto Readiness(MarginControlCenterDto center, string accountId)
        => center.Accounts.Single(a => a.AccountId == accountId).CertificationReadiness!;

    private static BrokerageBorrowPositionSnapshotDto Borrow(
        string symbol, decimal quantity, BrokerageBorrowStatus status, decimal? dailyCost, decimal? collateral,
        DateOnly? recall = null, string account = "S1", string currency = "USD")
        => new(symbol, quantity, status, currency, DailyCost: dailyCost, Collateral: collateral, RecallDate: recall, AccountId: account);

    [Fact]
    public void IsMarginEvidenceVisible_RequiresTheOwnedFundAccountAndOneOfItsIdentifiers()
    {
        var owned = Guid.NewGuid();
        var other = Guid.NewGuid();
        var ownership = new Dictionary<Guid, HashSet<string>>
        {
            [owned] = new(StringComparer.OrdinalIgnoreCase) { "U1" },
            [other] = new(StringComparer.OrdinalIgnoreCase) { "U2" }
        };

        ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(ownership, new(owned.ToString("D"), "ib-flex", " u1 ")).Should().BeTrue();
        ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(ownership, new(owned.ToString("D"), "ib-flex", "U2")).Should()
            .BeFalse("an id owned by a different fund account does not belong to this import");
        ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(ownership, new(Guid.NewGuid().ToString("D"), "ib-flex", "U1")).Should()
            .BeFalse("evidence imported for an unowned fund account is hidden");
        ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(ownership, new(null, "ib-flex", "U1")).Should()
            .BeFalse("evidence with no recorded fund account is hidden");
    }

    private MarginControlCenterReadService CreateService()
        => new(new StatementCanonicalEvidenceReader(_root), new MarginCertificationStore(_root));

    private async Task WriteArtifactAsync(string folder, StatementCanonicalEvidenceArtifact artifact)
    {
        var path = Path.Combine(_root, "reconciliation", "statement-connector-imports", folder, "canonical-evidence.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));
    }

    private Task WriteMarginAccountAsync(
        string accountId, string currency, DateTimeOffset asOf, decimal equity, decimal? maintenance, decimal? excess)
    {
        var artifact = Artifact("ib-flex", accountId, asOf, 0m, 0m, []);
        var snapshot = artifact.AccountSnapshots!.Single() with
        {
            Currency = currency,
            Equity = equity,
            MaintenanceMargin = maintenance,
            ExcessLiquidity = excess
        };
        return WriteArtifactAsync(accountId, artifact with { AccountSnapshots = [snapshot] });
    }

    private static StatementCanonicalEvidenceArtifact Artifact(
        string providerId,
        string accountId,
        DateTimeOffset asOf,
        decimal providerMaintenance,
        decimal providerExcess,
        IReadOnlyList<StatementCanonicalRecord> positions)
        => new(
            ConnectorId: providerId,
            ProfileId: "test",
            RetainedAtUtc: asOf.AddHours(1),
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: positions,
            AccountSnapshots:
            [
                new BrokerageAccountSnapshotDto(
                    providerId, accountId, asOf, "USD", "Active", BrokerageMarginRegime.RegulationT,
                    Cash: 35000m, Equity: 50000m, BuyingPower: 70000m,
                    InitialMargin: providerMaintenance * 1.5m,
                    MaintenanceMargin: providerMaintenance,
                    ExcessLiquidity: providerExcess,
                    ShortingEnabled: true)
            ],
            ActivityEvents:
            [
                new BrokerageActivityEventDto(
                    "option-1", "OPASN", BrokerageActivityCategory.OptionLifecycle, BrokerageActivitySubtype.OptionAssignment,
                    asOf, "USD", 0m, "AAPL", -1m, Option: new BrokerageOptionLifecycleSnapshotDto(
                        "AAPL-C", "AAPL", "Call", 190m, DateOnly.FromDateTime(asOf.UtcDateTime), 100m, "Assignment"),
                    Metadata: new Dictionary<string, string> { ["accountId"] = accountId })
            ],
            ActivityCursors: [new BrokerageActivityCursorDto("event-1", asOf, 2, 101, true)],
            TaxLots: [new BrokerageTaxLotSnapshotDto("lot-1", "AAPL", new DateOnly(2026, 1, 2), 100m, 8000m, "USD", AccountId: accountId)],
            BorrowPositions: [new BrokerageBorrowPositionSnapshotDto("GME", -50m, BrokerageBorrowStatus.HardToBorrow, "USD", BorrowRate: 18.5m, AccountId: accountId)]);

    private static StatementCanonicalRecord Position(string accountId, string symbol, decimal quantity, decimal marketValue)
        => new(StatementRecordKind.Position, accountId, symbol, quantity, 100m, marketValue, "position", new DateOnly(2026, 7, 17));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
