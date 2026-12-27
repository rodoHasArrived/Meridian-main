// The Strategy Builder form: one section per part of the definition model. Sections only lay out
// fields; values, edits and findings all flow through the path-addressed field primitives.
import { useState, type ReactNode } from "react";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { InstrumentReferenceCard, InstrumentSymbolField } from "@/screens/strategy-builder-instruments";
import {
  BALANCE_LEGS_HINT,
  EXPRESSION_SEMANTICS_ALIGNED_DETAIL,
  EXPRESSION_SEMANTICS_LEGACY_DETAIL,
  EXPRESSION_SEMANTICS_UPGRADE_HINT,
  SECURITY_MASTER_UNAVAILABLE_DETAIL,
  SECURITY_MASTER_UNAVAILABLE_TITLE
} from "@/screens/strategy-builder-screen.copy";
import { ComponentRows, ForEachField, GroupRows, ParameterRuleRows, SelectionRows, StageRows } from "@/screens/strategy-builder-composition";
import { pluralizeCount } from "@/lib/format";
import {
  CheckboxField,
  ExpressionField,
  FieldDiagnostics,
  InstrumentField,
  NameValueRows,
  NumberField,
  Row,
  RowActions,
  RowList,
  SelectField,
  TextField,
  useBuilderEditor
} from "@/screens/strategy-builder-fields";
import {
  appendDefinitionItem,
  BUILDER_SECTIONS,
  createBaseAllocation,
  createExit,
  createFilter,
  createHalt,
  createInstrument,
  createLeg,
  createRebalance,
  createRebalanceTarget,
  createRule,
  createSeries,
  expressionSemanticsOf,
  fieldDomId,
  LEG_SIDES,
  moveDefinitionItem,
  ORDER_TYPES,
  removeDefinitionItem,
  type BuilderSectionId,
  type SectionDiagnosticCount,
  upgradeExpressionSemantics
} from "@/screens/strategy-builder-screen.view-model";

const ORDER_TYPE_OPTIONS = ORDER_TYPES.map((value) => ({ value, label: value }));
const SIDE_OPTIONS = LEG_SIDES.map((value) => ({ value, label: value }));

export function sectionDomId(id: BuilderSectionId): string {
  return `strategy-builder-section-${id}`;
}

function sectionTitle(id: BuilderSectionId): string {
  return BUILDER_SECTIONS.find((section) => section.id === id)?.title ?? id;
}

function Section({ id, description, counts, children }: {
  id: BuilderSectionId;
  description: string;
  counts: Record<BuilderSectionId, SectionDiagnosticCount>;
  children: ReactNode;
}) {
  const headingId = `${sectionDomId(id)}-title`;
  const count = counts[id];
  return (
    <Card id={sectionDomId(id)} role="region" aria-labelledby={headingId} className="min-w-0 scroll-mt-4">
      <CardHeader>
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle id={headingId}>{sectionTitle(id)}</CardTitle>
          {count.errors > 0 ? <Badge variant="danger">{pluralizeCount(count.errors, "error")}</Badge> : null}
          {count.warnings > 0 ? <Badge variant="warning">{pluralizeCount(count.warnings, "warning")}</Badge> : null}
        </div>
        <CardDescription>{description}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">{children}</CardContent>
    </Card>
  );
}

/** Add, remove and reorder commands for the list at `path`. */
function useList(path: string) {
  const { editStructure } = useBuilderEditor();
  return {
    add: (item: unknown) => editStructure((current) => appendDefinitionItem(current, path, item)),
    remove: (index: number) => editStructure((current) => removeDefinitionItem(current, path, index)),
    move: (index: number, delta: -1 | 1) => editStructure((current) => moveDefinitionItem(current, path, index, delta))
  };
}

/** Rows remount when the list changes length, so no row keeps text typed into a row that was removed. */
function rowKey(index: number, length: number): string {
  return `${index}/${length}`;
}

