/**
 * Accounting → Trial balance file: reconcile any external general ledger from a CSV or Excel trial balance.
 *
 *   1. Choose the ledger book, the file and how to read it. Previewing changes nothing.
 *   2. Accept exactly what was previewed. It is kept as evidence; nothing is posted.
 *   3. Compare it with posted balances, and pair accounts that do not share a code.
 *   4. Return to earlier files, or export Meridian's own trial balance in the same format.
 *
 * The URL keeps only the ledger book. Opening a saved link reads the current comparison and the
 * accepted files; it never accepts or certifies anything.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import {
  acceptTrialBalanceFile,
  exportMeridianTrialBalance,
  inspectTrialBalanceFile,
  listTrialBalanceFileReceipts,
  listTrialBalanceMappings,
  previewTrialBalanceFile,
  reconcileTrialBalanceFile,
  type TrialBalanceBalanceScope,
  type TrialBalanceFileCurrencyTotal,
  type TrialBalanceFileExport,
  type TrialBalanceFileIssue,
  type TrialBalanceFilePreview,
  type TrialBalanceFileReceipt,
  type TrialBalanceFileRequest,
  type TrialBalanceFileRow,
  type TrialBalanceSignConvention
} from "@/lib/api/trial-balance-file.api";
import { isApiError } from "@/lib/api-errors";
import { readFileBase64 } from "@/lib/file-base64";
import { formatCurrencyAmount, formatTimestamp, pluralizeCount } from "@/lib/format";
import type { LedgerColumnSuggestion } from "@/lib/journal-file-import-api";
import { getLedgerBooks, getLedgerPeriods } from "@/lib/ledger-reports-api";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { TrialBalanceMappingSection } from "@/screens/accounting-trial-balance-file-mapping";
import {
  BALANCE_SCOPE_LABELS,
  CLASSIFICATION_TEXT,
  EMPTY_TRIAL_BALANCE_FORM,
  SIGN_CONVENTION_LABELS,
  buildComparisonView,
  buildTrialBalanceRequest,
  describeTrialBalanceError,
  exportBlocker,
  fiscalYearInputs,
  fiscalYearWarning,
  formFromReceipt,
  previewBlocker,
  readTrialBalanceFile,
  resolvedColumn,
  trialBalanceFields,
  type ComparisonRowView,
  type TrialBalanceError,
  type TrialBalanceForm
} from "@/screens/accounting-trial-balance-file.view-model";
import { ColumnSuggestion } from "@/screens/ledger-column-suggestion";
import { suggestHeaders } from "@/screens/portfolio-account-activity.view-model";
import { Field, saveBlob } from "@/screens/portfolio-exchange-shared";
import type { AccountingSystemReconciliationSummary, ExternalGlMappingProfile, LedgerBook, LedgerPeriod } from "@/types";

type Load<T> = { state: "loading" } | { state: "ready"; data: T } | { state: "error"; error: TrialBalanceError };

export function AccountingTrialBalanceFileScreen() {
  const [search, setSearch] = useSearchParams();
  const bookId = search.get("ledgerBookId")?.trim() ?? "";
  const [books, setBooks] = useState<Load<LedgerBook[]>>({ state: "loading" });

  const readBooks = useCallback(async (signal?: AbortSignal) => {
    setBooks({ state: "loading" });
    try {
      const data = await getLedgerBooks({ signal, allowDevelopmentFallback: false });
      if (!signal?.aborted) setBooks({ state: "ready", data });
    } catch (error) {
      if (!signal?.aborted) setBooks({ state: "error", error: describeTrialBalanceError(error, "books") });
    }
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    void readBooks(controller.signal);
    return () => controller.abort();
  }, [readBooks]);

  const book = books.state === "ready" ? books.data.find((candidate) => candidate.ledgerBookId === bookId) ?? null : null;
  const chooseBook = (next: string) => setSearch((current) => {
    const params = new URLSearchParams(current);
    params.set("ledgerBookId", next);
    return params;
  }, { replace: true });

  return (
    <section className="flex flex-col gap-4" aria-labelledby="trial-balance-file-heading">
      <PageHeading
        id="trial-balance-file-heading"
        title="Trial balance file"
        purpose="Compare a trial balance from any general ledger or administrator with the balances posted in Meridian. Nothing here posts or changes a journal."
      />
      {books.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading ledger books" /> : null}
      {books.state === "error" ? <Failure error={books.error} onRetry={() => void readBooks()} /> : null}
      {books.state === "ready" ? (
        <Card>
          <CardHeader>
            <CardTitle>Ledger book</CardTitle>
            <CardDescription>The Meridian book whose posted balances the file is compared with.</CardDescription>
          </CardHeader>
          <CardContent className="flex flex-col gap-3">
            {books.data.length === 0 ? (
              <StatusBanner tone="info" title="There are no ledger books in this company"
                detail={<>Create one in <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.accountingConfigure}>Configure</Link>, then return here.</>} />
            ) : (
              <div className="flex max-w-md flex-col gap-1.5">
                <Label htmlFor="tb-book">Ledger book</Label>
                <Select id="tb-book" value={book?.ledgerBookId ?? ""} placeholder="Choose a book" onChange={(event) => chooseBook(event.target.value)}>
                  {books.data.map((candidate) => (
                    <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{`${candidate.displayName} (${candidate.baseCurrency}, ${candidate.fundProfileId})`}</option>
                  ))}
                </Select>
              </div>
            )}
            {bookId && !book && books.data.length > 0 ? (
              <StatusBanner tone="warning" title="The linked ledger book is not available" detail="It does not exist in this company, or you cannot read it. Choose another book." />
            ) : null}
          </CardContent>
        </Card>
      ) : null}
      {book ? <TrialBalanceBook key={book.ledgerBookId} book={book} /> : null}
    </section>
  );
}

interface Comparison {
  receipts: TrialBalanceFileReceipt[];
  /** Null when no file has been accepted. */
  result: { reconciliation: AccountingSystemReconciliationSummary | null; error: TrialBalanceError | null } | null;
  mappings: ExternalGlMappingProfile[] | null;
}

