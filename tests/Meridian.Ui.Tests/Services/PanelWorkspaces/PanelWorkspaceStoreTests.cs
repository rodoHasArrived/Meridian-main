using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Xunit;

namespace Meridian.Ui.Tests.Services.PanelWorkspaces;

public sealed class PanelWorkspaceStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("panel-workspaces-").FullName;
    private readonly FakeHost _host = new();

    private PanelWorkspaceStore Store(string device = "a") => new(_host, Path.Combine(_directory, $"{device}.json"));

    private static PanelWorkspaceDocument Document(string name, string id = "ws") => PanelWorkspaceEditor.Create(id, name);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ASavedWorkspace_ReopensFromDisk_AndReachesAnotherDevice()
    {
        (await Store().SaveAsync(Document("One"), null)).Should().Be(PanelWorkspaceSaveOutcome.Saved);

        (await Store().SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.Synced);
        var other = Store("b");
        await other.SyncAsync();

        (await other.ListAsync()).Single().Should().Be((await Store().ListAsync()).Single());
        PanelWorkspaceCodec.Decode((await other.ListAsync()).Single().Content).Document!.Name.Should().Be("One");
    }

    [Fact]
    public async Task Saving_RefusesWhenTheSavedCopyMovedOn()
    {
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        (await store.SaveAsync(Document("Two"), null)).Should().Be(PanelWorkspaceSaveOutcome.ChangedElsewhere);
        (await store.ListAsync()).Single().Name.Should().Be("One");
        (await store.SaveAsync(Document("Two"), null, replace: true)).Should().Be(PanelWorkspaceSaveOutcome.Saved);
    }

    [Fact]
    public async Task AWorkspaceEditedInTwoPlaces_IsKeptAsTwo()
    {
        var (a, b) = await TwoDevicesAsync();
        await a.SaveAsync(Document("From A"), (await a.ListAsync()).Single().Content);
        await b.SaveAsync(Document("From B"), (await b.ListAsync()).Single().Content);

        await a.SyncAsync();
        var status = await b.SyncAsync();
        await a.SyncAsync();

        status.Notices.Should().ContainSingle().Which.Should().Contain("also changed on another device");
        (await b.ListAsync()).Select(static entry => entry.Name).Should().BeEquivalentTo("From A", "From B (conflict copy)");
        (await a.ListAsync()).Select(static entry => entry.Name).Should().BeEquivalentTo("From A", "From B (conflict copy)");
    }

    [Fact]
    public async Task DeletingAndEditingInTwoPlaces_NeverLosesTheEdit()
    {
        var (a, b) = await TwoDevicesAsync();
        await a.DeleteAsync("ws");
        await b.SaveAsync(Document("Edited"), (await b.ListAsync()).Single().Content);
        await b.SyncAsync();
        var status = await a.SyncAsync();
        (await a.ListAsync()).Single().Name.Should().Be("Edited");
        status.Notices.Single().Should().Contain("so it was kept");

        await a.DeleteAsync("ws");
        await b.SaveAsync(Document("Edited again"), (await b.ListAsync()).Single().Content);
        await a.SyncAsync();
        await b.SyncAsync();
        (await b.ListAsync()).Single().Name.Should().Be("Edited again (conflict copy)");
    }

    [Fact]
    public async Task ALostAcknowledgment_IsRetriedWithoutDuplicating()
    {
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        _host.LoseNextAcknowledgment = true;
        (await store.SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.Offline);
        await store.SaveAsync(Document("Two"), (await store.ListAsync()).Single().Content);

        var reopened = Store();
        (await reopened.SyncAsync()).Notices.Should().BeEmpty();

        (await reopened.ListAsync()).Single().Name.Should().Be("Two");
        _host.Items.Values.Single().Name.Should().Be("Two");
    }

    [Fact]
    public async Task AnotherHostOrOperator_ReceivesNothingUntilChosen()
    {
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        await store.SyncAsync();
        _host.Operator = "someone-else";
        _host.Items.Clear();

        (await store.SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.HostChanged);
        _host.Items.Should().BeEmpty();
        (await store.SyncAsync(useThisHost: true)).Mode.Should().Be(PanelWorkspaceSyncMode.Synced);
        _host.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Offline_KeepsEverythingLocal()
    {
        _host.Offline = true;
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        (await store.SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.Offline);
        (await Store().ListAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task AWorkspaceFromANewerVersion_IsStoredByteForByte()
    {
        const string content = "{\"schemaVersion\":9,\"workspaceId\":\"ws\",\"something\":\"new\"}";
        _host.Put("ws", "Newer", content);
        var store = Store();
        await store.SyncAsync();
        await store.SyncAsync();
        (await Store().ListAsync()).Single().Content.Should().Be(content);
        _host.Items["ws"].Revision.Should().Be(1);
    }

    [Fact]
    public async Task ARefusedWorkspace_StaysHereAndIsNotSentAgain()
    {
        _host.RefuseContent = true;
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        (await store.SyncAsync()).Notices.Single().Should().Contain("did not accept");
        await store.SyncAsync();
        _host.PutCount.Should().Be(1);
        (await store.ListAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SomeoneElseSigningInDuringASync_ExchangesNothing(bool beforeTheList)
    {
        var store = Store();
        await store.SaveAsync(Document("One"), null);
        await store.SyncAsync();
        await store.SaveAsync(Document("Two"), (await store.ListAsync()).Single().Content);
        _host.SignInDuringNextSync = ("operator-2", beforeTheList);

        (await store.SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.HostChanged);

        _host.Items["ws"].Name.Should().Be("One");
        (await store.ListAsync()).Single().Name.Should().Be("Two");
        _host.Operator = "operator-1";
        (await store.SyncAsync()).Mode.Should().Be(PanelWorkspaceSyncMode.Synced);
        _host.Items["ws"].Name.Should().Be("Two", "the change waits for the user it belongs to");
    }

    [Fact]
    public async Task ADamagedFile_IsKeptBesideTheNewOne()
    {
        var path = Path.Combine(_directory, "a.json");
        await File.WriteAllTextAsync(path, "{damaged");
        await Store().SaveAsync(Document("One"), null);
        Directory.GetFiles(_directory, "a.json.unreadable-*").Should().ContainSingle().Which.Should().Satisfy<string>(static kept => File.ReadAllText(kept).Should().Be("{damaged"));
    }

    [Fact]
    public async Task Drafts_SurviveARestartAndEndWhenSaved()
    {
        var draft = new PanelWorkspaceDraft("ws", PanelWorkspaceCodec.Encode(Document("Draft")), null);
        await Store().WriteDraftAsync(draft);
        (await Store().ListDraftsAsync()).Should().Equal(draft);
        await Store().SaveAsync(Document("Draft"), null);
        (await Store().ListDraftsAsync()).Should().BeEmpty();
    }

    private async Task<(PanelWorkspaceStore A, PanelWorkspaceStore B)> TwoDevicesAsync()
    {
        var (a, b) = (Store(), Store("b"));
        await a.SaveAsync(Document("One"), null);
        await a.SyncAsync();
        await b.SyncAsync();
        return (a, b);
    }

    /// <summary>The host's revision rules, as FilePersonalWorkspaceStore applies them.</summary>
    private sealed class FakeHost : IPanelWorkspaceHost
    {
        private readonly Dictionary<string, PersonalWorkspaceChangeResultDto> _changes = [];
        private long _revision;

        public Dictionary<string, PersonalWorkspaceItemDto> Items { get; } = [];
        public string Operator { get; set; } = "operator-1";
        public (string Operator, bool BeforeTheList)? SignInDuringNextSync { get; set; }
        public bool Offline { get; set; }
        public bool LoseNextAcknowledgment { get; set; }
        public bool RefuseContent { get; set; }
        public int PutCount { get; private set; }

        public PersonalWorkspaceItemDto Put(string id, string? name, string? content)
            => Items[id] = new(id, PersonalWorkspaceItemKinds.PanelWorkspace, ++_revision, content is null, name, content, "sha", DateTimeOffset.UnixEpoch, null);

        public Task<ApiResponse<HostIdentityDto>> GetIdentityAsync(CancellationToken ct) => Answer(new HostIdentityDto(
            "installation-1", "development", true, null, DateTimeOffset.UnixEpoch, "1", 1, DateTimeOffset.UnixEpoch, Operator));

        public Task<ApiResponse<PersonalWorkspaceSnapshotDto>> ListAsync(CancellationToken ct)
        {
            var before = Operator;
            Operator = SignInDuringNextSync?.Operator ?? Operator;
            var answering = SignInDuringNextSync is { BeforeTheList: false } ? before : Operator;
            SignInDuringNextSync = null;
            return Answer(new PersonalWorkspaceSnapshotDto("installation-1", 0, _revision, [.. Items.Values], answering));
        }

        public Task<ApiResponse<PersonalWorkspaceChangeResultDto>> PutAsync(string itemId, PersonalWorkspaceChangeRequest change, CancellationToken ct)
        {
            PutCount++;
            if (RefuseContent)
                return Task.FromResult(ApiResponse<PersonalWorkspaceChangeResultDto>.Fail("refused", 400));
            if (change.ExpectedOperatorFingerprint is { } expected && expected != Operator)
                return Answer(new PersonalWorkspaceChangeResultDto(PersonalWorkspaceChangeOutcomes.WrongOperator, change.ChangeId, null, 0));
            if (!_changes.TryGetValue(change.ChangeId, out var result))
            {
                var current = Items.GetValueOrDefault(itemId);
                result = (current?.Revision ?? 0) == (change.BaseRevision ?? 0)
                    ? new(PersonalWorkspaceChangeOutcomes.Applied, change.ChangeId, Put(itemId, change.Name, change.Content), _revision)
                    : new(PersonalWorkspaceChangeOutcomes.Conflict, change.ChangeId, current, _revision);
                _changes[change.ChangeId] = result;
            }
            if (!LoseNextAcknowledgment)
                return Answer(result);
            LoseNextAcknowledgment = false;
            return Task.FromResult(ApiResponse<PersonalWorkspaceChangeResultDto>.Fail("lost", 0, true));
        }

        private Task<ApiResponse<T>> Answer<T>(T value) where T : class
            => Task.FromResult(Offline ? ApiResponse<T>.Fail("offline", 0, true) : ApiResponse<T>.Ok(value));
    }
}
