import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { compareSetupChecks, EvidenceLabel, GoalReview } from "./setup-review";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson, apiPostJson, apiPutJson } from "@/lib/api/http-client";
import type { ApplySetupDataRootRequestDto, SetupAssistantPlanDto, SetupCapabilityDto, SetupDataRootApplyResultDto, SetupDataRootPreviewDto, SetupGeneratedPricesDto, SetupGeneratedPricesResultDto, SetupPrerequisiteDto, SetupPlanStepDto, SetupUpgradeReadinessDto, UpdateSetupAssistantProgressRequestDto } from "@/types";
import { DataDirectorySection } from "./data-directory-section";
import { SETUP_ASSISTANT_DATA_ROOT_PREVIEW_ROUTE, SETUP_ASSISTANT_DATA_ROOT_ROUTE } from "./data-directory.view-model";
import { GeneratedPricesSection, SETUP_ASSISTANT_GENERATED_PRICES_ROUTE, type GeneratedPricesApi } from "./generated-prices-section";
import { UpgradeReadinessSection } from "./upgrade-readiness-section";
import { SETUP_ASSISTANT_UPGRADE_READINESS_ROUTE } from "./upgrade-readiness.view-model";
import {
  SETUP_ASSISTANT_PROGRESS_ROUTE,
  SETUP_ASSISTANT_RECHECK_ROUTE,
  SETUP_ASSISTANT_ROUTE,
  addCapabilityRequest,
  canRemoveCapability,
  buildSetupAssistantViewModel,
  formatFreeSpace,
  presentCapabilityStatus,
  presentPrerequisiteStatus,
  removeCapabilityRequest,
  selectProfileRequest,
  toggleDeferralRequest
} from "./setup-assistant.view-model";

export interface SetupAssistantApi {
  load: (signal?: AbortSignal) => Promise<SetupAssistantPlanDto>;
  update: (request: UpdateSetupAssistantProgressRequestDto) => Promise<SetupAssistantPlanDto>;
  recheck: () => Promise<SetupAssistantPlanDto>;
  /** Read-only upgrade and recovery assessment; omitted where the host does not offer it. */
  assessUpgrade?: () => Promise<SetupUpgradeReadinessDto>;
  /** Read-only data-directory preview; omitted where the host does not offer it. */
  previewDataRoot?: (proposedDataRoot: string) => Promise<SetupDataRootPreviewDto>;
  /** Explicit, host-rechecked save of DataRoot (needs ModifyConfig). */
  applyDataRoot?: (request: ApplySetupDataRootRequestDto) => Promise<SetupDataRootApplyResultDto>;
  /** Turn the built-in generated price source on or off; omitted where the host does not offer it. */
  generatedPrices?: GeneratedPricesApi;
}

export const defaultSetupAssistantApi: SetupAssistantApi = {
  load: (signal) => apiGetJson<SetupAssistantPlanDto>(SETUP_ASSISTANT_ROUTE, { signal, requireCompleteResponse: true }),
  update: (request) => apiPutJson<SetupAssistantPlanDto>(SETUP_ASSISTANT_PROGRESS_ROUTE, request, { requireCompleteResponse: true }),
  recheck: () => apiPostJson<SetupAssistantPlanDto>(SETUP_ASSISTANT_RECHECK_ROUTE, undefined, { requireCompleteResponse: true }),
  assessUpgrade: () => apiGetJson<SetupUpgradeReadinessDto>(SETUP_ASSISTANT_UPGRADE_READINESS_ROUTE, { requireCompleteResponse: true }),
  previewDataRoot: (proposedDataRoot) => apiPostJson<SetupDataRootPreviewDto>(SETUP_ASSISTANT_DATA_ROOT_PREVIEW_ROUTE, { proposedDataRoot }),
  applyDataRoot: (request) => apiPutJson<SetupDataRootApplyResultDto>(SETUP_ASSISTANT_DATA_ROOT_ROUTE, request),
  generatedPrices: {
    load: (signal) => apiGetJson<SetupGeneratedPricesDto>(SETUP_ASSISTANT_GENERATED_PRICES_ROUTE, { signal }),
    update: (request) => apiPutJson<SetupGeneratedPricesResultDto>(SETUP_ASSISTANT_GENERATED_PRICES_ROUTE, request)
  }
};