function OrderFields({ path, title, context }: { path: string; title: string; context: string }) {
  return (
    <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3" id={fieldDomId(path)}>
      <legend className="px-1 text-xs font-semibold text-muted-foreground">{title}</legend>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <SelectField path={`${path}.type`} label="Type" context={context} options={ORDER_TYPE_OPTIONS} />
        <NumberField path={`${path}.limitOffsetBps`} label="Limit offset (bps)" context={context}
          hint="Used by limit orders; ignored for market orders." />
      </div>
      <FieldDiagnostics path={path} />
    </fieldset>
  );
}

/**
 * The expression semantics version, read-only. A builder-v1 definition can be upgraded; the
 * upgrade is an edit like any other, so the next save writes it as a new revision.
 */
function ExpressionSemanticsField() {
  const { definition, editStructure } = useBuilderEditor();
  const semantics = expressionSemanticsOf(definition);
  const legacy = semantics === "builder-v1";
  const detailId = `${fieldDomId("expressionSemantics")}-detail`;
  return (
    <div className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" id={fieldDomId("expressionSemantics")}
      role="group" aria-label="Expression semantics" aria-describedby={detailId}>
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-xs font-semibold text-muted-foreground">Expression semantics</span>
        <Badge variant={legacy ? "warning" : "success"} data-testid="strategy-builder-expression-semantics">{legacy ? "Original rules (v1)" : "Designer rules (v2)"}</Badge>
        {legacy ? (
          <Button type="button" size="sm" variant="outline" onClick={() => editStructure(upgradeExpressionSemantics)}>
            Upgrade to Designer rules (v2)
          </Button>
        ) : null}
      </div>
      <p id={detailId} className="text-xs text-muted-foreground">
        {legacy ? EXPRESSION_SEMANTICS_LEGACY_DETAIL : EXPRESSION_SEMANTICS_ALIGNED_DETAIL}
      </p>
      {legacy ? <p className="text-xs text-muted-foreground">{EXPRESSION_SEMANTICS_UPGRADE_HINT}</p> : null}
      <FieldDiagnostics path="expressionSemantics" />
    </div>
  );
}

function BasicsSection({ counts }: SectionProps) {
  return (
    <Section id="basics" counts={counts} description="What the strategy is called and the limits that apply to the whole definition.">
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <TextField path="name" label="Name" placeholder="Preferred pair rotation" />
        <TextField path="version" label="Version" />
      </div>
      <TextField path="description" label="Description" />
      <ExpressionSemanticsField />
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <NumberField path="maxOpenTrades" label="Max open trades" integer min={0} hint="How many rule trades may be open at once." />
        <div className="self-end pb-2">
          <CheckboxField path="allowShort" label="Allow short positions" hint="When off, a sell leg can only reduce a holding." />
        </div>
      </div>
      <CheckboxField path="strictUnits" label="Refuse mixed units"
        hint="Comparing a price with a share count, or sizing a trade with a ratio, is an error instead of a warning. A plain number that scales a value then carries no unit." />
      <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3" id={fieldDomId("data")}>
        <legend className="px-1 text-xs font-semibold text-muted-foreground">Data policy</legend>
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <NumberField path="data.maxStaleDays" label="Max stale days" integer min={0}
            hint="How long a missing price may be carried forward." />
          <div className="self-end pb-2">
            <CheckboxField path="data.resetWindowsOnGap" label="Reset rolling windows on a data gap"
              hint="Restart rolling calculations after a gap longer than the stale limit." />
          </div>
        </div>
        <div className="mt-3">
          <CheckboxField path="data.requireFreshPrices" label="Require fresh prices"
            hint="Price fields and dividend yield are missing on a day an instrument prints no bar, so a series that combines instruments only counts days every leg traded." />
        </div>
        <FieldDiagnostics path="data" />
      </fieldset>
    </Section>
  );
}

