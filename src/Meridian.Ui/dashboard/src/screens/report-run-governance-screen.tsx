import { WorkflowJumps } from "@/components/meridian/workflow-jumps";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState
} from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { ReviewFacts } from "@/components/meridian/review-facts";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { describeApiError } from "@/lib/api-errors";
import { redactReportingCredentialText, safeReportingHref } from "@/lib/reporting-link-safety";
import {
  approveGovernedReportingRestatement,
  approveGovernedReportingRun,
  getGovernedReportingRun,
  getGovernedReportingSeriesHistory,
  getSecureReportingAccessGrantHistory,
  getSecureReportingDeliveryHistory,
  getSecureReportingTransportCapabilities,
  issueSecureReportingAccessGrant,
  queueSecureReportingDelivery,
  releaseGovernedReportingRun,
  requestGovernedReportingRestatement,
  revokeSecureReportingAccessGrant,
  submitGovernedReportingRun,
  validateGovernedReportingRun
} from "@/lib/reporting-governance-api";
import { secureReportingArtifactDownloadPath } from "@/lib/reporting-governance-routes";
import { ApprovedReviewEvidencePanel, ReportReviewPanel } from "@/screens/report-review-panel";
import { ReportRunReleaseReview, type ReportRunReleaseResult } from "@/screens/report-run-release-review";
import { describeApprovedMateriality, type ReportRunReview } from "@/lib/report-run-review-api";
import { FinancialMovementPanel } from "@/screens/reporting-financial-movement";
import { FinancialImpactRegisterPanel } from "@/screens/reporting-financial-register";
import { FinancialTracePanel } from "@/screens/reporting-financial-trace";
import { EvidenceDisclosure } from "@/screens/reporting-financial-evidence";
import { ReportingIncomeComparisonPanel } from "@/screens/reporting-income-comparison";
import { ReportingRetainedAmountsPanel } from "@/screens/reporting-retained-amounts";
import { projectParameterEntries } from "@/screens/report-run-governance-parameters";
import {
  enforceClientPackageArtifactSelection, resolveClientPackageArtifactGate, type ClientPackageArtifactGate
} from "@/screens/report-run-governance-client-package";
import type {
  GovernedReportingRun,
  ReportingGovernanceRestatement,
  ReportingGovernanceSeriesHistory,
  SecureReportingAccessGrant,
  SecureReportingDelivery,
  SecureReportingDistributionCapabilityCatalog,
  SecureReportingIssuedAccessGrant
} from "@/types/reporting-governance";
import { formatDecimal, formatTimestamp as formatDisplayTimestamp, VALUE_STATE_LABELS } from "@/lib/format";

type ResourcePhase = "loading" | "ready" | "unavailable";

interface ResourceState<T> {
  phase: ResourcePhase;
  data: T;
  detail: string | null;
}

interface GovernanceLoadState {
  phase: "loading" | "ready" | "error";
  run: GovernedReportingRun | null;
  error: string | null;
  series: ResourceState<ReportingGovernanceSeriesHistory | null>;
  deliveries: ResourceState<SecureReportingDelivery[]>;
  grants: ResourceState<SecureReportingAccessGrant[]>;
  transports: ResourceState<SecureReportingDistributionCapabilityCatalog>;
}

type MutationState =
  | { phase: "idle"; label: null; message: null }
  | { phase: "running"; label: string; message: string }
  | { phase: "success" | "error"; label: string; message: string };

type GovernedActionSubject = Pick<
  GovernedReportingRun | ReportingGovernanceRestatement,
  "version" | "actionAvailability"
>;

interface ActionDecision {
  allowed: boolean;
  reason: string;
}

const lifecycleSteps = ["Draft", "Validated", "InReview", "Approved", "Released"] as const;
const emptyMutation: MutationState = { phase: "idle", label: null, message: null };
const unavailableDistributionCapabilities: SecureReportingDistributionCapabilityCatalog = {
  canQueueDelivery: false,
  canIssueAccessGrant: false,
  canRevokeAccessGrant: false,
  actionDisabledReasonCode: "DISTRIBUTION_CAPABILITIES_UNAVAILABLE",
  transports: []
};

function loadingResource<T>(data: T): ResourceState<T> {
  return { phase: "loading", data, detail: null };
}

function initialLoadState(): GovernanceLoadState {
  return {
    phase: "loading",
    run: null,
    error: null,
    series: loadingResource(null),
    deliveries: loadingResource([]),
    grants: loadingResource([]),
    transports: loadingResource(unavailableDistributionCapabilities)
  };
}