/**
 * Persistent Setup Assistant. Shows host-evaluated readiness for the capabilities the operator
 * chose, the ordered prerequisites still missing, and where each one is configured. Choosing a
 * profile, adding a capability, or deferring a step only changes personal progress; none of
 * them change host configuration or mark anything ready.
 */
export function SetupAssistantPanel({ api = defaultSetupAssistantApi }: { api?: SetupAssistantApi }) {
  const [plan, setPlan] = useState<SetupAssistantPlanDto | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [refreshingStorage, setRefreshingStorage] = useState(false);
  const [showGeneratedPrices, setShowGeneratedPrices] = useState(false);
  const requestId = useRef(0);
  const [planRevision, setPlanRevision] = useState(0);
  const [changes, setChanges] = useState<string[] | null>(null);

  useEffect(() => {
    requestId.current++;
    setChanges(null);
    setBusy(false);
    const controller = new AbortController();
    setPlan(null);
    setError(null);
    api.load(controller.signal)
      .then((result) => { if (!controller.signal.aborted) setPlan(result); })
      .catch(() => {
        if (controller.signal.aborted) return;
        setError("Check the host connection and your sign-in");
      });
    return () => controller.abort();
  }, [api, attempt]);

  const run = useCallback(async (action: () => Promise<SetupAssistantPlanDto>, checking = false, previous?: SetupAssistantPlanDto) => {
    const id = ++requestId.current;
    setBusy(true);
    setChanges(null);
    try {
      const next = await action();
      if (id !== requestId.current) return;
      if (previous) setChanges(compareSetupChecks(previous, next));
      setPlanRevision(value => value + 1);
      setPlan(next);
      setError(null);
    } catch (reason: unknown) {
      if (id !== requestId.current) return;
      if (checking) {
        setPlan(null);
        setError("The host could not verify the current prerequisites.");
      } else {
        setError(describeSaveFailure(reason));
      }
    } finally {
      if (id === requestId.current) setBusy(false);
    }
  }, []);

  const vm = useMemo(() => (plan ? buildSetupAssistantViewModel(plan) : null), [plan]);

  if (!plan || !vm) {
    return (
      <section aria-label="Setup Assistant" className="space-y-2">
        <h2 className="text-sm font-semibold text-foreground">Setup Assistant</h2>
        {error
          ? <><p role="alert" className="text-sm text-destructive">Setup readiness is unavailable: {error}. Nothing is shown as ready until the host can be read.</p>
            <Button size="sm" variant="outline" onClick={() => setAttempt(value => value + 1)}>Retry readiness</Button></>
          : <p className="text-sm text-muted-foreground" aria-live="polite">Checking this installation…</p>}
      </section>
    );
  }

  return (
    <section aria-label="Setup Assistant" className="space-y-4">
      <div className="flex flex-wrap items-baseline justify-between gap-3">
        <h2 className="text-sm font-semibold text-foreground">Setup Assistant</h2>
        <Link className="ml-auto text-sm underline underline-offset-4" to="/setup">Review workspace setup</Link>
        <Button size="sm" variant="outline" busy={busy} busyLabel="Rechecking…" onClick={() => void run(api.recheck, true, plan)}>
          Recheck readiness
        </Button>
      </div>
      {refreshingStorage ? <p role="status">Refreshing storage evidence…</p> : <>
      <p className="text-sm text-foreground" aria-live="polite">{vm.summary}</p>
      {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}

      {changes && (
        <div role="status" className="space-y-1 border-l-2 border-border pl-3 text-sm">
          <p className="font-medium">{changes.length ? "Status changes since the previous check" : "No status changes for the selected capabilities or their prerequisites."}</p>
          {changes.length > 0 && <ul>{changes.map((change, index) => <li key={index}>{change}</li>)}</ul>}
        </div>
      )}
      <GoalReview key={planRevision} plan={plan} busy={busy} onApply={id => void run(() => api.update(selectProfileRequest(id)))} />

      {vm.activeSteps.length > 0 ? (
        <div className="space-y-2">
          <h3 className="text-sm font-medium">Next steps, in order</h3>
          <ol className="divide-y divide-border border-y border-border" aria-label="Setup steps">
            {vm.activeSteps.map((step) => (
              <PlanStep key={step.prerequisiteId} step={step} labels={vm.capabilityLabels} busy={busy}
                onToggleDefer={() => void run(() => api.update(toggleDeferralRequest(plan, step.prerequisiteId)))} />
            ))}
          </ol>
        </div>
      ) : null}

      <div className="space-y-2">
        <h3 className="text-sm font-medium">Your capabilities</h3>
        <ul className="divide-y divide-border border-y border-border" aria-label="Selected capabilities">
          {vm.selectedCapabilities.map((capability) => {
            const status = presentCapabilityStatus(capability.status);
            return (
              <li key={capability.id} className="grid gap-2 py-3 lg:grid-cols-[14rem_minmax(0,1fr)_auto] lg:items-start">
                <div className="space-y-1">
                  <h4 className="text-sm font-medium">{capability.label}</h4>
                  <StatusBadge status={status.severity} label={status.label} />
                  {capability.usesSyntheticData ? <StatusBadge status="info" label="Synthetic data" /> : null}
                </div>
                <div className="space-y-1 text-sm text-muted-foreground">
                  <p>{capability.outcome}</p>
                  <p>{capability.statusDetail}</p>
                  <CapabilityPrerequisites capability={capability} prerequisites={plan.prerequisites} />
                  {capability.hasRegressed && capability.lastVerifiedAtUtc
                    ? <p className="text-foreground">Was verified ready on {new Date(capability.lastVerifiedAtUtc).toLocaleString()}; it is no longer ready.</p>
                    : null}
                  {capability.limitations.length > 0
                    ? <ul className="list-disc pl-5 text-xs">{capability.limitations.map((item) => <li key={item}>{item}</li>)}</ul>
                    : null}
                </div>
                <div className="flex flex-col items-start gap-2">
                  {capability.firstUseRoute && capability.firstUseLabel
                    ? <Link className="whitespace-nowrap text-sm text-foreground underline decoration-dotted underline-offset-4" to={capability.firstUseRoute}>{capability.firstUseLabel}</Link>
                    : null}
                  {canRemoveCapability(plan, capability.id)
                    ? <Button size="sm" variant="ghost" disabled={busy} aria-label={`Remove ${capability.label} from my setup`}
                        onClick={() => void run(() => api.update(removeCapabilityRequest(plan, capability.id)))}>
                        Remove from my setup
                      </Button>
                    : null}
                </div>
              </li>
            );
          })}
        </ul>
      </div>

      {vm.deferredSteps.length > 0 ? (
        <details className="text-sm">
          <summary className="cursor-pointer font-medium">Deferred steps ({vm.deferredSteps.length})</summary>
          <p className="mt-1 text-xs text-muted-foreground">Deferring a step keeps the capabilities that need it unavailable; it never marks them ready.</p>
          <ol className="mt-2 divide-y divide-border border-y border-border" aria-label="Deferred setup steps">
            {vm.deferredSteps.map((step) => (
              <PlanStep key={step.prerequisiteId} step={step} labels={vm.capabilityLabels} busy={busy}
                onToggleDefer={() => void run(() => api.update(toggleDeferralRequest(plan, step.prerequisiteId)))} />
            ))}
          </ol>
        </details>
      ) : null}

      {vm.availableToAdd.length > 0 ? (
        <details className="text-sm">
          <summary className="cursor-pointer font-medium">Add a capability later</summary>
          <ul className="mt-2 divide-y divide-border border-y border-border" aria-label="Capabilities you can add">
            {vm.availableToAdd.map((capability) => {
              const status = presentCapabilityStatus(capability.status);
              return (
                <li key={capability.id} className="flex flex-wrap items-center justify-between gap-2 py-2">
                  <span><span className="font-medium">{capability.label}</span> <span className="text-muted-foreground">— {capability.outcome}</span></span>
                  <span className="flex items-center gap-2">
                    <StatusBadge status={status.severity} label={status.label} />
                    <Button size="sm" variant="ghost" disabled={busy}
                      onClick={() => void run(() => api.update(addCapabilityRequest(plan, capability.id)))}>
                      Add to my setup
                    </Button>
                  </span>
                  <CapabilityPrerequisites capability={capability} prerequisites={plan.prerequisites} />
                </li>
              );
            })}
          </ul>
        </details>
      ) : null}

      </>}

      {api.generatedPrices ? (
        <details className="text-sm" onToggle={(event) => setShowGeneratedPrices(event.currentTarget.open)}>
          <summary className="cursor-pointer font-medium">Generated prices for offline work</summary>
          <div className="mt-2">
            {showGeneratedPrices
              ? <GeneratedPricesSection api={api.generatedPrices} onChanged={() => void run(() => api.load(), true)} />
              : null}
          </div>
        </details>
      ) : null}

      {api.previewDataRoot && api.applyDataRoot ? (
        <details className="text-sm" open={plan.environment.dataRootChangePendingRestart || undefined}>
          <summary className="cursor-pointer font-medium">Change the data directory</summary>
          <div className="mt-2">
            <DataDirectorySection
              environment={plan.environment}
              labels={vm.capabilityLabels}
              api={{ preview: api.previewDataRoot, apply: api.applyDataRoot }}
              onSaved={() => {
                // A save (including an uncertain response) invalidates evidence about both roots.
                setRefreshingStorage(true);
                void run(() => api.load(), true).finally(() => setRefreshingStorage(false));
              }}
            />
          </div>
        </details>
      ) : null}

      {!refreshingStorage && api.assessUpgrade ? (
        <UpgradeReadinessSection
          key={JSON.stringify([plan.environment.dataRoot, plan.environment.effectiveDataRoot, plan.environment.applicationVersion])}
          assess={api.assessUpgrade}
        />
      ) : null}

      <details className="text-sm" hidden={refreshingStorage}>
        <summary className="cursor-pointer font-medium">This installation</summary>
        <dl className="mt-2 grid gap-x-4 gap-y-1 text-xs sm:grid-cols-[12rem_minmax(0,1fr)]">
          <dt className="text-muted-foreground">Version</dt><dd>{plan.environment.applicationVersion}</dd>
          <dt className="text-muted-foreground">System</dt><dd>{plan.environment.operatingSystem} · {plan.environment.runtimeVersion}</dd>
          <dt className="text-muted-foreground">Configuration file</dt>
          <dd className="break-all">{plan.environment.configurationPath} {plan.environment.configurationFileExists ? "" : "(not created yet)"}</dd>
          <dt className="text-muted-foreground">Data directory</dt>
          <dd className="break-all">{plan.environment.dataRoot} ({plan.environment.dataRootAccessDenied ? "cannot be listed" : plan.environment.dataRootExists ? formatFreeSpace(plan.environment.dataRootFreeBytes) : "missing"})
            {plan.environment.dataRootChangePendingRestart && plan.environment.effectiveDataRoot
              ? <> · the running host still uses {plan.environment.effectiveDataRoot} until it restarts</>
              : null}</dd>
          <dt className="text-muted-foreground">Database persistence</dt><dd>{plan.environment.persistenceMode}</dd>
          <dt className="text-muted-foreground">Market data source</dt><dd>{plan.environment.marketDataSource}</dd>
          <dt className="text-muted-foreground">Existing installation</dt>
          <dd>{plan.environment.existingInstallationDetected ? plan.environment.existingInstallationSignals.join(" ") : "No earlier Meridian data or configuration found."}</dd>
        </dl>
        <ul className="mt-2 list-disc pl-5 text-xs text-muted-foreground">
          {plan.notices.map((notice) => <li key={notice}>{notice}</li>)}
          <li>Evaluated by the Meridian {plan.evaluatedBy} at {new Date(plan.evaluatedAtUtc).toLocaleString()}. Settings marked as host environment are changed on the host and need a restart; this page cannot change them.</li>
        </ul>
      </details>
    </section>
  );
}

