import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { dayNumber, type WalkForwardSettings } from "./strategy-builder-studies.view-model";
import { isRealDate } from "@/screens/strategy-builder-screen.view-model";
import type {
  StrategyBuilderParameterRange, StrategyBuilderWalkForwardDiagnostics,
  StrategyBuilderWalkForwardObservation, StrategyBuilderWalkForwardResponse
} from "@/types";

type Values = Record<string, number>;
type Observation = StrategyBuilderWalkForwardObservation;

export interface CandidateEditor {
  ranges: StrategyBuilderParameterRange[];
  from: string;
  to: string;
  sealed: boolean;
  hasRules: boolean;
  settings: WalkForwardSettings;
  defaults: Values;
  windows: number | null;
  apply: (values: Values) => void;
}

interface Selection {
  key: string;
  label: string;
  values: Values;
  periods: Observation[];
  positive: number;
  flat: number;
  negative: number;
}

// Compare the entire varied set without rounding or relying on dictionary insertion order.
function selectionKey(values: Values) {
  return JSON.stringify(Object.keys(values).sort().map(name => [name, values[name]]));
}

// A study recorded with an embargo leaves that many unused days between training and test.
export function selectionHistory(study: StrategyBuilderWalkForwardDiagnostics, embargoDays = 0) {
  if (study.basis !== "RuleContribution" && study.basis !== "NetPnl") return null;
  if (!Number.isInteger(embargoDays) || embargoDays < 0) return null;
  const groups = new Map<string, Selection>();
  let previous: Selection | undefined;
  let comparisons = 0;
  let changes = 0;
  let missing = 0;
  let schema: string | undefined;
  const switches = new Map<string, number>();
  for (const [index, row] of study.windows.entries()) {
    const values = row.selectedParameters;
    if (row.index !== index || !isRealDate(row.trainFrom) || !isRealDate(row.trainTo) ||
        row.trainFrom > row.trainTo || dayNumber(row.trainTo) + 1 + embargoDays !== dayNumber(row.testFrom) ||
        !isRealDate(row.testFrom) || !isRealDate(row.testTo) || row.testFrom > row.testTo ||
        (index > 0 && study.windows[index - 1].testTo >= row.testFrom)) return null;
    if (row.status === "NoSelection") {
      if (values != null || row.result != null) return null;
      previous = undefined;
      missing++;
      continue;
    }
    if (!values || !Number.isFinite(row.trainObjective) || !Object.values(values).every(Number.isFinite)) return null;
    const names = Object.keys(values).sort();
    schema ??= JSON.stringify(names);
    if (schema !== JSON.stringify(names)) return null;
    const key = selectionKey(values);
    const group = groups.get(key) ?? {
      key, values, periods: [], positive: 0, flat: 0, negative: 0,
      label: names.map(name => `${name} = ${values[name]}`).join(", ")
    };
    if (previous) {
      comparisons++;
      if (previous.key !== key) changes++;
      for (const name of names) {
        const changed = previous.values[name] !== values[name];
        switches.set(name, (switches.get(name) ?? 0) + Number(changed));
      }
    }
    if (row.status === "Measured") {
      const amount = study.basis === "RuleContribution" ? row.ruleContribution : row.netPnl;
      if (amount == null || !Number.isFinite(amount) || row.result !== amount || !(Number(row.tradingDays) > 0)) return null;
      if (amount > 0) group.positive++;
      else if (amount < 0) group.negative++;
      else group.flat++;
    } else if (row.result != null) return null;
    group.periods.push(row);
    groups.set(key, group);
    previous = group;
  }
  return { groups: Array.from(groups.values()), comparisons, changes, switches, missing };
}

