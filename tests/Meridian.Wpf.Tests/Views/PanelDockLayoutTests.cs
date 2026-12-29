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
                var root = PanelDockLayout.Build(new(layout, []), Document, panes);

                var captured = PanelDockLayout.Capture(root, panes, new(layout, []));

                PanelDockLayout.Key(captured, withActive: true).Should().Be(PanelDockLayout.Key(new PanelArrangement(layout, []), withActive: true), template.Id);
                PanelWorkspaceEditor.ListTabs(captured.Docked).Select(static tabs => tabs.Id).Should().Equal(PanelWorkspaceEditor.ListTabs(layout).Select(static tabs => tabs.Id));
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
            var root = PanelDockLayout.Build(new(layout, []), Document, panes);
            var left = (LayoutDocumentPane)panes.Single(static entry => entry.Value == "tabs-1").Key;
            var dragged = left.Children.Single(static document => document.ContentId == "b");
            left.Children.Remove(dragged);
            var pane = new LayoutDocumentPane();
            pane.Children.Add(dragged);
            ((LayoutDocumentPaneGroup)left.Parent).Children.Add(pane);

            var captured = PanelDockLayout.Capture(root, panes, new(layout, []));

            var tabs = PanelWorkspaceEditor.ListTabs(captured.Docked).ToArray();
            tabs.Select(static entry => entry.Id).Should().Equal("tabs-1", "right", "tabs-2");
            tabs[0].Collapsed.Should().BeTrue();
            tabs[2].PanelIds.Should().Equal("b");
        });
    }

    [Fact]
    public void SeparateWindows_SurviveBuildAndCapture()
    {
        WpfTestThread.Run(() =>
        {
            var arrangement = new PanelArrangement(
                new PanelTabsNode("left", ["a"], "a"),
                [
                    new(-1200, 80, 640, 480, new PanelTabsNode("tabs-1", ["b", "c"], "c"), Maximized: true),
                    new(40, 50, 800, 300, new PanelSplitNode(false, [0.25, 0.75], [new PanelTabsNode("tabs-2", ["d"], "d"), new PanelTabsNode("tabs-3", ["e"], "e")]))
                ]);
            var panes = new Dictionary<ILayoutElement, string>();

            var captured = PanelDockLayout.Capture(PanelDockLayout.Build(arrangement, Document, panes), panes, arrangement);

            PanelDockLayout.Key(captured, withActive: true).Should().Be(PanelDockLayout.Key(arrangement, withActive: true));
            captured.Tabs.Select(static tabs => tabs.Id).Should().Equal(arrangement.Tabs.Select(static tabs => tabs.Id));
        });
    }

    [Fact]
    public void AWindowThatWasNeverSized_GetsAUsableSize()
    {
        WpfTestThread.Run(() =>
        {
            var arrangement = new PanelArrangement(null, [new(0, 0, 640, 480, new PanelTabsNode("tabs-1", ["a"], "a"))]);
            var panes = new Dictionary<ILayoutElement, string>();
            var root = PanelDockLayout.Build(arrangement, Document, panes);

            var window = PanelDockLayout.Capture(root, panes, arrangement, static _ => (new System.Windows.Rect(double.NaN, double.NaN, 0, double.NaN), false)).Windows.Single();

            (window.Left, window.Top).Should().Be((0, 0));
            (window.Width, window.Height).Should().Be((480, 360));
        });
    }

    [Fact]
    public void AnEmptyWorkspace_BuildsAnEmptyDock()
    {
        WpfTestThread.Run(() =>
        {
            var empty = new PanelArrangement(null, []);
            var panes = new Dictionary<ILayoutElement, string>();
            PanelDockLayout.Capture(PanelDockLayout.Build(empty, Document, panes), panes, empty).Docked.Should().BeNull();
        });
    }

    private static LayoutDocument Document(string id) => new() { ContentId = id, Title = id };
}
