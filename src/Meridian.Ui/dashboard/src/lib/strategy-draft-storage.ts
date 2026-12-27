// Where the Strategy Builder keeps unsaved drafts on this browser, and who they belong to. Kept
// apart from the builder so the shell can tell whether drafts exist without loading the builder.
import { createContext, useContext } from "react";

const DRAFTS_KEY_PREFIX = "meridian.workstation.strategy-drafts.v1:";

/** Drafts are per operator and company, so a shared browser never shows one operator another's drafts. */
export function strategyDraftOwner(username: string | null | undefined, companyId: string | null | undefined): string | null {
  return username ? JSON.stringify([username, companyId ?? null]) : null;
}

export function strategyDraftsKey(owner: string): string {
  return `${DRAFTS_KEY_PREFIX}${owner}`;
}

export function hasStoredStrategyDrafts(owner: string | null, storage: Storage | null): boolean {
  try {
    return owner !== null && storage?.getItem(strategyDraftsKey(owner)) != null;
  } catch {
    return false;
  }
}

/** The signed-in operator whose drafts the builder keeps; null keeps nothing. */
export const StrategyDraftOwnerContext = createContext<string | null>(null);

export function useStrategyDraftOwner(): string | null {
  return useContext(StrategyDraftOwnerContext);
}
