import { requestConfirmation } from "@/lib/request-confirmation";
import { StrictMode } from "react";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  getStrategyBuilderDefinition,
  getStrategyBuilderDefinitions,
  saveStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { strategyDraftsKey, StrategyDraftOwnerContext } from "@/lib/strategy-draft-storage";
import { syncCollection } from "@/lib/workspace-sync-engine";
import { memoryStorage, SyntheticHost } from "@/test/synthetic-workspace-host";
import type { StrategyBuilderDefinitionSummary, StrategyDefinition } from "@/types";
import { CONFLICT_TITLE } from "./strategy-builder-screen.copy";
import { StrategyBuilderOfflineScreen, StrategyBuilderScreen } from "./strategy-builder-screen";
import { createBlankDefinition } from "./strategy-builder-screen.view-model";
import {
  discardStrategyDraft,
  keepStrategyDraft,
  MAX_STRATEGY_DRAFTS,
  readStrategyDrafts,
  strategyDraftCollection,
  type DraftHandle
} from "./strategy-builder-drafts.store";

const host = vi.hoisted(() => ({ current: null as unknown }));
vi.mock("@/lib/request-confirmation", () => ({ requestConfirmation: vi.fn() }));
vi.mock("@/lib/workspace-sync-remote", () => ({
  apiWorkspaceSyncRemote: {
    getHostIdentity: () => (host.current as SyntheticHost).getHostIdentity(),
    list: (since: number) => (host.current as SyntheticHost).list(since),
    put: (...args: Parameters<SyntheticHost["put"]>) => (host.current as SyntheticHost).put(...args)
  }
}));

const signedIn = vi.hoisted(() => ({ username: "alice" }));
vi.mock("@/lib/api/auth.api", () => ({
  getSignedInOperator: vi.fn(async () => ({ username: signedIn.username, companyId: "company-a", identity: signedIn.username }))
}));

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(async () => ({ functions: [], fields: [], variables: [], operators: [] })),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividends: vi.fn(async () => []),
    getStrategyBuilderExamples: vi.fn(async () => []),
    getStrategyBuilderSavedScans: vi.fn(async () => []),
    getStrategyBuilderScanSymbols: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    saveStrategyBuilderDefinition: vi.fn(),
    searchSecurities: vi.fn(),
    validateStrategyBuilderDefinition: vi.fn(async () => ({ isRunnable: true, diagnostics: [] }))
  };
});
vi.mock("@/lib/api/research-working-sets.api", () => ({
  getResearchWorkingSets: vi.fn(async () => ({ complete: true, problems: [], workingSets: [] }))
}));

const ALICE = JSON.stringify(["alice", "company-a"]);
const saved: StrategyDefinition = { ...createBlankDefinition(), name: "Pair rotation", description: "Revision one" };

function summary(revision: string): StrategyBuilderDefinitionSummary {
  return {
    definitionId: "pair-rotation", name: "Pair rotation", description: "", version: "1", revision,
    updatedAt: "2026-12-20T15:04:00Z", updatedBy: "alice", symbols: [], ruleCount: 0
  };
}

function refusal(currentRevision: string | null) {
  return new ApiError({
    path: "/api/workstation/strategy/builder/definitions", status: 409,
    responseBody: JSON.stringify({ error: "The definition changed.", currentRevision })
  });
}

function open(ui = <StrategyBuilderScreen />, owner: string | null = ALICE) {
  return render(<MemoryRouter><StrategyDraftOwnerContext.Provider value={owner}>{ui}</StrategyDraftOwnerContext.Provider></MemoryRouter>);
}

const nameField = () => screen.getByLabelText("Name", { selector: "#sb-name" });
const rename = (value: string) => fireEvent.change(nameField(), { target: { value } });
const localDrafts = () => readStrategyDrafts(ALICE, window.localStorage);

/** Another of Alice's devices: its own storage, the same host. */
function otherDevice() {
  const storage = memoryStorage();
  return {
    storage,
    sync: () => syncCollection(strategyDraftCollection(ALICE, storage), { remote: synthetic(), storage }),
    drafts: () => readStrategyDrafts(ALICE, storage),
    keep: (definition: StrategyDefinition, handle: DraftHandle | null = null) =>
      keepStrategyDraft(ALICE, storage, { handle, definition, base: null, now: new Date("2026-12-23T09:00:00Z") })
  };
}

