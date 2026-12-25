import { useState } from "react";
import { Button } from "@/components/ui/button";
import { confirmBankAccess, renewBankAccess } from "@/lib/api/bank-connections.api";
import { presentApiError } from "@/lib/api-errors";

const services = { renew: renewBankAccess, confirm: confirmBankAccess };

/** Renews the bank login that is already linked, so its accounts and history stay with it. */
export function BankAccessRenewal({ itemId, name, onRenewed, api = services }: {
  itemId: string;
  name: string;
  onRenewed: () => void;
  api?: { renew: (itemId: string) => Promise<unknown>; confirm: (itemId: string) => Promise<unknown> };
}) {
  const [state, setState] = useState<{ busy: boolean; failure: string | null }>({ busy: false, failure: null });

  async function run(action: (itemId: string) => Promise<unknown>) {
    setState({ busy: true, failure: null });
    try {
      await action(itemId);
      setState({ busy: false, failure: null });
      onRenewed();
    } catch (error) {
      setState({ busy: false, failure: presentApiError(error, "The bank's access could not be renewed. Try again.").summary });
    }
  }

  return <div className="grid gap-1">
    <div className="flex flex-wrap gap-2">
      <Button size="sm" variant="outline" disabled={state.busy} aria-label={`Sign in to bank again: ${name}`} onClick={() => void run(api.renew)}>Sign in to bank again</Button>
      <Button size="sm" variant="ghost" disabled={state.busy} aria-label={`Check access: ${name}`} title="Use this if you already renewed access at the bank"
        onClick={() => void run(id => api.confirm(id))}>Check access</Button>
    </div>
    {state.failure ? <p role="alert" className="text-xs text-danger">{state.failure}</p> : null}
  </div>;
}
