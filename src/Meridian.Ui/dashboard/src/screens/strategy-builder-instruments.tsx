// Security Master support for the Strategy Builder's instruments: a symbol field that can search
// the Security Master, and the reference card the latest validation returned for an instrument.
import { useEffect, useRef, useState } from "react";
import { StatusBadge } from "@/design-system/status";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { searchSecurities } from "@/lib/api";
import { isAbortError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { FieldFrame, readText, useBuilderEditor } from "@/screens/strategy-builder-fields";
import {
  buildSecuritySearchOptions,
  describeSecuritySearchFailure,
  removeMapEntry,
  suggestAlias,
  type SecuritySearchOption
} from "@/screens/strategy-builder-screen.view-model";

export const SECURITY_SEARCH_DEBOUNCE_MS = 250;
const SECURITY_SEARCH_MIN_LENGTH = 2;
const NO_ALIAS_REASON = "Give the instrument an alias first; recorded data is read through it.";

type SearchOutcome =
  | { query: string; options: SecuritySearchOption[]; failure: null }
  | { query: string; options: null; failure: string };

interface SymbolFieldProps {
  index: number;
  context: string;
  /** Set once search is known to be unusable for this visit (no permission); searching then stops everywhere. */
  searchBlocked: boolean;
  onSearchBlocked: (message: string) => void;
}

/**
 * The instrument's symbol. Typing always edits the symbol directly, so a symbol the Security
 * Master does not know stays usable; matches are an optional shortcut offered underneath.
 */
export function InstrumentSymbolField({ index, context, searchBlocked, onSearchBlocked }: SymbolFieldProps) {
  const { definition, setField } = useBuilderEditor();
  const path = `instruments[${index}].symbol`;
  // Only text the operator typed here is searched; a symbol that arrived with a loaded definition is not.
  const [query, setQuery] = useState<string | null>(null);
  const [outcome, setOutcome] = useState<SearchOutcome | null>(null);
  const sequence = useRef(0);
  const trimmed = query?.trim() ?? "";
  const active = !searchBlocked && trimmed.length >= SECURITY_SEARCH_MIN_LENGTH;

  useEffect(() => {
    const generation = ++sequence.current;
    if (!active) return;
    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      searchSecurities(trimmed, 8, true, { signal: controller.signal })
        .then((entries) => {
          if (controller.signal.aborted || generation !== sequence.current) return;
          setOutcome({ query: trimmed, options: buildSecuritySearchOptions(entries), failure: null });
        })
        .catch((error: unknown) => {
          if (controller.signal.aborted || generation !== sequence.current || isAbortError(error)) return;
          const failure = describeSecuritySearchFailure(error);
          if (failure.permanent) onSearchBlocked(failure.message);
          else setOutcome({ query: trimmed, options: null, failure: failure.message });
        });
    }, SECURITY_SEARCH_DEBOUNCE_MS);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [active, onSearchBlocked, trimmed]);

  const current = active && outcome?.query === trimmed ? outcome : null;
  const choose = (option: SecuritySearchOption) => {
    setField(path, option.symbol);
    if (!definition.instruments[index]?.alias.trim()) setField(`instruments[${index}].alias`, suggestAlias(definition));
    setQuery(null);
  };

  return (
    <FieldFrame path={path} label="Symbol" context={context}
      hint={searchBlocked ? undefined : "Type to search the Security Master, or enter any symbol."}>
      {(control) => (
        <>
          <Input
            id={control.id}
            aria-label={control.ariaLabel}
            aria-describedby={control.describedBy}
            error={control.invalid}
            className="font-mono"
            value={readText(definition, path)}
            placeholder="SPY"
            autoComplete="off"
            autoCapitalize="characters"
            spellCheck={false}
            onChange={(event) => {
              setField(path, event.target.value);
              setQuery(event.target.value);
            }}
            onKeyDown={(event) => {
              if (event.key === "Escape" && query !== null) {
                event.stopPropagation();
                setQuery(null);
              }
            }}
          />
          {active ? (
            <div role="group" aria-label={`${context} Security Master matches`} className="mt-1 rounded-[var(--radius-card)] border border-border/70 bg-card p-2">
              <p role="status" className="text-xs leading-5 text-muted-foreground">
                {!current ? "Searching the Security Master."
                  : current.failure ?? (current.options.length === 0
                    ? "No match in the Security Master. You can still use this symbol."
                    : `${pluralizeCount(current.options.length, "match", { plural: "matches" })}. Choose one, or keep typing.`)}
              </p>
              {current?.options && current.options.length > 0 ? (
                <ul className="mt-1 space-y-1">
                  {current.options.map((option) => (
                    <li key={option.securityId}>
                      <button
                        type="button"
                        aria-label={`Use ${option.symbol}: ${option.displayName}`}
                        className="w-full min-w-0 rounded-[var(--radius-button)] border border-transparent px-2 py-1.5 text-left hover:border-border hover:bg-[var(--ws-row-hover)] focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]"
                        onClick={() => choose(option)}
                      >
                        <span className="flex flex-wrap items-baseline gap-x-2">
                          <code className="font-mono text-sm text-foreground">{option.symbol}</code>
                          {option.symbolKind ? <span className="text-xs text-warning">{option.symbolKind}, not a ticker</span> : null}
                          <span className="min-w-0 text-sm text-foreground">{option.displayName}</span>
                        </span>
                        {option.detail ? <span className="block text-xs leading-5 text-muted-foreground">{option.detail}</span> : null}
                      </button>
                    </li>
                  ))}
                </ul>
              ) : null}
            </div>
          ) : null}
        </>
      )}
    </FieldFrame>
  );
}