const synthetic = () => host.current as SyntheticHost;

beforeEach(() => {
  vi.clearAllMocks();
  window.localStorage.clear();
  window.sessionStorage.clear();
  host.current = new SyntheticHost();
  signedIn.username = "alice";
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([summary("rev-1")]);
  vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
    definitionId: "pair-rotation", revision: "rev-1", updatedAt: "2026-12-20T15:04:00Z", updatedBy: "alice", definition: saved
  });
  vi.mocked(requestConfirmation).mockResolvedValue(true);
});

afterEach(() => vi.restoreAllMocks());

describe("Strategy Builder drafts", () => {
  it("brings unsaved work back after an outage unmounts the workspace, and never saves it by itself", async () => {
    const user = userEvent.setup();
    const first = open();
    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    await waitFor(() => expect(nameField()).toHaveValue("Pair rotation"));
    synthetic().online = false;
    rename("Pair rotation v2");
    // The shell removes the screen at once when it cannot confirm the operator: no debounce to rely on.
    first.unmount();

    open(<StrategyBuilderOfflineScreen />);
    expect(nameField()).toHaveValue("Pair rotation v2");
    rename("Pair rotation v3");
    cleanup();
    expect(getStrategyBuilderDefinitions).toHaveBeenCalledTimes(1);

    // The host is back, and the saved definition moved on meanwhile.
    synthetic().online = true;
    vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([summary("rev-2")]);
    open();
    expect(nameField()).toHaveValue("Pair rotation v3");
    expect(await screen.findByText(/"pair-rotation" was saved again after these edits started/)).toBeInTheDocument();
    await waitFor(() => expect([...synthetic().items.values()].map((item) => item.name)).toEqual(["Pair rotation v3"]));
    expect(saveStrategyBuilderDefinition).not.toHaveBeenCalled();

    // Saving names the revision the edits started from, so the host refuses instead of overwriting.
    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValue(refusal("rev-2"));
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-2", updatedAt: "2026-12-23T09:00:00Z", updatedBy: "bob",
      definition: { ...saved, description: "Bob's revision" }
    });
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(await screen.findByText(CONFLICT_TITLE)).toBeInTheDocument();
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.calls[0][0]).toEqual(expect.objectContaining({ expectedRevision: "rev-1" }));
    expect(localDrafts()).toHaveLength(1);
  });

  it("removes the draft everywhere once it is saved", async () => {
    const user = userEvent.setup();
    open();
    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    await waitFor(() => expect(nameField()).toHaveValue("Pair rotation"));
    rename("Pair rotation v2");
    await waitFor(() => expect(localDrafts()).toHaveLength(1));
    cleanup();
    open();
    await waitFor(() => expect(synthetic().items.size).toBe(1));

    vi.mocked(saveStrategyBuilderDefinition).mockResolvedValue({
      saved: { definitionId: "pair-rotation", revision: "rev-2", updatedAt: "", updatedBy: "alice", definition: saved },
      validation: { isRunnable: true, diagnostics: [] }
    });
    await user.click(screen.getByRole("button", { name: "Save" }));

    await waitFor(() => expect(localDrafts()).toEqual([]));
    await waitFor(() => expect([...synthetic().items.values()].map((item) => item.deleted)).toEqual([true]));
  });

  it("recognises its own earlier save when the host's answer was lost", async () => {
    const user = userEvent.setup();
    open();
    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    await waitFor(() => expect(nameField()).toHaveValue("Pair rotation"));
    rename("Pair rotation v2");
    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(saveStrategyBuilderDefinition).toHaveBeenCalledTimes(1));

    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValueOnce(refusal("rev-2"));
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-2", updatedAt: "", updatedBy: "alice", definition: { ...saved, name: "Pair rotation v2" }
    });
    await user.click(await screen.findByRole("button", { name: "Save" }));

    expect(await screen.findByText(/already holds this version, so nothing was written again/)).toBeInTheDocument();
    expect(screen.queryByText(CONFLICT_TITLE)).not.toBeInTheDocument();
    expect(screen.getByText("No unsaved changes")).toBeInTheDocument();
  });

  it("keeps both versions when two devices edit the same draft, and carries on in this browser's copy", async () => {
    const other = otherDevice();
    other.keep({ ...saved, name: "Carry" });
    await other.sync();

    const user = userEvent.setup();
    open();
    await user.click(await screen.findByRole("button", { name: "Resume draft Carry" }));
    const theirs = other.drafts()[0];
    other.keep({ ...saved, name: "Carry", description: "from the laptop" }, theirs);
    await other.sync();
    fireEvent.change(nameField(), { target: { value: "Carry desk" } });
    cleanup();
    open();

    await waitFor(() => expect(localDrafts().map((draft) => `${draft.name}|${draft.definition.description}`).sort()).toEqual([
      "Carry desk (conflict copy)|Revision one", "Carry|from the laptop"
    ]));
    expect(await screen.findByText(/was also edited on another device. Both versions are kept/)).toBeInTheDocument();
    const listed = within(await screen.findByRole("table", { name: "Drafts not open in the editor" }));
    expect(listed.getByRole("button", { name: "Resume draft Carry" })).toBeInTheDocument();
    expect(listed.queryByText(/conflict copy/)).not.toBeInTheDocument();

    rename("Carry desk 2");
    await waitFor(() => expect(localDrafts().map((draft) => draft.name).sort()).toEqual(["Carry", "Carry desk 2 (conflict copy)"]));
  });

  it("says when changes are not being kept", async () => {
    for (let index = 0; index < MAX_STRATEGY_DRAFTS; index += 1) {
      keepStrategyDraft(ALICE, window.localStorage, { handle: null, definition: { ...saved, name: `Idea ${index}` }, base: null, now: new Date("2026-12-23T09:00:00Z") });
    }
    open();
    rename("One too many");
    expect(await screen.findByText(/Your changes are not being kept: all 20 draft slots are in use/)).toBeInTheDocument();
    expect(localDrafts()).toHaveLength(MAX_STRATEGY_DRAFTS);
    cleanup();

    window.localStorage.clear();
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new DOMException("full", "QuotaExceededError"); });
    open();
    rename("No room");
    expect(await screen.findByText(/this browser refused to store them/)).toBeInTheDocument();
  });

  it("does not attach another document to a save or an open that answers late", async () => {
    const user = userEvent.setup();
    keepStrategyDraft(ALICE, window.localStorage, { handle: null, definition: { ...saved, name: "Other idea" }, base: null, now: new Date() });
    open();

    // A slow open must not replace, and so discard, the draft resumed meanwhile.
    let answerOpen!: (value: Awaited<ReturnType<typeof getStrategyBuilderDefinition>>) => void;
    vi.mocked(getStrategyBuilderDefinition).mockReturnValueOnce(new Promise((resolve) => { answerOpen = resolve; }));
    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    expect(screen.getByRole("button", { name: "Resume draft Other idea" })).toBeDisabled();
    rename("Typed while opening");
    await waitFor(() => expect(localDrafts()).toHaveLength(2));
    await act(async () => { answerOpen({ definitionId: "pair-rotation", revision: "rev-1", updatedAt: "", updatedBy: "alice", definition: saved }); });
    expect(nameField()).toHaveValue("Typed while opening");
    expect(screen.getByText(/was not opened, because the editor changed/)).toBeInTheDocument();
    expect(localDrafts()).toHaveLength(2);

    // A slow save must not give its identity to a file imported meanwhile.
    let answerSave!: (value: Awaited<ReturnType<typeof saveStrategyBuilderDefinition>>) => void;
    vi.mocked(saveStrategyBuilderDefinition).mockReturnValueOnce(new Promise((resolve) => { answerSave = resolve; }));
    await user.click(screen.getByRole("button", { name: "Save as" }));
    await user.click(screen.getByRole("button", { name: "Save new definition" }));
    await user.upload(screen.getByLabelText("Definition JSON file to import"), new File([JSON.stringify({ ...saved, name: "From a file" })], "file.json", { type: "application/json" }));
    await waitFor(() => expect(nameField()).toHaveValue("From a file"));
    await act(async () => {
      answerSave({
        saved: { definitionId: "typed-while-opening", revision: "rev-9", updatedAt: "", updatedBy: "alice", definition: saved },
        validation: { isRunnable: true, diagnostics: [] }
      });
    });
    expect(screen.getByText("Not saved yet")).toBeInTheDocument();
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
  });

  it("restores the same draft when React replays effects in development", async () => {
    open();
    rename("Strict idea");
    cleanup();
    const [before] = localDrafts();
    open(<StrictMode><StrategyBuilderScreen /></StrictMode>);
    await waitFor(() => expect(nameField()).toHaveValue("Strict idea"));
    await waitFor(() => expect(synthetic().items.size).toBe(1));
    expect(localDrafts().map((draft) => draft.id)).toEqual([before.id]);
    expect([...synthetic().items.values()].some((item) => item.deleted)).toBe(false);
  });

  it("builds on its own earlier save when that answer was lost and more was typed since", async () => {
    const user = userEvent.setup();
    open();
    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    await waitFor(() => expect(nameField()).toHaveValue("Pair rotation"));
    rename("First");
    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Save" })).toBeEnabled());
    rename("Second");
    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValueOnce(refusal("rev-2"));
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-2", updatedAt: "", updatedBy: "alice", definition: { ...saved, name: "First" }
    });
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(await screen.findByText(/Your earlier save of "pair-rotation" had reached the host/)).toBeInTheDocument();
    expect(screen.queryByText(CONFLICT_TITLE)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.lastCall?.[0]).toEqual(expect.objectContaining({ expectedRevision: "rev-2" }));
  });

  it("does not bind an operator's drafts to a host where someone else is signed in", async () => {
    keepStrategyDraft(ALICE, window.localStorage, { handle: null, definition: saved, base: null, now: new Date() });
    signedIn.username = "bob";
    open();
    expect(await screen.findByText(/reports a different operator/)).toBeInTheDocument();
    expect(synthetic().putCalls + synthetic().listCalls).toBe(0);
  });

  it("shows an operator only their own drafts, and keeps none without a signed-in operator", async () => {
    keepStrategyDraft(ALICE, window.localStorage, { handle: null, definition: saved, base: null, now: new Date() });
    open(<StrategyBuilderScreen />, JSON.stringify(["bob", "company-a"]));
    await screen.findByRole("button", { name: "Open Pair rotation" });
    expect(screen.queryByTestId("strategy-builder-drafts")).not.toBeInTheDocument();
    cleanup();

    const before = window.localStorage.length;
    open(<StrategyBuilderScreen />, null);
    rename("Anonymous");
    cleanup();
    expect(window.localStorage.length).toBe(before);
  });
});

