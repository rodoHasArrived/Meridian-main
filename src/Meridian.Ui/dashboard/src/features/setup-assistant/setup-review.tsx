import { useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { StatusBadge } from "@/design-system/status";
import type { SetupAssistantPlanDto, SetupPrerequisiteDto } from "@/types";
import { presentCapabilityStatus, presentPrerequisiteStatus } from "./setup-assistant.view-model";

const owners = {
  HostEnvironment: "Host environment",
  HostConfiguration: "Host configuration",
  HostData: "Host data",
  Governed: "Separate approval"
};

export function EvidenceLabel({ item }: { item: SetupPrerequisiteDto }) {
  const status = presentPrerequisiteStatus(item.status);
  return (
    <div className="flex flex-wrap items-center gap-2">
      <span>{item.label}</span>
      <StatusBadge status={status.severity} label={status.label} />
      <span className="text-xs text-muted-foreground">
        {owners[item.authority] ?? "Owner unknown"}{item.isDeferred ? " · Deferred" : ""}
      </span>
    </div>
  );
}

/** Compare membership only. The host still orders steps and determines readiness. */
export function GoalReview({ plan, busy, onApply }: {
  plan: SetupAssistantPlanDto;
  busy: boolean;
  onApply: (id: string) => void;
}) {
  const id = useId();
  const label = useRef<HTMLLabelElement>(null);
  const select = useRef<HTMLSelectElement>(null);
  const [draft, setDraft] = useState("");
  const current = plan.profiles.find(profile => profile.id === plan.selectedProfileId);
  const proposed = plan.profiles.find(profile => profile.id === draft && draft !== plan.selectedProfileId);
  const nextIds = new Set([...(proposed?.capabilityIds ?? []), ...plan.additionalCapabilityIds]);
  const selected = plan.capabilities.filter(item => item.isSelected);
  const next = plan.capabilities.filter(item => nextIds.has(item.id));
  const removed = selected.filter(item => !nextIds.has(item.id));
  const existing = new Set(selected.flatMap(item => item.requiredPrerequisiteIds));
  const allRequired = next.flatMap(item => item.requiredPrerequisiteIds);
  const required = new Set(allRequired.filter(key => !existing.has(key)));
  const missing = !nextIds.size || next.length !== nextIds.size || allRequired.some(key => !plan.prerequisites.some(item => item.id === key));

  function finish() {
    setDraft("");
    select.current?.focus();
  }

  return (
    <div className="space-y-3 text-sm">
      <div className="grid gap-2 sm:grid-cols-[minmax(0,16rem)_minmax(0,1fr)] sm:items-start">
        <label ref={label} tabIndex={-1} htmlFor={id} className="font-medium">What do you want to do with Meridian?</label>
        <div className="space-y-1">
          <Select ref={select} id={id} value={draft || plan.selectedProfileId || ""} disabled={busy}
            onChange={event => setDraft(event.target.value)}>
            <option value="" disabled>Choose a goal…</option>
            {plan.profiles.map(profile => <option key={profile.id} value={profile.id}>{profile.label}</option>)}
          </Select>
          <p className="text-xs text-muted-foreground">{(proposed ?? current)?.description}</p>
        </div>
      </div>
      {proposed && (
        <section aria-label="Goal preview" className="space-y-3 rounded border border-border p-3">
          <h3 aria-live="polite" className="font-semibold">Preview · {proposed.label} (unsaved)</h3>
          <p>Your current plan below still uses {current?.label ?? "your existing selection"}. Saving changes only your checklist.
            It keeps added capabilities and deferrals. It cannot change host settings, move records or authorize trading.</p>
          <ul className="divide-y divide-border" aria-label="Proposed capabilities">
            {next.map(item => {
              const status = presentCapabilityStatus(item.status);
              return (
                <li key={item.id} className="flex flex-wrap items-center gap-2 py-1">
                  <span className="w-12 text-xs text-muted-foreground">{item.isSelected ? "Keep" : "Add"}</span>
                  {item.label}
                  <StatusBadge status={status.severity} label={status.label} />
                  {item.usesSyntheticData && <StatusBadge status="info" label="Synthetic data" />}
                </li>
              );
            })}
          </ul>
          {removed.length > 0 && <p>Leaving the checklist · {removed.map(item => item.label).join(", ")}</p>}
          {missing ? <p role="alert">The host omitted part of this goal. Recheck readiness before saving.</p> : (
            <>
              <h4 className="font-medium">New required prerequisites ({required.size})</h4>
              <ul className="space-y-2">
                {plan.prerequisites.filter(item => required.has(item.id)).map(item => (
                  <li key={item.id}>
                    <EvidenceLabel item={item} />
                    {item.status !== "Satisfied" && <p className="text-muted-foreground">{item.remediation?.summary ?? item.detail}</p>}
                  </li>
                ))}
              </ul>
            </>
          )}
          <div className="flex gap-2">
            <Button size="sm" disabled={busy || missing} onClick={() => { setDraft(""); label.current?.focus(); onApply(proposed.id); }}>Save goal</Button>
            <Button size="sm" variant="outline" disabled={busy} onClick={finish}>Cancel preview</Button>
          </div>
        </section>
      )}
    </div>
  );
}

export function compareSetupChecks(before: SetupAssistantPlanDto, after: SetupAssistantPlanDto): string[] {
  const selected = after.capabilities.filter(item => item.isSelected);
  const oldSelection = before.capabilities.filter(item => item.isSelected);
  if (before.selectedProfileId !== after.selectedProfileId || selected.length !== oldSelection.length ||
    selected.some(item => !oldSelection.some(old => old.id === item.id))) {
    return ["The host returned a different selection. Review the updated plan before comparing checks."];
  }
  const changes: string[] = [];
  const relevant = new Set(selected.flatMap(item => [...item.requiredPrerequisiteIds, ...item.optionalPrerequisiteIds]));
  for (const item of oldSelection) {
    for (const key of [...item.requiredPrerequisiteIds, ...item.optionalPrerequisiteIds]) relevant.add(key);
  }
  for (const item of selected) {
    const previous = before.capabilities.find(candidate => candidate.id === item.id);
    if (previous?.status !== item.status) {
      changes.push(`${item.label} · ${previous ? presentCapabilityStatus(previous.status).label : "No evidence"} → ${presentCapabilityStatus(item.status).label}`);
    }
  }
  for (const key of relevant) {
    const previous = before.prerequisites.find(item => item.id === key);
    const current = after.prerequisites.find(item => item.id === key);
    if (previous?.status !== current?.status) {
      changes.push(`${current?.label ?? previous?.label} · ${previous ? presentPrerequisiteStatus(previous.status).label : "No evidence"} → ${current ? presentPrerequisiteStatus(current.status).label : "No evidence"}`);
    }
  }
  return changes;
}
