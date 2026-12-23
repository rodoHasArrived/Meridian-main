// Unsaved Strategy Builder work, kept on this browser as it is typed and exchanged between the
// operator's devices as personal workspace items. A draft is a proposal: it is never written over a
// saved definition by itself. Saving still goes through the host's revision check, with the
// revision the draft started from. See docs/adr/037-local-first-personal-workspace-authority.md.
import { strategyDraftsKey } from "@/lib/strategy-draft-storage";
import {
  CONFLICT_COPY_SUFFIX,
  defaultId,
  type GenerateId,
  type SyncRecord,
  type WorkspaceCollection
} from "@/lib/workspace-sync-engine";
import type { StrategyBuilderDefinitionSummary, StrategyDefinition } from "@/types";
import { normalizeDefinition, type SavedIdentity } from "@/screens/strategy-builder-screen.view-model";

export const STRATEGY_DRAFT_KIND = "strategy-draft";
/** Mirrors the host's per-operator limit for this kind. */
export const MAX_STRATEGY_DRAFTS = 20;
const MAX_DRAFT_NAME_LENGTH = 80;

export interface StrategyDraft {
  id: string;
  name: string;
  definition: StrategyDefinition;
  /** The saved revision the edits started from; null for work that was never saved. */
  base: SavedIdentity | null;
  /** When this browser stored it. A device clock: shown to the operator, never used for ordering. */
  updatedAt: string;
  /** Changes on every write, so an editor notices that its draft was replaced underneath it. */
  editToken: string;
  fromOtherDevice: boolean;
}

/** Which draft an editor is working on, and the last version of it the editor itself wrote or read. */
export interface DraftHandle {
  id: string;
  editToken: string;
}

export type KeepDraftResult =
  | { status: "kept"; draft: StrategyDraft }
  /** Every draft slot is in use. */
  | { status: "full" }
  /** The browser refused to store it (blocked or out of space). */
  | { status: "unavailable" };

export type DraftBaseStatus = "new" | "current" | "changed" | "deleted" | "unknown";

interface StoredDrafts {
  drafts: StrategyDraft[];
  /** Entries this build cannot read. Written back untouched, never dropped. */
  unreadable: unknown[];
  deleted: string[];
}

// --- Storage -------------------------------------------------------------------

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function readBase(value: unknown): SavedIdentity | null {
  return isRecord(value) && typeof value.definitionId === "string" && typeof value.revision === "string"
    ? { definitionId: value.definitionId, revision: value.revision }
    : null;
}

function hydrate(value: unknown): StrategyDraft | null {
  if (!isRecord(value) || typeof value.id !== "string" || typeof value.name !== "string" || typeof value.editToken !== "string") {
    return null;
  }
  const parsed = normalizeDefinition(value.definition);
  return parsed.ok ? {
    id: value.id,
    name: value.name,
    definition: parsed.definition,
    base: readBase(value.base),
    updatedAt: typeof value.updatedAt === "string" ? value.updatedAt : "",
    editToken: value.editToken,
    fromOtherDevice: value.fromOtherDevice === true
  } : null;
}

function readStored(owner: string, storage: Storage | null): StoredDrafts {
  const stored: StoredDrafts = { drafts: [], unreadable: [], deleted: [] };
  try {
    const parsed: unknown = JSON.parse(storage?.getItem(strategyDraftsKey(owner)) ?? "null");
    if (!isRecord(parsed)) return stored;
    for (const entry of Array.isArray(parsed.drafts) ? parsed.drafts : []) {
      const draft = hydrate(entry);
      if (draft) stored.drafts.push(draft);
      else stored.unreadable.push(entry);
    }
    stored.deleted = Array.isArray(parsed.deleted) ? parsed.deleted.filter((id): id is string => typeof id === "string") : [];
  } catch {
    // Unreadable or blocked storage holds no drafts this build can offer.
  }
  return stored;
}

