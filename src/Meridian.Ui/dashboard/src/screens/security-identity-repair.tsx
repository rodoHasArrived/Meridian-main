import { useState } from "react";
import { Button } from "@/components/ui/button";
import { RadioGroup } from "@/components/ui/radio-group";
import { Input } from "@/components/ui/input";
import { getSecurityIdentity, proposeSecurityIdentifierChange, proposeSecurityLifecycle, type LifecycleDraft } from "@/lib/api/security-master.api";
import type { SecurityIdentityDrillIn, SecurityMasterConflict } from "@/types";

type Identifier = SecurityIdentityDrillIn["identifiers"][number];
type Choice = { label: string; draft: LifecycleDraft } | { label: string; identity: SecurityIdentityDrillIn; identifier: Identifier };

function matchesClaim(conflict: SecurityMasterConflict, now: number,
  id: Pick<Identifier, "kind" | "value" | "provider" | "validFrom" | "validTo" | "normalizedValue" | "normalizedProvider">) {
  const normalized = (text?: string | null) => text?.trim().toUpperCase();
  return normalized(id.kind) === normalized(conflict.fieldPath.split(".").at(-1)) &&
    normalized(id.normalizedValue || id.value) === normalized(conflict.contestedIdentifier) &&
    (!conflict.contestedProvider || normalized(id.normalizedProvider || id.provider) === normalized(conflict.contestedProvider)) &&
    Date.parse(id.validFrom) <= now && (!id.validTo || now < Date.parse(id.validTo));
}

function matchingAliases(identity: SecurityIdentityDrillIn, conflict: SecurityMasterConflict, now: number) {
  return (identity.aliases ?? []).filter(alias => alias.isEnabled &&
    matchesClaim(conflict, now, { ...alias, kind: alias.aliasKind, value: alias.aliasValue }));
}

