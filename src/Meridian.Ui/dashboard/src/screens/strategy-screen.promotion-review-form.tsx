import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import type { PromotionDisclosure } from "@/types";
import {
  toggleAcknowledgement,
  type PromotionItemReviewDraft,
  type PromotionReviewBlocker,
  type PromotionReviewDraft,
  type StrategyPromotionApprovalFormState
} from "@/screens/strategy-screen.promotion-review";

/** What the evaluation found beside the policy result. Warnings are acknowledged one by one. */
export function PromotionDisclosureList({ disclosures, acknowledged, onAcknowledge, disabledReason = null }: {
  disclosures: PromotionDisclosure[];
  acknowledged: string[];
  onAcknowledge: (id: string, checked: boolean) => void;
  disabledReason?: string | null;
}) {
  if (disclosures.length === 0) return null;
  return (
    <ul aria-label="What to know before approving" className="space-y-3 text-xs">
      {disclosures.map((disclosure) => (
        <li key={disclosure.id} className="space-y-1">
          <p className={disclosure.severity === "warning" ? "font-semibold text-warning" : "font-semibold"}>{disclosure.title}</p>
          <p className="text-muted-foreground">{disclosure.detail}</p>
          {disclosure.requiresAcknowledgement ? (
            <Checkbox
              label={<span className="text-xs">I have taken this into account</span>}
              aria-label={`I have taken this into account: ${disclosure.title}`}
              checked={acknowledged.includes(disclosure.id)}
              disabled={disabledReason !== null}
              title={disabledReason ?? undefined}
              onCheckedChange={(checked) => onAcknowledge(disclosure.id, checked)}
            />
          ) : null}
        </li>
      ))}
    </ul>
  );
}

export function PromotionReviewBlockers({ blockers }: { blockers: PromotionReviewBlocker[] }) {
  if (blockers.length === 0) return null;
  return (
    <ul aria-label="Why this run cannot be approved" className="space-y-2 text-sm text-danger">
      {blockers.map((blocker) => (
        <li key={blocker.id}>
          {blocker.text}
          {blocker.action ? <> <Link className="font-semibold underline" to={blocker.action.href}>{blocker.action.label}</Link></> : null}
        </li>
      ))}
    </ul>
  );
}

export function PromotionReviewForm({ form, onChange, onSubmit, onCancel }: {
  form: StrategyPromotionApprovalFormState;
  onChange: (update: (draft: PromotionReviewDraft) => PromotionReviewDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}) {
  const locked = form.lockedReason !== null;
  const updateItem = (item: string, change: Partial<PromotionItemReviewDraft>) => onChange((draft) => ({
    ...draft,
    items: { ...draft.items, [item]: { ...(draft.items[item] ?? { confirmed: false, evidenceReference: "", note: "" }), ...change } }
  }));
  return (
    <form
      className="space-y-4"
      onSubmit={(event) => { event.preventDefault(); onSubmit(); }}
      aria-label="Paper promotion approval"
      noValidate
    >
      <PromotionDisclosureList
        disclosures={form.disclosures}
        acknowledged={form.disclosures.filter((disclosure) => disclosure.acknowledged).map((disclosure) => disclosure.id)}
        disabledReason={form.lockedReason}
        onAcknowledge={(id, checked) => onChange((draft) => ({
          ...draft, acknowledgedDisclosures: toggleAcknowledgement(draft.acknowledgedDisclosures, id, checked)
        }))}
      />
      <fieldset disabled={locked} title={form.lockedReason ?? undefined} className="divide-y divide-border/60">
        <legend className="text-sm font-semibold">Confirm each check</legend>
        {form.items.map((item) => (
          <div key={item.item} className="grid gap-2 py-3 md:grid-cols-[minmax(0,1.4fr)_minmax(0,1fr)_minmax(0,1fr)] md:items-start">
            <Checkbox
              label={item.label}
              hint={item.question}
              aria-label={`Confirm ${item.label}`}
              checked={item.confirmed}
              disabled={locked}
              onCheckedChange={(confirmed) => updateItem(item.item, { confirmed })}
            />
            {form.evidenceOptions.length > 1 ? (
              <Select
                aria-label={`Evidence for ${item.label}`}
                placeholder="Choose evidence"
                value={item.evidenceReference}
                onChange={(event) => updateItem(item.item, { evidenceReference: event.target.value })}
              >
                {form.evidenceOptions.map((reference) => <option key={reference} value={reference}>{reference}</option>)}
              </Select>
            ) : <p className="break-all font-mono text-xs text-muted-foreground">{item.evidenceReference}</p>}
            <TextArea
              rows={1}
              aria-label={`Note on ${item.label}`}
              placeholder="What you checked (optional)"
              value={item.note}
              onChange={(event) => updateItem(item.item, { note: event.target.value })}
            />
          </div>
        ))}
      </fieldset>
      <div className="grid gap-3 md:grid-cols-2">
        <TextArea
          rows={3}
          label="Why this strategy should start paper trading"
          required
          disabled={locked}
          value={form.rationale}
          onChange={(event) => onChange((draft) => ({ ...draft, rationale: event.target.value }))}
        />
        <TextArea
          rows={3}
          label="Other notes (optional)"
          disabled={locked}
          value={form.reviewNotes}
          onChange={(event) => onChange((draft) => ({ ...draft, reviewNotes: event.target.value }))}
        />
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <Button type="submit" size="sm" disabled={!form.canSubmit} disabledReason={form.disabledReason} aria-label={form.submitAriaLabel}>
          {form.submitLabel}
        </Button>
        <Button
          type="button" size="sm" variant="ghost" onClick={onCancel}
          disabled={form.cancelDisabled} disabledReason={form.cancelDisabledReason} aria-label={form.cancelAriaLabel}
        >
          {form.cancelLabel}
        </Button>
      </div>
    </form>
  );
}