export function ReportRunGovernanceScreen() {
  const [searchParams] = useSearchParams();
  const runId = searchParams.get("runId")?.trim() ?? "";
  const [refreshSequence, setRefreshSequence] = useState(0);
  const [loadState, setLoadState] = useState<GovernanceLoadState>(initialLoadState);
  const [mutation, setMutation] = useState<MutationState>(emptyMutation);
  const [approvalNote, setApprovalNote] = useState("");
  const [restatementReason, setRestatementReason] = useState("");
  const [distributionId, setDistributionId] = useState("");
  const [transportId, setTransportId] = useState("");
  const [recipientPrincipalId, setRecipientPrincipalId] = useState("");
  const [recipientPrincipalKind, setRecipientPrincipalKind] = useState<"User" | "Group" | "Company">("User");
  const [destination, setDestination] = useState("");
  const [subject, setSubject] = useState("");
  const [body, setBody] = useState("");
  const [maxAttempts, setMaxAttempts] = useState("3");
  const [grantLifetimeSeconds, setGrantLifetimeSeconds] = useState("");
  const [grantMaxUses, setGrantMaxUses] = useState("");
  const [grantRevocationReason, setGrantRevocationReason] = useState("");
  const [selectedArtifactIds, setSelectedArtifactIds] = useState<string[] | null>(null);
  const [issuedGrant, setIssuedGrant] = useState<SecureReportingIssuedAccessGrant | null>(null);
  const [releaseReviewVersion, setReleaseReviewVersion] = useState<number | null>(null);
  const mutationControllerRef = useRef<AbortController | null>(null);

  const refresh = useCallback(() => setRefreshSequence((current) => current + 1), []);
  // Re-read on the header Refresh; a failed read offers "Retry authoritative load" below.
  useOnGlobalRefresh(refresh);

  useEffect(() => {
    setSelectedArtifactIds(null);
    setIssuedGrant(null);
    setMutation(emptyMutation);
    setReleaseReviewVersion(null);
  }, [runId]);

  useEffect(() => {
    if (!runId) {
      setLoadState({
        ...initialLoadState(),
        phase: "error",
        error: "A report run identifier is required. No report data was requested."
      });
      return;
    }

    const controller = new AbortController();
    setLoadState((current) => ({
      ...initialLoadState(),
      phase: "loading",
      run: current.run?.runId === runId ? current.run : null
    }));

    const options = { signal: controller.signal };
    const runPromise = getGovernedReportingRun(runId, options).then(result => {
      if (result.runId !== runId) throw new Error("The returned report does not match the requested run.");
      return result;
    });
    Promise.allSettled([
      runPromise,
      runPromise.then((governedRun) => getGovernedReportingSeriesHistory(governedRun.seriesId, options)),
      getSecureReportingDeliveryHistory(runId, options),
      getSecureReportingAccessGrantHistory(runId, options),
      getSecureReportingTransportCapabilities(options)
    ]).then(([runResult, seriesResult, deliveryResult, grantResult, transportResult]) => {
      if (controller.signal.aborted) {
        return;
      }

      if (runResult.status === "rejected") {
        setLoadState({
          ...initialLoadState(),
          phase: "error",
          run: null,
          error: describeFailure(runResult.reason, "The report run could not be loaded.")
        });
        return;
      }

      setLoadState({
        phase: "ready",
        run: runResult.value,
        error: null,
        series: projectOptionalResult(
          seriesResult,
          null,
          "Revision and restatement discovery is unavailable from the server. No history is inferred locally."
        ),
        deliveries: projectOptionalResult(
          deliveryResult,
          [],
          "Secure delivery history is unavailable or not authorized for this run."
        ),
        grants: projectOptionalResult(
          grantResult,
          [],
          "Access-grant history is unavailable or not authorized for this run."
        ),
        transports: projectDistributionCapabilityResult(transportResult)
      });
    });

    return () => controller.abort();
  }, [refreshSequence, runId]);

  useEffect(() => () => mutationControllerRef.current?.abort(), []);

  const [loadedReview, setReview] = useState<ReportRunReview | null>(null);
  const run = loadState.run?.runId === runId ? loadState.run : null;
  const review = run && loadedReview?.runId === run.runId && loadedReview.version === run.version
    && loadedReview.periodId === run.scope.periodId && loadedReview.snapshotHash === run.snapshot.snapshotHash
    ? loadedReview : null;
  const releaseArtifacts = run?.release?.artifacts ?? [];
  const clientPackageArtifactGate = resolveClientPackageArtifactGate(run);
  const effectiveArtifactIds = enforceClientPackageArtifactSelection(
    selectedArtifactIds ?? releaseArtifacts.map((artifact) => artifact.artifactId),
    releaseArtifacts.map((artifact) => artifact.artifactId),
    clientPackageArtifactGate
  );
  const parameterEntries = useMemo(() => projectParameterEntries(run), [run]);
  const readyTransports = loadState.transports.data.transports.filter((transport) => transport.isReady);
  const effectiveTransportId = transportId || readyTransports[0]?.transportId || "";
  const selectedTransport = loadState.transports.data.transports.find(
    (transport) => transport.transportId === effectiveTransportId
  ) ?? null;
  const issuedRecipientLink = issuedGrant ? safeRecipientAccessUri(issuedGrant.recipientAccessUri) : null;

  const validateDecision = resolveServerAction(run, ["ValidateRun", "Validate"]);
  const submitDecision = resolveServerAction(run, ["SubmitRun", "Submit", "SubmitForReview"]);
  const approveDecision = resolveServerAction(run, ["ApproveRun", "Approve"]);
  const releaseDecision = resolveServerAction(run, ["ReleaseRun", "Release"]);
  const restatementDecision = resolveServerAction(run, ["RequestRestatement", "Restate"]);
  const isMutating = mutation.phase === "running";
  const isReleased = run?.governanceState === "Released";

  const runMutation = useCallback(async (
    label: string,
    action: (signal: AbortSignal) => Promise<unknown>,
    successMessage: string
  ) => {
    mutationControllerRef.current?.abort();
    const controller = new AbortController();
    mutationControllerRef.current = controller;
    setMutation({ phase: "running", label, message: `${label} is being recorded by the server.` });

    try {
      await action(controller.signal);
      if (controller.signal.aborted) {
        return;
      }
      setMutation({ phase: "success", label, message: successMessage });
      refresh();
    } catch (error) {
      if (controller.signal.aborted) {
        return;
      }
      const message = describeFailure(error, `${label} failed.`);
      setMutation({
        phase: "error",
        label,
        message: isConflict(error)
          ? `${message} The retained version changed; refresh and review the current audit trail before retrying.`
          : message
      });
    }
  }, [refresh]);

  const onValidate = () => {
    if (!run || !validateDecision.allowed) return;
    void runMutation(
      "Validate report run",
      (signal) => validateGovernedReportingRun(run.runId, run.version, { signal }),
      "The report run was validated against the server-owned readiness receipt."
    );
  };

  const onSubmit = () => {
    if (!run || !submitDecision.allowed) return;
    void runMutation(
      "Submit report run",
      (signal) => submitGovernedReportingRun(run.runId, run.version, { signal }),
      "The report run was submitted for independent review."
    );
  };

  const onApprove = () => {
    if (!run || !approveDecision.allowed || !approvalNote.trim() || !review) return;
    void runMutation(
      "Approve report run",
      (signal) => approveGovernedReportingRun(run.runId, run.version, approvalNote.trim(), { signal }, review.reviewId),
      "The independent approval and decision note were retained."
    );
  };

  // Release is reviewed before it is sent; the review owns the command and reports back here.
  const onRelease = () => {
    if (!run || !releaseDecision.allowed) return;
    setReleaseReviewVersion(run.version);
  };

  const onReleaseSettled = (result: ReportRunReleaseResult) => {
    const label = "Release report run";
    setMutation(result.kind === "recorded"
      ? { phase: "success", label, message: result.message }
      : {
          phase: "error",
          label,
          message: result.kind === "stale"
            ? `${result.message} The retained version changed; refresh and review the current audit trail before retrying.`.trim()
            : result.message
        });
    if (result.kind === "recorded" || result.kind === "stale") {
      refresh();
    }
  };

  const onRequestRestatement = () => {
    if (!run || !restatementDecision.allowed || !restatementReason.trim()) return;
    void runMutation(
      "Request restatement",
      (signal) => requestGovernedReportingRestatement(
        run.runId,
        run.version,
        restatementReason.trim(),
        { signal }
      ),
      "The restatement request was retained for independent approval."
    );
  };

  const onApproveRestatement = (request: ReportingGovernanceRestatement) => {
    const decision = resolveServerAction(request, ["ApproveRestatement", "ApproveRestatementRequest"]);
    if (!decision.allowed) return;
    void runMutation(
      "Approve restatement",
      (signal) => approveGovernedReportingRestatement(request.requestId, request.version, { signal }),
      "The restatement was approved and a new independently controlled draft revision was created."
    );
  };

  const onQueueDelivery = () => {
    if (
      !run
      || !isReleased
      || !loadState.transports.data.canQueueDelivery
      || !selectedTransport?.isReady
      || !distributionId.trim()
      || !subject.trim()
      || !body.trim()
      || (selectedTransport.requiresDestination && !destination.trim())
      || effectiveArtifactIds.length === 0
      || !clientPackageArtifactGate.isComplete
    ) {
      return;
    }

    void runMutation(
      "Queue secure delivery",
      (signal) => queueSecureReportingDelivery({
        runId: run.runId,
        distributionId: distributionId.trim(),
        transportId: selectedTransport.transportId,
        recipientPrincipalId: recipientPrincipalId.trim() || null,
        recipientPrincipalKind: recipientPrincipalId.trim() ? recipientPrincipalKind : null,
        destination: destination.trim(),
        subject: subject.trim(),
        body: body.trim(),
        artifactIds: effectiveArtifactIds,
        grantLifetimeSeconds: parseOptionalPositiveInteger(grantLifetimeSeconds),
        grantMaxUses: parseOptionalPositiveInteger(grantMaxUses),
        maxAttempts: parseOptionalPositiveInteger(maxAttempts) ?? 3
      }, { signal }),
      "The delivery was durably queued. Provider receipts will update its retained history."
    );
  };

  const onIssueGrant = () => {
    if (
      !run
      || !isReleased
      || !loadState.transports.data.canIssueAccessGrant
      || effectiveArtifactIds.length === 0
      || !clientPackageArtifactGate.isComplete
    ) return;
    mutationControllerRef.current?.abort();
    const controller = new AbortController();
    mutationControllerRef.current = controller;
    setIssuedGrant(null);
    setMutation({
      phase: "running",
      label: "Issue recipient access",
      message: "The server is issuing an opaque, scoped access grant."
    });

    issueSecureReportingAccessGrant({
      runId: run.runId,
      recipientPrincipalId: recipientPrincipalId.trim() || null,
      recipientPrincipalKind: recipientPrincipalId.trim() ? recipientPrincipalKind : null,
      artifactIds: effectiveArtifactIds,
      lifetimeSeconds: parseOptionalPositiveInteger(grantLifetimeSeconds),
      maxUses: parseOptionalPositiveInteger(grantMaxUses)
    }, { signal: controller.signal })
      .then((grant) => {
        if (controller.signal.aborted) return;
        setIssuedGrant(grant);
        setMutation({
          phase: safeRecipientAccessUri(grant.recipientAccessUri) ? "success" : "error",
          label: "Issue recipient access",
          message: safeRecipientAccessUri(grant.recipientAccessUri)
            ? "Recipient access was issued. The opaque fragment link is shown once and is not copied into audit text."
            : "Recipient access was issued, but its link used an unsafe query or unsupported URL and was suppressed. Revoke the grant before retrying."
        });
        refresh();
      })
      .catch((error) => {
        if (!controller.signal.aborted) {
          setMutation({
            phase: "error",
            label: "Issue recipient access",
            message: describeFailure(error, "Recipient access could not be issued.")
          });
        }
      });
  };

  const onRevokeGrant = (grantId: string) => {
    if (
      !isReleased
      || !loadState.transports.data.canRevokeAccessGrant
      || !grantRevocationReason.trim()
    ) return;
    void runMutation(
      "Revoke recipient access",
      (signal) => revokeSecureReportingAccessGrant(grantId, grantRevocationReason.trim(), { signal }),
      "The access grant was revoked and future exchanges will fail closed."
    );
  };

  if (!runId) {
    return (
      <StatusBanner
        role="alert"
        tone="warning"
        title="Select a report run"
        detail="Open this route with a retained runId. Meridian will not substitute a recent fixture or another report run."
      />
    );
  }

  if (loadState.phase === "loading" && !run) {
    return (
      <Card className="panel-surface" role="status" aria-busy="true" aria-live="polite">
        <CardHeader>
          <CardTitle>Loading report run</CardTitle>
          <CardDescription>Verifying immutable scope, snapshot, readiness, artifacts, and distribution evidence.</CardDescription>
        </CardHeader>
      </Card>
    );
  }

  if (loadState.phase === "error" || !run) {
    return (
      <div className="space-y-3">
        <StatusBanner
          role="alert"
          tone="danger"
          title="Report run unavailable"
          detail={loadState.error ?? "No authoritative report run was returned."}
        />
        <Button type="button" size="sm" variant="outline" onClick={refresh}>Retry authoritative load</Button>
      </div>
    );
  }

  return (
    <div className="space-y-4" aria-busy={loadState.phase === "loading" || isMutating}>
      <section className="space-y-3 rounded-lg border border-border bg-card p-3" aria-label="Run progression">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="break-all text-base font-semibold">{run.templateId} · Revision {run.revision}</h2>
          <span className="break-all text-xs text-muted-foreground">{run.runId} · Version {run.version}</span>
        </div>
        <ol className="grid gap-2 sm:grid-cols-5" aria-label="Report lifecycle">
          {lifecycleSteps.map((step) => {
            const current = step === run.governanceState;
            return (
              <li
                key={step}
                aria-current={current ? "step" : undefined}
                className={current
                  ? "rounded-md border border-primary bg-primary/10 px-3 py-2 text-sm font-semibold text-primary"
                  : "rounded-md border border-border/70 bg-secondary/15 px-3 py-2 text-sm text-muted-foreground"}
              >
                {step === "InReview" ? "In review" : step}
              </li>
            );
          })}
        </ol>

        <ReviewFacts lifecycle={run.governanceState === "InReview" ? "In review" : run.governanceState}
          freshness={`Snapshot captured ${formatTimestamp(run.snapshot.capturedAtUtc)}`}
          completeness={!run.snapshot.sourceCheckpointHash || !run.readiness?.isReady ||
            (run.governanceState === "Released" && !run.release?.evidenceIds.length)
            ? "Supporting evidence incomplete or unverified" : "Readiness checks passed"}
          source={`${run.scope.fundId ?? run.scope.companyId ?? run.scope.organizationId} · ${run.scope.bookId} · ${run.scope.periodId}`} />
        <p className="text-sm">{stageGuidance(run.governanceState)}</p>
        <WorkflowJumps label="Run lifecycle sections" destinations={{
          "run-review": "Review evidence", "run-decisions": "Approval and release", "run-certification": "Certification",
          "run-artifacts": "Artifacts", "run-distribution": "Distribution", "run-audit": "Audit", "run-revisions": "Restatements"
        }} />
      </section>
      <RunHeader run={run} />

      {mutation.phase !== "idle" ? (
        <StatusBanner
          role={mutation.phase === "error" ? "alert" : "status"}
          aria-live="polite"
          tone={mutation.phase === "error" ? "danger" : mutation.phase === "success" ? "success" : "info"}
          title={mutation.label}
          detail={mutation.message}
        />
      ) : null}

      {issuedGrant && issuedRecipientLink ? (
        <StatusBanner
          role="status"
          tone="warning"
          title="One-time recipient link ready"
          detail={
            <span className="flex flex-wrap items-center gap-2">
              <span>Expires {formatTimestamp(issuedGrant.expiresAtUtc)}. Share only with the approved audience.</span>
              <a
                className="font-semibold underline underline-offset-2"
                href={issuedRecipientLink}
                target="_blank"
                rel="noopener noreferrer"
              >
                Open recipient access
              </a>
            </span>
          }
        />
      ) : null}

      <div id="run-review" tabIndex={-1}>
        <ReportReviewPanel key={JSON.stringify([run.runId, run.version, run.snapshot.snapshotHash, run.scope.periodId])}
          periodId={run.scope.periodId} snapshotHash={run.snapshot.snapshotHash} runId={run.runId} version={run.version} onReview={setReview} />
      </div>

      <div id="run-decisions" tabIndex={-1}>
        <LifecyclePanel
          run={run}
          review={review}
          approvalNote={approvalNote}
          onApprovalNoteChange={setApprovalNote}
          decisions={{ validateDecision, submitDecision, approveDecision, releaseDecision }}
          busy={isMutating}
          onValidate={onValidate}
          onSubmit={onSubmit}
          onApprove={onApprove}
          onRelease={onRelease}
        />
      </div>
      <ReportRunReleaseReview
        run={run}
        reviewedVersion={releaseReviewVersion}
        onClose={() => setReleaseReviewVersion(null)}
        decision={releaseDecision}
        review={review}
        grantCount={loadState.grants.phase === "ready" ? loadState.grants.data.length : null}
        refreshing={loadState.phase === "loading"}
        release={(expectedVersion, signal) => releaseGovernedReportingRun(run.runId, expectedVersion, { signal })}
        onSettled={onReleaseSettled}
      />

      <section id="run-certification" tabIndex={-1} className="grid gap-4 xl:grid-cols-2" aria-label="Immutable certification evidence">
        <ParameterPanel run={run} entries={parameterEntries} />
        <ScopeAccessPanel run={run} />
        <SnapshotPanel run={run} />
        <ReadinessPanel run={run} />
      </section>

      <ReportingRetainedAmountsPanel run={run} />

      <div id="run-artifacts" tabIndex={-1}>
        <ArtifactPanel
          run={run}
          selectedArtifactIds={effectiveArtifactIds}
          clientPackageArtifactGate={clientPackageArtifactGate}
          onToggleArtifact={(artifactId) => setSelectedArtifactIds((current) => {
            if (clientPackageArtifactGate.requiredArtifactIds.includes(artifactId)) {
              return current;
            }
            const selected = current ?? releaseArtifacts.map((artifact) => artifact.artifactId);
            return selected.includes(artifactId)
              ? selected.filter((candidate) => candidate !== artifactId)
              : [...selected, artifactId];
          })}
        />
      </div>

      <div id="run-audit" tabIndex={-1}>
        <AuditPanel run={run} />
      </div>

      {run.templateId === "financial-statement-control-pack" ? (
        <FinancialMovementPanel key={`movements:${run.runId}:${run.snapshot.snapshotHash}`} runId={run.runId} />
      ) : null}
      <EvidenceDisclosure key={`trace:${run.runId}:${run.snapshot.snapshotHash}`} label="Trace a financial source across reporting periods">
        <FinancialTracePanel runId={run.runId} />
      </EvidenceDisclosure>
      <FinancialImpactRegisterPanel key={`impacts:${run.runId}:${run.snapshot.snapshotHash}:${run.version}`} run={run} />

      <ReportingIncomeComparisonPanel key={`income-comparison:${run.runId}`} currentRunId={run.runId} />

      <div id="run-revisions" tabIndex={-1}>
        <RestatementPanel
          run={run}
          series={loadState.series}
          reason={restatementReason}
          onReasonChange={setRestatementReason}
          requestDecision={restatementDecision}
          busy={isMutating}
          onRequest={onRequestRestatement}
          onApprove={onApproveRestatement}
        />
      </div>

      <div id="run-distribution" tabIndex={-1}>
        <DistributionPanel
          run={run}
          transports={loadState.transports}
          deliveries={loadState.deliveries}
          grants={loadState.grants}
          selectedArtifactIds={effectiveArtifactIds}
          clientPackageArtifactGate={clientPackageArtifactGate}
          transportId={effectiveTransportId}
          onTransportIdChange={setTransportId}
          distributionId={distributionId}
          onDistributionIdChange={setDistributionId}
          recipientPrincipalId={recipientPrincipalId}
          onRecipientPrincipalIdChange={setRecipientPrincipalId}
          recipientPrincipalKind={recipientPrincipalKind}
          onRecipientPrincipalKindChange={setRecipientPrincipalKind}
          destination={destination}
          onDestinationChange={setDestination}
          subject={subject}
          onSubjectChange={setSubject}
          body={body}
          onBodyChange={setBody}
          maxAttempts={maxAttempts}
          onMaxAttemptsChange={setMaxAttempts}
          grantLifetimeSeconds={grantLifetimeSeconds}
          onGrantLifetimeSecondsChange={setGrantLifetimeSeconds}
          grantMaxUses={grantMaxUses}
          onGrantMaxUsesChange={setGrantMaxUses}
          revocationReason={grantRevocationReason}
          onRevocationReasonChange={setGrantRevocationReason}
          busy={isMutating}
          onQueueDelivery={onQueueDelivery}
          onIssueGrant={onIssueGrant}
          onRevokeGrant={onRevokeGrant}
        />
      </div>
    </div>
  );
}

