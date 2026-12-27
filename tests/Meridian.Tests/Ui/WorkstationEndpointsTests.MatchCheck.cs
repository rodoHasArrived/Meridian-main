using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

// Once a case's correcting journal is posted, the operator can compare the statement with the books
// again. The result stays on the case as evidence; the case itself never moves because of it.
public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task MatchCheck_KeepsTheResultOnTheCaseOnlyAfterItsJournalIsPosted_AndNeverClosesIt()
    {
        var journals = new AdjustmentJournalFixture();
        var statements = Substitute.For<IReconciliationApiService>();
        var original = (await new StubReconciliationApiService().ReconcileStatementRunAsync(
            "statement-run-1", new StatementRunReconcileRequestDto(), TestReconciliationQueueScope))!;
        StatementMatchingPreviewDto? matching = new(3, 1, false);
        statements.ReconcileStatementRunAsync("run-june", Arg.Any<StatementRunReconcileRequestDto>(), TestReconciliationQueueScope, Arg.Any<CancellationToken>())
            .Returns(_ => original with { MatchingPreview = matching });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            journals.Register(services);
            services.AddSingleton(statements);
        }, currentUserPermissions: UserPermission.ManageDirectLending);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var client = app.GetTestClient();
        var seeded = BuildBankFeeBreak("match-check-fee") with
        {
            FundProfileId = "fund-alpha",
            SourceType = "statement",
            SourceImportId = "run-june",
            SourceBreakId = "source-fee"
        };
        (await repository.CreateIfMissingAsync(TestReconciliationQueueScope, seeded)).Should().BeTrue();
        var item = (await repository.GetByIdAsync(TestReconciliationQueueScope, seeded.BreakId))!;
        var route = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationBreakMatchCheck, "breakId", item.BreakId);

        (await client.PostAsJsonAsync(route, new ReconciliationMatchCheckRequest(item.Version), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "no journal is linked");
        var prepared = await app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
            TestReconciliationQueueScope, AdjustmentRequest(item), "controller-1");
        var linked = prepared.Break;
        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Approved);
        (await client.PostAsJsonAsync(route, new ReconciliationMatchCheckRequest(linked.Version), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "an approved journal is not in the books yet");
        await statements.DidNotReceiveWithAnyArgs().ReconcileStatementRunAsync(default!, default!, default!, default);

        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Posted);
        (await client.PostAsJsonAsync(route, new ReconciliationMatchCheckRequest(linked.Version - 1), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "the operator was looking at an older case");
        var response = await client.PostAsJsonAsync(route, new ReconciliationMatchCheckRequest(linked.Version), ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await response.Content.ReadFromJsonAsync<ReconciliationMatchCheckResultDto>(ServerJsonOptions))!;
        (result.MatchCount, result.BreakCount, result.AgreesWithRetainedRun).Should().Be((3, 1, false));
        var kept = (await repository.GetByIdAsync(TestReconciliationQueueScope, item.BreakId))!;
        kept.EvidenceLinks.Should().ContainSingle(link => link.StartsWith("match-check://run-june?journal=", StringComparison.Ordinal)
            && link.EndsWith("&matched=3&unmatched=1&same=no", StringComparison.Ordinal));
        kept.Status.Should().Be(linked.Status, "a match check never closes a case");
        kept.LifecycleState.Should().Be(linked.LifecycleState);
        kept.Disposition.Should().BeNull();
        (await repository.GetAuditHistoryAsync(TestReconciliationQueueScope, item.BreakId))
            .Should().Contain(entry => entry.EventType == "EvidenceLinked" && entry.Actor == "ops-user" && entry.Note!.Contains("3 matched"));

        // Without current books there is no result, and nothing is recorded.
        matching = null;
        (await client.PostAsJsonAsync(route, new ReconciliationMatchCheckRequest(kept.Version), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await repository.GetByIdAsync(TestReconciliationQueueScope, item.BreakId))!.Version.Should().Be(kept.Version);
    }

    [Fact]
    public async Task MatchCheck_RefusesCallersWhoCannotChangeCases()
    {
        var statements = Substitute.For<IReconciliationApiService>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(statements),
            currentUserPermissions: UserPermission.ViewDirectLending);
        var response = await app.GetTestClient().PostAsJsonAsync(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationBreakMatchCheck, "breakId", "any"), new ReconciliationMatchCheckRequest(1), ServerJsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        statements.ReceivedCalls().Should().BeEmpty();
    }
}
