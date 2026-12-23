import { act, cleanup, createEvent, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getCommandPaletteActionsSnapshot } from "@/components/meridian/command-palette.actions";
import { OperatingFundAccountProvider } from "@/lib/operating-scope/operating-fund-account-context";
import { StaleIdentityError, loadPanelContent, type LoadRequest, type PanelContent } from "./content";
import { findTemplate } from "./catalog";
import { decodeWorkspace, encodeWorkspace } from "./document";
import { PANEL_WORKSPACES_STORAGE_KEY, readDrafts, readSavedWorkspaces } from "./library";
import type { PanelWorkspaceDocument } from "./model";
import { createWorkspace, setContextValue } from "./operations";
import { PanelWorkspaceView } from "./panel-workspace-view";

vi.mock("./content", async (original) => ({ ...(await original<typeof import("./content")>()), loadPanelContent: vi.fn() }));
const load = vi.mocked(loadPanelContent);

const bond = { id: "11111111-1111-4111-8111-111111111111", label: "Contoso 4.5% 2031", symbol: "CTSO" };
const note = { id: "33333333-3333-4333-8333-333333333333", label: "Fabrikam 2030" };
const account = { id: "22222222-2222-4222-8222-222222222222", label: "Main account" };
const TODAY = "2026-01-15";

function fakeContent(type: string, request: LoadRequest): PanelContent {
  if (type === "instrument-finder") {
    return {
      basis: "Current records", notes: [], evidence: [],
      table: {
        label: "Matching instruments", columns: [{ id: "name", label: "Name" }], empty: "None",
        rows: [bond, note].map((instrument) => ({ id: instrument.id, cells: { name: instrument.label }, selection: { instrument } }))
      }
    };
  }
  return { basis: `${type} for ${request.values.instrument?.label ?? "nothing"} at ${request.values.asOf ?? "now"}`, notes: [], evidence: [] };
}

function Address() {
  const { pathname, search } = useLocation();
  return <output data-testid="address">{pathname + search}</output>;
}

function show(options: { path?: string; shellAccount?: string } = {}) {
  return render(
    <MemoryRouter initialEntries={[options.path ?? "/strategy/workspaces"]}>
      <OperatingFundAccountProvider value={options.shellAccount ?? null}>
        <PanelWorkspaceView remote={null} today={TODAY} />
        <Address />
      </OperatingFundAccountProvider>
    </MemoryRouter>
  );
}

function store(document: PanelWorkspaceDocument | string, id = "ws-1", name = "Saved research") {
  const content = typeof document === "string" ? document : encodeWorkspace(document);
  localStorage.setItem(PANEL_WORKSPACES_STORAGE_KEY, JSON.stringify([{ id, name, content }]));
  return content;
}

function research(): PanelWorkspaceDocument {
  const document = createWorkspace({ workspaceId: "ws-1", name: "Saved research", template: findTemplate("instrument-research") });
  return setContextValue(document, { kind: "group", groupId: "group-a" }, "instrument", bond);
}

const panel = (name: string) => screen.getByRole("region", { name: `${name} panel` });

beforeEach(() => {
  localStorage.clear();
  load.mockReset();
  load.mockImplementation(async (type, request) => fakeContent(type, request));
});
afterEach(cleanup);

