import { describeOperatingScope, operatingScopeKey } from "@/lib/operating-scope/recent-scopes";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { ScopePeriodField } from "@/components/meridian/scope-period-field";
import { searchSymbolsQuery, type ConfiguredSymbolMatch } from "@/lib/api/market-data.api";
import { isApiError } from "@/lib/api-errors";
import {
  normalizeOperatingContextSymbol,
  type AppShellOperatingScopeInput,
  type OperatingScopeApplicability,
  type AppShellOperatingScopeQueryKey
} from "@/app-shell.operating-scope";
import type { ScopeFundAccountOption } from "@/lib/operating-scope/fund-accounts";
import { describeAccountListNarrowing } from "@/lib/operating-scope/fund-scope-narrowing";
import type { OperatingScopeWindow } from "@/lib/operating-scope/period";
import {
  accountConflictsWithScope,
  constrainScopeOptions,
  fundConflictsWithEntity,
  mergeScopeAccountOptions,
  scopeStructureHelp,
  UNAVAILABLE_SCOPE_STRUCTURE,
  type ScopeStructureOptions
} from "@/lib/operating-scope/structure-options";

const SYMBOL_SEARCH_DEBOUNCE_MS = 250;
const SYMBOL_SEARCH_MIN_LENGTH = 2;
const SYMBOL_SUGGESTION_LIMIT = 8;
const RETAINED_FIELDS = [
  ["runId", "Run", "runId"]
] as const;

type SymbolSearchState = {
  query: string;
  status: "idle" | "loading" | "ready" | "denied" | "error";
  records: ConfiguredSymbolMatch[];
};

export interface ScopePickerProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  scope: AppShellOperatingScopeInput;
  fundAccounts: ScopeFundAccountOption[];
  /**
   * Entities, funds and their accounts the operator may scope to (`/api/workstation/scope-options`,
   * or the organization graph on an older host). When it is unavailable (not loaded, or the read
   * failed) the entity and fund fields take a typed id and nothing is narrowed; when it loaded with
   * an empty list, that field takes a typed id too.
   */
  structure?: ScopeStructureOptions;
  /** True while the organization read model is loading. */
  structureLoading?: boolean;
  /** The clock period presets are computed on; injectable for tests. */
  now?: Date;
  onApply: (next: AppShellOperatingScopeInput) => void;
  scopeDimensionsInEffect?: AppShellOperatingScopeQueryKey[];
  scopeApplicability?: OperatingScopeApplicability;
  /** Recently applied scopes, newest first (C1); choosing one loads it into the draft. */
  recentScopes?: AppShellOperatingScopeInput[];
  /** The signed-in operator's saved default scope, or null when none is saved. */
  defaultScope?: AppShellOperatingScopeInput | null;
  /** Saves the draft as the operator's default (null clears it). Omit to hide the default controls. */
  onSaveDefault?: (scope: AppShellOperatingScopeInput | null) => Promise<void> | void;
  /** On-demand workflow detail shown under the scope controls; following a link in it closes the picker. */
  workflowContext?: ReactNode;
  /** Overridable for tests. */
  searchSymbols?: typeof searchSymbolsQuery;
}