export function matchesStudy(result: StrategyBuilderWalkForwardResponse, editor: CandidateEditor) {
  const study = result.diagnostics;
  const windows = result.windows;
  if (!study?.complete || result.error || !result.validation.isRunnable || !windows ||
      windows.length !== editor.windows || study.windows.length !== windows.length ||
      !editor.ranges.length || new Set(editor.ranges.map(range => range.name)).size !== editor.ranges.length) return false;
  if (study.basis !== (editor.hasRules ? "RuleContribution" : "NetPnl") ||
      editor.sealed !== Boolean(study.datasetIdentity?.trim()) || study.measuredWindows !== windows.length) return false;
  const { trainingDays, testDays, stepDays, anchoredTraining } = editor.settings;
  const first = dayNumber(editor.from);
  return study.windows.every((row, i) => {
    const source = windows[i];
    const test = source?.test;
    const start = first + i * (stepDays || testDays);
    const values = row.selectedParameters;
    return dayNumber(row.trainFrom) === (anchoredTraining ? first : start) &&
      dayNumber(row.testFrom) === start + trainingDays &&
      dayNumber(row.testTo) === Math.min(start + trainingDays + testDays - 1, dayNumber(editor.to)) &&
      row.status === "Measured" && source?.index === i && !source.error &&
      test?.summary && !test.error && test.summary.tradingDays === row.tradingDays &&
      test.summary.netPnl === row.netPnl && (test.ruleContribution ?? null) === (row.ruleContribution ?? null) &&
      source.trainObjective === row.trainObjective && (test.objective ?? null) === (row.testObjective ?? null) &&
      row.trainFrom === source.trainFrom && row.trainTo === source.trainTo &&
      row.testFrom === source.testFrom && row.testTo === source.testTo &&
      values && source.selectedParameters && selectionKey(values) === selectionKey(source.selectedParameters) &&
      test.parameters && selectionKey(values) === selectionKey(test.parameters) &&
      Object.keys(values).length === editor.ranges.length &&
      editor.ranges.every(range => Object.hasOwn(editor.defaults, range.name) &&
        Object.hasOwn(values, range.name) && range.values.includes(values[range.name]));
  });
}

export function SelectionReview({ study, editor, embargoDays = 0 }: {
  study: StrategyBuilderWalkForwardDiagnostics;
  editor?: CandidateEditor;
  embargoDays?: number;
}) {
  const history = selectionHistory(study, embargoDays);
  if (!history) return <p className="text-sm text-warning">Inconsistent selection history. Repeat the study before editing parameters.</p>;
  const { groups, comparisons, changes, switches, missing } = history;
  if (!groups.length || !groups[0].label) return null;

  const columns: DenseDataTableColumn<Selection>[] = [
    { id: "choice", label: "Training choice", rowHeader: true, render: row => (
      <details>
        <summary className="cursor-pointer whitespace-normal">{row.label}</summary>
        <ul>{row.periods.map(period => <li key={period.index}>
          {period.testFrom} to {period.testTo} · {period.result ?? "Unmeasured"}
        </li>)}</ul>
      </details>
    ) },
    { id: "count", label: "Selected", numeric: true, sortValue: row => row.periods.length, render: row => row.periods.length },
    { id: "positive", label: "Positive", numeric: true, render: row => row.positive },
    { id: "flat", label: "Flat", numeric: true, render: row => row.flat },
    { id: "negative", label: "Negative", numeric: true, render: row => row.negative },
    { id: "missing", label: "Unmeasured", numeric: true, render: row => row.periods.length - row.positive - row.flat - row.negative }
  ];
  if (editor) columns.push({
    id: "candidate", label: "Fixed candidate", render: row =>
      Object.entries(row.values).every(([name, value]) => editor.defaults[name] === value)
        ? "In editor"
        : <Button type="button" size="sm" variant="outline" aria-label={`Copy ${row.label} to editor`}
            onClick={() => editor.apply({ ...row.values })}>Copy to editor</Button>
  });
  return (
    <section aria-label="Parameter stability" className="min-w-0 space-y-2 text-sm">
      <h4 className="font-semibold">Parameter stability</h4>
      <p>{comparisons ? `Selection changed in ${changes} of ${comparisons} adjacent pairs.` : "No adjacent selections to compare."}
        {missing > 0 && ` Windows without a selection break the sequence (${missing}).`}</p>
      {comparisons > 0 && <p>Changes by parameter · {Array.from(switches, ([name, count]) => `${name} (${count})`).join(", ")}</p>}
      <p>Expand a choice for its test periods and {study.basis === "RuleContribution" ? "rule contribution" : "net P&L"}.
        Counts cover only periods when training selected that choice. They cannot tell you how a fixed choice would have performed throughout.</p>
      <DenseDataTable ariaLabel="Training choices and test outcomes" columns={columns} rows={groups}
        getRowId={row => row.key} maxVisibleRows={10} emptyText="No selections." />
      <p className="text-muted-foreground">{editor
        ? "Copy changes only the varied parameters in the unsaved definition. Backtest the fixed choice separately. Reusing these periods introduces selection bias."
        : "Read only. To copy a choice, run a complete walk-forward study with the current definition and settings."}</p>
    </section>
  );
}
