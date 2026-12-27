import { useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { StatusBadge } from "@/design-system/status";
import type { SetupUpgradeReadinessDto } from "@/types";
import { buildUpgradeReadinessViewModel } from "./upgrade-readiness.view-model";

/**
 * Upgrade and recovery readiness. The assessment opens read-only database connections, so it
 * runs only when the operator asks for it; it never upgrades, migrates, backs up, or restores.
 */
export function UpgradeReadinessSection({ assess }: { assess: () => Promise<SetupUpgradeReadinessDto> }) {
  const [result, setResult] = useState<SetupUpgradeReadinessDto | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const [showAll, setShowAll] = useState(false);

  async function run() {
    setBusy(true);
    setResult(null);
    setError(null);
    setShowAll(false);
    try {
      setResult(await assess());
    } catch {
      setError("Check the host connection and your session, then assess again");
    } finally {
      setBusy(false);
    }
  }

  const vm = result ? buildUpgradeReadinessViewModel(result) : null;

  const canFilter = vm && vm.reviewCount > 0 && vm.reviewCount < vm.checks.length;
  const visible = vm?.checks.filter(({ check }) =>
    !canFilter || showAll || (check.status !== "Passed" && check.status !== "NotApplicable"));

  return (
    <section aria-label="Upgrade and recovery readiness" className="space-y-2 text-sm">
      <div className="flex flex-wrap items-baseline justify-between gap-3">
        <h3 className="font-medium">Upgrade and recovery readiness</h3>
        <Button size="sm" variant="outline" busy={busy} busyLabel="Assessing…" onClick={() => void run()}>
          {result ? "Assess again" : "Assess upgrade readiness"}
        </Button>
      </div>
      <div role="status" className="flex flex-wrap items-center gap-2">
        {busy ? "Reading host storage and migration ledgers…" : null}
        {vm && result ? <>
          <StatusBadge status={vm.overall.severity} label={vm.overall.label} />
          <span>{result.summary}</span>
        </> : null}
      </div>
      {!result && !error && !busy
        ? <p className="text-xs text-muted-foreground">Checks storage and opens read-only connections to supported databases. No migrations run. You must verify recovery separately.</p>
        : null}
      {error ? <p role="alert" className="text-destructive">Upgrade readiness is unknown: {error}. Treat the installation as not assessed.</p> : null}
      {vm && result ? (
        <div className="space-y-2">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <p className="text-xs text-muted-foreground">Version {result.applicationVersion} · {new Date(result.evaluatedAtUtc).toLocaleString()} · Showing {visible?.length} of {vm.checks.length} checks</p>
            {canFilter ? (
              <Button size="sm" variant="ghost" aria-pressed={showAll} onClick={() => setShowAll(value => !value)}>
                {showAll ? "Show only issues and recovery" : "Show all checks"}
              </Button>
            ) : null}
          </div>
          <ul className="divide-y divide-border border-y border-border" aria-label="Upgrade readiness checks">
            {visible?.map(({ check, presentation }) => (
              <li key={check.id} className="grid gap-2 py-3 lg:grid-cols-[14rem_minmax(0,1fr)_auto] lg:items-start">
                <div className="space-y-1">
                  <h4 className="font-medium">{check.label}</h4>
                  <StatusBadge status={presentation.severity} label={presentation.label} />
                </div>
                <div className="min-w-0 space-y-1 break-words text-muted-foreground">
                  <p>{check.detail}</p>
                  {check.items.length > 0
                    ? <ul className="list-disc pl-5 text-xs">{check.items.map((item) => <li key={item}><code className="break-all">{item}</code></li>)}</ul>
                    : null}
                  {check.remediation ? <p className="text-foreground">{check.remediation.summary}</p> : null}
                  {check.remediation?.configurationKeys.map(key => <code key={key} className="mr-2 break-all text-xs">{key}</code>)}
                  {check.remediation?.requiresHostRestart ? <p className="text-xs">Takes effect after the host restarts.</p> : null}
                  {check.remediation?.documentationPath ? <p className="text-xs">Guide: <code>{check.remediation.documentationPath}</code></p> : null}
                </div>
                {check.remediation?.route && check.remediation.actionLabel
                  ? <Link className="whitespace-nowrap text-foreground underline decoration-dotted underline-offset-4" to={check.remediation.route}>{check.remediation.actionLabel}</Link>
                  : <span />}
              </li>
            ))}
          </ul>
          <ul className="list-disc pl-5 text-xs text-muted-foreground">
            {result.notices.map((notice) => <li key={notice}>{notice}</li>)}
          </ul>
        </div>
      ) : null}
    </section>
  );
}
