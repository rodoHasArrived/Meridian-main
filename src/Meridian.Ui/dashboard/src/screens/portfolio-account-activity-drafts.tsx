/**
 * Journal drafts from the account's retained activity register. The preview accounts for every retained
 * transaction and all of its cash; creating drafts is a separate, confirmed step bound to that preview.
 * Drafts wait for approval in the manual journal workbench. Nothing is posted from here.
 */
import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  acceptActivityJournalDrafts,
  previewActivityJournalDrafts,
  type ActivityDraftPreview,
  type ActivityDraftRequest,
  type ActivityDraftRow,
  type ExchangeIdentityBasis
} from "@/lib/api/account-activity.api";
import { formatAmountWithCode, formatCount, pluralizeCount } from "@/lib/format";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { ACTIVITY_DRAFT_ACCOUNTS, DRAFT_STATE_LABELS, describeActivityError, draftRequestBlocker, type ActivityDraftForm } from "@/screens/portfolio-account-activity.view-model";
import { ErrorState, IdentityBasisSelect, saveBlob } from "@/screens/portfolio-exchange-shared";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import type { LedgerBook } from "@/types";

type CurrencyControl = ActivityDraftPreview["control"]["currencies"][number];

const cash = (amount: number, currency: string) => formatAmountWithCode(amount, currency);
const currencyColumns: DenseDataTableColumn<CurrencyControl>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (row) => row.currency },
  { id: "effective", label: "Retained cash", numeric: true, render: (row) => cash(row.effective, row.currency) },
  { id: "new", label: "New drafts", numeric: true, render: (row) => cash(row.new, row.currency) },
  { id: "drafted", label: "Already drafted", numeric: true, render: (row) => cash(row.alreadyDrafted, row.currency) },
  { id: "excluded", label: "Left out", numeric: true, render: (row) => cash(row.held + row.correction + row.invalid, row.currency) },
  { id: "outside", label: "Outside dates", numeric: true, render: (row) => cash(row.outsideWindow, row.currency) },
  { id: "unaccounted", label: "Unaccounted", numeric: true, render: (row) => cash(row.unaccounted, row.currency) }
];
const rowColumns: DenseDataTableColumn<ActivityDraftRow>[] = [
  { id: "transaction", label: "Transaction", rowHeader: true, render: (row) => <span className="font-mono">{row.sourceTransactionId}</span> },
  { id: "state", label: "Result", sortValue: (row) => DRAFT_STATE_LABELS[row.state], render: (row) => DRAFT_STATE_LABELS[row.state] },
  { id: "date", label: "Accounting date", render: (row) => row.accountingDate ?? "Not stated" },
  { id: "instrument", label: "Instrument", render: (row) => row.instrumentId ? <span className="font-mono">{row.instrumentId}</span> : "None" },
  { id: "net", label: "Net cash", numeric: true, render: (row) => row.netCashAmount === null ? "Not stated" : cash(row.netCashAmount, row.currency) },
  { id: "reason", label: "Reason", render: (row) => row.findings.map((finding) => finding.message).join(" ") || "None" }
];

