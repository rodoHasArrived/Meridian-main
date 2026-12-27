import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { getSecurityIdentity, proposeSecurityLifecycle, type LifecycleDraft } from "@/lib/api/security-master.api";
import type { SecurityIdentityDrillIn, SecurityMasterConflict } from "@/types";

type Choice = { label: string; draft: LifecycleDraft };

function choicesFor(source: SecurityIdentityDrillIn, target: SecurityIdentityDrillIn, conflict: SecurityMasterConflict, now: number): Choice[] {
  if (source.status !== "Active" || target.status !== "Active" || !conflict.contestedIdentifier) return [];
  const base = {
    securityId: source.securityId, expectedVersion: source.version, reason: "", conflictId: conflict.conflictId,
    otherSecurityId: target.securityId, otherVersion: target.version
  };
  const result: Choice[] = [];
  const normalized = (text?: string | null) => text?.trim().toUpperCase();
  const applies = (id: SecurityIdentityDrillIn["identifiers"][number]) =>
    normalized(id.kind) === normalized(conflict.fieldPath.split(".").at(-1)) &&
    normalized(id.value) === normalized(conflict.contestedIdentifier) &&
    (!conflict.contestedProvider || normalized(id.provider) === normalized(conflict.contestedProvider)) &&
    Date.parse(id.validFrom) <= now && (!id.validTo || now < Date.parse(id.validTo));
  const claimants = source.identifiers.filter(applies);
  if (!claimants.length || !target.identifiers.some(applies)) return [];
  if (source.assetClass === target.assetClass) {
    result.push({
      label: `Merge ${source.displayName} into ${target.displayName}. Keep ${target.securityId}.`,
      draft: { ...base, action: "Merge", survivorSecurityId: target.securityId, survivorVersion: target.version }
    });
  }
  for (const id of claimants) {
    if (id.isPrimary) continue;
    result.push({
      label: `End ${id.kind} ${id.value} on ${source.displayName} (${source.securityId})`,
      draft: { ...base, action: "EndIdentifier", identifierKind: id.kind, identifierValue: id.value, provider: id.provider }
    });
  }
  return result;
}

async function stageReviewedDraft(draft: LifecycleDraft) {
  const result = await proposeSecurityLifecycle(draft);
  if (result.securityId !== draft.securityId || result.state !== "Draft" || !result.revisionId?.trim())
    throw new Error("Draft response could not be verified. Refresh the workbench before retrying.");
  return result.revisionId;
}

export function SecurityStatusProposal({ identity, fundProfileId }: {
  identity: SecurityIdentityDrillIn; fundProfileId?: string | null;
}) {
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [revision, setRevision] = useState("");
  const [error, setError] = useState("");
  const action = identity.status === "Inactive" ? "Restore" : "Retire";
  if (!["Active", "Inactive"].includes(identity.status) || !Number.isSafeInteger(identity.version) || identity.version < 1)
    return null;

  async function stage() {
    if (busy || !reason.trim() || revision) return;
    setBusy(true);
    setError("");
    try {
      setRevision(await stageReviewedDraft({
        securityId: identity.securityId, expectedVersion: identity.version, action, reason: reason.trim(), fundProfileId
      }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Refresh the security and review its status before retrying.");
    } finally {
      setBusy(false);
    }
  }

  return <details className="rounded-md border border-border p-3 text-sm">
    <summary className="cursor-pointer font-medium">{action} security</summary>
    <div className="mt-3 grid gap-2">
      <p className="break-words">{identity.displayName} · {identity.securityId} · v{identity.version}</p>
      <p>{action === "Retire"
        ? "Publication stops new purchases. Existing lots keep this identity and can still be reduced."
        : "Publication reactivates this identity from that time. A merged record with a redirect cannot be restored."}</p>
      {revision ? <p role="status">Draft {revision} needs independent review and publication.</p> : <>
        <Input aria-label="Reason for status change" placeholder="Reason for status change" disabled={busy}
          value={reason} onChange={event => setReason(event.target.value)} />
        <Button type="button" size="sm" className="w-fit" disabled={!reason.trim() || busy} busy={busy} onClick={() => void stage()}>
          {action === "Retire" ? "Stage retirement draft" : "Stage restoration draft"}
        </Button>
      </>}
      {error && <p role="alert" className="text-danger">{error}</p>}
    </div>
  </details>;
}

export function SecurityIdentityRepair({ conflict, fundProfileId }: { conflict: SecurityMasterConflict; fundProfileId?: string | null }) {
  const [choices, setChoices] = useState<Choice[] | null>(null);
  const [choice, setChoice] = useState<Choice | null>(null);
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [revision, setRevision] = useState("");

  async function review() {
    setBusy(true);
    setError("");
    try {
      const [a, b] = await Promise.all([getSecurityIdentity(conflict.valueA), getSecurityIdentity(conflict.valueB)]);
      if (a.securityId !== conflict.valueA || b.securityId !== conflict.valueB || a.securityId === b.securityId ||
          !Number.isSafeInteger(a.version) || !Number.isSafeInteger(b.version) || a.version < 1 || b.version < 1) {
        throw new Error("Unverified claimant records.");
      }
      const now = Date.now();
      setChoices([...choicesFor(a, b, conflict, now), ...choicesFor(b, a, conflict, now)]);
    } catch {
      setError("Could not load both current security records. Refresh the queue and try again.");
    } finally {
      setBusy(false);
    }
  }

  async function stage() {
    if (!choice || !reason.trim() || busy) return;
    setBusy(true);
    setError("");
    try {
      setRevision(await stageReviewedDraft({ ...choice.draft, reason: reason.trim(), fundProfileId }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Draft refused. Refresh the records before retrying.");
      setChoices(null);
      setChoice(null);
    } finally {
      setBusy(false);
    }
  }

  if (revision) return <p role="status">Draft {revision} needs independent review and publication. Refresh the queue after publication.</p>;
  return (
    <div className="grid max-w-xl gap-3 text-sm">
      {!choices ? <Button size="sm" variant="outline" busy={busy} onClick={() => void review()}>Review duplicate</Button> : (
        <fieldset disabled={busy} className="grid gap-2">
          <legend className="mb-2 font-medium">Choose a repair for independent review</legend>
          {choices.map((item, index) => (
            <label key={index} className="flex items-start gap-2 break-words">
              <input type="radio" name={conflict.conflictId} checked={choice === item} onChange={() => setChoice(item)} />
              {item.label}
            </label>
          ))}
          {choices.length === 0 && <p>No compatible merge or shared secondary identifier found. Review the primary identifier in the workbench.</p>}
          {choice && <>
            <p className="text-muted-foreground">{choice.draft.action === "Merge"
              ? "Publication retires the duplicate. Existing lots keep their original security ID."
              : "Publication ends this identifier. Both securities stay active."}</p>
            <Input aria-label="Reason for repair" placeholder="Reason for repair" value={reason} onChange={event => setReason(event.target.value)} />
          </>}
          <div className="flex gap-2">
            {choice && <Button size="sm" disabled={!reason.trim()} busy={busy} onClick={() => void stage()}>Stage draft</Button>}
            <Button size="sm" variant="ghost" onClick={() => { setChoices(null); setChoice(null); setReason(""); }}>Cancel</Button>
          </div>
        </fieldset>
      )}
      {error && <p role="alert" className="text-danger">{error}</p>}
    </div>
  );
}