describe("strategy draft storage", () => {
  const now = new Date("2026-12-23T09:00:00Z");
  const keep = (storage: Storage, name: string, handle: DraftHandle | null = null) => {
    const result = keepStrategyDraft(ALICE, storage, { handle, definition: { ...saved, name }, base: null, now });
    if (result.status !== "kept") throw new Error(result.status);
    return result.draft;
  };

  it("does not overwrite or delete a version another tab wrote", () => {
    const storage = memoryStorage();
    const opened = keep(storage, "Shared");
    keep(storage, "Edited in tab B", opened);
    keep(storage, "Edited in tab A", opened);
    discardStrategyDraft(ALICE, storage, opened);
    expect(readStrategyDrafts(ALICE, storage).map((draft) => draft.name).sort()).toEqual(["Edited in tab A", "Edited in tab B"]);
  });

  it("writes entries it cannot read back untouched", () => {
    const storage = memoryStorage();
    const future = { id: "draft-future", schema: 9 };
    storage.setItem(strategyDraftsKey(ALICE), JSON.stringify({ v: 1, drafts: [future], deleted: [] }));
    keep(storage, "Readable");
    expect(JSON.parse(storage.getItem(strategyDraftsKey(ALICE))!).drafts).toContainEqual(future);
  });

  it("resumes an interrupted transfer without losing or repeating a draft", async () => {
    const device = otherDevice();
    for (let index = 0; index < MAX_STRATEGY_DRAFTS; index += 1) keep(device.storage, `Idea ${index}`);
    synthetic().interruptAfter = 8;
    expect((await device.sync()).mode).toBe("offline");
    expect(synthetic().items.size).toBe(8);

    synthetic().online = true;
    synthetic().interruptAfter = null;
    expect((await device.sync()).mode).toBe("synced");
    expect(synthetic().items.size).toBe(MAX_STRATEGY_DRAFTS);
    expect(synthetic().revision).toBe(MAX_STRATEGY_DRAFTS);

    const laptop = otherDevice();
    await laptop.sync();
    expect(laptop.drafts().map((draft) => draft.name).sort()).toEqual(device.drafts().map((draft) => draft.name).sort());
  });

  it("stops when another operator signs in part-way through a pass", async () => {
    const device = otherDevice();
    synthetic().operator = "op-alice";
    keep(device.storage, "One");
    keep(device.storage, "Two");
    synthetic().beforePut = () => { if (synthetic().putCalls === 2) synthetic().operator = "op-bob"; };
    expect((await device.sync()).mode).toBe("other-operator");
    expect(synthetic().items.size).toBe(1);
  });

  it("reports a refused draft, does not resend it, and tries again once a place is free", async () => {
    const device = otherDevice();
    synthetic().maxLive = 1;
    const first = keep(device.storage, "First");
    await device.sync();
    keep(device.storage, "Second");
    const refused = await device.sync();
    expect(refused).toEqual(expect.objectContaining({ mode: "synced", refusedCount: 1 }));
    const puts = synthetic().putCalls;
    await device.sync();
    expect(synthetic().putCalls).toBe(puts);

    discardStrategyDraft(ALICE, device.storage, first);
    const status = await device.sync();
    expect(status).toEqual(expect.objectContaining({ refusedCount: 0, conflicts: [] }));
    expect([...synthetic().items.values()].filter((item) => !item.deleted).map((item) => item.name)).toEqual(["Second"]);
  });

  it("sends an edit again under a new change id, and forgets a refusal that no longer applies", async () => {
    const device = otherDevice();
    const draft = keep(device.storage, "Kept");
    await device.sync();
    const edited = keep(device.storage, "Kept, edited", draft);
    synthetic().refuseNext = 1;
    expect(await device.sync()).toEqual(expect.objectContaining({ mode: "synced", refusedCount: 0, conflicts: [] }));
    expect(synthetic().items.get(draft.id)?.name).toBe("Kept, edited");

    const tooLarge = keep(device.storage, "Too large", edited);
    synthetic().refuseNext = 2;
    expect((await device.sync()).refusedCount).toBe(1);
    keep(device.storage, "Kept, edited", tooLarge);
    expect((await device.sync()).refusedCount).toBe(0);
  });

  it("fetches a version the local limit kept away once there is room", async () => {
    const device = otherDevice();
    const drafts = Array.from({ length: MAX_STRATEGY_DRAFTS }, (_, index) => keep(device.storage, `Idea ${index}`));
    await device.sync();
    const laptop = otherDevice();
    await laptop.sync();
    laptop.keep({ ...saved, name: "Idea 3", description: "laptop" }, laptop.drafts().find((draft) => draft.name === "Idea 3")!);
    await laptop.sync();
    keep(device.storage, "Idea 3 desk", drafts[3]);
    await device.sync();
    expect(device.drafts().map((draft) => draft.name)).toContain("Idea 3 desk (conflict copy)");
    expect(synthetic().items.get(drafts[3].id)?.content).toContain("laptop");

    discardStrategyDraft(ALICE, device.storage, device.drafts().find((draft) => draft.name === "Idea 5")!);
    await device.sync();
    await device.sync();
    expect(device.drafts().find((draft) => draft.id === drafts[3].id)?.definition.description).toBe("laptop");
  });

  it("never replaces a host version it cannot read", async () => {
    const device = otherDevice();
    const draft = keep(device.storage, "Mine");
    await device.sync();
    const future = JSON.stringify({ v: 2, definition: "newer shape" });
    synthetic().edit(draft.id, "Newer", future, false, "strategy-draft");
    keep(device.storage, "Mine edited", draft);
    await device.sync();
    await device.sync();
    expect(synthetic().items.get(draft.id)?.content).toBe(future);
    expect(device.drafts().map((entry) => entry.name)).toEqual(["Mine edited (conflict copy)"]);
  });

  it("ignores a malformed draft from the host", async () => {
    synthetic().edit("draft-bad", "Tampered", JSON.stringify({ v: 1, definition: { rules: "all of them" } }), false, "strategy-draft");
    const device = otherDevice();
    expect((await device.sync()).mode).toBe("synced");
    expect(device.drafts()).toEqual([]);
    await act(async () => { await device.sync(); });
    expect(synthetic().items.get("draft-bad")?.deleted).toBe(false);
  });
});
