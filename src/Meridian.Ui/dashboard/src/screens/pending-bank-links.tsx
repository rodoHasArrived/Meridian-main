import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { formatTimestamp } from "@/lib/format";
import {
  approveBankMapping, listPendingBankLinks, recoverBankLink, removeBankLink,
  type PendingBankLink, type PendingLinkReview
} from "@/lib/api/pending-bank-links.api";

function guidance(link: PendingBankLink) {
  if (link.status === "RemovalUncertain" && link.canRecover) return "The host supplied a removal confirmation. Finish local cleanup using the verified receipt. No new removal will be sent.";
  if (link.status === "RemovalUncertain") return "Removal is unconfirmed. Check with Plaid before taking further action. Meridian will not repeat it.";
  if (link.status === "RemovedAtProvider") return "Plaid confirmed removal. Finish local cleanup to clear the remaining token and account list.";
  if (link.status === "ExchangeIncomplete") return link.canRecover
    ? "The exchange stopped early. Verify the saved access and original account selection with Plaid."
    : "No usable token was retained. Verify the item with Plaid before linking again.";
  if (link.accounts.some(account => account.type === "investment")) return "Use Review investment holdings for a single investment account. Your host administrator must configure an investment mapping.";
  if (link.canApprove) return "Compare each bank account with the proposed Meridian account before approving.";
  return "Ask the host administrator to verify the item and all account mappings before approval.";
}

type Action = (request: () => Promise<unknown>, success: string) => Promise<void>;

function PendingItem({ link, run, busy }: { link: PendingBankLink; run: Action; busy: boolean }) {
  const [remove, setRemove] = useState(false);
  const [confirmation, setConfirmation] = useState("");
  return <article className="grid gap-2 border-t border-border py-3 text-sm" aria-label={link.institution + " pending link"}>
    <h4 className="font-medium">{link.institution} · {link.connectionId}</h4>
    <p className="break-all text-xs text-muted-foreground">{formatTimestamp(link.linkedAt)} · Item <code>{link.itemId}</code></p>
    <p>{guidance(link)}</p>
    <div className="overflow-x-auto">
      <DenseDataTable ariaLabel={link.institution + " account mapping"} rows={link.accounts}
        emptyText="No linked accounts were returned." getRowId={account => account.accountId} maxVisibleRows={null} columns={[
          { id: "name", label: "Bank account", rowHeader: true,
            render: account => <>{account.name} {account.mask ? "…" + account.mask.slice(-4) : ""}</> },
          { id: "accountId", label: "Plaid account ID", className: "break-all font-mono", render: account => account.accountId },
          { id: "target", label: "Meridian account", className: "break-all",
            render: account => account.targetId ? <>{account.targetName}<br />{account.targetId}</> : "Unmapped" }
        ]} />
    </div>
    {!remove && <div className="flex flex-wrap gap-2">
      {link.canApprove && link.mappingVersion && <Button size="sm" disabled={busy}
        onClick={() => void run(() => approveBankMapping(link), "Mapping approved. The normal sync permissions now apply.")}>Approve mapping</Button>}
      {link.canRecover && <Button size="sm" disabled={busy} onClick={() => void run(() => recoverBankLink(link),
        link.status === "RemovedAtProvider" || link.status === "RemovalUncertain" ? "Local cleanup completed." : "Exchange recovered. Review the account mapping.")}>
        {link.status === "RemovedAtProvider" || link.status === "RemovalUncertain" ? "Finish cleanup" : "Verify with Plaid"}</Button>}
      {link.canRemove && <Button size="sm" variant="outline" disabled={busy} onClick={() => setRemove(true)}>Remove pending link</Button>}
    </div>}
    {remove && <fieldset disabled={busy} className="grid gap-2 rounded border border-danger p-3">
      <legend className="font-medium">Revoke access at Plaid</legend>
      <p>This permanently disconnects all accounts on this item. To connect them again you will need a new sign-in.</p>
      <label className="grid gap-1">Type the item ID to confirm removal
        <Input autoComplete="off" value={confirmation} onChange={event => setConfirmation(event.target.value)} />
      </label>
      <div className="flex gap-2">
        <Button size="sm" variant="outline" onClick={() => { setRemove(false); setConfirmation(""); }}>Cancel</Button>
        <Button size="sm" variant="destructive" disabled={!confirmation || confirmation !== link.itemId}
          onClick={() => void run(() => removeBankLink(link, confirmation), "Plaid confirmed removal. The local token was cleared.")}>Revoke and remove</Button>
      </div>
    </fieldset>}
  </article>;
}

export function PendingBankLinks({ onChange }: { onChange: () => Promise<void> }) {
  const [review, setReview] = useState<PendingLinkReview>();
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [failed, setFailed] = useState(false);
  const current = useRef<AbortController | null>(null);
  useEffect(() => () => current.current?.abort(), []);

  async function load() {
    current.current?.abort();
    const controller = new AbortController();
    current.current = controller;
    setBusy(true);
    setFailed(false);
    setReview(undefined);
    try {
      const result = await listPendingBankLinks(controller.signal);
      if (!controller.signal.aborted) setReview(result);
    } catch {
      if (!controller.signal.aborted) setFailed(true);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  const run: Action = async (request, success) => {
    const controller = current.current;
    if (busy || !controller || controller.signal.aborted) return;
    setBusy(true);
    setMessage("");
    try {
      await request();
      if (!controller.signal.aborted) setMessage(success);
    } catch {
      if (!controller.signal.aborted) setMessage("Action unconfirmed. Check the latest link status before continuing.");
    } finally {
      if (!controller.signal.aborted) await Promise.all([load(), onChange()]);
    }
  };

  return <section className="grid gap-2 py-2" aria-label="Pending bank links">
    <div className="flex flex-wrap items-center gap-3">
      <Button size="sm" variant="outline" disabled={busy} onClick={() => void load()}>
        {review ? "Refresh pending links" : "Review pending bank links"}
      </Button>
      {busy && <span role="status">Checking bank link status…</span>}
      {review && <span className="text-xs text-muted-foreground">Sync and transfers stay blocked for pending items.</span>}
    </div>
    {message && <p role="status" className="text-sm">{message}</p>}
    {failed && <p role="alert" className="text-sm">Cannot read pending links. Check credential permissions and the selected company.</p>}
    {review && !review.items.length && !review.attempts.length && <p className="text-sm">No pending bank links for this company.</p>}
    {review?.attempts.map(attempt => <p key={attempt.attemptId} className="break-all text-sm">
      {attempt.connectionId} · {formatTimestamp(attempt.startedAt)} · Unresolved exchange <code>{attempt.attemptId}</code>.
      Check Plaid for an orphaned item before trying again.
    </p>)}
    {review?.items.map(link => <PendingItem key={link.itemId} link={link} busy={busy} run={run} />)}
  </section>;
}
