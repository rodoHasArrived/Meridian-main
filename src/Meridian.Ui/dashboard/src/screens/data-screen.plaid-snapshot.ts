import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import type { PlaidPublicTokenExchangeResult } from "@/types";

type PlaidItem = PlaidPublicTokenExchangeResult["item"];
type PlaidAccounts = PlaidPublicTokenExchangeResult["accounts"];

function text(value: unknown) {
  return typeof value === "string" ? value.trim() : "";
}

// PlaidItemStatusDto may be serialized as a number, unlike the string-valued environment.
function itemStatus(value: PlaidItem["status"]) {
  switch (typeof value === "string" ? value.toLowerCase() : value) {
    case 0: case "linked": return "Linked";
    case 1: case "requiresupdate": return "Update required";
    case 2: case "revoked": return "Revoked";
    case 3: case "error": return "Connection error";
    default: return "Status unknown";
  }
}

export function plaidEnvironment(value?: string | null) {
  return ["Sandbox", "Development", "Production"].find(name => name.toLowerCase() === text(value).toLowerCase());
}

function instant(value?: string | null) {
  // Reject zone-less dates rather than assigning the operator's local time zone.
  if (!value || !/(?:Z|[+-]\d{2}:\d{2})$/i.test(text(value))) return null;
  const time = Date.parse(value);
  return Number.isFinite(time) ? time : null;
}

export function plaidTimestamp(value?: string | null) {
  const time = instant(value);
  return time === null ? VALUE_STATE_LABELS.unavailable : formatTimestamp(new Date(time));
}

// Whitelist the fields we retain. Item reads also carry a credential key, cursor and error text.
function itemSnapshot(item: PlaidItem) {
  const id = text(item?.itemId);
  if (!id || id !== item.itemId) return null;
  return {
    id,
    name: text(item.institutionName) || "Institution name unavailable",
    environment: plaidEnvironment(item.environment) ?? VALUE_STATE_LABELS.unavailable,
    status: itemStatus(item.status),
    linkedAt: plaidTimestamp(item.linkedAt),
    lastSyncedAt: plaidTimestamp(item.lastSyncedAt),
    consentExpiry: plaidTimestamp(item.consentExpiresAt),
    expiresAt: instant(item.consentExpiresAt),
    incomplete: typeof item.transactionsSyncIncomplete === "boolean" ? item.transactionsSyncIncomplete : null
  };
}

export type PlaidItemSnapshot = NonNullable<ReturnType<typeof itemSnapshot>>;

export function plaidItemSnapshots(items: PlaidItem[]) {
  if (!Array.isArray(items)) return null;
  const snapshots: PlaidItemSnapshot[] = [];
  const seen = new Set<string>();
  for (const item of items) {
    const snapshot = itemSnapshot(item);
    if (!snapshot || seen.has(snapshot.id.toLowerCase())) return null;
    seen.add(snapshot.id.toLowerCase());
    snapshots.push(snapshot);
  }
  return snapshots;
}

function mappedId(value: unknown) {
  const id = normalizeFundAccountGuid(text(value))?.toLowerCase();
  return id === "00000000-0000-0000-0000-000000000000" ? undefined : id;
}

export function plaidAccountSnapshots(accounts: PlaidAccounts, itemId: string) {
  if (!Array.isArray(accounts)) return null;
  const seen = new Set<string>();
  const targets = new Set<string>();
  const conflicts = new Set<string>();
  for (const account of accounts) {
    const id = text(account?.plaidAccountId);
    if (!id || seen.has(id) || account.itemId !== itemId) return null;
    seen.add(id);
    const target = mappedId(account.meridianAccountId);
    if (target && targets.has(target)) conflicts.add(target);
    if (target) targets.add(target);
  }

  return accounts.map(account => {
    const target = mappedId(account.meridianAccountId);
    const mask = text(account.mask).slice(-4);
    const type = text(account.type);
    const mapping = target ? conflicts.has(target) ? "Mapping conflict" : "Mapped"
      : account.meridianAccountId === null ? "Unmapped" : "Mapping unverified";
    return {
      name: text(account.name) || "Plaid account",
      detail: [mask && `mask ${mask}`, type, text(account.subtype)].filter(Boolean).join(" | "),
      mapping,
      bankAccountId: mapping === "Mapped" && type.toLowerCase() === "depository" ? target : undefined
    };
  });
}

export type PlaidAccountSnapshots = ReturnType<typeof plaidAccountSnapshots>;

export function plaidExchangeSnapshot(result: PlaidPublicTokenExchangeResult) {
  const item = itemSnapshot(result.item);
  if (!item) return null;
  return {
    item,
    accounts: plaidAccountSnapshots(result.accounts, item.id),
    requestId: text(result.requestId)
  };
}
