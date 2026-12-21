import { useEffect, useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { pluralizeCount } from "@/lib/format";
import { getReportAmountBindings } from "@/lib/report-amount-proof-api";
import type { ReportLedgerAmountBinding } from "@/types/report-amount-proof";
import type { GovernedReportingRun } from "@/types/reporting-governance";
import { isCurrentCashLine, RetainedCashBridge } from "./reporting-retained-amounts.cash-bridge";
import { RetainedAmountValue } from "./reporting-retained-amounts.value";

interface AmountState {
  key: string;
  bindings: ReportLedgerAmountBinding[];
  error: string | null;
}

/** One report surface over retained amounts; never reconstructs balances from live journals. */
export function ReportingRetainedAmountsPanel({ run }: { run: Pick<GovernedReportingRun, "runId" | "scope" | "snapshot"> }) {
  const scopeKey = JSON.stringify([run.runId, run.scope.tenantId, run.scope.companyId, run.scope.organizationId,
    run.scope.fundId, run.scope.bookId, run.scope.periodId, run.snapshot.sourceCheckpointHash]);
  const [result, setResult] = useState<AmountState | null>(null);
  const [retry, setRetry] = useState(0);
  const [cashLinesOnly, setCashLinesOnly] = useState(false);
  const recordsId = useId();

  useEffect(() => {
    const controller = new AbortController();
    const [runId, tenantId, companyId, organizationId, fundId, bookId, periodId, checkpointHash] = JSON.parse(scopeKey) as string[];
    setResult(null);
    setCashLinesOnly(false);
    void getReportAmountBindings(runId!, { signal: controller.signal }).then((bindings) => {
      if (controller.signal.aborted) return;
      const valid = Array.isArray(bindings) && bindings.every((binding) =>
        binding && typeof binding.amountId === "string" && binding.amountId.length > 0 &&
        binding.subjectId === `report:${runId}:${binding.amountId}` &&
        typeof binding.label === "string" && binding.label.trim().length > 0 &&
        typeof binding.amount === "number" && Number.isFinite(binding.amount) &&
        typeof binding.currency === "string" && /^[A-Z]{3}$/.test(binding.currency) &&
        binding.scope?.tenantId === tenantId && !!tenantId &&
        binding.scope.companyId === companyId && !!companyId &&
        binding.scope.fundProfileId === fundId && !!fundId &&
        binding.scope.ledgerBookId === bookId && !!bookId &&
        binding.scope.periodId === periodId && !!periodId &&
        typeof checkpointHash === "string" && /^[a-fA-F0-9]{64}$/.test(checkpointHash) &&
        binding.sourceSnapshotHash === checkpointHash &&
        (!binding.amountPassport || (
          binding.amountPassport.identity?.subjectKind === "ledger-amount" &&
          binding.amountPassport.identity.subjectId === binding.subjectId &&
          binding.amountPassport.identity.revision === checkpointHash &&
          binding.amountPassport.identity.scope?.tenantId === tenantId &&
          binding.amountPassport.identity.scope.companyId === companyId &&
          binding.amountPassport.identity.scope.organizationId === organizationId &&
          binding.amountPassport.identity.scope.fundProfileId === fundId &&
          binding.amountPassport.identity.scope.ledgerBookId === bookId &&
          binding.amountPassport.identity.scope.periodId === periodId &&
          binding.amountPassport.currency === binding.currency
        )) &&
        hasRetainedEntryIds(binding.journalEntryIds) && hasRetainedEntryIds(binding.ledgerEntryIds));
      const unique = valid && new Set(bindings.map((binding) => binding.amountId)).size === bindings.length;
      setResult({ key: scopeKey, bindings: unique ? bindings : [], error: unique ? null :
        "Blocked: retained amount identities, accounting scope or checkpoint do not match this report run." });
    }).catch(() => {
      if (!controller.signal.aborted) setResult({ key: scopeKey, bindings: [], error:
        "Blocked: retained report amounts are unavailable. Retry the authoritative read." });
    });
    return () => controller.abort();
  }, [scopeKey, retry]);

  const current = result?.key === scopeKey ? result : null;
  const hasStatements = current?.bindings.some(binding => binding.statementRow != null);
  const cashLines = current?.bindings.filter(isCurrentCashLine) ?? [];

  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>{hasStatements ? "Retained statement amounts" : "Retained trial-balance amounts"}</CardTitle>
        <CardDescription>Inspect the ledger population retained for this run. Select an amount to check its supporting evidence.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {!current ? <p role="status">Loading retained report amounts…</p> : current.error ? (
          <>
            <StatusBanner role="alert" tone="danger" title="Report amount proof blocked" detail={current.error} />
            <Button type="button" size="sm" variant="outline" onClick={() => setRetry((value) => value + 1)}>Retry retained amounts</Button>
          </>
        ) : current.bindings.length === 0 ? (
          <StatusBanner role="status" tone="warning" title="Report amount proof blocked" detail="No retained amount bindings are available for this report. Generated values cannot acquire evidence from live balances." />
        ) : (
          <>
          {current.bindings.some((binding) => binding.proofAvailable !== true) ? (
            <StatusBanner role="status" tone="info" title="Amount proof needs ledger report access"
              detail="You can review these retained balances. Opening their supporting evidence requires ledger report access." />
          ) : null}
          <RetainedCashBridge bindings={current.bindings} />
          {cashLines.length > 0 ? <div className="space-y-2">
            <Button type="button" size="sm" variant="outline" aria-controls={recordsId} aria-pressed={cashLinesOnly}
              onClick={() => setCashLinesOnly(active => !active)}>
              Current cash-flow lines only ({cashLines.length})
            </Button>
            {cashLinesOnly ? <p role="status" className="text-sm text-muted-foreground">
              These lines are included in the three cash-flow categories. Journal support spans all period cash activity.
            </p> : null}
          </div> : null}
          <div className="overflow-x-auto">
            <table className="w-full text-sm" id={recordsId} aria-label={cashLinesOnly ? "Current cash-flow lines"
              : hasStatements ? "Retained report amounts" : "Retained report account balances"}>
              <thead className="border-b border-border text-xs text-muted-foreground">
                <tr>
                  <th scope="col" className="px-3 py-2 text-left">{hasStatements ? "Account or statement row" : "Account"}</th>
                  <th scope="col" className="px-3 py-2 text-right">{hasStatements ? "Amount" : "Balance"}</th>
                  <th scope="col" className="px-3 py-2 text-left">Retained journal support</th>
                </tr>
              </thead>
              <tbody>
                {(cashLinesOnly ? cashLines : current.bindings).map((binding) => (
                  <tr key={binding.amountId} className="border-b border-border/60 align-top">
                    <th scope="row" className="px-3 py-3 text-left font-medium">{binding.label}</th>
                    <td className="px-3 py-3 text-right"><RetainedAmountValue binding={binding} /></td>
                    <td className="min-w-[16rem] px-3 py-3">
                      <TechnicalDetails label={`${pluralizeCount(binding.journalEntryIds.length, "journal entry", { plural: "journal entries" })} · ${pluralizeCount(binding.ledgerEntryIds.length, "ledger entry", { plural: "ledger entries" })}`}>
                        <dl className="space-y-2 text-xs">
                          <div><dt className="font-semibold">Journal entry IDs</dt><dd className="break-all font-mono">{binding.journalEntryIds.join(" · ")}</dd></div>
                          <div><dt className="font-semibold">Ledger entry IDs</dt><dd className="break-all font-mono">{binding.ledgerEntryIds.join(" · ")}</dd></div>
                          <div><dt className="font-semibold">Retained ledger checkpoint</dt><dd className="break-all font-mono">{binding.sourceSnapshotHash}</dd></div>
                        </dl>
                      </TechnicalDetails>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          </>
        )}
      </CardContent>
    </Card>
  );
}

function hasRetainedEntryIds(value: unknown): value is string[] {
  return Array.isArray(value) && value.length > 0 && value.every((id) => typeof id === "string" && id.length > 0) &&
    new Set(value).size === value.length;
}
