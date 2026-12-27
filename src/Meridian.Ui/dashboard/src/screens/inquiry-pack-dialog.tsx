import { useEffect, useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { loadBrokerCash } from "@/lib/api/broker-statement-cash.api";
import { copyTextToClipboard, downloadCsv, downloadText } from "@/lib/csv";
import { inquiryCsv, inquiryFromBrokerCash, inquiryFromCase, inquiryText, type InquiryPack } from "@/lib/inquiry-pack";
import type { ReconciliationBreakQueueItem } from "@/types";

const PREVIEW_CLASS = "max-h-64 overflow-auto whitespace-pre-wrap break-words rounded border border-border p-3 font-mono text-xs";

/** Shows the whole question before anything can be copied or saved. Meridian sends nothing. */
export function InquiryPackButton({ load, describe }: {
  load: InquiryPack | ((signal: AbortSignal) => Promise<InquiryPack>);
  /** Tells apart several buttons on one screen, e.g. "Fee, statement row 3". */
  describe?: string;
}) {
  const [open, setOpen] = useState(false);
  return <>
    <Button size="sm" variant="outline" onClick={() => setOpen(true)}
      aria-label={describe ? `Prepare a question for the broker or bank about ${describe}` : undefined}>Prepare a question for the broker or bank</Button>
    {open ? <InquiryPackDialog load={load} onClose={() => setOpen(false)} /> : null}
  </>;
}

function InquiryPackDialog({ load, onClose }: { load: Parameters<typeof InquiryPackButton>[0]["load"]; onClose: () => void }) {
  const titleId = useId();
  const helpId = useId();
  const [pack, setPack] = useState<InquiryPack | null>(typeof load === "function" ? null : load);
  const [notice, setNotice] = useState("");
  const [failed, setFailed] = useState(false);
  // Read once for this opening: a parent refresh must not change the preview under the operator.
  const [read] = useState(() => (typeof load === "function" ? load : null));
  useEffect(() => {
    if (!read) return;
    const controller = new AbortController();
    read(controller.signal).then(result => { if (!controller.signal.aborted) setPack(result); })
      .catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [read]);

  const text = pack ? inquiryText(pack) : "";
  const csv = pack ? inquiryCsv(pack) : "";
  const report = (done: boolean, success: string) => setNotice(done ? success : "This browser did not allow it. Select the text below and copy it.");
  return <Dialog open onOpenChange={next => { if (!next) onClose(); }}>
    <DialogContent aria-labelledby={titleId} aria-describedby={helpId} className="max-w-2xl">
      <DialogCloseButton label="Close question" onClick={onClose} />
      <DialogHeader>
        <DialogTitle id={titleId}>Question for the broker or bank</DialogTitle>
        <DialogDescription id={helpId}>
          Check this before you share it. It leaves out internal notes, names and record numbers, and masks the account. Meridian sends nothing.
        </DialogDescription>
      </DialogHeader>
      {failed ? <p role="alert" className="text-sm">The source entries could not be read. Check your statement and brokerage access, then try again.</p>
        : !pack ? <p role="status" className="text-sm">Loading the source entries…</p> : <div className="space-y-3 text-sm">
          <pre aria-label="Text preview" tabIndex={0} className={PREVIEW_CLASS}>{text}</pre>
          <details>
            <summary>CSV preview</summary>
            <pre aria-label="CSV preview" tabIndex={0} className={PREVIEW_CLASS}>{csv}</pre>
          </details>
          <div className="flex flex-wrap gap-2">
            <Button size="sm" onClick={() => void copyTextToClipboard(text).then(done => report(done, "Text copied."))}>Copy text</Button>
            <Button size="sm" variant="outline" onClick={() => report(downloadText("statement-question.txt", text), "Text file saved.")}>Download text</Button>
            <Button size="sm" variant="outline" onClick={() => report(downloadCsv("statement-question.csv", csv), "CSV file saved.")}>Download CSV</Button>
          </div>
          <p role="status">{notice}</p>
        </div>}
    </DialogContent>
  </Dialog>;
}

/** The finding a broker cash case was opened from: run, review and row. */
function brokerCashSource(item: ReconciliationBreakQueueItem): [string, string, string] | null {
  const match = item.sourceType === "broker-statement-cash" ? /^broker-statement-cash:\/\/([^/]+)\/([^/]+)\/([^/]+)$/.exec(item.sourceReference ?? "") : null;
  return match ? [decodeURIComponent(match[1]), decodeURIComponent(match[2]), decodeURIComponent(match[3])] : null;
}

/** Offered only where the case holds, or points to, entries the broker or bank would recognise. */
export function CaseInquiryPack({ item }: { item: ReconciliationBreakQueueItem }) {
  const source = brokerCashSource(item);
  if (source) return <InquiryPackButton load={async signal => {
    const [runId, reviewId, rowId] = source;
    const row = (await loadBrokerCash(runId, signal, reviewId)).selected?.rows.find(entry => entry.rowId === rowId);
    if (!row) throw new Error("The finding is no longer in its review.");
    return inquiryFromBrokerCash(row, item.externalAccountId);
  }} />;
  const pack = inquiryFromCase(item);
  return pack ? <InquiryPackButton load={pack} /> : null;
}