/** Everything for one book. The parent remounts it when the book changes, so no state crosses books. */
function TrialBalanceBook({ book }: { book: LedgerBook }) {
  const scope = { fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId };
  const { fundProfileId, ledgerBookId } = scope;
  const [comparison, setComparison] = useState<Load<Comparison>>({ state: "loading" });
  const [revision, setRevision] = useState(0);
  const [periods, setPeriods] = useState<LedgerPeriod[]>([]);
  const [form, setForm] = useState<TrialBalanceForm>(EMPTY_TRIAL_BALANCE_FORM);
  const [reused, setReused] = useState(false);
  const request = useRef<AbortController | null>(null);
  const formTouched = useRef(false);

  const readComparison = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    const { signal } = controller;
    const target = { fundProfileId, ledgerBookId };
    setComparison({ state: "loading" });
    try {
      const receipts = await listTrialBalanceFileReceipts(target, { signal });
      let result: Comparison["result"] = null;
      let mappings: Comparison["mappings"] = null;
      if (receipts.length > 0) {
        // The pairings stay editable when the comparison fails, because a bad pairing can be the reason.
        const [compared, profiles] = await Promise.allSettled([reconcileTrialBalanceFile(target, { signal }), listTrialBalanceMappings(target, { signal })]);
        result = compared.status === "fulfilled"
          ? { reconciliation: compared.value, error: null }
          : { reconciliation: null, error: describeTrialBalanceError(compared.reason, "compare") };
        mappings = profiles.status === "fulfilled" ? profiles.value : null;
      }
      if (signal.aborted) return;
      setComparison({ state: "ready", data: { receipts, result, mappings } });
      setRevision((current) => current + 1);
      if (!formTouched.current && receipts.length > 0) {
        formTouched.current = true;
        setForm(formFromReceipt(receipts[0]));
        setReused(true);
      }
    } catch (error) {
      if (!signal.aborted) setComparison({ state: "error", error: describeTrialBalanceError(error, "receipts") });
    }
  }, [fundProfileId, ledgerBookId]);

  useEffect(() => {
    void readComparison();
    return () => request.current?.abort();
  }, [readComparison]);
  useEffect(() => {
    const controller = new AbortController();
    // Periods only save typing; the dates can always be entered by hand.
    getLedgerPeriods({ ledgerBookId }, { signal: controller.signal, allowDevelopmentFallback: false })
      .then((data) => { if (!controller.signal.aborted) setPeriods(data); }, () => undefined);
    return () => controller.abort();
  }, [ledgerBookId]);

  const updateForm = (patch: Partial<TrialBalanceForm>) => {
    formTouched.current = true;
    setForm((current) => ({ ...current, ...patch }));
  };
  const data = comparison.state === "ready" ? comparison.data : null;
  const current = data?.receipts[0] ?? null;

  return (
    <>
      <ImportSection scope={scope} form={form} reused={reused} periods={periods} onChange={updateForm} onAccepted={() => void readComparison()} />
      {comparison.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading accepted files and the current comparison" /> : null}
      {comparison.state === "error" ? <Failure error={comparison.error} onRetry={() => void readComparison()} /> : null}
      {data && !current ? (
        <StatusBanner tone="info" title="No file has been accepted for this book" detail="Preview and accept a file to see the comparison." />
      ) : null}
      {data?.result && current ? (
        <>
          <ComparisonSection receipt={current} result={data.result} onRetry={() => void readComparison()} />
          {data.mappings ? (
            <TrialBalanceMappingSection key={revision} scope={scope} profiles={data.mappings} fileRows={current.rows}
              reconciliation={data.result.reconciliation} onCertified={() => void readComparison()} />
          ) : (
            <StatusBanner tone="warning" title="Account pairings could not be loaded" detail="The comparison above is still current. Reload the page to edit pairings." />
          )}
        </>
      ) : null}
      {data && data.receipts.length > 0 ? <ReceiptsSection receipts={data.receipts} /> : null}
      <ExportSection scope={scope} form={form} />
    </>
  );
}

