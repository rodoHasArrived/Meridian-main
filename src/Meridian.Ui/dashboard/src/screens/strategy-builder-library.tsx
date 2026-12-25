// Where a definition comes from and goes to: the example gallery, saved definitions, the save
// controls, and the JSON view with copy, download and file import.
import { useId, useMemo, useRef, useState } from "react";
import { Copy, Download, FilePlus2, FolderOpen, Save, Trash2, Upload } from "lucide-react";
import { requestConfirmation } from "@/lib/request-confirmation";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { formatCount, formatTimestamp } from "@/lib/format";
import type { StrategyBuilderDefinitionSummary, StrategyBuilderExample, StrategyDefinition } from "@/types";
import { DEFINITION_ID_RULE, DISCARD_CHANGES_CONFIRMATION } from "@/screens/strategy-builder-screen.copy";
import type { BuilderCommand } from "@/screens/strategy-builder-screen.state";
import {
  definitionFingerprint,
  deriveDefinitionId,
  isValidDefinitionId,
  parseDefinitionJson,
  serializeDefinition,
  type SavedIdentity
} from "@/screens/strategy-builder-screen.view-model";

const BUSY_REASON = "Wait for the current request to finish.";

// --- Start from ---

export function StartFromPanel({ examples, error, busy, onLoadExample, onNewBlank }: {
  examples: StrategyBuilderExample[] | null;
  error: string | null;
  busy: BuilderCommand | null;
  onLoadExample: (example: StrategyBuilderExample) => void;
  onNewBlank: () => void;
}) {
  return (
    <Card role="region" aria-label="Start from" className="min-w-0">
      <CardHeader>
        <CardTitle>Start from</CardTitle>
        <CardDescription>Load a worked example into the editor, or begin with an empty definition.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 p-4">
        <Button type="button" variant="outline" disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null} onClick={onNewBlank}>
          <FilePlus2 className="h-4 w-4" aria-hidden="true" />
          <span className="ml-1.5">New blank definition</span>
        </Button>
        {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
        {!examples && !error ? <p className="text-sm text-muted-foreground">Loading examples.</p> : null}
        {examples && examples.length === 0 ? <p className="text-sm text-muted-foreground">No examples are available.</p> : null}
        <ul className="grid gap-2 sm:grid-cols-2">
          {(examples ?? []).map((example) => (
            <li key={example.exampleId} className="flex min-w-0 flex-col gap-2 rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3">
              <div className="min-w-0">
                <div className="text-sm font-semibold text-foreground">{example.title}</div>
                <p className="mt-0.5 text-xs leading-5 text-muted-foreground">{example.summary}</p>
              </div>
              <div>
                <Button type="button" size="sm" variant="secondary" aria-label={`Load example: ${example.title}`}
                  disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null} onClick={() => onLoadExample(example)}>
                  Load example
                </Button>
              </div>
            </li>
          ))}
        </ul>
      </CardContent>
    </Card>
  );
}

// --- Saved definitions ---

export function SavedDefinitionsPanel({ saved, error, busy, identity, onOpen, onDelete }: {
  saved: StrategyBuilderDefinitionSummary[] | null;
  error: string | null;
  busy: BuilderCommand | null;
  identity: SavedIdentity | null;
  onOpen: (definitionId: string) => void;
  onDelete: (item: StrategyBuilderDefinitionSummary) => void;
}) {
  const columns = useMemo<DenseDataTableColumn<StrategyBuilderDefinitionSummary>[]>(() => [
    {
      id: "name", label: "Name", rowHeader: true, sortValue: (row) => row.name,
      render: (row) => (
        <span className="flex flex-wrap items-center gap-2">
          <span className="font-medium text-foreground">{row.name || row.definitionId}</span>
          {identity?.definitionId === row.definitionId ? <Badge variant="outline">Open</Badge> : null}
        </span>
      )
    },
    { id: "id", label: "Identifier", sortValue: (row) => row.definitionId, render: (row) => <code className="font-mono">{row.definitionId}</code> },
    { id: "symbols", label: "Symbols", render: (row) => row.symbols.join(", ") },
    { id: "rules", label: "Rules", numeric: true, sortValue: (row) => row.ruleCount, render: (row) => formatCount(row.ruleCount) },
    { id: "version", label: "Version", hideable: true, render: (row) => row.version },
    { id: "updated", label: "Updated", sortValue: (row) => row.updatedAt, render: (row) => formatTimestamp(row.updatedAt) },
    { id: "updatedBy", label: "Updated by", hideable: true, render: (row) => row.updatedBy },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <span className="inline-flex items-center gap-1">
          <Button type="button" size="sm" variant="outline" aria-label={`Open ${row.name || row.definitionId}`}
            disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null} onClick={() => onOpen(row.definitionId)}>
            <FolderOpen className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">Open</span>
          </Button>
          <Button type="button" size="sm" variant="destructive" aria-label={`Delete ${row.name || row.definitionId}`}
            disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null} onClick={() => onDelete(row)}>
            <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">Delete</span>
          </Button>
        </span>
      )
    }
  ], [busy, identity, onDelete, onOpen]);

  return (
    <Card role="region" aria-label="Saved definitions" className="min-w-0">
      <CardHeader>
        <CardTitle>Saved definitions</CardTitle>
        <CardDescription>Definitions saved for this company. Drafts with errors can be saved and finished later.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 p-4">
        {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
        {!saved && !error ? <p className="text-sm text-muted-foreground">Loading saved definitions.</p> : null}
        {saved ? (
          <DenseDataTable
            ariaLabel="Saved strategy definitions"
            columns={columns}
            rows={saved}
            getRowId={(row) => row.definitionId}
            emptyText="No definitions have been saved yet."
            defaultSort={{ columnId: "updated", direction: "desc" }}
          />
        ) : null}
      </CardContent>
    </Card>
  );
}