function InstrumentsSection({ counts, symbolSearch }: SectionProps & { symbolSearch: boolean }) {
  const { definition, securityMasterUnavailable } = useBuilderEditor();
  const list = useList("instruments");
  const rows = definition.instruments;
  // Search refused for lack of permission is refused for every row, so it is said once, here.
  const [searchBlocked, setSearchBlocked] = useState<string | null>(null);
  return (
    <Section id="instruments" counts={counts}
      description="The symbols the strategy trades. Expressions read them by alias, such as A.close. A constant typed here is read as A.constantName and overrides a value of the same name recorded in the Security Master. A recorded date is read as A.days_to_name: calendar days until it, negative once passed. Dividend fields never look ahead.">
      {securityMasterUnavailable ? (
        <Callout tone="warning" title={SECURITY_MASTER_UNAVAILABLE_TITLE}>{SECURITY_MASTER_UNAVAILABLE_DETAIL}</Callout>
      ) : null}
      {searchBlocked ? <p role="status" className="text-sm text-muted-foreground">{searchBlocked}</p> : null}
      <RowList path="instruments" title="Declared instruments" addLabel="Add instrument" empty="No instruments yet."
        onAdd={() => list.add(createInstrument())}>
        {rows.map((_, index) => {
          const path = `instruments[${index}]`;
          const context = `Instrument ${index + 1}`;
          return (
            <Row key={rowKey(index, rows.length)} path={path}
              actions={<RowActions subject={`instrument ${index + 1}`} onRemove={() => list.remove(index)} />}>
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <TextField path={`${path}.alias`} label="Alias" context={context} placeholder="A" />
                <InstrumentSymbolField index={index} context={context} searchBlocked={!symbolSearch || searchBlocked !== null} onSearchBlocked={setSearchBlocked} />
              </div>
              <InstrumentReferenceCard index={index} />
              <NameValueRows mapPath={`${path}.constants`} title="Constants" addLabel="Add constant" prefix="constant"
                description="Optional. A constant with the same name as a recorded value replaces it for this definition."
                subject={`${context} constant`} empty="No constants." />
            </Row>
          );
        })}
      </RowList>
    </Section>
  );
}

function ParametersSection({ counts }: SectionProps) {
  return (
    <Section id="parameters" counts={counts} description="Named numbers that expressions use by name, so a threshold is changed in one place.">
      <NameValueRows mapPath="parameters" title="Parameters" addLabel="Add parameter" prefix="param" subject="Parameter"
        empty="No parameters yet." />
      <ParameterRuleRows />
    </Section>
  );
}

function SeriesSection({ counts }: SectionProps) {
  const { definition } = useBuilderEditor();
  const list = useList("series");
  const rows = definition.series;
  return (
    <Section id="series" counts={counts}
      description="Values calculated every trading day, in this order. A series can use the ones above it, so order matters.">
      <RowList path="series" title="Series" addLabel="Add series" empty="No series yet." onAdd={() => list.add(createSeries())}>
        {rows.map((_, index) => {
          const path = `series[${index}]`;
          const context = `Series ${index + 1}`;
          return (
            <Row key={rowKey(index, rows.length)} path={path} className="grid-cols-1 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]"
              actions={
                <RowActions subject={`series ${index + 1}`} reorderable
                  onMoveUp={index > 0 ? () => list.move(index, -1) : null}
                  onMoveDown={index < rows.length - 1 ? () => list.move(index, 1) : null}
                  onRemove={() => list.remove(index)} />
              }>
              <div className="min-w-0 space-y-3">
                <TextField path={`${path}.name`} label="Name" context={context} placeholder="spread" />
                {rows[index].economicInput ? null : <ForEachField path={`${path}.forEach`} context={context} />}
              </div>
              {rows[index].economicInput ? (
                <div className="min-w-0 space-y-1 text-sm">
                  <p>Retained economic input · {rows[index].economicInput?.nativeUnits}</p>
                  <code className="break-all text-xs">{rows[index].economicInput?.receiptSha256}</code>
                  <p>Maximum observation age: {rows[index].economicInput?.maxObservationAgeDays} days</p>
                </div>
              ) : <ExpressionField path={`${path}.expression`} label="Expression" context={context} placeholder="A.close - B.close" />}
            </Row>
          );
        })}
      </RowList>
    </Section>
  );
}

