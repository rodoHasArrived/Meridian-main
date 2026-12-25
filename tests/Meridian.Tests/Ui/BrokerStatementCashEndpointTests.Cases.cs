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