function writeStored(owner: string, storage: Storage | null, stored: StoredDrafts): boolean {
  if (!storage) return false;
  try {
    if (stored.drafts.length + stored.unreadable.length + stored.deleted.length === 0) {
      storage.removeItem(strategyDraftsKey(owner));
    } else {
      storage.setItem(strategyDraftsKey(owner), JSON.stringify({
        v: 1, drafts: [...stored.drafts, ...stored.unreadable], deleted: stored.deleted
      }));
    }
    return true;
  } catch {
    return false;
  }
}

/** This operator's drafts, most recently stored first. */
export function readStrategyDrafts(owner: string, storage: Storage | null): StrategyDraft[] {
  return readStored(owner, storage).drafts.sort((left, right) => right.updatedAt.localeCompare(left.updatedAt));
}

function draftName(definition: StrategyDefinition, base: SavedIdentity | null, previous: string | undefined): string {
  // eslint-disable-next-line no-control-regex -- the host refuses control characters in names
  const plain = (definition.name || base?.definitionId || "Untitled strategy").replace(/[\u0000-\u001f\u007f-\u009f]/g, " ").trim() || "Untitled strategy";
  const suffix = previous?.endsWith(CONFLICT_COPY_SUFFIX) ? CONFLICT_COPY_SUFFIX : "";
  return `${plain.slice(0, MAX_DRAFT_NAME_LENGTH - suffix.length).trim()}${suffix}`;
}

/** The draft an editor is working on, found again if a sync conflict moved it to a copy. */
export function findEditedDraft(drafts: StrategyDraft[], handle: DraftHandle | null): StrategyDraft | null {
  return handle ? drafts.find((draft) => draft.editToken === handle.editToken) ?? null : null;
}

/**
 * Stores the editor's content. If the draft it was working on has been replaced (another tab, or
 * another device through sync), the content goes into a new draft and the replacement is left alone.
 */
export function keepStrategyDraft(owner: string, storage: Storage | null, input: {
  handle: DraftHandle | null;
  definition: StrategyDefinition;
  base: SavedIdentity | null;
  now: Date;
  generateId?: GenerateId;
}): KeepDraftResult {
  const generateId = input.generateId ?? defaultId;
  const stored = readStored(owner, storage);
  const current = findEditedDraft(stored.drafts, input.handle);
  if (current && draftContent(current) === draftContent(input)) {
    return { status: "kept", draft: current };
  }
  if (!current && stored.drafts.length >= MAX_STRATEGY_DRAFTS) {
    return { status: "full" };
  }
  const draft: StrategyDraft = {
    id: current?.id ?? generateId("draft"),
    name: draftName(input.definition, input.base, current?.name),
    definition: input.definition,
    base: input.base,
    updatedAt: input.now.toISOString(),
    editToken: generateId("edit"),
    fromOtherDevice: false
  };
  const drafts = current ? stored.drafts.map((entry) => (entry === current ? draft : entry)) : [...stored.drafts, draft];
  return writeStored(owner, storage, { ...stored, drafts }) ? { status: "kept", draft } : { status: "unavailable" };
}

/** Deletes a draft deliberately, here and (once synced) on the operator's other devices. A version the caller has not seen is kept. */
export function discardStrategyDraft(owner: string, storage: Storage | null, handle: DraftHandle): void {
  const stored = readStored(owner, storage);
  const draft = findEditedDraft(stored.drafts, handle);
  if (draft) {
    writeStored(owner, storage, {
      ...stored,
      drafts: stored.drafts.filter((entry) => entry !== draft),
      deleted: [...new Set([...stored.deleted, draft.id])].slice(-200)
    });
  }
}

// --- Against the saved definitions ----------------------------------------------

/** How the saved definition a draft started from stands now. `unknown` until the host's list is loaded. */
export function draftBaseStatus(draft: StrategyDraft, saved: readonly StrategyBuilderDefinitionSummary[] | null): DraftBaseStatus {
  if (!draft.base) return "new";
  if (!saved) return "unknown";
  const current = saved.find((entry) => entry.definitionId === draft.base?.definitionId);
  if (!current) return "deleted";
  return current.revision === draft.base.revision ? "current" : "changed";
}

