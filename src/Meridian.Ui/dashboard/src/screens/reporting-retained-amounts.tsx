import { useEffect, useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { pluralizeCount } from "@/lib/format";
import { equalExactDecimals } from "@/lib/exact-financial-value";
import { getReportAmountBindings } from "@/lib/report-amount-proof-api";
import type { ReportLedgerAmountBinding } from "@/types/report-amount-proof";
import type { GovernedReportingRun } from "@/types/reporting-governance";
import { isCashMeasure, isCurrentCashLine, RetainedCashBridge } from "./reporting-retained-amounts.cash-bridge";
import { RetainedAmountValue } from "./reporting-retained-amounts.value";

interface AmountState {
  key: string;
  bindings: ReportLedgerAmountBinding[];
  error: string | null;
  priorWithheld?: boolean;
}

/** One report surface over retained amounts; never reconstructs balances from live journals. */
export function ReportingRetainedAmountsPanel({ run }: { run: Pick<GovernedReportingRun, "runId" | "scope" | "snapshot"> &
    { normalizedParameters: Pick<GovernedReportingRun["normalizedParameters"], "asOfDate" | "accountingBasis" | "presentationCurrency"> } }) {
  const parameters = run.normalizedParameters;
  // LedgerReportingAuthoritativeSource maps Management to Primary and cuts at UTC day end.
  const basis = parameters?.accountingBasis === "Management" ? "Primary" : parameters?.accountingBasis;
  const scopeKey = JSON.stringify([run.runId, run.scope.tenantId, run.scope.companyId, run.scope.organizationId,
    run.scope.fundId, run.scope.bookId, run.scope.periodId, run.snapshot.sourceCheckpointHash,
    basis, parameters?.asOfDate, parameters?.presentationCurrency, run.snapshot.snapshotHash]);
  const [result, setResult] = useState<AmountState | null>(null);
  const [retry, setRetry] = useState(0);
  const [cashLinesOnly, setCashLinesOnly] = useState(false);
  const recordsId = useId();

  useEffect(() => {
    const controller = new AbortController();
    const [runId, tenantId, companyId, organizationId, fundId, bookId, periodId, checkpointHash, expectedBasis, asOf, currency] = JSON.parse(scopeKey) as string[];
    setResult(null);
    setCashLinesOnly(false);
    void getReportAmountBindings(runId!, { signal: controller.signal }).then((bindings) => {
      if (controller.signal.aborted) return;
      const valid = Array.isArray(bindings) && bindings.every((binding) =>
        binding && typeof binding.amountId === "string" && binding.amountId.trim().length > 0 &&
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
          !!organizationId && binding.amountPassport.identity.scope.basis?.trim() &&
          !binding.amountPassport.identity.scope.entityId && !binding.amountPassport.identity.scope.accountId &&
          Number.isFinite(Date.parse(binding.amountPassport.identity.asOf)) &&
          binding.amountPassport.currency === binding.currency &&
          binding.amountPassport.origin === "calculated" && binding.amountPassport.unit === "currency" &&
          binding.amountPassport.isZero === (binding.amount === 0) &&
          typeof binding.amountPassport.exactValue === "string" &&
          equalExactDecimals(binding.amountPassport.exactValue, binding.amountText ?? binding.amount) &&
          Number(binding.amountPassport.exactValue) === binding.amount
        )) &&
        hasRetainedEntryIds(binding.journalEntryIds) && hasRetainedEntryIds(binding.ledgerEntryIds));
      const unique = valid && new Set(bindings.map((binding) => binding.amountId)).size === bindings.length;
      // Never relax identity, checkpoint or exact-value checks. A prior cash measure with
      // different report parameters cannot be displayed or participate in a comparison.
      const incompatible = new Set(unique ? bindings.filter(({ amountPassport, currency: unit }) =>
        amountPassport && (amountPassport.identity.scope.basis !== expectedBasis ||
          amountPassport.identity.asOf !== `${asOf}T23:59:59.9999999+00:00` || unit !== currency)) : []);
      const safe = unique && [...incompatible].every(binding => isCashMeasure(binding) &&
        !!binding.statementRow.comparisonPeriodId?.trim() && binding.statementRow.comparisonPeriodId !== periodId);
      setResult({ key: scopeKey, bindings: safe ? bindings.filter(binding => !incompatible.has(binding)) : [],
        priorWithheld: incompatible.size > 0, error: safe ? null :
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
          <RetainedCashBridge bindings={current.bindings} priorWithheld={!!current.priorWithheld} />
          {cashLines.length > 0 ? <div className="space-y-2">
            <Button type="button" size="sm" variant="outline" aria-controls={recordsId} aria-pressed={cashLinesOnly}
              onClick={() => setCashLinesOnly(active => !active)}>
              Current cash-flow lines only ({cashLines.length})
            </Button>
            {cashLinesOnly ? <p role="status" className="text-sm text-muted-foreground">
              These lines are included in the three cash-flow categories. Journal support spans all period cash activity.
            </p> : null}
          </div> : null}
          <div id={recordsId}><DenseDataTable
            ariaLabel={cashLinesOnly ? "Current cash-flow lines" : hasStatements ? "Retained report amounts" : "Retained report account balances"}
            emptyText="No retained balances"
            maxVisibleRows={null}
            rows={cashLinesOnly ? cashLines : current.bindings}
            getRowId={binding => binding.amountId}
            columns={[
              { id: "account", label: "Account", rowHeader: true, render: binding => binding.label },
              {
                id: "balance", label: "Balance", align: "right", render: binding => (
                  <RetainedAmountValue binding={binding} />
                )
              },
              {
                id: "evidence", label: "Retained journal support", className: "min-w-[16rem]", render: binding => (
                  <TechnicalDetails label={`${pluralizeCount(binding.journalEntryIds.length, "journal entry", { plural: "journal entries" })} · ${pluralizeCount(binding.ledgerEntryIds.length, "ledger entry", { plural: "ledger entries" })}`}>
                    <dl className="space-y-2 text-xs">
                      <div><dt className="font-semibold">Journal entry IDs</dt><dd className="break-all font-mono">{binding.journalEntryIds.join(" · ")}</dd></div>
                      <div><dt className="font-semibold">Ledger entry IDs</dt><dd className="break-all font-mono">{binding.ledgerEntryIds.join(" · ")}</dd></div>
                      <div><dt className="font-semibold">Retained ledger checkpoint</dt><dd className="break-all font-mono">{binding.sourceSnapshotHash}</dd></div>
                    </dl>
                  </TechnicalDetails>
                )
              }
            ]}
          /></div>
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
