using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string OperatorWorklistsPath = "/api/workstation/operator/worklists";

    [Fact]
    public async Task MapWorkstationEndpoints_OperatorWorklists_SaveReviseAndApplyToTheInboxWithoutChangingIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "operator-worklists", Guid.NewGuid().ToString("N"));
        var store = new FileOperatorWorklistStore(root, NullLogger<FileOperatorWorklistStore>.Instance);
        var inbox = await SeedWorklistInboxAsync();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IOperatorWorklistStore>(store);
            services.AddSingleton<IOperatorInboxService>(inbox);
        }, currentUserPermissions: UserPermission.ViewDirectLending, currentUserName: "alice");
        var client = app.GetTestClient();

        using (var catalog = await ReadJsonAsync(client, OperatorWorklistsPath))
        {
            var ids = catalog.RootElement.GetProperty("worklists").EnumerateArray()
                .Select(static item => item.GetProperty("worklistId").GetString()).ToArray();
            ids.Should().Contain("builtin-needs-attention");
            catalog.RootElement.GetProperty("options").GetProperty("kinds").EnumerateArray()
                .Select(static kind => kind.GetString()).Should().Contain("ReconciliationBreak");
        }

        var create = await client.PostAsJsonAsync(OperatorWorklistsPath, new OperatorWorklistSaveRequest(
            "Lending breaks",
            null,
            new OperatorWorklistCriteriaDto(Kinds: ["ReconciliationBreak"], Sort: "Oldest")), ServerJsonOptions);
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await create.Content.ReadFromJsonAsync<OperatorWorklistDto>(ServerJsonOptions);
        created!.Revision.Should().Be(1);

        using (var applied = await ReadJsonAsync(client, $"{OperatorWorklistsPath}/{created.WorklistId}/items"))
        {
            applied.RootElement.GetProperty("visibleInboxCount").GetInt32().Should().Be(3);
            applied.RootElement.GetProperty("items").EnumerateArray()
                .Select(static item => item.GetProperty("workItemId").GetString())
                .Should().Equal("wl-break-old", "wl-break-new");
            applied.RootElement.GetProperty("criteria")[0].GetProperty("excludedCount").GetInt32().Should().Be(1);
        }

        // A revision based on a stale read is refused with the current revision.
        var stale = await client.PutAsJsonAsync($"{OperatorWorklistsPath}/{created.WorklistId}", new OperatorWorklistSaveRequest(
            "Lending breaks", null, new OperatorWorklistCriteriaDto(Kinds: ["ReconciliationBreak"]), ExpectedRevision: 0), ServerJsonOptions);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await stale.Content.ReadFromJsonAsync<OperatorWorklistProblemDto>(ServerJsonOptions);
        problem!.Code.Should().Be("stale_revision");
        problem.CurrentRevision.Should().Be(1);

        // The saved revision reaches the evaluated worklist.
        var revise = await client.PutAsJsonAsync($"{OperatorWorklistsPath}/{created.WorklistId}", new OperatorWorklistSaveRequest(
            "Lending breaks", null,
            new OperatorWorklistCriteriaDto(Kinds: ["ReconciliationBreak"], MinimumTone: OperatorWorkItemToneDto.Critical),
            ExpectedRevision: 1), ServerJsonOptions);
        revise.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var applied = await ReadJsonAsync(client, $"{OperatorWorklistsPath}/{created.WorklistId}/items"))
        {
            applied.RootElement.GetProperty("revision").GetInt64().Should().Be(2);
            applied.RootElement.GetProperty("items").EnumerateArray()
                .Select(static item => item.GetProperty("workItemId").GetString())
                .Should().Equal("wl-break-old");
        }

        (await client.DeleteAsync($"{OperatorWorklistsPath}/{created.WorklistId}?expectedRevision=2"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync($"{OperatorWorklistsPath}/{created.WorklistId}/items"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Saving, applying and deleting a worklist never touched a work item.
        (await inbox.GetItemsAsync()).Select(static item => (item.WorkItemId, item.Tone)).Should().BeEquivalentTo(
        [
            ("wl-break-old", OperatorWorkItemToneDto.Critical),
            ("wl-break-new", OperatorWorkItemToneDto.Warning),
            ("wl-gap", OperatorWorkItemToneDto.Warning),
            ("wl-book-close", OperatorWorkItemToneDto.Critical)
        ]);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_OperatorWorklists_NeverShowAnItemTheInboxWithholds()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "operator-worklists", Guid.NewGuid().ToString("N"));
        var store = new FileOperatorWorklistStore(root, NullLogger<FileOperatorWorklistStore>.Instance);
        var inbox = await SeedWorklistInboxAsync();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IOperatorWorklistStore>(store);
            services.AddSingleton<IOperatorInboxService>(inbox);
        }, currentUserPermissions: UserPermission.ViewDirectLending, currentUserName: "alice");
        var client = app.GetTestClient();

        // The ledger-book period-close item needs ManageDirectLending; naming its kind does not reveal it.
        var preview = await client.PostAsJsonAsync($"{OperatorWorklistsPath}/preview", new OperatorWorklistPreviewRequest(
            new OperatorWorklistCriteriaDto(Kinds: ["LedgerPeriodClose"])), ServerJsonOptions);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await preview.Content.ReadFromJsonAsync<OperatorWorklistResultDto>(ServerJsonOptions);
        result!.Items.Should().BeEmpty();
        result.VisibleInboxCount.Should().Be(3);

        // Previewing saves nothing.
        (await store.ListAsync("tenant-test|tenant-test|alice")).Should().BeEmpty();

        var invalid = await client.PostAsJsonAsync($"{OperatorWorklistsPath}/preview", new OperatorWorklistPreviewRequest(
            new OperatorWorklistCriteriaDto(MaxAgeHours: -5)), ServerJsonOptions);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalid.Content.ReadFromJsonAsync<OperatorWorklistProblemDto>(ServerJsonOptions))!.Code.Should().Be("invalid_criteria");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_OperatorWorklists_AreNotVisibleToAnotherOperator()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "operator-worklists", Guid.NewGuid().ToString("N"));
        var store = new FileOperatorWorklistStore(root, NullLogger<FileOperatorWorklistStore>.Instance);
        var inbox = await SeedWorklistInboxAsync();
        var aliceList = await store.CreateAsync("tenant-test|tenant-test|alice", new OperatorWorklistSaveRequest(
            "Alice only", null, new OperatorWorklistCriteriaDto()));
        await using var bob = await CreateAppAsync(services =>
        {
            services.AddSingleton<IOperatorWorklistStore>(store);
            services.AddSingleton<IOperatorInboxService>(inbox);
        }, currentUserPermissions: UserPermission.ViewDirectLending, currentUserName: "bob");
        var client = bob.GetTestClient();

        using (var catalog = await ReadJsonAsync(client, OperatorWorklistsPath))
        {
            catalog.RootElement.GetProperty("worklists").EnumerateArray()
                .Should().OnlyContain(static item => item.GetProperty("isBuiltIn").GetBoolean());
        }

        (await client.GetAsync($"{OperatorWorklistsPath}/{aliceList.WorklistId}/items")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{OperatorWorklistsPath}/{aliceList.WorklistId}?expectedRevision=1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await store.ListAsync("tenant-test|tenant-test|alice")).Should().ContainSingle();
    }

    private static async Task<InMemoryOperatorInboxService> SeedWorklistInboxAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var inbox = new InMemoryOperatorInboxService();
        await inbox.UpsertItemAsync(new OperatorWorkItemDto("wl-break-old", OperatorWorkItemKindDto.ReconciliationBreak,
            "Loan cash break", "Cash differs by 120.00", OperatorWorkItemToneDto.Critical, now.AddHours(-5), Workspace: "Accounting"));
        await inbox.UpsertItemAsync(new OperatorWorkItemDto("wl-break-new", OperatorWorkItemKindDto.ReconciliationBreak,
            "Loan position break", "Units differ by 3", OperatorWorkItemToneDto.Warning, now.AddHours(-1), Workspace: "Accounting"));
        await inbox.UpsertItemAsync(new OperatorWorkItemDto("wl-gap", OperatorWorkItemKindDto.RunEvidenceGap,
            "Missing evidence", "Run evidence is stale", OperatorWorkItemToneDto.Warning, now.AddHours(-2), Workspace: "Strategy"));
        await inbox.UpsertItemAsync(new OperatorWorkItemDto("wl-book-close", OperatorWorkItemKindDto.LedgerPeriodClose,
            "Sign off November", "Book close awaits sign-off", OperatorWorkItemToneDto.Critical, now.AddHours(-3),
            Scope: "ledger-book:11111111-1111-1111-1111-111111111111", RequiredSignoffRole: "Controller"));
        return inbox;
    }
}
