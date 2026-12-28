import { useCallback, useEffect, useMemo, useState } from "react";
import { AlertTriangle, Info, RefreshCw, Save } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { cn } from "@/lib/utils";
import {
  approveSecurityMasterRevision as defaultApprove,
  classifyWorkbenchWriteError,
  getSecurityCorrectionWindow as defaultGetWindow,
  proposeHistoricalIdentifierWindow as defaultProposeHistoricalWindow,
  publishSecurityMasterRevision as defaultPublish,
  resolveSourceConflict as defaultResolveConflict,
  submitSecurityMasterRevision as defaultSubmit,
  updateSecurityField as defaultUpdateField,
  type SecurityCorrectionWindow,
  type SecurityMasterEditResult,
  type SecurityMasterPublishResult,
  type SecurityMasterRevisionState
} from "@/lib/api/security-master-workbench.api";
import {
  buildConflictRows,
  classifyConflictResolution,
  buildPassportActions,
  buildPassportStateBadge,
  buildTrustPosture,
  buildWorkbenchErrorBanner,
  validateConflictOverride,
  type PassportBannerViewModel,
  type PassportConflictInput,
  type PassportLifecycleAction,
  type PassportSeverityTone,
  type PassportStateTone
} from "./security-passport-editor.view-model";
import {
  getSecurityAssetClassDefinition as defaultGetAssetClassDefinition,
  type SecurityAssetClassDefinition
} from "@/lib/api/security-master-schema.api";
import {
  buildSchemaFieldGroups,
  buildSchemaValueEditor,
  validateSchemaFieldValue
} from "./security-passport-schema-fields.view-model";
import { Select } from "@/components/ui/select";
import { HistoricalWindowSection } from "./security-passport-historical-window";
import {
  buildHistoricalWindowInput,
  type HistoricalWindowDraft
} from "./security-passport-historical-window.view-model";

import { createSecurityImpactPreview } from "@/lib/api/security-impact-preview.api";
import { SecurityPublishedImpacts } from "./security-published-impacts";
import { SecurityCorrectionWindowNotice } from "./security-correction-window";
import { SecurityImpactPreview } from "./security-impact-preview";

/** Injectable workbench client so the editor can be unit-tested without the network. */
export interface SecurityPassportWorkbenchService {
  updateField: typeof defaultUpdateField;
  resolveConflict: typeof defaultResolveConflict;
  submit: typeof defaultSubmit;
  approve: typeof defaultApprove;
  publish: typeof defaultPublish;
  /** Reads how long the working correction would govern, before approval and publication. */
  getWindow: typeof defaultGetWindow;
  /** Stages a governed historical identifier window as a Draft revision. */
  proposeHistoricalWindow: typeof defaultProposeHistoricalWindow;
  /** Loads the asset-class schema the term picker is built from. */
  getAssetClassDefinition: typeof defaultGetAssetClassDefinition;
}

export interface PassportApprovalContext {
  workflowId: string;
  expectedWorkflowVersion: number;
  reviewer: string;
}

export interface SecurityPassportEditorProps {
  securityId: string;
  symbol: string;
  assetClass?: string | null;
  /** The loaded passport version, captured as the optimistic-concurrency token. */
  version: number;
  trustPosture?: string | null;
  fundProfileId?: string | null;
  /** Unresolved source conflicts for this passport, rendered in the Source conflicts section. */
  conflicts?: PassportConflictInput[];
  service?: Partial<SecurityPassportWorkbenchService>;
  /** Invoked when the operator chooses to reload after a stale-version conflict. */
  onReloadRequested?: (toVersion: number | null) => void;
  /** Term to preselect, for example the coupon field a "missing coupon" finding opened the editor for. */
  initialFieldPath?: string | null;
}

const SEVERITY_VARIANT: Record<PassportSeverityTone, "danger" | "warning" | "outline"> = {
  high: "danger",
  medium: "warning",
  low: "outline",
  none: "outline"
};

interface OverrideDraft {
  chosenWinnerSource: string;
  reason: string;
  acknowledgeDeviation: boolean;
}