function stageGuidance(state: string) {
  switch (state) {
    case "Draft": return "Check parameters, scope and the readiness receipt before validation.";
    case "Validated": return "Check the certified snapshot and review evidence before submission.";
    case "InReview": return "Compare the retained review with the certified snapshot before recording an approval decision.";
    case "Approved": return "Confirm the reviewed version, recipients and artifacts before release.";
    case "Released": return "Review the released artifacts and recipient access before distribution.";
    default: return "Check the audit trail and the commands available for this version.";
  }
}

function RunHeader({ run }: { run: GovernedReportingRun }) {
  return (
    <Card className="panel-surface">
      <CardHeader className="flex flex-row flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <CardTitle>Report Run Detail</CardTitle>
          <CardDescription>
            Live revision {run.revision} of {run.templateId}; no workspace fixture or recent-run fallback is used.
          </CardDescription>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Badge variant={governanceStateVariant(run.governanceState)}>{run.governanceState}</Badge>
          <Badge variant={executionStateVariant(run.executionState)}>{run.executionState}</Badge>
        </div>
      </CardHeader>
      <CardContent>
        <dl className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
          <Fact label="Run ID" value={run.runId} mono />
          <Fact label="Series ID" value={run.seriesId} mono />
          <Fact label="Template version" value={`${run.templateId} · ${run.templateVersion}`} />
          <Fact label="Retained version" value={String(run.version)} mono />
          <Fact label="Created" value={formatTimestamp(run.createdAtUtc)} />
          <Fact label="Created by" value={run.creationAuthority.actorId} />
          <Fact label="Restatement of" value={run.restatementOfRunId ?? "Original revision"} mono />
          <Fact label="Correlation" value={run.creationAuthority.correlationId} mono />
        </dl>
      </CardContent>
    </Card>
  );
}

function LifecyclePanel({
  run,
  review,
  approvalNote,
  onApprovalNoteChange,
  decisions,
  busy,
  onValidate,
  onSubmit,
  onApprove,
  onRelease
}: {
  run: GovernedReportingRun;
  review: ReportRunReview | null;
  approvalNote: string;
  onApprovalNoteChange: (value: string) => void;
  decisions: {
    validateDecision: ActionDecision;
    submitDecision: ActionDecision;
    approveDecision: ActionDecision;
    releaseDecision: ActionDecision;
  };
  busy: boolean;
  onValidate: () => void;
  onSubmit: () => void;
  onApprove: () => void;
  onRelease: () => void;
}) {
  const approvalReason = !review ? "Load the retained review evidence before approving."
    : !approvalNote.trim() ? "Enter an approval decision note." : decisions.approveDecision.reason;

  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>Report lifecycle</CardTitle>
        <CardDescription>
          Available commands come only from the authenticated server. Missing commands remain disabled.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <div className="grid gap-3 lg:grid-cols-[minmax(0,1fr)_minmax(18rem,0.8fr)]">
          <div className="flex flex-wrap items-end gap-2">
            <GovernedActionButton
              label="Validate"
              decision={decisions.validateDecision}
              busy={busy}
              onClick={onValidate}
            />
            <GovernedActionButton
              label="Submit for review"
              decision={decisions.submitDecision}
              busy={busy}
              onClick={onSubmit}
            />
            <GovernedActionButton
              label="Release"
              decision={decisions.releaseDecision}
              busy={busy}
              onClick={onRelease}
            />
          </div>
          <div className="space-y-2">
            <FormRow
              label="Approval decision note"
              labelFor="governed-report-approval-note"
              hint="The server enforces independent maker-checker authority and optimistic version matching."
            >
              <Input
                id="governed-report-approval-note"
                value={approvalNote}
                onChange={(event) => onApprovalNoteChange(event.target.value)}
                maxLength={4000}
                autoComplete="off"
              />
            </FormRow>
            <Button
              type="button"
              size="sm"
              disabled={busy || !decisions.approveDecision.allowed || !approvalNote.trim() || !review}
              disabledReason={busy ? "Another reporting command is running." : approvalReason}
              onClick={onApprove}
            >
              {review?.materialChangeCount === null || !review ? "Approve independently · materiality not assessed" : `Approve ${review.materialChangeCount} material line change${review.materialChangeCount === 1 ? "" : "s"}`}
            </Button>
          </div>
        </div>

        <dl className="grid gap-3 md:grid-cols-3">
          <Fact label="Maker" value={run.creationAuthority.actorId} />
          <Fact label="Checker" value={run.approval?.authority.actorId ?? "Not approved"} />
          <Fact
            label="Decision note"
            value={run.approval
              ? redactReportingCredentialText(run.approval.operatorNote ?? run.approval.decisionNote)
              : "No independent approval has been retained."}
          />
        </dl>
        {run.approval ? <ApprovalReviewBinding run={run} /> : null}
      </CardContent>
    </Card>
  );
}