function BaseAllocationsSection({ counts }: SectionProps) {
  const { definition, aliases } = useBuilderEditor();
  const list = useList("baseAllocations");
  const rows = definition.baseAllocations;
  return (
    <Section id="baseAllocations" counts={counts}
      description="Holdings bought once every base instrument has a price, before any rule acts. Weights are fractions of the portfolio.">
      <RowList path="baseAllocations" title="Base allocations" addLabel="Add base allocation" empty="No base allocations."
        onAdd={() => list.add(createBaseAllocation(aliases[0] ?? ""))}>
        {rows.map((_, index) => {
          const path = `baseAllocations[${index}]`;
          const context = `Base allocation ${index + 1}`;
          return (
            <Row key={rowKey(index, rows.length)} path={path} className="grid-cols-1 sm:grid-cols-2"
              actions={<RowActions subject={`base allocation ${index + 1}`} onRemove={() => list.remove(index)} />}>
              <InstrumentField path={`${path}.instrument`} label="Instrument" context={context} />
              <NumberField path={`${path}.weight`} label="Weight" context={context} />
            </Row>
          );
        })}
      </RowList>
    </Section>
  );
}

function RuleCard({ index, total }: { index: number; total: number }) {
  const { definition, aliases } = useBuilderEditor();
  const rules = useList("rules");
  const path = `rules[${index}]`;
  const rule = definition.rules[index];
  const context = `Rule ${index + 1}`;
  const filters = useList(`${path}.filters`);
  const legs = useList(`${path}.legs`);
  const exits = useList(`${path}.exits`);
  return (
    <Row path={path}
      actions={
        <RowActions subject={`rule ${index + 1}`} reorderable
          onMoveUp={index > 0 ? () => rules.move(index, -1) : null}
          onMoveDown={index < total - 1 ? () => rules.move(index, 1) : null}
          onRemove={() => rules.remove(index)} />
      }>
      <TextField path={`${path}.name`} label="Name" context={context} placeholder="rotate_a_to_b" />
      <ExpressionField path={`${path}.entry`} label="Entry condition" context={context} hint="The rule opens a trade on a day this is true and every filter passes." />
      <ExpressionField path={`${path}.notional`} label="Notional" context={context} hint="Trade size as an expression, in currency." />

      <RowList path={`${path}.filters`} title="Entry filters" addLabel="Add filter" empty="No filters."
        description="Each must hold for the entry to go ahead; the reason is recorded when one blocks it."
        onAdd={() => filters.add(createFilter())}>
        {rule.filters.map((_, position) => {
          const itemPath = `${path}.filters[${position}]`;
          const itemContext = `${context} filter ${position + 1}`;
          return (
            <Row key={rowKey(position, rule.filters.length)} path={itemPath} className="grid-cols-1 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]"
              actions={<RowActions subject={`${itemContext.toLowerCase()}`} onRemove={() => filters.remove(position)} />}>
              <TextField path={`${itemPath}.reason`} label="Reason" context={itemContext} placeholder="window_warming_up" />
              <ExpressionField path={`${itemPath}.require`} label="Require" context={itemContext} />
            </Row>
          );
        })}
      </RowList>

      <RowList path={`${path}.legs`} title="Legs" addLabel="Add leg" empty="No legs."
        description="What the trade buys and sells. Weights split the notional across legs."
        onAdd={() => legs.add(createLeg(aliases[0] ?? ""))}>
        {rule.legs.map((_, position) => {
          const itemPath = `${path}.legs[${position}]`;
          const itemContext = `${context} leg ${position + 1}`;
          return (
            <Row key={rowKey(position, rule.legs.length)} path={itemPath} className="grid-cols-1 sm:grid-cols-3"
              actions={<RowActions subject={`${itemContext.toLowerCase()}`} onRemove={() => legs.remove(position)} />}>
              <InstrumentField path={`${itemPath}.instrument`} label="Instrument" context={itemContext} />
              <SelectField path={`${itemPath}.side`} label="Side" context={itemContext} options={SIDE_OPTIONS} />
              <NumberField path={`${itemPath}.weight`} label="Weight" context={itemContext} />
            </Row>
          );
        })}
      </RowList>

      <RowList path={`${path}.exits`} title="Exits" addLabel="Add exit" empty="No exits."
        description="The trade closes on the first condition that is true; its reason is recorded."
        onAdd={() => exits.add(createExit())}>
        {rule.exits.map((_, position) => {
          const itemPath = `${path}.exits[${position}]`;
          const itemContext = `${context} exit ${position + 1}`;
          return (
            <Row key={rowKey(position, rule.exits.length)} path={itemPath} className="grid-cols-1 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]"
              actions={<RowActions subject={`${itemContext.toLowerCase()}`} onRemove={() => exits.remove(position)} />}>
              <TextField path={`${itemPath}.reason`} label="Reason" context={itemContext} placeholder="stop_loss" />
              <ExpressionField path={`${itemPath}.when`} label="When" context={itemContext} />
            </Row>
          );
        })}
      </RowList>

      <StageRows path={path} context={context} />

      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <NumberField path={`${path}.entryOrderWorkingDays`} label="Entry order working days" context={context} integer min={0}
          hint="How long an unfilled entry order keeps working." />
        <NumberField path={`${path}.cooldownDays`} label="Cooldown days" context={context} integer min={0}
          hint="Days to wait after an exit before this rule may enter again." />
      </div>
      <CheckboxField path={`${path}.balanceLegs`} label="Balance the legs" context={context} hint={BALANCE_LEGS_HINT} />
      <div className="grid grid-cols-1 gap-3 lg:grid-cols-2">
        <OrderFields path={`${path}.entryOrder`} title="Entry order" context={`${context} entry order`} />
        <OrderFields path={`${path}.exitOrder`} title="Exit order" context={`${context} exit order`} />
      </div>
    </Row>
  );
}