function Failure({ error, onRetry }: { error: TrialBalanceError; onRetry?: () => void }) {
  return (
    <>
      <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} />
      {error.retryable && onRetry ? <div><Button size="sm" variant="outline" onClick={onRetry}>Try again</Button></div> : null}
    </>
  );
}

const totalColumns: DenseDataTableColumn<TrialBalanceFileCurrencyTotal>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (total) => total.currency },
  { id: "accounts", label: "Accounts", numeric: true, render: (total) => total.rowCount },
  { id: "debit", label: "Debits", numeric: true, render: (total) => formatCurrencyAmount(total.debit, total.currency) },
  { id: "credit", label: "Credits", numeric: true, render: (total) => formatCurrencyAmount(total.credit, total.currency) },
  { id: "difference", label: "Difference", numeric: true, render: (total) => formatCurrencyAmount(total.difference, total.currency) }
];

const fileRowColumns: DenseDataTableColumn<TrialBalanceFileRow>[] = [
  { id: "code", label: "Account", rowHeader: true, render: (row) => <span className="font-mono">{row.accountCode}</span> },
  { id: "name", label: "Name", render: (row) => row.accountName },
  { id: "type", label: "Type", render: (row) => row.accountType },
  { id: "currency", label: "Currency", render: (row) => row.currency },
  { id: "debit", label: "Debit", numeric: true, render: (row) => formatCurrencyAmount(row.debit, row.currency) },
  { id: "credit", label: "Credit", numeric: true, render: (row) => formatCurrencyAmount(row.credit, row.currency) }
];

const issueColumns: DenseDataTableColumn<TrialBalanceFileIssue & { id: string }>[] = [
  { id: "row", label: "Row", rowHeader: true, render: (issue) => issue.rowNumber ?? "File" },
  { id: "severity", label: "Severity", render: (issue) => <StatusBadge status={issue.severity} label={issue.severity === "Error" ? "Must fix" : "Check"} /> },
  { id: "message", label: "Finding", render: (issue) => issue.message },
  { id: "field", label: "Field", render: (issue) => issue.field ? <span className="font-mono">{issue.field}</span> : "" }
];

