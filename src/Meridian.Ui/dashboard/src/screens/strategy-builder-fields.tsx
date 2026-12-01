// Field primitives for the Strategy Builder editor. Every control is addressed by the same path
// the validator reports (`rules[0].exits[1].when`), so a finding renders next to its field.
import { createContext, useContext, useId, useState, type ReactNode } from "react";
import { ArrowDown, ArrowUp, Plus, Trash2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { cn } from "@/lib/utils";
import type { StrategyDefinition, StrategyDefinitionDiagnostic } from "@/types";
import {
  addMapEntry,
  fieldDomId,
  getDefinitionValue,
  parseNumberText,
  removeMapEntry,
  renameMapEntry,
  setMapEntryValue,
  type GroupedDiagnostics,
  type InstrumentCardModel
} from "@/screens/strategy-builder-screen.view-model";

export interface BuilderEditorContextValue {
  definition: StrategyDefinition;
  diagnostics: GroupedDiagnostics;
  aliases: readonly string[];
  setField: (path: string, value: unknown) => void;
  editStructure: (update: (current: StrategyDefinition) => StrategyDefinition) => void;
  noteExpressionFocus: (path: string, start: number, end: number) => void;
  /** Inserts complete text at the cursor of the expression field last worked in. */
  insertExpressionText: (text: string) => void;
  /** Security Master card per instrument, by index; null where nothing current is known. */
  instrumentCards: ReadonlyArray<InstrumentCardModel | null>;
  /** The service reported that no Security Master is configured. */
  securityMasterUnavailable: boolean;
}

const BuilderEditorContext = createContext<BuilderEditorContextValue | null>(null);

export const BuilderEditorProvider = BuilderEditorContext.Provider;

export function useBuilderEditor(): BuilderEditorContextValue {
  const value = useContext(BuilderEditorContext);
  if (!value) throw new Error("Strategy Builder fields must render inside BuilderEditorProvider.");
  return value;
}

const NO_FINDINGS: StrategyDefinitionDiagnostic[] = [];

function useFindings(path: string): StrategyDefinitionDiagnostic[] {
  return useBuilderEditor().diagnostics.byPath[path] ?? NO_FINDINGS;
}

function findingsId(path: string): string {
  return `${fieldDomId(path)}-findings`;
}

/** Findings the validator reported for `path`. Renders nothing when there are none. */
export function FieldDiagnostics({ path, className }: { path: string; className?: string }) {
  const findings = useFindings(path);
  if (findings.length === 0) return null;
  return (
    <ul id={findingsId(path)} className={cn("mt-1 space-y-0.5 text-xs leading-5", className)} data-testid={`findings-${path}`}>
      {findings.map((finding, index) => (
        <li key={`${index}-${finding.message}`} className={finding.severity === "Error" ? "text-danger" : "text-warning"}>
          <span className="font-semibold">{finding.severity === "Error" ? "Error: " : "Warning: "}</span>
          {finding.message}
        </li>
      ))}
    </ul>
  );
}

export interface FieldFrameProps {
  path: string;
  label: string;
  /** Names the row for assistive technology, e.g. "Series 2"; the accessible name becomes "Series 2 name". */
  context?: string;
  hint?: string;
  className?: string;
  children: (control: { id: string; ariaLabel: string | undefined; describedBy: string | undefined; invalid: boolean }) => ReactNode;
}

export function FieldFrame({ path, label, context, hint, className, children }: FieldFrameProps) {
  const findings = useFindings(path);
  const id = fieldDomId(path);
  const hintId = `${id}-hint`;
  const describedBy = [hint ? hintId : null, findings.length > 0 ? findingsId(path) : null]
    .filter(Boolean)
    .join(" ") || undefined;
  return (
    <div className={cn("min-w-0", className)}>
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      {children({
        id,
        ariaLabel: context ? `${context} ${label.charAt(0).toLowerCase()}${label.slice(1)}` : undefined,
        describedBy,
        invalid: findings.some((finding) => finding.severity === "Error")
      })}
      {hint ? <p id={hintId} className="mt-1 text-xs leading-5 text-muted-foreground">{hint}</p> : null}
      <FieldDiagnostics path={path} />
    </div>
  );
}

interface FieldProps {
  path: string;
  label: string;
  context?: string;
  hint?: string;
  className?: string;
  placeholder?: string;
}

export function readText(definition: StrategyDefinition, path: string): string {
  const value = getDefinitionValue(definition, path);
  return typeof value === "string" ? value : "";
}

export function TextField({ path, label, context, hint, className, placeholder }: FieldProps) {
  const { definition, setField } = useBuilderEditor();
  return (
    <FieldFrame path={path} label={label} context={context} hint={hint} className={className}>
      {(control) => (
        <Input
          id={control.id}
          aria-label={control.ariaLabel}
          aria-describedby={control.describedBy}
          error={control.invalid}
          value={readText(definition, path)}
          placeholder={placeholder}
          autoComplete="off"
          spellCheck={false}
          onChange={(event) => setField(path, event.target.value)}
        />
      )}
    </FieldFrame>
  );
}

/** A formula input. It reports its cursor so a vocabulary entry can be inserted where the operator was typing. */
export function ExpressionField({ path, label, context, hint, className, placeholder }: FieldProps) {
  const { definition, setField, noteExpressionFocus } = useBuilderEditor();
  const note = (element: HTMLTextAreaElement) =>
    noteExpressionFocus(path, element.selectionStart ?? element.value.length, element.selectionEnd ?? element.value.length);
  return (
    <FieldFrame path={path} label={label} context={context} hint={hint} className={className}>
      {(control) => (
        <TextArea
          id={control.id}
          rows={2}
          aria-label={control.ariaLabel}
          aria-describedby={control.describedBy}
          aria-invalid={control.invalid || undefined}
          className={cn("font-mono", control.invalid && "border-danger/60")}
          value={readText(definition, path)}
          placeholder={placeholder}
          autoComplete="off"
          autoCapitalize="off"
          spellCheck={false}
          data-expression-path={path}
          onChange={(event) => {
            setField(path, event.target.value);
            note(event.target);
          }}
          onFocus={(event) => note(event.target)}
          onSelect={(event) => note(event.currentTarget)}
        />
      )}
    </FieldFrame>
  );
}

interface NumberBoxProps {
  id: string;
  value: number;
  onCommit: (value: number) => void;
  integer?: boolean;
  min?: number;
  ariaLabel?: string;
  describedBy?: string;
  invalid: boolean;
}

/**
 * Number entry that never fights the operator: text is kept as typed, and each time it reads as
 * an acceptable number the value is committed. Anything else stays local with the reason shown.
 */
function NumberBox({ id, value, onCommit, integer, min, ariaLabel, describedBy, invalid }: NumberBoxProps) {
  const [text, setText] = useState(() => String(value));
  const [committed, setCommitted] = useState(value);
  const [problem, setProblem] = useState<string | null>(null);
  // The value changed from outside (rows reordered, definition replaced): show it.
  if (value !== committed) {
    setCommitted(value);
    setText(String(value));
    setProblem(null);
  }
  const problemId = `${id}-local`;
  return (
    <div className="min-w-0">
      <Input
        id={id}
        inputMode={integer ? "numeric" : "decimal"}
        aria-label={ariaLabel}
        aria-describedby={[describedBy, problem ? problemId : null].filter(Boolean).join(" ") || undefined}
        error={invalid || Boolean(problem)}
        className="font-mono"
        value={text}
        autoComplete="off"
        onChange={(event) => {
          const next = event.target.value;
          setText(next);
          const parsed = parseNumberText(next);
          if (parsed === null) return setProblem("Enter a number.");
          if (integer && !Number.isInteger(parsed)) return setProblem("Enter a whole number.");
          if (min !== undefined && parsed < min) return setProblem(`Enter ${min} or more.`);
          setProblem(null);
          setCommitted(parsed);
          onCommit(parsed);
        }}
      />
      {problem ? <p id={problemId} className="mt-1 text-xs leading-5 text-danger">{problem}</p> : null}
    </div>
  );
}

export function NumberField({ path, label, context, hint, className, integer, min }: FieldProps & { integer?: boolean; min?: number }) {
  const { definition, setField } = useBuilderEditor();
  const raw = getDefinitionValue(definition, path);
  return (
    <FieldFrame path={path} label={label} context={context} hint={hint} className={className}>
      {(control) => (
        <NumberBox
          id={control.id}
          value={typeof raw === "number" ? raw : 0}
          integer={integer}
          min={min}
          ariaLabel={control.ariaLabel}
          describedBy={control.describedBy}
          invalid={control.invalid}
          onCommit={(value) => setField(path, value)}
        />
      )}
    </FieldFrame>
  );
}

export function CheckboxField({ path, label, context, hint }: FieldProps) {
  const { definition, setField } = useBuilderEditor();
  const id = fieldDomId(path);
  return (
    <div className="min-w-0">
      <Checkbox
        id={id}
        aria-label={context ? `${context} ${label.charAt(0).toLowerCase()}${label.slice(1)}` : undefined}
        checked={getDefinitionValue(definition, path) === true}
        label={label}
        hint={hint}
        onCheckedChange={(checked) => setField(path, checked)}
      />
      <FieldDiagnostics path={path} />
    </div>
  );
}

export function SelectField({ path, label, context, hint, className, options }: FieldProps & { options: ReadonlyArray<{ value: string; label: string }> }) {
  const { definition, setField } = useBuilderEditor();
  return (
    <FieldFrame path={path} label={label} context={context} hint={hint} className={className}>
      {(control) => (
        <Select
          id={control.id}
          aria-label={control.ariaLabel}
          aria-describedby={control.describedBy}
          error={control.invalid}
          value={readText(definition, path)}
          onChange={(event) => setField(path, event.target.value)}
        >
          {options.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
        </Select>
      )}
    </FieldFrame>
  );
}

/** Picks one of the declared instrument aliases. A value that is no longer declared stays visible so it can be corrected. */
export function InstrumentField({ path, label, context, className }: FieldProps) {
  const { definition, aliases, setField } = useBuilderEditor();
  const value = readText(definition, path);
  const undeclared = value !== "" && !aliases.includes(value);
  return (
    <FieldFrame
      path={path}
      label={label}
      context={context}
      className={className}
      hint={aliases.length === 0 ? "Declare an instrument first." : undefined}
    >
      {(control) => (
        <Select
          id={control.id}
          aria-label={control.ariaLabel}
          aria-describedby={control.describedBy}
          error={control.invalid || undeclared}
          value={value}
          onChange={(event) => setField(path, event.target.value)}
        >
          <option value="">Choose an instrument</option>
          {undeclared ? <option value={value}>{`${value} (not declared)`}</option> : null}
          {aliases.map((alias) => <option key={alias} value={alias}>{alias}</option>)}
        </Select>
      )}
    </FieldFrame>
  );
}

// --- Rows and lists ---

export function AddButton({ label, onClick }: { label: string; onClick: () => void }) {
  return (
    <Button type="button" variant="outline" size="sm" onClick={onClick}>
      <Plus className="h-3.5 w-3.5" aria-hidden="true" />
      <span className="ml-1.5">{label}</span>
    </Button>
  );
}

interface RowActionsProps {
  /** Names the row, e.g. "series 2", for "Remove series 2". */
  subject: string;
  onRemove: () => void;
  onMoveUp?: (() => void) | null;
  onMoveDown?: (() => void) | null;
  /** Shows the reorder buttons (disabled at the ends) even when a move is not possible. */
  reorderable?: boolean;
}

export function RowActions({ subject, onRemove, onMoveUp, onMoveDown, reorderable = false }: RowActionsProps) {
  return (
    <div className="flex shrink-0 items-center gap-1">
      {reorderable ? (
        <>
          <Button type="button" variant="ghost" size="icon" aria-label={`Move ${subject} up`} disabled={!onMoveUp}
            disabledReason={onMoveUp ? null : "Already first."} onClick={() => onMoveUp?.()}>
            <ArrowUp className="h-4 w-4" aria-hidden="true" />
          </Button>
          <Button type="button" variant="ghost" size="icon" aria-label={`Move ${subject} down`} disabled={!onMoveDown}
            disabledReason={onMoveDown ? null : "Already last."} onClick={() => onMoveDown?.()}>
            <ArrowDown className="h-4 w-4" aria-hidden="true" />
          </Button>
        </>
      ) : null}
      <Button type="button" variant="ghost" size="icon" aria-label={`Remove ${subject}`} onClick={onRemove}>
        <Trash2 className="h-4 w-4" aria-hidden="true" />
      </Button>
    </div>
  );
}

/** A titled group of repeated rows with its add button and any findings about the list itself. */
export function RowList({ path, title, description, addLabel, onAdd, empty, children }: {
  path: string;
  title: string;
  description?: string;
  addLabel: string;
  onAdd: () => void;
  empty: string;
  children: ReactNode[];
}) {
  const headingId = useId();
  return (
    <div role="group" aria-labelledby={headingId} className="min-w-0 space-y-2" id={fieldDomId(path)}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <h4 id={headingId} className="text-sm font-semibold text-foreground">{title}</h4>
          {description ? <p className="text-xs leading-5 text-muted-foreground">{description}</p> : null}
        </div>
        <AddButton label={addLabel} onClick={onAdd} />
      </div>
      <FieldDiagnostics path={path} />
      {children.length === 0 ? <p className="text-sm text-muted-foreground">{empty}</p> : <div className="space-y-2">{children}</div>}
    </div>
  );
}

/** One repeated row: its fields, its actions, and findings addressed to the row as a whole. */
export function Row({ path, actions, children, className }: { path: string; actions: ReactNode; children: ReactNode; className?: string }) {
  return (
    <div className="rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3" id={fieldDomId(path)}>
      <div className="flex flex-col gap-2 sm:flex-row sm:items-start">
        <div className={cn("grid min-w-0 flex-1 gap-3", className)}>{children}</div>
        <div className="self-end sm:self-auto">{actions}</div>
      </div>
      <FieldDiagnostics path={path} />
    </div>
  );
}

// --- Name/value maps ---

const RENAME_PROBLEMS = {
  blank: "Enter a name.",
  duplicate: "That name is already used.",
  missing: null
} as const;

function NameValueRow({ mapPath, name, value, subject }: { mapPath: string; name: string; value: number; subject: string }) {
  const { definition, editStructure, setField } = useBuilderEditor();
  const path = `${mapPath}.${name}`;
  const id = fieldDomId(path);
  const [nameText, setNameText] = useState(name);
  const [committedName, setCommittedName] = useState(name);
  const [nameProblem, setNameProblem] = useState<string | null>(null);
  const findings = useFindings(path);
  if (name !== committedName) {
    setCommittedName(name);
    setNameText(name);
    setNameProblem(null);
  }
  return (
    <div className="min-w-0" data-testid={`map-row-${path}`}>
      <div className="flex items-start gap-2">
        <div className="grid min-w-0 flex-1 grid-cols-1 gap-2 sm:grid-cols-2">
          <Input
            aria-label={`${subject} name`}
            className="font-mono"
            error={Boolean(nameProblem)}
            value={nameText}
            autoComplete="off"
            spellCheck={false}
            onChange={(event) => {
              const next = event.target.value;
              setNameText(next);
              const renamed = renameMapEntry(definition, mapPath, name, next);
              if (renamed.ok === false) return setNameProblem(RENAME_PROBLEMS[renamed.reason]);
              setNameProblem(null);
              setCommittedName(next.trim());
              setField(mapPath, getDefinitionValue(renamed.definition, mapPath));
            }}
          />
          <NumberBox
            id={id}
            value={value}
            ariaLabel={`${subject} value`}
            describedBy={findings.length > 0 ? findingsId(path) : undefined}
            invalid={findings.some((finding) => finding.severity === "Error")}
            onCommit={(next) => setField(mapPath, getDefinitionValue(setMapEntryValue(definition, mapPath, name, next), mapPath))}
          />
        </div>
        <RowActions subject={subject} onRemove={() => editStructure((current) => removeMapEntry(current, mapPath, name))} />
      </div>
      {nameProblem ? <p className="mt-1 text-xs leading-5 text-danger">{nameProblem}</p> : null}
      <FieldDiagnostics path={path} />
    </div>
  );
}

/** Editable name/value rows for a `Record<string, number>` (parameters, instrument constants). */
export function NameValueRows({ mapPath, title, description, addLabel, prefix, subject, empty }: {
  mapPath: string;
  title: string;
  description?: string;
  addLabel: string;
  /** Stem of the generated name for a new row, e.g. "param" -> "param1". */
  prefix: string;
  /** Names a row for assistive technology, e.g. "Parameter" -> "Parameter window value". */
  subject: string;
  empty: string;
}) {
  const { definition, editStructure } = useBuilderEditor();
  const map = getDefinitionValue(definition, mapPath);
  const entries = typeof map === "object" && map !== null ? Object.entries(map as Record<string, number>) : [];
  return (
    <RowList
      path={mapPath}
      title={title}
      description={description}
      addLabel={addLabel}
      empty={empty}
      onAdd={() => editStructure((current) => addMapEntry(current, mapPath, prefix))}
    >
      {entries.map(([name, value], index) => (
        // Keyed by position so renaming a row keeps the input (and the caret) mounted.
        <NameValueRow key={`${index}/${entries.length}`} mapPath={mapPath} name={name} value={value} subject={`${subject} ${name}`} />
      ))}
    </RowList>
  );
}
