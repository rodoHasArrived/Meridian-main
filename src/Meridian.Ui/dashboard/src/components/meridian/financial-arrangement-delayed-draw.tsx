import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { ArrangementCommitmentPeriod, ArrangementCommitmentUtilization } from "@/types/financial-arrangement.types";

/** One editable draw; values stay as typed until the server validates them. */
export interface ArrangementDrawDraft { date: string; amount: string }

/** One editable commitment reduction. */
export interface ArrangementReductionDraft { date: string; amount: string; reason: string }

export interface ArrangementDelayedDrawDraft {
  /** All optional so drafts built before delayed draws existed stay assignable. */
  commitmentTerminationDate?: string;
  draws?: ArrangementDrawDraft[];
  reductions?: ArrangementReductionDraft[];
  commitmentFeeRate?: string;
  /** Percent-style fees charged on each draw and each reduction, on its own date. */
  drawFeeRate?: string;
  cancellationFeeRate?: string;
}

/** Commitment termination, dated draws and the fee on what remains undrawn. */
export function ArrangementDrawFields({ draft, currency, rateUnit, onChange }: {
  draft: ArrangementDelayedDrawDraft;
  currency: string;
  rateUnit: string;
  onChange: (change: ArrangementDelayedDrawDraft) => void;
}) {
  const draws = draft.draws ?? [];
  const reductions = draft.reductions ?? [];
  const updateReduction = (index: number, change: Partial<ArrangementReductionDraft>) =>
    onChange({ reductions: reductions.map((row, i) => (i === index ? { ...row, ...change } : row)) });
  const updateDraw = (index: number, change: Partial<ArrangementDrawDraft>) =>
    onChange({ draws: draws.map((row, i) => (i === index ? { ...row, ...change } : row)) });
  return (
    <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4" aria-label="Commitment and draws">
      <legend>Commitment and draws</legend>
      <p className="text-muted-foreground">
        List each assumed draw in {currency || "the arrangement currency"}. Drawing is the borrower’s choice, so these are assumptions, not obligations.
        Interest starts on each draw date. Amounts not drawn expire on the termination date, and repaid principal cannot be drawn again.
      </p>
      <div className="grid gap-2 md:grid-cols-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Commitment termination date
          <Input aria-label="Commitment termination date" type="date" required value={draft.commitmentTerminationDate ?? ""}
            onChange={(e) => onChange({ commitmentTerminationDate: e.target.value })} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Annual commitment fee on undrawn amount ({rateUnit}, optional)
          <Input aria-label="Commitment fee rate" value={draft.commitmentFeeRate ?? ""} onChange={(e) => onChange({ commitmentFeeRate: e.target.value })} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Fee on each draw, of the amount drawn ({rateUnit}, optional)
          <Input aria-label="Draw fee rate" value={draft.drawFeeRate ?? ""} onChange={(e) => onChange({ drawFeeRate: e.target.value })} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Fee on each reduction, of the amount cancelled ({rateUnit}, optional)
          <Input aria-label="Cancellation fee rate" value={draft.cancellationFeeRate ?? ""} onChange={(e) => onChange({ cancellationFeeRate: e.target.value })} />
        </label>
      </div>
      {draws.map((row, index) => (
        <div key={index} className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Draw {index + 1} date
            <Input aria-label={`Draw ${index + 1} date`} type="date" required value={row.date} onChange={(e) => updateDraw(index, { date: e.target.value })} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Draw {index + 1} amount
            <Input aria-label={`Draw ${index + 1} amount`} required placeholder="400000" value={row.amount} onChange={(e) => updateDraw(index, { amount: e.target.value })} />
          </label>
          <Button type="button" size="sm" variant="ghost" aria-label={`Remove draw ${index + 1}`}
            onClick={() => onChange({ draws: draws.filter((_, i) => i !== index) })}>Remove</Button>
        </div>
      ))}
      <Button type="button" size="sm" variant="outline" className="w-fit" disabled={draws.length >= 1200}
        onClick={() => onChange({ draws: [...draws, { date: "", amount: "" }] })}>Add draw</Button>
      {reductions.map((row, index) => (
        <div key={index} className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Reduction {index + 1} date
            <Input aria-label={`Reduction ${index + 1} date`} type="date" required value={row.date} onChange={(e) => updateReduction(index, { date: e.target.value })} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Reduction {index + 1} amount
            <Input aria-label={`Reduction ${index + 1} amount`} required placeholder="200000" value={row.amount} onChange={(e) => updateReduction(index, { amount: e.target.value })} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Reduction {index + 1} reason
            <Input aria-label={`Reduction ${index + 1} reason`} required placeholder="e.g. borrower cancellation notice" value={row.reason} onChange={(e) => updateReduction(index, { reason: e.target.value })} />
          </label>
          <Button type="button" size="sm" variant="ghost" aria-label={`Remove reduction ${index + 1}`}
            onClick={() => onChange({ reductions: reductions.filter((_, i) => i !== index) })}>Remove</Button>
        </div>
      ))}
      <Button type="button" size="sm" variant="outline" className="w-fit" disabled={reductions.length >= 1200}
        onClick={() => onChange({ reductions: [...reductions, { date: "", amount: "", reason: "" }] })}>Add commitment reduction</Button>
      <p className="text-muted-foreground">
        A reduction permanently cancels undrawn commitment and lowers any commitment fee from its date. It repays nothing and moves no cash apart from any fee on it. Commitment that expires is not charged that fee.
      </p>
    </fieldset>
  );
}

/** Where the commitment goes in each accrual period, exactly as the server reconciled it. */
export function ArrangementCommitmentTable({ commitment, currency }: { commitment: ArrangementCommitmentUtilization; currency: string }) {
  const hasReductions = commitment.totalCancelled != null;
  return (
    <div className="grid gap-1">
      <p aria-label="Commitment summary">
        Commitment {bondDecimalText(commitment.commitment)} {currency}: {bondDecimalText(commitment.totalDrawn)} drawn,{hasReductions ? ` ${bondDecimalText(commitment.totalCancelled)} cancelled,` : ""} {bondDecimalText(commitment.expiredUndrawn)} expires
        undrawn on {commitment.commitmentTerminationDate}. Draws are proceeds and are not part of net payments.
      </p>
      <DenseDataTable rows={commitment.periods} getRowId={(row) => row.periodId} caption={null}
        ariaLabel="Commitment by accrual period" emptyText="No commitment periods."
        columns={[
          { id: "period", label: "Accrual period", render: (row) => `${row.accrualStart} to ${row.accrualEnd}` },
          { id: "opening", label: "Opening undrawn", align: "right", render: (row) => bondDecimalText(row.openingUndrawn) },
          { id: "drawn", label: "Drawn", align: "right", render: (row) => bondDecimalText(row.drawn) },
          ...(hasReductions ? [{ id: "cancelled", label: "Cancelled", align: "right" as const, render: (row: ArrangementCommitmentPeriod) => bondDecimalText(row.cancelled ?? "0") }] : []),
          { id: "expired", label: "Expired", align: "right", render: (row) => bondDecimalText(row.expired) },
          { id: "closing", label: "Closing undrawn", align: "right", render: (row) => bondDecimalText(row.closingUndrawn) }
        ]} />
    </div>
  );
}
