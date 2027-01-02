// State and commands for the Strategy Builder screen. Decisions live in the view-model; this
// hook wires them to React state, the debounced validation request and the builder API.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  deleteStrategyBuilderDefinition,
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinition,
  getStrategyBuilderDefinitions,
  getStrategyBuilderExamples,
  readStrategyBuilderSaveConflict,
  runStrategyBuilderBacktest,
  saveStrategyBuilderDefinition,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { requestConfirmation } from "@/lib/request-confirmation";
import { isAbortError, isApiError } from "@/lib/api-errors";
import { isHostUnreachable } from "@/lib/host-reachability";
import { utcToday } from "@/lib/local-date";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderBacktestResponse,
  StrategyBuilderCatalog,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderExample,
  StrategyBuilderSavedDefinition,
  StrategyBuilderValidation,
  StrategyDefinition
} from "@/types";
import { DISCARD_CHANGES_CONFIRMATION, NO_EXPRESSION_FOCUS_HINT } from "@/screens/strategy-builder-screen.copy";
import {
  buildBacktestRequest,
  buildInstrumentCards,
  buildSaveRequest,
  createBacktestForm,
  createBlankDefinition,
  declaredAliases,
  definitionFingerprint,
  describeBuilderError,
  fieldDomId,
  getDefinitionValue,
  groupDiagnostics,
  insertAtCursor,
  isDefinitionDirty,
  isSecurityMasterUnavailable,
  normalizeDefinition,
  sameDefinition,
  setDefinitionValue,
  studyBacktestForm,
  summarizeValidation,
  vocabularyInsertText,
  type BacktestForm,
  type SavedIdentity,
  type VocabularyEntry
} from "@/screens/strategy-builder-screen.view-model";

export const VALIDATION_DEBOUNCE_MS = 400;

/** `scanning`: a scan over many candidates. `keeping`: saving or deleting a saved scan. */
export type BuilderCommand = "opening" | "saving" | "deleting" | "running" | "studying" | "scanning" | "keeping";

export interface BuilderNotice {
  tone: "success" | "info" | "warning" | "danger";
  text: string;
}

export interface BuilderConflict {
  /** `changed`: the revision moved on (or the definition is gone). `taken`: a create hit an existing identifier. */
  kind: "changed" | "taken";
  definitionId: string | null;
  currentRevision: string | null;
  message: string;
}

interface SettledValidation {
  fingerprint: string;
  failure: string | null;
}

interface BacktestOutcome {
  fingerprint: string;
  formKey: string;
  response: StrategyBuilderBacktestResponse;
  /** The definition the run was sent with: its parameters and rules explain the result's charts. */
  definition: StrategyDefinition;
  /** The series the run was asked to split trades by, if any. */
  regimeSeries: string | null;
}

interface ExpressionFocus {
  path: string;
  start: number;
  end: number;
}

/** Server payloads are trusted for content but normalized, so the editor never holds a property the service rejects. */
function fromServer(definition: StrategyDefinition): StrategyDefinition {
  const normalized = normalizeDefinition(definition);
  return normalized.ok ? normalized.definition : definition;
}

