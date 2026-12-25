// State and commands for the Strategy Builder's imported dividend histories: the list of what is
// recorded, which of the definition's instruments are covered, and import, view and delete.
// Reading needs strategy view or manage permission; importing and deleting need manage, and the
// service answers 403 otherwise.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  deleteStrategyBuilderDividends,
  getStrategyBuilderDividendHistory,
  getStrategyBuilderDividends,
  importStrategyBuilderDividends
} from "@/lib/api";
import { requestConfirmation } from "@/lib/request-confirmation";
import { isAbortError, isApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import type { StrategyBuilderDividendHistory, StrategyBuilderDividendSummary, StrategyDefinition } from "@/types";
import { DIVIDEND_SYMBOL_RULE } from "@/screens/strategy-builder-screen.copy";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";

/** Histories are keyed by the upper-cased, trimmed symbol. */
export function normaliseDividendSymbol(symbol: string): string {
  return symbol.trim().toUpperCase();
}

/** Mirrors the service's rule for a symbol that can name a stored history. */
export function isValidDividendSymbol(symbol: string): boolean {
  return /^[A-Z][A-Z0-9.-]{0,31}$/.test(symbol) && !symbol.includes("..");
}

export interface InstrumentDividendCoverage {
  symbol: string;
  /** Aliases the definition gives this symbol. */
  aliases: string[];
  /** The recorded history, or null when none is. */
  history: StrategyBuilderDividendSummary | null;
}

/** Each distinct symbol the definition declares, with the history recorded for it, in declaration order. */
export function buildInstrumentDividendCoverage(
  definition: Pick<StrategyDefinition, "instruments">,
  histories: readonly StrategyBuilderDividendSummary[] | null
): InstrumentDividendCoverage[] {
  const bySymbol = new Map((histories ?? []).map((history) => [normaliseDividendSymbol(history.symbol), history]));
  const coverage = new Map<string, InstrumentDividendCoverage>();
  for (const instrument of definition.instruments) {
    const symbol = normaliseDividendSymbol(instrument.symbol);
    if (!symbol) continue;
    const entry = coverage.get(symbol) ?? { symbol, aliases: [], history: bySymbol.get(symbol) ?? null };
    if (instrument.alias.trim()) entry.aliases.push(instrument.alias.trim());
    coverage.set(symbol, entry);
  }
  return [...coverage.values()];
}

export type DividendCommand = "importing" | "deleting" | "viewing";

export interface DividendNotice {
  tone: "success" | "danger";
  text: string;
}

export interface DividendImportForm {
  symbol: string;
  csv: string;
}

export function useStrategyBuilderDividends(definition: Pick<StrategyDefinition, "instruments">) {
  const [histories, setHistories] = useState<StrategyBuilderDividendSummary[] | null>(null);
  const [listError, setListError] = useState<string | null>(null);
  const [form, setForm] = useState<DividendImportForm>({ symbol: "", csv: "" });
  const [symbolError, setSymbolError] = useState<string | null>(null);
  const [csvError, setCsvError] = useState<string | null>(null);
  /** The service's reasons for refusing the last import, one per problem. */
  const [importErrors, setImportErrors] = useState<string[]>([]);
  const [busy, setBusy] = useState<DividendCommand | null>(null);
  const [notice, setNotice] = useState<DividendNotice | null>(null);
  const [viewed, setViewed] = useState<StrategyBuilderDividendHistory | null>(null);

  const lifetime = useRef<AbortController | null>(null);
  const pending = useRef(false);

  const refresh = useCallback(async () => {
    const signal = lifetime.current?.signal;
    try {
      const items = await getStrategyBuilderDividends({ signal });
      if (signal?.aborted) return;
      setHistories(items);
      setListError(null);
    } catch (error) {
      if (signal?.aborted || isAbortError(error)) return;
      setListError(describeBuilderError(error, "read", "The recorded dividend histories could not be loaded."));
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    lifetime.current = controller;
    void refresh();
    return () => controller.abort();
  }, [refresh]);

  const coverage = useMemo(() => buildInstrumentDividendCoverage(definition, histories), [definition, histories]);

  const command = useCallback(async (kind: DividendCommand, task: (signal: AbortSignal | undefined) => Promise<void>, fallback: string) => {
    if (pending.current) return;
    pending.current = true;
    const signal = lifetime.current?.signal;
    setBusy(kind);
    setNotice(null);
    try {
      await task(signal);
    } catch (error) {
      if (!signal?.aborted && !isAbortError(error)) {
        setNotice({ tone: "danger", text: describeBuilderError(error, kind === "viewing" ? "read" : "manage", fallback) });
      }
    } finally {
      pending.current = false;
      if (!signal?.aborted) setBusy(null);
    }
  }, []);

  const updateForm = useCallback((patch: Partial<DividendImportForm>) => {
    setForm((current) => ({ ...current, ...patch }));
    if (patch.symbol !== undefined) setSymbolError(null);
    if (patch.csv !== undefined) setCsvError(null);
    setImportErrors([]);
  }, []);

  /** Reads a chosen file in the browser; only its text is sent, as `csv`. */
  const loadFile = useCallback(async (file: File) => {
    try {
      const csv = await file.text();
      updateForm({ csv });
      setNotice(null);
    } catch {
      setNotice({ tone: "danger", text: `"${file.name}" could not be read.` });
    }
  }, [updateForm]);

  const submitImport = useCallback(() => {
    const symbol = normaliseDividendSymbol(form.symbol);
    const validSymbol = isValidDividendSymbol(symbol);
    const hasCsv = form.csv.trim() !== "";
    setSymbolError(validSymbol ? null : DIVIDEND_SYMBOL_RULE);
    setCsvError(hasCsv ? null : "Paste the CSV text or choose a .csv file.");
    if (!validSymbol || !hasCsv) return;
    void command("importing", async (signal) => {
      setImportErrors([]);
      const result = await importStrategyBuilderDividends(symbol, { csv: form.csv }, { signal });
      if (signal?.aborted) return;
      if (!result.history) {
        setImportErrors(result.errors.length > 0 ? result.errors : ["The service refused the import without saying why."]);
        return;
      }
      setNotice({
        tone: "success",
        text: `Recorded ${pluralizeCount(result.history.dividends.length, "dividend")} for ${result.history.symbol}. It replaces any history the symbol had.`
      });
      setForm({ symbol: "", csv: "" });
      setViewed((current) => (current && current.symbol === result.history?.symbol ? result.history : current));
      await refresh();
    }, "The dividend history could not be imported.");
  }, [command, form, refresh]);

  const view = useCallback((symbol: string) => {
    void command("viewing", async (signal) => {
      const history = await getStrategyBuilderDividendHistory(symbol, { signal });
      if (!signal?.aborted) setViewed(history);
    }, "The dividend history could not be loaded.");
  }, [command]);

  const closeView = useCallback(() => setViewed(null), []);

  const remove = useCallback(async (symbol: string) => {
    if (!await requestConfirmation({
      title: `Delete the dividend history recorded for ${symbol}?`,
      consequence: "Backtests that relied on it will no longer credit those dividends. This cannot be undone.",
      confirmLabel: "Delete history", destructive: true
    })) return;
    void command("deleting", async (signal) => {
      let alreadyGone = false;
      try {
        await deleteStrategyBuilderDividends(symbol, { signal });
      } catch (error) {
        // 404: it was deleted elsewhere in the meantime. The refreshed list shows what is left.
        if (!isApiError(error) || error.status !== 404) throw error;
        alreadyGone = true;
      }
      if (signal?.aborted) return;
      setViewed((current) => (current?.symbol === symbol ? null : current));
      setNotice({
        tone: "success",
        text: alreadyGone ? `No dividend history was recorded for ${symbol} any more; the list is up to date.` : `Deleted the dividend history for ${symbol}.`
      });
      await refresh();
    }, "The dividend history could not be deleted.");
  }, [command, refresh]);

  return {
    histories, listError, coverage,
    form, symbolError, csvError, importErrors, updateForm, loadFile, submitImport,
    busy, notice, viewed, view, closeView, remove, refresh
  };
}

export type StrategyBuilderDividendsState = ReturnType<typeof useStrategyBuilderDividends>;