/** Saving progress is limited to signed-in operators; say so rather than echoing a status code. */
export function describeSaveFailure(reason: unknown): string {
  const message = reason instanceof Error ? reason.message : "";
  if (/\b401\b|authentication/i.test(message)) {
    return "Saving setup progress requires signing in. Sign in and reopen Settings to load your saved plan.";
  }
  return message === "Unknown setup profile"
    ? "Unknown setup profile. Reopen Settings to load current choices."
    : "The setup change could not be saved. Reopen Settings to confirm your saved progress.";
}

function CapabilityPrerequisites({ capability, prerequisites }: {
  capability: SetupCapabilityDto;
  prerequisites: SetupPrerequisiteDto[];
}) {
  if (!capability.requiredPrerequisiteIds.length && !capability.optionalPrerequisiteIds.length) return null;
  return (
    <details className="w-full text-sm">
      <summary className="cursor-pointer">Inspect prerequisites for {capability.label}</summary>
      {(["Required", "Optional"] as const).map(group => {
        const ids = group === "Required" ? capability.requiredPrerequisiteIds : capability.optionalPrerequisiteIds;
        if (ids.length === 0) return null;
        return <div key={group} className="mt-2">
          <h4 className="font-medium">{group}</h4>
          <ul className="space-y-2 pl-4">
            {ids.map(id => {
              const item = prerequisites.find(candidate => candidate.id === id);
              if (!item) return <li key={id}>{id} — evidence unavailable</li>;
              return <li key={id}>
                <EvidenceLabel item={item} />
                <p>{item.detail}</p>
                {item.remediation && <p>{item.remediation.summary}</p>}
                {item.remediation?.route && item.remediation.actionLabel &&
                  <Link className="underline" to={item.remediation.route}>{item.remediation.actionLabel}</Link>}
              </li>;
            })}
          </ul>
        </div>;
      })}
    </details>
  );
}

