// Research studies for the definition in the editor: a parameter sweep, a walk-forward study, a
// cost sensitivity ladder, a comparison of data sources, a split of the result by period, a
// combination with saved definitions and a comparison with random entry dates. Each reruns the research backtest with the settings entered above. Only a
// sweep of a saved definition is kept, so it can be reopened from the list below the sweep.
import { useId, useState } from "react";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Select } from "@/components/ui/select";
import { TabPanel, Tabs } from "@/components/ui/tabs";
import type { StrategyBuilderObjective } from "@/types";
import { BACKGROUND_START_HINT, RESEARCH_STUDIES_NOTICE } from "@/screens/strategy-builder-screen.copy";
import { CombinationStudy, PeriodStudy } from "@/screens/strategy-builder-portfolio-studies";
import { PlaceboStudy } from "@/screens/strategy-builder-placebo-study";
import { SourceComparisonStudy } from "@/screens/strategy-builder-source-study";
import { LabeledInput, RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { describeTrialCount } from "@/screens/strategy-builder-trial-count";
import type { StrategyBuilderStudiesState, StudyKind } from "@/screens/strategy-builder-studies.state";
import { BackgroundStartButton, StrategyBuilderStudyRunsPanel } from "@/screens/strategy-builder-study-runs";
import type { StrategyBuilderStudyRunsState } from "@/screens/strategy-builder-study-runs.state";
import { CostSensitivityResults, SweepResults, WalkForwardResults } from "@/screens/strategy-builder-study-results";
import { RetainedSweepExperiments } from "@/screens/strategy-builder-sweep-experiments";
import {
  createParameterRangeDraft,
  formatParameterValue,
  isObjective,
  MAX_COST_LEVELS,
  MAX_SLIPPAGE_BASIS_POINTS,
  MAX_SWEEP_COMBINATIONS,
  MAX_WALK_FORWARD_RUNS,
  OBJECTIVE_OPTIONS,
  parseParameterValues,
  type WalkForwardForm
} from "@/screens/strategy-builder-studies.view-model";

const TABS: Array<{ id: StudyKind; label: string }> = [
  { id: "sweep", label: "Parameter sweep" },
  { id: "walkForward", label: "Walk-forward" },
  { id: "costSensitivity", label: "Cost sensitivity" },
  { id: "providerSensitivity", label: "Data sources" },
  { id: "periods", label: "By period" },
  { id: "combination", label: "Combine" },
  { id: "placebo", label: "Placebo" }
];

export function ObjectiveField({ id, label, value, onChange }: {
  id: string;
  label: string;
  value: StrategyBuilderObjective;
  onChange: (value: StrategyBuilderObjective) => void;
}) {
  const hint = OBJECTIVE_OPTIONS.find((option) => option.value === value)?.hint;
  return (
    <div className="min-w-0 max-w-sm">
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      <Select id={id} value={value} aria-describedby={hint ? `${id}-hint` : undefined}
        onChange={(event) => { if (isObjective(event.target.value)) onChange(event.target.value); }}>
        {OBJECTIVE_OPTIONS.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
      </Select>
      {hint ? <p id={`${id}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{hint} Higher is better.</p> : null}
    </div>
  );
}

/** One row per named parameter of the definition: whether to vary it, and the values to try. */
function ParameterRangesEditor({ studies, optional }: { studies: StrategyBuilderStudiesState; optional: boolean }) {
  const id = useId();
  const { parameterNames, parameterDefaults, rangeDrafts, updateRangeDraft, parameterPlan } = studies;
  return (
    <fieldset className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3">
      <legend className="px-1 text-sm font-semibold text-foreground">Parameters to vary</legend>
      <p className="text-xs leading-5 text-muted-foreground">
        Only the definition's own named parameters can be varied. For each one, list values separated by commas, give a range as from, to
        and step, or both; the two are combined. {optional ? "With none chosen, every window tests the definition as it is." : null}
      </p>
      {parameterNames.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          This definition declares no parameters. Add one under Parameters and use it in an expression to have something to vary.
        </p>
      ) : null}
      {parameterNames.map((name) => {
        const draft = rangeDrafts[name] ?? createParameterRangeDraft();
        const error = draft.selected ? parameterPlan.errors[name] ?? null : null;
        const parsed = draft.selected && !error ? parseParameterValues(draft) : null;
        const rowId = `${id}-${name}`;
        return (
          <div key={name} className="rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3" data-testid={`study-parameter-${name}`}>
            <Checkbox checked={draft.selected} label={<>Vary <code className="font-mono">{name}</code></>}
              hint={`The definition's value is ${formatParameterValue(parameterDefaults[name] ?? Number.NaN)}.`}
              aria-label={`Vary ${name}`}
              onCheckedChange={(selected) => updateRangeDraft(name, { selected })} />
            {draft.selected ? (
              <div className="mt-2 space-y-2">
                <div className="grid grid-cols-1 gap-2 sm:grid-cols-[minmax(0,2fr)_repeat(3,minmax(0,1fr))]">
                  <LabeledInput id={`${rowId}-values`} label={`Values for ${name}`} placeholder="10, 20, 30" value={draft.values}
                    onChange={(values) => updateRangeDraft(name, { values })} />
                  <LabeledInput id={`${rowId}-from`} label={`From (${name})`} value={draft.from} onChange={(from) => updateRangeDraft(name, { from })} />
                  <LabeledInput id={`${rowId}-to`} label={`To (${name})`} value={draft.to} onChange={(to) => updateRangeDraft(name, { to })} />
                  <LabeledInput id={`${rowId}-step`} label={`Step (${name})`} value={draft.step} onChange={(step) => updateRangeDraft(name, { step })} />
                </div>
                {error ? <p role="alert" className="text-xs leading-5 text-danger">{error}</p> : null}
                {parsed ? (
                  <p className="text-xs leading-5 text-muted-foreground">
                    {parsed.values.length === 1 ? "1 value" : `${parsed.values.length} values`}: {parsed.values.map(formatParameterValue).join(", ")}
                  </p>
                ) : null}
              </div>
            ) : null}
          </div>
        );
      })}
    </fieldset>
  );
}

