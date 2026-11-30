// The fund account the shell's operating scope selects, as a canonical GUID or null. Screens
// that submit account-scoped commands outside the Trading route (the Live Quotes quick ticket)
// read it here instead of each re-deriving scope from the URL. Outside the shell (isolated screen
// tests, pop-out panes) there is none, and such a screen must refuse account-scoped commands.
import { createContext, useContext, type ReactNode } from "react";

const OperatingFundAccountContext = createContext<string | null>(null);

export function OperatingFundAccountProvider({ value, children }: { value: string | null; children: ReactNode }) {
  return <OperatingFundAccountContext.Provider value={value}>{children}</OperatingFundAccountContext.Provider>;
}

/** The shell's operating fund account, or null when none is selected or no shell is mounted. */
export function useOperatingFundAccountId(): string | null {
  return useContext(OperatingFundAccountContext);
}