function InsertButton({ text }: { text: string | null }) {
  const { insertExpressionText } = useBuilderEditor();
  return (
    <Button type="button" size="sm" variant="ghost" disabled={text === null} disabledReason={text === null ? NO_ALIAS_REASON : null}
      aria-label={text ? `Insert ${text}` : "Insert into an expression"} onClick={() => { if (text) insertExpressionText(text); }}>
      {text ? <>Insert <code className="ml-1 font-mono">{text}</code></> : "Insert"}
    </Button>
  );
}

/** What the Security Master holds for the instrument, from the latest validation. Renders nothing when that is unknown. */
export function InstrumentReferenceCard({ index }: { index: number }) {
  const { instrumentCards, editStructure, securityMasterUnavailable } = useBuilderEditor();
  const card = instrumentCards[index];
  // With no Security Master every card would say the same thing; the section says it once instead.
  if (!card || securityMasterUnavailable) return null;
  const context = `Instrument ${index + 1}`;
  const constantsPath = `instruments[${index}].constants`;
  const empty = card.facts.length === 0 && card.values.length === 0 && card.dates.length === 0 && !card.dividends;

  return (
    <div role="group" aria-label={`${context} reference data`} data-testid={`instrument-card-${index}`}
      className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 bg-card p-3">
      <div className="flex flex-wrap items-center gap-2">
        <StatusBadge status={card.status.severity} label={card.status.label} />
        <span className="min-w-0 text-sm font-semibold text-foreground">{card.displayName ?? card.symbol}</span>
        <span className="text-xs text-muted-foreground">From the Security Master, as recorded today</span>
      </div>

      {empty ? <p className="text-xs leading-5 text-muted-foreground">Nothing is on record for this symbol.</p> : null}

      {card.facts.length > 0 ? (
        <dl className="grid grid-cols-1 gap-x-4 gap-y-1 text-sm sm:grid-cols-2">
          {card.facts.map((fact) => (
            <div key={fact.label} className="flex min-w-0 gap-2">
              <dt className="shrink-0 text-muted-foreground">{fact.label}</dt>
              <dd className="min-w-0 break-words text-foreground">{fact.value}</dd>
            </div>
          ))}
        </dl>
      ) : null}

      {card.identifiers.length > 0 ? (
        <p className="break-words text-xs leading-5 text-muted-foreground">
          Identifiers:{" "}
          {card.identifiers.map((identifier, position) => (
            <span key={`${identifier.kind}:${identifier.value}`}>
              {position > 0 ? "; " : ""}{identifier.kind} <code className="font-mono text-foreground">{identifier.value}</code>
            </span>
          ))}
        </p>
      ) : null}

      {card.values.length > 0 ? (
        <div>
          <h5 className="text-xs font-semibold text-muted-foreground">Recorded values</h5>
          <ul className="mt-1 space-y-1">
            {card.values.map((item) => (
              <li key={item.name} className="min-w-0 text-sm">
                <div className="flex flex-wrap items-center gap-x-2">
                  <code className="font-mono text-foreground">{item.name}</code>
                  <span className="font-mono text-foreground">{item.value}</span>
                  <InsertButton text={item.insertText} />
                </div>
                {item.typedValue !== null ? (
                  <div className="flex flex-wrap items-center gap-x-2 text-xs leading-5 text-warning">
                    <span>
                      {item.typedDiffers
                        ? `The constant typed above (${item.typedValue}) overrides the recorded ${item.value}.`
                        : "The constant typed above repeats the recorded value."}
                    </span>
                    <Button type="button" size="sm" variant="outline" aria-label={`Use recorded value for ${item.name}`}
                      onClick={() => editStructure((current) => removeMapEntry(current, constantsPath, item.name))}>
                      Use recorded value
                    </Button>
                  </div>
                ) : null}
              </li>
            ))}
          </ul>
        </div>
      ) : null}

      {card.dates.length > 0 ? (
        <div>
          <h5 className="text-xs font-semibold text-muted-foreground">Recorded dates</h5>
          <p className="text-xs leading-5 text-muted-foreground">Read as calendar days until the date; negative once it has passed.</p>
          <ul className="mt-1 space-y-1">
            {card.dates.map((item) => (
              <li key={item.name} className="flex min-w-0 flex-wrap items-center gap-x-2 text-sm">
                <code className="font-mono text-foreground">{item.name}</code>
                <LocalDateText value={item.date} className="font-mono text-foreground" />
                <InsertButton text={item.insertText} />
              </li>
            ))}
          </ul>
        </div>
      ) : null}

      {card.dividends ? (
        <div>
          <h5 className="text-xs font-semibold text-muted-foreground">Dividend history</h5>
          <p className="text-sm leading-5 text-foreground">
            {pluralizeCount(card.dividends.count, "distribution")} on record. Most recent ex-date{" "}
            <LocalDateText value={card.dividends.lastExDate} className="font-mono" />, {card.dividends.lastAmount} per share.
            Last 365 days: {card.dividends.trailingYearTotal} per share across {pluralizeCount(card.dividends.trailingYearCount, "distribution")}.
          </p>
        </div>
      ) : null}

      {card.unsupportedActions.length > 0 ? (
        <div className="rounded-[2px] border border-border border-l-[3px] border-l-warning bg-warning/10 px-3 py-2">
          <h5 className="text-xs font-semibold text-foreground">Corporate actions on record that a backtest cannot apply</h5>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {card.unsupportedActions.map((action, position) => <li key={`${position}-${action}`}>{action}</li>)}
          </ul>
        </div>
      ) : null}
    </div>
  );
}