/**
 * Which retained comparison the checker approved against, and a way to reopen exactly that
 * comparison. An approval that bound no review says so instead of pointing at today's comparison.
 */
function ApprovalReviewBinding({ run }: { run: GovernedReportingRun }) {
  const [open, setOpen] = useState(false);
  const evidence = run.approval?.reviewEvidence ?? null;
  if (!evidence) {
    return <p className="text-sm text-muted-foreground" aria-label="Approval review binding">
      This approval did not bind retained review evidence. It was recorded without a reviewed comparison, so there is no approved comparison to reopen.
    </p>;
  }
  const policy = evidence.materialityPolicy === "NotConfigured" ? "no materiality policy configured" : `policy ${evidence.materialityPolicy}`;
  return <div className="space-y-3" aria-label="Approval review binding">
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <span>Approved against the review of version {evidence.reviewedVersion} · {describeApprovedMateriality(evidence.materialityOutcome)} · {policy}</span>
      <span className="break-all font-mono text-xs text-muted-foreground">{evidence.reviewId.slice(0, 12)}</span>
      <Button type="button" size="sm" variant="outline" aria-expanded={open} onClick={() => setOpen((value) => !value)}>
        {open ? "Hide approved review evidence" : "Open approved review evidence"}
      </Button>
    </div>
    {open ? <ApprovedReviewEvidencePanel key={evidence.reviewId} snapshotHash={run.snapshot.snapshotHash}
      periodId={run.scope.periodId} runId={run.runId} evidence={evidence} /> : null}
  </div>;
}

function GovernedActionButton({
  label,
  decision,
  busy,
  onClick
}: {
  label: string;
  decision: ActionDecision;
  busy: boolean;
  onClick: () => void;
}) {
  return (
    <Button
      type="button"
      size="sm"
      variant="outline"
      disabled={busy || !decision.allowed}
      disabledReason={busy ? "Another reporting command is running." : decision.reason}
      onClick={onClick}
    >
      {label}
    </Button>
  );
}

function ParameterPanel({
  run,
  entries
}: {
  run: GovernedReportingRun;
  entries: Array<[string, string]>;
}) {
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle className="text-base">Normalized parameters</CardTitle>
        <CardDescription>Immutable values certified by the server for this exact revision.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {entries.length > 0 ? (
          <dl className="grid gap-2 sm:grid-cols-2">
            {entries.map(([label, value]) => (
              <Fact key={label} label={presentKey(label)} value={value} />
            ))}
          </dl>
        ) : (
          <StatusBanner
            role="status"
            tone="warning"
            title="Normalized parameters unavailable"
            detail="The server did not return an immutable normalized parameter snapshot. Values are not reconstructed from workspace state."
          />
        )}
        <TechnicalDetails label="Parameter certification">
          <dl className="grid gap-2 sm:grid-cols-2">
            <Fact label="Parameters hash" value={run.snapshot.parametersHash ?? "Not projected"} mono />
            <Fact
              label="Canonical JSON"
              value={run.snapshot.parametersCanonicalJson ? "Retained in certified snapshot" : "Not projected"}
            />
          </dl>
        </TechnicalDetails>
      </CardContent>
    </Card>
  );
}

function ScopeAccessPanel({ run }: { run: GovernedReportingRun }) {
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle className="text-base">Immutable scope &amp; access</CardTitle>
        <CardDescription>Tenant, organization, company, fund, book, period, and policy snapshot.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        <dl className="grid gap-2 sm:grid-cols-2">
          <Fact label="Tenant" value={run.scope.tenantId} mono />
          <Fact label="Organization" value={run.scope.organizationId} mono />
          <Fact label="Company" value={run.scope.companyId ?? "No company"} mono />
          <Fact label="Fund" value={run.scope.fundId ?? "No fund"} mono />
          <Fact label="Book" value={run.scope.bookId} mono />
          <Fact label="Period" value={run.scope.periodId} mono />
          <Fact label="Policy" value={`${run.access.policyId} · ${run.access.policyVersion}`} mono />
          <Fact label="Access mode" value={run.access.mode} />
          <Fact label="Owner" value={run.access.ownerPrincipalId ?? "No owner principal"} mono />
          <Fact
            label="Owner access"
            value={run.access.allowOwnerAccess ? "Enabled by retained policy" : "Disabled by retained policy"}
          />
          <Fact label="Policy hash" value={run.access.policyHash} mono />
        </dl>
        <TechnicalDetails label="Retained typed principal scope">
          <ValueList
            items={run.access.principals.map((principal) => `${principal.kind}: ${principal.principalId}`)}
            empty="No explicit principals were retained; server policy still governs access."
            mono
          />
        </TechnicalDetails>
      </CardContent>
    </Card>
  );
}

function SnapshotPanel({ run }: { run: GovernedReportingRun }) {
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle className="text-base">Certified point-in-time snapshot</CardTitle>
        <CardDescription>Authoritative source and reconciliation checkpoints bound to this run.</CardDescription>
      </CardHeader>
      <CardContent>
        <dl className="grid gap-2 sm:grid-cols-2">
          <Fact label="Snapshot ID" value={run.snapshot.snapshotId} mono />
          <Fact label="Snapshot hash" value={run.snapshot.snapshotHash} mono />
          <Fact label="Captured" value={formatTimestamp(run.snapshot.capturedAtUtc)} />
          <Fact label="Source checkpoint ID" value={run.snapshot.sourceCheckpointId ?? "Not projected"} mono />
          <Fact label="Source checkpoint hash" value={run.snapshot.sourceCheckpointHash ?? "Not projected"} mono />
          <Fact label="Reconciliation checkpoint ID" value={run.snapshot.reconciliationCheckpointId} mono />
          <Fact
            label="Reconciliation checkpoint hash"
            value={run.snapshot.reconciliationCheckpointHash ?? "Not projected"}
            mono
          />
          <Fact label="Parameter hash" value={run.snapshot.parametersHash ?? "Not projected"} mono />
        </dl>
      </CardContent>
    </Card>
  );
}

function ReadinessPanel({ run }: { run: GovernedReportingRun }) {
  const readiness = run.readiness;
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle className="text-base">Server readiness receipt</CardTitle>
        <CardDescription>Blocking status and retained evidence exactly as evaluated by the server.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {!readiness ? (
          <StatusBanner
            role="status"
            tone="warning"
            title="Readiness not retained"
            detail="Validation remains unavailable until the server returns a signed readiness receipt."
          />
        ) : (
          <>
            <dl className="grid gap-2 sm:grid-cols-2">
              <Fact label="Receipt ID" value={readiness.receiptId} mono />
              <Fact label="Receipt hash" value={readiness.receiptHash} mono />
              <Fact label="Evaluated" value={formatTimestamp(readiness.evaluatedAtUtc)} />
              <Fact label="Ready" value={readiness.isReady ? "Ready" : "Blocked"} />
            </dl>
            <ul className="space-y-2" aria-label="Readiness checks">
              {readiness.checks.map((check) => (
                <li key={check.checkId} className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="font-mono text-xs font-semibold text-foreground">{check.checkId}</span>
                    <Badge variant={check.passed ? "success" : "danger"}>{check.passed ? "Passed" : "Blocked"}</Badge>
                  </div>
                  <p className="mt-1 text-sm text-muted-foreground">
                    {check.failureReason
                      ? redactReportingCredentialText(check.failureReason)
                      : "No failure reason retained."}
                  </p>
                  <ValueList items={check.evidenceIds} empty="No evidence references returned." mono />
                </li>
              ))}
            </ul>
          </>
        )}
      </CardContent>
    </Card>
  );
}

