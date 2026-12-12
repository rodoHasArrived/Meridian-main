import { TableWorkbench } from "@/components/meridian/table-workbench";
import { AmountPassportTrigger } from "@/components/meridian/amount-passport";
import { ChevronDown, RefreshCcw } from "lucide-react";
import { Link } from "react-router-dom";
import { RollforwardTrace } from "@/components/accounting/RollforwardTrace";
import { SnapshotMetricTile } from "@/components/meridian/snapshot-metric-tile";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { cn } from "@/lib/utils";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { AccountingChip } from "@/screens/accounting-screen.workbench-context";
import type { CapitalAccountPerformanceViewModel, CapitalAccountWorkbenchProofViewModel } from "@/screens/accounting-screen.capital-accounts.view-model";
import { formatAmountWithCode, pluralizeCount } from "@/lib/format";
import { usesTrackedCaps } from "@/design-system/label-case";
import { StatusBadge, type DesignSystemSeverity } from "@/design-system/status";
import type { RollforwardVerdict } from "@/components/accounting/proof-arithmetic";
import { statusBadgeVariant, statusPanelClass } from "@/design-system/status-styles";

// Only a real proof is green. Figures that agree by construction ("Not itemised") ask for review.
const ROLLFORWARD_VERDICT_SEVERITY: Record<RollforwardVerdict, DesignSystemSeverity> = {
  tied: "ready",
  unsupported: "review",
  out: "blocked",
  indeterminate: "blocked"
};

