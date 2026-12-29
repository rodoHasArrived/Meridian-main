// Imported dividend histories: the cash dividends actually paid on a symbol, recorded from a CSV
// so a research backtest can credit them when the Security Master has no record of the instrument.
import { useId, useMemo, useRef } from "react";
import { Eye, Trash2, Upload } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { TextArea } from "@/components/ui/text-area";
import { StatusBadge } from "@/design-system/status";
import { formatCount, formatTimestamp, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderDividendSummary, StrategyInstrumentDistribution } from "@/types";
import {
  DIVIDEND_CSV_FORMAT_NOTE,
  DIVIDEND_IMPORT_REPLACES_NOTE
} from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderDividendsState } from "@/screens/strategy-builder-dividends.state";
import { formatPrice, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";

const BUSY_REASON = "Wait for the current dividend request to finish.";

export function StrategyBuilderDividendsPanel({ dividends }: { dividends: StrategyBuilderDividendsState }) {
  const id = useId();
  const fileInput = useRef<HTMLInputElement | null>(null);
  const symbolInput = useRef<HTMLInputElement | null>(null);
  const { histories, coverage, form, busy, viewed, view, remove, updateForm } = dividends;
  const waiting = busy !== null;

  const columns = useMemo<DenseDataTableColumn<StrategyBuilderDividendSummary>[]>(() => [
    { id: "symbol", label: "Symbol", rowHeader: true, sortValue: (row) => row.symbol, render: (row) => <code className="font-mono">{row.symbol}</code> },
    { id: "count", label: "Payments", numeric: true, sortValue: (row) => row.count, render: (row) => formatCount(row.count) },
    { id: "first", label: "First ex-date", sortValue: (row) => row.first, render: (row) => <LocalDateText value={row.first} fallback={NOT_AVAILABLE} /> },
    { id: "last", label: "Last ex-date", sortValue: (row) => row.last, render: (row) => <LocalDateText value={row.last} fallback={NOT_AVAILABLE} /> },
    { id: "updated", label: "Updated", sortValue: (row) => row.updatedAt, render: (row) => formatTimestamp(row.updatedAt) },
    { id: "updatedBy", label: "Updated by", hideable: true, render: (row) => row.updatedBy },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <span className="inline-flex items-center gap-1">
          <Button type="button" size="sm" variant="outline" aria-label={`View dividends for ${row.symbol}`}
            disabled={waiting} disabledReason={waiting ? BUSY_REASON : null} onClick={() => view(row.symbol)}>
            <Eye className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">View</span>
          </Button>
          <Button type="button" size="sm" variant="destructive" aria-label={`Delete dividend history for ${row.symbol}`}
            disabled={waiting} disabledReason={waiting ? BUSY_REASON : null} onClick={() => remove(row.symbol)}>
            <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">Delete</span>
          </Button>
        </span>
      )
    }
  ], [remove, view, waiting]);

  const rowColumns = useMemo<DenseDataTableColumn<StrategyInstrumentDistribution>[]>(() => [
    { id: "exDate", label: "Ex-date", rowHeader: true, sortValue: (row) => row.exDate, render: (row) => <LocalDateText value={row.exDate} /> },
    { id: "amountPerShare", label: "Amount per share", numeric: true, sortValue: (row) => row.amountPerShare, render: (row) => formatPrice(row.amountPerShare) }
  ], []);

  const startImportFor = (symbol: string) => {
    updateForm({ symbol });
    symbolInput.current?.focus();
  };

  return (
    <Card role="region" aria-label="Dividend history" className="min-w-0" data-testid="strategy-builder-dividends">
      <CardHeader>
        <CardTitle>Dividend history</CardTitle>
        <CardDescription>
          Cash dividends actually paid on a symbol, imported from a file. A research backtest credits them for an instrument the Security
          Master has no dividends for, when "Use imported dividend histories" is on in the backtest settings.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">
        <div aria-live="polite">
          {dividends.notice ? (
            <p role={dividends.notice.tone === "danger" ? "alert" : "status"}
              className={dividends.notice.tone === "danger" ? "text-sm text-danger" : "text-sm text-muted-foreground"}>
              {dividends.notice.text}
            </p>
          ) : null}
        </div>
        {dividends.listError ? <p role="alert" className="text-sm text-danger">{dividends.listError}</p> : null}

        <section aria-label="Instruments in this definition" className="min-w-0 space-y-2">
          <h4 className="text-sm font-semibold text-foreground">Instruments in this definition</h4>
          {coverage.length === 0 ? (
            <p className="text-sm text-muted-foreground">The definition declares no instrument symbols yet.</p>
          ) : (
            <ul className="space-y-1.5 text-sm">
              {coverage.map((entry) => (
                <li key={entry.symbol} className="flex flex-wrap items-center gap-2" data-testid={`dividend-coverage-${entry.symbol}`}>
                  <code className="font-mono text-foreground">{entry.aliases.length > 0 ? `${entry.aliases.join(", ")} · ${entry.symbol}` : entry.symbol}</code>
                  {histories === null ? (
                    <StatusBadge status="info" label={dividends.listError ? "Not known" : "Checking"} />
                  ) : entry.history ? (
                    <>
                      <StatusBadge status="ready" label="History recorded" />
                      <span className="text-muted-foreground">
                        {pluralizeCount(entry.history.count, "payment")}
                        {entry.history.first && entry.history.last ? <>, <LocalDateText value={entry.history.first} /> to <LocalDateText value={entry.history.last} /></> : null}
                      </span>
                    </>
                  ) : (
                    <StatusBadge status="review" label="No history recorded" />
                  )}
                  <Button type="button" size="sm" variant="ghost" aria-label={`Import a dividend history for ${entry.symbol}`}
                    onClick={() => startImportFor(entry.symbol)}>
                    {entry.history ? "Replace" : "Import"}
                  </Button>
                </li>
              ))}
            </ul>
          )}
        </section>

        <section aria-label="Recorded dividend histories" className="min-w-0 space-y-2">
          <h4 className="text-sm font-semibold text-foreground">Recorded histories</h4>
          {histories === null && !dividends.listError ? <p className="text-sm text-muted-foreground">Loading recorded histories.</p> : null}
          {histories !== null ? (
            <DenseDataTable ariaLabel="Recorded dividend histories" columns={columns} rows={histories} getRowId={(row) => row.symbol}
              defaultSort={{ columnId: "symbol", direction: "asc" }} emptyText="No dividend histories are recorded yet." />
          ) : null}
        </section>

        {viewed ? (
          <section aria-label={`Dividends recorded for ${viewed.symbol}`} className="min-w-0 space-y-2" data-testid="strategy-builder-dividend-rows">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 className="text-sm font-semibold text-foreground">
                Dividends recorded for <code className="font-mono">{viewed.symbol}</code>
              </h4>
              <Button type="button" size="sm" variant="ghost" onClick={dividends.closeView}>Close</Button>
            </div>
            <p className="text-xs leading-5 text-muted-foreground">
              {pluralizeCount(viewed.dividends.length, "payment")}, last replaced {formatTimestamp(viewed.updatedAt)} by {viewed.updatedBy}.
            </p>
            <DenseDataTable ariaLabel={`Dividends recorded for ${viewed.symbol}`} columns={rowColumns} rows={viewed.dividends}
              getRowId={(row) => row.exDate} emptyText="This history holds no payments." />
          </section>
        ) : null}

        <form
          className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3"
          aria-label="Import a dividend history"
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            if (!waiting) dividends.submitImport();
          }}
        >
          <h4 className="text-sm font-semibold text-foreground">Import a dividend history</h4>
          <p className="text-xs leading-5 text-muted-foreground">{DIVIDEND_CSV_FORMAT_NOTE} {DIVIDEND_IMPORT_REPLACES_NOTE}</p>
          <div className="max-w-xs">
            <label htmlFor={`${id}-symbol`} className="mb-1 block text-xs font-medium text-muted-foreground">Symbol</label>
            <Input ref={symbolInput} id={`${id}-symbol`} className="font-mono" value={form.symbol} autoComplete="off"
              error={Boolean(dividends.symbolError)} aria-describedby={dividends.symbolError ? `${id}-symbol-error` : undefined}
              onChange={(event) => updateForm({ symbol: event.target.value })} />
            {dividends.symbolError ? <p id={`${id}-symbol-error`} className="mt-1 text-xs leading-5 text-danger">{dividends.symbolError}</p> : null}
          </div>
          <div>
            <label htmlFor={`${id}-csv`} className="mb-1 block text-xs font-medium text-muted-foreground">CSV text</label>
            <TextArea id={`${id}-csv`} rows={6} className="font-mono" spellCheck={false} value={form.csv}
              placeholder={"Date,Dividend\n2024-03-15,0.4375\n2024-06-14,0.4375"}
              aria-invalid={dividends.csvError ? true : undefined} aria-describedby={dividends.csvError ? `${id}-csv-error` : undefined}
              onChange={(event) => updateForm({ csv: event.target.value })} />
            {dividends.csvError ? <p id={`${id}-csv-error`} className="mt-1 text-xs leading-5 text-danger">{dividends.csvError}</p> : null}
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Button type="button" size="sm" variant="outline" onClick={() => fileInput.current?.click()}>
              <Upload className="h-3.5 w-3.5" aria-hidden="true" />
              <span className="ml-1.5">Choose a .csv file</span>
            </Button>
            <input
              ref={fileInput}
              type="file"
              accept=".csv,text/csv"
              className="sr-only"
              tabIndex={-1}
              aria-label="Dividend CSV file to import"
              onChange={(event) => {
                const file = event.target.files?.[0];
                event.target.value = "";
                if (file) void dividends.loadFile(file);
              }}
            />
            <span className="text-xs text-muted-foreground">The file is read in the browser and its text placed above; nothing is sent until you import.</span>
          </div>
          <Button type="submit" busy={busy === "importing"} busyLabel="Importing dividends" disabled={waiting} disabledReason={waiting ? BUSY_REASON : null}>
            Import dividend history
          </Button>
          <div aria-live="polite">
            {dividends.importErrors.length > 0 ? (
              <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3" data-testid="strategy-builder-dividend-errors">
                <p className="font-semibold text-foreground">
                  The import was refused and nothing was changed: {pluralizeCount(dividends.importErrors.length, "problem")}
                </p>
                <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
                  {dividends.importErrors.map((problem, index) => <li key={`${index}-${problem}`}>{problem}</li>)}
                </ul>
              </div>
            ) : null}
          </div>
        </form>
      </CardContent>
    </Card>
  );
}
