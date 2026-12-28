import { useState } from "react";
import { SecurityIdentityRepair } from "./security-identity-repair";
import { SecurityMasterBulkReview } from "./security-master-bulk-review";
import { RefreshCcw, ShieldCheck } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBadge } from "@/design-system/status";
import { cn } from "@/lib/utils";
import type { useSecurityMasterViewModel } from "@/screens/accounting-screen.view-model";
import { SecurityConflictReview, type SecurityConflictDecision } from "./accounting-security-conflict-review";

/** Open identifier conflicts across every security, each resolved through the reviewed decision dialog. */
export function SecurityMasterConflictsPanel({ securityMaster, onDraftStaged }: {
  securityMaster: ReturnType<typeof useSecurityMasterViewModel>;
  onDraftStaged: () => void;
}) {
  const [reviewFund, setReviewFund] = useState("");
  const [conflictDecision, setConflictDecision] = useState<SecurityConflictDecision | null>(null);
  return (
    <Card className="panel-surface">
      <CardHeader>
        <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
          <div className="min-w-0">
            <CardTitle className="flex flex-wrap items-center gap-2">
              <ShieldCheck className="h-5 w-5 text-primary" />
              Identifier conflicts
              {securityMaster.openConflictCount !== null && securityMaster.openConflictCount > 0 && (
                <StatusBadge status="action" dot={false} label={securityMaster.conflictCountLabel} />
              )}
            </CardTitle>
            <CardDescription className="mt-2">
              Identifier ambiguities detected when multiple providers map the same identifier to different securities.
            </CardDescription>
          </div>
          {securityMaster.conflictRefreshCommand.visible && <Button
            type="button" variant="outline" size="sm"
            busy={securityMaster.conflictRefreshCommand.busy}
            busyLabel={securityMaster.conflictRefreshCommand.busyLabel}
            disabled={securityMaster.conflictRefreshCommand.disabled}
            disabledReason={securityMaster.conflictRefreshCommand.disabledReason}
            aria-label={securityMaster.conflictRefreshCommand.ariaLabel}
            aria-describedby={securityMaster.conflictRefreshCommand.feedbackText ? securityMaster.conflictRefreshCommand.feedbackId : undefined}
            onClick={() => void securityMaster.refreshConflicts()}
            className="shrink-0"
          >
            <RefreshCcw className="h-3.5 w-3.5" aria-hidden="true" />
            {securityMaster.conflictRefreshCommand.label}
          </Button>}
        </div>
      </CardHeader>
      <CardContent>
        {securityMaster.bulkReview && <SecurityMasterBulkReview review={securityMaster.bulkReview} />}
        {securityMaster.conflictRefreshCommand.feedbackText && (
          <p
            id={securityMaster.conflictRefreshCommand.feedbackId}
            role="status"
            className="mb-3 rounded-lg border border-warning/30 bg-warning/10 px-4 py-3 text-sm text-warning"
          >
            {securityMaster.conflictRefreshCommand.feedbackText}
          </p>
        )}
        {securityMaster.conflictsLoading && <p role="status" className="text-sm text-muted-foreground">Loading conflicts…</p>}
        {securityMaster.conflictsErrorText && (
          <div role="alert" className="mb-3 rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            <div>{securityMaster.conflictsErrorText}</div>
            {securityMaster.conflictsErrorDetails.length > 0 && (
              <ul className="mt-2 list-disc pl-5">
                {securityMaster.conflictsErrorDetails.map((detail) => (
                  <li key={detail}>{detail}</li>
                ))}
              </ul>
            )}
          </div>
        )}
        {securityMaster.conflictRows.some(row => row.isOpen && row.conflictKind !== "IdentifierAmbiguity") && (
          securityMaster.repairFundProfileId
            ? <p className="mb-3 break-all text-sm">Review fund · {securityMaster.repairFundProfileId}</p>
            : <label className="mb-3 grid max-w-md gap-1 text-sm">
                <span>Fund profile ID for provider changes</span>
                <Input value={reviewFund} onChange={event => setReviewFund(event.target.value)} />
                <span className="text-xs text-muted-foreground">Needed when a provider value requires a new draft.</span>
              </label>
        )}
        <SecurityConflictReview
          decision={conflictDecision}
          resolve={async (id, action, reason) => {
            const result = await securityMaster.resolveConflict(id, action, reason, reviewFund.trim());
            if (result.ok && result.conflict.pendingRevisionId) onDraftStaged();
            return result;
          }}
          onClose={() => setConflictDecision(null)}
        />
        {securityMaster.conflictActionErrorText && (
          <div role="alert" className="mb-3 rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            <div>{securityMaster.conflictActionErrorText}</div>
            {securityMaster.conflictActionErrorDetails.length > 0 && (
              <ul className="mt-2 list-disc pl-5">
                {securityMaster.conflictActionErrorDetails.map((detail) => (
                  <li key={detail}>{detail}</li>
                ))}
              </ul>
            )}
          </div>
        )}
        {!securityMaster.conflictsLoading && securityMaster.conflicts !== null && !securityMaster.hasConflicts && (
          <p className="text-sm text-muted-foreground">{securityMaster.conflictEmptyText}</p>
        )}
        {securityMaster.hasConflicts && (
          <div className="space-y-3" aria-label={securityMaster.conflictSectionAriaLabel}>
            {securityMaster.conflictRows.map((conflict) => (
              <div
                key={conflict.conflictId}
                role="group"
                aria-label={conflict.ariaLabel}
                className={cn(
                  "rounded-lg border p-4",
                  conflict.statusTone === "warning" ? "border-warning/40 bg-warning/5" : "border-border/60 bg-secondary/20"
                )}
              >
                <div className="flex flex-wrap items-start justify-between gap-3">
                  <div>
                    <div className="flex items-center gap-2">
                      <span className="text-sm font-semibold">{conflict.fieldLabel}</span>
                      <StatusBadge status={conflict.statusTone === "warning" ? "action" : "info"} dot={false} label={conflict.statusLabel} />
                    </div>
                    <div className="mt-2 grid gap-1 text-xs text-muted-foreground">
                      <span><span className="font-semibold text-foreground">Provider A:</span> {conflict.providerASummary}</span>
                      <span><span className="font-semibold text-foreground">Provider B:</span> {conflict.providerBSummary}</span>
                      <span className="font-mono text-xs">{conflict.detectedLabel}</span>
                    </div>
                  </div>
                  {conflict.isOpen && conflict.conflictKind === "IdentifierAmbiguity" && (
                    <SecurityIdentityRepair key={conflict.conflictId + securityMaster.reviewKey} conflict={conflict}
                      fundProfileId={securityMaster.repairFundProfileId} onDraftStaged={onDraftStaged} />
                  )}
                  {conflict.actions.length > 0 && (
                    <div className="flex flex-wrap gap-2">
                      {conflict.actions.map((action) => (
                        <Button
                          key={action.resolution}
                          size="sm"
                          variant={action.variant}
                          disabled={action.disabled}
                          disabledReason={action.disabledReason}
                          aria-label={action.ariaLabel}
                          onClick={() => setConflictDecision({ conflict, action })}
                        >
                          {action.label}
                        </Button>
                      ))}
                    </div>
                  )}
                </div>
                {conflict.resolutionStatusText && (
                  <p role="status" className="mt-3 text-xs text-muted-foreground">{conflict.resolutionStatusText}</p>
                )}
              </div>
            ))}
          </div>
        )}
      </CardContent>
    </Card>
  );
}