export function describeDraftBase(draft: StrategyDraft, saved: readonly StrategyBuilderDefinitionSummary[] | null): string {
  const id = draft.base?.definitionId ?? "";
  switch (draftBaseStatus(draft, saved)) {
    case "new":
      return "Never saved as a definition.";
    case "current":
      return `Edits to "${id}", which has not changed since.`;
    case "changed":
      return `"${id}" was saved again after these edits started. Saving will ask you which version to keep.`;
    case "deleted":
      return `"${id}" no longer exists on the host. Save these edits as a new definition.`;
    case "unknown":
      return `Edits to "${id}". The host has not confirmed whether it changed since.`;
  }
}

// --- Exchange between devices -----------------------------------------------------

interface LocalDraftData {
  editToken?: string;
  updatedAt: string;
  fromOtherDevice?: boolean;
}

/** What other devices see of a draft. Times and edit tokens stay on this browser. */
function draftContent(draft: Pick<StrategyDraft, "definition" | "base">): string {
  return JSON.stringify({ v: 1, base: draft.base, definition: draft.definition });
}

function parseContent(content: string): Pick<StrategyDraft, "definition" | "base"> | null {
  try {
    const parsed: unknown = JSON.parse(content);
    if (!isRecord(parsed) || parsed.v !== 1) return null;
    const definition = normalizeDefinition(parsed.definition);
    return definition.ok ? { definition: definition.definition, base: readBase(parsed.base) } : null;
  } catch {
    return null;
  }
}

function toRecord(draft: StrategyDraft): SyncRecord {
  const local: LocalDraftData = { editToken: draft.editToken, updatedAt: draft.updatedAt, fromOtherDevice: draft.fromOtherDevice };
  return { id: draft.id, name: draft.name, content: draftContent(draft), local };
}

export function strategyDraftSyncKey(owner: string): string {
  return `meridian.workstation.strategy-draft-sync.v1:${owner}`;
}

export function strategyDraftCollection(owner: string, storage: Storage | null, generateId: GenerateId = defaultId): WorkspaceCollection {
  return {
    kind: STRATEGY_DRAFT_KIND,
    stateKey: strategyDraftSyncKey(owner),
    idPrefix: "draft",
    read: () => readStored(owner, storage).drafts.map(toRecord),
    place: (record) => {
      const content = parseContent(record.content);
      const stored = readStored(owner, storage);
      const index = stored.drafts.findIndex((entry) => entry.id === record.id);
      if (!content) return "failed";
      if (index < 0 && stored.drafts.length >= MAX_STRATEGY_DRAFTS) return "full";
      const local = record.local as LocalDraftData | undefined;
      const draft: StrategyDraft = {
        id: record.id,
        name: record.name,
        ...content,
        updatedAt: local?.updatedAt ?? "",
        // A conflict copy keeps its editor's token, so that editor carries on in the copy.
        editToken: local?.editToken ?? generateId("edit"),
        fromOtherDevice: local?.fromOtherDevice ?? true
      };
      return writeStored(owner, storage, {
        ...stored, drafts: index < 0 ? [...stored.drafts, draft] : stored.drafts.map((entry) => (entry.id === draft.id ? draft : entry))
      }) ? "kept" : "failed";
    },
    hasRoom: () => readStored(owner, storage).drafts.length < MAX_STRATEGY_DRAFTS,
    remove: (id) => {
      const stored = readStored(owner, storage);
      if (stored.drafts.some((entry) => entry.id === id)) {
        writeStored(owner, storage, { ...stored, drafts: stored.drafts.filter((entry) => entry.id !== id) });
      }
    },
    parse: (item) => {
      const content = item.name && item.content ? parseContent(item.content) : null;
      const local: LocalDraftData = { updatedAt: item.updatedAt };
      return content && item.name ? { id: item.itemId, name: item.name, content: draftContent(content), local } : null;
    },
    readDeletions: () => readStored(owner, storage).deleted,
    clearDeletions: (ids) => {
      if (ids.length === 0) return;
      const stored = readStored(owner, storage);
      writeStored(owner, storage, { ...stored, deleted: stored.deleted.filter((id) => !ids.includes(id)) });
    }
  };
}
