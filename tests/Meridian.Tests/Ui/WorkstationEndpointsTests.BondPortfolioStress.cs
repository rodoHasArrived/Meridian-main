using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.FixedIncome;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task BondPortfolioJointStress_RealRevaluationRetainsAssumptionsAndReopensOriginalAfterHoldingsRevision()
    {
        using var fixture = new BondPortfolioStressFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        var client = app.GetTestClient();
        var request = fixture.Request("synthetic-joint-original");
        var originalHoldings = JsonSerializer.Serialize(fixture.OriginalHoldings);

        using var response = await client.PostAsJsonAsync(fixture.Route, request,
            BondWorkflowEndpointsTests.Transport, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await response.Content.ReadFromJsonAsync<BondPortfolioRiskResult>(
            BondWorkflowEndpointsTests.Transport, timeout.Token))!;
        result.Scope.Should().Be(fixture.Scope);
        result.IsComplete.Should().BeTrue();
        result.HoldingsBatchId.Should().Be(fixture.OriginalHoldings.BatchId);
        var joint = result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == "rates-and-spreads-up");
        joint.Currency.Should().Be("USD");
        joint.KnownBaselinePresentValue.Should().BeApproximately(100_000m, 0.000001m);
        // One exact ACT/365 year: 100,000 * exp(-(100 + 50) / 10,000).
        // The independent oracle is a constant; no production pricing helper computes it.
        joint.KnownPresentValue.Should().BeApproximately(98_511.1939603063m, 0.000001m);
        joint.KnownChange.Should().BeApproximately(-1_488.8060396937m, 0.000001m);
        joint.RateSpreadAttribution!.InteractionEffect.Should().BeApproximately(4.9626661213m, 0.000001m);
        using var wire = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        wire.RootElement.GetProperty("scenarioAnalysis").GetProperty("summaries")[0]
            .GetProperty("knownPresentValue").ValueKind.Should().Be(JsonValueKind.String);

        var retainedText = await client.GetStringAsync(fixture.Route + "/" + request.RunId, timeout.Token);
        var retained = JsonSerializer.Deserialize<BondPortfolioRiskSnapshotDto>(retainedText, BondWorkflowEndpointsTests.Transport)!;
        retained.Request.IncludeCombinedRateSpread.Should().BeTrue();
        retained.Request.ParallelShiftBps.Should().Be(100m);
        retained.Request.SpreadWideningBps.Should().Be(50m);
        retained.Result.Positions[0].CalculationRequest!.Context.Curves.Should().BeEquivalentTo(fixture.Context.Curves);
        retained.Result.Positions[0].QuoteAuthority!.ContentSha256.Should().Be(fixture.OriginalHoldings.SourceContentHash);
        JsonSerializer.Serialize(fixture.OriginalHoldings).Should().Be(originalHoldings,
            "hypothetical analysis must not change the accepted source population");

        var revisedBatchId = fixture.PublishSyntheticRevision();
        revisedBatchId.Should().NotBe(fixture.OriginalHoldings.BatchId);
        var updatedRequest = request with
        {
            RunId = "synthetic-joint-revised",
            Context = request.Context with { KnownAt = fixture.RevisionKnownAt }
        };
        using var updated = await client.PostAsJsonAsync(fixture.Route, updatedRequest,
            BondWorkflowEndpointsTests.Transport, timeout.Token);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedResult = (await updated.Content.ReadFromJsonAsync<BondPortfolioRiskResult>(
            BondWorkflowEndpointsTests.Transport, timeout.Token))!;
        updatedResult.HoldingsBatchId.Should().Be(revisedBatchId);
        updatedResult.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == "rates-and-spreads-up")
            .KnownPresentValue.Should().BeApproximately(197_022.3879206126m, 0.000002m);

        // Reopening uses the original immutable packet, including its original calculation metadata.
        (await client.GetStringAsync(fixture.Route + "/" + request.RunId, timeout.Token)).Should().Be(retainedText);
        var restarted = await new BondWorkspaceSnapshotStore(fixture.Root)
            .ReadAsync<BondPortfolioRiskSnapshotDto>(fixture.Scope, "risk", request.RunId!, timeout.Token);
        restarted!.Result.Should().BeEquivalentTo(retained.Result);

        using var conflict = await client.PostAsJsonAsync(fixture.Route,
            updatedRequest with { RunId = request.RunId }, BondWorkflowEndpointsTests.Transport, timeout.Token);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(fixture.Route + "/" + request.RunId, timeout.Token)).Should().Be(retainedText);
    }

    [Fact]
    public async Task BondPortfolioJointStress_MissingAcceptedQuoteLeavesCreditScenarioUnavailableInRetainedResponse()
    {
        using var fixture = new BondPortfolioStressFixture(missingQuote: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        using var response = await app.GetTestClient().PostAsJsonAsync(fixture.Route,
            fixture.Request("synthetic-missing-quote"), BondWorkflowEndpointsTests.Transport, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await response.Content.ReadFromJsonAsync<BondPortfolioRiskResult>(
            BondWorkflowEndpointsTests.Transport, timeout.Token))!;
        result.IsComplete.Should().BeFalse();
        var position = result.Positions.Should().ContainSingle().Which;
        position.SecurityId.Should().Be(fixture.SecurityId);
        position.RateSpreadAttribution.Should().BeNull();
        var joint = result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == "rates-and-spreads-up");
        joint.IsComplete.Should().BeFalse();
        joint.CoveredPositions.Should().Be(0);
        joint.KnownPresentValue.Should().BeNull();
        joint.KnownBaselinePresentValue.Should().BeNull();
        joint.KnownChange.Should().BeNull();
        joint.RateSpreadAttribution.Should().BeNull();
    }

    [Theory]
    [InlineData("account")]
    [InlineData("tenant")]
    [InlineData("permission")]
    public async Task BondPortfolioJointStress_UnauthorizedScopeCannotCalculateOrRetain(string defect)
    {
        using var fixture = new BondPortfolioStressFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(services =>
        {
            fixture.Configure(services);
            if (defect == "tenant")
                services.AddSingleton(OversightOwnership(new("oversight-fund", "foreign-tenant", "tenant-test")));
        }, currentUserPermissions: defect == "permission" ? UserPermission.ViewMarketData : UserPermission.ViewLedgerReports,
            mapLedgerApi: true);
        var route = defect == "account"
            ? OversightBaseRoute(fixture.BookId, Guid.NewGuid()) + "/bond-risk" : fixture.Route;
        using var response = await app.GetTestClient().PostAsJsonAsync(route,
            fixture.Request("synthetic-denied"), BondWorkflowEndpointsTests.Transport, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await fixture.Holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default, default, default);
        (await fixture.Store.ListAsync<BondPortfolioRiskSnapshotDto>(fixture.Scope, "risk", timeout.Token)).Should().BeEmpty();
    }

    [Fact]
    public async Task BondPortfolioJointStress_LegacyPacketReopensWithoutInventingCombinedScenarioOrAnalysis()
    {
        using var fixture = new BondPortfolioStressFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var legacyRequest = fixture.Request("synthetic-legacy") with { IncludeCombinedRateSpread = false };
        var legacyResult = new BondPortfolioRiskResult(fixture.Scope, fixture.Context, null, null, [], [],
            ["Retained legacy fixture has no modeled holdings."], false)
        { RunId = legacyRequest.RunId };
        await fixture.Store.RetainAsync(fixture.Scope, "risk", legacyRequest.RunId!,
            new BondPortfolioRiskSnapshotDto(legacyRequest, legacyResult), timeout.Token);
        await using var app = await CreateAppAsync(fixture.Configure,
            currentUserPermissions: UserPermission.ViewLedgerReports, mapLedgerApi: true);
        var text = await app.GetTestClient().GetStringAsync(fixture.Route + "/" + legacyRequest.RunId, timeout.Token);
        using var wire = JsonDocument.Parse(text);
        wire.RootElement.GetProperty("request").TryGetProperty("includeCombinedRateSpread", out _).Should().BeFalse();
        wire.RootElement.GetProperty("result").TryGetProperty("scenarioAnalysis", out _).Should().BeFalse();
        await fixture.Holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default, default, default);
    }

    private sealed class BondPortfolioStressFixture : IDisposable
    {
        private readonly IBondPortfolioRiskService _risk;
        private AccountBondHoldingsSnapshotDto? _revision;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "meridian-joint-stress-" + Guid.NewGuid().ToString("N"));
        public Guid BookId { get; } = Guid.NewGuid();
        public Guid AccountId { get; } = Guid.NewGuid();
        public Guid SecurityId { get; } = Guid.NewGuid();
        public DateTimeOffset RevisionKnownAt => Context.AsOf.AddDays(1);
        public AccountCashForecastScopeDto Scope => new("tenant-test", "tenant-test", AccountId.ToString("D"), BookId.ToString("D"), "USD");
        public string Route => OversightBaseRoute(BookId, AccountId) + "/bond-risk";
        public BondCalculationContext Context { get; }
        public AccountBondHoldingsSnapshotDto OriginalHoldings { get; }
        public IAccountBondHoldingsSource Holdings { get; } = Substitute.For<IAccountBondHoldingsSource>();
        public BondWorkspaceSnapshotStore Store { get; }

        public BondPortfolioStressFixture(bool missingQuote = false)
        {
            var asOf = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var date = new DateOnly(2026, 1, 1);
            var maturity = new DateOnly(2027, 1, 1);
            var security = new SecurityDetailDto(SecurityId, "Bond", SecurityStatusDto.Active,
                "Synthetic one-year zero", "USD", JsonSerializer.SerializeToElement(new { }),
                JsonSerializer.SerializeToElement(new
                {
                    assetClassTermsVersion = 2,
                    issueDate = "2026-01-01",
                    maturity = "2027-01-01",
                    couponType = "ZeroCoupon",
                    couponRate = 0m,
                    dayCount = "ACT/365",
                    par = 100m,
                    paymentFrequency = "Annual",
                    isCallable = false,
                    scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
                }), [], [], 1, asOf, null);
            var securities = Substitute.For<ISecurityMasterQueryService>();
            securities.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(security);
            var curveId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var definition = new SecurityCurveDefinitionDto(curveId, "USD-SYNTHETIC-ZERO", SecurityCurveKind.Discount,
                "USD", null, null, "ACT/365", SecurityCurveInterpolation.Linear, "synthetic", null, "synthetic", asOf);
            SecurityCurvePointDto[] points = [new(date, 1m), new(maturity, 1m)];
            var curve = new SecurityCurveVersionDto(versionId, curveId, definition.CurveKey, 1, date, asOf, asOf,
                "synthetic", "synthetic", points, SecurityCurveRules.ContentSha256(date, points));
            var curves = Substitute.For<ISecurityCurveStore>();
            curves.GetDefinitionAsync(curveId, Arg.Any<CancellationToken>()).Returns(definition);
            curves.GetVersionByIdAsync(curveId, versionId, Arg.Any<CancellationToken>()).Returns(curve);
            Context = new(asOf, date, asOf, 1, [new("Discount", curveId, versionId)]);
            OriginalHoldings = Snapshot(100_000m, missingQuote);
            Holdings.GetHoldingsAsync(AccountId, date, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(call => _revision is not null && call.ArgAt<DateTimeOffset?>(2) >= RevisionKnownAt ? _revision : OriginalHoldings);
            var reference = Substitute.For<IBondReferenceService>();
            reference.GetReferenceAsOfAsync(SecurityId, date, Arg.Any<CancellationToken>()).Returns(new BondReferenceDto(SecurityId,
                "Synthetic one-year zero", "USD", "Synthetic issuer", null, "SYNTHETIC-ZERO",
                new(SecurityId, BondLifecycleStat.Active, date, null, maturity, false, 1), null, 1));
            var workflow = new BondWorkflowService(securities, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), curves);
            _risk = new BondPortfolioRiskService(Holdings, workflow, reference);
            Store = new(Root);
        }

        private AccountBondHoldingsSnapshotDto Snapshot(decimal face, bool missingQuote = false)
        {
            var batch = Guid.NewGuid();
            var date = new DateOnly(2026, 1, 1);
            return new(AccountId, date, batch, Sha256Digest.ComputeUtf8($"synthetic holdings {face}"), "synthetic-reviewed-statement",
                [new(Guid.NewGuid(), batch, AccountId, date, "SYNTHETIC-ZERO", "SecurityId", face, face, "USD", "Synthetic zero", "Bond", false,
                    SecurityId: SecurityId, Bond: new(face, face, 1m, 1m,
                        missingQuote ? BondHoldingQuoteBasis.Unknown : BondHoldingQuoteBasis.PercentOfCurrentFace,
                        100m, false, 0m, InvoiceBasis: BondHoldingInvoiceBasis.Nominal))]);
        }

        public BondPortfolioRiskRequest Request(string runId) => new(Context, 100m, 50m)
        { RunId = runId, IncludeCombinedRateSpread = true };

        public Guid PublishSyntheticRevision()
        {
            _revision = Snapshot(200_000m);
            return _revision.BatchId;
        }

        public void Configure(IServiceCollection services)
        {
            services.AddSingleton(OversightBooks(BookId, OversightBook(BookId, AccountId)));
            services.AddSingleton(OversightOwnership(new("oversight-fund", Scope.TenantId, Scope.CompanyId)));
            services.AddSingleton<IBondPortfolioRiskService>(_risk);
            services.AddSingleton(Store);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }
}