function choicesFor(source: SecurityIdentityDrillIn, target: SecurityIdentityDrillIn, conflict: SecurityMasterConflict, now: number): Choice[] {
  if (source.status !== "Active" || target.status !== "Active" || !conflict.contestedIdentifier) return [];
  const base = {
    securityId: source.securityId, expectedVersion: source.version, reason: "", conflictId: conflict.conflictId,
    otherSecurityId: target.securityId, otherVersion: target.version
  };
  const result: Choice[] = [];
  const applies = (id: Identifier) => matchesClaim(conflict, now, id);
  const claimants = source.identifiers.filter(applies);
  if ((!claimants.length && !matchingAliases(source, conflict, now).length) ||
      (!target.identifiers.some(applies) && !matchingAliases(target, conflict, now).length)) return [];
  if (source.assetClass === target.assetClass) {
    result.push({
      label: `Merge ${source.displayName} into ${target.displayName}. Keep ${target.securityId}.`,
      draft: { ...base, action: "Merge", survivorSecurityId: target.securityId, survivorVersion: target.version }
    });
  }
  for (const id of claimants) {
    if (id.isPrimary) {
      if (!id.validTo) result.push({
        label: `Replace ${id.kind} ${id.value} on ${source.displayName} (${source.securityId}) · ${id.provider?.trim() || "No provider"}`,
        identity: source, identifier: id
      });
      continue;
    }
    result.push({
      label: `End ${id.kind} ${id.value} on ${source.displayName} (${source.securityId}) · ${id.provider?.trim() || "No provider"}`,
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

function useReviewFund(selected?: string | null) {
  const [entered, setEntered] = useState("");
  const fund = selected?.trim() || entered.trim();
  const field = selected?.trim()
    ? <p className="break-all text-muted-foreground">Review fund · {fund}</p>
    : <label className="grid gap-1">
        <span>Fund profile ID for impact review</span>
        <Input required value={entered} onChange={event => setEntered(event.target.value)} />
      </label>;
  return { fund, field };
}

function IdentifierReplacement({ identity, identifier, fundProfileId, complete, onBusy }: {
  identity: SecurityIdentityDrillIn;
  identifier: Identifier;
  fundProfileId?: string | null;
  complete?: (id: string) => void;
  onBusy?: (busy: boolean) => void;
}) {
  const [replacement, setReplacement] = useState("");
  const [effective, setEffective] = useState("");
  const [evidence, setEvidence] = useState("");
  const [reason, setReason] = useState("");
  const { fund, field } = useReviewFund(fundProfileId);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [revision, setRevision] = useState("");
  const valid = fund && replacement.trim() && replacement.trim().toUpperCase() !== identifier.value.trim().toUpperCase()
    && evidence.trim() && reason.trim();
  async function submit() {
    if (!valid || busy || revision) return;
    const at = effective ? new Date(effective + "Z") : new Date();
    if (!Number.isFinite(at.valueOf()) || at.valueOf() <= Date.parse(identifier.validFrom) || at.valueOf() > Date.now()) {
      setError("Choose a UTC time after the identifier opened and no later than now.");
      return;
    }
    setBusy(true);
    onBusy?.(true);
    setError("");
    try {
      const draft = await proposeSecurityIdentifierChange({
        securityId: identity.securityId, expectedVersion: identity.version, kind: identifier.kind,
        oldValue: identifier.value, newValue: replacement.trim(), provider: identifier.provider,
        effectiveAt: at.toISOString(), evidenceReference: evidence.trim(), justification: reason.trim(), fundProfileId: fund
      });
      if (draft.securityId !== identity.securityId || draft.state !== "Draft" || !draft.revisionId?.trim())
        throw new Error("The identifier draft could not be verified. Check pending revisions before retrying.");
      setRevision(draft.revisionId);
      complete?.(draft.revisionId);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Check pending revisions before retrying.");
    } finally {
      setBusy(false);
      onBusy?.(false);
    }
  }
  if (revision) return <p role="status">Draft {revision} needs independent review and publication.</p>;
  return <fieldset disabled={busy} className="grid gap-2">
    <legend className="mb-1 break-all">Replace {identifier.kind} {identifier.value} · {identity.securityId} · v{identity.version}</legend>
    {field}
    <p>Publication ends the old assignment and opens the replacement at the same time. Earlier history stays intact.</p>
    <label>Replacement identifier<Input value={replacement} onChange={event => setReplacement(event.target.value)} /></label>
    <label>Effective time in UTC (leave blank for now)<Input type="datetime-local" value={effective} onChange={event => setEffective(event.target.value)} /></label>
    <label>Evidence Vault reference<Input value={evidence} onChange={event => setEvidence(event.target.value)} /></label>
    <label>Reason for identifier change<Input value={reason} onChange={event => setReason(event.target.value)} /></label>
    <Button type="button" className="w-fit" size="sm" disabled={!valid} busy={busy} onClick={() => void submit()}>Stage identifier change</Button>
    {error && <p role="alert" className="text-danger">{error}</p>}
  </fieldset>;
}

export function SecurityStatusProposal({ identity, fundProfileId }: {
  identity: SecurityIdentityDrillIn; fundProfileId?: string | null;
}) {
  const [reason, setReason] = useState("");
  const { fund, field } = useReviewFund(fundProfileId);
  const [busy, setBusy] = useState(false);
  const [revision, setRevision] = useState("");
  const [error, setError] = useState("");
  const action = identity.status === "Inactive" ? "Restore" : "Retire";
  if (!["Active", "Inactive"].includes(identity.status) || !Number.isSafeInteger(identity.version) || identity.version < 1)
    return null;

  async function stage() {
    if (busy || !fund || !reason.trim() || revision) return;
    setBusy(true);
    setError("");
    try {
      setRevision(await stageReviewedDraft({
        securityId: identity.securityId, expectedVersion: identity.version, action, reason: reason.trim(), fundProfileId: fund
      }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Refresh the security and review its status before retrying.");
    } finally {
      setBusy(false);
    }
  }

  const open = action === "Retire" ? (identity.identifiers ?? []).filter(id => !id.validTo && Date.parse(id.validFrom) <= Date.now()) : [];
  return <>
    {open.length > 0 && <details className="rounded-md border border-border p-3 text-sm">
      <summary className="cursor-pointer font-medium">Change identifier</summary>
      {open.map(id => <details className="mt-2" key={[id.kind, id.value, id.provider, id.validFrom].join("/")}>
        <summary className="cursor-pointer break-all">{id.kind} {id.value} {id.provider} {id.isPrimary && "· Primary"}</summary>
        <IdentifierReplacement identity={identity} identifier={id} fundProfileId={fundProfileId} />
      </details>)}
    </details>}
    <details className="rounded-md border border-border p-3 text-sm">
    <summary className="cursor-pointer font-medium">{action} security</summary>
    <div className="mt-3 grid gap-2">
      <p className="break-words">{identity.displayName} · {identity.securityId} · v{identity.version}</p>
      <p>{action === "Retire"
        ? "Publication stops new purchases. Existing lots keep this identity and can still be reduced."
        : "Publication reactivates this identity from that time. A merged record with a redirect cannot be restored."}</p>
      {revision ? <p role="status">Draft {revision} needs independent review and publication.</p> : <>
        {field}
        <Input aria-label="Reason for status change" placeholder="Reason for status change" disabled={busy}
          value={reason} onChange={event => setReason(event.target.value)} />
        <Button type="button" size="sm" className="w-fit" disabled={!fund || !reason.trim() || busy} busy={busy} onClick={() => void stage()}>
          {action === "Retire" ? "Stage retirement draft" : "Stage restoration draft"}
        </Button>
      </>}
      {error && <p role="alert" className="text-danger">{error}</p>}
    </div>
    </details>
  </>;
}

export function SecurityIdentityRepair({ conflict, fundProfileId, onDraftStaged }: {
  conflict: SecurityMasterConflict;
  fundProfileId?: string | null;
  onDraftStaged?: () => void;
}) {
  const [choices, setChoices] = useState<Choice[] | null>(null);
  const [aliases, setAliases] = useState<SecurityIdentityDrillIn["aliases"]>([]);
  const [choice, setChoice] = useState<Choice | null>(null);
  const [reason, setReason] = useState("");
  const { fund, field } = useReviewFund(fundProfileId);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [revision, setRevision] = useState("");

  function staged(revisionId: string) {
    setRevision(revisionId);
    onDraftStaged?.();
  }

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
      setAliases([...matchingAliases(a, conflict, now), ...matchingAliases(b, conflict, now)]);
      setChoices([...choicesFor(a, b, conflict, now), ...choicesFor(b, a, conflict, now)]);
    } catch {
      setError("Could not load both current security records. Refresh the queue and try again.");
    } finally {
      setBusy(false);
    }
  }

  async function stage() {
    if (!choice || !("draft" in choice) || !reason.trim() || !fund || busy) return;
    setBusy(true);
    setError("");
    try {
      staged(await stageReviewedDraft({ ...choice.draft, reason: reason.trim(), fundProfileId: fund }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Draft refused. Refresh the records before retrying.");
      setChoices(null);
      setChoice(null);
    } finally {
      setBusy(false);
    }
  }

  if (revision) return <p role="status">Draft {revision} needs independent review and publication. Open the draft in Changes in review.</p>;
  return (
    <div className="grid max-w-xl gap-3 text-sm">
      {!choices ? <Button size="sm" variant="outline" busy={busy} onClick={() => void review()}>Review duplicate</Button> : (
        <fieldset disabled={busy} className="grid gap-2">
          <legend className="mb-2 font-medium">Choose a repair for independent review</legend>
          {aliases.length > 0 && (
            <div className="grid gap-1 rounded-md border border-border p-2">
              <p>An enabled alias also claims this value. Ending an identifier leaves its aliases in place.
                Correct an alias through the Security Master alias API using its existing ID and the reviewed end time.</p>
              {aliases.map(alias => <p key={alias.aliasId} className="break-all font-mono text-xs">
                {alias.aliasValue} · {alias.provider ?? "No provider"} · Security {alias.securityId} · Alias {alias.aliasId}
              </p>)}
            </div>
          )}
          {choices.length > 0 && <RadioGroup
            aria-label="Repair to propose"
            name={conflict.conflictId}
            disabled={busy}
            value={choice ? String(choices.indexOf(choice)) : undefined}
            options={choices.map((item, index) => ({ value: String(index), label: <span className="break-words">{item.label}</span> }))}
            onChange={value => {
              const next = choices[Number(value)];
              if (!next || next === choice) return;
              setChoice(next);
              setReason("");
              setError("");
            }}
          />}
          {choices.length === 0 && <p>No current repair matches both records. Refresh the queue and check both identifiers in the workbench.</p>}
          {choice && "identifier" in choice && <IdentifierReplacement
            key={[choice.identity.securityId, choice.identifier.kind, choice.identifier.provider, choice.identifier.value].join("/")} identity={choice.identity} identifier={choice.identifier}
            fundProfileId={fundProfileId} complete={staged} onBusy={setBusy} />}
          {choice && "draft" in choice && <>
            <p className="text-muted-foreground">{choice.draft.action === "Merge"
              ? "Publication retires the duplicate. Existing lots keep their original security ID."
              : "Publication ends this identifier. Both securities stay active."}</p>
            {field}
            <Input aria-label="Reason for repair" placeholder="Reason for repair" value={reason} onChange={event => setReason(event.target.value)} />
          </>}
          <div className="flex gap-2">
            {choice && "draft" in choice && <Button size="sm" disabled={!fund || !reason.trim()} busy={busy} onClick={() => void stage()}>Stage draft</Button>}
            <Button size="sm" variant="ghost" onClick={() => { setChoices(null); setChoice(null); setReason(""); }}>Cancel</Button>
          </div>
        </fieldset>
      )}
      {error && <p role="alert" className="text-danger">{error}</p>}
    </div>
  );
}
