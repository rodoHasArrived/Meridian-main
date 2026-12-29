import { AlertTriangle, CheckCircle, XCircle } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { FieldSupportText, joinDescribedByIds } from "@/components/ui/field-support";
import { cn } from "@/lib/utils";
import { pluralizeCount } from "@/lib/format";
import type { KillSwitchSweepFailure } from "@/types";
import { StrategyInterventionPreviewPanel } from "./trading-screen.intervention-preview.view";
import { ActionReasonForm, takesReason } from "./trading-screen.action-reason";
import type { TradingConfirmViewModel } from "./trading-screen.view-model";

function RemainingOrders({ orders }: { orders: KillSwitchSweepFailure[] }) {
  return orders.length ? (
    <ul aria-label="Orders still working after cancellation" tabIndex={0} className="max-h-48 overflow-auto text-xs">
      {orders.map((order, i) => (
        <li key={i} className="break-words py-1">
          <span className="font-mono">{order.orderId}</span>{order.symbol && ` · ${order.symbol}`} — {order.reason}
        </li>
      ))}
    </ul>
  ) : null;
}

export function ConfirmActionDialog({ vm }: { vm: TradingConfirmViewModel }) {
  const isSuccess = vm.resultPanel?.tone === "success";
  const orderIds = vm.state.cancelAllPreview?.orderIds;
  const recovery = vm.resultPanel?.cancellation;

  return (
    <Dialog open={vm.open} onOpenChange={(open) => { if (!open) vm.closeConfirm(); }}>
      <DialogContent
        className={vm.state.interventionPreview || vm.state.action?.kind === "cancel-all" ? "sm:max-w-2xl" : "sm:max-w-md"}
        aria-labelledby={vm.dialogTitleId}
        aria-describedby={vm.dialogDescriptionId}
      >
        <DialogHeader>
          <DialogTitle id={vm.dialogTitleId}>{vm.title}</DialogTitle>
          <DialogDescription id={vm.dialogDescriptionId}>{vm.description}</DialogDescription>
        </DialogHeader>
        <span className="sr-only" aria-live="polite">{recovery || vm.errorPanel ? null : vm.statusAnnouncement}</span>

        {!vm.isCompleted && orderIds?.length ? (
          <details className="border-y border-border py-2 text-sm">
            <summary className="cursor-pointer">Review {pluralizeCount(orderIds.length, "open order")}</summary>
            <ul className="mt-2 max-h-48 overflow-auto" aria-label="OMS open orders at review" tabIndex={0}>
              {orderIds.map((orderId) => <li key={orderId} className="font-mono text-xs">{orderId}</li>)}
            </ul>
          </details>
        ) : null}
        {vm.state.interventionPreview && !vm.isCompleted ? <StrategyInterventionPreviewPanel load={vm.state.interventionPreview} /> : null}

        {vm.errorPanel && (
          <div role="alert" aria-label={vm.errorPanel.ariaLabel} className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger flex items-center gap-2">
            <XCircle className="h-4 w-4 shrink-0" />
            {vm.errorPanel.text}
          </div>
        )}

        {vm.resultPanel && (
          <div
            role="status"
            aria-label={vm.resultPanel.ariaLabel}
            className={cn(
              "rounded-lg border px-4 py-3 text-sm flex flex-col gap-1",
              isSuccess
                ? "border-success/30 bg-success/10 text-foreground"
                : "border-warning/30 bg-warning/10 text-foreground"
            )}
          >
            <div className="flex items-center gap-2">
              {isSuccess ? (
                <CheckCircle className="h-4 w-4 shrink-0" />
              ) : (
                <AlertTriangle className="h-4 w-4 shrink-0" />
              )}
              <span className="font-semibold">{vm.resultPanel.status}</span>
            </div>
            <p>{vm.resultPanel.message}</p>
            {recovery ? (
              <>
                <p>Server outcome: {recovery.outcome}</p>
                <p>{recovery.broker}</p>
                {recovery.population && <p>{recovery.population}</p>}
                <p>{recovery.remaining}</p>
                <RemainingOrders orders={recovery.survivors} />
                {recovery.nextStep && <p className="font-medium">{recovery.nextStep}</p>}
                {recovery.evidenceWarning && <p>{recovery.evidenceWarning}</p>}
                {recovery.incidentId && <p className="break-all text-xs">Incident ID: {recovery.incidentId}</p>}
              </>
            ) : (
              <>
                {vm.state.result?.brokerViewUnavailable ? <p>The broker open book could not be verified. Review broker state before relying on the cancellation outcome.</p> : null}
                <RemainingOrders orders={vm.state.result?.stillWorking ?? []} />
              </>
            )}
            <p className="mt-1 break-all font-mono text-xs">Action ID: {vm.resultPanel.actionId}</p>
          </div>
        )}

        {vm.state.refreshWarning && <p role="alert" className="text-sm text-warning">{vm.state.refreshWarning}</p>}

        {!vm.isCompleted && (
          <div className="space-y-3 pt-2">
            <div className="rounded-md border border-border/70 bg-secondary/20 px-3 py-2">
              <Checkbox
                id={vm.acknowledgement.id}
                className="text-sm"
                aria-labelledby={`${vm.acknowledgement.id}-label`}
                checked={vm.acknowledgement.checked}
                disabled={vm.acknowledgement.disabled}
                onCheckedChange={vm.setReviewAcknowledged}
                aria-describedby={joinDescribedByIds(
                  `${vm.acknowledgement.id}-description`,
                  `${vm.acknowledgement.id}-disabled-reason`
                )}
                label={(
                  <>
                <span id={`${vm.acknowledgement.id}-label`} className="block font-medium text-foreground">{vm.acknowledgement.label}</span>
                <span id={`${vm.acknowledgement.id}-description`} className="mt-1 block text-xs leading-5 text-muted-foreground">
                  {vm.acknowledgement.description}
                </span>
                <FieldSupportText
                  disabledReason={vm.acknowledgement.disabledReason}
                  disabledReasonId={`${vm.acknowledgement.id}-disabled-reason`}
                  disabledReasonClassName="mt-1 block"
                />
                  </>
                )}
              />
            </div>
            <div className="panel-action-zone">
              <Button variant="outline" onClick={vm.closeConfirm} disabled={!vm.canClose}>
                {vm.cancelButtonLabel}
              </Button>
              <Button
                variant={vm.confirmButtonVariant}
                onClick={() => { void vm.executeConfirm(); }}
                disabled={!vm.canConfirm}
                disabledReason={vm.confirmDisabledReason}
                aria-label={vm.confirmAriaLabel}
              >
                {vm.confirmButtonLabel}
              </Button>
            </div>
          </div>
        )}

        {vm.isCompleted && vm.state.result && takesReason(vm.state.result.status)
          && (vm.state.action?.kind === "open-circuit-breaker" || vm.state.action?.kind === "close-position") ? (
          <ActionReasonForm key={vm.state.result.actionId} actionId={vm.state.result.actionId} status={vm.state.result.status} />
        ) : null}
        {vm.isCompleted && (
          <div className="panel-action-zone pt-2">
            <Button variant="outline" onClick={vm.closeConfirm} aria-label={vm.closeAriaLabel}>
              {vm.closeButtonLabel}
            </Button>
          </div>
        )}
      </DialogContent>
    </Dialog>
  );
}
