import { Fragment, useEffect, useMemo, useState } from "react";
import { FilePlus2 } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError } from "@/lib/api-errors";
import {
  getSecurityAssetClassDefinition,
  listSecurityAssetClassDefinitions,
  type SecurityAssetClassDefinition
} from "@/lib/api/security-master-schema.api";
import {
  proposeSecurityCreation,
  readSecurityCreationIssues,
  type ProposeSecurityCreationInput,
  type SecurityMasterEditResult
} from "@/lib/api/security-master-workbench.api";
import type { SecurityValidationIssue } from "@/types/security-master-trust";
import { buildEconomicSummary } from "./security-economic-summary";
import { buildSchemaFieldGroups, buildSchemaValueEditor } from "./security-passport-schema-fields.view-model";
import {
  buildAssetTerms,
  buildCreateDraftRequest,
  COUPON_RATE_UNITS,
  creatableAssetClasses,
  createDraftCurrency,
  emptyCreateDraftForm,
  markEdited,
  placeRefusal,
  usesCouponRateUnit,
  validateCreateDraftForm,
  type CreateDraftForm
} from "./security-create-draft.view-model";

export interface SecurityCreateDraftPanelProps {
  /** Prefilled form, for example from a "Master this" coverage draft. */
  initial?: CreateDraftForm;
  loadSchema?: (assetClass: string) => Promise<SecurityAssetClassDefinition>;
  /** The served registry the picker is built from. */
  loadClasses?: () => Promise<SecurityAssetClassDefinition[]>;
  propose?: (input: ProposeSecurityCreationInput) => Promise<SecurityMasterEditResult>;
  onStaged?: (result: SecurityMasterEditResult) => void;
  onCancel?: () => void;
}

// Stable loaders: an inline default would be a new function on every render and restart the schema read.
const defaultLoadClasses = () => listSecurityAssetClassDefinitions();
const defaultLoadSchema = (assetClass: string) => getSecurityAssetClassDefinition(assetClass);

type Step = "edit" | "review" | "staged";

/**
 * Stages a new security as a governed creation draft (Security Master review Priority 3). The term
 * fields come from the served asset-class schema; the review step shows a plain-language economic
 * summary so a unit or convention error is visible before an independent reviewer approves it. Staging
 * writes nothing canonical: the draft is submitted, approved and published from the review inbox.
 */
