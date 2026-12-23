import { useRef, useState } from "react";
import { type ArrangementDraft, readArrangementDefinition } from "@/components/meridian/financial-arrangement-draft";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import type { FinancialArrangementDefinition, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

const MAX_BYTES = 4 * 1024 * 1024;

type Outcome =
  | { kind: "editing"; name: string }
  | { kind: "as-saved"; name: string; definition: FinancialArrangementDefinition; unmapped: string[] }
  | { kind: "refused"; reason: string };

interface Props {
  templates: readonly FinancialArrangementTemplate[];
  disabled: boolean;
  onEdit: (draft: ArrangementDraft) => void;
  onPreviewAsSaved: (definition: FinancialArrangementDefinition) => void;
}

/**
 * Reopens a downloaded definition. It fills the form only when the form can state every saved term;
 * otherwise the form is left alone and the saved terms can still be calculated unchanged.
 */
export function FinancialArrangementOpenDefinition({ templates, disabled, onEdit, onPreviewAsSaved }: Props) {
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const latest = useRef(0);

  async function open(file: File) {
    const id = ++latest.current;
    setOutcome(null);
    try {
      if (file.size > MAX_BYTES) throw new Error("The file is larger than 4 MB.");
      const opened = readArrangementDefinition(await file.text(), templates);
      if (latest.current !== id) return;
      if (opened.draft) {
        onEdit(opened.draft);
        setOutcome({ kind: "editing", name: opened.definition.name });
      } else {
        setOutcome({ kind: "as-saved", name: opened.definition.name, definition: opened.definition, unmapped: opened.unmapped });
      }
    } catch (reason) {
      if (latest.current === id) setOutcome({ kind: "refused", reason: reason instanceof Error ? reason.message : "The file could not be read." });
    }
  }

  return (
    <div className="grid gap-2">
      <label className="grid w-fit gap-1 font-medium text-muted-foreground">Open a saved arrangement definition
        <Input type="file" accept=".json,application/json" aria-label="Open saved definition" disabled={disabled || templates.length === 0}
          onChange={(event) => {
            const file = event.target.files?.[0];
            event.target.value = "";
            if (file) void open(file);
          }} />
      </label>
      {outcome?.kind === "editing" ? <p role="status">Opened “{outcome.name}”. Every saved term was copied into the form; preview it to calculate.</p> : null}
      {outcome?.kind === "refused" ? <StatusBanner tone="danger" role="alert" title="Definition not opened" detail={outcome.reason} /> : null}
      {outcome?.kind === "as-saved" ? (
        <div className="grid gap-2" role="alert">
          <StatusBanner tone="warning" title={`The form cannot hold every term of “${outcome.name}”`}
            detail={`The form is unchanged. Not editable here: ${outcome.unmapped.join(", ")}. You can still calculate the definition exactly as saved.`} />
          <Button type="button" size="sm" variant="outline" className="w-fit" disabled={disabled}
            onClick={() => onPreviewAsSaved(outcome.definition)}>Preview as saved</Button>
        </div>
      ) : null}
    </div>
  );
}