export function CapitalAccountWorkbenchPanel({ view }: { view: CapitalAccountWorkbenchProofViewModel }) {
  if (!view.available) {
    return (
      <Card className="panel-surface" role="region" aria-labelledby="capital-account-workbench-heading">
        <CardHeader>
          <CardTitle id="capital-account-workbench-heading" className="text-base">{view.title}</CardTitle>
          <CardDescription>{view.description}</CardDescription>
        </CardHeader>
        <CardContent className="space-y-3">
          <StatusBanner
            role={view.errorText ? "alert" : "status"}
            tone={view.errorText ? "danger" : "info"}
            title={view.errorText ? "Capital account data unavailable" : "Loading capital account data"}
            detail={view.errorText ?? "Loading investor accounts, allocation evidence, statement lineage, and audit links from the shared workbench."}
          />
          <Button size="sm" variant="outline" disabled={view.loading} busy={view.loading} onClick={() => void view.refresh()}>
            <RefreshCcw className="h-3.5 w-3.5" aria-hidden="true" />
            {view.loading ? "Loading" : "Retry"}
          </Button>
        </CardContent>
      </Card>
    );
  }

  return (
    <Card className="panel-surface" role="region" aria-labelledby="capital-account-workbench-heading">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="min-w-0">
            <p className="eyebrow-label">Private capital</p>
            <CardTitle id="capital-account-workbench-heading" className="text-base">{view.title}</CardTitle>
            <CardDescription>{view.description}</CardDescription>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Badge variant={statusBadgeVariant(view.statusTone)} dot>{view.statusLabel}</Badge>
            <Button size="sm" variant="outline" disabled={view.loading} busy={view.loading} onClick={() => void view.refresh()}>
              <RefreshCcw className="h-3.5 w-3.5" aria-hidden="true" />
              Refresh
            </Button>
          </div>
        </div>
      </CardHeader>
      <CardContent className="space-y-5">
        {view.errorText ? (
          <div role="alert" className="rounded-md border border-danger/30 bg-danger/10 px-3 py-2 text-sm text-danger">
            {view.errorText}
          </div>
        ) : null}

        <div className="flex flex-wrap gap-2">
          <AccountingChip label="Projected" value={view.projectedAtLabel} />
          <Button asChild size="sm" variant="outline"><Link to={WORKSTATION_ROUTE_CATALOG.accountingCapitalCalls}>Manage commitments and capital calls</Link></Button>
        </div>
        <TechnicalDetails label="Workbench route" className="max-w-3xl">
          <div className="break-all font-mono text-xs text-foreground">{view.workbenchRouteLabel}</div>
        </TechnicalDetails>
        <p className="text-sm leading-6 text-muted-foreground">{view.statusReason}</p>

        <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
          {view.summaryCards.map((metric) => (
            <SnapshotMetricTile
              key={metric.id}
              id={metric.id}
              label={metric.label}
              value={metric.value}
              delta={metric.detail}
              tone={metric.tone}
            />
          ))}
        </div>

        {view.currencyRows.length > 0 && (
          <section aria-labelledby="capital-currency-heading" className="space-y-2">
            <h4 id="capital-currency-heading" className="text-sm font-semibold">Capital activity by subledger currency</h4>
            <TableWorkbench<(typeof view.currencyRows)[number]>
              workbenchId="capital-account-currency-roll-forward"
              sourceKey={view.workbenchRouteLabel}
              exportContext={{ "Projected at": view.projectedAtLabel, "Workbench": view.workbenchRouteLabel }}
              rows={view.currencyRows}
              getRowId={row => row.currency}
              getSearchText={row => row.currency}
              ariaLabel="Capital activity by subledger currency"
              emptyText="No currencies match these controls."
              completePopulation={!view.loading && !view.errorText}
              sourceDescription="Opening, net and ending activity for matching subledgers, including draft activity."
              columns={[
                { id: "currency", label: "Currency", rowHeader: true, exportValue: row => row.currency,
                  render: row => <Link className="text-primary underline" to={{ pathname: WORKSTATION_ROUTE_CATALOG.accountingCapitalAccounts, search: row.workbenchRoute.split("?")[1] }}>{row.currency}</Link> },
                { id: "accounts", label: "Accounts", render: row => row.investorAccountCount, exportValue: row => row.investorAccountCount },
                { id: "opening", label: "Opening", render: row => row.opening, exportValue: row => row.opening },
                { id: "activity", label: "Net activity", render: row => row.activity, exportValue: row => row.activity },
                { id: "ending", label: "Ending", render: row => row.ending, exportValue: row => row.ending },
                { id: "difference", label: "Difference", render: row => row.difference, exportValue: row => row.difference },
                { id: "exceptions", label: "Accounts with differences", render: row => row.unreconciledAccountCount, exportValue: row => row.unreconciledAccountCount }
              ]}
            />
          </section>
        )}

        {view.investorAccounts.length === 0 && !view.loading ? (
          <div role="status" className="rounded-md border border-warning/30 bg-warning/10 px-3 py-3 text-sm text-foreground">
            <p>{view.emptyText}</p>
            <div className="mt-3 flex flex-wrap gap-2">
              <Button asChild size="sm" variant="outline">
                <Link to={WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}>Open journal entries</Link>
              </Button>
              <Button asChild size="sm" variant="outline">
                <Link to={WORKSTATION_ROUTE_CATALOG.accountingConfigure}>Review accounting scope</Link>
              </Button>
            </div>
          </div>
        ) : null}

        {view.fundEventCommandRows.length > 0 ? (
          <section className="space-y-2" aria-labelledby="capital-account-fund-event-command-heading">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 id="capital-account-fund-event-command-heading" className="text-sm font-semibold text-foreground">Fund-event command centers</h4>
              <Badge variant="outline">{pluralizeCount(view.fundEventCommandRows.length, "event", { localizeCount: true })}</Badge>
            </div>
            <div className="overflow-x-auto rounded-md border border-border/70">
              <TableWorkbench<(typeof view.fundEventCommandRows)[number]> tableClassName={"w-full min-w-[940px] text-sm"} maxVisibleRows={null}  workbenchId="accounting-capital-command-centers" sourceKey={view.workbenchRouteLabel}
 rows={view.fundEventCommandRows} columns={[{ id: "field-0", label: "Fund event", rowHeader: true, exportValue: row => `${row.title} | ${row.subtitle} | ${row.memoLabel} | ${row.netActivityLabel}`, render: row => <>
<div className="font-semibold text-foreground">{row.title}</div>
                        <div className="mt-1 break-all font-mono text-xs text-muted-foreground">{row.subtitle}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.memoLabel}</div>
                        <div className="mt-1 font-mono text-xs text-muted-foreground">{row.netActivityLabel}</div>
</> },{ id: "field-1", label: "Readiness", exportValue: row => `${row.readinessLabel} | ${row.readinessReasonLabel} | ${row.nextActionLabel}`, render: row => <>
<Badge variant={row.readinessTone} dot>{row.readinessLabel}</Badge>
                        <div className="mt-1 text-xs text-muted-foreground">{row.readinessReasonLabel}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.nextActionLabel}</div>
</> },{ id: "field-2", label: "Evidence", exportValue: row => `${row.evidenceLabel} | ${row.subledgerLabel} | ${row.ledgerImpactLabel} | ${row.reportOutputLabel}`, render: row => <>
<div>{row.evidenceLabel}</div>
                        <div className="mt-1">{row.subledgerLabel}</div>
                        <div className="mt-1">{row.ledgerImpactLabel}</div>
                        <div className="mt-1">{row.reportOutputLabel}</div>
</> },{ id: "field-3", label: "Routes", exportValue: row => `${row.commandCenterRouteLabel} | ${row.activityRouteLabel} | ${row.evidenceRouteLabel}`, render: row => <>
<a
                          className="block break-all font-mono text-xs text-primary hover:underline"
                          href={row.commandCenterRouteLabel}
                          target="_blank"
                          rel="noreferrer"
                          aria-label={`Open capital-account fund-event command center for ${row.title}`}
                        >
                          {row.commandCenterRouteLabel}
                        </a>
                        <a
                          className="mt-1 block break-all font-mono text-xs text-primary hover:underline"
                          href={row.activityRouteLabel}
                          target="_blank"
                          rel="noreferrer"
                          aria-label={`Open capital-account fund-event activity for ${row.title}`}
                        >
                          {row.activityRouteLabel}
                        </a>
                        <a
                          className="mt-1 block break-all font-mono text-xs text-primary hover:underline"
                          href={row.evidenceRouteLabel}
                          target="_blank"
                          rel="noreferrer"
                          aria-label={`Open capital-account fund-event evidence for ${row.title}`}
                        >
                          {row.evidenceRouteLabel}
                        </a>
</> }]}
 getRowId={row => row.id} getSearchText={row => `${row.title} ${row.subtitle}`}
 completePopulation={!view.loading && !view.errorText} sourceDescription="Complete authorized capital-account workbench view. Monetary cells retain producer display units."
 exportContext={{ "Projected at": view.projectedAtLabel, "Workbench": view.workbenchRouteLabel }}
 emptyText="No records match these controls." ariaLabel="Capital-account fund-event command centers" />
            </div>
          </section>
        ) : null}

        <div className="grid min-w-0 gap-4 2xl:grid-cols-[minmax(0,1.15fr)_minmax(0,0.85fr)]">
          {view.fundPerformance.length > 0 && <section className="space-y-2" aria-labelledby="capital-account-fund-performance-heading">
            <h4 id="capital-account-fund-performance-heading" className="text-sm font-semibold text-foreground">Fund performance to investors</h4>
            <p className="text-xs text-muted-foreground">Since inception, from posted capital activity and the released certified closing capital. A figure without certified closing capital reads "Not certified", never zero.</p>
            <div className="grid gap-3 sm:grid-cols-2">
              {view.fundPerformance.map(item => <div key={item.id} className="rounded-md border border-border/70 p-3">
                <div className="mb-1 text-sm font-medium text-foreground">{item.scopeLabel}</div>
                <CapitalAccountPerformanceSummary performance={item} />
              </div>)}
            </div>
          </section>}
          <section className="min-w-0 space-y-2" aria-labelledby="capital-account-investor-heading">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 id="capital-account-investor-heading" className="text-sm font-semibold text-foreground">Investor capital accounts</h4>
              <Badge variant="outline">{pluralizeCount(view.investorAccounts.length, "row", { localizeCount: true })}</Badge>
            </div>
            <div className="overflow-x-auto rounded-md border border-border/70">
              <TableWorkbench<(typeof view.investorAccounts)[number]> workbenchId="accounting-capital-investor-accounts" sourceKey={view.workbenchRouteLabel}
 rows={view.investorAccounts} columns={[{ id: "field-0", label: "Account", rowHeader: true, exportValue: row => `${row.title} | ${row.subtitle} | ${row.eventLabel}`, render: row => <>
<div className="font-semibold text-foreground">{row.title}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.subtitle}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.eventLabel}</div>
</> },{ id: "field-1", label: "Readiness", exportValue: row => row.statusLabel, render: row => <>
<Badge variant={statusBadgeVariant(row.statusTone)}>{row.statusLabel}</Badge>
</> },{ id: "field-2", label: "Net", exportValue: row => `${row.netActivityLabel} | ${row.rollForwardLabel} | ${row.activityMixLabel}`, render: row => <>
<div className="text-foreground">{row.netActivityLabel}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.rollForwardLabel}</div>
                        <div className="mt-1 text-xs text-muted-foreground">{row.activityMixLabel}</div>
