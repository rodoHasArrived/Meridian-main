using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Xunit;

namespace Meridian.Ui.Tests.Services.PanelWorkspaces;

public sealed class PanelWorkspaceSessionTests : IAsyncLifetime
{
    private const string Account = PanelContextDimensions.Account;
    private const string AccountId = "22222222-2222-4222-8222-222222222222";
    private const string OtherAccountId = "44444444-4444-4444-8444-444444444444";
    private static readonly PanelContextTarget Group = PanelContextTarget.Group("group-a");
    private readonly string _directory = Directory.CreateTempSubdirectory("panel-session-").FullName;

    private PanelWorkspaceStore Store => new(new OfflineHost(), Path.Combine(_directory, "workspaces.json"));

    private readonly List<PanelWorkspaceSession> _opened = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Drafts are written in the background, and Windows will not delete a file still being written.</summary>
    public async Task DisposeAsync()
    {
        foreach (var session in _opened)
            await session.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Directory.Delete(_directory, recursive: true);
    }

    private PanelWorkspaceSession Open(PanelWorkspaceStore store)
    {
        var session = new PanelWorkspaceSession(store);
        _opened.Add(session);
        return session;
    }

    [Fact]
    public async Task CreateChangeSaveReopen_KeepsLayoutAndScope()
    {
        var session = Open(Store);
        session.Create("portfolio-analysis");
        session.Edit(static document => PanelWorkspaceEditor.SetContext(document, Group, Account, new() { Id = AccountId, Label = "Main" }));
        session.Edit(static document => PanelWorkspaceEditor.SetContext(document, PanelContextTarget.Workspace, PanelContextDimensions.AsOf, new() { Date = new(2025, 6, 30) }));
        session.IsDirty.Should().BeTrue();
        (await session.SaveAsync()).Should().Be(PanelWorkspaceSaveOutcome.Saved);
        session.IsDirty.Should().BeFalse();
        var saved = session.Document!;

        var reopened = Open(Store);
        await reopened.OpenAsync(saved.WorkspaceId, AccountId);

        PanelWorkspaceCodec.Encode(reopened.Document!).Should().Be(PanelWorkspaceCodec.Encode(saved));
        reopened.IsDirty.Should().BeFalse();
        reopened.Drafts.Should().BeEmpty();
    }

