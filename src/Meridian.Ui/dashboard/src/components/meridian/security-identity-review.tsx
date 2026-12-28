import { VALUE_STATE_LABELS } from "@/lib/format";
import { AsOfText } from "@/components/ui/as-of-text";
import type { SecurityMasterPendingRevision } from "@/lib/api/security-master-workbench.api";

export function isIdentityReview(row: SecurityMasterPendingRevision) {
  return row.fieldPath === "security.lifecycle" || row.fieldPath === "identifiers.change";
}

export function isRestoreReview(row: SecurityMasterPendingRevision) {
  return row.fieldPath === "security.lifecycle" && values(row.fieldValue).Action === "Restore";
}

export function canRequestIdentityWithdrawal(row: SecurityMasterPendingRevision) {
  return row.fieldPath === "identifiers.change" || isRestoreReview(row);
}

function values(raw: string | null): Record<string, unknown> {
  try {
    const parsed: unknown = JSON.parse(raw ?? "");
    if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed as Record<string, unknown>;
  } catch {
    // The retained source remains available for inspection below.
  }
  return {};
}

export function SecurityIdentityReview({ revision }: { revision: SecurityMasterPendingRevision }) {
  const record = values(revision.fieldValue);
  const text = (key: string) => typeof record[key] === "string" ? record[key] as string : null;
  const version = (key: string) => typeof record[key] === "number" && Number.isSafeInteger(record[key]) ? ` · v${record[key]}` : "";
  const replacement = revision.fieldPath === "identifiers.change";
  const survivor = text("SurvivorSecurityId");
  const other = text("OtherSecurityId");
  const start = text("IdentifierValidFrom");
  return (
    <div className="grid gap-2">
      <dl className="grid gap-x-5 gap-y-2 rounded border border-border p-3 sm:grid-cols-2">
        <div>
          <dt className="text-muted-foreground">{survivor ? "Duplicate security" : "Security to change"}</dt>
          <dd className="break-all font-mono text-xs">{revision.securityId}{version("ExpectedVersion")}</dd>
        </div>
        {survivor ? (
          <div>
            <dt className="text-muted-foreground">Survivor</dt>
            <dd className="break-all font-mono text-xs">{survivor}{version("SurvivorVersion")}</dd>
          </div>
        ) : other ? (
          <div>
            <dt className="text-muted-foreground">Other claimant</dt>
            <dd className="break-all font-mono text-xs">{other}{version("OtherVersion")}</dd>
          </div>
        ) : null}
        <div>
          <dt className="text-muted-foreground">Fund profile</dt>
          <dd className="break-all">{revision.fundProfileId || "Unscoped"}</dd>
        </div>
        {text("Provider") && <div><dt className="text-muted-foreground">Provider</dt><dd>{text("Provider")}</dd></div>}
        {start && <div><dt className="text-muted-foreground">Assignment started</dt><dd><AsOfText value={start} /></dd></div>}
        {replacement && <div>
          <dt className="text-muted-foreground">Evidence</dt>
          <dd className="break-all">{text("EvidenceReference") || text("CorporateActionId") || "No reference recorded"}</dd>
        </div>}
      </dl>
      {!replacement && <p className="text-muted-foreground">The change takes effect at publication. Existing lots keep their original security ID.</p>}
      <details><summary className="cursor-pointer">Inspect the retained proposal</summary>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-all text-xs">{revision.fieldValue ?? VALUE_STATE_LABELS.unavailable}</pre>
      </details>
    </div>
  );
}