function ImportSection({ scope, form, reused, periods, onChange, onAccepted }: {
  scope: { fundProfileId: string; ledgerBookId: string };
  form: TrialBalanceForm;
  reused: boolean;
  periods: LedgerPeriod[];
  onChange: (patch: Partial<TrialBalanceForm>) => void;
  onAccepted: () => void;
}) {
  const [file, setFile] = useState<{ name: string; content: string; workbookBase64?: string; headers: string[]; suggestions?: LedgerColumnSuggestion[] } | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [preview, setPreview] = useState<{ request: TrialBalanceFileRequest; result: TrialBalanceFilePreview } | null>(null);
  const [accepted, setAccepted] = useState<{ receipt: TrialBalanceFileReceipt; alreadyAccepted: boolean } | null>(null);
  const [error, setError] = useState<TrialBalanceError | null>(null);
  const [busy, setBusy] = useState<"preview" | "accept" | null>(null);
  const reading = useRef(0);

  const headers = file?.headers ?? null;
  const blocker = previewBlocker(form, headers);
  const yearWarning = fiscalYearWarning(form);
  // A preview speaks only for the reading it was made with, so any change withdraws it.
  const withdraw = () => { setPreview(null); setAccepted(null); setError(null); };
  const change = (patch: Partial<TrialBalanceForm>) => { withdraw(); onChange(patch); };

  const chooseFile = async (next: File | undefined) => {
    const attempt = ++reading.current;
    withdraw();
    setFile(null);
    setFileError(null);
    if (!next) return;
    try {
      const result = await readTrialBalanceFile(next);
      if (reading.current !== attempt) return;
      if ("error" in result) {
        setFileError(result.error);
        return;
      }
      if (!result.workbookBase64) {
        const headers = suggestHeaders(result.content, ",");
        setFile({ name: next.name, content: result.content, headers });
        // Suggestions are a convenience. Without them, the operator still matches every column here.
        const suggested = await readFileBase64(next).then((bytes) => inspectTrialBalanceFile(bytes, ",")).catch(() => null);
        if (reading.current === attempt && suggested?.suggestions) setFile({ name: next.name, content: result.content, headers, suggestions: suggested.suggestions });
        return;
      }
      const layout = await inspectTrialBalanceFile(result.workbookBase64);
      if (reading.current !== attempt) return;
      if (layout.problem) setFileError(layout.problem);
      else setFile({ name: next.name, ...result, headers: layout.columns.filter(Boolean), suggestions: layout.suggestions });
    } catch (failure) {
      if (reading.current === attempt && isApiError(failure)) {
        setError(describeTrialBalanceError(failure, "preview"));
        return;
      }
      if (reading.current === attempt) setFileError("The file could not be read. Choose it again.");
    }
  };

  const runPreview = async () => {
    if (!file || blocker) return;
    withdraw();
    setBusy("preview");
    const request = buildTrialBalanceRequest(form, scope, file);
    try {
      setPreview({ request, result: await previewTrialBalanceFile(request) });
    } catch (failure) {
      setError(describeTrialBalanceError(failure, "preview"));
    } finally {
      setBusy(null);
    }
  };

  const accept = async () => {
    if (!preview) return;
    setBusy("accept");
    setError(null);
    try {
      const result = await acceptTrialBalanceFile(preview.request, preview.result.previewToken);
      setPreview(null);
      setAccepted(result);
      onAccepted();
    } catch (failure) {
      // The file and every choice stay; only the preview is withdrawn, because it can no longer be accepted.
      setPreview(null);
      setError(describeTrialBalanceError(failure, "accept"));
    } finally {
      setBusy(null);
    }
  };

  const period = periods.find((candidate) => candidate.startDate === form.periodStart && candidate.endDate === form.periodEnd);
  const cumulative = form.balanceScope === "CumulativeBalances";
  const locked = busy !== null;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Add a trial-balance file</CardTitle>
        <CardDescription>
          A CSV file or Excel workbook with one row per account, one as-of date and stated account types. Preview it first; previewing changes nothing.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {reused ? <p className="text-xs text-muted-foreground">The choices below start from the last accepted file. Check them, and enter the new period.</p> : null}
        <fieldset disabled={locked} className="flex min-w-0 flex-col gap-4">
          <legend className="sr-only">File and how to read it</legend>
          <FileUpload label="Trial-balance file" multiple={false} accept=".csv,.txt,.xlsx" disabled={locked} onFilesSelected={(files) => void chooseFile(files[0])} />
          {fileError ? <p role="alert" className="text-sm text-danger">{fileError}</p> : null}
          <div className="grid gap-3 sm:grid-cols-3">
            {periods.length > 0 ? (
              <div className="flex flex-col gap-1.5">
                <Label htmlFor="tb-period">Accounting period</Label>
                <Select id="tb-period" value={period?.periodId ?? ""} placeholder="Choose, or enter dates"
                  onChange={(event) => {
                    const chosen = periods.find((candidate) => candidate.periodId === event.target.value);
                    if (chosen) change({ periodStart: chosen.startDate, periodEnd: chosen.endDate });
                  }}>
                  {periods.map((candidate) => <option key={candidate.periodId} value={candidate.periodId}>{candidate.label}</option>)}
                </Select>
              </div>
            ) : null}
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="tb-start">Period start</Label>
              <Input id="tb-start" type="date" value={form.periodStart} onChange={(event) => change({ periodStart: event.target.value })} />
            </div>
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="tb-end">Period end</Label>
              <Input id="tb-end" type="date" value={form.periodEnd} onChange={(event) => change({ periodEnd: event.target.value })} />
            </div>
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="tb-scope">What the balances measure</Label>
              <Select id="tb-scope" value={form.balanceScope} placeholder="State it; it is not guessed"
                onChange={(event) => change({ balanceScope: event.target.value as TrialBalanceBalanceScope })}>
                {Object.entries(BALANCE_SCOPE_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
              </Select>
            </div>
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="tb-sign">Amount columns</Label>
              <Select id="tb-sign" value={form.signConvention} onChange={(event) => change({ signConvention: event.target.value as TrialBalanceSignConvention })}>
                {Object.entries(SIGN_CONVENTION_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
              </Select>
            </div>
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="tb-source">Source system (optional)</Label>
              <Input id="tb-source" value={form.sourceSystem} placeholder="Sage, administrator, …" onChange={(event) => change({ sourceSystem: event.target.value })} />
            </div>
            {cumulative ? (
              <>
                <div className="flex flex-col gap-1.5">
                  <Label htmlFor="tb-fiscal">Fiscal-year start</Label>
                  <Input id="tb-fiscal" type="date" value={form.fiscalYearStart} onChange={(event) => change({ fiscalYearStart: event.target.value })} />
                </div>
                <div className="flex flex-col gap-1.5">
                  <Label htmlFor="tb-retained">Retained-earnings account code</Label>
                  <Input id="tb-retained" className="font-mono" value={form.retainedEarningsAccountCode} aria-describedby="tb-retained-help"
                    onChange={(event) => change({ retainedEarningsAccountCode: event.target.value })} />
                  <p id="tb-retained-help" className="text-xs text-muted-foreground">As it appears in the file. Needed when the file has revenue or expense accounts.</p>
                </div>
              </>
            ) : null}
          </div>
          {yearWarning ? <StatusBanner tone="warning" title="Check the fiscal-year start" detail={yearWarning} /> : null}
          {headers ? <ColumnMapping form={form} headers={headers} suggestions={file?.suggestions} onChange={(columns) => change({ columns })} /> : null}
        </fieldset>
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" onClick={() => void runPreview()} busy={busy === "preview"} busyLabel="Reading the file…" disabled={locked || blocker !== null} disabledReason={blocker ?? "The file is being processed."}>
            Preview file
          </Button>
          {blocker ? <p className="text-xs text-muted-foreground">{blocker}</p> : null}
        </div>
        {error ? <Failure error={error} /> : null}
        {preview ? <PreviewResult preview={preview.result} busy={busy === "accept"} onAccept={() => void accept()} /> : null}
        {accepted ? (
          <StatusBanner role="status" tone="success"
            title={accepted.alreadyAccepted ? "This file was already accepted" : `Accepted ${accepted.receipt.fileName} as evidence`}
            detail={`Receipt ${accepted.receipt.receiptId}, by ${accepted.receipt.actor} at ${formatTimestamp(accepted.receipt.acceptedAtUtc)}. The comparison is below.`} />
        ) : null}
      </CardContent>
    </Card>
  );
}

function ColumnMapping({ form, headers, suggestions, onChange }: { form: TrialBalanceForm; headers: string[]; suggestions?: LedgerColumnSuggestion[]; onChange: (columns: Record<string, string>) => void }) {
  const fields = trialBalanceFields(form.signConvention);
  const complete = fields.every(({ field, required }) => !required || headers.some((header) => header === resolvedColumn(field, form.columns, headers)));
  const editor = (
    <div className="grid gap-3 sm:grid-cols-3">
      {fields.map(({ field, label, required }) => {
        const value = resolvedColumn(field, form.columns, headers);
        // A remembered column that this file does not have is shown, so the change of layout is visible.
        const absent = value && !headers.some((header) => header.toLowerCase() === value.toLowerCase());
        return (
          <div key={field} className="flex flex-col gap-1.5">
            <Label htmlFor={`tb-column-${field}`}>{label}{required ? "" : " (optional)"}</Label>
            <Select id={`tb-column-${field}`} error={Boolean(absent)} value={headers.find((header) => header.toLowerCase() === value.toLowerCase()) ?? value}
              onChange={(event) => onChange({ ...form.columns, [field]: event.target.value })}>
              <option value="">{required ? "Choose a column" : "Not in the file"}</option>
              {absent ? <option value={value}>{value} (not in this file)</option> : null}
              {headers.map((header) => <option key={header} value={header}>{header}</option>)}
            </Select>
            <ColumnSuggestion field={field} label={label} suggestions={suggestions} headers={headers} value={value}
              onUse={(column) => onChange({ ...form.columns, [field]: column })} />
          </div>
        );
      })}
    </div>
  );
  return complete
    ? <TechnicalDetails label="Source columns" description="Every required column was found in the file. Open to change one.">{editor}</TechnicalDetails>
    : (
      <fieldset className="flex min-w-0 flex-col gap-2">
        <legend className="mb-1 text-sm font-semibold text-foreground">Source columns</legend>
        <p className="text-xs text-muted-foreground">Match each field to a column in the file. Suggestions come from the column names only. Account types and currencies are read from the file, never guessed.</p>
        {editor}
      </fieldset>
    );
}

function PreviewResult({ preview, busy, onAccept }: { preview: TrialBalanceFilePreview; busy: boolean; onAccept: () => void }) {
  const text = CLASSIFICATION_TEXT[preview.classification];
  const errors = preview.issues.filter((issue) => issue.severity === "Error").length;
  const issues = preview.issues.map((issue, index) => ({ ...issue, id: `${index}:${issue.code}` }));
  const unchanged = preview.classification === "Unchanged";
  return (
    <section aria-label="File preview" className="flex flex-col gap-3 rounded-md border border-border p-3">
      <StatusBanner tone={!preview.canAccept ? "danger" : preview.classification === "Revision" ? "warning" : "info"}
        title={preview.canAccept ? text.title : `This file cannot be accepted: ${pluralizeCount(errors, "problem")} to fix`}
        detail={preview.canAccept ? text.detail : "A trial balance is accepted whole. Correct the file or the choices above, then preview again."} />
      <DenseDataTable ariaLabel="File totals" caption="Totals by currency (never converted or added together)" rows={preview.currencyTotals} getRowId={(total) => total.currency}
        emptyText="No account row could be read." columns={totalColumns} />
      {issues.length > 0 ? <DenseDataTable ariaLabel="File findings" caption="Findings" rows={issues} getRowId={(issue) => issue.id} emptyText="No findings." columns={issueColumns} /> : null}
      <DenseDataTable ariaLabel="Accounts in the file" caption={`${pluralizeCount(preview.rows.length, "account")} read, ${preview.rejectedRowCount} rejected`} rows={preview.rows}
        getRowId={(row) => String(row.rowNumber)} emptyText="No account row could be read." columns={fileRowColumns} />
      {preview.canAccept ? (
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" onClick={onAccept} busy={busy} busyLabel="Accepting…" disabled={busy || unchanged} disabledReason={unchanged ? text.detail : "The file is being accepted."}>Accept as evidence</Button>
          <p className="text-xs text-muted-foreground">Keeps the file&apos;s rows and who accepted them. No journal is created.</p>
        </div>
      ) : null}
    </section>
  );
}

const comparisonColumns: TableWorkbenchColumn<ComparisonRowView>[] = [
  { id: "account", label: "Account", rowHeader: true, sortValue: (row) => row.code, exportValue: (row) => row.code,
    render: (row) => row.name === row.code ? row.name : <><div>{row.name}</div><div className="font-mono text-xs text-muted-foreground">{row.code}</div></> },
  { id: "result", label: "Result", sortValue: (row) => row.result.label, exportValue: (row) => row.result.label, render: (row) => <StatusBadge status={row.result.severity} label={row.result.label} /> },
  { id: "external", label: "In the file", numeric: true, exportValue: (row) => row.external, render: (row) => row.external },
  { id: "meridian", label: "In Meridian", numeric: true, exportValue: (row) => row.meridian, render: (row) => row.meridian },
  { id: "difference", label: "Difference", numeric: true, exportValue: (row) => row.difference, render: (row) => row.difference },
  { id: "detail", label: "Explanation", wrap: true, priority: "low", exportValue: (row) => row.detail, render: (row) => row.detail }
];

function ComparisonSection({ receipt, result, onRetry }: { receipt: TrialBalanceFileReceipt; result: NonNullable<Comparison["result"]>; onRetry: () => void }) {
  const [showAll, setShowAll] = useState(false);
  const { reconciliation } = result;
  const view = reconciliation ? buildComparisonView(reconciliation) : null;
  return (
    <Card role="region" aria-label="Comparison with Meridian">
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          Comparison with Meridian {view ? <StatusBadge status={view.agrees ? "ready" : "action"} label={view.agrees ? "All accounts agree" : pluralizeCount(view.differences.length, "difference")} /> : null}
        </CardTitle>
        <CardDescription>{receipt.fileName} against posted journals. Each account is debits minus credits, so credit balances are negative.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {result.error ? <Failure error={result.error} onRetry={onRetry} /> : null}
        {reconciliation && view ? (
          <>
            {reconciliation.importId !== receipt.importId ? (
              <StatusBanner tone="warning" title="This is not the newest accepted file" detail="The newest receipt was kept, but its file was not made current. Preview and accept the same file again to compare it." />
            ) : null}
            <dl className="grid gap-3 sm:grid-cols-3" aria-label="Comparison scope">
              <Field label="Period">{`${reconciliation.periodStart} to ${reconciliation.periodEnd}`}</Field>
              <Field label="Measures">{BALANCE_SCOPE_LABELS[receipt.balanceScope]}</Field>
              <Field label="Compared">{formatTimestamp(reconciliation.generatedAtUtc)}</Field>
            </dl>
            <p className="text-sm text-foreground">{view.summary} <span className="text-muted-foreground">{view.pairing} Differences of 0.01 or less count as agreeing.</span></p>
            {view.nothingPosted ? (
              <StatusBanner tone="warning" title="Meridian has no posted balances for this comparison"
                detail="Every account is missing from Meridian. Check the period and the ledger book before pairing accounts." />
            ) : null}
            <TableWorkbench<ComparisonRowView>
              workbenchId="accounting-trial-balance-file-comparison" sourceKey={reconciliation.reconciliationId}
              sourceDescription="Every account in the accepted file or in Meridian's posted balances for the period."
              completePopulation rows={showAll ? view.rows : view.differences} getRowId={(row) => row.id}
              getSearchText={(row) => `${row.code} ${row.name} ${row.result.label}`} columns={comparisonColumns}
              filters={<Checkbox checked={showAll} onCheckedChange={setShowAll} label="Include accounts that agree" />}
              ariaLabel="Accounts compared" emptyText={showAll ? "Neither side has an account." : "No differences."}
            />
            <p className="text-xs text-muted-foreground">
              To see the journals behind a Meridian balance, open the <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.accountingLedger}>Ledger explorer</Link>.
            </p>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

function ReceiptsSection({ receipts }: { receipts: TrialBalanceFileReceipt[] }) {
  const [openId, setOpenId] = useState<string | null>(null);
  const open = receipts.find((receipt) => receipt.receiptId === openId) ?? null;
  const columns: DenseDataTableColumn<TrialBalanceFileReceipt>[] = [
    { id: "file", label: "File", rowHeader: true, render: (receipt) => receipt.fileName },
    { id: "period", label: "Period", render: (receipt) => `${receipt.periodStart} to ${receipt.periodEnd}` },
    { id: "accounts", label: "Accounts", numeric: true, render: (receipt) => receipt.rows.length },
    { id: "accepted", label: "Accepted", render: (receipt) => formatTimestamp(receipt.acceptedAtUtc) },
    { id: "actor", label: "By", render: (receipt) => receipt.actor },
    { id: "use", label: "Use", render: (receipt) => receipt.receiptId === receipts[0]?.receiptId ? "Newest" : "Kept as evidence" },
    { id: "open", label: "Rows", render: (receipt) => (
      <Button size="sm" variant="ghost" aria-label={`${openId === receipt.receiptId ? "Hide" : "Show"} rows of ${receipt.fileName}, accepted ${formatTimestamp(receipt.acceptedAtUtc)}`}
        aria-expanded={openId === receipt.receiptId} onClick={() => setOpenId(openId === receipt.receiptId ? null : receipt.receiptId)}>
        {openId === receipt.receiptId ? "Hide" : "Show"}
      </Button>
    ) }
  ];
  return (
    <Card>
      <CardHeader>
        <CardTitle>Accepted files</CardTitle>
        <CardDescription>Every file accepted for this book. A later file replaces an earlier one in the comparison but never removes it.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <DenseDataTable ariaLabel="Accepted files" rows={receipts} getRowId={(receipt) => receipt.receiptId} emptyText="No file has been accepted." columns={columns} />
        {open ? (
          <section aria-label={`Rows of ${open.fileName}`} className="flex flex-col gap-3 rounded-md border border-border p-3">
            <dl className="grid gap-3 sm:grid-cols-3">
              <Field label="Measures">{BALANCE_SCOPE_LABELS[open.balanceScope]}</Field>
              <Field label="Amount columns">{SIGN_CONVENTION_LABELS[open.signConvention]}</Field>
              <Field label="Source system">{open.sourceSystem ?? "Not stated"}</Field>
              {open.fiscalYearStart ? <Field label="Fiscal-year start">{open.fiscalYearStart}</Field> : null}
              {open.retainedEarningsAccountCode ? <Field label="Retained-earnings account">{open.retainedEarningsAccountCode}</Field> : null}
            </dl>
            <DenseDataTable ariaLabel="Accepted accounts" rows={open.rows} getRowId={(row) => String(row.rowNumber)} emptyText="The receipt has no rows." columns={fileRowColumns} />
            <TechnicalDetails label="Receipt identifiers">
              <dl className="grid gap-3 sm:grid-cols-2">
                <Field label="Receipt">{open.receiptId}</Field>
                <Field label="File SHA-256">{open.contentSha256}</Field>
                {open.supersedesContentSha256 ? <Field label="Replaces file SHA-256">{open.supersedesContentSha256}</Field> : null}
                {Object.entries(open.columnMap ?? {}).map(([field, source]) => <Field key={field} label={`Column for ${field}`}>{source}</Field>)}
              </dl>
            </TechnicalDetails>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}

function ExportSection({ scope, form }: { scope: { fundProfileId: string; ledgerBookId: string }; form: TrialBalanceForm }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<TrialBalanceError | null>(null);
  const [exported, setExported] = useState<{ key: string; result: TrialBalanceFileExport } | null>(null);
  const [account, setAccount] = useState("");
  const blocker = exportBlocker(form);
  const request = { ...scope, periodStart: form.periodStart, periodEnd: form.periodEnd, balanceScope: form.balanceScope || "PeriodActivity" as const,
    fiscalYearStart: fiscalYearInputs(form).fiscalYearStart, retainedEarningsAccountCode: form.balanceScope === "CumulativeBalances" ? account.trim() || null : null };
  const key = JSON.stringify(request);

  const run = async (parquet: boolean) => {
    setBusy(true);
    setError(null);
    setExported(null);
    try {
      const result = await exportMeridianTrialBalance(parquet ? { ...request, includeParquet: true } : request);
      setExported({ key, result });
      if (result.rowCount > 0 && result.parquet) {
        saveBlob(new Blob([Uint8Array.from(atob(result.parquet.contentBase64), (char) => char.charCodeAt(0))], { type: "application/vnd.apache.parquet" }), result.parquet.fileName);
      } else if (result.rowCount > 0) saveBlob(new Blob([result.content], { type: "text/csv;charset=utf-8" }), result.fileName);
    } catch (failure) {
      setError(describeTrialBalanceError(failure, "export"));
    } finally {
      setBusy(false);
    }
  };
  // A result for other dates would mislabel the figures beside the form.
  const shown = exported?.key === key ? exported.result : null;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Export Meridian&apos;s trial balance</CardTitle>
        <CardDescription>
          Writes posted balances in the same format, as CSV or Parquet, for the period and measure chosen above. Use it to send balances out, or to see the account names to pair with.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {form.balanceScope === "CumulativeBalances" ? (
          <div className="flex max-w-md flex-col gap-1.5">
            <Label htmlFor="tb-export-retained">Meridian retained-earnings account</Label>
            <Input id="tb-export-retained" value={account} disabled={busy} onChange={(event) => setAccount(event.target.value)} aria-describedby="tb-export-retained-help" />
            <p id="tb-export-retained-help" className="text-xs text-muted-foreground">The Meridian account name. Needed when the book has revenue or expense accounts.</p>
          </div>
        ) : null}
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" variant="outline" onClick={() => void run(false)} busy={busy} busyLabel="Exporting…" disabled={busy || blocker !== null} disabledReason={blocker ?? "The export is running."}>Export CSV</Button>
          <Button size="sm" variant="outline" onClick={() => void run(true)} disabled={busy || blocker !== null} disabledReason={blocker ?? "The export is running."}>Export Parquet</Button>
          {blocker ? <p className="text-xs text-muted-foreground">{blocker}</p> : null}
        </div>
        {error ? <Failure error={error} /> : null}
        {shown && shown.rowCount === 0 ? (
          <StatusBanner role="status" tone="info" title="There is nothing to export" detail="No journals are posted to this book for the chosen period." />
        ) : null}
        {shown && shown.rowCount > 0 ? (
          <section aria-label="Export result" className="flex flex-col gap-3">
            <StatusBanner role="status" tone="success" title={<span className="break-all">{`Exported ${pluralizeCount(shown.rowCount, "account")} to ${shown.parquet?.fileName ?? shown.fileName}`}</span>} />
            <DenseDataTable ariaLabel="Export totals" rows={shown.currencyTotals} getRowId={(total) => total.currency} emptyText="No totals." columns={totalColumns} />
            <ul className="list-disc pl-5 text-xs text-muted-foreground">{shown.limitations.map((limitation) => <li key={limitation}>{limitation}</li>)}</ul>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
