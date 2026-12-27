using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityFactorRecoveryTests
{
    private static readonly DateOnly October = new(2026, 10, 1);

    [Fact]
    public async Task TwoWriters_BothReachAppendBeforeEitherPersists_OnlySecondIsARestatement()
    {
        var id = Guid.NewGuid();
        var observations = new CoordinatedStore();
        var cases = new InMemorySecurityMasterExceptionCaseStore();
        var first = new SecurityFactorObservationService(observations, cases)
            .RecordAsync(id, October, 0.874m, "first", null, "ops");
        var second = new SecurityFactorObservationService(observations, cases)
            .RecordAsync(id, October, 0.861m, "second", null, "ops");
        await Task.WhenAll(first, second);

        var original = await first;
        var revised = await second;
        original.IsRestatement.Should().BeFalse();
        revised.PriorObservationId.Should().Be(original.Observation.ObservationId);
        revised.PriorFactor.Should().Be(0.874m);
        revised.IsRestatement.Should().BeTrue();
        (await cases.ListAsync(null)).Should().ContainSingle().Which.CaseKey.Should().EndWith(revised.Observation.ObservationId.ToString());
    }

    // Hold writer one before persistence. Let writer two enter, then commit in the specified order
    // and release writer one last. A pre-append read by either writer would see no predecessor.
    private sealed class CoordinatedStore : ISecurityFactorObservationStore
    {
        private readonly InMemorySecurityFactorObservationStore _store = new();
        private readonly TaskCompletionSource _secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstStored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondStored = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
            => _store.ListAsync(securityId, ct);

        public async Task<SecurityFactorObservationRecord> RecordAsync(Guid securityId, DateOnly effectiveDate,
            decimal factor, string source, string? evidenceRef, string actor, CancellationToken ct = default)
        {
            if (source == "first")
            {
                await _secondEntered.Task.WaitAsync(ct);
                var row = await _store.RecordAsync(securityId, effectiveDate, factor, source, evidenceRef, actor, ct);
                _firstStored.SetResult();
                await _secondStored.Task.WaitAsync(ct);
                return row;
            }

            _secondEntered.SetResult();
            await _firstStored.Task.WaitAsync(ct);
            var next = await _store.RecordAsync(securityId, effectiveDate, factor, source, evidenceRef, actor, ct);
            _secondStored.SetResult();
            return next;
        }
    }

    [Fact]
    public async Task InMemory_RecoveryPreservesEvidenceAndDoesNotReopenClosedCases()
    {
        var store = new InMemorySecurityFactorObservationStore();
        var cases = new InMemorySecurityMasterExceptionCaseStore();
        await AssertRecoveryAsync(store, store, cases);
    }

    internal static async Task AssertRecoveryAsync(ISecurityFactorObservationStore writer,
        ISecurityFactorObservationStore reader, ISecurityMasterExceptionCaseStore cases)
    {
        var id = Guid.NewGuid();
        var broken = Substitute.For<ISecurityMasterExceptionCaseStore>();
        broken.EnsureOnceAsync(Arg.Any<Guid>(), Arg.Any<SecurityMasterExceptionObservation>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new IOException("case sink offline")));
        var service = new SecurityFactorObservationService(writer, broken);
        var prior = await service.RecordAsync(id, October, 0.874m, "trustee", "A", "maker");
        await service.RecordAsync(id, October.AddMonths(1), 0.8m, "trustee", "B", "maker");
        var failure = await FluentActions.Invoking(() => service.RecordAsync(id, October, 0.861m, "trustee", "C", "maker"))
            .Should().ThrowAsync<FactorCaseDeliveryException>();
        var committed = failure.Which.Observation;
        var duplicate = await service.RecordAsync(id, October, 0.861m, "trustee", "D", "maker");
        duplicate.IsRestatement.Should().BeFalse();
        var restarted = new SecurityFactorObservationService(reader, cases);
        var page = await restarted.InspectAsync(id, null, 2);
        page!.MissingCases.Should().Be(0);
        page.NextStartId.Should().Be(committed.ObservationId);
        var next = await restarted.InspectAsync(id, page.NextStartId, 2);
        next!.NextStartId.Should().BeNull();
        next.MissingCases.Should().Be(1);
        next.Items.First().Transition.PriorObservationId.Should().Be(prior.Observation.ObservationId);
        next.Items.First().Transition.PriorFactor.Should().Be(0.874m);
        next.Items.Last().Status.Should().Be("NotRequired");
        (await cases.ListAsync(null)).Should().NotContain(c => c.SecurityId == id);
        (await restarted.InspectAsync(Guid.NewGuid(), page.NextStartId, 1)).Should().BeNull();
        (await restarted.RecoverAsync(Guid.NewGuid(), committed.ObservationId)).Should().BeNull();

        var attempts = await Task.WhenAll(restarted.RecoverAsync(id, committed.ObservationId), restarted.RecoverAsync(id, committed.ObservationId));
        attempts.Select(r => r!.CaseStatus).Should().BeEquivalentTo("Opened", "AlreadyRecorded");
        var captured = (await cases.ListAsync(null)).Single(c => c.SecurityId == id);
        captured.SlaDueAt.Should().Be(committed.RecordedAt.AddDays(2));
        captured.Detail.Should().Contain("0.874").And.Contain("0.861");
        await cases.AssignAsync(captured.CaseId, "reviewer");
        await restarted.RecoverAsync(id, committed.ObservationId);
        var assigned = (await cases.ListAsync(null)).Single(c => c.SecurityId == id);
        assigned.Should().Be(captured with { Assignee = "reviewer" });
        await cases.SyncAsync([SecurityFactorObservationService.FactorRestatementCategory], [], DateTimeOffset.UtcNow);
        (await restarted.RecoverAsync(id, committed.ObservationId))!.CaseStatus.Should().Be("AlreadyRecorded");
        (await restarted.InspectAsync(id, page.NextStartId, 1))!.Items.Single().Status.Should().Be("Closed");
        (await cases.ListAsync(null)).Should().ContainSingle(c => c.SecurityId == id);
        var history = await reader.ListAsync(id);
        history.Should().HaveCount(4);
        history[2].Should().Be(committed);
        (await reader.ListEffectiveAsync(id, prior.Observation.RecordedAt)).Should().ContainSingle().Which.Factor.Should().Be(0.874m);
    }

    [Fact]
    public async Task LegacyCalendarCaseKey_AndTiedTimestamps_UseRetainedObservationIdentity()
    {
        var id = Guid.NewGuid();
        var first = new SecurityFactorObservationRecord(Guid.Parse("00000000-0000-0000-0000-000000000001"),
            id, October, 0.874m, "trustee", "A", DateTimeOffset.UnixEpoch, "ops");
        var second = first with { ObservationId = Guid.Parse("00000000-0000-0000-0000-000000000002"), Factor = 0.861m };
        var cases = new InMemorySecurityMasterExceptionCaseStore();
        var legacyKey = $"factor-restatement:{id:D}:2569-10-01:{second.ObservationId:D}";
        await cases.SyncAsync([], [new(legacyKey, SecurityFactorObservationService.FactorRestatementCategory,
            "SM_FACTOR_RESTATED", id, "Error", "Retained", "Original detail", DateTimeOffset.UnixEpoch.AddDays(2))], DateTimeOffset.UnixEpoch);
        var service = new SecurityFactorObservationService(new History([second, first]), cases);

        var page = await service.InspectAsync(id, second.ObservationId, 1);
        page!.Items.Single().Transition.PriorObservationId.Should().Be(first.ObservationId);
        page.Items.Single().Status.Should().Be("Open");
        (await service.RecoverAsync(id, second.ObservationId))!.CaseStatus.Should().Be("AlreadyRecorded");
        (await cases.ListAsync(null)).Should().ContainSingle().Which.CaseKey.Should().Be(legacyKey);
    }

    private sealed class History(IReadOnlyList<SecurityFactorObservationRecord> rows) : ISecurityFactorObservationStore
    {
        public Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult(rows);
        public Task<SecurityFactorObservationRecord> RecordAsync(Guid securityId, DateOnly effectiveDate, decimal factor,
            string source, string? evidenceRef, string actor, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PrecisionLossAndCancellation_DoNotAppend()
    {
        var store = new InMemorySecurityFactorObservationStore();
        var id = Guid.NewGuid();
        await FluentActions.Invoking(() => store.RecordAsync(id, October, 0.1234567890123m, "trustee", null, "ops"))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Invoking(() => store.RecordAsync(id, October, 0m, "trustee", null, "ops", new CancellationToken(true)))
            .Should().ThrowAsync<OperationCanceledException>();
        (await store.ListAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task MissingWireFactorOrDate_CannotBecomeAZeroOrAnAncientPaydown()
    {
        var observations = new InMemorySecurityFactorObservationStore();
        var id = Guid.NewGuid();
        await using var app = await HostAsync(observations, new InMemorySecurityMasterExceptionCaseStore());
        var client = app.GetTestClient();
        var path = $"/api/security-master/{id}/factor-observations";
        var missingFactor = await client.PostAsJsonAsync(path, new { effectiveDate = October, source = "trustee" });
        var missingDate = await client.PostAsJsonAsync(path, new { factor = 0m, source = "trustee" });
        missingFactor.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingDate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await observations.ListAsync(id)).Should().BeEmpty();

        var zero = await client.PostAsJsonAsync(path, new { effectiveDate = October, factor = 0m, source = "trustee" });
        zero.StatusCode.Should().Be(HttpStatusCode.OK);
        (await observations.ListAsync(id)).Should().ContainSingle().Which.Factor.Should().Be(0m);
    }

    [Fact]
    public async Task DeliveryTimeout_ReturnsCommittedId_OperatorCanInspectAndRecoverWithoutAppending()
    {
        var observations = new InMemorySecurityFactorObservationStore();
        var broken = Substitute.For<ISecurityMasterExceptionCaseStore>();
        broken.EnsureOnceAsync(Arg.Any<Guid>(), Arg.Any<SecurityMasterExceptionObservation>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new TaskCanceledException("sink timed out")));
        var id = Guid.NewGuid();
        var path = $"/api/security-master/{id}/factor-observations";
        await observations.RecordAsync(id, October, 0.874m, "trustee", "A", "ops");
        await using var failed = await HostAsync(observations, broken);
        var response = await failed.GetTestClient().PostAsJsonAsync(path, new { effectiveDate = October, factor = 0.861m, source = "trustee" });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var retained = await response.Content.ReadFromJsonAsync<JsonElement>();
        var key = retained.GetProperty("observation").GetProperty("observationId").GetGuid();
        retained.GetProperty("caseStatus").GetString().Should().Be("Unconfirmed");
        var cases = new InMemorySecurityMasterExceptionCaseStore();
        await using var viewer = await HostAsync(observations, cases, UserPermission.ViewSecurityMaster);
        var inspect = viewer.GetTestClient();
        var page = await inspect.GetFromJsonAsync<FactorRecoveryPage>($"{path}/recovery?startId={key}&take=1");
        page!.MissingCases.Should().Be(1);
        page.Items.Single().Transition.Observation.ObservationId.Should().Be(key);
        (await inspect.GetAsync($"{path}/recovery?take=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await inspect.PostAsync($"{path}/recovery/{key}", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await cases.ListAsync(null)).Should().BeEmpty();

        await using var operatorApp = await HostAsync(observations, cases);
        var client = operatorApp.GetTestClient();
        (await client.PostAsync($"{path}/recovery/{Guid.NewGuid()}", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var expected in new[] { "Opened", "AlreadyRecorded" })
        {
            var replay = await client.PostAsync($"{path}/recovery/{key}", null);
            replay.StatusCode.Should().Be(HttpStatusCode.OK);
            (await replay.Content.ReadFromJsonAsync<SecurityFactorObservationResult>())!.CaseStatus.Should().Be(expected);
        }

        (await observations.ListAsync(id)).Should().HaveCount(2);
        var review = (await cases.ListAsync(null)).Should().ContainSingle().Which;
        var checkedPage = await inspect.GetFromJsonAsync<FactorRecoveryPage>($"{path}/recovery?startId={key}");
        checkedPage!.MissingCases.Should().Be(0);
        checkedPage.Items.Single().CaseId.Should().Be(review.CaseId);
    }

    [Fact]
    public async Task History_ExplainsPaydownAgainstReportedValue_EvenWithoutTerms_AndRetainsAgreement()
    {
        var id = Guid.NewGuid();
        var november = October.AddMonths(1);
        var december = October.AddMonths(2);
        var terms = JsonSerializer.SerializeToElement(new
        {
            termsFormat = "flat",
            factorScheduleEntries = new[] { new { asOfDate = October, factor = 0.90m }, new { asOfDate = december, factor = 0.7m } }
        });
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, "StructuredCredit",
            SecurityStatusDto.Active, "Pool", "USD", JsonSerializer.SerializeToElement(new { }), terms, [], [], 1, DateTimeOffset.UnixEpoch, null));
        CorporateActionDto Paydown(DateOnly date, decimal value) => new(Guid.NewGuid(), id, CorporateActionEventTypes.PrincipalPaydown,
            date.AddDays(-5), date, null, null, null, null, null, null, null, null, null,
            Payload: JsonSerializer.SerializeToElement(new { postPaydownFactor = value }));
        var paydown = Paydown(november, 0.84m);
        query.GetCorporateActionsAsync(id, Arg.Any<CancellationToken>()).Returns(new[] { Paydown(October, 0.88m), paydown });
        var observations = new InMemorySecurityFactorObservationStore();
        var october = await observations.RecordAsync(id, October, 0.861m, "trustee", "A", "ops");
        await observations.RecordAsync(id, november, 0.83m, "trustee", "B", "ops");
        await observations.RecordAsync(id, december, 0.7m, "trustee", "C", "ops");
        await using var host = await HostAsync(observations, new InMemorySecurityMasterExceptionCaseStore(), UserPermission.ViewSecurityMaster, query);

        var history = await host.GetTestClient().GetFromJsonAsync<SecurityFactorHistoryDto>($"/api/security-master/{id}/factor-history");

        var days = history!.Reconciliation;
        days.Select(d => d.Outcome).Should().Equal("Conflict", "Conflict", "Agreement");
        days[0].Observation.Should().Be(new SecurityFactorLineage(october.ObservationId, "trustee", "A", october.RecordedAt));
        days[0].Candidates.Select(c => c.DifferenceFromSelected).Should().Equal(0m, 0.019m, 0.039m);
        days[1].Candidates.Should().HaveCount(2);
        days[1].Candidates.Single(c => c.Point.CorpActId == paydown.CorpActId).DifferenceFromSelected.Should().Be(0.01m);
        SecurityFactorDriftAnalyzer.Analyze(history, "Pool")!.Dates.Should().ContainSingle().Which.AsOfDate.Should().Be(October);
    }

    private static async Task<WebApplication> HostAsync(ISecurityFactorObservationStore store, ISecurityMasterExceptionCaseStore cases,
        UserPermission permission = UserPermission.ModifySecurityMaster, ISecurityMasterQueryService? query = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(query ?? Substitute.For<ISecurityMasterQueryService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(cases);
        builder.Services.AddSingleton(new SecurityMasterExceptionCaseSync(cases, Substitute.For<ISecurityMasterConflictService>()));
        builder.Services.AddSingleton<SecurityFactorObservationService>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "ops";
            await next();
        });
        app.MapSecurityMasterEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