function ArtifactPanel({
  run,
  selectedArtifactIds,
  clientPackageArtifactGate,
  onToggleArtifact
}: {
  run: GovernedReportingRun;
  selectedArtifactIds: string[];
  clientPackageArtifactGate: ClientPackageArtifactGate;
  onToggleArtifact: (artifactId: string) => void;
}) {
  const release = run.release;
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>Immutable release artifacts</CardTitle>
        <CardDescription>
          Operator downloads use run-and-artifact scoped routes; recipient credentials never appear in a query string.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {!release ? (
          <StatusBanner
            role="status"
            tone="warning"
            title="No released artifact manifest"
            detail="Draft, validated, in-review, and approved runs cannot be downloaded or distributed as released output."
          />
        ) : (
          <>
            <dl className="grid gap-2 md:grid-cols-3">
              <Fact label="Manifest ID" value={release.manifestId} mono />
              <Fact label="Manifest hash" value={release.manifestHash} mono />
              <Fact label="Released" value={formatTimestamp(release.releasedAtUtc)} />
            </dl>
            {clientPackageArtifactGate.isClientPackage ? (
              <StatusBanner
                role={clientPackageArtifactGate.isComplete ? "status" : "alert"}
                tone={clientPackageArtifactGate.isComplete ? "info" : "danger"}
                title={clientPackageArtifactGate.isComplete
                  ? "Client package primaries locked"
                  : "Client package release is incomplete"}
                detail={clientPackageArtifactGate.isComplete
                  ? "The released PDF and XLSX primary documents are selected together and cannot be distributed separately."
                  : clientPackageArtifactGate.disabledReason}
              />
            ) : null}
            {release.artifacts.length > 0 ? (
              <div className="overflow-x-auto">
                <TableWorkbench<(typeof release.artifacts)[number]> workbenchId="reporting-released-artifacts" sourceKey={JSON.stringify(release.artifacts)} rows={release.artifacts} columns={[{id:"field-0",label:"Include",render:(artifact)=>{const inputId = `report-artifact-${safeDomId(artifact.artifactId)}`;return <>
                            <input
                              id={inputId}
                              type="checkbox"
                              checked={selectedArtifactIds.includes(artifact.artifactId)}
                              disabled={clientPackageArtifactGate.requiredArtifactIds.includes(artifact.artifactId)}
                              onChange={() => onToggleArtifact(artifact.artifactId)}
                              aria-label={`Include ${artifact.artifactId} in distribution`}
                            />
                          </>;}},
{id:"field-1",label:"Artifact",exportValue:(artifact)=>artifact.artifactId,render:(artifact)=>{return <>{artifact.artifactId}</>;}},
{id:"field-2",label:"Bytes",exportValue:(artifact)=>artifact.byteLength,render:(artifact)=>{return <>{formatBytes(artifact.byteLength)}</>;}},
{id:"field-3",label:"SHA-256",exportValue:(artifact)=>artifact.artifactHash,render:(artifact)=>{return <>{artifact.artifactHash}</>;}},
{id:"field-4",label:"Verified download",render:(artifact)=>{return <>
                            <a
                              className="font-semibold text-primary underline underline-offset-2"
                              href={secureReportingArtifactDownloadPath(run.runId, artifact.artifactId)}
                            >
                              Download exact bytes
                            </a>
                          </>;}}]} getRowId={(artifact)=>artifact.artifactId} getSearchText={(artifact)=>[artifact.artifactId,artifact.byteLength,artifact.artifactHash].join(" ")} completePopulation sourceDescription="Complete authorized retained report snapshot for the selected run or series; text follows credential redaction." ariaLabel="Immutable artifacts in the released report package" caption="Immutable artifacts in the released report package" emptyText="No retained records returned." />
              </div>
            ) : (
              <StatusBanner
                role="alert"
                tone="danger"
                title="Released manifest has no artifacts"
                detail="Downloads and distribution remain unavailable because no immutable artifact identities were returned."
              />
            )}
            <TechnicalDetails label="Release evidence references">
              <ValueList items={release.evidenceIds} empty="No release evidence references returned." mono />
            </TechnicalDetails>
          </>
        )}
      </CardContent>
    </Card>
  );
}

function AuditPanel({ run }: { run: GovernedReportingRun }) {
  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>Immutable audit trail</CardTitle>
        <CardDescription>Append-only version, actor, permission, transition, note, and hash evidence.</CardDescription>
      </CardHeader>
      <CardContent>
        {run.auditTrail.length === 0 ? (
          <StatusBanner
            role="alert"
            tone="warning"
            title="Audit trail unavailable"
            detail="Lifecycle actions remain reviewable only when the server returns retained audit events."
          />
        ) : (
          <div className="overflow-x-auto">
            <TableWorkbench<(typeof run.auditTrail)[number]> tableClassName={"w-full min-w-[64rem] text-left text-sm"} maxVisibleRows={null}  workbenchId="reporting-run-audit" sourceKey={JSON.stringify(run.auditTrail)} rows={run.auditTrail} columns={[{id:"field-0",label:"Version",exportValue:(entry)=>entry.aggregateVersion,render:(entry)=>{return <>{entry.aggregateVersion}</>;}},
{id:"field-1",label:"When",exportValue:(entry)=>entry.occurredAtUtc,render:(entry)=>{return <>{formatTimestamp(entry.occurredAtUtc)}</>;}},
{id:"field-2",label:"Action",exportValue:(entry)=>entry.action,render:(entry)=>{return <>
                      <div>{entry.action}</div>
                      <div className="font-mono text-xs text-muted-foreground">{entry.permissionUsed}</div>
                    </>;}},
{id:"field-3",label:"Actor",exportValue:(entry)=>entry.authority.actorId,render:(entry)=>{return <>{entry.authority.actorId}</>;}},
{id:"field-4",label:"Transition",exportValue:(entry)=>presentTransition(entry.fromGovernanceState, entry.toGovernanceState),render:(entry)=>{return <>
                      {presentTransition(entry.fromGovernanceState, entry.toGovernanceState)}
                    </>;}},
{id:"field-5",label:"Note",exportValue:(entry)=>redactReportingCredentialText(entry.note ?? ""),render:(entry)=>{return <>
                      {entry.note ? redactReportingCredentialText(entry.note) : "No note"}
                    </>;}},
{id:"field-6",label:"Hash",exportValue:(entry)=>entry.hash,render:(entry)=>{return <>{entry.hash}</>;}}]} getRowId={(entry)=>entry.eventId} getSearchText={(entry)=>[entry.aggregateVersion,entry.occurredAtUtc,entry.action,entry.authority.actorId,presentTransition(entry.fromGovernanceState, entry.toGovernanceState),redactReportingCredentialText(entry.note ?? ""),entry.hash].join(" ")} completePopulation sourceDescription="Complete authorized retained report snapshot for the selected run or series; text follows credential redaction." ariaLabel="Retained reporting audit events" caption="Retained reporting audit events" emptyText="No retained records returned." />
          </div>
        )}
      </CardContent>
    </Card>
  );
}

function RestatementPanel({
  run,
  series,
  reason,
  onReasonChange,
  requestDecision,
  busy,
  onRequest,
  onApprove
}: {
  run: GovernedReportingRun;
  series: ResourceState<ReportingGovernanceSeriesHistory | null>;
  reason: string;
  onReasonChange: (value: string) => void;
  requestDecision: ActionDecision;
  busy: boolean;
  onRequest: () => void;
  onApprove: (request: ReportingGovernanceRestatement) => void;
}) {
  const history = series.data;
  const requestDisabledReason = !reason.trim()
    ? "Enter the business reason for a restatement."
    : requestDecision.reason;

  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>Revision &amp; restatement history</CardTitle>
        <CardDescription>
          Restatements create a separately certified draft revision after independent approval; released bytes are never overwritten.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <div className="grid gap-3 lg:grid-cols-[minmax(0,1fr)_auto] lg:items-end">
          <FormRow
            label="Restatement reason"
            labelFor="report-restatement-reason"
            hint="Changed-line evidence and the replacement snapshot are computed from server-owned records."
          >
            <Input
              id="report-restatement-reason"
              value={reason}
              onChange={(event) => onReasonChange(event.target.value)}
              maxLength={4000}
              autoComplete="off"
            />
          </FormRow>
          <Button
            type="button"
            size="sm"
            disabled={busy || !requestDecision.allowed || !reason.trim()}
            disabledReason={busy ? "Another reporting command is running." : requestDisabledReason}
            onClick={onRequest}
          >
            Request restatement
          </Button>
        </div>

        {series.phase === "loading" ? (
          <StatusBanner role="status" tone="info" title="Loading revision history" />
        ) : series.phase === "unavailable" || !history ? (
          <StatusBanner
            role="status"
            tone="warning"
            title="Revision discovery unavailable"
            detail={series.detail ?? "The server did not return tenant-filtered revision history."}
          />
        ) : (
          <>
            <div className="overflow-x-auto">
              <TableWorkbench<(typeof history.runs)[number]> tableClassName={"w-full min-w-[42rem] text-left text-sm"} maxVisibleRows={null}  workbenchId="reporting-series-revisions" sourceKey={JSON.stringify(history.runs)} rows={history.runs} columns={[{id:"field-0",label:"Revision",exportValue:(revision)=>revision.revision,render:(revision)=>{return <>{revision.revision}</>;}},
{id:"field-1",label:"Run",exportValue:(revision)=>revision.runId,render:(revision)=>{return <>
                        {revision.runId === run.runId ? (
                          <span className="font-mono text-xs">{revision.runId} (current)</span>
                        ) : (
                          <Link
                            className="break-all font-mono text-xs font-semibold text-primary underline underline-offset-2"
                            to={`/reporting/runs/detail?runId=${encodeURIComponent(revision.runId)}`}
                          >
                            {revision.runId}
                          </Link>
                        )}
                      </>;}},
{id:"field-2",label:"Execution",exportValue:(revision)=>revision.executionState,render:(revision)=>{return <>{revision.executionState}</>;}},
{id:"field-3",label:"Governance",exportValue:(revision)=>revision.governanceState,render:(revision)=>{return <>{revision.governanceState}</>;}},
{id:"field-4",label:"Snapshot",exportValue:(revision)=>revision.snapshot.snapshotHash,render:(revision)=>{return <>{revision.snapshot.snapshotHash}</>;}}]} getRowId={(revision)=>revision.runId} getSearchText={(revision)=>[revision.revision,revision.runId,revision.executionState,revision.governanceState,revision.snapshot.snapshotHash].join(" ")} completePopulation sourceDescription="Complete authorized retained report snapshot for the selected run or series; text follows credential redaction." ariaLabel="Revisions in this report series" caption="Revisions in this report series" emptyText="No retained records returned." />
            </div>

            {history.restatementRequests.length > 0 ? (
              <ul className="space-y-3" aria-label="Restatement requests">
                {history.restatementRequests.map((request) => {
                  const approvalDecision = resolveServerAction(
                    request,
                    ["ApproveRestatement", "ApproveRestatementRequest"]
                  );
                  return (
                    <li key={request.requestId} className="rounded-md border border-border/70 bg-secondary/15 p-3">
                      <div className="flex flex-wrap items-start justify-between gap-3">
                        <div>
                          <div className="font-semibold text-foreground">
                            {redactReportingCredentialText(request.reason)}
                          </div>
                          <div className="mt-1 font-mono text-xs text-muted-foreground">
                            Request {request.requestId} · predecessor revision {request.predecessorRevision} · version {request.version}
                          </div>
                        </div>
                        <Badge variant={restatementStateVariant(request.state)}>{request.state}</Badge>
                      </div>
                      <dl className="mt-3 grid gap-2 md:grid-cols-3">
                        <Fact label="Requested by" value={request.requestedBy.actorId} />
                        <Fact label="Requested" value={formatTimestamp(request.requestedAtUtc)} />
                        <Fact label="Draft run" value={request.draftRunId ?? "Not created"} mono />
                      </dl>
                      {request.changedLines.length > 0 ? (
                        <TechnicalDetails label={`${request.changedLines.length} certified changed lines`} className="mt-3">
                          <ul className="space-y-2">
                            {request.changedLines.map((line) => (
                              <li key={line.lineKey} className="rounded border border-border/60 px-2 py-2 text-sm">
                                <div className="font-mono text-xs font-semibold">{line.lineKey}</div>
                                <div className="mt-1 grid gap-1 sm:grid-cols-2">
                                  <span>Previous: {redactReportingCredentialText(line.previousValue)}</span>
                                  <span>Current: {redactReportingCredentialText(line.currentValue)}</span>
                                </div>
                                <ValueList items={line.evidenceIds} empty="No changed-line evidence returned." mono />
                              </li>
                            ))}
                          </ul>
                        </TechnicalDetails>
                      ) : (
                        <p className="mt-3 text-sm text-warning">No certified changed-line evidence was returned.</p>
                      )}
                      <div className="mt-3">
                        <Button
                          type="button"
                          size="sm"
                          variant="outline"
                          disabled={busy || !approvalDecision.allowed}
                          disabledReason={busy ? "Another reporting command is running." : approvalDecision.reason}
                          onClick={() => onApprove(request)}
                        >
                          Approve restatement independently
                        </Button>
                      </div>
                    </li>
                  );
                })}
              </ul>
            ) : (
              <p className="text-sm text-muted-foreground">No restatement requests are retained for this series.</p>
            )}
          </>
        )}
      </CardContent>
    </Card>
  );
}

