import { useLayoutEffect, useRef, useState } from "react";
import { getJournalOrder } from "@/lib/api/execution-workflows.api";
import { isApiError } from "@/lib/api-errors";

type Submission = { account: string; id: string };
export type JournalFeedback = {
  state: "unconfirmed" | "loading" | "nonterminal" | "failed" | "terminal";
  message: string;
};

/** Only an identity-matched terminal journal record can retire the submission hold. */
export function useJournalRecheck(submission: Submission | null, scope: string, open: boolean,
  orderId: string | null, onTerminal: (id: string, status: string) => void) {
  const request = useRef<AbortController | null>(null);
  const [result, setResult] = useState<(JournalFeedback & { submission: Submission }) | null>(null);
  useLayoutEffect(() => { setResult(null); }, [scope, open]);
  useLayoutEffect(() => () => {
    request.current?.abort();
    request.current = null;
  }, [scope, submission, open]);

  async function check() {
    if (!submission || request.current) return;
    const { account, id } = submission;
    const controller = new AbortController();
    request.current = controller;
    const report = (state: JournalFeedback["state"], detail: string) => {
      setResult({ submission, state, message: `${detail} Do not resubmit.` });
    };
    report("loading", `Checking the journal for submission ${id}…`);
    try {
      const order = await getJournalOrder(account, id, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (order?.orderId !== id || order.accountId?.toLowerCase() !== account || !order.status?.trim()) {
        report("failed", `The journal could not verify submission ${id} for this account. Check again.`);
      } else if (!["Filled", "Cancelled", "Rejected", "Expired"].includes(order.status) &&
          !(order.status === "Interrupted" && order.scope === "local-paper:paper" &&
            order.events?.some(event => event.kind === "PaperOrderInterrupted"))) {
        report("nonterminal", `Journal status for ${id}: ${order.status}. The outcome is not final. Check again later.`);
      } else {
        setResult({ submission, state: "terminal", message: `Retained outcome for ${id}: ${order.status}. Review its journal before creating a new order.` });
        onTerminal(id, order.status);
      }
    } catch (error) {
      if (controller.signal.aborted) return;
      report("failed", isApiError(error) && error.status === 404
        ? `No journal record found for ${id}. The outcome is still unconfirmed. Check again later.`
        : `Journal lookup failed for ${id}. The outcome is still unconfirmed. Try again.`);
    } finally {
      if (request.current === controller) request.current = null;
    }
  }

  let feedback: JournalFeedback | null = null;
  if (submission) {
    feedback = result?.submission === submission
      ? result : { state: "unconfirmed", message: `Submission ${submission.id} is unconfirmed. Check the journal. Do not resubmit.` };
  } else if (result?.state === "terminal" && result.submission.id === orderId) {
    feedback = result;
  }
  return { feedback, check };
}