/** @param offline Edits only: nothing is loaded from, checked by or sent to the host. */
export function useStrategyBuilder({ offline = false, savedDefinition, windowFields, onWindowChange }: {
  offline?: boolean;
  savedDefinition?: StrategyBuilderSavedDefinition;
  windowFields?: Pick<BacktestForm, "from" | "to" | "workingSetId" | "benchmarkSymbol">;
  onWindowChange?: (value: BacktestForm) => void;
} = {}) {
  const [definition, setDefinition] = useState<StrategyDefinition>(() => savedDefinition ? fromServer(savedDefinition.definition) : createBlankDefinition());
  const [baseline, setBaseline] = useState<string | null>(() => definitionFingerprint(definition));
  const [identity, setIdentity] = useState<SavedIdentity | null>(() => savedDefinition
    ? { definitionId: savedDefinition.definitionId, revision: savedDefinition.revision } : null);
  const [origin, setOrigin] = useState(savedDefinition ? "Saved definition: " + savedDefinition.definitionId : "New blank definition");

  const [catalog, setCatalog] = useState<StrategyBuilderCatalog | null>(null);
  const [catalogError, setCatalogError] = useState<string | null>(null);
  const [examples, setExamples] = useState<StrategyBuilderExample[] | null>(null);
  const [examplesError, setExamplesError] = useState<string | null>(null);
  const [saved, setSaved] = useState<StrategyBuilderDefinitionSummary[] | null>(null);
  const [savedError, setSavedError] = useState<string | null>(null);

  const [validation, setValidation] = useState<StrategyBuilderValidation | null>(null);
  const [settled, setSettled] = useState<SettledValidation | null>(null);

  const [busy, setBusy] = useState<BuilderCommand | null>(null);
  const [notice, setNotice] = useState<BuilderNotice | null>(null);
  const [conflict, setConflict] = useState<BuilderConflict | null>(null);

  const [localForm, setBacktestForm] = useState<BacktestForm>(createBacktestForm);
  // The route owns the portable fields in a workspace. Never publish local state on mount,
  // Back or Forward. Inputs outside this subset stay in the native editor.
  const backtestForm = useMemo(() => windowFields ? { ...localForm, ...windowFields } : localForm, [localForm, windowFields]);
  const [backtestFormErrors, setBacktestFormErrors] = useState<Record<string, string>>({});
  const [backtest, setBacktest] = useState<BacktestOutcome | null>(null);
  const [backtestError, setBacktestError] = useState<string | null>(null);

  const [focusedExpression, setFocusedExpression] = useState<string | null>(null);
  const [pendingCaret, setPendingCaret] = useState<{ path: string; caret: number } | null>(null);

  const mounted = useRef(true);
  const validationSequence = useRef(0);
  const pending = useRef(false);
  const expressionFocus = useRef<ExpressionFocus | null>(null);
  const lifetime = useRef<AbortController | null>(null);
  /** Counts wholesale replacements, so a late answer about one document is never applied to another. */
  const documentId = useRef(0);
  /** A save whose answer never arrived: the host may or may not hold exactly this. */
  const unconfirmedSave = useRef<StrategyDefinition | null>(null);

  const fingerprint = useMemo(() => definitionFingerprint(definition), [definition]);
  const dirty = isDefinitionDirty(definition, baseline);
  const latestFingerprint = useRef(fingerprint);
  latestFingerprint.current = fingerprint;
  const aliases = useMemo(() => declaredAliases(definition), [definition]);

  // --- Reference data ---

  const refreshSaved = useCallback(async () => {
    try {
      const items = await getStrategyBuilderDefinitions({ signal: lifetime.current?.signal });
      if (!mounted.current) return;
      setSaved(items);
      setSavedError(null);
    } catch (error) {
      if (!mounted.current || isAbortError(error)) return;
      setSavedError(describeBuilderError(error, "read", "Saved definitions could not be loaded."));
    }
  }, []);

  useEffect(() => {
    mounted.current = true;
    const controller = new AbortController();
    lifetime.current = controller;
    const leave = () => {
      mounted.current = false;
      controller.abort();
    };
    if (offline) return leave;
    const options = { signal: controller.signal };
    void getStrategyBuilderCatalog(options)
      .then((value) => { if (!controller.signal.aborted) setCatalog(value); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted && !isAbortError(error)) {
          setCatalogError(describeBuilderError(error, "read", "The vocabulary could not be loaded."));
        }
      });
    void getStrategyBuilderExamples(options)
      .then((value) => { if (!controller.signal.aborted) setExamples(value); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted && !isAbortError(error)) {
          setExamplesError(describeBuilderError(error, "read", "The examples could not be loaded."));
        }
      });
    void refreshSaved();
    return leave;
  }, [offline, refreshSaved]);

  // --- Validation: debounced, and only the newest request may report ---

  useEffect(() => {
    if (offline) return undefined;
    const sequence = ++validationSequence.current;
    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      validateStrategyBuilderDefinition(definition, { signal: controller.signal })
        .then((result) => {
          if (sequence !== validationSequence.current || controller.signal.aborted) return;
          setValidation(result);
          setSettled({ fingerprint, failure: null });
        })
        .catch((error: unknown) => {
          if (sequence !== validationSequence.current || controller.signal.aborted || isAbortError(error)) return;
          setSettled({ fingerprint, failure: describeBuilderError(error, "read", "The definition could not be checked.") });
        });
    }, VALIDATION_DEBOUNCE_MS);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [definition, fingerprint, offline]);

  const validationCurrent = settled?.fingerprint === fingerprint;
  const validationFailure = validationCurrent ? settled?.failure ?? null : null;
  const summary = useMemo(
    () => summarizeValidation(validation, validationCurrent && !validationFailure, validationFailure),
    [validation, validationCurrent, validationFailure]
  );
  const diagnostics = useMemo(
    () => groupDiagnostics(definition, validation?.diagnostics ?? []),
    [definition, validation]
  );
  const instrumentCards = useMemo(() => buildInstrumentCards(definition, validation, utcToday()), [definition, validation]);
  const securityMasterUnavailable = isSecurityMasterUnavailable(validation);

  // --- Editing ---

  const setField = useCallback((path: string, value: unknown) => {
    setDefinition((current) => setDefinitionValue(current, path, value));
  }, []);

  /** Adds, removes or reorders rows. Row paths shift, so the remembered insertion point is dropped. */
  const editStructure = useCallback((update: (current: StrategyDefinition) => StrategyDefinition) => {
    expressionFocus.current = null;
    setFocusedExpression(null);
    setDefinition(update);
  }, []);

  const noteExpressionFocus = useCallback((path: string, start: number, end: number) => {
    expressionFocus.current = { path, start, end };
    setFocusedExpression(path);
  }, []);

  /** Writes at the cursor of the expression field last worked in; `compose` sees the text before the cursor. */
  const insertIntoExpression = useCallback((compose: (before: string) => string) => {
    const focus = expressionFocus.current;
    const current = focus ? getDefinitionValue(definition, focus.path) : undefined;
    if (!focus || typeof current !== "string") {
      setNotice({ tone: "info", text: NO_EXPRESSION_FOCUS_HINT });
      return;
    }
    const insert = compose(current.slice(0, focus.start));
    const next = insertAtCursor(current, focus.start, focus.end, insert);
    setDefinition((value) => setDefinitionValue(value, focus.path, next.text));
    expressionFocus.current = { path: focus.path, start: next.caret, end: next.caret };
    setPendingCaret({ path: focus.path, caret: next.caret });
  }, [definition]);

  const insertVocabulary = useCallback(
    (entry: VocabularyEntry) => insertIntoExpression((before) => vocabularyInsertText(entry, before, aliases)),
    [aliases, insertIntoExpression]
  );

  /** Inserts complete text such as `A.dividend_rate` from an instrument's reference card. */
  const insertExpressionText = useCallback((text: string) => insertIntoExpression(() => text), [insertIntoExpression]);

  useEffect(() => {
    if (!pendingCaret) return;
    const element = document.getElementById(fieldDomId(pendingCaret.path));
    if (element instanceof HTMLTextAreaElement || element instanceof HTMLInputElement) {
      element.focus();
      element.setSelectionRange(pendingCaret.caret, pendingCaret.caret);
    }
  }, [pendingCaret]);

  // --- Replacing the whole definition ---

  const confirmDiscard = useCallback(async () => !dirty || requestConfirmation(DISCARD_CHANGES_CONFIRMATION), [dirty]);

  const replaceDefinition = useCallback((
    next: StrategyDefinition,
    source: { origin: string; identity: SavedIdentity | null; stored: boolean }
  ) => {
    documentId.current += 1;
    unconfirmedSave.current = null;
    expressionFocus.current = null;
    setFocusedExpression(null);
    setDefinition(next);
    setIdentity(source.identity);
    // Only content that came from somewhere it can be fetched again starts clean.
    setBaseline(source.stored ? definitionFingerprint(next) : null);
    setOrigin(source.origin);
    setConflict(null);
  }, []);

  const newBlank = useCallback(async () => {
    if (dirty && !await confirmDiscard()) return;
    replaceDefinition(createBlankDefinition(), { origin: "New blank definition", identity: null, stored: true });
    setNotice(null);
  }, [confirmDiscard, dirty, replaceDefinition]);

  const loadExample = useCallback(async (example: StrategyBuilderExample) => {
    if (dirty && !await confirmDiscard()) return;
    replaceDefinition(fromServer(example.definition), { origin: `Example: ${example.title}`, identity: null, stored: true });
    setNotice({ tone: "info", text: `Loaded the example "${example.title}". Save it to keep your own copy.` });
  }, [confirmDiscard, dirty, replaceDefinition]);

  /** Applies JSON edited in place: still the same definition, so it keeps its saved identity. */
  const applyDefinition = useCallback((next: StrategyDefinition, label: string) => {
    expressionFocus.current = null;
    setFocusedExpression(null);
    setDefinition(next);
    setNotice({ tone: "info", text: label });
  }, []);

  /**
   * Loads a definition from a file. It is different content, so it is detached from whatever was
   * open: Save then asks for an identifier and cannot overwrite the previously open definition.
   */
  const importDefinition = useCallback((next: StrategyDefinition, label: string) => {
    replaceDefinition(next, { origin: "Imported from a file", identity: null, stored: false });
    setNotice({ tone: "info", text: label });
  }, [replaceDefinition]);

  /** Puts an unsaved draft back in the editor. Saving it still checks the revision it started from. */
  const resumeDraft = useCallback((draft: { name: string; definition: StrategyDefinition; base: SavedIdentity | null }, restored: boolean) => {
    replaceDefinition(draft.definition, { origin: `Unsaved draft: ${draft.name}`, identity: draft.base, stored: false });
    setNotice({ tone: "info", text: restored ? `Restored your unsaved work on "${draft.name}".` : `Opened the draft "${draft.name}". It is not saved yet.` });
  }, [replaceDefinition]);

  // --- Commands ---

  const command = useCallback(async (kind: BuilderCommand, task: () => Promise<void>, fallback: string) => {
    if (pending.current) return;
    pending.current = true;
    setBusy(kind);
    setNotice(null);
    try {
      await task();
    } catch (error) {
      if (mounted.current && !isAbortError(error)) {
        setNotice({ tone: "danger", text: describeBuilderError(error, kind === "opening" ? "read" : "manage", fallback) });
      }
    } finally {
      pending.current = false;
      if (mounted.current) setBusy(null);
    }
  }, []);

  const openSaved = useCallback(async (definitionId: string, options: { skipConfirm?: boolean } = {}) => {
    if (!options.skipConfirm && dirty && !await confirmDiscard()) return;
    const document = documentId.current;
    const content = latestFingerprint.current;
    void command("opening", async () => {
      const item = await getStrategyBuilderDefinition(definitionId, { signal: lifetime.current?.signal });
      if (!mounted.current) return;
      if (document !== documentId.current || content !== latestFingerprint.current) {
        // Work done since the click was never offered up for discarding.
        setNotice({ tone: "warning", text: `"${definitionId}" was not opened, because the editor changed while it was loading. Open it again to replace your changes.` });
        return;
      }
      replaceDefinition(fromServer(item.definition), {
        origin: `Saved definition: ${item.definitionId}`,
        identity: { definitionId: item.definitionId, revision: item.revision },
        stored: true
      });
      setNotice({ tone: "success", text: `Opened "${item.definition.name || item.definitionId}".` });
    }, "The saved definition could not be opened.");
  }, [command, confirmDiscard, dirty, replaceDefinition]);

  const save = useCallback((newId?: string) => {
    const request = buildSaveRequest(definition, newId ? { newId } : { identity });
    const submitted = fingerprint;
    const document = documentId.current;
    const accept = (stored: SavedIdentity, text: string) => {
      if (document !== documentId.current) {
        // The editor shows something else now; the save says nothing about that.
        setNotice({ tone: "success", text });
        return;
      }
      unconfirmedSave.current = null;
      setIdentity({ definitionId: stored.definitionId, revision: stored.revision });
      // Edits typed while the request was in flight stay unsaved.
      setBaseline(submitted);
      setOrigin(`Saved definition: ${stored.definitionId}`);
      setConflict(null);
      setNotice({ tone: "success", text });
    };
    void command("saving", async () => {
      try {
        const response = await saveStrategyBuilderDefinition(request);
        if (!mounted.current) return;
        accept(response.saved, response.validation.isRunnable
          ? `Saved as "${response.saved.definitionId}".`
          : `Saved as "${response.saved.definitionId}" as a draft: it still has errors and cannot be backtested yet.`);
        await refreshSaved();
      } catch (error) {
        const refused = readStrategyBuilderSaveConflict(error);
        if (!refused) {
          // Any answer from the host settles the save; only a missing one leaves it open.
          if ((!isApiError(error) || isHostUnreachable(error)) && document === documentId.current) unconfirmedSave.current = definition;
          throw error;
        }
        if (!mounted.current) return;
        // The answer to an earlier save can be lost after the host stored it. The revision then
        // moved on to exactly this content, which is the save succeeding and not a conflict.
        const stored = refused.currentRevision && request.definitionId
          ? await getStrategyBuilderDefinition(request.definitionId, { signal: lifetime.current?.signal }).catch(() => null)
          : null;
        if (!mounted.current) return;
        if (stored && sameDefinition(stored.definition, definition)) {
          accept(stored, `"${stored.definitionId}" already holds this version, so nothing was written again.`);
          await refreshSaved();
          return;
        }
        if (document !== documentId.current) return;
        if (stored && unconfirmedSave.current && sameDefinition(stored.definition, unconfirmedSave.current)) {
          // The newer revision is this operator's own earlier save, so these edits build on it.
          unconfirmedSave.current = null;
          setIdentity({ definitionId: stored.definitionId, revision: stored.revision });
          setNotice({ tone: "info", text: `Your earlier save of "${stored.definitionId}" had reached the host. Save again to store the changes you made since.` });
          void refreshSaved();
          return;
        }
        setConflict({
          kind: request.expectedRevision ? "changed" : "taken",
          definitionId: request.definitionId ?? null,
          currentRevision: refused.currentRevision,
          message: refused.message
        });
        void refreshSaved();
      }
    }, "The definition could not be saved.");
  }, [command, definition, fingerprint, identity, refreshSaved]);

  const reloadLatest = useCallback(() => {
    if (conflict?.definitionId) void openSaved(conflict.definitionId, { skipConfirm: true });
  }, [conflict, openSaved]);

  const dismissConflict = useCallback(() => setConflict(null), []);

  const removeSaved = useCallback(async (item: StrategyBuilderDefinitionSummary) => {
    if (!await requestConfirmation({
      title: `Delete the saved definition "${item.name || item.definitionId}"?`,
      consequence: "If it is open in the editor, its content stays there unsaved. This cannot be undone.",
      confirmLabel: "Delete definition", destructive: true
    })) return;
    void command("deleting", async () => {
      try {
        await deleteStrategyBuilderDefinition(item.definitionId, item.revision);
      } catch (error) {
        const refused = readStrategyBuilderSaveConflict(error);
        if (!refused) throw error;
        if (!mounted.current) return;
        setNotice({ tone: "warning", text: "This definition changed elsewhere, so it was not deleted. The list now shows the latest revision." });
        await refreshSaved();
        return;
      }
      if (!mounted.current) return;
      if (identity?.definitionId === item.definitionId) {
        // The editor keeps the content, which is now stored nowhere.
        setIdentity(null);
        setBaseline(null);
        setOrigin("Unsaved copy of a deleted definition");
      }
      setNotice({ tone: "success", text: `Deleted "${item.name || item.definitionId}".` });
      await refreshSaved();
    }, "The saved definition could not be deleted.");
  }, [command, identity, refreshSaved]);

  const updateBacktestForm = useCallback((update: (form: BacktestForm) => BacktestForm) => {
    if (!onWindowChange) return setBacktestForm(update);
    const next = update(backtestForm);
    setBacktestForm(next);
    if (next.from !== backtestForm.from || next.to !== backtestForm.to ||
        next.workingSetId !== backtestForm.workingSetId || next.benchmarkSymbol !== backtestForm.benchmarkSymbol) {
      onWindowChange(next);
    }
  }, [backtestForm, onWindowChange]);

  const runBacktest = useCallback(() => {
    if (!summary.runnable) return;
    const built = buildBacktestRequest(definition, backtestForm);
    if (built.ok === false) {
      setBacktestFormErrors(built.errors);
      return;
    }
    setBacktestFormErrors({});
    const submitted = fingerprint;
    void command("running", async () => {
      setBacktestError(null);
      try {
        // Only the single backtest asks for the per-day columns its charts draw; studies never do.
        // A run of a saved definition is counted as one more variant tried on it.
        const response = await runStrategyBuilderBacktest(
          { ...built.request, includeDailySeries: true },
          { signal: lifetime.current?.signal, countFor: identity?.definitionId });
        if (mounted.current) setBacktest({ fingerprint: submitted, formKey: JSON.stringify(backtestForm), response, definition, regimeSeries: built.request.regimeSeries ?? null });
      } catch (error) {
        if (!mounted.current || isAbortError(error)) return;
        setBacktest(null);
        setBacktestError(describeBuilderError(error, "manage", "The backtest could not be run."));
      }
    }, "The backtest could not be run.");
  }, [backtestForm, command, definition, fingerprint, identity?.definitionId, summary.runnable]);

  // --- Research studies (state lives in `useStrategyBuilderStudies`) ---

  // Keyed on its text, so an edit to the benchmark alone keeps the same settings for the studies.
  const studyFormKey = JSON.stringify(studyBacktestForm(backtestForm));
  const studyForm = useMemo(() => JSON.parse(studyFormKey) as BacktestForm, [studyFormKey]);

  /**
   * The request the backtest settings describe for a study, or null after marking what is wrong
   * with them. It names no benchmark: only the single backtest reports one.
   */
  const checkedBacktestRequest = useCallback((): StrategyBuilderBacktestRequest | null => {
    const built = buildBacktestRequest(definition, studyForm);
    if (built.ok === false) {
      setBacktestFormErrors(built.errors);
      return null;
    }
    setBacktestFormErrors({});
    return built.request;
  }, [studyForm, definition]);

  /** Runs a study as the one request in flight, so it and the other commands wait for each other. */
  const runStudy = useCallback(
    (task: (signal: AbortSignal | undefined) => Promise<void>) =>
      command("studying", () => task(lifetime.current?.signal), "The study could not be run."),
    [command]
  );

  /**
   * Runs a scan, or a save or delete of a saved scan, as the one request in flight.
   * The task reports its own failures where the operator started it.
   */
  const runExclusive = useCallback(
    (kind: "scanning" | "keeping", task: (signal: AbortSignal | undefined) => Promise<void>) =>
      command(kind, () => task(lifetime.current?.signal), "The request could not be completed."),
    [command]
  );

  /**
   * Writes symbols into the definition's instruments, by alias (case-insensitively, as the scan
   * service matches them). Aliases the definition does not declare are skipped. Nothing is saved.
   */
  const applyInstrumentSymbols = useCallback((symbols: Record<string, string>) => {
    const wanted = new Map(Object.entries(symbols).map(([alias, symbol]) => [alias.trim().toUpperCase(), symbol.trim()]));
    const applied = definition.instruments
      .map((instrument) => ({ alias: instrument.alias, symbol: wanted.get(instrument.alias.trim().toUpperCase()) }))
      .filter((entry): entry is { alias: string; symbol: string } => Boolean(entry.symbol));
    if (applied.length === 0) return;
    setDefinition((current) => ({
      ...current,
      instruments: current.instruments.map((instrument) => {
        const symbol = wanted.get(instrument.alias.trim().toUpperCase());
        return symbol ? { ...instrument, symbol } : instrument;
      })
    }));
    setNotice({
      tone: "info",
      text: `Set ${applied.map((entry) => `${entry.alias} to ${entry.symbol}`).join(" and ")} in the definition's instruments. It is not saved yet.`
    });
  }, [definition.instruments]);

  /** Writes a study's parameter values over the definition's own; names it does not declare are skipped. */
  const applyParameters = useCallback((values: Record<string, number>) => {
    const applied = Object.entries(values).filter(([name, value]) => name in definition.parameters && Number.isFinite(value));
    if (applied.length === 0) return;
    setDefinition((current) => ({ ...current, parameters: { ...current.parameters, ...Object.fromEntries(applied) } }));
    setNotice({
      tone: "info",
      text: `Applied ${applied.map(([name, value]) => `${name} = ${value}`).join(", ")} to the definition. It is not saved yet.`
    });
  }, [definition.parameters]);

  return {
    definition, dirty, identity, origin, aliases, fingerprint,
    catalog, catalogError, examples, examplesError, saved, savedError,
    summary, diagnostics, expandedSeries: validation?.expandedSeries ?? null, instrumentCards, securityMasterUnavailable,
    busy, notice, conflict,
    backtestForm, backtestFormErrors, backtestError,
    backtestResult: backtest?.response ?? null,
    backtestDefinition: backtest?.definition ?? null,
    backtestRegimeSeries: backtest?.regimeSeries ?? null,
    backtestStale: backtest !== null && backtest.fingerprint !== fingerprint,
    backtestInputsChanged: backtest !== null && backtest.formKey !== JSON.stringify(backtestForm),
    focusedExpression,
    setField, editStructure, noteExpressionFocus, insertVocabulary, insertExpressionText,
    newBlank, loadExample, resumeDraft, applyDefinition, importDefinition, confirmDiscard,
    openSaved, save, reloadLatest, dismissConflict, removeSaved, refreshSaved,
    updateBacktestForm, runBacktest,
    checkedBacktestRequest, runStudy, applyParameters,
    runExclusive, applyInstrumentSymbols,
    dismissNotice: () => setNotice(null)
  };
}

export type StrategyBuilderState = ReturnType<typeof useStrategyBuilder>;
