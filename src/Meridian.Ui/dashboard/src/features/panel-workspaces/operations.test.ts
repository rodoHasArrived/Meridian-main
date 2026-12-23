import { describe, expect, it } from "vitest";
import { findTemplate } from "./catalog";
import { resolvePanelContext } from "./context";
import { decodeWorkspace, encodeWorkspace } from "./document";
import type { PanelWorkspaceDocument } from "./model";
import {
  activatePanel, addGroup, addPanel, createWorkspace, findTabsOf, followersOf, listTabs, movePanelToTabs, publishSelection,
  removePanel, resetToTemplate, resizeSplit, setContextValue, setPanelGroup, splitPanel, toggleMaximized
} from "./operations";

const bond = { id: "11111111-1111-4111-8111-111111111111", label: "Contoso 4.5% 2031" };
const other = { id: "33333333-3333-4333-8333-333333333333", label: "Fabrikam 2030" };
const account = { id: "22222222-2222-4222-8222-222222222222", label: "Main" };
const today = "2026-01-15";

const research = () => createWorkspace({ workspaceId: "ws", name: "Research", template: findTemplate("instrument-research") });
const contextOf = (document: PanelWorkspaceDocument, panelId: string) =>
  resolvePanelContext(document, document.panels.find((panel) => panel.id === panelId)!, { today }).values;
const isStable = (document: PanelWorkspaceDocument) => expect(decodeWorkspace(encodeWorkspace(document))).toMatchObject({ status: "ok", document });

describe("selections", () => {
  it("reach every linked panel and nothing outside the group", () => {
    let document = createWorkspace({ workspaceId: "ws", name: "S", template: findTemplate("strategy-formulation") });
    document = publishSelection(document, "finder", { instrument: bond });
    expect(document.groups.find((group) => group.id === "group-b")?.context.instrument).toEqual(bond);
    expect(document.groups.find((group) => group.id === "group-a")?.context).toEqual({});
    expect(document.context).toEqual({});
  });

  it("carry only what the panel is registered to share", () => {
    const document = research();
    expect(publishSelection(document, "finder", { account })).toEqual(document);
    expect(publishSelection(document, "terms", { instrument: bond })).toEqual(document);
  });

  it("go nowhere from an independent panel", () => {
    const document = setPanelGroup(research(), "finder", null);
    expect(publishSelection(document, "finder", { instrument: bond })).toBe(document);
    expect(followersOf(document, "finder")).toEqual([]);
  });

  it("leave a panel with its own instrument alone", () => {
    let document = setContextValue(research(), { kind: "panel", panelId: "terms" }, "instrument", other);
    document = publishSelection(document, "finder", { instrument: bond });
    expect(contextOf(document, "terms").instrument).toEqual(other);
    expect(contextOf(document, "issuer").instrument).toEqual(bond);
    expect(followersOf(document, "finder").map((panel) => panel.id)).toEqual(["prices", "events", "issuer", "evidence"]);
  });
});

describe("linking", () => {
  it("keeps what a panel shows when it is made independent", () => {
    let document = setContextValue(research(), { kind: "group", groupId: "group-a" }, "instrument", bond);
    document = setContextValue(document, { kind: "group", groupId: "group-a" }, "asOf", "2025-06-30");
    const before = contextOf(document, "terms");
    document = setPanelGroup(document, "terms", null);
    expect(contextOf(document, "terms")).toEqual(before);
    document = publishSelection(document, "finder", { instrument: other });
    expect(contextOf(document, "terms")).toEqual(before);
    isStable(document);
  });

  it("carries an unresolved group value along instead of dropping it", () => {
    let document: PanelWorkspaceDocument = research();
    document = { ...document, context: { asOf: "2025-01-31" }, groups: [{ ...document.groups[0], unresolved: ["asOf"] }] };
    document = setPanelGroup(document, "terms", null);
    expect(document.panels.find((panel) => panel.id === "terms")?.unresolved).toEqual(["asOf"]);
  });

  it("clears an unresolved mark once a value is chosen", () => {
    let document: PanelWorkspaceDocument = { ...research(), unresolved: ["account"] };
    document = setContextValue(document, { kind: "workspace" }, "account", account);
    expect(document.unresolved).toBeUndefined();
    expect(document.context.account).toEqual(account);
  });

  it("refuses an override the panel cannot use", () => {
    const document = research();
    expect(setContextValue(document, { kind: "panel", panelId: "terms" }, "account", account)).toBe(document);
  });

  it("adds groups up to the limit", () => {
    let document = research();
    for (let index = 0; index < 8; index += 1) document = addGroup(document).document;
    expect(document.groups.map((group) => group.name)).toEqual(["Group A", "Group B", "Group C", "Group D", "Group E", "Group F"]);
  });
});