function PlanStep({ step, labels, busy, onToggleDefer }: {
  step: SetupPlanStepDto;
  labels: Record<string, string>;
  busy: boolean;
  onToggleDefer: () => void;
}) {
  const status = presentPrerequisiteStatus(step.status);
  const remediation = step.remediation;
  return (
    <li className="grid gap-2 py-3 lg:grid-cols-[14rem_minmax(0,1fr)_auto] lg:items-start">
      <div className="space-y-1">
        <h4 className="text-sm font-medium">{step.order}. {step.label}</h4>
        <StatusBadge status={status.severity} label={status.label} />
      </div>
      <div className="space-y-1 text-sm text-muted-foreground">
        <p>{step.detail}</p>
        {remediation ? <p className="text-foreground">{remediation.summary}</p> : null}
        {remediation && remediation.configurationKeys.length > 0
          ? <p className="text-xs">Setting{remediation.configurationKeys.length > 1 ? "s" : ""}: {remediation.configurationKeys.map((key) => <code key={key} className="mr-2">{key}</code>)}</p>
          : null}
        {remediation?.requiresHostRestart ? <p className="text-xs">Takes effect after the host restarts.</p> : null}
        {remediation?.documentationPath ? <p className="text-xs">Guide: <code>{remediation.documentationPath}</code></p> : null}
        <p className="text-xs">Unblocks: {step.unblocksCapabilityIds.map((id) => labels[id] ?? id).join(", ")}</p>
      </div>
      <div className="flex flex-col items-start gap-2">
        {remediation?.route && remediation.actionLabel
          ? <Link className="whitespace-nowrap text-sm text-foreground underline decoration-dotted underline-offset-4" to={remediation.route}>{remediation.actionLabel}</Link>
          : null}
        <Button size="sm" variant="ghost" disabled={busy} onClick={onToggleDefer}>
          {step.isDeferred ? "Resume this step" : "Defer for now"}
        </Button>
      </div>
    </li>
  );
}
