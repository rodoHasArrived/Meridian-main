import { Plus } from "lucide-react";
import { useMemo, useState, type JSX } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { TechnicalDetails } from "@/components/ui/technical-details";
import type { AccountingChartAccountEditorViewModel } from "./accounting-screen.view-model";
import { buildChartPathSegments, appendChartPathSegment } from "./accounting-screen.configure-panel.view-model";

export function AccountingChartEditor({ editor }: { editor: AccountingChartAccountEditorViewModel }) {
  return (
    <Card id="configure-section-chart" className="panel-surface configure-anchor scroll-mt-20" aria-labelledby="accounting-chart-account-editor-heading">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle id="accounting-chart-account-editor-heading">Chart account setup</CardTitle>
            <CardDescription>Author ledger-book chart nodes through the shared accounting configuration API.</CardDescription>
          </div>
          <Button
            size="sm"
            disabled={!editor.canSave}
            disabledReason={editor.saveDisabledReason}
            busy={editor.saveBusy}
            busyLabel={editor.saveButtonLabel}
            onClick={() => void editor.save()}
          >
            {editor.saveButtonLabel}
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        <fieldset disabled={editor.saveBusy} className="min-w-0 space-y-3">
          <div className="grid gap-3 md:grid-cols-3">
            <FormRow label="Account path" labelFor="accounting-chart-path">
              <Input
                id="accounting-chart-path"
                value={editor.pathValue}
                onChange={(event) => editor.updateDraft({ path: event.currentTarget.value })}
              />
            </FormRow>
            <FormRow label="Account name" labelFor="accounting-chart-account-name">
              <Input
                id="accounting-chart-account-name"
                value={editor.accountNameValue}
                onChange={(event) => editor.updateDraft({ accountName: event.currentTarget.value })}
              />
            </FormRow>
            <FormRow label="Account type" labelFor="accounting-chart-account-type">
              <Input
                id="accounting-chart-account-type"
                value={editor.accountTypeValue}
                onChange={(event) => editor.updateDraft({ accountType: event.currentTarget.value })}
              />
            </FormRow>
          </div>
          <div className="grid gap-3 md:grid-cols-2">
            <FormRow label="Account code" labelFor="accounting-chart-account-code">
              <Input
                id="accounting-chart-account-code"
                value={editor.accountCodeValue}
                readOnly={editor.accountCodeReadOnly}
                onChange={(event) => editor.updateDraft({ accountCode: event.currentTarget.value })}
              />
            </FormRow>
            <FormRow label="Parent path" labelFor="accounting-chart-parent-path">
              <Input
                id="accounting-chart-parent-path"
                value={editor.parentPathValue}
                onChange={(event) => editor.updateDraft({ parentPath: event.currentTarget.value })}
              />
            </FormRow>
          </div>
          <TechnicalDetails
            label="Chart account identifiers and evidence"
            description="Stable node identity, linked financial account, and retained evidence reference for audit and support use."
          >
            <div className="grid gap-3 md:grid-cols-3">
              <FormRow label="Node id" labelFor="accounting-chart-node-id">
                <Input
                  id="accounting-chart-node-id"
                  value={editor.nodeIdValue}
                  onChange={(event) => editor.updateDraft({ nodeId: event.currentTarget.value })}
                />
              </FormRow>
              <FormRow label="Financial account id" labelFor="accounting-chart-financial-account-id">
                <Input
                  id="accounting-chart-financial-account-id"
                  value={editor.financialAccountIdValue}
                  onChange={(event) => editor.updateDraft({ financialAccountId: event.currentTarget.value })}
                />
              </FormRow>
              <FormRow label="Retained evidence" labelFor="accounting-chart-evidence">
                <Input
                  id="accounting-chart-evidence"
                  value={editor.evidenceValue}
                  onChange={(event) => editor.updateDraft({ evidenceText: event.currentTarget.value })}
                />
              </FormRow>
            </div>
          </TechnicalDetails>
          <ChartAccountPathBuilder key={editor.draftScopeKey} editor={editor} />
        </fieldset>
        {editor.statusText ? (
          <p role="status" className="text-sm text-muted-foreground">{editor.statusText}</p>
        ) : null}
      </CardContent>
    </Card>
  );
}

export function ChartAccountPathBuilder({ editor }: { editor: AccountingChartAccountEditorViewModel }): JSX.Element {
  const [segment, setSegment] = useState("");
  const segments = useMemo(() => buildChartPathSegments(editor.pathValue), [editor.pathValue]);
  const parentSegments = useMemo(() => buildChartPathSegments(editor.parentPathValue), [editor.parentPathValue]);

  const addSegment = (): void => {
    const next = appendChartPathSegment(editor.pathValue, segment);
    if (next !== editor.pathValue) {
      editor.updateDraft({ path: next });
      setSegment("");
    }
  };

  return (
    <div className="space-y-2 rounded-md border border-border/70 bg-secondary/15 px-3 py-2" role="group" aria-label="Chart account path builder">
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs font-semibold text-foreground">Path builder</span>
        <Button
          type="button"
          size="sm"
          variant="ghost"
          disabled={editor.pathValue.trim().length === 0}
          onClick={() => {
            editor.updateDraft({ parentPath: editor.pathValue, path: "" });
            setSegment("");
          }}
        >
          Use as parent for next child
        </Button>
      </div>

      <div className="text-xs text-muted-foreground">
        Parent:{" "}
        {parentSegments.length > 0 ? (
          <span className="font-mono text-foreground">
            {parentSegments.map((node, index) => (
              <span key={node.id}>
                {index > 0 ? <span aria-hidden="true"> › </span> : null}
                {node.label}
              </span>
            ))}
          </span>
        ) : (
          <span className="italic">root</span>
        )}
      </div>

      <div className="flex flex-wrap items-center gap-1" aria-label="Current chart path breadcrumb">
        {segments.length > 0 ? (
          segments.map((node, index) => (
            <Button
              variant="outline"
              size="sm"
              key={node.id}
              type="button"
              onClick={() => editor.updateDraft({ path: node.path })}
              title={`Set path to ${node.path}`}
              className="gap-1 px-2 font-mono text-xs"
            >
              {index > 0 ? <span aria-hidden="true" className="text-muted-foreground">›</span> : null}
              {node.label}
            </Button>
          ))
        ) : (
          <span className="text-xs italic text-muted-foreground">No path segments yet.</span>
        )}
      </div>

      <div className="flex items-center gap-1.5">
        <Input
          aria-label="New chart path segment"
          value={segment}
          placeholder="e.g. Investments"
          onChange={(event) => setSegment(event.currentTarget.value)}
          onKeyDown={(event) => {
            if (event.key === "Enter") {
              event.preventDefault();
              addSegment();
            }
          }}
          className="font-mono text-xs"
        />
        <Button type="button" size="sm" variant="secondary" disabled={segment.trim().length === 0} onClick={addSegment}>
          <Plus className="h-3.5 w-3.5" aria-hidden="true" />
          Append
        </Button>
      </div>
    </div>
  );
}