function DistributionPanel({
  run,
  transports,
  deliveries,
  grants,
  selectedArtifactIds,
  clientPackageArtifactGate,
  transportId,
  onTransportIdChange,
  distributionId,
  onDistributionIdChange,
  recipientPrincipalId,
  onRecipientPrincipalIdChange,
  recipientPrincipalKind,
  onRecipientPrincipalKindChange,
  destination,
  onDestinationChange,
  subject,
  onSubjectChange,
  body,
  onBodyChange,
  maxAttempts,
  onMaxAttemptsChange,
  grantLifetimeSeconds,
  onGrantLifetimeSecondsChange,
  grantMaxUses,
  onGrantMaxUsesChange,
  revocationReason,
  onRevocationReasonChange,
  busy,
  onQueueDelivery,
  onIssueGrant,
  onRevokeGrant
}: {
  run: GovernedReportingRun;
  transports: ResourceState<SecureReportingDistributionCapabilityCatalog>;
  deliveries: ResourceState<SecureReportingDelivery[]>;
  grants: ResourceState<SecureReportingAccessGrant[]>;
  selectedArtifactIds: string[];
  clientPackageArtifactGate: ClientPackageArtifactGate;
  transportId: string;
  onTransportIdChange: (value: string) => void;
  distributionId: string;
  onDistributionIdChange: (value: string) => void;
  recipientPrincipalId: string;
  onRecipientPrincipalIdChange: (value: string) => void;
  recipientPrincipalKind: "User" | "Group" | "Company";
  onRecipientPrincipalKindChange: (value: "User" | "Group" | "Company") => void;
  destination: string;
  onDestinationChange: (value: string) => void;
  subject: string;
  onSubjectChange: (value: string) => void;
  body: string;
  onBodyChange: (value: string) => void;
  maxAttempts: string;
  onMaxAttemptsChange: (value: string) => void;
  grantLifetimeSeconds: string;
  onGrantLifetimeSecondsChange: (value: string) => void;
  grantMaxUses: string;
  onGrantMaxUsesChange: (value: string) => void;
  revocationReason: string;
  onRevocationReasonChange: (value: string) => void;
  busy: boolean;
  onQueueDelivery: () => void;
  onIssueGrant: () => void;
  onRevokeGrant: (grantId: string) => void;
}) {
  const selectedTransport = transports.data.transports.find((transport) => transport.transportId === transportId) ?? null;
  const released = run.governanceState === "Released";
  const queueReason = !released
    ? "Only a Released run can be distributed."
    : transports.phase !== "ready"
      ? transports.detail ?? "The server transport catalog is unavailable."
      : !transports.data.canQueueDelivery
        ? transports.data.actionDisabledReasonCode ?? "The server did not authorize delivery queueing for this caller."
        : !selectedTransport?.isReady
          ? selectedTransport?.disabledReasonCode ?? "Select a ready server-configured transport."
          : !clientPackageArtifactGate.isComplete
            ? clientPackageArtifactGate.disabledReason ?? "The released client package is incomplete."
            : selectedArtifactIds.length === 0
              ? "Select at least one immutable artifact."
              : !distributionId.trim()
                ? "Enter a durable distribution identity."
                : !subject.trim() || !body.trim()
                  ? "Enter the notification subject and body."
                  : selectedTransport.requiresDestination && !destination.trim()
                    ? "This transport requires a destination."
                    : "The server will revalidate release, scope, audience, artifacts, and transport configuration.";
  const canQueue = released
    && transports.phase === "ready"
    && transports.data.canQueueDelivery
    && selectedTransport?.isReady === true
    && clientPackageArtifactGate.isComplete
    && selectedArtifactIds.length > 0
    && Boolean(distributionId.trim() && subject.trim() && body.trim())
    && (!selectedTransport.requiresDestination || Boolean(destination.trim()));
  const canIssueGrant = released
    && transports.phase === "ready"
    && transports.data.canIssueAccessGrant
    && clientPackageArtifactGate.isComplete
    && selectedArtifactIds.length > 0;
  const issueGrantReason = !released
    ? "Only a Released run can issue recipient access."
    : transports.phase !== "ready"
      ? transports.detail ?? "The server distribution capability catalog is unavailable."
      : !transports.data.canIssueAccessGrant
        ? transports.data.actionDisabledReasonCode ?? "The server did not authorize access-grant issuance for this caller."
        : !clientPackageArtifactGate.isComplete
          ? clientPackageArtifactGate.disabledReason ?? "The released client package is incomplete."
          : "Select at least one immutable artifact.";

  return (
    <Card className="panel-surface">
      <CardHeader>
        <CardTitle>Secure distribution &amp; recipient access</CardTitle>
        <CardDescription>
          Release-gated queueing, provider receipts, expiring grants, revocation, and exact-byte downloads.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-5">
        {!released ? (
          <StatusBanner
            role="status"
            tone="warning"
            title="Distribution blocked until Released"
            detail="Approval alone does not authorize delivery or recipient access."
          />
        ) : null}

        <section aria-labelledby="transport-catalog-title" className="space-y-3">
          <h3 id="transport-catalog-title" className="text-sm font-semibold text-foreground">Authenticated transport catalog</h3>
          {transports.phase === "loading" ? (
            <StatusBanner role="status" tone="info" title="Loading transport readiness" />
          ) : transports.phase === "unavailable" ? (
            <StatusBanner role="status" tone="warning" title="Transport catalog unavailable" detail={transports.detail} />
          ) : transports.data.transports.length === 0 ? (
            <StatusBanner
              role="status"
              tone="warning"
              title="No secure transports configured"
              detail="Distribution remains disabled until a credential-free server capability is returned as ready."
            />
          ) : (
            <ul className="grid gap-2 md:grid-cols-2 xl:grid-cols-3" aria-label="Secure reporting transports">
              {transports.data.transports.map((transport) => (
                <li key={transport.transportId} className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="font-semibold text-foreground">{transport.displayName}</span>
                    <Badge variant={transport.isReady ? "success" : "warning"}>
                      {transport.isReady ? "Ready" : VALUE_STATE_LABELS.unavailable}
                    </Badge>
                  </div>
                  <div className="mt-1 font-mono text-xs text-muted-foreground">
                    {transport.transportId} · {transport.deliveryMode}
                  </div>
                  <div className="mt-1 text-xs text-muted-foreground">
                    {transport.supportsProviderReceipts ? "Provider receipts" : "Server delivery receipts"}
                    {transport.issuesAccessGrant ? " · Scoped grant" : ""}
                    {!transport.isInfrastructureReady && transport.infrastructureDisabledReasonCode
                      ? ` · infrastructure: ${transport.infrastructureDisabledReasonCode}`
                      : ""}
                    {transport.disabledReasonCode ? ` · ${transport.disabledReasonCode}` : ""}
                  </div>
                </li>
              ))}
            </ul>
          )}
        </section>

        <section aria-labelledby="queue-delivery-title" className="space-y-3">
          <h3 id="queue-delivery-title" className="text-sm font-semibold text-foreground">Queue a verified delivery</h3>
          <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">
            <FormRow label="Transport" labelFor="secure-report-transport">
              <Select
                id="secure-report-transport"
                value={transportId}
                onChange={(event) => onTransportIdChange(event.target.value)}
              >
                <option value="">Select server transport</option>
                {transports.data.transports.map((transport) => (
                  <option key={transport.transportId} value={transport.transportId} disabled={!transport.isReady}>
                    {transport.displayName}{transport.isReady ? "" : ` — ${transport.disabledReasonCode ?? "unavailable"}`}
                  </option>
                ))}
              </Select>
            </FormRow>
            <FormRow label="Distribution ID" labelFor="secure-report-distribution-id" hint="Stable idempotency identity supplied by the operator workflow.">
              <Input
                id="secure-report-distribution-id"
                value={distributionId}
                onChange={(event) => onDistributionIdChange(event.target.value)}
                maxLength={256}
                autoComplete="off"
              />
            </FormRow>
            <FormRow label="Recipient principal" labelFor="secure-report-recipient-principal" hint="Optional; the server resolves the approved audience.">
              <Input
                id="secure-report-recipient-principal"
                value={recipientPrincipalId}
                onChange={(event) => onRecipientPrincipalIdChange(event.target.value)}
                maxLength={256}
                autoComplete="off"
              />
            </FormRow>
            <FormRow label="Recipient kind" labelFor="secure-report-recipient-kind" hint="Select the immutable user, group, or company namespace for an explicit recipient.">
              <Select
                id="secure-report-recipient-kind"
                value={recipientPrincipalKind}
                onChange={(event) => onRecipientPrincipalKindChange(
                  event.target.value as "User" | "Group" | "Company")}
                disabled={!recipientPrincipalId.trim()}
              >
                <option value="User">User</option>
                <option value="Group">Group</option>
                <option value="Company">Company</option>
              </Select>
            </FormRow>
            <FormRow
              label="Destination"
              labelFor="secure-report-destination"
              hint={selectedTransport?.requiresDestination
                ? "Required by the selected transport."
                : selectedTransport?.isExternal
                  ? "Optional equality assertion; the server resolves the approved recipient destination."
                  : "Optional for portal delivery."}
            >
              <Input
                id="secure-report-destination"
                value={destination}
                onChange={(event) => onDestinationChange(event.target.value)}
                maxLength={2000}
                autoComplete="off"
              />
            </FormRow>
            <FormRow label="Subject" labelFor="secure-report-subject">
              <Input
                id="secure-report-subject"
                value={subject}
                onChange={(event) => onSubjectChange(event.target.value)}
                maxLength={1024}
                autoComplete="off"
              />
            </FormRow>
            <FormRow label="Body" labelFor="secure-report-body">
              <Input
                id="secure-report-body"
                value={body}
                onChange={(event) => onBodyChange(event.target.value)}
                maxLength={4000}
                autoComplete="off"
              />
            </FormRow>
            <FormRow label="Maximum attempts" labelFor="secure-report-max-attempts">
              <Input
                id="secure-report-max-attempts"
                type="number"
                min={1}
                value={maxAttempts}
                onChange={(event) => onMaxAttemptsChange(event.target.value)}
              />
            </FormRow>
            <FormRow label="Grant lifetime seconds" labelFor="secure-report-grant-lifetime" hint="Optional; server defaults and maximums apply.">
              <Input
                id="secure-report-grant-lifetime"
                type="number"
                min={1}
                value={grantLifetimeSeconds}
                onChange={(event) => onGrantLifetimeSecondsChange(event.target.value)}
              />
            </FormRow>
            <FormRow label="Grant maximum uses" labelFor="secure-report-grant-max-uses" hint="Optional; server defaults and maximums apply.">
              <Input
                id="secure-report-grant-max-uses"
                type="number"
                min={1}
                value={grantMaxUses}
                onChange={(event) => onGrantMaxUsesChange(event.target.value)}
              />
            </FormRow>
          </div>
          <div className="flex flex-wrap gap-2">
            <Button
              type="button"
              size="sm"
              disabled={busy || !canQueue}
              disabledReason={busy ? "Another reporting command is running." : queueReason}
              onClick={onQueueDelivery}
            >
              Queue secure delivery
            </Button>
            <Button
              type="button"
              size="sm"
              variant="outline"
              disabled={busy || !canIssueGrant}
              disabledReason={busy ? "Another reporting command is running." : issueGrantReason}
              onClick={onIssueGrant}
            >
              Issue scoped recipient access
            </Button>
          </div>
        </section>

        <DeliveryHistory resource={deliveries} />

        <section aria-labelledby="grant-history-title" className="space-y-3">
          <h3 id="grant-history-title" className="text-sm font-semibold text-foreground">Durable access-grant history</h3>
          <FormRow label="Revocation reason" labelFor="secure-report-revocation-reason" hint="Required before revoking any active grant.">
            <Input
              id="secure-report-revocation-reason"
              value={revocationReason}
              onChange={(event) => onRevocationReasonChange(event.target.value)}
              maxLength={4000}
              autoComplete="off"
            />
          </FormRow>
          {grants.phase === "loading" ? (
            <StatusBanner role="status" tone="info" title="Loading access grants" />
          ) : grants.phase === "unavailable" ? (
            <StatusBanner role="status" tone="warning" title="Access grants unavailable" detail={grants.detail} />
          ) : grants.data.length === 0 ? (
            <p className="text-sm text-muted-foreground">No access grants are retained for this run.</p>
          ) : (
            <div className="overflow-x-auto">
              <TableWorkbench<(typeof grants.data)[number]> workbenchId="reporting-access-grants" sourceKey={JSON.stringify(grants.data)} rows={grants.data} columns={[{id:"field-0",label:"Grant",exportValue:(grant)=>grant.grantId,render:(grant)=>{return <>{grant.grantId}</>;}},
{id:"field-1",label:"Audience",exportValue:(grant)=>grant.audience,render:(grant)=>{return <>{grant.audience}</>;}},
{id:"field-2",label:"State",exportValue:(grant)=>grant.state,render:(grant)=>{const revoked = Boolean(grant.revokedAtUtc) || normalizeToken(grant.state) === "revoked";return <>
                          <Badge variant={revoked ? "danger" : "outline"}>{grant.state}</Badge>
                          {grant.revocationReason ? (
                            <div className="mt-1 text-xs text-muted-foreground">
                              {redactReportingCredentialText(grant.revocationReason)}
                            </div>
                          ) : null}
                        </>;}},
{id:"field-3",label:"Expiry",exportValue:(grant)=>grant.expiresAtUtc,render:(grant)=>{return <>{formatTimestamp(grant.expiresAtUtc)}</>;}},
{id:"field-4",label:"Uses",exportValue:(grant)=>`${grant.useCount}/${grant.maxUses}`,render:(grant)=>{return <>{grant.useCount}/{grant.maxUses}</>;}},
{id:"field-5",label:"Artifacts",exportValue:(grant)=>grant.artifactIds.join("; "),render:(grant)=>{return <>
                          {grant.artifactIds.length} · {grant.allowPackageRead ? "package read" : "artifact only"}
                        </>;}},
{id:"field-6",label:"Control",render:(grant)=>{const revoked = Boolean(grant.revokedAtUtc) || normalizeToken(grant.state) === "revoked";
const canRevoke = released
                      && transports.phase === "ready"
                      && transports.data.canRevokeAccessGrant
                      && !revoked
                      && Boolean(revocationReason.trim());
const revokeReason = revoked
                      ? "This grant is already revoked."
                      : !released
                        ? "The owning run is not Released."
                        : transports.phase !== "ready"
                          ? transports.detail ?? "The server distribution capability catalog is unavailable."
                          : !transports.data.canRevokeAccessGrant
                            ? transports.data.actionDisabledReasonCode ?? "The server did not authorize access-grant revocation for this caller."
                            : !revocationReason.trim()
                              ? "Enter a revocation reason."
                              : "Another reporting command is running.";return <>
                          <Button
                            type="button"
                            size="sm"
                            variant="outline"
                            disabled={busy || !canRevoke}
                            disabledReason={busy ? "Another reporting command is running." : revokeReason}
                            onClick={() => onRevokeGrant(grant.grantId)}
                          >
                            Revoke
                          </Button>
                        </>;}}]} getRowId={(grant)=>grant.grantId} getSearchText={(grant)=>[grant.grantId,grant.audience,grant.state,grant.expiresAtUtc,`${grant.useCount}/${grant.maxUses}`,grant.artifactIds.join("; ")].join(" ")} completePopulation sourceDescription="Complete authorized retained report snapshot for the selected run or series; text follows credential redaction." ariaLabel="Durable recipient access grants" caption="Durable recipient access grants" emptyText="No retained records returned." />
            </div>
          )}
        </section>
      </CardContent>
    </Card>
  );
}

