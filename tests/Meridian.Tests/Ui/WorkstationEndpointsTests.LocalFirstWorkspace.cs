using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Local-first personal workspace exchange: installation identity, revision-checked changes,
/// conflict refusal, idempotent retries after a lost acknowledgment, restart-safe resume, and
/// cross-installation isolation. Deterministic: controlled clock, synthetic items, no sleeps.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    private const string HostIdentityPath = "/api/workstation/host-identity";
    private const string WorkspacePath = "/api/workstation/operator/workspace";
    private const string Operator = "tenant-test|tenant-test|ops-user";

    private static string NewDataRoot()
        => Path.Combine(Path.GetTempPath(), "meridian-tests", "local-first", Guid.NewGuid().ToString("N"));

    private static FileInstallationIdentityStore NewIdentity(string dataRoot, string? environment = "research", TimeProvider? clock = null)
        => new(dataRoot, environment, NullLogger<FileInstallationIdentityStore>.Instance, clock);

    private static (FileInstallationIdentityStore Identity, FilePersonalWorkspaceStore Store) NewWorkspace(string dataRoot, TimeProvider? clock = null)
    {
        var identity = NewIdentity(dataRoot, clock: clock);
        return (identity, new FilePersonalWorkspaceStore(dataRoot, identity, NullLogger<FilePersonalWorkspaceStore>.Instance, clock));
    }

    private static PersonalWorkspaceChangeRequest Layout(
        string installationId,
        string changeId,
        long? baseRevision,
        string name = "Month-End Close",
        string content = "token-a",
        string device = "device-a",
        bool deleted = false)
        => new(changeId, PersonalWorkspaceItemKinds.SavedLayout, baseRevision, deleted, deleted ? null : name, deleted ? null : content, device, installationId);

    [Fact]
    public async Task InstallationIdentity_IsStableAcrossRestartsAndReportsTheDeclaredEnvironment()
    {
        var dataRoot = NewDataRoot();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));

        var first = await NewIdentity(dataRoot, " Research ", clock).GetAsync();
        clock.Advance(TimeSpan.FromDays(3));
        var afterRestart = await NewIdentity(dataRoot, "research", clock).GetAsync();

        first.InstallationId.Should().StartWith("inst-");
        afterRestart.InstallationId.Should().Be(first.InstallationId, "a restart at the same data root is the same installation");
        afterRestart.InstallationCreatedAt.Should().Be(first.InstallationCreatedAt);
        afterRestart.EnvironmentClassification.Should().Be(InstallationEnvironmentVocabulary.Research);
        afterRestart.EnvironmentDeclared.Should().BeTrue();
        afterRestart.ClonedFromInstallationId.Should().BeNull();
        afterRestart.WorkspaceSyncProtocolVersion.Should().Be(FileInstallationIdentityStore.WorkspaceSyncProtocolVersion);

        var undeclared = await NewIdentity(dataRoot, null).GetAsync();
        undeclared.EnvironmentClassification.Should().Be(InstallationEnvironmentVocabulary.Unclassified);
        undeclared.EnvironmentDeclared.Should().BeFalse();
        (await NewIdentity(dataRoot, "prod-ish").GetAsync()).EnvironmentClassification
            .Should().Be(InstallationEnvironmentVocabulary.Unclassified, "an unrecognised classification is never guessed");
    }

    [Fact]
    public async Task InstallationIdentity_CopiedDataRootIsReidentifiedAndDoesNotInheritTheEnvironment()
    {
        // Fixture G: a production data root is copied to build a research environment.
        var production = NewDataRoot();
        var original = await NewIdentity(production, InstallationEnvironmentVocabulary.Production).GetAsync();

        var copy = NewDataRoot();
        Directory.CreateDirectory(Path.Combine(copy, "installation"));
        File.Copy(Path.Combine(production, "installation", "identity.json"), Path.Combine(copy, "installation", "identity.json"));

        var copied = await NewIdentity(copy, environment: null).GetAsync();

        copied.InstallationId.Should().NotBe(original.InstallationId);
        copied.ClonedFromInstallationId.Should().Be(original.InstallationId);
        copied.EnvironmentClassification.Should().Be(InstallationEnvironmentVocabulary.Unclassified,
            "the classification is the copy's own configuration, never carried with the data");
        (await NewIdentity(copy, environment: null).GetAsync()).InstallationId.Should().Be(copied.InstallationId, "the new identity is then stable");
        (await NewIdentity(production, InstallationEnvironmentVocabulary.Production).GetAsync()).InstallationId.Should().Be(original.InstallationId);
    }

    [Fact]
    public async Task InstallationIdentity_CorruptFileFailsClosedInsteadOfMintingANewIdentity()
    {
        var dataRoot = NewDataRoot();
        var minted = await NewIdentity(dataRoot).GetAsync();
        var path = Path.Combine(dataRoot, "installation", "identity.json");
        await File.WriteAllTextAsync(path, "{ not json");

        var act = () => NewIdentity(dataRoot).GetAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await File.ReadAllTextAsync(path)).Should().Be("{ not json", "the damaged file is left for the administrator");
        minted.InstallationId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PersonalWorkspace_StoresPanelWorkspacesUnreadAndRefusesUnknownKinds()
    {
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installationId = (await identity.GetAsync()).InstallationId;
        // A workspace written by a newer client is stored as it is; the host has no opinion on it.
        const string content = "{\"schemaVersion\":9,\"workspaceId\":\"ws\"}";
        var change = Layout(installationId, "change-panel", null, "Research", content) with { Kind = PersonalWorkspaceItemKinds.PanelWorkspace };

        var saved = await store.ApplyAsync(Operator, "ws", change);

        saved.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        saved.Item!.Content.Should().Be(content);
        saved.Item.Kind.Should().Be(PersonalWorkspaceItemKinds.PanelWorkspace);
        var act = () => store.ApplyAsync(Operator, "other", change with { ChangeId = "change-other", Kind = "order-ticket" });
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PersonalWorkspace_ConcurrentEditsFromTheSameRevisionConflictAndNothingIsOverwritten()
    {
        // Fixture B: two devices start from the same revision and both change the same saved layout.
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installation = (await identity.GetAsync()).InstallationId;
        for (var index = 1; index <= 9; index++)
        {
            (await store.ApplyAsync(Operator, $"filler-{index}", Layout(installation, $"seed-{index}", 0, name: $"Filler {index}"))).Outcome
                .Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        }

        var created = await store.ApplyAsync(Operator, "layout-close", Layout(installation, "create", 0, content: "token-original"));
        created.Item!.Revision.Should().Be(10);

        var deviceA = await store.ApplyAsync(Operator, "layout-close",
            Layout(installation, "edit-a", 10, content: "token-aapl", device: "device-a"));
        var deviceB = await store.ApplyAsync(Operator, "layout-close",
            Layout(installation, "edit-b", 10, content: "token-msft", device: "device-b"));

        deviceA.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        deviceA.Item!.Revision.Should().Be(11);
        deviceB.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Conflict, "device B edited revision 10, which has moved on");
        deviceB.Item!.Content.Should().Be("token-aapl", "the conflict hands back the current version so the client can keep both");
        deviceB.Watermark.Should().Be(11);

        var all = await store.ListAsync(Operator, 0);
        all.Items.Single(item => item.ItemId == "layout-close").Content.Should().Be("token-aapl");
        all.Watermark.Should().Be(11, "a refused change consumes no revision");

        // Device B resolves by rebasing onto revision 11 explicitly.
        var resolved = await store.ApplyAsync(Operator, "layout-close", Layout(installation, "edit-b-rebased", 11, content: "token-msft"));
        resolved.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        resolved.Item!.Revision.Should().Be(12);
    }

    [Fact]
    public async Task PersonalWorkspace_RetryAfterALostAcknowledgmentReturnsTheRecordedOutcome()
    {
        // Fixture E: the host accepted the change but the response never reached the client.
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installation = (await identity.GetAsync()).InstallationId;
        var change = Layout(installation, "change-lost-ack", 0, content: "token-a");

        var accepted = await store.ApplyAsync(Operator, "layout-1", change);
        // A different device edits afterwards, so a blind re-apply would now look like a conflict.
        await store.ApplyAsync(Operator, "layout-1", Layout(installation, "later-edit", accepted.Item!.Revision, content: "token-b", device: "device-b"));

        var retried = await store.ApplyAsync(Operator, "layout-1", change);

        retried.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.AlreadyApplied);
        retried.Item!.Content.Should().Be("token-b", "the retry did not re-apply the old content over the later edit");
        (await store.ListAsync(Operator, 0)).Watermark.Should().Be(2);

        var reused = () => store.ApplyAsync(Operator, "layout-2", change);
        await reused.Should().ThrowAsync<ArgumentException>("a change id names one change to one item");

        // The same id carrying different content is a client defect, not a retry: refused, never
        // answered with the host's version as if the client's edit had been applied.
        var altered = () => store.ApplyAsync(Operator, "layout-1", change with { Content = "token-c" });
        (await altered.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("ChangeId");
        (await store.ListAsync(Operator, 0)).Items.Single().Content.Should().Be("token-b");
    }

    [Fact]
    public async Task PersonalWorkspace_InterruptedTransferResumesWithExactlyOneRevisionPerChange()
    {
        // Fixture D: 100 synthetic items; the client is interrupted after 40 were durably accepted,
        // restarts (new store instances over the same files) and re-sends everything from its outbox.
        var dataRoot = NewDataRoot();
        var (identity, store) = NewWorkspace(dataRoot);
        var installation = (await identity.GetAsync()).InstallationId;
        var changes = Enumerable.Range(1, 100)
            .Select(index => (ItemId: $"layout-{index:D3}", Change: Layout(installation, $"change-{index:D3}", 0, name: $"Layout {index}", content: $"token-{index}")))
            .ToArray();

        foreach (var (itemId, change) in changes.Take(40))
        {
            await store.ApplyAsync(Operator, itemId, change);
        }

        var checkpoint = (await store.ListAsync(Operator, 0)).Watermark;
        checkpoint.Should().Be(40);

        var (_, restarted) = NewWorkspace(dataRoot);
        var outcomes = new List<string>();
        foreach (var (itemId, change) in changes)
        {
            outcomes.Add((await restarted.ApplyAsync(Operator, itemId, change)).Outcome);
        }

        outcomes.Take(40).Should().OnlyContain(outcome => outcome == PersonalWorkspaceChangeOutcomes.AlreadyApplied);
        outcomes.Skip(40).Should().OnlyContain(outcome => outcome == PersonalWorkspaceChangeOutcomes.Applied);
        var final = await restarted.ListAsync(Operator, 0);
        final.Items.Should().HaveCount(100);
        final.Items.Select(item => item.ItemId).Should().OnlyHaveUniqueItems();
        final.Items.Select(item => item.Revision).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Enumerable.Range(1, 100).Select(value => (long)value));
        final.Watermark.Should().Be(100);

        var incremental = await restarted.ListAsync(Operator, checkpoint);
        incremental.Since.Should().Be(40);
        incremental.Items.Should().HaveCount(60, "a client resuming from its checkpoint receives only what it has not applied");
    }

    [Fact]
    public async Task PersonalWorkspace_DeletionLeavesATombstoneAndAStaleEditAfterDeletionConflicts()
    {
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installation = (await identity.GetAsync()).InstallationId;
        await store.ApplyAsync(Operator, "layout-1", Layout(installation, "create", 0));

        var deleted = await store.ApplyAsync(Operator, "layout-1", Layout(installation, "delete", 1, deleted: true));
        deleted.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        deleted.Item!.Deleted.Should().BeTrue();
        deleted.Item.Content.Should().BeNull();

        var since = await store.ListAsync(Operator, 1);
        since.Items.Should().ContainSingle(item => item.ItemId == "layout-1" && item.Deleted, "other devices learn of the deletion");

        var staleEdit = await store.ApplyAsync(Operator, "layout-1", Layout(installation, "offline-edit", 1, content: "token-edited-offline", device: "laptop"));
        staleEdit.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Conflict, "an edit made offline to a since-deleted layout is not silently resurrected or lost");

        (await store.ApplyAsync(Operator, "layout-1", Layout(installation, "delete-again", 1, deleted: true))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.AlreadyApplied);
        (await store.ApplyAsync(Operator, "never-held", Layout(installation, "delete-unknown", 0, deleted: true))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.AlreadyApplied);
    }

    [Fact]
    public async Task PersonalWorkspace_PrunedTombstonesForceAFullSnapshotForAnOldWatermark()
    {
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installation = (await identity.GetAsync()).InstallationId;
        await store.ApplyAsync(Operator, "keeper", Layout(installation, "keeper", 0, name: "Keeper"));
        var deletions = FilePersonalWorkspaceStore.MaxTombstonesPerOperator + 5;
        for (var index = 0; index < deletions; index++)
        {
            var created = await store.ApplyAsync(Operator, $"temp-{index}", Layout(installation, $"c-{index}", 0, name: $"Temp {index}"));
            await store.ApplyAsync(Operator, $"temp-{index}", Layout(installation, $"d-{index}", created.Item!.Revision, deleted: true));
        }

        var stale = await store.ListAsync(Operator, since: 2);

        stale.Since.Should().Be(0, "the watermark predates pruned tombstones, so the answer is a full snapshot");
        stale.Items.Should().ContainSingle().Which.ItemId.Should().Be("keeper");
        var current = await store.ListAsync(Operator, stale.Watermark);
        current.Since.Should().Be(stale.Watermark);
        current.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task PersonalWorkspace_ChangeAddressedToAnotherInstallationIsRefusedWithoutWriting()
    {
        // A laptop bound to the production installation reaches a copied research host.
        var (identity, store) = NewWorkspace(NewDataRoot());
        await identity.GetAsync();

        var refused = await store.ApplyAsync(Operator, "layout-1", Layout("inst-production-elsewhere", "change-1", 0));

        refused.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.WrongInstallation);
        refused.Item.Should().BeNull();
        (await store.ListAsync(Operator, 0)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task PersonalWorkspace_SurvivesAHostRestartWithItsRevisionCounter()
    {
        var dataRoot = NewDataRoot();
        var (identity, store) = NewWorkspace(dataRoot);
        var installation = (await identity.GetAsync()).InstallationId;
        await store.ApplyAsync(Operator, "layout-1", Layout(installation, "c1", 0));
        await store.ApplyAsync(Operator, "layout-2", Layout(installation, "c2", 0, name: "Second"));

        var (restartedIdentity, restarted) = NewWorkspace(dataRoot);
        (await restartedIdentity.GetAsync()).InstallationId.Should().Be(installation);
        var next = await restarted.ApplyAsync(Operator, "layout-3", Layout(installation, "c3", 0, name: "Third"));

        next.Item!.Revision.Should().Be(3, "revisions keep increasing across restarts; they are never reissued");
    }

    [Fact]
    public async Task PersonalWorkspace_StrategyDraftsAreRevisionCheckedAndLimitedSeparatelyFromLayouts()
    {
        var (identity, store) = NewWorkspace(NewDataRoot());
        var installation = (await identity.GetAsync()).InstallationId;
        PersonalWorkspaceChangeRequest Draft(string changeId, long? baseRevision, string content, bool deleted = false)
            => new(changeId, PersonalWorkspaceItemKinds.StrategyDraft, baseRevision, deleted, deleted ? null : "Pair rotation", deleted ? null : content, "device-a", installation);

        // A definition too large for a layout is still an ordinary draft.
        var large = new string('x', FilePersonalWorkspaceStore.MaxContentLength + 1);
        for (var index = 1; index <= FilePersonalWorkspaceStore.MaxLiveStrategyDraftsPerOperator; index++)
        {
            (await store.ApplyAsync(Operator, $"draft-{index}", Draft($"create-{index}", 0, large))).Outcome
                .Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        }

        var overLimit = () => store.ApplyAsync(Operator, "draft-extra", Draft("create-extra", 0, "content"));
        await overLimit.Should().ThrowAsync<ArgumentException>();
        (await store.ApplyAsync(Operator, "layout-1", Layout(installation, "layout-change", 0))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.Applied, "drafts do not use up the room for layouts");

        // At the limit, existing drafts can still be edited, and a stale edit never overwrites.
        (await store.ApplyAsync(Operator, "draft-1", Draft("edit-desktop", 1, "desktop"))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        var stale = await store.ApplyAsync(Operator, "draft-1", Draft("edit-laptop", 1, "laptop"));
        stale.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Conflict);
        stale.Item!.Content.Should().Be("desktop");

        // Finishing one frees its place.
        (await store.ApplyAsync(Operator, "draft-2", Draft("finish-2", 2, "", deleted: true))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
        (await store.ApplyAsync(Operator, "draft-extra", Draft("create-extra-2", 0, "content"))).Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.Applied);
    }

    public static TheoryData<PersonalWorkspaceChangeRequest, string> InvalidWorkspaceChanges => new()
    {
        { new("change-1", "order-ticket", 0, false, "Buy", "token", "device-a", "inst-x"), "Kind" },
        { new("change 1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, "Name", "token", "device-a", "inst-x"), "ChangeId" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, -1, false, "Name", "token", "device-a", "inst-x"), "BaseRevision" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, " ", "token", "device-a", "inst-x"), "Name" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, "Name", new string('x', FilePersonalWorkspaceStore.MaxContentLength + 1), "device-a", "inst-x"), "Content" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, "Name", "tok\u0000en", "device-a", "inst-x"), "Content" },
        { new("change-1", PersonalWorkspaceItemKinds.StrategyDraft, 0, false, "Name", new string('x', FilePersonalWorkspaceStore.MaxStrategyDraftContentLength + 1), "device-a", "inst-x"), "Content" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, "Name", "token", "device a", "inst-x"), "DeviceId" },
        { new("change-1", PersonalWorkspaceItemKinds.SavedLayout, 0, false, "Name", "token", "device-a", " "), "ExpectedInstallationId" }
    };

    [Theory]
    [MemberData(nameof(InvalidWorkspaceChanges))]
    public async Task PersonalWorkspace_RejectsMalformedChangesWithoutWriting(PersonalWorkspaceChangeRequest request, string field)
    {
        var (_, store) = NewWorkspace(NewDataRoot());

        var act = () => store.ApplyAsync(Operator, "layout-1", request);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be(field);
        (await store.ListAsync(Operator, 0)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task MapWorkstationEndpoints_LocalFirstWorkspace_FollowsTheOperatorAcrossDevicesAndStaysPrivate()
    {
        var (identity, store) = NewWorkspace(NewDataRoot());
        await using var alice = await CreateAppAsync(services =>
            {
                services.AddSingleton<IInstallationIdentityProvider>(identity);
                services.AddSingleton<IPersonalWorkspaceStore>(store);
            },
            currentUserPermissions: UserPermission.ViewTrades, currentUserName: "alice");
        await using var bob = await CreateAppAsync(services =>
            {
                services.AddSingleton<IInstallationIdentityProvider>(identity);
                services.AddSingleton<IPersonalWorkspaceStore>(store);
            },
            currentUserPermissions: UserPermission.ViewTrades, currentUserName: "bob");
        var aliceClient = alice.GetTestClient();
        var bobClient = bob.GetTestClient();

        var host = await aliceClient.GetFromJsonAsync<HostIdentityDto>(HostIdentityPath, ServerJsonOptions);
        host!.EnvironmentClassification.Should().Be(InstallationEnvironmentVocabulary.Research);
        var bobHost = await bobClient.GetFromJsonAsync<HostIdentityDto>(HostIdentityPath, ServerJsonOptions);
        host.OperatorWorkspaceFingerprint.Should().StartWith("op-");
        bobHost!.OperatorWorkspaceFingerprint.Should().NotBe(host.OperatorWorkspaceFingerprint,
            "a shared browser must be able to tell that another operator signed in");
        bobHost.InstallationId.Should().Be(host.InstallationId);

        var put = await aliceClient.PutAsJsonAsync($"{WorkspacePath}/items/layout-close",
            Layout(host.InstallationId, "change-1", 0, content: "token-desktop"), ServerJsonOptions);
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var applied = await put.Content.ReadFromJsonAsync<PersonalWorkspaceChangeResultDto>(ServerJsonOptions);
        applied!.Outcome.Should().Be(PersonalWorkspaceChangeOutcomes.Applied);

        // The same operator's laptop pulls it ...
        var laptop = await aliceClient.GetFromJsonAsync<PersonalWorkspaceSnapshotDto>($"{WorkspacePath}?since=0", ServerJsonOptions);
        laptop!.InstallationId.Should().Be(host.InstallationId);
        laptop.Items.Should().ContainSingle(item => item.ItemId == "layout-close" && item.Content == "token-desktop");

        // ... and another operator sees nothing of it.
        var other = await bobClient.GetFromJsonAsync<PersonalWorkspaceSnapshotDto>(WorkspacePath, ServerJsonOptions);
        other!.Items.Should().BeEmpty();

        // A change alice's browser was still sending when bob signed in never lands in bob's workspace.
        var misdirected = await bobClient.PutAsJsonAsync($"{WorkspacePath}/items/draft-1",
            new PersonalWorkspaceChangeRequest("change-late", PersonalWorkspaceItemKinds.StrategyDraft, 0, false, "Alice's idea", "content",
                "device-a", host.InstallationId, host.OperatorWorkspaceFingerprint), ServerJsonOptions);
        (await misdirected.Content.ReadFromJsonAsync<PersonalWorkspaceChangeResultDto>(ServerJsonOptions))!.Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.WrongOperator);
        var bobAfter = await bobClient.GetFromJsonAsync<PersonalWorkspaceSnapshotDto>(WorkspacePath, ServerJsonOptions);
        bobAfter!.Items.Should().BeEmpty();
        bobAfter.OperatorWorkspaceFingerprint.Should().Be(bobHost.OperatorWorkspaceFingerprint);

        // A stale laptop edit is an expected conflict outcome, not an HTTP error.
        await aliceClient.PutAsJsonAsync($"{WorkspacePath}/items/layout-close",
            Layout(host.InstallationId, "change-2", 1, content: "token-desktop-2"), ServerJsonOptions);
        var stale = await aliceClient.PutAsJsonAsync($"{WorkspacePath}/items/layout-close",
            Layout(host.InstallationId, "change-3", 1, content: "token-laptop", device: "laptop"), ServerJsonOptions);
        stale.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stale.Content.ReadFromJsonAsync<PersonalWorkspaceChangeResultDto>(ServerJsonOptions))!.Outcome
            .Should().Be(PersonalWorkspaceChangeOutcomes.Conflict);

        var malformed = await aliceClient.PutAsJsonAsync($"{WorkspacePath}/items/layout-close",
            new PersonalWorkspaceChangeRequest("change-4", "order-ticket", 2, false, "x", "y", null, host.InstallationId), ServerJsonOptions);
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
