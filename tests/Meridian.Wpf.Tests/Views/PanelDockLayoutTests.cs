using AvalonDock.Layout;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

/// <summary>The shared layout survives AvalonDock: what is saved is what was arranged.</summary>
public sealed class PanelDockLayoutTests
{
    [Fact]
    public void EveryTemplate_SurvivesBuildAndCapture()
    {
        WpfTestThread.Run(() =>
        {
            foreach (var template in PanelWorkspaceCatalog.Current.Templates)
            {
                var layout = PanelWorkspaceEditor.Create("ws", "Test", template).Layout!;
                var panes = new Dictionary<ILayoutElement, string>();
                var root = PanelDockLayout.Build(layout, Document, panes);

                var captured = PanelDockLayout.Capture(root.RootPanel, panes, layout);

                PanelDockLayout.Key(captured, withActive: true).Should().Be(PanelDockLayout.Key(layout, withActive: true), template.Id);
                PanelWorkspaceEditor.ListTabs(captured).Select(static tabs => tabs.Id).Should().Equal(PanelWorkspaceEditor.ListTabs(layout).Select(static tabs => tabs.Id));
            }
        });
    }

    [Fact]
    public void ADraggedPanel_GetsANewGroupId_AndCollapsedGroupsStayCollapsed()
    {
        WpfTestThread.Run(() =>
        {
            var layout = new PanelSplitNode(true, [0.5, 0.5], [new PanelTabsNode("tabs-1", ["a", "b"], "a", Collapsed: true), new PanelTabsNode("right", ["c"], "c")]);
            var panes = new Dictionary<ILayoutElement, string>();
            var root = PanelDockLayout.Build(layout, Document, panes);
            var left = (LayoutDocumentPane)panes.Single(static entry => entry.Value == "tabs-1").Key;
            var dragged = left.Children.Single(static document => document.ContentId == "b");
            left.Children.Remove(dragged);
            var pane = new LayoutDocumentPane();
            pane.Children.Add(dragged);
            ((LayoutDocumentPaneGroup)left.Parent).Children.Add(pane);

            var captured = PanelDockLayout.Capture(root.RootPanel, panes, layout);

            var tabs = PanelWorkspaceEditor.ListTabs(captured).ToArray();
            tabs.Select(static entry => entry.Id).Should().Equal("tabs-1", "right", "tabs-2");
            tabs[0].Collapsed.Should().BeTrue();
            tabs[2].PanelIds.Should().Equal("b");
        });
    }

    [Fact]
    public void AFloatingPanel_IsNotPlaced_ButStaysInTheWorkspace()
    {
        WpfTestThread.Run(() =>
        {
            var document = PanelWorkspaceEditor.Create("ws", "Test", PanelWorkspaceCatalog.Current.FindTemplate("instrument-research"));
            var panes = new Dictionary<ILayoutElement, string>();
            var root = PanelDockLayout.Build(document.Layout, Document, panes);
            var terms = root.Descendents().OfType<LayoutDocument>().Single(static entry => entry.ContentId == "terms");
            terms.Parent.RemoveChild(terms);

            var captured = PanelDockLayout.Capture(root.RootPanel, panes, document.Layout);
            var arranged = PanelWorkspaceEditor.WithArrangement(document, captured);

            PanelWorkspaceEditor.FindTabsOf(captured, "terms").Should().BeNull();
            PanelWorkspaceEditor.FindTabsOf(arranged.Layout, "terms").Should().NotBeNull();
        });
    }

    [Fact]
    public void AnEmptyWorkspace_BuildsAnEmptyDock()
        => WpfTestThread.Run(() => PanelDockLayout.Capture(PanelDockLayout.Build(null, Document, new Dictionary<ILayoutElement, string>()).RootPanel, new Dictionary<ILayoutElement, string>(), null).Should().BeNull());

    private static LayoutDocument Document(string id) => new() { ContentId = id, Title = id };
}
