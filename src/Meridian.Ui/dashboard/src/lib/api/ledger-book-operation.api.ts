import { apiGetJson, apiPostJson } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { routeWithParam } from "@/lib/workstation-endpoints";
import type { ChangeLedgerBookOperationRequest, LedgerBookOperation } from "@/types/ledger-book-operation";

/** Reads who may approve one book's work, with every earlier change. */
export async function getLedgerBookOperation(ledgerBookId: string, signal?: AbortSignal) {
  return forBook(ledgerBookId, await apiGetJson<LedgerBookOperation>(route(ledgerBookId), { signal, allowDevelopmentFallback: false }));
}

/** Records a change. It affects later steps only. Labels already given stay. */
export async function changeLedgerBookOperation(ledgerBookId: string, request: ChangeLedgerBookOperationRequest) {
  return forBook(ledgerBookId, await apiPostJson<LedgerBookOperation>(route(ledgerBookId), request, { allowDevelopmentFallback: false }));
}

function route(ledgerBookId: string) {
  return routeWithParam(UI_API_ROUTES.LedgerBookOperation, "ledgerBookId", ledgerBookId);
}

function forBook(ledgerBookId: string, operation: LedgerBookOperation) {
  if (operation?.ledgerBookId?.toLowerCase() !== ledgerBookId.toLowerCase()) {
    throw new Error("The approval setting does not match the selected book.");
  }
  return operation;
}