// --- Save controls ---

export function SaveControls({ definition, identity, dirty, busy, onSave }: {
  definition: StrategyDefinition;
  identity: SavedIdentity | null;
  dirty: boolean;
  busy: BuilderCommand | null;
  /** Without an identifier: overwrite the open definition. With one: create a new definition under it. */
  onSave: (newId?: string) => void;
}) {
  const [saveAsOpen, setSaveAsOpen] = useState(false);
  const [newId, setNewId] = useState("");
  const inputId = useId();
  const idValid = isValidDefinitionId(newId);
  const openSaveAs = () => {
    setNewId(deriveDefinitionId(identity ? `${definition.name} copy` : definition.name));
    setSaveAsOpen(true);
  };

  return (
    <div className="min-w-0 space-y-2">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" busy={busy === "saving"} busyLabel="Saving"
          disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null}
          onClick={() => (identity ? onSave() : openSaveAs())}>
          <Save className="h-4 w-4" aria-hidden="true" />
          <span className="ml-1.5">Save</span>
        </Button>
        <Button type="button" variant="outline" disabled={busy !== null} disabledReason={busy ? BUSY_REASON : null} onClick={openSaveAs}>
          Save as
        </Button>
        <Badge variant={dirty ? "warning" : "outline"}>{dirty ? "Unsaved changes" : "No unsaved changes"}</Badge>
        <span className="min-w-0 text-xs text-muted-foreground">
          {identity ? <>Saved as <code className="font-mono text-foreground">{identity.definitionId}</code></> : "Not saved yet"}
        </span>
      </div>
      {saveAsOpen ? (
        <form
          className="flex flex-wrap items-end gap-2 rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3"
          aria-label="Save as a new definition"
          onSubmit={(event) => {
            event.preventDefault();
            if (!idValid || busy !== null) return;
            onSave(newId);
            setSaveAsOpen(false);
          }}
        >
          <div className="min-w-0 flex-1 basis-56">
            <label htmlFor={inputId} className="mb-1 block text-xs font-medium text-muted-foreground">New identifier</label>
            <Input id={inputId} className="font-mono" value={newId} autoComplete="off" spellCheck={false}
              error={newId !== "" && !idValid} aria-describedby={`${inputId}-rule`}
              onChange={(event) => setNewId(event.target.value)} />
            <p id={`${inputId}-rule`} className={newId !== "" && !idValid ? "mt-1 text-xs text-danger" : "mt-1 text-xs text-muted-foreground"}>
              {DEFINITION_ID_RULE}
            </p>
          </div>
          <Button type="submit" disabled={!idValid || busy !== null}
            disabledReason={!idValid ? DEFINITION_ID_RULE : busy ? BUSY_REASON : null}>
            Save new definition
          </Button>
          <Button type="button" variant="ghost" onClick={() => setSaveAsOpen(false)}>Cancel</Button>
        </form>
      ) : null}
    </div>
  );
}

// --- JSON view, copy, download, import ---

function downloadText(filename: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: "application/json" }));
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = filename;
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  URL.revokeObjectURL(url);
}