export function JournalDraftSection({ sourceSystem, accountId }: { sourceSystem: string; accountId: string }) {
  const [books, setBooks] = useState<LedgerBook[] | null>(null);
  const [booksError, setBooksError] = useState(false);
  const [form, setForm] = useState<ActivityDraftForm>({ ledgerBookId: "", entityId: "", dateBasis: "", identityBasis: "SecurityMasterAsOf", from: "", to: "", accountPaths: {} });
  const [reviewed, setReviewed] = useState<{ request: ActivityDraftRequest; preview: ActivityDraftPreview } | null>(null);
  const [consent, setConsent] = useState(false);
  const [created, setCreated] = useState<number | null>(null);
  const [error, setError] = useState<HoldingsMigrationErrorView | null>(null);
  const [busy, setBusy] = useState<"preview" | "accept" | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    getLedgerBooks({ signal: controller.signal, allowDevelopmentFallback: false })
      .then((result) => { if (!controller.signal.aborted) setBooks(result); })
      .catch(() => { if (!controller.signal.aborted) setBooksError(true); });
    return () => controller.abort();
  }, []);

  const book = books?.find((candidate) => candidate.ledgerBookId === form.ledgerBookId) ?? null;
  const blocker = draftRequestBlocker(form);
  /** Any change makes the review outdated, so it leaves the screen. */
  const change = (next: Partial<ActivityDraftForm>) => { setForm((current) => ({ ...current, ...next })); setReviewed(null); setConsent(false); setCreated(null); setError(null); };

  const preview = async () => {
    if (!book || form.dateBasis === "") return;
    const request: ActivityDraftRequest = {
      sourceSystem, accountId, fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId, entityId: form.entityId.trim(), accountingBasis: book.accountingBasis,
      dateBasis: form.dateBasis, identityBasis: form.identityBasis, from: form.from || null, to: form.to || null,
      accountPaths: Object.fromEntries(Object.entries(form.accountPaths).map(([role, path]) => [role, path.trim()]).filter(([, path]) => path))
    };
    setBusy("preview"); setError(null); setCreated(null); setConsent(false);
    try {
      setReviewed({ request, preview: await previewActivityJournalDrafts(request) });
    } catch (failure) {
      setReviewed(null);
      setError(describeActivityError(failure, "draftPreview"));
    } finally {
      setBusy(null);
    }
  };
  const accept = async () => {
    if (!reviewed) return;
    setBusy("accept"); setError(null);
    try {
      const receipt = await acceptActivityJournalDrafts({ preview: reviewed.request, expectedFingerprint: reviewed.preview.fingerprint, acceptExclusions: consent });
      setCreated(receipt.drafts.createdDrafts.length);
    } catch (failure) {
      setError(describeActivityError(failure, "draftAccept"));
    } finally {
      // After a success the drafts exist; after a failure some may. Either way this review no longer holds.
      setReviewed(null);
      setConsent(false);
      setBusy(null);
    }
  };

  const control = reviewed?.preview.control;
  const excluded = control?.excluded ?? 0;
  const acceptBlocker = !control ? null : !control.isBalanced ? "The totals do not account for every transaction and all of its cash."
    : control.new === 0 ? "There is nothing new to draft." : excluded > 0 && !consent ? "Agree to leave out the excluded transactions first." : null;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Draft journals from retained activity</CardTitle>
        <CardDescription>
          Proposes one journal for each transaction retained for {accountId}. Drafts wait for approval in the manual journal workbench; nothing is posted.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="grid gap-3 sm:grid-cols-3">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="activity-draft-book">Book to draft in</Label>
            <Select id="activity-draft-book" value={form.ledgerBookId} placeholder={books?.length === 0 ? "No ledger books in this scope" : "Choose a book"}
              disabled={busy !== null || !books?.length} onChange={(event) => change({ ledgerBookId: event.target.value })}>
              {(books ?? []).map((candidate) => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{candidate.displayName}</option>)}
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="activity-draft-entity">Legal entity id</Label>
            <Input id="activity-draft-entity" value={form.entityId} disabled={busy !== null} onChange={(event) => change({ entityId: event.target.value })} />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="activity-draft-basis">Accounting date</Label>
            <Select id="activity-draft-basis" value={form.dateBasis} placeholder="State the accounting date" disabled={busy !== null}
              onChange={(event) => change({ dateBasis: event.target.value === "SettlementDate" ? "SettlementDate" : "TradeDate" })}>
              <option value="TradeDate">Trade date</option>
              <option value="SettlementDate">Settlement date</option>
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="activity-draft-from">From (optional)</Label>
            <Input id="activity-draft-from" type="date" value={form.from} disabled={busy !== null} onChange={(event) => change({ from: event.target.value })} />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="activity-draft-to">To (optional)</Label>
            <Input id="activity-draft-to" type="date" value={form.to} disabled={busy !== null} onChange={(event) => change({ to: event.target.value })} />
          </div>
          <IdentityBasisSelect id="activity-draft-identity" value={form.identityBasis} onChange={(identityBasis: ExchangeIdentityBasis) => change({ identityBasis })} />
        </div>
        <fieldset className="grid gap-3 sm:grid-cols-3" disabled={busy !== null}>
          <legend className="mb-2 text-sm font-medium">Accounts in the book&apos;s chart</legend>
          {ACTIVITY_DRAFT_ACCOUNTS.map(({ role, label, help }) => (
            <div key={role} className="flex flex-col gap-1.5">
              <Label htmlFor={`activity-draft-${role}`}>{label}</Label>
              <Input id={`activity-draft-${role}`} value={form.accountPaths[role] ?? ""} aria-describedby={help ? `activity-draft-${role}-help` : undefined}
                onChange={(event) => change({ accountPaths: { ...form.accountPaths, [role]: event.target.value } })} />
              {help ? <p id={`activity-draft-${role}-help`} className="text-xs text-muted-foreground">{help}</p> : null}
            </div>
          ))}
        </fieldset>
        <div>
          <Button size="sm" variant="outline" onClick={() => void preview()} busy={busy === "preview"} busyLabel="Preparing…" disabled={busy !== null || blocker !== null} disabledReason={blocker ?? undefined}>
            Preview drafts
          </Button>
        </div>
        {booksError ? <StatusBanner tone="warning" title="Ledger books could not be loaded" detail="Reload the page to choose a book." /> : null}
        {error ? <ErrorState error={error} /> : null}
        {created !== null ? <StatusBanner role="status" tone="success" title={`Created ${pluralizeCount(created, "journal draft")}`} detail="Review and approve them in the manual journal workbench." /> : null}

        {reviewed && control ? (
          <section aria-label="Draft preview" className="flex flex-col gap-3">
            <StatusBanner role="status" tone={!control.isBalanced ? "danger" : excluded > 0 ? "warning" : "info"}
              title={`${pluralizeCount(control.new, "new draft")}, ${formatCount(control.alreadyDrafted)} already drafted, ${formatCount(excluded)} left out`}
              detail={`${formatCount(control.observations)} retained records: ${formatCount(control.superseded)} superseded, ${formatCount(control.cancelled)} cancelled, ${formatCount(control.outsideWindow)} outside the dates, ${formatCount(control.unaccounted)} unaccounted.`} />
            <DenseDataTable ariaLabel="Draft cash control" caption="Net cash at each stage" rows={control.currencies} getRowId={(row) => row.currency} emptyText="No cash." columns={currencyColumns} />
            <DenseDataTable ariaLabel="Draft transactions" caption="Every transaction in the window" rows={reviewed.preview.rows} getRowId={(row) => row.sourceTransactionId} emptyText="No transactions in the window." columns={rowColumns} />
            {reviewed.preview.draftsToReview.length > 0 ? (
              <StatusBanner tone="warning" title={`${pluralizeCount(reviewed.preview.draftsToReview.length, "existing draft")} no longer matches the retained activity`}
                detail={reviewed.preview.draftsToReview.map((draft) => `${draft.sourceTransactionId} (${draft.draftStatus}): ${draft.reason}`).join(" ")} />
            ) : null}
            {excluded > 0 ? (
              <div className="flex flex-wrap items-center gap-3">
                <Label htmlFor="activity-draft-consent" className="flex items-center gap-2">
                  <Checkbox id="activity-draft-consent" checked={consent} disabled={busy !== null} onCheckedChange={(checked) => setConsent(checked)} />
                  {`Leave ${pluralizeCount(excluded, "transaction")} out of the ledger`}
                </Label>
                <Button size="sm" variant="outline" onClick={() => saveBlob(new Blob([reviewed.preview.exclusionsCsv], { type: "text/csv;charset=utf-8" }), `activity-exclusions-${accountId}.csv`)}>Download reasons</Button>
              </div>
            ) : null}
            <div>
              <Button size="sm" onClick={() => void accept()} busy={busy === "accept"} busyLabel="Creating…" disabled={busy !== null || acceptBlocker !== null} disabledReason={acceptBlocker ?? undefined}>
                {`Create ${pluralizeCount(control.new, "draft")}`}
              </Button>
            </div>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
