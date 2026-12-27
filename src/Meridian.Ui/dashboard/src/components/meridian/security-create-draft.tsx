import { useEffect, useMemo, useState } from "react";
import { FilePlus2 } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError } from "@/lib/api-errors";
import {
  getSecurityAssetClassDefinition,
  type SecurityAssetClassDefinition
} from "@/lib/api/security-master-schema.api";
import {
  proposeSecurityCreation,
  type ProposeSecurityCreationInput,
  type SecurityMasterEditResult
} from "@/lib/api/security-master-workbench.api";
import { buildEconomicSummary } from "./security-economic-summary";
import { buildSchemaFieldGroups, buildSchemaValueEditor } from "./security-passport-schema-fields.view-model";
import {
  buildAssetTerms,
  buildCreateDraftRequest,
  CREATE_DRAFT_ASSET_CLASSES,
  emptyCreateDraftForm,
  validateCreateDraftForm,
  type CreateDraftForm
} from "./security-create-draft.view-model";

export interface SecurityCreateDraftPanelProps {
  /** Prefilled form, for example from a "Master this" coverage draft. */
  initial?: CreateDraftForm;
  loadSchema?: (assetClass: string) => Promise<SecurityAssetClassDefinition>;
  propose?: (input: ProposeSecurityCreationInput) => Promise<SecurityMasterEditResult>;
  onStaged?: (result: SecurityMasterEditResult) => void;
  onCancel?: () => void;
}

type Step = "edit" | "review" | "staged";

/**
 * Stages a new security as a governed creation draft (Security Master review Priority 3). The term
 * fields come from the served asset-class schema; the review step shows a plain-language economic
 * summary so a unit or convention error is visible before an independent reviewer approves it. Staging
 * writes nothing canonical: the draft is submitted, approved and published from the review inbox.
 */
