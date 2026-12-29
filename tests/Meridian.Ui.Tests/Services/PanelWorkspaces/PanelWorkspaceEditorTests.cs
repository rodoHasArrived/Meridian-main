using FluentAssertions;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Xunit;

namespace Meridian.Ui.Tests.Services.PanelWorkspaces;

public sealed class PanelWorkspaceEditorTests
{
    private const string Instrument = PanelContextDimensions.Instrument;
    private const string AsOf = PanelContextDimensions.AsOf;
    private static readonly DateOnly Today = new(2026, 1, 15);
    private static readonly PanelContextValue Bond = new() { Id = "11111111-1111-4111-8111-111111111111", Label = "Contoso 2031" };
    private static readonly PanelContextValue Other = new() { Id = "33333333-3333-4333-8333-333333333333", Label = "Fabrikam 2030" };

    private static PanelWorkspaceDocument Research()
        => PanelWorkspaceEditor.Create("ws", "Research", PanelWorkspaceCatalog.Current.FindTemplate("instrument-research"));

    private static IReadOnlyDictionary<string, PanelContextValue> ValuesOf(PanelWorkspaceDocument document, string panelId)
        => PanelContextResolver.Resolve(document, PanelWorkspaceEditor.FindPanel(document, panelId)!, Today).Values;

    private static void ShouldReopenUnchanged(PanelWorkspaceDocument document)
    {
        var encoded = PanelWorkspaceCodec.Encode(document);
        var decoded = PanelWorkspaceCodec.Decode(encoded);
        decoded.Issues.Should().BeEmpty();
        PanelWorkspaceCodec.Encode(decoded.Document!).Should().Be(encoded);
    }

    [Fact]
    public void ASelection_ReachesTheLinkedPanels_ButNotOneWithItsOwnInstrument()
    {
        var document = PanelWorkspaceEditor.SetContext(Research(), PanelContextTarget.Panel("terms"), Instrument, Other);

        document = PanelWorkspaceEditor.Publish(document, "finder", Instrument, Bond);

        ValuesOf(document, "issuer")[Instrument].Should().Be(Bond);
        ValuesOf(document, "terms")[Instrument].Should().Be(Other);
        document.Context.Values.Should().BeEmpty("a selection never changes the workspace scope");
        PanelWorkspaceEditor.FollowersOf(document, "finder").Select(static panel => panel.Id).Should().Equal("prices", "events", "issuer", "evidence");
    }

    [Fact]
    public void ASelection_CarriesOnlyWhatThePanelIsRegisteredToShare()
    {
        var document = Research();
        PanelWorkspaceEditor.Publish(document, "finder", PanelContextDimensions.Account, Other).Should().BeSameAs(document);
        PanelWorkspaceEditor.Publish(document, "terms", Instrument, Bond).Should().BeSameAs(document);
        var independent = PanelWorkspaceEditor.SetGroup(document, "finder", null);
        PanelWorkspaceEditor.Publish(independent, "finder", Instrument, Bond).Should().BeSameAs(independent);
    }

    [Fact]
    public void MakingAPanelIndependent_KeepsWhatItShows()
    {
        var group = PanelContextTarget.Group("group-a");
        var document = PanelWorkspaceEditor.SetContext(Research(), group, Instrument, Bond);
        document = PanelWorkspaceEditor.SetContext(document, group, AsOf, new() { Date = new(2025, 6, 30) });
        var before = ValuesOf(document, "terms");

        document = PanelWorkspaceEditor.SetGroup(document, "terms", null);
        document = PanelWorkspaceEditor.Publish(document, "finder", Instrument, Other);

        ValuesOf(document, "terms").Should().Equal(before);
        ShouldReopenUnchanged(document);
    }

    [Fact]
    public void MovingSplittingAndClosingPanels_AlwaysLeavesALayoutThatReopens()
    {
        var document = PanelWorkspaceEditor.Split(Research(), "events", "centre-bottom", PanelEdge.Right);
        ShouldReopenUnchanged(document);
        document = PanelWorkspaceEditor.MoveToTabs(document, "events", "left", 0);
        PanelWorkspaceEditor.FindTabsOf(document.Layout, "events")!.PanelIds.Should().Equal("events", "finder");
        document = PanelWorkspaceEditor.Resize(document, "issuer", 0.1);
        ShouldReopenUnchanged(document);
        foreach (var panel in document.Panels)
        {
            document = PanelWorkspaceEditor.RemovePanel(document, panel.Id);
            ShouldReopenUnchanged(document);
        }
        document.Layout.Should().BeNull();
    }

    [Fact]
    public void ResizingOnePanel_TakesTheSpaceFromItsNeighbour()
    {
        var before = ((PanelSplitNode)Research().Layout!).Sizes;
        var after = ((PanelSplitNode)PanelWorkspaceEditor.Resize(Research(), "finder", 0.05).Layout!).Sizes;
        after[0].Should().BeApproximately(before[0] + 0.05, 0.001);
        after[2].Should().Be(before[2]);
        ((PanelSplitNode)PanelWorkspaceEditor.Resize(Research(), "finder", -5).Layout!).Sizes[0].Should().BeApproximately(PanelWorkspaceCodec.MinPaneShare, 0.001);
    }

