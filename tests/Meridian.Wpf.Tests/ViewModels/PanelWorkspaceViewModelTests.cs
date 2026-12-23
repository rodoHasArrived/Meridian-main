using System.IO;
using System.Text.Json.Nodes;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>Synthetic data only. The research flow, and the rules a person would notice if they broke.</summary>
public sealed class PanelWorkspaceViewModelTests : IAsyncLifetime
{
    private const string BondId = "11111111-1111-4111-8111-111111111111";
    private const string AccountId = "22222222-2222-4222-8222-222222222222";
    private static readonly PanelContextValue Bond = new() { Id = BondId, Label = "Contoso 2031" };
    private readonly string _directory = Directory.CreateTempSubdirectory("panel-view-model-").FullName;
    private readonly List<string> _requests = [];

    private readonly List<PanelWorkspaceViewModel> _created = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Drafts are written in the background, and Windows will not delete a file still being written.</summary>
    public async Task DisposeAsync()
    {
        foreach (var viewModel in _created)
            await viewModel.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void ChoosingAnInstrument_UpdatesEveryLinkedResearchPanel()
    {
        using var viewModel = Create();
        viewModel.Start("instrument-research");
        viewModel.Panels["terms"].Message.Should().Contain("choose a value");

        viewModel.Publish("finder", new(PanelContextDimensions.Instrument, Bond));

        foreach (var id in new[] { "prices", "terms", "issuer", "events", "evidence" })
            viewModel.Panels[id].Chips.Should().ContainSingle(chip => chip.Dimension == PanelContextDimensions.Instrument && chip.Value == "Contoso 2031", id);
        viewModel.Announcement.Should().Be("Contoso 2031 sent to 5 linked panels");
        viewModel.WorkspaceContextText.Should().Be("none", "a selection never changes the workspace scope");
    }

    [Fact]
    public void OnlyPanelsOnScreen_AskTheHost()
    {
        using var viewModel = Create();
        viewModel.Start("instrument-research");
        viewModel.Publish("finder", new(PanelContextDimensions.Instrument, Bond));
        viewModel.ToggleMaximized("terms");
        _requests.Clear();

        viewModel.EditContext(PanelContextDimensions.AsOf, "terms");
        viewModel.DateFrom = new DateTime(2025, 6, 30);
        viewModel.CompleteTaskCommand.Execute(null);

        _requests.Should().ContainSingle().Which.Should().Contain("2025-06-30");
    }

    [Fact]
    public void AFutureAsOfDate_CannotBeApplied()
    {
        using var viewModel = Create();
        viewModel.Start("instrument-research");
        viewModel.EditContext(PanelContextDimensions.AsOf, null);
        viewModel.DateFrom = DateTime.UtcNow.Date.AddDays(3);
        viewModel.CompleteTaskCommand.CanExecute(null).Should().BeFalse();
        viewModel.DateProblem.Should().NotBeEmpty();
    }

    [Fact]
    public void KeyboardFocus_VisitsEveryVisiblePanelAndComesBack()
    {
        using var viewModel = Create();
        viewModel.Start("instrument-research");
        var visible = viewModel.VisibleIds().ToArray();
        var visited = visible.Select(_ =>
        {
            viewModel.MoveFocus(backwards: false);
            return viewModel.FocusedPanelId;
        }).ToArray();
        visited.Should().BeEquivalentTo(visible);
        viewModel.MoveFocus(backwards: true);
        viewModel.FocusedPanelId.Should().Be(visited[^2]);
    }

    [Fact]
    public void TheMenu_OffersNothingThatExecutes_AndEveryLineWorks()
    {
        using var viewModel = Create();
        viewModel.Start("trading-supervision");
        foreach (var panel in viewModel.Document!.Panels)
        {
            var labels = viewModel.BuildMenu(panel.Id).Where(static entry => entry is not null).Select(static entry => entry!.Label).ToArray();
            labels.Should().Contain(["Refresh panel", "Close panel"]);
            labels.Should().NotContain(static label => label.Contains("order", StringComparison.OrdinalIgnoreCase) || label.Contains("approve", StringComparison.OrdinalIgnoreCase));
        }

        viewModel.BuildMenu(viewModel.Document.Panels[0].Id).Single(static entry => entry?.Label == "Make larger")!.Run!();
        viewModel.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void ResettingTheLayout_CanBeUndone()
    {
        using var viewModel = Create();
        viewModel.Start("instrument-research");
        viewModel.ClosePanel("terms");
        viewModel.ResetLayout();
        viewModel.Panels.Should().ContainKey("terms");
        viewModel.UndoResetCommand.Execute(null);
        viewModel.Panels.Should().NotContainKey("terms");
    }

    [Fact]
    public async Task ReopeningForAnotherAccount_LoadsNothingUntilConfirmed()
    {
        using var viewModel = Create(shellAccount: "44444444-4444-4444-8444-444444444444");
        viewModel.Start("portfolio-analysis");
        viewModel.EditContext(PanelContextDimensions.Account, null);
        await WaitFor(() => viewModel.Options.Count > 0);
        viewModel.SelectedOption = viewModel.Options[0];
        viewModel.CompleteTaskCommand.Execute(null);
        var id = viewModel.Document!.WorkspaceId;
        await viewModel.SaveAsync(replace: true);
        viewModel.GoHomeCommand.Execute(null);
        _requests.Clear();

        await viewModel.OpenAsync(id);

        viewModel.IsReview.Should().BeTrue();
        viewModel.ReviewAccountText.Should().Contain("Main");
        _requests.Should().BeEmpty();
        viewModel.AcceptWithoutAccountCommand.Execute(null);
        viewModel.IsOpen.Should().BeTrue();
        viewModel.WorkspaceContextText.Should().Be("none");
    }

    [Fact]
    public void ThePage_LoadsAndShowsATemplate()
    {
        WpfTestThread.Run(() =>
        {
            using var viewModel = Create();
            var page = new PanelWorkspacePage(viewModel);
            viewModel.Start("instrument-research");
            page.Measure(new System.Windows.Size(1400, 900));
            page.Arrange(new System.Windows.Rect(0, 0, 1400, 900));
            page.UpdateLayout();
            viewModel.IsOpen.Should().BeTrue();
        });
    }

    private PanelWorkspaceViewModel Create(string? shellAccount = null)
    {
        var viewModel = new PanelWorkspaceViewModel(
            new PanelWorkspaceStore(new OfflineHost(), Path.Combine(_directory, "workspaces.json")),
            new PanelContentLoader(Respond),
            () => shellAccount,
            static (_, _) => true,
            CommandPaletteService.Instance);
        _created.Add(viewModel);
        return viewModel;
    }

    private Task<ApiResponse<JsonNode>> Respond(string route, CancellationToken ct)
    {
        _requests.Add(route);
        return Task.FromResult(route.StartsWith(UiApiRoutes.WorkstationScopeOptions, StringComparison.Ordinal)
            ? ApiResponse<JsonNode>.Ok(JsonNode.Parse($$"""{"accounts":[{"accountId":"{{AccountId}}","displayName":"Main"}]}""")!)
            : ApiResponse<JsonNode>.Fail("Not in this test.", 503));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(20);
        condition().Should().BeTrue();
    }

    private sealed class OfflineHost : IPanelWorkspaceHost
    {
        public Task<ApiResponse<HostIdentityDto>> GetIdentityAsync(CancellationToken ct) => Task.FromResult(ApiResponse<HostIdentityDto>.Fail("offline", 0, true));

        public Task<ApiResponse<PersonalWorkspaceSnapshotDto>> ListAsync(CancellationToken ct) => Task.FromResult(ApiResponse<PersonalWorkspaceSnapshotDto>.Fail("offline", 0, true));

        public Task<ApiResponse<PersonalWorkspaceChangeResultDto>> PutAsync(string itemId, PersonalWorkspaceChangeRequest change, CancellationToken ct)
            => Task.FromResult(ApiResponse<PersonalWorkspaceChangeResultDto>.Fail("offline", 0, true));
    }
}