function RulesSection({ counts }: SectionProps) {
  const { definition } = useBuilderEditor();
  const list = useList("rules");
  const rows = definition.rules;
  return (
    <Section id="rules" counts={counts} description="Each rule opens a trade when its entry condition holds and closes it on one of its exits.">
      <RowList path="rules" title="Trade rules" addLabel="Add trade rule" empty="No trade rules yet." onAdd={() => list.add(createRule())}>
        {rows.map((_, index) => <RuleCard key={rowKey(index, rows.length)} index={index} total={rows.length} />)}
      </RowList>
    </Section>
  );
}

function RebalanceCard({ index }: { index: number }) {
  const { definition, aliases } = useBuilderEditor();
  const rebalances = useList("rebalances");
  const path = `rebalances[${index}]`;
  const rebalance = definition.rebalances[index];
  const context = `Rebalance ${index + 1}`;
  const targets = useList(`${path}.targets`);
  return (
    <Row path={path} actions={<RowActions subject={`rebalance ${index + 1}`} onRemove={() => rebalances.remove(index)} />}>
      <TextField path={`${path}.name`} label="Name" context={context} />
      <ExpressionField path={`${path}.when`} label="When" context={context} hint="Rebalance only on days this is true; use true for always." />
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <NumberField path={`${path}.everyDays`} label="Every (days)" context={context} integer min={0}
          hint="Least number of trading days between rebalances." />
        <NumberField path={`${path}.tolerance`} label="Tolerance" context={context} min={0}
          hint="Drift from target, as a fraction, that is left alone (0.01 is 1%)." />
      </div>
      <RowList path={`${path}.targets`} title="Targets" addLabel="Add target" empty="No targets."
        description="Target weight of each instrument, as an expression."
        onAdd={() => targets.add(createRebalanceTarget(aliases[0] ?? ""))}>
        {rebalance.targets.map((_, position) => {
          const itemPath = `${path}.targets[${position}]`;
          const itemContext = `${context} target ${position + 1}`;
          return (
            <Row key={rowKey(position, rebalance.targets.length)} path={itemPath} className="grid-cols-1 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]"
              actions={<RowActions subject={`${itemContext.toLowerCase()}`} onRemove={() => targets.remove(position)} />}>
              <InstrumentField path={`${itemPath}.instrument`} label="Instrument" context={itemContext} />
              <ExpressionField path={`${itemPath}.weight`} label="Weight" context={itemContext} placeholder="0.5" />
            </Row>
          );
        })}
      </RowList>
      <OrderFields path={`${path}.order`} title="Rebalance order" context={`${context} order`} />
    </Row>
  );
}