    [Fact]
    public async Task UnsavedEdits_SurviveARestart_AndCanBeDropped()
    {
        var session = Open(Store);
        session.Create(null);
        await session.SaveAsync();
        session.Edit(static document => PanelWorkspaceEditor.AddPanel(document, "risk-controls", null).Document);
        await session.FlushAsync();

        var restarted = Open(Store);
        await restarted.OpenAsync(session.Document!.WorkspaceId, null);
        restarted.Document!.Panels.Should().ContainSingle();
        restarted.IsDirty.Should().BeTrue();

        await restarted.RevertAsync(null);
        restarted.Document!.Panels.Should().BeEmpty();
        restarted.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task AnEditMadeAfterAskingToSave_StaysOpenAndUnsaved()
    {
        var session = Open(Store);
        session.Create(null);
        await session.SaveAsync();
        session.Edit(static document => PanelWorkspaceEditor.AddPanel(document, "risk-controls", null).Document);
        var saving = session.SaveAsync();
        session.Edit(static document => PanelWorkspaceEditor.AddPanel(document, "obligations", null).Document);
        (await saving).Should().Be(PanelWorkspaceSaveOutcome.Saved);
        await session.FlushAsync();

        session.Document!.Panels.Should().HaveCount(2);
        session.IsDirty.Should().BeTrue();
        (await session.SaveAsync()).Should().Be(PanelWorkspaceSaveOutcome.Saved);
    }

    [Fact]
    public async Task AWorkspaceStartedWhileAnotherIsSaved_KeepsItsOwnIdentity()
    {
        var session = Open(Store);
        session.Create(null);
        var first = session.Document!.WorkspaceId;
        var saving = session.SaveAsync();
        session.Create("instrument-research");
        var second = session.Document!.WorkspaceId;
        await saving;

        session.Document!.WorkspaceId.Should().Be(second).And.NotBe(first);
        await session.SaveAsync();
        session.Saved.Select(static entry => entry.Id).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task Reverting_ToAnotherAccount_IsConfirmed()
    {
        var id = await SaveWithAccountAsync();
        var session = Open(Store);
        await session.OpenAsync(id, null);
        session.Edit(static document => PanelWorkspaceEditor.AddPanel(document, "risk-controls", null).Document);
        await session.RevertAsync(OtherAccountId);
        session.Document.Should().BeNull();
        session.Review!.OtherAccounts.Should().Equal("Main");
    }

    [Fact]
    public async Task AWorkspaceForAnotherAccount_WaitsForTheUser()
    {
        var id = await SaveWithAccountAsync();
        var session = Open(Store);

        await session.OpenAsync(id, OtherAccountId);
        session.Document.Should().BeNull();
        session.Review!.OtherAccounts.Should().Equal("Main");
        session.AcceptReview(withoutAccount: false);
        session.Document!.Groups[0].Context.Values[Account].Id.Should().Be(AccountId);

        await session.OpenAsync(id, OtherAccountId);
        session.AcceptReview(withoutAccount: true);
        session.Document!.Groups[0].Context.Values.Should().NotContainKey(Account);
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public async Task ADamagedWorkspace_IsReviewedAndItsSavedCopyIsKept()
    {
        var store = Store;
        var id = await SaveWithAccountAsync();
        var original = (await store.ListAsync()).Single().Content;
        var damaged = original.Replace(AccountId, "not-an-account", StringComparison.Ordinal);
        await store.WriteDraftAsync(new(id, damaged, original));

        var session = Open(store);
        await session.OpenAsync(id, null);
        session.Review!.Issues.Should().NotBeEmpty();
        session.AcceptReview(withoutAccount: false);

        session.Document!.Groups[0].Context.Unresolved.Should().Contain(Account);
        (await store.ListAsync()).Single().Content.Should().Be(original);
    }

    [Fact]
    public async Task SavingACopy_LeavesTheOriginalAsItWasSaved()
    {
        var id = await SaveWithAccountAsync();
        var session = Open(Store);
        await session.OpenAsync(id, null);
        session.Edit(static document => PanelWorkspaceEditor.AddPanel(document, "risk-controls", null).Document);
        var panels = session.Document!.Panels.Count;

        await session.SaveCopyAsync("Copy");

        session.Document!.Name.Should().Be("Copy");
        session.Document.Panels.Should().HaveCount(panels);
        session.Drafts.Should().BeEmpty();
        await session.OpenAsync(id, null);
        session.Document!.Panels.Should().HaveCount(panels - 1);
    }

    [Fact]
    public async Task ANewerCopy_IsNotReplacedUnlessTheUserSaysSo()
    {
        var store = Store;
        var id = await SaveWithAccountAsync();
        var session = Open(store);
        await session.OpenAsync(id, null);
        var other = PanelWorkspaceEditor.Create(id, "From elsewhere");
        await store.SaveAsync(other, null, replace: true);

        session.Edit(static document => document with { Name = "Mine" });
        (await session.SaveAsync()).Should().Be(PanelWorkspaceSaveOutcome.ChangedElsewhere);
        session.IsDirty.Should().BeTrue();
        (await session.SaveAsync(replace: true)).Should().Be(PanelWorkspaceSaveOutcome.Saved);
        session.Saved.Single().Name.Should().Be("Mine");
    }

    [Fact]
    public async Task AMissingWorkspace_IsRefusedInWords()
    {
        var session = Open(Store);
        await session.OpenAsync("gone", null);
        session.Refusal!.Message.Should().Contain("not saved on this computer");
    }

    private async Task<string> SaveWithAccountAsync()
    {
        var session = Open(Store);
        session.Create("portfolio-analysis");
        session.Edit(static document => PanelWorkspaceEditor.SetContext(document, Group, Account, new() { Id = AccountId, Label = "Main" }));
        await session.SaveAsync();
        return session.Document!.WorkspaceId;
    }

    private sealed class OfflineHost : IPanelWorkspaceHost
    {
        public Task<ApiResponse<HostIdentityDto>> GetIdentityAsync(CancellationToken ct) => Task.FromResult(ApiResponse<HostIdentityDto>.Fail("offline", 0, true));

        public Task<ApiResponse<PersonalWorkspaceSnapshotDto>> ListAsync(CancellationToken ct) => Task.FromResult(ApiResponse<PersonalWorkspaceSnapshotDto>.Fail("offline", 0, true));

        public Task<ApiResponse<PersonalWorkspaceChangeResultDto>> PutAsync(string itemId, PersonalWorkspaceChangeRequest change, CancellationToken ct)
            => Task.FromResult(ApiResponse<PersonalWorkspaceChangeResultDto>.Fail("offline", 0, true));
    }
}