describe("research workflow", () => {
  it("updates every linked panel when an instrument is chosen, and leaves the workstation scope alone", async () => {
    const user = userEvent.setup();
    show();
    await user.click(screen.getByRole("button", { name: "Start Instrument research" }));
    expect(within(panel("Contractual terms")).getByText("Instrument: choose a value to load this panel.")).toBeInTheDocument();

    await user.click(await within(panel("Instrument finder")).findByText(bond.label));
    for (const [title, type] of [["Price history", "price-history"], ["Contractual terms", "contract-terms"], ["Issuer", "issuer-profile"], ["Source evidence", "source-evidence"]]) {
      expect(await within(panel(title)).findByText(`${type} for ${bond.label} at now`)).toBeInTheDocument();
    }
    await user.click(screen.getByRole("tab", { name: "Financial events" }));
    expect(await within(panel("Financial events")).findByText(`financial-events for ${bond.label} at now`)).toBeInTheDocument();
    expect(screen.getByTestId("address").textContent).toMatch(/^\/strategy\/workspaces\?workspace=workspace-[^&]+$/);
  });

  it("never shows one instrument's figures under another's name while the next loads", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
    load.mockImplementation((type, request) => (type === "instrument-finder" ? Promise.resolve(fakeContent(type, request)) : new Promise(() => undefined)));
    await user.click(await within(panel("Instrument finder")).findByText(note.label));
    expect(within(panel("Contractual terms")).queryByText(`contract-terms for ${bond.label} at now`)).toBeNull();
    expect(within(panel("Contractual terms")).getByText("Loading contractual terms.")).toBeInTheDocument();
  });

  it("ignores a slow answer for the previous instrument", async () => {
    const user = userEvent.setup();
    store(research());
    let releaseOld: (content: PanelContent) => void = () => undefined;
    load.mockImplementation((type, request) => {
      if (type === "contract-terms" && request.values.instrument?.id === bond.id) return new Promise((done) => { releaseOld = done; });
      return Promise.resolve(fakeContent(type, request));
    });
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(await within(panel("Instrument finder")).findByText(note.label));
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${note.label} at now`)).toBeInTheDocument();
    await act(async () => releaseOld({ basis: "old answer", notes: [], evidence: [] }));
    expect(screen.queryByText("old answer")).toBeNull();
  });
});

describe("context states", () => {
  it("names inherited, overridden, unsupported and unresolved context differently", async () => {
    let document = setContextValue(research(), { kind: "workspace" }, "asOf", "2025-06-30");
    document = setContextValue(document, { kind: "panel", panelId: "issuer" }, "instrument", note);
    document = { ...document, groups: [{ ...document.groups[0], unresolved: ["dateRange"] }] };
    document = { ...document, layout: { type: "split", orientation: "row", sizes: [0.25, 0.25, 0.25, 0.25], children: ["terms", "issuer", "events", "prices"].map((id) => ({ type: "tabs" as const, id: `t-${id}`, panelIds: [id], activePanelId: id })) },
      panels: document.panels.filter((entry) => ["terms", "issuer", "events", "prices"].includes(entry.id)) };
    store(document);
    show({ path: "/strategy/workspaces?workspace=ws-1" });

    expect(await within(panel("Contractual terms")).findByRole("button", { name: /^As of: 2025-06-30, from the workspace\./ })).toHaveTextContent("Workspace");
    expect(within(panel("Contractual terms")).getByRole("button", { name: /^Instrument: Contoso.*from Group A\./ })).toHaveTextContent("Group A");
    expect(within(panel("Issuer")).getByRole("button", { name: /set on this panel only/ })).toHaveTextContent("This panel only");
    expect(within(panel("Financial events")).getByRole("button", { name: /this panel cannot apply it\. The figures here are not limited by it\./ })).toHaveTextContent("Not applied");
    expect(within(panel("Price history")).getByRole("button", { name: /^Date range: the saved value could not be restored/ })).toHaveTextContent("Unresolved");
    expect(load.mock.calls.some(([type]) => type === "price-history")).toBe(false);
  });

  it("sets a historical as-of date for the workspace and reloads with it", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`);
    await user.click(screen.getByRole("button", { name: "Set context" }));
    const dialog = screen.getByRole("dialog", { name: "Set context" });
    fireEvent.change(within(dialog).getByLabelText("As-of date"), { target: { value: "2026-02-01" } });
    expect(within(dialog).getByRole("alert")).toHaveTextContent("Choose today or an earlier date.");
    expect(within(dialog).getByRole("button", { name: "Apply" })).toBeDisabled();
    fireEvent.change(within(dialog).getByLabelText("As-of date"), { target: { value: "2025-06-30" } });
    await user.click(within(dialog).getByRole("button", { name: "Apply" }));
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at 2025-06-30`)).toBeInTheDocument();
  });

  it("blocks every panel on an instrument that no longer exists, without substituting another", async () => {
    store(research());
    load.mockImplementation(async (type, request) => {
      if (type === "contract-terms") throw new StaleIdentityError(`instrument:${bond.id}`, "gone");
      return fakeContent(type, request);
    });
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    for (const title of ["Contractual terms", "Price history", "Issuer", "Source evidence"]) {
      expect(await within(panel(title)).findByText("Instrument: the saved record no longer exists or is no longer available to you.")).toBeInTheDocument();
    }
  });
});

describe("saving and reopening", () => {
  it("creates, saves, reopens and reuses a workspace with its context intact", async () => {
    const user = userEvent.setup();
    const first = show();
    await user.click(screen.getByRole("button", { name: "Start Instrument research" }));
    await user.click(await within(panel("Instrument finder")).findByText(bond.label));
    await user.click(screen.getByRole("button", { name: "Save" }));
    const dialog = screen.getByRole("dialog", { name: "Save workspace" });
    await user.clear(within(dialog).getByLabelText("Name"));
    await user.type(within(dialog).getByLabelText("Name"), "Contoso review");
    await user.click(within(dialog).getByRole("button", { name: "Save" }));
    await waitFor(() => expect(readSavedWorkspaces()).toHaveLength(1));
    expect(screen.queryByText("Unsaved changes")).toBeNull();
    expect(readDrafts()).toEqual([]);
    first.unmount();

    show();
    await user.click(screen.getByRole("button", { name: "Open Contoso review" }));
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Workspace options" }));
    await user.click(screen.getByRole("menuitem", { name: /Save a copy/ }));
    await user.click(within(screen.getByRole("dialog", { name: "Save a copy" })).getByRole("button", { name: "Save" }));
    expect(readSavedWorkspaces().map((entry) => entry.name)).toEqual(["Contoso review copy", "Contoso review"]);
    const [copy, original] = readSavedWorkspaces().map((entry) => decodeWorkspace(entry.content).document!);
    expect(copy.groups).toEqual(original.groups);
    expect(copy.workspaceId).not.toBe(original.workspaceId);
  });

  it("brings unsaved changes back after a reload and can revert them", async () => {
    const user = userEvent.setup();
    const saved = store(research());
    const first = show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(await within(panel("Instrument finder")).findByText(note.label));
    first.unmount();
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${note.label} at now`)).toBeInTheDocument();
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Workspace options" }));
    await user.click(screen.getByRole("menuitem", { name: "Revert to saved" }));
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
    expect(readSavedWorkspaces()[0].content).toBe(saved);
  });

  it("does not replace a copy that changed on another device", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(await within(panel("Instrument finder")).findByText(note.label));
    const theirs = store({ ...research(), inspectorCollapsed: true });
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("alert")).toHaveTextContent("The saved copy changed on another device");
    expect(readSavedWorkspaces()[0].content).toBe(theirs);
  });

  it("asks before loading a workspace saved with a different account", async () => {
    const user = userEvent.setup();
    const document = createWorkspace({ workspaceId: "ws-1", name: "Saved research", template: findTemplate("portfolio-analysis"), context: { account } });
    store(document);
    show({ path: "/strategy/workspaces?workspace=ws-1", shellAccount: "99999999-9999-4999-8999-999999999999" });
    expect(await screen.findByText("This workspace uses a different account")).toBeInTheDocument();
    expect(load).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Open and choose an account" }));
    expect(within(panel("Account positions")).getByText("Account: choose a value to load this panel.")).toBeInTheDocument();
    expect(load.mock.calls.every(([, request]) => request.values.account === undefined)).toBe(true);
  });
});