function DeliveryHistory({ resource }: { resource: ResourceState<SecureReportingDelivery[]> }) {
  return (
    <section aria-labelledby="delivery-history-title" className="space-y-3">
      <h3 id="delivery-history-title" className="text-sm font-semibold text-foreground">Delivery history &amp; provider receipts</h3>
      {resource.phase === "loading" ? (
        <StatusBanner role="status" tone="info" title="Loading delivery history" />
      ) : resource.phase === "unavailable" ? (
        <StatusBanner role="status" tone="warning" title="Delivery history unavailable" detail={resource.detail} />
      ) : resource.data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No durable delivery jobs are retained for this run.</p>
      ) : (
        <div className="overflow-x-auto">
          <TableWorkbench<(typeof resource.data)[number]> tableClassName={"w-full min-w-[68rem] text-left text-sm"} maxVisibleRows={null}  workbenchId="reporting-delivery-history" sourceKey={JSON.stringify(resource.data)} rows={resource.data} columns={[{id:"field-0",label:"Job",exportValue:(delivery)=>delivery.jobId,render:(delivery)=>{return <>
                    <div>{delivery.jobId}</div>
                    <div className="mt-1 text-muted-foreground">release v{delivery.releaseVersion}</div>
                    <div className="mt-1">{delivery.artifactManifestHashSha256}</div>
                  </>;}},
{id:"field-1",label:"Transport",exportValue:(delivery)=>delivery.transportId,render:(delivery)=>{return <>{delivery.transportId}</>;}},
{id:"field-2",label:"Recipient",exportValue:(delivery)=>redactReportingCredentialText(delivery.recipient),render:(delivery)=>{return <>
                    <div>
                      <span className="text-xs text-muted-foreground">{delivery.recipientKind ?? "User"}</span>
                      {" · "}{redactReportingCredentialText(delivery.recipient)}
                    </div>
                    <div className="mt-1 break-all text-xs text-muted-foreground">
                      {redactReportingCredentialText(delivery.destination)}
                    </div>
                  </>;}},
{id:"field-3",label:"State",exportValue:(delivery)=>delivery.state,render:(delivery)=>{return <>
                    <Badge variant={deliveryStateVariant(delivery.state)}>{delivery.state}</Badge>
                    {delivery.lastErrorCode ? <div className="mt-1 text-xs text-danger">{delivery.lastErrorCode}</div> : null}
                    {delivery.lastError ? (
                      <div className="mt-1 text-xs text-danger">
                        {redactReportingCredentialText(delivery.lastError)}
                      </div>
                    ) : null}
                  </>;}},
{id:"field-4",label:"Attempts",exportValue:(delivery)=>`${delivery.attemptCount}/${delivery.maxAttempts}`,render:(delivery)=>{return <>{delivery.attemptCount}/{delivery.maxAttempts}</>;}},
{id:"field-5",label:"Provider reference",exportValue:(delivery)=>redactReportingCredentialText(delivery.providerMessageId ?? ""),render:(delivery)=>{return <>
                    {delivery.providerMessageId
                      ? redactReportingCredentialText(delivery.providerMessageId)
                      : "Pending"}
                  </>;}},
{id:"field-6",label:"Receipts",exportValue:(delivery)=>JSON.stringify(delivery.receipts.map(receipt => ({id:receipt.receiptId,kind:receipt.kind,at:receipt.occurredAtUtc,reference:redactReportingCredentialText(receipt.providerReference ?? ""),detail:redactReportingCredentialText(receipt.detail ?? "")}))),render:(delivery)=>{return <>
                    {delivery.receipts.length > 0 ? (
                      <ul className="space-y-1" aria-label={`Receipts for ${delivery.jobId}`}>
                        {delivery.receipts.map((receipt) => (
                          <li key={receipt.receiptId} className="rounded border border-border/60 px-2 py-1 text-xs">
                            <span className="font-semibold">{receipt.kind}</span> · {formatTimestamp(receipt.occurredAtUtc)}
                            {receipt.providerReference ? (
                              <span className="break-all font-mono">
                                {" · "}{redactReportingCredentialText(receipt.providerReference)}
                              </span>
                            ) : null}
                            {receipt.detail ? (
                              <div className="mt-1 text-muted-foreground">
                                {redactReportingCredentialText(receipt.detail)}
                              </div>
                            ) : null}
                          </li>
                        ))}
                      </ul>
                    ) : "No receipts"}
                  </>;}}]} getRowId={(delivery)=>delivery.jobId} getSearchText={(delivery)=>[delivery.jobId,delivery.transportId,redactReportingCredentialText(delivery.recipient),delivery.state,`${delivery.attemptCount}/${delivery.maxAttempts}`,redactReportingCredentialText(delivery.providerMessageId ?? "")].join(" ")} completePopulation sourceDescription="Complete authorized retained report snapshot for the selected run or series; text follows credential redaction." ariaLabel="Durable report deliveries and provider receipts" caption="Durable report deliveries and provider receipts" emptyText="No retained records returned." />
        </div>
      )}
    </section>
  );
}