/** Copy, download and file import. These always act on the definition in the editor. */
export function DefinitionFileActions({ definition, dirty, onImport }: {
  definition: StrategyDefinition;
  dirty: boolean;
  onImport: (definition: StrategyDefinition, label: string) => void;
}) {
  const fileInput = useRef<HTMLInputElement | null>(null);
  const [message, setMessage] = useState<{ tone: "info" | "danger"; text: string } | null>(null);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(serializeDefinition(definition));
      setMessage({ tone: "info", text: "Copied the definition as JSON." });
    } catch {
      setMessage({ tone: "danger", text: "The browser did not allow copying. Open the JSON view and copy the text from there." });
    }
  };

  const importFile = async (file: File) => {
    let text: string;
    try {
      text = await file.text();
    } catch {
      setMessage({ tone: "danger", text: `"${file.name}" could not be read.` });
      return;
    }
    const parsed = parseDefinitionJson(text);
    if (parsed.ok === false) {
      setMessage({ tone: "danger", text: `"${file.name}" was not imported. ${parsed.errors.join(" ")}` });
      return;
    }
    if (dirty && !await requestConfirmation(DISCARD_CHANGES_CONFIRMATION)) return;
    setMessage(null);
    onImport(parsed.definition, parsed.ignored.length > 0
      ? `Imported "${file.name}". Dropped properties that are not part of a definition: ${parsed.ignored.join(", ")}.`
      : `Imported "${file.name}". It replaces the editor content and is not saved yet.`);
  };

  return (
    <div className="min-w-0 space-y-1">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" onClick={() => void copy()}>
          <Copy className="h-3.5 w-3.5" aria-hidden="true" />
          <span className="ml-1.5">Copy JSON</span>
        </Button>
        <Button type="button" size="sm" variant="outline"
          onClick={() => downloadText(`${deriveDefinitionId(definition.name) || "strategy-definition"}.json`, serializeDefinition(definition))}>
          <Download className="h-3.5 w-3.5" aria-hidden="true" />
          <span className="ml-1.5">Download JSON</span>
        </Button>
        <Button type="button" size="sm" variant="outline" onClick={() => fileInput.current?.click()}>
          <Upload className="h-3.5 w-3.5" aria-hidden="true" />
          <span className="ml-1.5">Import JSON file</span>
        </Button>
        <input
          ref={fileInput}
          type="file"
          accept=".json,application/json"
          className="sr-only"
          tabIndex={-1}
          aria-label="Definition JSON file to import"
          onChange={(event) => {
            const file = event.target.files?.[0];
            // Clearing the value lets the same file be chosen again after a failed import.
            event.target.value = "";
            if (file) void importFile(file);
          }}
        />
      </div>
      <p role="status" className={message?.tone === "danger" ? "text-xs text-danger" : "text-xs text-muted-foreground"}>
        {message?.text ?? ""}
      </p>
    </div>
  );
}

/** The definition as editable JSON text. Applying valid JSON replaces the editor content. */
export function DefinitionJsonView({ definition, onApply }: {
  definition: StrategyDefinition;
  onApply: (definition: StrategyDefinition, label: string) => void;
}) {
  const fingerprint = definitionFingerprint(definition);
  const [seen, setSeen] = useState(fingerprint);
  const [text, setText] = useState(() => serializeDefinition(definition));
  const textId = useId();
  // The definition was replaced from outside this view (example loaded, file imported): show it.
  if (seen !== fingerprint) {
    setSeen(fingerprint);
    setText(serializeDefinition(definition));
  }
  const parsed = useMemo(() => parseDefinitionJson(text), [text]);
  const changed = parsed.ok && definitionFingerprint(parsed.definition) !== fingerprint;

  return (
    <Card role="region" aria-label="Definition as JSON" className="min-w-0" data-testid="strategy-builder-json">
      <CardHeader>
        <CardTitle>Definition as JSON</CardTitle>
        <CardDescription>Edit the text and apply it to replace the editor content. Nothing is saved until you save.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 p-4">
        <div>
          <label htmlFor={textId} className="mb-1 block text-xs font-medium text-muted-foreground">Definition JSON</label>
          <TextArea id={textId} rows={24} className="font-mono" value={text} spellCheck={false} autoCapitalize="off"
            aria-invalid={!parsed.ok || undefined} aria-describedby={`${textId}-status`}
            onChange={(event) => setText(event.target.value)} />
        </div>
        <div id={`${textId}-status`} aria-live="polite" className="space-y-1 text-sm">
          {parsed.ok === true ? (
            <>
              <p className="text-muted-foreground">{changed ? "Valid JSON. Apply it to update the editor; text you have not applied is lost if you leave." : "Matches the editor."}</p>
              {parsed.ignored.length > 0 ? (
                <p className="text-warning">
                  These properties are not part of a definition and will be dropped: {parsed.ignored.join(", ")}.
                </p>
              ) : null}
            </>
          ) : (
            <ul className="space-y-0.5 text-danger">
              {parsed.errors.map((error, index) => <li key={`${index}-${error}`}>{error}</li>)}
            </ul>
          )}
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Button type="button" disabled={!parsed.ok || !changed}
            disabledReason={!parsed.ok ? "Fix the JSON first." : !changed ? "The JSON matches the editor." : null}
            onClick={() => { if (parsed.ok) onApply(parsed.definition, "Applied the JSON to the editor. It is not saved yet."); }}>
            Apply JSON
          </Button>
          <Button type="button" variant="ghost" onClick={() => setText(serializeDefinition(definition))}>Reset to editor content</Button>
        </div>
      </CardContent>
    </Card>
  );
}
