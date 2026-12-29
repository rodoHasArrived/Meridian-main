import { createContext, useCallback, useContext, useState, type PropsWithChildren } from "react";

type Submission = { account: string; id: string };
type Submissions = Partial<Record<string, Submission>>;

function useRecoveryState() {
  return useState<Submissions>({});
}

const RecoveryContext = createContext<ReturnType<typeof useRecoveryState> | null>(null);

/**
 * Mounted within the authenticated operator boundary. Navigation may unmount a ticket
 * while a write is in flight. Keep just the journal lookup identity until confirmed.
 * Scoped paper tickets use their separately retained, server-keyed receipts.
 */
export function OrderRecoveryProvider({ children }: PropsWithChildren) {
  const value = useRecoveryState();
  return <RecoveryContext.Provider value={value}>{children}</RecoveryContext.Provider>;
}

export function useOrderRecovery(account: string | null) {
  const local = useRecoveryState();
  const [submissions, update] = useContext(RecoveryContext) ?? local;
  const key = account?.trim().toLowerCase();
  const retain = useCallback((id: string) => {
    if (key) update(previous => ({ ...previous, [key]: { account: key, id } }));
  }, [key, update]);
  const clear = useCallback((id: string) => {
    if (!key) return;
    update(previous => {
      if (previous[key]?.id !== id) return previous;
      const remaining = { ...previous };
      delete remaining[key];
      return remaining;
    });
  }, [key, update]);
  return { unconfirmed: (key && submissions[key]) || null, retain, clear };
}