function Fact({ label, value, mono = false }: { label: string; value: string; mono?: boolean }) {
  return (
    <div className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
      <dt className="text-xs font-medium text-muted-foreground">{label}</dt>
      <dd className={mono ? "mt-1 break-all font-mono text-xs text-foreground" : "mt-1 break-words text-sm text-foreground"}>
        {redactReportingCredentialText(value)}
      </dd>
    </div>
  );
}

function ValueList({ items, empty, mono = false }: { items: string[]; empty: string; mono?: boolean }) {
  if (items.length === 0) {
    return <p className="mt-2 text-xs text-muted-foreground">{empty}</p>;
  }

  return (
    <ul className="mt-2 space-y-1">
      {items.map((item) => (
        <li
          key={item}
          className={mono
            ? "break-all rounded border border-border/60 px-2 py-1 font-mono text-xs text-muted-foreground"
            : "rounded border border-border/60 px-2 py-1 text-xs text-muted-foreground"}
        >
          {redactReportingCredentialText(item)}
        </li>
      ))}
    </ul>
  );
}

function projectOptionalResult<T>(
  result: PromiseSettledResult<T>,
  fallback: T,
  unavailableDetail: string
): ResourceState<T> {
  if (result.status === "fulfilled") {
    if (result.value === null || result.value === undefined) {
      return { phase: "unavailable", data: fallback, detail: unavailableDetail };
    }
    return { phase: "ready", data: result.value, detail: null };
  }

  return {
    phase: "unavailable",
    data: fallback,
    detail: describeFailure(result.reason, unavailableDetail)
  };
}

function projectDistributionCapabilityResult(
  result: PromiseSettledResult<SecureReportingDistributionCapabilityCatalog>
): ResourceState<SecureReportingDistributionCapabilityCatalog> {
  const unavailableDetail = "The authenticated transport capability catalog is unavailable or malformed. Distribution controls remain disabled.";
  if (result.status === "rejected") {
    return {
      phase: "unavailable",
      data: unavailableDistributionCapabilities,
      detail: describeFailure(result.reason, unavailableDetail)
    };
  }

  const value = result.value;
  if (
    !value
    || typeof value.canQueueDelivery !== "boolean"
    || typeof value.canIssueAccessGrant !== "boolean"
    || typeof value.canRevokeAccessGrant !== "boolean"
    || !Array.isArray(value.transports)
  ) {
    return {
      phase: "unavailable",
      data: unavailableDistributionCapabilities,
      detail: unavailableDetail
    };
  }

  return { phase: "ready", data: value, detail: null };
}

export function resolveServerAction(
  subject: GovernedActionSubject | null | undefined,
  aliases: string[]
): ActionDecision {
  const normalizedAliases = new Set(aliases.map(normalizeToken));
  if (!subject) {
    return { allowed: false, reason: "No authoritative run state is loaded." };
  }

  for (const candidate of subject.actionAvailability) {
    if (!normalizedAliases.has(normalizeToken(candidate.action))) continue;

    if (candidate.expectedVersion !== subject.version) {
      return {
        allowed: false,
        reason: "The server's allowed actions target a different retained version. Refresh before continuing."
      };
    }

    return {
      allowed: candidate.isAllowed,
      reason: candidate.isAllowed
        ? "Authorized by the current server state."
        : candidate.blockedReason?.trim()
          ? redactReportingCredentialText(candidate.blockedReason.trim())
          : "The server did not authorize this command."
    };
  }

  return {
    allowed: false,
    reason: "This command is absent from the server-owned allowed-action list."
  };
}

/**
 * Recipient links may carry the one-time bearer only in the URL fragment. Query strings are
 * suppressed wholesale so legacy ?token= links can never become an operator-visible anchor.
 */
export function safeRecipientAccessUri(value: string | null | undefined): string | null {
  return safeReportingHref(value, { requireOpaqueFragment: true });
}

function describeFailure(error: unknown, fallback: string): string {
  const description = describeApiError(error, fallback);
  return redactReportingCredentialText([description.summary, ...description.details]
    .map((part) => part.trim())
    .filter(Boolean)
    .filter((part, index, all) => all.indexOf(part) === index)
    .join(" "));
}

function isConflict(error: unknown): boolean {
  return Boolean(error && typeof error === "object" && "status" in error && error.status === 409);
}

function parseOptionalPositiveInteger(value: string): number | null {
  if (!value.trim()) return null;
  const parsed = Number(value);
  return Number.isInteger(parsed) && parsed > 0 ? parsed : null;
}

function presentKey(value: string): string {
  const spaced = value
    .replace(/\./g, " · ")
    .replace(/[_-]+/g, " ")
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/\s+/g, " ")
    .trim();
  return spaced ? `${spaced.charAt(0).toUpperCase()}${spaced.slice(1)}` : "Parameter";
}

function formatTimestamp(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? value
    : formatDisplayTimestamp(date);
}

function formatBytes(value: number): string {
  if (!Number.isFinite(value) || value < 0) return VALUE_STATE_LABELS.unavailable;
  if (value < 1024) return `${value} B`;
  if (value < 1024 * 1024) return `${formatDecimal(value / 1024, 1)} KB`;
  return `${formatDecimal(value / (1024 * 1024), 1)} MB`;
}

function presentTransition(from: string | null, to: string | null): string {
  if (from && to) return `${from} → ${to}`;
  if (to) return `Created as ${to}`;
  return "No governance transition";
}

function safeDomId(value: string): string {
  return value.replace(/[^a-zA-Z0-9_-]+/g, "-").slice(0, 80) || "artifact";
}

function normalizeToken(value: string): string {
  return value.trim().toLowerCase().replace(/[^a-z0-9]+/g, "");
}

function governanceStateVariant(state: string): "outline" | "warning" | "success" {
  const normalized = normalizeToken(state);
  if (normalized === "released" || normalized === "approved") return "success";
  if (normalized === "inreview") return "warning";
  return "outline";
}

function executionStateVariant(state: string): "outline" | "warning" | "danger" | "success" {
  const normalized = normalizeToken(state);
  if (normalized === "failed") return "danger";
  if (normalized === "succeeded") return "success";
  if (normalized === "running" || normalized === "queued") return "warning";
  return "outline";
}

function restatementStateVariant(state: string): "outline" | "warning" | "danger" | "success" {
  const normalized = normalizeToken(state);
  if (normalized.includes("reject")) return "danger";
  if (normalized.includes("approve")) return "success";
  if (normalized.includes("pending") || normalized.includes("request")) return "warning";
  return "outline";
}

function deliveryStateVariant(state: string): "outline" | "warning" | "danger" | "success" {
  const normalized = normalizeToken(state);
  if (normalized === "failed" || normalized === "deadlettered") return "danger";
  if (normalized === "delivered" || normalized === "sent") return "success";
  if (normalized === "queued" || normalized === "leased" || normalized === "retrying") return "warning";
  return "outline";
}