    [Fact]
    public void AnArrangementFromTheDockingControl_KeepsPanelsItDoesNotPlace()
    {
        var document = PanelWorkspaceEditor.WithArrangement(Research(), new(new PanelTabsNode("left", ["finder", "terms"], "terms"), []));
        PanelWorkspaceEditor.FindTabsOf(document.Layout, "evidence").Should().NotBeNull();
        ShouldReopenUnchanged(document);
    }

    [Fact]
    public void ResettingALayout_KeepsTheChosenContext()
    {
        var document = PanelWorkspaceEditor.SetContext(Research(), PanelContextTarget.Group("group-a"), Instrument, Bond);
        document = PanelWorkspaceEditor.SetContext(document, PanelContextTarget.Workspace, AsOf, new() { Date = new(2025, 6, 30) });
        var reset = PanelWorkspaceEditor.ResetToTemplate(PanelWorkspaceEditor.RemovePanel(document, "terms"));
        ValuesOf(reset, "terms").Should().HaveCount(2).And.Contain(Instrument, Bond);
    }

    [Fact]
    public void AddingPanels_RefusesUnregisteredTypesAndStopsAtTheLimit()
    {
        PanelWorkspaceEditor.AddPanel(Research(), "order-ticket", null).PanelId.Should().BeNull();
        var document = PanelWorkspaceEditor.Create("ws", "Full");
        for (var index = 0; index < 30; index++)
            document = PanelWorkspaceEditor.AddPanel(document, "risk-controls", null).Document;
        document.Panels.Should().HaveCount(PanelWorkspaceCodec.MaxPanels);
        ShouldReopenUnchanged(document);
    }

    private static PanelFloatingWindow Window(string tabsId, params string[] panelIds)
        => new(-900, 40, 640, 480, new PanelTabsNode(tabsId, panelIds, panelIds[0]), Maximized: true);

    /// <summary>The user drags these panels out of the page and nothing else changes.</summary>
    private static PanelWorkspaceDocument DragOut(PanelWorkspaceDocument document, params string[] panelIds)
        => PanelWorkspaceEditor.WithArrangement(document, new(
            PanelWorkspaceEditor.ArrangementOf(panelIds.Aggregate(document, PanelWorkspaceEditor.RemovePanel)).Docked, [Window("tabs-9", panelIds)]));

    [Fact]
    public void APanelInItsOwnWindow_ReopensThere_AndKeepsADockedPlaceForTheBrowser()
    {
        var document = DragOut(Research(), "terms");
        var reopened = PanelWorkspaceCodec.Decode(PanelWorkspaceCodec.Encode(document)).Document!;

        var arrangement = PanelWorkspaceEditor.ArrangementOf(reopened);
        PanelWorkspaceEditor.FindTabsOf(arrangement.Docked, "terms").Should().BeNull();
        arrangement.Windows.Should().ContainSingle().Which.Should().BeEquivalentTo(Window("tabs-9", "terms"), static options => options.PreferringRuntimeMemberTypes());
        PanelWorkspaceEditor.FindTabsOf(reopened.Layout, "terms").Should().NotBeNull();
        ShouldReopenUnchanged(document);
    }

    [Fact]
    public void DraggingATabOut_LeavesTheOtherTabInFront_AndRemembersItsPlace()
    {
        var start = PanelWorkspaceEditor.MoveToTabs(Research(), "terms", "left", 0);
        var document = DragOut(start, "terms");
        document = PanelWorkspaceEditor.Activate(document, "terms");

        var home = PanelWorkspaceEditor.FindTabsOf(document.Layout, "terms")!;
        home.PanelIds.Should().Equal("terms", "finder");
        home.ActivePanelId.Should().Be("finder", "bringing a separate window forward does not change the page");
        PanelWorkspaceEditor.FindTabsOf(PanelWorkspaceEditor.Dock(document, "terms").Layout, "terms")!.ActivePanelId.Should().Be("terms");
        PanelWorkspaceEditor.Dock(document, "terms").Windows.Should().BeEmpty();
    }

    [Fact]
    public void EveryPanelCanBeInAWindow_AndTheirDockedPlacesAreKept()
    {
        var start = Research();
        var document = PanelWorkspaceEditor.WithArrangement(start, new(null, [Window("tabs-9", [.. start.Panels.Select(static panel => panel.Id)])]));

        PanelWorkspaceEditor.ArrangementOf(document).Docked.Should().BeNull();
        document.Layout.Should().BeSameAs(start.Layout);
        ShouldReopenUnchanged(document);
    }

    [Fact]
    public void MovingClosingOrResetting_TakesAPanelOutOfItsWindow()
    {
        var document = DragOut(Research(), "terms", "issuer");
        PanelWorkspaceEditor.IsInWindow(PanelWorkspaceEditor.MoveToTabs(document, "terms", "left"), "terms").Should().BeFalse();
        PanelWorkspaceEditor.IsInWindow(PanelWorkspaceEditor.Split(document, "terms", "left", PanelEdge.Right), "terms").Should().BeFalse();
        PanelWorkspaceEditor.ResetToTemplate(document).Windows.Should().BeEmpty();

        document = PanelWorkspaceEditor.RemovePanel(document, "terms");
        document.Windows.Should().ContainSingle();
        ShouldReopenUnchanged(document);
        document = PanelWorkspaceEditor.RemovePanel(document, "issuer");
        document.Windows.Should().BeEmpty();
        ShouldReopenUnchanged(document);
    }
}