describe("recovery", () => {
  it("lists what changed in a damaged workspace before opening it, and leaves the saved copy alone", async () => {
    const user = userEvent.setup();
    const damaged = JSON.parse(encodeWorkspace(research()));
    damaged.layout = { type: "floating" };
    damaged.permissions = ["ExecuteTrades"];
    damaged.panels[2].type = "order-ticket";
    const content = store(JSON.stringify(damaged));
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    expect(await screen.findByText(/The saved arrangement could not be read/)).toBeInTheDocument();
    expect(screen.getByText("A setting this version does not recognise was left out.")).toBeInTheDocument();
    expect(load).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Open" }));
    await user.click(screen.getByRole("tab", { name: "Unavailable panel" }));
    expect(within(panel("Unavailable panel")).getByText("This panel is not available here")).toBeInTheDocument();
    expect(readSavedWorkspaces()[0].content).toBe(content);
  });

  it.each([
    ["unreadable text", "{not json", "The saved workspace is not readable."],
    ["a newer version", JSON.stringify({ ...JSON.parse(encodeWorkspace(research())), schemaVersion: 9 }), "This workspace was saved by a newer version of Meridian. It has not been changed."]
  ])("refuses %s without touching it", async (_name, content, message) => {
    store(content);
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    expect(await screen.findByRole("alert")).toHaveTextContent(message);
    expect(readSavedWorkspaces()[0].content).toBe(content);
    expect(readDrafts()).toEqual([]);
  });
});

