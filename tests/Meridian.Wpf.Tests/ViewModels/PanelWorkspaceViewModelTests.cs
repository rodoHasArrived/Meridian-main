using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AvalonDock.Controls;
using AvalonDock.Layout;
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

    [Fact]
    public void APanelMovedToItsOwnWindow_IsSavedAndReopenedThere()
    {
        WpfTestThread.Run(async () =>
        {
            using var viewModel = Create();
            var page = new PanelWorkspacePage(viewModel);
            var window = new Window { Width = 1280, Height = 900, Content = new Frame { Content = page } };
            try
            {
                window.Show();
                viewModel.Start("instrument-research");
                RunMatUiAutomationFacade.DrainDispatcher();
                var dock = page.DockHost.DockManager;
                page.DockHost.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseDownEvent });

                dock.Layout.Descendents().OfType<LayoutDocument>().Single(static document => document.ContentId == "terms").Float();
                RunMatUiAutomationFacade.DrainDispatcher();
                viewModel.VisibleArrangement.Windows.Should().ContainSingle().Which.Layout.Should().BeOfType<PanelTabsNode>().Which.PanelIds.Should().Equal("terms");

                MoveByUser(dock.FloatingWindows.Single(), new Rect(120, 90, 700, 500));
                RunMatUiAutomationFacade.DrainDispatcher();
                var moved = viewModel.VisibleArrangement.Windows.Single();
                (moved.Left, moved.Top, moved.Width, moved.Height).Should().Be((120, 90, 700, 500));

                var id = viewModel.Document!.WorkspaceId;
                await viewModel.SaveAsync(replace: true);
                viewModel.GoHomeCommand.Execute(null);
                RunMatUiAutomationFacade.DrainDispatcher();
                dock.FloatingWindows.Where(static entry => entry.IsVisible).Should().BeEmpty("closing the workspace closes its windows");

                await viewModel.OpenAsync(id);
                RunMatUiAutomationFacade.DrainDispatcher();

                var reopened = dock.FloatingWindows.Where(static entry => entry.IsVisible).Distinct().Should().ContainSingle().Subject;
                (reopened.Left, reopened.Top, reopened.Width, reopened.Height).Should().Be((120, 90, 700, 500));
                reopened.Model.Descendents().OfType<LayoutDocument>().Select(static document => document.ContentId).Should().Equal("terms");
                dock.Layout.RootPanel.Descendents().OfType<LayoutDocument>().Should().NotContain(static document => document.ContentId == "terms");

                MoveByUser(reopened, new Rect(200, 150, 700, 500));
                RunMatUiAutomationFacade.DrainDispatcher();
                viewModel.VisibleArrangement.Windows.Single().Left.Should().Be(200, "a restored window is followed too");

                viewModel.BuildMenu("terms").Single(static entry => entry?.Label == "Dock in the main window")!.Run!();
                RunMatUiAutomationFacade.DrainDispatcher();
                dock.Layout.FloatingWindows.Should().BeEmpty();
                viewModel.VisibleIds().Should().Contain("terms");
            }
            finally
            {
                viewModel.GoHomeCommand.Execute(null);
                window.Close();
            }
        });
    }

    [Fact]
    public void AMaximizedSeparateWindow_ReopensMaximized_AndReturnsToItsOldSize()
    {
        WpfTestThread.Run(async () =>
        {
            using var viewModel = Create();
            var page = new PanelWorkspacePage(viewModel);
            var window = new Window { Width = 1280, Height = 900, Content = new Frame { Content = page } };
            try
            {
                window.Show();
                viewModel.Start("instrument-research");
                PutTermsInAWindow(viewModel, 120, 90);
                RunMatUiAutomationFacade.DrainDispatcher();
                var dock = page.DockHost.DockManager;

                SystemCommand(dock.FloatingWindows.Distinct().Single(), Maximize);
                RunMatUiAutomationFacade.DrainDispatcher();
                PlaceIn(viewModel).Should().Be((120, 90, 700, 500, true));

                var id = viewModel.Document!.WorkspaceId;
                await viewModel.SaveAsync(replace: true);
                viewModel.GoHomeCommand.Execute(null);
                RunMatUiAutomationFacade.DrainDispatcher();
                await viewModel.OpenAsync(id);
                RunMatUiAutomationFacade.DrainDispatcher();

                var reopened = dock.FloatingWindows.Where(static entry => entry.IsVisible).Distinct().Should().ContainSingle().Subject;
                reopened.WindowState.Should().Be(WindowState.Maximized);
                viewModel.IsDirty.Should().BeFalse("opening a workspace does not change it");

                SystemCommand(reopened, Restore);
                RunMatUiAutomationFacade.DrainDispatcher();
                reopened.WindowState.Should().Be(WindowState.Normal);
                (reopened.Left, reopened.Top, reopened.Width, reopened.Height).Should().Be((120, 90, 700, 500));
                PlaceIn(viewModel).Should().Be((120, 90, 700, 500, false));
            }
            finally
            {
                viewModel.GoHomeCommand.Execute(null);
                window.Close();
            }
        });
    }

    [Fact]
    public void AWindowWhoseScreenIsGone_OpensOnAnother_WithoutChangingTheWorkspace()
    {
        WpfTestThread.Run(async () =>
        {
            using var viewModel = Create();
            var page = new PanelWorkspacePage(viewModel);
            var window = new Window { Width = 1280, Height = 900, Content = new Frame { Content = page } };
            try
            {
                window.Show();
                viewModel.Start("instrument-research");
                PutTermsInAWindow(viewModel, -50_000, 90);
                var id = viewModel.Document!.WorkspaceId;
                await viewModel.SaveAsync(replace: true);
                viewModel.GoHomeCommand.Execute(null);
                RunMatUiAutomationFacade.DrainDispatcher();

                await viewModel.OpenAsync(id);
                RunMatUiAutomationFacade.DrainDispatcher();

                page.DockHost.DockManager.FloatingWindows.Where(static entry => entry.IsVisible).Distinct().Should().ContainSingle().Subject.Left.Should().BeGreaterThan(-50_000);
                viewModel.IsDirty.Should().BeFalse();
                PlaceIn(viewModel).Left.Should().Be(-50_000, "the screen may come back");
            }
            finally
            {
                viewModel.GoHomeCommand.Execute(null);
                window.Close();
            }
        });
    }

    private static void PutTermsInAWindow(PanelWorkspaceViewModel viewModel, int left, int top)
        => viewModel.ApplyArrangement(new(
            PanelWorkspaceEditor.ArrangementOf(PanelWorkspaceEditor.RemovePanel(viewModel.Document!, "terms")).Docked,
            [new(left, top, 700, 500, new PanelTabsNode("tabs-9", ["terms"], "terms"))]));

    private static (int Left, int Top, int Width, int Height, bool Maximized) PlaceIn(PanelWorkspaceViewModel viewModel)
        => viewModel.VisibleArrangement.Windows.Single() is var window ? (window.Left, window.Top, window.Width, window.Height, window.Maximized) : default;

    private const int Maximize = 0xF030;
    private const int Restore = 0xF120;

    /// <summary>What a title bar button or double-click sends.</summary>
    private static void SystemCommand(Window window, int command)
        => SendMessage(new WindowInteropHelper(window).Handle, 0x0112, command, IntPtr.Zero);

    [Fact]
    public void ResizingASplitInsideASeparateWindow_IsSaved()
    {
        WpfTestThread.Run(() =>
        {
            using var viewModel = Create();
            var page = new PanelWorkspacePage(viewModel);
            var window = new Window { Width = 1280, Height = 900, Content = new Frame { Content = page } };
            try
            {
                window.Show();
                viewModel.Start("instrument-research");
                var docked = PanelWorkspaceEditor.ArrangementOf(PanelWorkspaceEditor.RemovePanel(PanelWorkspaceEditor.RemovePanel(viewModel.Document!, "terms"), "issuer")).Docked;
                var split = new PanelSplitNode(true, [0.5, 0.5], [new PanelTabsNode("tabs-8", ["terms"], "terms"), new PanelTabsNode("tabs-9", ["issuer"], "issuer")]);
                viewModel.ApplyArrangement(new(docked, [new(60, 60, 900, 500, split)]));
                RunMatUiAutomationFacade.DrainDispatcher();
                var dock = page.DockHost.DockManager;
                var group = dock.Layout.FloatingWindows.OfType<LayoutDocumentFloatingWindow>().Single().RootPanel;
                var issuer = group.Descendents().OfType<LayoutDocument>().Single(static document => document.ContentId == "issuer");
                var pane = (LayoutDocumentPane)issuer.Parent;
                var splitter = Splitter(PresentationSource.CurrentSources.OfType<HwndSource>().Select(static source => source.RootVisual), group);

                splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
                splitter.RaiseEvent(new DragDeltaEventArgs(-200, 0));
                splitter.RaiseEvent(new DragCompletedEventArgs(-200, 0, canceled: false));
                RunMatUiAutomationFacade.DrainDispatcher();

                pane.DockWidth.IsStar.Should().BeTrue();
                viewModel.VisibleArrangement.Windows.Single().Layout.Should().BeOfType<PanelSplitNode>().Which.Sizes[1].Should().BeGreaterThan(0.6);
            }
            finally
            {
                viewModel.GoHomeCommand.Execute(null);
                window.Close();
            }
        });
    }

    private static LayoutGridResizerControl Splitter(IEnumerable<DependencyObject?> roots, ILayoutElement group)
    {
        var pending = new Queue<DependencyObject?>(roots);
        while (pending.TryDequeue(out var element))
        {
            if (element is null)
                continue;
            if (element is LayoutGridResizerControl splitter && VisualTreeHelper.GetParent(splitter) is ILayoutControl control && control.Model == group)
                return splitter;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                pending.Enqueue(VisualTreeHelper.GetChild(element, index));
        }

        throw new InvalidOperationException("The separate window has no splitter.");
    }

    /// <summary>Windows sends this message when the user lets go of a window they moved or resized.</summary>
    private static void MoveByUser(Window window, Rect bounds)
    {
        const int exitSizeMove = 0x0232;
        (window.Left, window.Top, window.Width, window.Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        window.UpdateLayout();
        SendMessage(new WindowInteropHelper(window).Handle, exitSizeMove, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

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