describe("arrangement", () => {
  it("splits, moves, reorders and closes panels, always leaving a layout that reopens", () => {
    let document = research();
    document = splitPanel(document, "events", "centre-bottom", "right");
    isStable(document);
    expect(findTabsOf(document.layout, "events")?.panelIds).toEqual(["events"]);
    document = movePanelToTabs(document, "events", "left", 0);
    isStable(document);
    expect(findTabsOf(document.layout, "events")).toMatchObject({ id: "left", panelIds: ["events", "finder"], activePanelId: "events" });
    document = movePanelToTabs(document, "events", "left", 1);
    expect(findTabsOf(document.layout, "events")?.panelIds).toEqual(["finder", "events"]);
    for (const panel of [...document.panels]) {
      document = removePanel(document, panel.id);
      isStable(document);
    }
    expect(document.layout).toBeNull();
  });

  it("cannot split a panel away from itself", () => {
    const document = research();
    expect(splitPanel(document, "finder", "left", "right")).toBe(document);
  });

  it("adds a second panel of a type beside the one in focus", () => {
    const result = addPanel(research(), "price-history", { besidePanelId: "issuer" });
    expect(result.panelId).toBe("price-history-1");
    expect(findTabsOf(result.document.layout, "price-history-1")?.id).toBe("right-top");
    isStable(result.document);
    expect(addPanel(research(), "order-ticket").panelId).toBeNull();
  });

  it("expands a collapsed group when one of its panels is activated", () => {
    let document = research();
    document = { ...document, layout: { type: "tabs", id: "only", panelIds: document.panels.map((panel) => panel.id), activePanelId: "finder", collapsed: true } };
    expect(listTabs(activatePanel(document, "terms").layout)[0]).toEqual({ type: "tabs", id: "only", panelIds: document.panels.map((panel) => panel.id), activePanelId: "terms" });
  });

  it("keeps pane shares usable and adding up to one", () => {
    const layout = resizeSplit(research(), [], [0.001, 0.5, 0.499]).layout;
    const sizes = layout?.type === "split" ? layout.sizes : [];
    expect(Math.min(...sizes)).toBeGreaterThan(0.04);
    expect(sizes.reduce((sum, size) => sum + size, 0)).toBeCloseTo(1, 3);
  });

  it("maximizes and restores without changing the arrangement", () => {
    const document = research();
    const maximized = toggleMaximized(document, "prices");
    expect(maximized.maximizedPanelId).toBe("prices");
    expect(toggleMaximized(maximized, "prices")).toEqual(document);
  });

  it("resets the arrangement but keeps the chosen context", () => {
    let document = setContextValue(research(), { kind: "group", groupId: "group-a" }, "instrument", bond);
    document = setContextValue(document, { kind: "workspace" }, "asOf", "2025-06-30");
    const reset = resetToTemplate(removePanel(document, "terms"));
    expect(reset.panels.map((panel) => panel.id)).toEqual(research().panels.map((panel) => panel.id));
    expect(contextOf(reset, "terms")).toEqual({ instrument: bond, asOf: "2025-06-30" });
  });
});

describe("windows saved on the desktop", () => {
  const separate = (): PanelWorkspaceDocument => ({
    ...research(),
    windows: [
      { left: 40, top: 60, width: 640, height: 480, layout: { type: "tabs", id: "tabs-1", panelIds: ["terms", "issuer"], activePanelId: "terms" } },
      { left: 90, top: 60, width: 320, height: 240, layout: { type: "tabs", id: "tabs-2", panelIds: ["prices"], activePanelId: "prices" } }
    ]
  });

  it("survive arranging panels in the browser", () => {
    const { windows } = separate();
    let document = splitPanel(separate(), "events", "centre-bottom", "right");
    document = movePanelToTabs(activatePanel(document, "issuer"), "terms", "left");
    document = toggleMaximized(document, "terms");
    expect(document.windows).toEqual(windows);
    expect(findTabsOf(document.layout, "events")?.id).toBe("tabs-3");
    isStable(document);
  });

  it("lose a panel that is closed, and go when they are empty or the layout is reset", () => {
    let document = removePanel(separate(), "terms");
    expect(document.windows?.map((window) => listTabs(window.layout)[0].panelIds)).toEqual([["issuer"], ["prices"]]);
    isStable(document);
    document = removePanel(removePanel(document, "issuer"), "prices");
    expect(document.windows).toBeUndefined();
    isStable(document);
    expect(resetToTemplate(separate()).windows).toBeUndefined();
  });
});