</> },{ id: "rollforward", label: "Rollforward proof", exportValue: row => row.rollforward.verdictLabel, render: row => <>
                        <details
                          className="group min-w-[20rem] max-w-2xl rounded-[var(--radius-card)] border border-border bg-secondary/15"
                          open={row.rollforward.verdict !== "tied"}
                        >
                          <summary className="flex min-h-9 cursor-pointer list-none flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2 text-xs font-medium text-foreground focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)] [&::-webkit-details-marker]:hidden">
                            <span>Rollforward proof<span className="sr-only"> for {row.title}</span></span>
                            <StatusBadge
                              status={ROLLFORWARD_VERDICT_SEVERITY[row.rollforward.verdict]}
                              label={row.rollforward.verdictLabel}
                            />
                            <ChevronDown
                              className="ml-auto h-4 w-4 shrink-0 text-muted-foreground transition-transform group-open:rotate-180"
                              aria-hidden="true"
                            />
                          </summary>
                          <div className="border-t border-border/70 px-3 py-3">
                            <RollforwardTrace
                              openingLabel={row.rollforward.openingLabel}
                              opening={row.rollforward.opening}
                              movements={row.rollforward.movements}
                              closingLabel={row.rollforward.closingLabel}
                              closing={row.rollforward.closing}
                              currency={row.rollforward.currency}
                              openingDerivation={row.rollforward.openingDerivation}
                              unsupportedReason={row.rollforward.unsupportedReason}
                            />
                          </div>
                        </details>
</> },{ id: "field-3", label: "Evidence", exportValue: row => row.evidenceLabel, render: row => <>
{row.evidenceLabel}
</> },{ id: "field-4", label: "Cash support", exportValue: row => `${row.paymentEvidenceLabel} | ${row.paymentEvidenceSummaryLabel} | ${row.paymentEvidenceRequiredLabel}`, render: row => <>
<Badge variant={row.paymentEvidenceTone}>{row.paymentEvidenceLabel}</Badge>
                        <div className="mt-1 text-muted-foreground">{row.paymentEvidenceSummaryLabel}</div>
                        <div className="mt-1 text-muted-foreground">{row.paymentEvidenceRequiredLabel}</div>
</> },{ id: "field-certified", label: "Certified statement", exportValue: row => row.certifiedAmounts.length
  ? row.certifiedAmounts.map(item => `${item.measure} ${item.binding.amount} ${item.binding.currency}`).join(" | ")
  : "No certified capital statement", render: row => row.certifiedAmounts.length ? <dl className="space-y-1 text-xs">
  {row.certifiedAmounts.map(item => <div key={item.id} className="flex flex-wrap items-baseline justify-between gap-2">
    <dt className="text-muted-foreground">{item.measure}</dt>
    <dd><AmountPassportTrigger className="whitespace-nowrap font-mono"
      ariaLabel={`Inspect certified ${item.measure.toLowerCase()} capital for ${row.title}: ${formatAmountWithCode(item.binding.amount, item.binding.currency)}`}
      selection={{ label: `${row.title} · ${item.measure}`, category: "Certified capital account",
        displayValue: formatAmountWithCode(item.binding.amount, item.binding.currency), currency: item.binding.currency,
        reference: item.binding.amountPassport }}>{formatAmountWithCode(item.binding.amount, item.binding.currency)}</AmountPassportTrigger></dd>
  </div>)}
</dl> : <span className="text-xs text-muted-foreground">No certified capital statement</span> },{ id: "field-performance", label: "Since inception",
  exportValue: row => row.performance?.exportValue ?? "Performance not returned",
  render: row => row.performance ? <CapitalAccountPerformanceSummary performance={row.performance} />
    : <span className="text-xs text-muted-foreground">Performance not returned</span> },{ id: "field-5", label: "Route", exportValue: row => row.routeLabel, render: row => <>
<a href={row.routeLabel} className="inline-flex whitespace-nowrap text-xs font-medium text-primary hover:underline">
                          Open capital activity
                        </a>
</> }]}
 getRowId={row => row.id} getSearchText={row => `${row.title} ${row.subtitle}`}
 completePopulation={!view.loading && !view.errorText} sourceDescription="Complete authorized capital-account workbench view. Monetary cells retain producer display units."
 exportContext={{ "Projected at": view.projectedAtLabel, "Workbench": view.workbenchRouteLabel }}
 emptyText="No records match these controls." ariaLabel="Investor capital accounts" />
            </div>
          </section>

          <section className="min-w-0 space-y-2" aria-labelledby="capital-account-allocation-heading">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 id="capital-account-allocation-heading" className="text-sm font-semibold text-foreground">Allocation rules</h4>
              <Badge variant="outline">{pluralizeCount(view.allocationRules.length, "check", { localizeCount: true })}</Badge>
            </div>
            <div className="grid gap-2">
              {view.allocationRules.map((row) => (
                <div key={row.id} className={cn("rounded-md border px-3 py-2 text-sm", statusPanelClass(row.statusTone))}>
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="min-w-0">
                      <div className="font-semibold text-foreground">{row.label}</div>
                      <div className="mt-1 break-all font-mono text-xs text-muted-foreground">{row.accountLabel}</div>
                    </div>
                    <Badge variant={statusBadgeVariant(row.statusTone)}>{row.statusLabel}</Badge>
                  </div>
                  <p className="mt-2 text-xs leading-5 text-muted-foreground">{row.reason}</p>
                  <p className="mt-1 text-xs leading-5 text-muted-foreground">{row.basis}</p>
                  <div className="mt-2 flex flex-wrap gap-2 text-xs">
                    <AccountingChip label="Evidence" value={row.evidenceLabel} />
                    <AccountingChip label="Required" value={row.requiredLabel} />
                    <AccountingChip label="Policy" value={row.policyLabel} />
                    <AccountingChip label="Effective" value={row.effectiveWindowLabel} />
                    <AccountingChip label="Approval" value={row.approvalLabel} />
                    <AccountingChip label="Inputs" value={row.inputSummaryLabel} />
                    <AccountingChip label="Fund events" value={row.relatedFundEventLabel} />
                  </div>
                  <p className="mt-2 break-all font-mono text-xs text-muted-foreground">{row.formulaLabel}</p>
                  <p className="mt-1 text-xs leading-5 text-muted-foreground">{row.traceLabel}</p>
                  {row.routeLabel !== "No route" ? (
                    <a href={row.routeLabel} className="mt-2 block text-xs font-medium text-primary hover:underline">
                      Open allocation evidence
                    </a>
                  ) : null}
                </div>
              ))}
            </div>
          </section>
        </div>

        <div className="grid gap-4 xl:grid-cols-2">
          <section className="space-y-2" aria-labelledby="capital-account-statement-heading">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 id="capital-account-statement-heading" className="text-sm font-semibold text-foreground">Statement lineage</h4>
              <Badge variant="outline">{pluralizeCount(view.statementLineage.length, "statement", { localizeCount: true })}</Badge>
            </div>
            <div className="grid gap-2">
              {view.statementLineage.map((row) => (
                <div key={row.id} className={cn("rounded-md border px-3 py-2 text-sm", statusPanelClass(row.statusTone))}>
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="min-w-0">
                      <div className="font-semibold text-foreground">{row.title}</div>
                      <div className="mt-1 text-xs text-muted-foreground">{row.subtitle}</div>
                    </div>
                    <Badge variant={statusBadgeVariant(row.statusTone)}>{row.statusLabel}</Badge>
                  </div>
                  <div className="mt-2 grid gap-1 text-xs text-muted-foreground">
                    <span>{row.publicationLabel}</span>
                    <span>{row.provenanceLabel}</span>
                    <span>{row.restatementLabel}</span>
                  </div>
                  {row.changedLineRows.length > 0 ? (
                    <ul className="mt-2 grid gap-1 text-xs text-muted-foreground" aria-label={`${row.title} restatement changed lines`}>
                      {row.changedLineRows.map((line) => (
                        <li key={line.id} className="rounded-sm border border-border/60 px-2 py-1">
                          <span className="break-all font-mono text-xs">{line.lineKey}</span>
                          <span className="mx-2">{line.valueLabel}</span>
                          <span>{line.evidenceLabel}</span>
                        </li>
                      ))}
                    </ul>
                  ) : null}
                  <TechnicalDetails label="Statement technical details" className="mt-2">
                    <div className="break-all font-mono text-xs text-muted-foreground">{row.manifestLabel}</div>
                  </TechnicalDetails>
                  <a href={row.routeLabel} className="mt-2 block text-xs font-medium text-primary hover:underline">Open statement</a>
                </div>
              ))}
            </div>
          </section>

          <section className="space-y-2" aria-labelledby="capital-account-audit-heading">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 id="capital-account-audit-heading" className="text-sm font-semibold text-foreground">Audit drill-through</h4>
              <Badge variant="outline">{pluralizeCount(view.auditDrillThroughs.length, "target", { localizeCount: true })}</Badge>
            </div>
            <div className="grid gap-2">
              {view.auditDrillThroughs.map((row) => (
                <div key={row.id} className={cn("rounded-md border px-3 py-2 text-sm", statusPanelClass(row.statusTone))}>
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="min-w-0">
                      <div className="font-semibold text-foreground">{row.title}</div>
                      <div className={cn("mt-1 text-xs text-muted-foreground", usesTrackedCaps(row.kind) && "uppercase")}>{row.kind}</div>
                    </div>
                    <Badge variant={statusBadgeVariant(row.statusTone)}>{row.statusLabel}</Badge>
                  </div>
                  <p className="mt-2 text-xs leading-5 text-muted-foreground">{row.summary}</p>
                  <div className="mt-2 flex flex-wrap gap-2 text-xs">
                    <AccountingChip label="Evidence" value={row.evidenceLabel} />
                    <AccountingChip label="Related" value={row.relatedLabel} />
                  </div>
                  {row.routeLabel !== "No route" ? (
                    <a href={row.routeLabel} className="mt-2 block text-xs font-medium text-primary hover:underline">
                      Open audit evidence
                    </a>
                  ) : null}
                </div>
              ))}
            </div>
          </section>
        </div>

        <div className="grid gap-3 md:grid-cols-2">
          <div className="rounded-md border border-success/30 bg-success/10 px-3 py-3">
            <div className="text-xs font-semibold text-success">Live in v0.18 slice</div>
            <ul className="mt-2 grid gap-1 text-sm text-foreground">
              {view.liveCapabilities.map((item) => <li key={item}>{item}</li>)}
            </ul>
          </div>
          <div className="rounded-md border border-border/70 bg-secondary/20 px-3 py-3">
            <div className="text-xs font-semibold uppercase text-muted-foreground">Still planned</div>
            <ul className="mt-2 grid gap-1 text-sm text-muted-foreground">
              {view.plannedCapabilities.map((item) => <li key={item}>{item}</li>)}
            </ul>
          </div>
        </div>
      </CardContent>
    </Card>
  );
}

