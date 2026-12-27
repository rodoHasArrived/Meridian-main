using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>A finding joins ordinary casework only when an operator asks, once, and without a journal.</summary>
public sealed partial class BrokerStatementCashEndpointTests
{
    private FileReconciliationBreakQueueRepository Cases() =>
        new(Path.Combine(_root, "break-queue"), NullLogger<FileReconciliationBreakQueueRepository>.Instance);

    private static readonly ReconciliationBreakQueueScope CaseScope = new(Tenant, Company);

    [Fact]
    public async Task CreateCase_OpensOneOrdinaryCaseWithSourceEvidenceAndNoJournal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        var casePath = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCashCases, "runId", run.RunId);
        await using var host = await HostAsync();
        using var client = host.GetTestClient();
        await SyncAsync(host.Services, ct);
        var compared = await PostAsync(client, path, new { }, ct);
        compared.CanCreateCase.Should().BeTrue();
        var review = compared.Selected!;
        review.Rows.Should().OnlyContain(row => row.Case == null);
        var fee = review.Rows.Single(row => row.Classification == "FeeDiscrepancy");
        var request = new BrokerStatementCashCaseRequestDto(review.Summary.ReviewId, fee.RowId);

        var opened = await PostAsync(client, casePath, request, ct);

        var link = opened.Selected!.Rows.Single(row => row.RowId == fee.RowId).Case!;
        link.Status.Should().Be("Open");
        opened.Selected.Summary.OpenCount.Should().Be(2, "opening a case does not clear the finding");
        var item = (await Cases().GetByIdAsync(CaseScope, link.CaseId, ct))!;
        item.Variance.Should().Be(-1.25m);
        item.FundAccountId.Should().Be(_account.ToString("D"));
        item.FundProfileId.Should().Be(_fund.ToString("D"));
        item.AsOfDate.Should().Be(End);
        item.SourceImportId.Should().Be(run.RunId);
        item.Reason.Should().Contain("-2 USD").And.Contain("-3.25 USD").And.Contain("2026-05-15");
        item.EvidenceLinks.Should().Equal(BrokerStatementCashCaseFactory.EvidenceLink(run.RunId, review.Summary.ReviewId, fee.RowId));
        var measure = item.Measures.Should().ContainSingle().Which;
        (measure.Expected, measure.Actual, measure.Variance, measure.Unit).Should().Be((-2m, -3.25m, -1.25m, "USD"));
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item).Should().BeNull("the ordinary linked draft applies");

        // Casework moves on. A repeat, and a later review that reports the same finding, reuse the case.
        var moved = await Cases().ApplyCaseworkCommandAsync(CaseScope, new ReconciliationCaseworkCommand(item.BreakId,
            ReconciliationCaseworkAction.Assign, Actor, "assign-1", "assign-1", "unit-test", item.Version, Assignee: "someone-else"), ct);
        moved.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        await PostAsync(client, casePath, request, ct);
        _clock.Now = _clock.Now.AddHours(1);
        _clock.IncludeRebate = true;
        await host.Services.GetRequiredService<BrokeragePortfolioSyncService>().RunSyncAsync(_account, null, ct, Tenant, Company);
        var later = (await PostAsync(client, path, new { }, ct)).Selected!;
        later.Summary.ReviewId.Should().NotBe(review.Summary.ReviewId);
        later.Rows.Single(row => row.RowId == fee.RowId).Case!.CaseId.Should().Be(item.BreakId);
        await PostAsync(client, casePath, new BrokerStatementCashCaseRequestDto(later.Summary.ReviewId, fee.RowId), ct);
        var retained = (await Cases().GetAllAsync(CaseScope, ct: ct)).Should().ContainSingle().Which;
        retained.AssignedTo.Should().Be("someone-else");
        _ledger.ReceivedCalls().Should().BeEmpty("opening a case creates no journal");
    }

    [Fact]
    public async Task CreateCase_MissingSideStaysUnavailableAndCannotSupplyAJournalAmount()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        _clock.IncludeRebate = true;
        await using var host = await HostAsync();
        using var client = host.GetTestClient();
        await SyncAsync(host.Services, ct, expectedCash: 5);
        var review = (await PostAsync(client, path, new { }, ct)).Selected!;
        var rebate = review.Rows.Single(row => row.Classification == "BrokerOnly");

        var opened = await PostAsync(client, path + "/cases", new BrokerStatementCashCaseRequestDto(review.Summary.ReviewId, rebate.RowId), ct);

        var item = (await Cases().GetByIdAsync(CaseScope, opened.Selected!.Rows.Single(row => row.RowId == rebate.RowId).Case!.CaseId, ct))!;
        var measure = item.Measures.Should().ContainSingle().Which;
        measure.Expected.Should().BeNull("a missing statement entry is not zero");
        measure.Actual.Should().Be(1.25m);
        measure.Variance.Should().BeNull();
        measure.UnavailableReason.Should().NotBeNullOrWhiteSpace();
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item).Should().NotBeNull();
    }

    [Fact]
    public async Task CreateCase_RefusesMatchedUnknownReadOnlyAndNonSessionCallers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var owner = await HostAsync();
        await SyncAsync(owner.Services, ct);
        using var analyst = owner.GetTestClient();
        var review = (await PostAsync(analyst, path, new { }, ct)).Selected!;
        var matched = review.Rows.Single(row => row.Classification == "Matched");
        var fee = review.Rows.Single(row => row.Classification == "FeeDiscrepancy");
        var request = new BrokerStatementCashCaseRequestDto(review.Summary.ReviewId, fee.RowId);

        foreach (var invalid in new[] { request with { RowId = matched.RowId }, request with { RowId = "unknown" }, request with { ReviewId = "" } })
        {
            using var refused = await analyst.PostAsJsonAsync(path + "/cases", invalid, ct);
            refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using var reader = await HostAsync(permissions: UserPermission.ViewDirectLending | UserPermission.ViewTrades);
        await using var service = await HostAsync(permissions: Analyst | UserPermission.AdminMaintenance, anonymous: true);
        await using var foreign = await HostAsync(tenant: "other-tenant");
        foreach (var host in new[] { reader, service, foreign })
        {
            using var client = host.GetTestClient();
            using var denied = await client.PostAsJsonAsync(path + "/cases", request, ct);
            denied.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        }
        using var readClient = reader.GetTestClient();
        (await readClient.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct))!.CanCreateCase.Should().BeFalse();
        (await Cases().GetAllAsync(CaseScope, ct: ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task CreateCase_WhenTheMissingBrokerEntryArrives_KeepsOneOpenCaseUntilItIsClosed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        _clock.OmitFee = true;
        await using var host = await HostAsync();
        using var client = host.GetTestClient();
        await SyncAsync(host.Services, ct, expectedCash: 3);
        var first = (await PostAsync(client, path, new { }, ct)).Selected!;
        var missing = first.Rows.Single(row => row.Classification == "StatementOnly");
        var opened = (await PostAsync(client, path + "/cases", new BrokerStatementCashCaseRequestDto(first.Summary.ReviewId, missing.RowId), ct))
            .Selected!.Rows.Single(row => row.RowId == missing.RowId).Case!;
        opened.FindingDiffers.Should().BeFalse();

        _clock.OmitFee = false;
        _clock.Now = _clock.Now.AddHours(1);
        await host.Services.GetRequiredService<BrokeragePortfolioSyncService>().RunSyncAsync(_account, null, ct, Tenant, Company);
        var second = (await PostAsync(client, path, new { }, ct)).Selected!;
        var paired = second.Rows.Single(row => row.Classification == "FeeDiscrepancy");
        paired.RowId.Should().NotBe(missing.RowId);
        paired.Case.Should().Be(new BrokerStatementCashCaseDto(opened.CaseId, "Open", FindingDiffers: true));
        var request = new BrokerStatementCashCaseRequestDto(second.Summary.ReviewId, paired.RowId);
        await PostAsync(client, path + "/cases", request, ct);
        var item = (await Cases().GetAllAsync(CaseScope, ct: ct)).Should().ContainSingle("the same statement line has one open case").Which;

        // Closing it answers the old reading only. The new difference can then be raised, once.
        ReconciliationCaseworkCommand Command(ReconciliationBreakQueueItem current, ReconciliationCaseworkAction action, string id) =>
            new(current.BreakId, action, Actor, id, id, "unit-test", current.Version, Reason: "The broker entry arrived.");
        item = (await Cases().ApplyCaseworkCommandAsync(CaseScope, Command(item, ReconciliationCaseworkAction.Assign, "assign") with { Assignee = Actor }, ct)).Item!;
        item = (await Cases().ApplyCaseworkCommandAsync(CaseScope, Command(item, ReconciliationCaseworkAction.TransitionStatus, "investigate") with
        { Status = ReconciliationCaseLifecycleState.Investigating }, ct)).Item!;
        var resolved = await Cases().ApplyCaseworkCommandAsync(CaseScope, Command(item, ReconciliationCaseworkAction.Resolve, "resolve") with
        {
            RootCauseCode = "BrokerCashTiming",
            ResolutionCode = "EvidenceAccepted",
            Note = "The broker entry arrived.",
            EvidenceLinks = ["evidence:second-broker-delivery"]
        }, ct);
        resolved.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);

        (await client.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct))!.Selected!.Rows
            .Single(row => row.RowId == paired.RowId).Case.Should().BeNull();
        await PostAsync(client, path + "/cases", request, ct);
        var again = (await PostAsync(client, path + "/cases", request, ct)).Selected!.Rows.Single(row => row.RowId == paired.RowId).Case!;
        (again.CaseId == opened.CaseId, again.FindingDiffers).Should().Be((false, false));
        (await Cases().GetAllAsync(CaseScope, ct: ct)).Should().HaveCount(2);
        (await Cases().GetByIdAsync(CaseScope, again.CaseId, ct))!.Variance.Should().Be(-1.25m);
    }

    [Fact]
    public void FindCase_KeepsEntriesSharingAReferenceApartAndFollowsThemWhenTheyPair()
    {
        BrokerStatementCashLegDto Leg(decimal amount, int? sourceRow = null) => new("BRK-1", "FEE", "USD", amount, End, SourceRow: sourceRow);
        BrokerStatementCashRowDto Row(string id, string kind, BrokerStatementCashLegDto? statement, BrokerStatementCashLegDto? broker) =>
            new(id, kind, "External transaction ID", statement, broker, null, "Check.");
        var statement = Row("s", "Ambiguous", Leg(-1m, 3), null);
        var original = Row("a", "Ambiguous", null, Leg(-1m));
        var correction = Row("b", "Ambiguous", null, Leg(-2m));
        var ambiguous = Review(statement, original, correction);
        var cases = new List<ReconciliationBreakQueueItem>();
        foreach (var row in ambiguous.Rows)
        {
            BrokerStatementCashCaseFactory.FindCase(cases, "run-1", ambiguous, row).Should().BeNull("each entry can have its own case");
            cases.Add(BrokerStatementCashCaseFactory.Create(CaseFactoryScope, ambiguous, row, _clock.Now, Actor,
                id => cases.Any(item => item.BreakId == id))!);
        }
        cases.Select(item => item.BreakId).Should().OnlyHaveUniqueItems();
        ambiguous.Rows.Select(row => BrokerStatementCashCaseFactory.FindCase(cases, "run-1", ambiguous, row))
            .Should().Equal(cases);

        // A pair that later splits still leads each of its entries back to the case raised from the pair.
        var paired = Review(Row("p", "AmountDifference", Leg(-1m, 3), Leg(-2m)));
        var pairCase = BrokerStatementCashCaseFactory.Create(CaseFactoryScope, paired, paired.Rows[0], _clock.Now, Actor)!;
        ambiguous.Rows.Select(row => BrokerStatementCashCaseFactory.FindCase([pairCase], "run-1", ambiguous, row))
            .Should().OnlyContain(item => item == pairCase);
        BrokerStatementCashCaseFactory.FindCase([pairCase], "run-2", ambiguous, statement).Should().BeNull("another statement run has its own cases");
    }

    [Theory]
    [InlineData("StatementOnly", 1, ReconciliationBreakCategory.MissingCashCoverage, "broker reported no matching entry")]
    [InlineData("BrokerOnly", 2, ReconciliationBreakCategory.MissingExternalStatementCoverage, "statement has no matching entry")]
    [InlineData("Ambiguous", 1, ReconciliationBreakCategory.PartialMatch, "More than one entry")]
    [InlineData("Ambiguous", 2, ReconciliationBreakCategory.PartialMatch, "More than one entry")]
    [InlineData("OutsidePeriod", 1, ReconciliationBreakCategory.TimingMismatch, "outside the statement period")]
    [InlineData("Unsupported", 1, ReconciliationBreakCategory.ClassificationGap, "not enough to compare")]
    [InlineData("Unsupported", 2, ReconciliationBreakCategory.ClassificationGap, "not enough to compare")]
    [InlineData("Unsupported", 3, ReconciliationBreakCategory.ClassificationGap, "not enough to compare")]
    [InlineData("IdentityConflict", 3, ReconciliationBreakCategory.ClassificationGap, "differ in type or symbol")]
    [InlineData("UnverifiedAmount", 3, ReconciliationBreakCategory.ClassificationGap, "zero was reported")]
    [InlineData("UnverifiedFee", 3, ReconciliationBreakCategory.ClassificationGap, "amounts and dates agree")]
    [InlineData("UnverifiedType", 3, ReconciliationBreakCategory.ClassificationGap, "amounts and dates agree")]
    [InlineData("TimingDifference", 3, ReconciliationBreakCategory.TimingMismatch, "dates differ")]
    [InlineData("AmountDifference", 3, ReconciliationBreakCategory.CashMismatch, "Broker minus statement is -1 USD")]
    public void CaseFactory_StatesOnlyWhatTheClassificationSupports(string classification, int sides, ReconciliationBreakCategory category, string finding)
    {
        decimal? difference = classification switch { "AmountDifference" => -1m, "UnverifiedFee" or "UnverifiedType" or "TimingDifference" => 0m, _ => null };
        var row = new BrokerStatementCashRowDto("row-1", classification, "Basis",
            (sides & 1) == 0 ? null : new("tx-1", "FEE", "USD", -10m, End, SourceRow: 3),
            (sides & 2) == 0 ? null : new("tx-1", "FEE", "USD", -10m + (difference ?? 0m), End), difference, "Check.");

        var item = BrokerStatementCashCaseFactory.Create(CaseFactoryScope, Review(row), row, _clock.Now, Actor)!;

        item.Category.Should().Be(category);
        item.Reason.Should().Contain(finding);
        if (!classification.EndsWith("Only", StringComparison.Ordinal))
            item.Reason.Should().NotContain("no matching entry");
        var measure = item.Measures.Should().ContainSingle().Which;
        measure.Variance.Should().Be(difference);
        if (difference is null)
            measure.UnavailableReason.Should().Contain(finding);
        (ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item) is null).Should().Be(classification == "AmountDifference");
    }

    private static readonly BrokerCashScope CaseFactoryScope = new(Tenant, Company,
        new("run-1", Guid.NewGuid(), "fund-1", Guid.NewGuid(), Guid.NewGuid(), End, Start, End));

    private BrokerStatementCashReviewDto Review(params BrokerStatementCashRowDto[] rows) =>
        new(new("review-1", _clock.Now, _clock.Now, 0, rows.Length), Provider, Guid.NewGuid(), "a", "b", _clock.Now, [], rows);

    [Fact]
    public void CaseFactory_KeepsAmountsInDifferentCurrenciesApart()
    {
        var run = new StatementReconciliationRunAuthorization("run-1", Guid.NewGuid(), "fund-1", Guid.NewGuid(), Guid.NewGuid(), End, Start, End);
        var row = new BrokerStatementCashRowDto("row-1", "CurrencyMismatch", "External transaction ID",
            new("tx-1", "FEE", "USD", -10m, End), new("tx-1", "FEE", "CAD", -10m, End), null, "Verify the currency.");
        var review = new BrokerStatementCashReviewDto(new("review-1", _clock.Now, _clock.Now, 0, 1), Provider, Guid.NewGuid(), "a", "b", _clock.Now, [], [row]);

        var item = BrokerStatementCashCaseFactory.Create(new(Tenant, Company, run), review, row, _clock.Now, Actor)!;

        item.Measures!.Select(measure => measure.Unit).Should().Equal("USD", "CAD");
        item.Measures.Should().OnlyContain(measure => measure.Variance == null && measure.UnavailableReason != null);
        item.Reason.Should().NotContain("minus");
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item).Should().NotBeNull();
    }
}
