import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { getFamilyReturns } from "@/lib/api/family-office.api";
import { isApiError } from "@/lib/api-errors";
import { formatAmountWithCode, VALUE_STATE_LABELS } from "@/lib/format";
import { formatReturn, isShown, method } from "@/screens/portfolio-screen.return-figures";
import type { PerformanceReturnFigure } from "@/types";
import type { FamilyReturns, FamilyReturnScope } from "@/types/family-office.types";

const KIND_LABELS: Record<string, string> = { Total: "Whole household", Entity: "Owner", Account: "Account" };
const scopeKey = (scope: FamilyReturnScope) => `${scope.scopeKind}:${scope.scopeId}`;
const scopeName = (scope: FamilyReturnScope) => scope.scopeKind === "Total" ? "Total" : scope.displayName;
const amount = (value: number | null | undefined, scope: FamilyReturnScope) =>
  formatAmountWithCode(value, scope.currency, { fallback: VALUE_STATE_LABELS.unavailable });
const isMoneyWeighted = (figure: PerformanceReturnFigure) => figure.convention === "MoneyWeighted";

function returnCell(figure: PerformanceReturnFigure | undefined) {
  if (!figure || !isShown(figure)) return "Withheld";
  const approximate = figure.convention.includes("Dietz") ? " (approximate)" : "";
  return `${formatReturn(figure.value)}${approximate}`;
}

const COLUMNS: DenseDataTableColumn<FamilyReturnScope>[] = [
  { id: "scope", label: "Accounts", rowHeader: true, render: scopeName },
  { id: "kind", label: "Level", render: scope => `${KIND_LABELS[scope.scopeKind] ?? scope.scopeKind}${scope.scopeKind === "Account" ? "" : `, ${scope.accountCount} account${scope.accountCount === 1 ? "" : "s"}`}` },
  { id: "period", label: "Period", render: scope => scope.periodStart && scope.periodEnd ? `${scope.periodStart} to ${scope.periodEnd}` : "Not measurable" },
  { id: "opening", label: "Opening value", numeric: true, render: scope => amount(scope.openingValue, scope) },
  { id: "paid-in", label: "Net paid in", numeric: true, render: scope => amount(scope.netPaidIn, scope) },
  { id: "closing", label: "Closing value", numeric: true, render: scope => amount(scope.closingValue, scope) },
  { id: "time", label: "Time-weighted", numeric: true, render: scope => returnCell(scope.figures.find(figure => !isMoneyWeighted(figure))) },
  { id: "money", label: "Money-weighted", numeric: true, render: scope => returnCell(scope.figures.find(isMoneyWeighted)) }
];

const REVIEW_ACTIONS: Record<string, string> = {
  SearchLimit: "Too many possible matches. Check equal amounts within five days of each other and verify the posted journals.",
  Ambiguous: "Competing transfers. Check both accounts and any linked transfers beyond these dates.",
  MissingCounterparty: "Missing counterparty. Confirm the other account, currency and transfer date.",
  DuplicateIdentity: "Duplicate transaction. Check the original activity and its revisions.",
  DisputedJournal: "Disputed journal. Verify both sides against the current posting.",
  InvalidEvidence: "Incomplete evidence. Confirm the transaction identity, currency and category."
};

function TransferReview({ scope }: { scope: FamilyReturnScope }) {
  if (!scope.transferReview?.length) return null;
  return <div className="my-2 text-xs">
    <h4 className="font-medium">Cash activity to review</h4>
    <ul className="space-y-1">
      {scope.transferReview.map(item => <li key={item.reason}>
        <strong>{item.count} {item.count === 1 ? "row" : "rows"}</strong>
        {" · "}{item.firstDate}{item.lastDate !== item.firstDate && ` to ${item.lastDate}`}{". "}
        {REVIEW_ACTIONS[item.reason] ?? "Check the source account activity."}
      </li>)}
    </ul>
    {scope.transferReview.some(item => item.count > 3) && <p>Up to three examples per issue are shown below.</p>}
  </div>;
}

/** Each message once. Both methods usually give the same reason. */
const messages = (scope: FamilyReturnScope) => [...new Set([
  ...scope.missingHistory, ...scope.notes,
  ...scope.figures.flatMap(figure => figure.reasons.length && !isShown(figure)
    ? figure.reasons : figure.reasons.map(reason => `${method(figure).name}: ${reason}`))
])];

/** Returns for the household, each owner and each account. Read on request, because it covers every account's history. */
export function FamilyOfficeReturns({ familyOfficeId }: { familyOfficeId: string }) {
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [result, setResult] = useState<FamilyReturns | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  const clear = () => {
    active.current?.abort();
    setBusy(false);
    setResult(null);
    setFailure("");
  };
  const measure = async () => {
    clear();
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    try {
      const next = await getFamilyReturns(familyOfficeId, from, to, controller.signal);
      if (!controller.signal.aborted) setResult(next);
    } catch (error) {
      if (controller.signal.aborted) return;
      setFailure(isApiError(error) && [401, 403].includes(error.status) ? "You do not have access to the history of every account in this household."
        : isApiError(error) && error.status === 400 ? error.message : "Returns could not be measured. Try again.");
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  };

  const reversed = !!from && !!to && from > to;
  const withMessages = (result?.scopes ?? []).filter(scope => scope.transferReview?.length || messages(scope).length > 0);
  return <section className="flex flex-col gap-3 text-sm" aria-labelledby="family-office-returns-heading" aria-busy={busy}>
    <h2 id="family-office-returns-heading" className="text-base font-semibold text-foreground">Returns</h2>
    <p className="text-muted-foreground">
      Time-weighted shows how the investments did. Money-weighted shows what your money earned, counting when it was paid in or out.
      Transfers between your own accounts are not deposits. A return is withheld when the history cannot support it. Private assets are not included.
    </p>
    <div className="flex flex-wrap items-end gap-3">
      <label>From (optional)
        <Input type="date" className="mt-1" value={from} onChange={event => { clear(); setFrom(event.target.value); }} />
      </label>
      <label>To (optional)
        <Input type="date" className="mt-1" value={to} onChange={event => { clear(); setTo(event.target.value); }} />
      </label>
      <Button size="sm" variant="outline" disabled={busy || reversed}
        disabledReason={reversed ? "The first date must not be after the last." : "A request is in progress."}
        onClick={() => void measure()}>Measure returns</Button>
    </div>
    <div role="status" className="text-xs">{busy ? "Reading each account's history…" : ""}</div>
    {failure && <StatusBanner role="alert" tone="danger" title="Returns not measured" detail={failure} />}
    {result && <>
      <DenseDataTable columns={COLUMNS} rows={result.scopes} getRowId={scopeKey} ariaLabel="Household returns"
        caption="Returns are for the whole period, not per year. Each line uses the longest period its accounts share, so periods can differ." emptyText="No investment account is counted in the total." />
      {result.notes.map(note => <p key={note} className="text-xs text-muted-foreground">{note}</p>)}
      {withMessages.length > 0 && (
        <details open={result.scopes.some(scope => scope.scopeKind === "Total" && !scope.figures.some(isShown))}>
          <summary>What limits these returns</summary>
          {withMessages.map(scope => (
            <div key={scopeKey(scope)} className="mt-2 wrap-anywhere">
              <h3 className="text-xs font-medium">{scopeName(scope)}</h3>
              <TransferReview scope={scope} />
              <ul className="list-disc pl-5 text-xs text-muted-foreground">{messages(scope).map(text => <li key={text}>{text}</li>)}</ul>
            </div>
          ))}
        </details>
      )}
    </>}
  </section>;
}