describe("keyboard only", () => {
  it("moves between panels, maximizes, restores, resizes and rearranges without a pointer", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`);

    act(() => panel("Instrument finder").focus());
    await user.keyboard("{F6}");
    expect(panel("Price history")).toHaveFocus();
    await user.keyboard("{F6}");
    expect(panel("Contractual terms")).toHaveFocus();
    await user.keyboard("{Shift>}{F6}{/Shift}");
    expect(panel("Price history")).toHaveFocus();

    await user.keyboard("{Alt>}{Shift>}[KeyM]{/Shift}{/Alt}");
    expect(panel("Price history")).toHaveFocus();
    expect(screen.queryByRole("region", { name: "Contractual terms panel" })).toBeNull();
    await user.keyboard("{Escape}");
    expect(panel("Contractual terms")).toBeInTheDocument();
    expect(panel("Price history")).toHaveFocus();

    const divider = screen.getByRole("separator", { name: "Resize Instrument finder and Price history" });
    const before = Number(divider.getAttribute("aria-valuenow"));
    act(() => divider.focus());
    await user.keyboard("{ArrowRight}{ArrowRight}");
    expect(Number(divider.getAttribute("aria-valuenow"))).toBe(before + 4);

    act(() => screen.getByRole("tab", { name: "Contractual terms" }).focus());
    await user.keyboard("{ArrowRight}");
    expect(panel("Financial events")).toBeInTheDocument();
    act(() => within(panel("Financial events")).getByRole("button", { name: "Financial events options" }).focus());
    await user.keyboard("{Enter}");
    act(() => screen.getByRole("menuitem", { name: "Split right" }).focus());
    await user.keyboard("{Enter}");
    expect(panel("Contractual terms")).toBeInTheDocument();
    await waitFor(() => expect(panel("Financial events")).toHaveFocus());
  });

  it("moves focus to a neighbour when a panel closes, and to a panel that was added", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(within(panel("Contractual terms")).getByRole("button", { name: "Contractual terms options" }));
    await user.click(screen.getByRole("menuitem", { name: "Close panel" }));
    await waitFor(() => expect(panel("Financial events")).toHaveFocus());

    await user.click(screen.getByRole("button", { name: "Add panel" }));
    await user.type(screen.getByRole("searchbox", { name: "Search panels" }), "terms coupon");
    await user.clear(screen.getByRole("searchbox", { name: "Search panels" }));
    await user.type(screen.getByRole("searchbox", { name: "Search panels" }), "contractual terms");
    await user.click(screen.getByRole("button", { name: "Add Contractual terms" }));
    await waitFor(() => expect(panel("Contractual terms")).toHaveFocus());
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
  });

  it("offers workspace commands in the command palette while one is open", async () => {
    store(research());
    const view = show({ path: "/strategy/workspaces?workspace=ws-1" });
    await screen.findByRole("region", { name: "Contractual terms panel" });
    const find = (label: string) => getCommandPaletteActionsSnapshot().find((action) => action.verbLabel === label);
    expect(find("Save this workspace")?.disabled).toBe(true);
    await act(async () => { await find("Go to Financial events panel")?.run(); });
    await waitFor(() => expect(panel("Financial events")).toHaveFocus());
    await act(async () => { await find("Add Risk controls panel")?.run(); });
    expect(await screen.findByRole("region", { name: "Risk controls panel" })).toBeInTheDocument();
    view.unmount();
    expect(getCommandPaletteActionsSnapshot()).toEqual([]);
  });
});

describe("customizing", () => {
  it("resets to the template, keeps context, and can undo the reset", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(within(panel("Contractual terms")).getByRole("button", { name: "Contractual terms options" }));
    await user.click(screen.getByRole("menuitem", { name: "Close panel" }));
    expect(screen.queryByRole("tab", { name: "Contractual terms" })).toBeNull();
    await user.click(screen.getByRole("button", { name: "Workspace options" }));
    await user.click(screen.getByRole("menuitem", { name: /Reset layout to template/ }));
    expect(await within(panel("Contractual terms")).findByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Undo" }));
    expect(screen.queryByRole("tab", { name: "Contractual terms" })).toBeNull();
  });

  it("keeps a panel's figures when it is made independent", async () => {
    const user = userEvent.setup();
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    await user.click(within(panel("Contractual terms")).getByRole("button", { name: "Contractual terms options" }));
    await user.click(screen.getByRole("menuitem", { name: /Make independent/ }));
    await user.click(await within(panel("Instrument finder")).findByText(note.label));
    expect(await within(panel("Issuer")).findByText(`issuer-profile for ${note.label} at now`)).toBeInTheDocument();
    expect(within(panel("Contractual terms")).getByText(`contract-terms for ${bond.label} at now`)).toBeInTheDocument();
  });

  it("docks a dragged panel beside another", async () => {
    store(research());
    show({ path: "/strategy/workspaces?workspace=ws-1" });
    const header = panel("Contractual terms").querySelector("header")!;
    const dataTransfer = { setData: vi.fn(), effectAllowed: "" };
    fireEvent.dragStart(header, { dataTransfer });
    const target = document.querySelector<HTMLElement>('[data-drop-target="left"]')!;
    vi.spyOn(target, "getBoundingClientRect").mockReturnValue({ left: 0, top: 0, width: 100, height: 100 } as DOMRect);
    // jsdom has no DragEvent, so the pointer position has to be put on the event by hand.
    const over = createEvent.dragOver(target);
    Object.defineProperties(over, { clientX: { value: 50 }, clientY: { value: 95 } });
    fireEvent(target, over);
    fireEvent.drop(target);
    await waitFor(() => expect(screen.getByRole("separator", { name: "Resize Instrument finder and Contractual terms" })).toHaveAttribute("aria-orientation", "horizontal"));
    expect(panel("Financial events")).toBeInTheDocument();
  });
});