function RebalancesSection({ counts }: SectionProps) {
  const { definition } = useBuilderEditor();
  const list = useList("rebalances");
  const rows = definition.rebalances;
  return (
    <Section id="rebalances" counts={counts} description="Scheduled moves back to target weights, independent of the trade rules.">
      <RowList path="rebalances" title="Rebalances" addLabel="Add rebalance" empty="No rebalances." onAdd={() => list.add(createRebalance())}>
        {rows.map((_, index) => <RebalanceCard key={rowKey(index, rows.length)} index={index} />)}
      </RowList>
    </Section>
  );
}

function HaltsSection({ counts }: SectionProps) {
  const { definition } = useBuilderEditor();
  const list = useList("halts");
  const rows = definition.halts;
  return (
    <Section id="halts" counts={counts} description="Conditions that stop the strategy from opening trades until they clear.">
      <RowList path="halts" title="Halts" addLabel="Add halt" empty="No halts." onAdd={() => list.add(createHalt())}>
        {rows.map((_, index) => {
          const path = `halts[${index}]`;
          const context = `Halt ${index + 1}`;
          return (
            <Row key={rowKey(index, rows.length)} path={path}
              actions={<RowActions subject={`halt ${index + 1}`} onRemove={() => list.remove(index)} />}>
              <div className="grid grid-cols-1 gap-3 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
                <TextField path={`${path}.reason`} label="Reason" context={context} placeholder="drawdown_limit" />
                <ExpressionField path={`${path}.when`} label="When" context={context} />
              </div>
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <NumberField path={`${path}.resumeAfterDays`} label="Resume after (days)" context={context} integer min={0} />
                <div className="self-end pb-2">
                  <CheckboxField path={`${path}.closeOpenTrades`} label="Close open trades" context={context}
                    hint="Exit every open trade when the halt starts." />
                </div>
              </div>
            </Row>
          );
        })}
      </RowList>
    </Section>
  );
}

interface SectionProps {
  counts: Record<BuilderSectionId, SectionDiagnosticCount>;
}

/** Every section of the definition, in model order. Must render inside `BuilderEditorProvider`. */
/** @param symbolSearch False when the host must not be asked anything; symbols are then typed. */
export function StrategyBuilderEditor({ counts, symbolSearch = true }: SectionProps & { symbolSearch?: boolean }) {
  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-editor">
      <BasicsSection counts={counts} />
      <InstrumentsSection counts={counts} symbolSearch={symbolSearch} />
      <Section id="groups" counts={counts} description="Sets of instruments to calculate a series for, compare with each other, or choose from.">
        <GroupRows />
      </Section>
      <ParametersSection counts={counts} />
      <Section id="components" counts={counts} description="Expressions with named arguments that other expressions call by name. A component can call the ones above it.">
        <ComponentRows />
      </Section>
      <SeriesSection counts={counts} />
      <BaseAllocationsSection counts={counts} />
      <RulesSection counts={counts} />
      <RebalancesSection counts={counts} />
      <Section id="selections" counts={counts}
        description="Ranks a group and holds its best members at target weights. A selection owns every position in its group: a member it does not choose is sold.">
        <SelectionRows />
      </Section>
      <HaltsSection counts={counts} />
    </div>
  );
}