interface WorkingRevision {
  revisionId: string;
  state: SecurityMasterRevisionState;
  version: number;
  fundProfileId: string;
}

const STATE_BADGE_VARIANT: Record<PassportStateTone, "default" | "outline" | "success" | "warning" | "danger"> = {
  draft: "outline",
  submitted: "warning",
  approved: "default",
  published: "success",
  rejected: "danger"
};

const BANNER_CLASS: Record<PassportBannerViewModel["tone"], string> = {
  error: "border-danger text-danger",
  warning: "border-warning text-warning",
  info: "border-border text-foreground"
};

export function SecurityPassportEditor({
  securityId,
  symbol,
  assetClass,
  version,
  trustPosture,
  fundProfileId,
  conflicts = [],
  service,
  onReloadRequested,
  initialFieldPath
}: SecurityPassportEditorProps) {
  // Depend on the individual methods rather than the `service` object so an inline `service={{…}}`
  // literal (a fresh reference each render) does not invalidate every dependent useCallback.
  const client = useMemo<SecurityPassportWorkbenchService>(
    () => ({
      updateField: service?.updateField ?? defaultUpdateField,
      resolveConflict: service?.resolveConflict ?? defaultResolveConflict,
      submit: service?.submit ?? defaultSubmit,
      approve: service?.approve ?? defaultApprove,
      publish: service?.publish ?? defaultPublish,
      getWindow: service?.getWindow ?? defaultGetWindow,
      proposeHistoricalWindow: service?.proposeHistoricalWindow ?? defaultProposeHistoricalWindow,
      getAssetClassDefinition: service?.getAssetClassDefinition ?? defaultGetAssetClassDefinition
    }),
    [
      service?.updateField,
      service?.resolveConflict,
      service?.submit,
      service?.approve,
      service?.publish,
      service?.getWindow,
      service?.proposeHistoricalWindow,
      service?.getAssetClassDefinition
    ]
  );

  const [revision, setRevision] = useState<WorkingRevision | null>(null);
  const [selectedFundProfileId, setSelectedFundProfileId] = useState(fundProfileId?.trim() ?? "");
  const [impactReceiptId, setImpactReceiptId] = useState<string | null>(null);
  const [inspectedReceiptId, setInspectedReceiptId] = useState<string | null>(null);
  const [impactDate, setImpactDate] = useState(() => new Date().toISOString().slice(0, 10));
  const [readingImpact, setReadingImpact] = useState(false);
  const impactAsOf = `${impactDate}T00:00:00Z`;
  useEffect(() => setImpactReceiptId(null), [revision?.revisionId]);
  useEffect(() => setInspectedReceiptId(null), [impactReceiptId]);
  useEffect(() => {
    if (!revision) setSelectedFundProfileId(fundProfileId?.trim() ?? "");
  }, [fundProfileId, revision, securityId]);

  const [correction, setCorrection] = useState<SecurityCorrectionWindow | null>(null);
  const [windowSeen, setWindowSeen] = useState(false);
  const reviewedRevisionId = revision?.state === "Submitted" || revision?.state === "Approved" ? revision.revisionId : null;
  useEffect(() => {
    setCorrection(null);
    setWindowSeen(false);
    if (!reviewedRevisionId) return;
    const controller = new AbortController();
    // A failed read does not block here: the server refuses an unacknowledged end date and names it.
    Promise.resolve()
      .then(() => client.getWindow(securityId, reviewedRevisionId, controller.signal))
      .then((value) => { if (!controller.signal.aborted) setCorrection(value); })
      .catch(() => undefined);
    return () => controller.abort();
  }, [client, securityId, reviewedRevisionId, revision?.state]);
  const windowUnseen = Boolean(correction?.governsUntil) && !windowSeen;
  const acknowledgedEnd = windowSeen ? (correction?.governsUntil ?? null) : null;

  const [isBusy, setBusy] = useState(false);
  const [banner, setBanner] = useState<PassportBannerViewModel | null>(null);
  const [liveVersion, setLiveVersion] = useState(version);
  const [resolvedConflictIds, setResolvedConflictIds] = useState<readonly string[]>([]);
  const [pendingDraftByConflict, setPendingDraftByConflict] = useState<Readonly<Record<string, string>>>({});
  const [overrideConflictId, setOverrideConflictId] = useState<string | null>(null);
  const [overrideDraft, setOverrideDraft] = useState<OverrideDraft>({
    chosenWinnerSource: "",
    reason: "",
    acknowledgeDeviation: false
  });

  const [fieldPath, setFieldPath] = useState(initialFieldPath?.trim() ?? "");
  const [newValue, setNewValue] = useState("");
  const [effectiveFrom, setEffectiveFrom] = useState("");
  const [justification, setJustification] = useState("");
  const [schema, setSchema] = useState<SecurityAssetClassDefinition | null>(null);

  // The term picker is built from the asset-class registry. Without a class, or if the schema
  // cannot be loaded, the free-text field path remains available.
  useEffect(() => {
    if (!assetClass) {
      setSchema(null);
      return;
    }

    const controller = new AbortController();
    Promise.resolve()
      .then(() => client.getAssetClassDefinition(assetClass, controller.signal))
      .then((definition) => {
        if (!controller.signal.aborted) setSchema(definition);
      })
      .catch(() => {
        if (!controller.signal.aborted) setSchema(null);
      });
    return () => controller.abort();
  }, [assetClass, client]);

  const schemaGroups = useMemo(() => buildSchemaFieldGroups(schema), [schema]);
  const selectedSchemaField = useMemo(
    () => schemaGroups.flatMap((group) => group.fields).find((field) => field.fieldPath === fieldPath.trim()) ?? null,
    [schemaGroups, fieldPath]
  );
  const valueEditor = buildSchemaValueEditor(selectedSchemaField);
  const valueError = validateSchemaFieldValue(selectedSchemaField, newValue);

  const [approval, setApproval] = useState<PassportApprovalContext>({
    workflowId: "",
    expectedWorkflowVersion: 0,
    reviewer: ""
  });

  // Switching the active passport (or its loaded version) must not leak a draft, banner, or resolved
  // conflicts from the previously-viewed security.
  useEffect(() => {
    setRevision(null);
    setLiveVersion(version);
    setBanner(null);
    setResolvedConflictIds([]);
    setPendingDraftByConflict({});
    setOverrideConflictId(null);
    // A finding link may name the term to fix; every other passport opens with no term selected.
    setFieldPath(initialFieldPath?.trim() ?? "");
    setNewValue("");
    setEffectiveFrom("");
    setJustification("");
    setApproval({ workflowId: "", expectedWorkflowVersion: 0, reviewer: "" });
  }, [securityId, version, initialFieldPath]);

  const draftFundProfileId = revision?.fundProfileId ?? selectedFundProfileId.trim();
  const hasPendingEdit = draftFundProfileId.length > 0 && fieldPath.trim().length > 0 && justification.trim().length > 0 && valueError === null;
  const stateBadge = buildPassportStateBadge(revision?.state ?? null);
  const trust = buildTrustPosture(trustPosture);
  const expectedVersion = revision?.version ?? liveVersion;

  const actions = useMemo(
    () => buildPassportActions({ state: revision?.state ?? null, hasPendingEdit, isBusy }),
    [revision?.state, hasPendingEdit, isBusy]
  );

  const conflictRows = useMemo(
    () =>
      buildConflictRows(
        conflicts.map((c) => ({
          ...c,
          isResolved: c.isResolved || resolvedConflictIds.includes(c.conflictId),
          pendingRevisionId: c.pendingRevisionId ?? pendingDraftByConflict[c.conflictId] ?? null
        })),
        { isBusy }
      ),
    [conflicts, resolvedConflictIds, pendingDraftByConflict, isBusy]
  );

  const run = useCallback(
    async (work: () => Promise<void>) => {
      setBusy(true);
      setBanner(null);
      try {
        await work();
      } catch (error) {
        setBanner(buildWorkbenchErrorBanner(classifyWorkbenchWriteError(error)));
      } finally {
        setBusy(false);
      }
    },
    []
  );

  const applyEditResult = useCallback((result: SecurityMasterEditResult) => {
    setRevision({ revisionId: result.revisionId, state: result.state, version: result.newVersion, fundProfileId: draftFundProfileId });
  }, [draftFundProfileId]);

  const handleSaveDraft = useCallback(() => {
    if (!draftFundProfileId) return;
    void run(async () => {
      const result = await client.updateField(securityId, {
        expectedVersion,
        fieldPath: fieldPath.trim(),
        newValue: newValue.length > 0 ? newValue : null,
        // <input type="date"> yields a date-only YYYY-MM-DD; pin it to UTC midnight so the server's
        // DateTimeOffset parse is unambiguous and never shifts a day across the operator's timezone.
        effectiveFrom: effectiveFrom.length > 0 ? `${effectiveFrom}T00:00:00Z` : new Date().toISOString(),
        justification: justification.trim(),
        fundProfileId: draftFundProfileId
      });
      applyEditResult(result);
    });
  }, [run, client, securityId, expectedVersion, fieldPath, newValue, effectiveFrom, justification, draftFundProfileId, applyEditResult]);

  const handleSubmit = useCallback(() => {
    if (!revision || !revision.fundProfileId) return;
    void run(async () => {
      const result = await client.submit(securityId, {
        revisionId: revision.revisionId,
        workflowId: approval.workflowId.trim(),
        expectedWorkflowVersion: approval.expectedWorkflowVersion,
        reviewer: approval.reviewer.trim(),
        reportPackId: `security-master-revision:${revision.revisionId}`,
        fundProfileId: revision.fundProfileId
      });
      if (result.state !== "Submitted" || result.revisionId !== revision.revisionId || !result.workflowId) {
        throw new Error("The approval workflow could not be verified. Refresh the revision inbox before continuing.");
      }
      const workflowId = result.workflowId;
      setApproval(current => ({ ...current, workflowId, expectedWorkflowVersion: result.newVersion }));
      applyEditResult(result);
    });
  }, [run, client, securityId, revision, approval, applyEditResult]);

  const handleApprove = useCallback(() => {
    if (!revision || !impactReceiptId || inspectedReceiptId !== impactReceiptId) return;
    void run(async () => {
      const result = await client.approve(securityId, {
        revisionId: revision.revisionId,
        workflowId: approval.workflowId.trim(),
        expectedWorkflowVersion: approval.expectedWorkflowVersion,
        rationale: justification.trim() || "Approved via passport workbench.",
        reportPackId: `security-master-revision:${revision.revisionId}`,
        ...(impactReceiptId ? { impactReceiptId } : {}),
        ...(acknowledgedEnd ? { acknowledgedGovernsUntil: acknowledgedEnd } : {})
      });
      applyEditResult(result);
    });
  }, [run, client, securityId, revision, approval, justification, applyEditResult, impactReceiptId, inspectedReceiptId, acknowledgedEnd]);

  const handlePublish = useCallback(() => {
    if (!revision || !impactReceiptId || inspectedReceiptId !== impactReceiptId) return;
    void run(async () => {
      const result: SecurityMasterPublishResult = await client.publish(securityId, {
        revisionId: revision.revisionId,
        ...(impactReceiptId ? { impactReceiptId } : {}),
        ...(acknowledgedEnd ? { acknowledgedGovernsUntil: acknowledgedEnd } : {})
      });
      setRevision({ revisionId: result.revisionId, state: "Published", version: result.newVersion, fundProfileId: revision.fundProfileId });
    });
  }, [run, client, securityId, revision, impactReceiptId, inspectedReceiptId, acknowledgedEnd]);

  const handleProposeHistoricalWindow = useCallback(
    async (draft: HistoricalWindowDraft): Promise<boolean> => {
      let created = false;
      await run(async () => {
        const result = await client.proposeHistoricalWindow(
          securityId,
          buildHistoricalWindowInput(draft, expectedVersion, draftFundProfileId || null)
        );
        applyEditResult(result);
        setBanner({
          tone: "info",
          title: "Historical window staged",
          message: "Submit the draft for approval and name an independent reviewer; it is applied when published."
        });
        created = true;
      });
      return created;
    },
    [run, client, securityId, expectedVersion, draftFundProfileId, applyEditResult]
  );

  // The editor tracks one working revision, so a new proposal waits until the current one is
  // published or discarded rather than silently replacing it.
  const revisionInProgress =
    revision?.state === "Draft" || revision?.state === "Submitted" || revision?.state === "Approved";
  const historicalWindowUnavailableReason = revisionInProgress
    ? "Publish or discard the current revision before proposing a historical window."
    : null;

  const resolveConflict = useCallback(
    (conflictId: string, chosenWinnerSource: string, reason: string, acknowledgeDeviation: boolean) => {
      void run(async () => {
        const result = await client.resolveConflict(securityId, {
          conflictId,
          expectedVersion,
          chosenWinnerSource,
          reason,
          ...(draftFundProfileId ? { fundProfileId: draftFundProfileId } : {}),
          acknowledgePolicyDeviation: acknowledgeDeviation
        });
        const outcome = classifyConflictResolution(result);
        setLiveVersion(outcome.newVersion);
        setOverrideConflictId(null);
        if (outcome.kind === "draft-staged") {
          // The conflict stays open; the staged draft goes through the ordinary submit/approve/publish path.
          setRevision({ revisionId: outcome.pendingRevisionId, state: "Draft", version: outcome.newVersion, fundProfileId: draftFundProfileId });
          setPendingDraftByConflict((drafts) => ({ ...drafts, [conflictId]: outcome.pendingRevisionId }));
          setBanner(outcome.banner);
          return;
        }
        setResolvedConflictIds((ids) => (ids.includes(conflictId) ? ids : [...ids, conflictId]));
      });
    },
    [run, client, securityId, expectedVersion, draftFundProfileId]
  );

  const handleAcceptConflict = useCallback(
    (conflict: PassportConflictInput) => {
      resolveConflict(conflict.conflictId, conflict.policyWinnerSource, "Accepted the recommended policy winner.", false);
    },
    [resolveConflict]
  );

  const openOverride = useCallback((conflict: PassportConflictInput) => {
    setOverrideConflictId(conflict.conflictId);
    setOverrideDraft({ chosenWinnerSource: conflict.challengerSource, reason: "", acknowledgeDeviation: false });
  }, []);

  const actionHandlers: Record<PassportLifecycleAction, () => void> = {
    "save-draft": handleSaveDraft,
    submit: handleSubmit,
    approve: handleApprove,
    publish: handlePublish
  };

  return (
    <Card data-testid="security-passport-editor">
      <CardHeader>
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle className="mr-2">{symbol}</CardTitle>
          {assetClass ? <Badge variant="outline">{assetClass}</Badge> : null}
          <Badge variant={trust.tone === "blocked" ? "danger" : trust.tone === "trusted" ? "success" : "warning"} dot>
            {trust.label}
          </Badge>
          <Badge variant={STATE_BADGE_VARIANT[stateBadge.tone]}>{stateBadge.label}</Badge>
          <Badge variant="outline">v{expectedVersion}</Badge>
        </div>
        <CardDescription>Passport changes are staged as a draft and published through the approval gate.</CardDescription>
      </CardHeader>

      <CardContent className="space-y-4">
        <SecurityPublishedImpacts key={`${securityId}:${revision?.state === "Published" ? revision.revisionId : ""}`} securityId={securityId} />
        {banner ? (
          <div
            role={banner.tone === "info" ? "status" : "alert"}
            className={cn("flex items-start gap-2 rounded-md border px-3 py-2 text-sm", BANNER_CLASS[banner.tone])}
          >
            {banner.tone === "info" ? (
              <Info className="mt-0.5 h-4 w-4 shrink-0" aria-hidden />
            ) : (
              <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0" aria-hidden />
            )}
            <div className="space-y-1">
              <p className="font-medium">{banner.title}</p>
              <p>{banner.message}</p>
              {banner.reloadToVersion !== undefined ? (
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  onClick={() => onReloadRequested?.(banner.reloadToVersion ?? null)}
                >
                  <RefreshCw className="mr-1 h-3.5 w-3.5" aria-hidden /> Reload passport
                </Button>
              ) : null}
            </div>
          </div>
        ) : null}

        <fieldset className="grid gap-3 sm:grid-cols-2" disabled={isBusy}>
          <label className="space-y-1 text-sm sm:col-span-2">
            <span className="text-muted-foreground">Fund profile id (required)</span>
            <Input aria-label="Fund profile id (required)" value={draftFundProfileId} onChange={(event) => setSelectedFundProfileId(event.target.value)}
              disabled={revision !== null} placeholder="Fund profile for the governed impact review" />
            <span className="block text-xs text-muted-foreground">{revision
              ? "This draft's fund scope is frozen. Start a fresh draft to choose another fund."
              : "Choose the fund profile whose ledger books will be reviewed. Tenant and company ownership is checked by the server."}</span>
          </label>
          {schemaGroups.length > 0 ? (
            <label className="space-y-1 text-sm sm:col-span-2">
              <span className="text-muted-foreground">{schema?.assetClass} term</span>
              <Select
                className="h-9 w-full text-sm"
                aria-label="Asset-class term"
                value={selectedSchemaField?.fieldPath ?? ""}
                onChange={(e) => {
                  setFieldPath(e.target.value);
                  setNewValue("");
                }}
              >
                <option value="">Choose a term…</option>
                {schemaGroups.map((group) => (
                  <optgroup key={group.group} label={group.group}>
                    {group.fields.map((field) => (
                      <option key={field.fieldPath} value={field.fieldPath}>
                        {field.label}
                        {field.required ? " *" : ""}
                      </option>
                    ))}
                  </optgroup>
                ))}
              </Select>
            </label>
          ) : null}
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Field path</span>
            <Input value={fieldPath} onChange={(e) => setFieldPath(e.target.value)} placeholder="EconomicDefinition.Coupon" />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">New value</span>
            {valueEditor.input === "select" ? (
              <Select
                className="h-9 w-full text-sm"
                aria-label="New value"
                value={newValue}
                onChange={(e) => setNewValue(e.target.value)}
              >
                <option value="">—</option>
                {valueEditor.choices.map((choice) => (
                  <option key={choice} value={choice}>
                    {choice}
                  </option>
                ))}
              </Select>
            ) : (
              <Input
                type={valueEditor.input}
                step={valueEditor.step}
                value={newValue}
                onChange={(e) => setNewValue(e.target.value)}
                placeholder={valueEditor.input === "date" ? undefined : "5.125"}
                aria-invalid={valueError ? true : undefined}
              />
            )}
            {valueError ? <span className="text-xs text-danger">{valueError}</span> : null}
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Effective from</span>
            <Input type="date" value={effectiveFrom} onChange={(e) => setEffectiveFrom(e.target.value)} />
          </label>
          <label className="space-y-1 text-sm">
            <span className="text-muted-foreground">Justification (required)</span>
            <Input
              value={justification}
              onChange={(e) => setJustification(e.target.value)}
              placeholder="Vendor confirmation #…"
            />
          </label>
        </fieldset>

        <HistoricalWindowSection
          key={`${securityId}:${version}`}
          isBusy={isBusy}
          unavailableReason={historicalWindowUnavailableReason}
          onPropose={handleProposeHistoricalWindow}
        />

        {(revision?.state ?? null) === "Draft" || (revision?.state ?? null) === "Submitted" ? (
          <fieldset className="grid gap-3 sm:grid-cols-2" disabled={isBusy}>
            <label className="space-y-1 text-sm">
              <span className="text-muted-foreground">{revision?.state === "Draft" ? "Accounting workflow id" : "Approval workflow id"}</span>
              <Input
                readOnly={revision?.state === "Submitted"}
                value={approval.workflowId}
                onChange={(e) => setApproval((a) => ({ ...a, workflowId: e.target.value }))}
              />
            </label>
            <label className="space-y-1 text-sm">
              <span className="text-muted-foreground">Expected workflow version</span>
              <Input
                type="number"
                value={approval.expectedWorkflowVersion || ""}
                onChange={(e) => setApproval((a) => ({ ...a, expectedWorkflowVersion: Number.parseInt(e.target.value, 10) || 0 }))}
              />
            </label>
            <label className="space-y-1 text-sm">
              <span className="text-muted-foreground">Independent reviewer</span>
              <Input
                value={approval.reviewer}
                onChange={(e) => setApproval((a) => ({ ...a, reviewer: e.target.value }))}
              />
            </label>
            <p className="text-muted-foreground text-sm">{revision?.state === "Draft"
              ? "Use the close for the affected book and period. Its status stays unchanged."
              : "The assigned reviewer can open this revision from the review inbox."}</p>
          </fieldset>
        ) : null}

        {revision && revision.state !== "Published" ? <section aria-label="Edit impact preview" className="space-y-2">
          <label>Impact economic date (UTC)<Input type="date" value={impactDate} disabled={isBusy || readingImpact || revision.state === "Approved"}
            onChange={event => {
              setImpactReceiptId(null);
              setInspectedReceiptId(null);
              setImpactDate(event.target.value);
            }} /></label>
          <Button type="button" variant="outline" disabled={isBusy || !impactDate || revision.state === "Approved"} onClick={() => {
            void run(async () => {
              setImpactReceiptId(null);
              setInspectedReceiptId(null);
              const receipt = await createSecurityImpactPreview(securityId, revision.revisionId, impactAsOf, revision.fundProfileId);
              setImpactReceiptId(receipt.contentSha256);
            });
          }}>Refresh impact preview</Button>
          {revision.state === "Approved" ? <Button type="button" variant="outline" onClick={() => {
            setRevision(null); setApproval({ workflowId: "", expectedWorkflowVersion: 0, reviewer: "" });
            onReloadRequested?.(null);
          }}>Start a fresh governed draft</Button> : null}
          {impactReceiptId ? <SecurityImpactPreview receiptId={impactReceiptId} expectedSecurityId={securityId} expectedRevisionId={revision.revisionId}
            expectedFundProfileId={revision.fundProfileId} expectedAsOf={impactAsOf} onReadingChange={setReadingImpact} onInspected={(receipt) => {
            if (receipt.contentSha256 === impactReceiptId && receipt.securityId.toLowerCase() === securityId.toLowerCase()
              && receipt.revisionId.toLowerCase() === revision.revisionId.toLowerCase() && receipt.fundProfileId === revision.fundProfileId)
              setInspectedReceiptId(receipt.contentSha256);
          }} /> : <p className="text-sm text-muted-foreground">Create retained impact evidence before review. Unsupported prior cash flows remain explicit.</p>}
        </section> : null}

        <SecurityCorrectionWindowNotice correction={correction} seen={windowSeen} onSeenChange={setWindowSeen} />

        {conflictRows.length > 0 ? (
          <section className="space-y-2" aria-label="Source conflicts">
            <h3 className="text-sm font-medium">Source conflicts</h3>
            <ul className="space-y-2">
              {conflictRows.map((row) => {
                const overrideOpen = overrideConflictId === row.conflictId;
                const validation = validateConflictOverride({
                  chosenWinnerSource: overrideDraft.chosenWinnerSource,
                  policyWinnerSource: row.policyWinnerSource,
                  reason: overrideDraft.reason,
                  acknowledgeDeviation: overrideDraft.acknowledgeDeviation
                });
                return (
                  <li key={row.conflictId} className="rounded-md border px-3 py-2 text-sm">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-medium">{row.fieldLabel}</span>
                      {row.pendingDraftLabel ? <Badge variant="outline">{row.pendingDraftLabel}</Badge> : null}
                      {row.pendingRevisionId && revision?.revisionId !== row.pendingRevisionId ? (
                        <Button
                          type="button"
                          size="sm"
                          variant="outline"
                          disabled={isBusy}
                          onClick={() =>
                            setRevision({
                              revisionId: row.pendingRevisionId as string,
                              state: row.pendingRevisionState ?? "Draft",
                              version: expectedVersion,
                              fundProfileId: draftFundProfileId
                            })
                          }
                        >
                          Continue draft
                        </Button>
                      ) : null}
                      <Badge variant={SEVERITY_VARIANT[row.severityTone]}>{row.severityLabel}</Badge>
                      <span className="text-muted-foreground">
                        winner <code>{row.policyWinnerSource}</code> · challenger <code>{row.challengerSource}</code>
                      </span>
                      <div className="ml-auto flex gap-2">
                        <Button type="button" size="sm" variant="secondary" disabled={!row.canAct} onClick={() => handleAcceptConflict(row)}>
                          Accept
                        </Button>
                        <Button type="button" size="sm" variant="outline" disabled={!row.canAct} onClick={() => openOverride(row)}>
                          Override…
                        </Button>
                      </div>
                    </div>
                    {overrideOpen ? (
                      <div className="mt-2 space-y-2 border-t pt-2" aria-label={`Override ${row.fieldLabel}`}>
                        <label className="space-y-1 text-sm block">
                          <span className="text-muted-foreground">Winning source</span>
                          <Input
                            value={overrideDraft.chosenWinnerSource}
                            onChange={(e) => setOverrideDraft((d) => ({ ...d, chosenWinnerSource: e.target.value }))}
                          />
                        </label>
                        <label className="space-y-1 text-sm block">
                          <span className="text-muted-foreground">Reason (required)</span>
                          <Input
                            value={overrideDraft.reason}
                            onChange={(e) => setOverrideDraft((d) => ({ ...d, reason: e.target.value }))}
                          />
                        </label>
                        <label className="flex items-center gap-2 text-sm">
                          <input
                            type="checkbox"
                            checked={overrideDraft.acknowledgeDeviation}
                            onChange={(e) => setOverrideDraft((d) => ({ ...d, acknowledgeDeviation: e.target.checked }))}
                          />
                          <span>Acknowledge deviation from the policy winner</span>
                        </label>
                        <div className="flex items-center gap-2">
                          <Button
                            type="button"
                            size="sm"
                            disabled={!validation.valid || isBusy}
                            title={validation.reason ?? undefined}
                            onClick={() =>
                              resolveConflict(
                                row.conflictId,
                                overrideDraft.chosenWinnerSource.trim(),
                                overrideDraft.reason.trim(),
                                overrideDraft.acknowledgeDeviation
                              )
                            }
                          >
                            Resolve
                          </Button>
                          <Button type="button" size="sm" variant="ghost" onClick={() => setOverrideConflictId(null)}>
                            Cancel
                          </Button>
                          {!validation.valid ? <span className="text-xs text-muted-foreground">{validation.reason}</span> : null}
                        </div>
                      </div>
                    ) : null}
                  </li>
                );
              })}
            </ul>
          </section>
        ) : null}

        <div className="flex flex-wrap gap-2">
          {actions.map((action) => (
            <Button
              key={action.action}
              type="button"
              variant={action.action === "save-draft" ? "secondary" : "default"}
              disabled={!action.enabled || (action.action === "submit" && !draftFundProfileId)
                || ((action.action === "approve" || action.action === "publish") && (windowUnseen || !impactReceiptId || inspectedReceiptId !== impactReceiptId))}
              title={action.disabledReason ?? undefined}
              aria-label={action.disabledReason ? `${action.label} — ${action.disabledReason}` : action.label}
              onClick={actionHandlers[action.action]}
            >
              {action.action === "save-draft" ? <Save className="mr-1 h-4 w-4" aria-hidden /> : null}
              {action.label}
            </Button>
          ))}
        </div>
      </CardContent>
    </Card>
  );
}