/** Draft-only editing: all scope dimensions remain inspectable, and only Apply changes scope. */
export function ScopePicker({
  open,
  onOpenChange,
  scope,
  fundAccounts,
  structure = UNAVAILABLE_SCOPE_STRUCTURE,
  structureLoading = false,
  now,
  onApply,
  scopeDimensionsInEffect,
  scopeApplicability,
  recentScopes = [],
  defaultScope = null,
  onSaveDefault,
  workflowContext,
  searchSymbols = searchSymbolsQuery
}: ScopePickerProps) {
  const [defaultStatus, setDefaultStatus] = useState<string | null>(null);
  const [symbol, setSymbol] = useState("");
  const [entityId, setEntityId] = useState("");
  const [fundId, setFundId] = useState("");
  const [structureNote, setStructureNote] = useState<string | null>(null);
  const [period, setPeriod] = useState<OperatingScopeWindow>({});
  const [fundAccountId, setFundAccountId] = useState("");
  const [provider, setProvider] = useState("");
  const [retained, setRetained] = useState<AppShellOperatingScopeInput>({});
  const [clearStaged, setClearStaged] = useState(false);
  const [search, setSearch] = useState<SymbolSearchState>({ query: "", status: "idle", records: [] });
  const [retry, setRetry] = useState(0);
  const [dismissed, setDismissed] = useState(false);
  const [symbolFocused, setSymbolFocused] = useState(false);
  const [activeIndex, setActiveIndex] = useState(-1);
  const symbolRef = useRef<HTMLInputElement>(null);
  const suggestionsRef = useRef<HTMLUListElement>(null);
  const id = useId();
  const suggestionsId = `${id}-suggestions`;
  const symbolQuery = symbol.trim();
  const symbolError = symbolQuery && normalizeOperatingContextSymbol(symbolQuery) !== symbolQuery.toUpperCase()
    ? "Applying this scope would change the symbol. Correct the identifier or clear it." : null;
  const currentSearch = search.query === symbolQuery ? search : { query: symbolQuery, status: "loading", records: [] };
  const suggestions = currentSearch.records;
  const listOpen = symbolFocused && !dismissed && suggestions.length > 0;
  const accountOptions = mergeScopeAccountOptions(structure, fundAccounts);
  const constrained = constrainScopeOptions(structure, accountOptions, { entityId, fundId });
  const withCurrent = <T extends { id: string; label: string }>(options: T[], current: string) =>
    current.trim() && !options.some((option) => option.id.toLowerCase() === current.trim().toLowerCase())
      ? [...options, { id: current.trim(), label: `${current.trim()} (not in your list)` } as T]
      : options;
  // GUID case may differ between a link and the read model; select the listed option either way.
  const selectValue = (options: { id: string }[], current: string) =>
    options.find((option) => option.id.toLowerCase() === current.trim().toLowerCase())?.id ?? current;
  const chooseEntity = (next: string) => {
    setEntityId(next);
    const cleared: string[] = [];
    let nextFund = fundId;
    if (fundConflictsWithEntity(structure, accountOptions, fundId, next)) {
      nextFund = "";
      setFundId("");
      cleared.push("fund");
    }
    if (accountConflictsWithScope(structure, accountOptions, fundAccountId, { entityId: next, fundId: nextFund })) {
      setFundAccountId("");
      cleared.push("fund account");
    }
    setStructureNote(cleared.length > 0 ? `Cleared the ${cleared.join(" and ")}: not under the chosen entity.` : null);
  };
  const chooseFund = (next: string) => {
    setFundId(next);
    if (accountConflictsWithScope(structure, accountOptions, fundAccountId, { entityId, fundId: next })) {
      setFundAccountId("");
      setStructureNote("Cleared the fund account: not in the chosen fund.");
    } else {
      setStructureNote(null);
    }
  };
  const structureHelp = scopeStructureHelp(structure, structureLoading);
  // Shared with the inline account picker, so both say the same thing about the same narrowing.
  const accountNarrowing = describeAccountListNarrowing(constrained, { entityId, fundId });

  useEffect(() => {
    if (!open) return;
    setSymbol(scope.symbol ?? "");
    setEntityId(scope.entityId ?? "");
    setFundId(scope.fundId ?? "");
    setStructureNote(null);
    setFundAccountId(scope.fundAccountId ?? "");
    setProvider(scope.provider ?? "");
    setRetained({ runId: scope.runId });
    setPeriod({ from: scope.from, to: scope.to, date: scope.date, asOf: scope.asOf });
    setClearStaged(false);
    setDismissed(false);
    setActiveIndex(-1);
    setDefaultStatus(null);
    setSearch({ query: "", status: "idle", records: [] });
  }, [open, scope.entityId, scope.fundId, scope.symbol, scope.fundAccountId, scope.provider, scope.runId, scope.from, scope.to, scope.date, scope.asOf]);

  useEffect(() => {
    if (!open || dismissed || symbolQuery.length < SYMBOL_SEARCH_MIN_LENGTH) return;
    let active = true;
    const controller = new AbortController();
    setSearch({ query: symbolQuery, status: "loading", records: [] });
    const timer = window.setTimeout(() => {
      void searchSymbols(symbolQuery, { signal: controller.signal }).then((records) => {
        if (active) setSearch({ query: symbolQuery, status: "ready", records: records.slice(0, SYMBOL_SUGGESTION_LIMIT) });
      }).catch(error => {
        const denied = isApiError(error) && (error.status === 401 || error.status === 403);
        if (active) setSearch({ query: symbolQuery, status: denied ? "denied" : "error", records: [] });
      });
    }, SYMBOL_SEARCH_DEBOUNCE_MS);
    return () => {
      active = false;
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [open, dismissed, searchSymbols, symbolQuery, retry]);

  useEffect(() => {
    if (listOpen && activeIndex >= 0) {
      suggestionsRef.current?.children[activeIndex]?.scrollIntoView?.({ block: "nearest" });
    }
  }, [activeIndex, listOpen]);

  const chooseSymbol = (record: ConfiguredSymbolMatch) => {
    setSymbol(record.symbol);
    setDismissed(true);
    setActiveIndex(-1);
    symbolRef.current?.focus();
  };
  const draftScope = (): AppShellOperatingScopeInput => {
    const next = {
      entityId: entityId.trim() || null,
      fundId: fundId.trim() || null,
      symbol: normalizeOperatingContextSymbol(symbol),
      fundAccountId: fundAccountId.trim() || null,
      provider: provider.trim() || null,
      runId: retained.runId ?? null,
      from: period.from ?? null,
      to: period.to ?? null,
      date: period.date ?? null,
      asOf: period.asOf ?? null
    };
    return Object.values(next).some(Boolean) ? next : {};
  };
  const applicability = (key: AppShellOperatingScopeQueryKey) => {
    const evidence = scopeApplicability?.[key];
    if (!evidence) return scopeDimensionsInEffect
      ? scopeDimensionsInEffect.includes(key) ? "Applied on this screen" : "Retained for other screens"
      : "Carried across the workstation";
    if (evidence.status === "retained") return "Retained for other screens";
    const draft = draftScope();
    const fields = key === "window" ? ["from", "to", "date", "asOf"] as const : [key] as const;
    if (fields.some((field) => (scope[field] ?? null) !== (draft[field] ?? null))) return "Pending change";
    if (evidence.status === "unavailable") return `Scope unavailable for ${evidence.dataset}`;
    if (evidence.status === "required") return `Required for ${evidence.dataset}`;
    return fields.some((field) => scope[field]) ? `Applied to ${evidence.dataset}` : `Available for ${evidence.dataset}`;
  };
  // A field cleared on its own (null) stays listed so the operator sees the staged change and can
  // keep it; Clear scope resets the whole draft (undefined) and removes the section.
  const showRetained = (key: (typeof RETAINED_FIELDS)[number][0]) =>
    Boolean(retained[key]) || (retained[key] === null && Boolean(scope[key]));
  const apply = () => {
    onApply(draftScope());
    onOpenChange(false);
  };
  // A recent or default scope only loads into the draft; Apply stays the one action that changes scope.
  const loadDraft = (next: AppShellOperatingScopeInput) => {
    setSymbol(next.symbol ?? "");
    setEntityId(next.entityId ?? "");
    setFundId(next.fundId ?? "");
    setStructureNote(null);
    setFundAccountId(next.fundAccountId ?? "");
    setProvider(next.provider ?? "");
    setRetained({ runId: next.runId });
    setPeriod({ from: next.from, to: next.to, date: next.date, asOf: next.asOf });
    setClearStaged(false);
    setDismissed(true);
    setActiveIndex(-1);
  };
  const saveDefault = async (next: AppShellOperatingScopeInput | null) => {
    if (!onSaveDefault) return;
    try {
      await onSaveDefault(next);
      setDefaultStatus(next ? "Saved as your default scope." : "Default scope cleared.");
    } catch {
      setDefaultStatus("Your default scope could not be saved. Your current scope is unchanged.");
    }
  };
  const clearAll = () => {
    setSymbol("");
    setEntityId("");
    setFundId("");
    setStructureNote(null);
    setFundAccountId("");
    setProvider("");
    setRetained({});
    setPeriod({});
    setClearStaged(true);
    setDismissed(true);
    setActiveIndex(-1);
  };

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent aria-labelledby={`${id}-title`} aria-describedby={`${id}-description`} className="flex flex-col">
        <DialogHeader>
          <DialogTitle id={`${id}-title`}>Operating scope</DialogTitle>
          <DialogDescription id={`${id}-description`}>
            Set the entity, fund, fund account, period, subject, and provider carried across the workstation. Each screen applies the dimensions it supports. Changes take effect when you apply.
          </DialogDescription>
        </DialogHeader>
        <div className="-mx-1 min-h-0 space-y-3 overflow-y-auto overscroll-contain px-1 py-2">
          <div>
            <label className="text-sm font-medium text-foreground" htmlFor={`${id}-entity`}>Entity</label>
            {structure.entities.length > 0 ? (
              <Select id={`${id}-entity`} aria-describedby={`${id}-entity-help`} value={selectValue(constrained.entities, entityId)} onChange={(event) => chooseEntity(event.target.value)}>
                <option value="">All authorized</option>
                {withCurrent(constrained.entities, entityId).map((entity) => <option key={entity.id} value={entity.id}>{entity.label}</option>)}
              </Select>
            ) : (
              <Input id={`${id}-entity`} autoComplete="off" aria-describedby={`${id}-entity-help`} placeholder="Entity id (blank for all authorized)" value={entityId} onChange={(event) => chooseEntity(event.target.value)} />
            )}
            <p id={`${id}-entity-help`} className="mt-1 text-xs text-muted-foreground">{applicability("entityId")}</p>
          </div>
          <div>
            <label className="text-sm font-medium text-foreground" htmlFor={`${id}-fund`}>Fund</label>
            {structure.funds.length > 0 ? (
              <Select id={`${id}-fund`} aria-describedby={`${id}-fund-scope-help`} value={selectValue(constrained.funds, fundId)} onChange={(event) => chooseFund(event.target.value)}>
                <option value="">All authorized</option>
                {withCurrent(constrained.funds, fundId).map((fund) => <option key={fund.id} value={fund.id}>{fund.label}</option>)}
              </Select>
            ) : (
              <Input id={`${id}-fund`} autoComplete="off" aria-describedby={`${id}-fund-scope-help`} placeholder="Fund id (blank for all authorized)" value={fundId} onChange={(event) => chooseFund(event.target.value)} />
            )}
            <p id={`${id}-fund-scope-help`} className="mt-1 text-xs text-muted-foreground">
              {applicability("fundId")}
              {constrained.fundsConstrained ? `. Showing ${constrained.funds.length} fund${constrained.funds.length === 1 ? "" : "s"} holding the chosen entity.` : null}
            </p>
            {structureHelp ? <p role="status" className="mt-1 text-xs text-muted-foreground">{structureHelp}</p> : null}
            {structureNote ? <p role="status" className="mt-1 text-xs text-muted-foreground">{structureNote}</p> : null}
          </div>
          <div>
            <label className="text-sm font-medium text-foreground" htmlFor={`${id}-symbol`}>Subject symbol</label>
            <Input
              ref={symbolRef}
              id={`${id}-symbol`}
              role="combobox"
              aria-autocomplete="list"
              aria-expanded={listOpen}
              aria-invalid={!!symbolError}
              aria-controls={listOpen ? suggestionsId : undefined}
              aria-activedescendant={listOpen && activeIndex >= 0 ? `${id}-option-${activeIndex}` : undefined}
              aria-describedby={`${id}-symbol-help ${id}-search-status`}
              autoComplete="off"
              placeholder="e.g. AAPL"
              value={symbol}
              onChange={(event) => { setSymbol(event.target.value); setDismissed(false); setActiveIndex(-1); }}
              onFocus={() => { setSymbolFocused(true); setDismissed(false); }}
              onBlur={() => { setSymbolFocused(false); setActiveIndex(-1); }}
              onKeyDown={(event) => {
                if ((event.key === "ArrowDown" || event.key === "ArrowUp") && listOpen) {
                  event.preventDefault();
                  setActiveIndex((index) => event.key === "ArrowDown"
                    ? (index + 1) % suggestions.length
                    : (index <= 0 ? suggestions.length : index) - 1);
                } else if (event.key === "Enter" && listOpen && activeIndex >= 0) {
                  event.preventDefault();
                  chooseSymbol(suggestions[activeIndex]);
                } else if (event.key === "Escape" && listOpen) {
                  event.preventDefault();
                  event.stopPropagation();
                  setDismissed(true);
                  setActiveIndex(-1);
                }
              }}
            />
            <p id={`${id}-symbol-help`} className="mt-1 text-xs text-muted-foreground">
              {applicability("symbol")}. {symbolError ?? "You can also enter a symbol manually."}
            </p>
            <p id={`${id}-search-status`} role="status" className="mt-1 text-xs text-muted-foreground">
              {!dismissed && symbolQuery.length >= SYMBOL_SEARCH_MIN_LENGTH ? (
                currentSearch.status === "loading" ? "Searching symbols…" :
                currentSearch.status === "denied" ? "Sign in with market data access for suggestions. Your input is retained." :
                currentSearch.status === "error" ? "Symbol search failed. Your input is retained." :
                currentSearch.status === "ready" ? suggestions.length > 0 ? `${suggestions.length} symbol suggestion${suggestions.length === 1 ? "" : "s"} available.` : "No matching symbols. You can enter a symbol manually." : null
              ) : null}
            </p>
            {!dismissed && (currentSearch.status === "error" || currentSearch.status === "denied") && symbolQuery.length >= SYMBOL_SEARCH_MIN_LENGTH ? (
              <Button type="button" size="sm" variant="outline" onClick={() => {
                symbolRef.current?.focus();
                setRetry(value => value + 1);
              }}>Retry symbol search</Button>
            ) : null}
            {listOpen ? (
              <ul ref={suggestionsRef} id={suggestionsId} role="listbox" className="mt-1 max-h-40 overflow-y-auto rounded-md border border-border/70 bg-background" aria-label="Symbol suggestions">
                {suggestions.map((record, index) => (
                  <li
                    key={`${record.symbol}-${record.exchange ?? record.provider ?? ""}-${record.currency ?? ""}-${index}`}
                    id={`${id}-option-${index}`}
                    role="option"
                    aria-selected={activeIndex === index}
                    className={`flex cursor-pointer items-center justify-between gap-2 px-3 py-1.5 text-sm hover:bg-secondary/60 ${activeIndex === index ? "bg-secondary" : ""}`}
                    onMouseDown={(event) => event.preventDefault()}
                    onClick={() => chooseSymbol(record)}
                  >
                    <span className="font-mono">{record.symbol}</span>
                    <span className="text-xs text-muted-foreground">
                      {[record.exchange, record.currency, record.provider].filter(Boolean).join(" · ")}
                    </span>
                  </li>
                ))}
              </ul>
            ) : null}
          </div>
          <div>
            <label className="text-sm font-medium text-foreground" htmlFor={`${id}-fund-account`}>Fund account</label>
            <Input id={`${id}-fund-account`} autoComplete="off" list={constrained.accounts.length > 0 ? `${id}-fund-accounts` : undefined} aria-describedby={`${id}-fund-help`} placeholder="Fund account id" value={fundAccountId} onChange={(event) => setFundAccountId(event.target.value)} />
            <p id={`${id}-fund-help`} className="mt-1 text-xs text-muted-foreground">{applicability("fundAccountId")}{accountNarrowing ? `. ${accountNarrowing}` : null}</p>
            {constrained.accounts.length > 0 ? <datalist id={`${id}-fund-accounts`} data-testid="scope-fund-account-options">{constrained.accounts.map((account) => <option key={account.id} value={account.id}>{account.label}</option>)}</datalist> : null}
          </div>
          <div>
            <ScopePeriodField value={period} onChange={setPeriod} applicability={applicability("window")} now={now} />
          </div>
          <div>
            <label className="text-sm font-medium text-foreground" htmlFor={`${id}-provider`}>Provider</label>
            <Input id={`${id}-provider`} autoComplete="off" aria-describedby={`${id}-provider-help`} placeholder="e.g. alpaca" value={provider} onChange={(event) => setProvider(event.target.value)} />
            <p id={`${id}-provider-help`} className="mt-1 text-xs text-muted-foreground">{applicability("provider")}</p>
          </div>
          {scopeApplicability?.runId.status === "required" ? (
            <p className="text-xs text-muted-foreground">Choose a run in the Run ledger's Strategy run field; this picker only keeps or clears a run.</p>
          ) : null}
          {RETAINED_FIELDS.some(([key]) => showRetained(key)) ? (
            <section aria-label="Retained scope" className="rounded-sm border border-border p-3">
              <h3 className="text-sm font-medium">Retained scope</h3>
              <p className="mt-1 text-xs text-muted-foreground">Set by the originating workflow. You can clear it here without changing the other scope fields.</p>
              <dl className="mt-2 space-y-2 text-xs">
                {RETAINED_FIELDS.filter(([key]) => showRetained(key)).map(([key, label, dimension]) => (
                  <div key={key} className="grid grid-cols-[4rem_minmax(0,1fr)] gap-x-2">
                    <dt className="text-muted-foreground">{label}</dt>
                    <dd className="break-words">
                      <span className="flex items-start justify-between gap-2">
                        {retained[key] ? <span className="font-mono">{retained[key]}</span> : <span className="text-muted-foreground">Cleared</span>}
                        {retained[key] ? (
                          <Button type="button" size="sm" variant="ghost" aria-label={`Clear ${label.toLowerCase()} ${retained[key]}`}
                            onClick={() => setRetained((previous) => ({ ...previous, [key]: null }))}>
                            Clear {label.toLowerCase()}
                          </Button>
                        ) : (
                          <Button type="button" size="sm" variant="ghost" aria-label={`Keep ${label.toLowerCase()} ${scope[key]}`}
                            onClick={() => setRetained((previous) => ({ ...previous, [key]: scope[key] }))}>
                            Keep
                          </Button>
                        )}
                      </span>
                      <span className="mt-0.5 block text-muted-foreground">
                        {retained[key] ? applicability(dimension) : "Pending change. Apply scope to save, or Keep to restore it."}
                      </span>
                    </dd>
                  </div>
                ))}
              </dl>
            </section>
          ) : null}
          {recentScopes.length > 0 || onSaveDefault ? (
            <section aria-label="Saved scopes" className="space-y-3 rounded-sm border border-border p-3">
              {recentScopes.length > 0 ? (
                <div>
                  <h3 className="text-sm font-medium">Recent scopes</h3>
                  <ul className="mt-1.5 flex flex-wrap gap-1.5">
                    {recentScopes.map((recent) => (
                      <li key={operatingScopeKey(recent)}>
                        <Button type="button" size="sm" variant="outline" onClick={() => loadDraft(recent)} aria-label={`Use recent scope ${describeOperatingScope(recent)}`}>
                          {describeOperatingScope(recent)}
                        </Button>
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}
              {onSaveDefault ? (
                <div>
                  <h3 className="text-sm font-medium">My default</h3>
                  <p className="mt-0.5 text-xs text-muted-foreground">
                    {defaultScope
                      ? `${describeOperatingScope(defaultScope)}. Applied when you open the workstation with no scope in the link.`
                      : "No default saved. Save one to start every session, on any machine, with this scope."}
                  </p>
                  <div className="mt-1.5 flex flex-wrap gap-1.5">
                    {defaultScope ? <Button type="button" size="sm" variant="ghost" onClick={() => loadDraft(defaultScope)}>Use my default</Button> : null}
                    <Button type="button" size="sm" variant="ghost" disabled={!!symbolError} disabledReason={symbolError}
                      onClick={() => void saveDefault(draftScope())}>Save as my default</Button>
                    {defaultScope ? <Button type="button" size="sm" variant="ghost" onClick={() => void saveDefault(null)}>Clear default</Button> : null}
                  </div>
                  {defaultStatus ? <p role="status" className="mt-1 text-xs text-muted-foreground">{defaultStatus}</p> : null}
                </div>
              ) : null}
            </section>
          ) : null}
          {clearStaged ? <p role="status" className="text-sm text-muted-foreground">Scope reset staged, including entity, fund, period and run context. Apply scope to save these changes, or Cancel to keep the current scope.</p> : null}
          {workflowContext ? (
            <div
              className="scope-picker-workflow-context"
              onClick={(event) => {
                if ((event.target as Element).closest("a")) onOpenChange(false);
              }}
            >
              {workflowContext}
            </div>
          ) : null}
        </div>
        <div className="flex shrink-0 flex-wrap items-center justify-between gap-3 border-t border-border pt-3">
          <Button type="button" size="sm" variant="ghost" onClick={clearAll}>Clear scope</Button>
          <div className="flex items-center gap-2">
            <Button type="button" size="sm" variant="outline" onClick={() => onOpenChange(false)}>Cancel</Button>
            <Button type="button" size="sm" disabled={!!symbolError} disabledReason={symbolError} onClick={apply}>Apply scope</Button>
          </div>
        </div>
      </DialogContent>
    </Dialog>
  );
}