/** Since-inception paid-in, distributions, multiples and net IRR; missing figures read as not certified, never zero. */
export function CapitalAccountPerformanceSummary({ performance }: {
  performance: CapitalAccountPerformanceViewModel;
}) {
  const rows: Array<[string, string]> = [
    ["Paid-in", performance.paidInLabel], ["Distributed", performance.distributedLabel],
    ["Residual", performance.residualLabel], ["DPI", performance.dpiLabel], ["RVPI", performance.rvpiLabel],
    ["TVPI", performance.tvpiLabel], ["Net IRR", performance.netIrrLabel]
  ];
  return <div className="space-y-1 text-xs" data-testid={`capital-performance-${performance.id}`}>
    <Badge variant={performance.statusTone}>{performance.statusLabel}</Badge>
    <dl className="space-y-0.5">
      {rows.map(([label, value]) => <div key={label} className="flex flex-wrap items-baseline justify-between gap-2">
        <dt className="text-muted-foreground">{label}</dt><dd className="whitespace-nowrap font-mono">{value}</dd>
      </div>)}
    </dl>
    <div className="text-muted-foreground">{performance.periodLabel}</div>
    {performance.reasons.length > 0 && <details><summary className="cursor-pointer text-muted-foreground">Why ({performance.reasons.length})</summary>
      <ul className="mt-1 list-disc pl-4 text-muted-foreground">{performance.reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>
    </details>}
  </div>;
}