function SweepStudy({ studies, onApplyParameters }: { studies: StrategyBuilderStudiesState; onApplyParameters: (parameters: Record<string, number>) => void }) {
  const id = useId();
  const running = studies.running === "sweep";
  const blocker = studies.sharedBlocker ?? studies.sweepPlan.blocker;
  const trialCount = describeTrialCount(studies.trialCount);
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Runs the backtest once for every combination of the values below and ranks them. A sweep runs at most {MAX_SWEEP_COMBINATIONS} combinations.
      </p>
      <StudyForm label="Parameter sweep settings" blocker={blocker} onRun={studies.runSweep}>
        <ParameterRangesEditor studies={studies} optional={false} />
        <ObjectiveField id={`${id}-objective`} label="Rank combinations by" value={studies.sweepObjective} onChange={studies.setSweepObjective} />
        <LabeledInput id={`${id}-prior-trials`} label={trialCount.label} value={studies.priorTrialsText}
          onChange={studies.setPriorTrialsText} error={studies.priorTrialsError} placeholder="0"
          hint={trialCount.hint} />
        <StudyRunRow label="Run parameter sweep" busyLabel="Running sweep" running={running} blocker={blocker} plan={studies.sweepPlan.text} />
      </StudyForm>
      <RequestError title="The sweep could not be run" error={studies.sweep.error} />
      {studies.sweep.result ? <SweepResults result={studies.sweep.result} stale={studies.sweep.stale} onApply={onApplyParameters} /> : null}
      {studies.countedDefinitionId
        ? <RetainedSweepExperiments definitionId={studies.countedDefinitionId} refreshKey={studies.sweep.result?.experimentId ?? null} />
        : null}
    </div>
  );
}

function WalkForwardStudy({ studies, onApplyParameters, background }: {
  studies: StrategyBuilderStudiesState;
  onApplyParameters: (parameters: Record<string, number>) => void;
  background?: StrategyBuilderStudyRunsState;
}) {
  const id = useId();
  const running = studies.running === "walkForward";
  const plan = studies.walkForwardPlan;
  const blocker = studies.sharedBlocker ?? plan.blocker;
  const form = studies.walkForwardForm;
  const field = (name: Exclude<keyof WalkForwardForm, "anchoredTraining">, label: string, hint?: string) => (
    <LabeledInput id={`${id}-${name}`} label={label} hint={hint} error={plan.errors[name] ?? null} value={form[name]}
      onChange={(value) => studies.updateWalkForwardForm({ [name]: value })} />
  );
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Walks the backtest window in steps. Each step chooses the best combination on a training period, then runs it on the test period
        that follows, so parameters are scored on data they were not chosen on. A study runs at most {MAX_WALK_FORWARD_RUNS} backtests:
        windows × (combinations + 1).
      </p>
      <StudyForm label="Walk-forward settings" blocker={blocker} onRun={studies.runWalkForward}>
        <ParameterRangesEditor studies={studies} optional />
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
          {field("trainingDays", "Training period (days)", "Calendar days.")}
          {field("testDays", "Test period (days)", "Calendar days.")}
          {field("stepDays", "Step between windows (days)", "Blank or 0 uses the test period. A step shorter than the test period is refused.")}
        </div>
        <Checkbox checked={form.anchoredTraining} label="Anchor training at the start of the window"
          hint="Every training period starts on the first day and grows, instead of moving forward with each step."
          onCheckedChange={(anchoredTraining) => studies.updateWalkForwardForm({ anchoredTraining })} />
        <ObjectiveField id={`${id}-objective`} label="Choose in training, and report in testing, by" value={studies.walkForwardObjective}
          onChange={studies.setWalkForwardObjective} />
        <StudyRunRow label="Run walk-forward study" busyLabel="Running walk-forward" running={running} blocker={blocker} plan={plan.text}
          secondary={background ? <BackgroundStartButton blocker={blocker} runs={background} prepare={studies.prepareBackgroundWalkForward} /> : null} />
        {background ? <p className="text-xs leading-5 text-muted-foreground">{BACKGROUND_START_HINT}</p> : null}
      </StudyForm>
      <RequestError title="The walk-forward study could not be run" error={studies.walkForward.error} />
      {studies.walkForward.result ? <WalkForwardResults result={studies.walkForward.result} stale={studies.walkForward.stale}
        editor={blocker || !plan.settings || studies.walkForward.result.objective !== studies.walkForwardObjective ? undefined : {
          ...studies.walkScope, settings: plan.settings,
          apply: onApplyParameters, defaults: studies.parameterDefaults, ranges: studies.parameterPlan.ranges, windows: plan.windows
        }} /> : null}
    </div>
  );
}

function CostSensitivityStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "costSensitivity";
  const { slippagePlan } = studies;
  const blocker = studies.sharedBlocker ?? (slippagePlan.error ? "Fix the slippage levels." : null);
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Reruns the backtest at each slippage level to find where the result runs out. The levels replace the slippage entered in the
        backtest settings; everything else is reused.
      </p>
      <StudyForm label="Cost sensitivity settings" blocker={blocker} onRun={studies.runCostSensitivity}>
        <div className="max-w-xl">
          <LabeledInput id={`${id}-levels`} label="Slippage levels (bps)" value={studies.slippageLevels} error={slippagePlan.error}
            hint={`Separated by commas. At most ${MAX_COST_LEVELS} levels, each between 0 and ${MAX_SLIPPAGE_BASIS_POINTS} basis points.`}
            onChange={studies.setSlippageLevels} />
        </div>
        <StudyRunRow label="Run cost sensitivity" busyLabel="Running cost sensitivity" running={running} blocker={blocker}
          plan={slippagePlan.error ? null : `${slippagePlan.levels.length === 1 ? "1 level" : `${slippagePlan.levels.length} levels`} of at most ${MAX_COST_LEVELS}`} />
      </StudyForm>
      <RequestError title="The cost sensitivity study could not be run" error={studies.costSensitivity.error} />
      {studies.costSensitivity.result
        ? <CostSensitivityResults result={studies.costSensitivity.result} stale={studies.costSensitivity.stale} />
        : null}
    </div>
  );
}

export function StrategyBuilderStudiesPanel({ studies, onApplyParameters, background }: {
  studies: StrategyBuilderStudiesState;
  onApplyParameters: (parameters: Record<string, number>) => void;
  /** Walk-forward studies that keep running when the page is left. */
  background?: StrategyBuilderStudyRunsState;
}) {
  const [tab, setTab] = useState<StudyKind>("sweep");
  // While a study runs its tab stays in view, so the progress line and the result are not lost behind another tab.
  // The disputed-day test runs inside the source comparison, so it has no tab of its own.
  const runningTab = studies.running === "decisiveDays" ? "providerSensitivity" : studies.running;
  const active = runningTab ?? tab;
  return (
    <Card role="region" aria-label="Studies" className="min-w-0" data-testid="strategy-builder-studies">
      <CardHeader>
        <CardTitle>Studies</CardTitle>
        <CardDescription>{RESEARCH_STUDIES_NOTICE}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">
        {background ? <StrategyBuilderStudyRunsPanel runs={background} /> : null}
        <Tabs
          className="grid-cols-1"
          value={active}
          tabs={TABS.map((item) => ({ ...item, disabled: runningTab !== null && runningTab !== item.id }))}
          onValueChange={(value) => {
            const chosen = TABS.find((item) => item.id === value);
            if (chosen) setTab(chosen.id);
          }}
        >
          <TabPanel>{active === "sweep" ? <SweepStudy studies={studies} onApplyParameters={onApplyParameters} /> : null}</TabPanel>
          <TabPanel>{active === "walkForward" ? <WalkForwardStudy studies={studies} onApplyParameters={onApplyParameters} background={background} /> : null}</TabPanel>
          <TabPanel>{active === "costSensitivity" ? <CostSensitivityStudy studies={studies} /> : null}</TabPanel>
          <TabPanel>{active === "providerSensitivity" ? <SourceComparisonStudy studies={studies} /> : null}</TabPanel>
          <TabPanel>{active === "periods" ? <PeriodStudy studies={studies} /> : null}</TabPanel>
          <TabPanel>{active === "combination" ? <CombinationStudy studies={studies} /> : null}</TabPanel>
          <TabPanel>{active === "placebo" ? <PlaceboStudy studies={studies} /> : null}</TabPanel>
        </Tabs>
      </CardContent>
    </Card>
  );
}
