import { useEffect, useRef } from "react";
import type { SecurityPublication } from "./security-passport-editor.view-model";

export function SecurityPublicationNotice({ publication }: { publication: SecurityPublication }) {
  const notice = useRef<HTMLDivElement>(null);
  useEffect(() => {
    // The impact review collapses after publishing. Follow the result unless the operator
    // moved to another control while waiting for the response.
    const active = document.activeElement;
    if (active && active !== document.body && !active.matches(":disabled")) return;
    notice.current?.focus({ preventScroll: true });
    notice.current?.scrollIntoView?.({ block: "center", behavior: "instant" });
  }, [publication]);

  const { version, required, candidates } = publication;
  return (
    <div ref={notice} role="status" aria-atomic="true" tabIndex={-1} className="space-y-1 text-sm">
      <p>Published as version {version}.</p>
      {required === false ? <p>No restatement required.</p> : (
        <div className="space-y-1 border-l-2 border-warning pl-3">
          <p className="font-semibold">{required ? "Restatement required." : "Restatement status unavailable."}</p>
          {required && candidates !== null && candidates > 0 && (
            <p>{candidates} {candidates === 1 ? "report pack" : "report packs"} proposed for review.</p>
          )}
          <p>Review the affected period in Reporting.</p>
        </div>
      )}
    </div>
  );
}