export function SecurityCreateDraftPanel({
  initial,
  loadSchema = (assetClass) => getSecurityAssetClassDefinition(assetClass),
  propose = (input) => proposeSecurityCreation(input),
  onStaged,
  onCancel
}: SecurityCreateDraftPanelProps) {
  const [form, setForm] = useState<CreateDraftForm>(() => initial ?? emptyCreateDraftForm());
  const [schema, setSchema] = useState<SecurityAssetClassDefinition | null>(null);
  const [schemaError, setSchemaError] = useState<string | null>(null);
  const [step, setStep] = useState<Step>("edit");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [staged, setStaged] = useState<SecurityMasterEditResult | null>(null);

  useEffect(() => {
    let cancelled = false;
    setSchema(null);
    setSchemaError(null);
    loadSchema(form.assetClass)
      .then((definition) => { if (!cancelled) setSchema(definition); })
      .catch((loadError) => {
        if (!cancelled) setSchemaError(describeApiError(loadError, "The asset-class schema is unavailable.").summary);
      });
    return () => { cancelled = true; };
  }, [form.assetClass, loadSchema]);

  const groups = useMemo(() => buildSchemaFieldGroups(schema), [schema]);
  const problems = useMemo(() => validateCreateDraftForm(form, schema), [form, schema]);
  const summary = useMemo(
    () => buildEconomicSummary(form.assetClass, { currency: form.currency }, buildAssetTerms(form, schema)),
    [form, schema]
  );

  const update = (patch: Partial<CreateDraftForm>) => setForm((current) => ({ ...current, ...patch }));
  const setTerm = (key: string, value: string) => setForm((current) => ({ ...current, terms: { ...current.terms, [key]: value } }));
  const setIdentifier = (index: number, patch: Partial<{ kind: string; value: string }>) =>
    setForm((current) => ({
      ...current,
      identifiers: current.identifiers.map((identifier, i) => (i === index ? { ...identifier, ...patch } : identifier))
    }));

  async function stage() {
    setBusy(true);
    setError(null);
    try {
      const result = await propose(buildCreateDraftRequest(form, schema));
      setStaged(result);
      setStep("staged");
      onStaged?.(result);
    } catch (stageError) {
      setError(describeApiError(stageError, "The creation draft could not be staged.").summary);
    } finally {
      setBusy(false);
    }
  }

  if (step === "staged" && staged) {
    return (
      <section className="space-y-2 rounded-md border p-3 text-sm" aria-label="Creation draft staged">
        <div className="flex items-center gap-2">
          <Badge variant="success">Draft staged</Badge>
          <span className="font-semibold">{form.displayName}</span>
        </div>
        <p>
          Draft revision <span className="font-mono">{staged.revisionId}</span> stages security{" "}
          <span className="font-mono">{staged.securityId}</span>. Submit it for independent review from the review
          inbox; nothing is created until it is approved and published.
        </p>
        {onCancel ? (
          <Button type="button" size="sm" variant="ghost" onClick={onCancel}>Close</Button>
        ) : null}
      </section>
    );
  }

  const blocking = Object.keys(problems).length > 0;

  return (
    <section className="space-y-3 rounded-md border p-3" aria-label="New security creation draft">
      <div className="flex items-center gap-2 text-sm font-semibold">
        <FilePlus2 className="h-4 w-4" aria-hidden />
        New security (governed creation draft)
      </div>

      {step === "edit" ? (
        <fieldset className="grid gap-3 sm:grid-cols-2" disabled={busy}>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Asset class</span>
            <Select className="h-9 w-full text-sm" aria-label="Asset class" value={form.assetClass}
              onChange={(e) => update({ assetClass: e.target.value, terms: {} })}>
              {[...new Set([form.assetClass, ...CREATE_DRAFT_ASSET_CLASSES])].map((assetClass) => (
                <option key={assetClass} value={assetClass}>{assetClass}</option>
              ))}
            </Select>
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Display name</span>
            <Input aria-label="Display name" value={form.displayName} onChange={(e) => update({ displayName: e.target.value })} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Currency</span>
            <Input aria-label="Currency" value={form.currency} onChange={(e) => update({ currency: e.target.value.toUpperCase() })} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Effective from</span>
            <Input type="date" aria-label="Effective from" value={form.effectiveFrom} onChange={(e) => update({ effectiveFrom: e.target.value })} />
          </label>
          {form.identifiers.map((identifier, index) => (
            <div key={index} className="grid grid-cols-[8rem_1fr] gap-2 sm:col-span-2">
              <Input aria-label={index === 0 ? "Primary identifier kind" : `Identifier ${index + 1} kind`} value={identifier.kind}
                onChange={(e) => setIdentifier(index, { kind: e.target.value })} />
              <Input aria-label={index === 0 ? "Primary identifier value" : `Identifier ${index + 1} value`} value={identifier.value}
                onChange={(e) => setIdentifier(index, { value: e.target.value })} />
            </div>
          ))}
          <div className="sm:col-span-2">
            <Button type="button" size="sm" variant="ghost"
              onClick={() => update({ identifiers: [...form.identifiers, { kind: "Isin", value: "" }] })}>
              Add identifier
            </Button>
          </div>
          {schemaError ? <p className="text-sm text-destructive sm:col-span-2" role="alert">{schemaError}</p> : null}
          {groups.map((group) => (
            <div key={group.group} className="grid gap-3 sm:col-span-2 sm:grid-cols-2">
              <h4 className="text-xs font-semibold uppercase text-muted-foreground sm:col-span-2">{group.group}</h4>
              {group.fields.map((field) => {
                const editor = buildSchemaValueEditor(field);
                const value = form.terms[field.key] ?? "";
                const problem = problems[`term:${field.key}`];
                return (
                  <label key={field.key} className="space-y-1 text-sm">
                    <span className="text-muted-foreground">{field.label}{field.required ? " (required)" : ""}</span>
                    {editor.input === "select" ? (
                      <Select className="h-9 w-full text-sm" aria-label={field.label} value={value}
                        onChange={(e) => setTerm(field.key, e.target.value)}>
                        <option value="">—</option>
                        {editor.choices.map((choice) => <option key={choice} value={choice}>{choice}</option>)}
                      </Select>
                    ) : (
                      <Input aria-label={field.label} type={editor.input} step={editor.step} value={value}
                        onChange={(e) => setTerm(field.key, e.target.value)} />
                    )}
                    {problem && value.trim() !== "" ? <span className="text-xs text-destructive">{problem}</span> : null}
                  </label>
                );
              })}
            </div>
          ))}
          <label className="space-y-1 text-sm sm:col-span-2">
            <span className="text-muted-foreground">Justification</span>
            <Input aria-label="Justification" value={form.justification} onChange={(e) => update({ justification: e.target.value })} />
          </label>
          <label className="space-y-1 text-sm sm:col-span-2">
            <span className="text-muted-foreground">Evidence reference (optional)</span>
            <Input aria-label="Evidence reference" value={form.evidenceReference} onChange={(e) => update({ evidenceReference: e.target.value })} />
          </label>
        </fieldset>
      ) : (
        <div className="space-y-2 text-sm" aria-label="Review the new security">
          <p className="font-medium" data-testid="economic-summary">{summary.sentence}</p>
          {summary.warnings.length > 0 ? (
            <ul className="space-y-1" aria-label="Summary warnings">
              {summary.warnings.map((warning) => (
                <li key={warning} className="text-xs"><Badge variant="warning">Check</Badge> {warning}</li>
              ))}
            </ul>
          ) : null}
          <p className="text-xs text-muted-foreground">
            {form.identifiers.filter((i) => i.value.trim()).map((i, index) => `${i.kind} ${i.value}${index === 0 ? " (primary)" : ""}`).join(" · ")}
            {" · "}effective {form.effectiveFrom}
          </p>
          <p className="text-xs text-muted-foreground">
            The server validates these terms as a create would before staging. An independent reviewer approves the draft
            when the governance profile requires it; you cannot approve your own creation.
          </p>
        </div>
      )}

      {error ? <p className="text-sm text-destructive" role="alert">{error}</p> : null}
      {step === "edit" && blocking ? (
        <ul className="space-y-0.5 text-xs text-muted-foreground" aria-label="Before review">
          {Object.entries(problems).filter(([key]) => !key.startsWith("term:") || (form.terms[key.slice(5)] ?? "") === "")
            .map(([key, problem]) => <li key={key}>{problem}</li>)}
        </ul>
      ) : null}

      <div className="flex flex-wrap gap-2">
        {step === "edit" ? (
          <Button type="button" size="sm" onClick={() => setStep("review")} disabled={blocking || busy}>Review</Button>
        ) : (
          <>
            <Button type="button" size="sm" onClick={() => void stage()} disabled={busy}>
              {busy ? "Staging…" : "Stage creation draft"}
            </Button>
            <Button type="button" size="sm" variant="outline" onClick={() => setStep("edit")} disabled={busy}>Edit</Button>
          </>
        )}
        {onCancel ? <Button type="button" size="sm" variant="ghost" onClick={onCancel} disabled={busy}>Cancel</Button> : null}
      </div>
    </section>
  );
}