export function SecurityCreateDraftPanel({
  initial,
  loadSchema = defaultLoadSchema,
  loadClasses = defaultLoadClasses,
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
  const [issues, setIssues] = useState<SecurityValidationIssue[]>([]);
  const [definitions, setDefinitions] = useState<SecurityAssetClassDefinition[] | null>(null);
  const [classesError, setClassesError] = useState<string | null>(null);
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

  useEffect(() => {
    let cancelled = false;
    loadClasses()
      .then((loaded) => { if (!cancelled) setDefinitions(loaded); })
      .catch((loadError) => {
        if (!cancelled) setClassesError(describeApiError(loadError, "The other asset classes could not be listed.").summary);
      });
    return () => { cancelled = true; };
  }, [loadClasses]);

  const creatable = useMemo(() => (definitions ? creatableAssetClasses(definitions) : null), [definitions]);
  const groups = useMemo(() => buildSchemaFieldGroups(schema), [schema]);
  const problems = useMemo(() => {
    const found = validateCreateDraftForm(form, schema);
    if (creatable && !creatable.includes(form.assetClass)) {
      found.assetClass = `${form.assetClass} needs terms this form cannot enter. Choose another class or import the security.`;
    }
    return found;
  }, [creatable, form, schema]);
  const refusal = useMemo(() => placeRefusal(issues, schema), [issues, schema]);
  const summary = useMemo(
    () => buildEconomicSummary(form.assetClass, { currency: createDraftCurrency(form.currency) }, buildAssetTerms(form, schema)),
    [form, schema]
  );

  // An edit answers the server's reasons on that field and ends its "copied" mark.
  const edited = (field: string) => {
    setIssues((current) => {
      const answered = refusal.byField[field];
      return answered ? current.filter((issue) => !answered.includes(issue)) : current;
    });
    setForm((current) => markEdited(current, field));
  };
  const update = (patch: Partial<CreateDraftForm>) => {
    setForm((current) => ({ ...current, ...patch }));
    Object.keys(patch).forEach(edited);
  };
  const setTerm = (key: string, value: string) => {
    setForm((current) => ({ ...current, terms: { ...current.terms, [key]: value } }));
    edited(`term:${key}`);
  };
  const setIdentifier = (index: number, patch: Partial<{ kind: string; value: string }>) => {
    setForm((current) => ({
      ...current,
      identifiers: current.identifiers.map((identifier, i) => (i === index ? { ...identifier, ...patch } : identifier))
    }));
    edited("identifiers");
  };
  const copiedMark = (field: string) => (form.copied?.includes(field) ? <Badge variant="outline">Copied</Badge> : null);

  async function stage() {
    setBusy(true);
    setError(null);
    setIssues([]);
    try {
      const result = await propose(buildCreateDraftRequest(form, schema));
      setStaged(result);
      setStep("staged");
      onStaged?.(result);
    } catch (stageError) {
      const reasons = readSecurityCreationIssues(stageError);
      const placed = placeRefusal(reasons, schema);
      setIssues(reasons);
      if (Object.keys(placed.byField).length > 0) {
        setError("The server refused this draft. Fix the marked fields and review it again.");
        setStep("edit");
      } else {
        setError(describeApiError(stageError, "The creation draft could not be staged.").summary);
      }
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

      {form.startedFrom ? (
        <div className="space-y-1 text-sm text-muted-foreground" role="note" aria-label="Copied terms">
          <p>
            Terms copied from {form.startedFrom} are marked “Copied” until you change them. Check each one against this
            security&apos;s own documents.
          </p>
          {form.notCopied && form.notCopied.length > 0 ? <p>Not copied: {form.notCopied.join(", ")}.</p> : null}
        </div>
      ) : null}

      {step === "edit" ? (
        <fieldset className="grid gap-3 sm:grid-cols-2" disabled={busy}>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Asset class</span>
            <Select className="h-9 w-full text-sm" aria-label="Asset class" value={form.assetClass}
              onChange={(e) => update({ assetClass: e.target.value, terms: {}, couponRateUnit: undefined, copied: [], notCopied: [], startedFrom: undefined })}>
              {[...new Set([form.assetClass, ...(creatable ?? [])])].map((assetClass) => (
                <option key={assetClass} value={assetClass}>{assetClass}</option>
              ))}
            </Select>
            {classesError ? <span className="text-xs text-muted-foreground" role="status">{classesError}</span> : null}
            <FieldIssues issues={refusal.byField.assetClass} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Display name</span>
            <Input aria-label="Display name" value={form.displayName} onChange={(e) => update({ displayName: e.target.value })} />
            <FieldIssues issues={refusal.byField.displayName} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Currency {copiedMark("currency")}</span>
            {/* Case is kept while typing, because "GBp" is pence. Leaving the field shows the code that will be sent. */}
            <Input aria-label="Currency" value={form.currency} onChange={(e) => update({ currency: e.target.value })}
              onBlur={() => setForm((current) => ({ ...current, currency: createDraftCurrency(current.currency) }))} />
            <FieldIssues issues={refusal.byField.currency} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Effective from</span>
            <Input type="date" aria-label="Effective from" value={form.effectiveFrom} onChange={(e) => update({ effectiveFrom: e.target.value })} />
            <FieldIssues issues={refusal.byField.effectiveFrom} />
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
            <FieldIssues issues={refusal.byField.identifiers} />
          </div>
          {schemaError ? <p className="text-sm text-destructive sm:col-span-2" role="alert">{schemaError}</p> : null}
          {groups.map((group) => (
            <div key={group.group} className="grid gap-3 sm:col-span-2 sm:grid-cols-2">
              <h4 className="text-xs font-semibold uppercase text-muted-foreground sm:col-span-2">{group.group}</h4>
              {group.fields.map((field) => {
                const editor = buildSchemaValueEditor(field);
                const value = form.terms[field.key] ?? "";
                const problem = problems[`term:${field.key}`];
                const control = (
                  <label key={field.key} className="space-y-1 text-sm">
                    <span className="text-muted-foreground">{field.label}{field.required ? " (required)" : ""} {copiedMark(`term:${field.key}`)}</span>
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
                    <FieldIssues issues={refusal.byField[`term:${field.key}`]} />
                  </label>
                );
                if (field.key !== "couponRate" || !usesCouponRateUnit(schema)) return control;
                return (
                  <Fragment key={field.key}>
                    {control}
                    <label className="space-y-1 text-sm">
                      <span className="text-muted-foreground">Coupon rate unit {copiedMark("couponRateUnit")}</span>
                      <Select className="h-9 w-full text-sm" aria-label="Coupon rate unit" value={form.couponRateUnit ?? ""}
                        onChange={(e) => update({ couponRateUnit: e.target.value || undefined })}>
                        <option value="">Not stated</option>
                        {COUPON_RATE_UNITS.map((unit) => <option key={unit} value={unit}>{unit}</option>)}
                      </Select>
                      <FieldIssues issues={refusal.byField.couponRateUnit} />
                    </label>
                  </Fragment>
                );
              })}
            </div>
          ))}
          <label className="space-y-1 text-sm sm:col-span-2">
            <span className="text-muted-foreground">Justification</span>
            <Input aria-label="Justification" value={form.justification} onChange={(e) => update({ justification: e.target.value })} />
            <FieldIssues issues={refusal.byField.justification} />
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
      {refusal.general.length > 0 ? (
        <ul className="space-y-1 text-sm" aria-label="Reasons the draft was refused">
          {refusal.general.map((issue, index) => (
            <li key={`${issue.code}-${index}`}>{issue.message} {issue.suggestedAction}</li>
          ))}
        </ul>
      ) : null}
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

/** The server's reasons for refusing one field, with what to do about each. */
function FieldIssues({ issues }: { issues: SecurityValidationIssue[] | undefined }) {
  if (!issues || issues.length === 0) return null;
  return (
    <span className="block space-y-0.5 text-xs text-destructive">
      {issues.map((issue, index) => (
        <span key={`${issue.code}-${index}`} className="block">{issue.message} {issue.suggestedAction}</span>
      ))}
    </span>
  );
}
