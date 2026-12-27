// Form sections for the composition parts of a definition: groups of instruments, reusable
// components, ranked selections, staged trades and what parameters may be.
import { useState } from "react";
import { Input } from "@/components/ui/input";
import { Button } from "@/components/ui/button";
import {
  AddButton,
  CheckboxField,
  ExpressionField,
  FieldFrame,
  InstrumentField,
  NumberField,
  Row,
  RowActions,
  RowList,
  SelectField,
  TextField,
  readText,
  useBuilderEditor
} from "@/screens/strategy-builder-fields";
import { getDefinitionValue, ORDER_TYPES, parseNumberText } from "@/screens/strategy-builder-screen.view-model";
import { SELECTION_PREFERENCES, UNFILLED_SLOTS } from "@/screens/strategy-builder-composition.reader";
import {
  appendOptionalItem,
  createComponent,
  createGroup,
  createGroupMember,
  createParameterConstraint,
  createScaleIn,
  createScaleOut,
  createSelection,
  declaredGroups,
  PARAMETER_UNITS,
  parseArgumentNames,
  removeOptionalItem,
  setParameterSpecification
} from "@/screens/strategy-builder-composition.view-model";

const PREFERENCE_OPTIONS = SELECTION_PREFERENCES.map((value) => ({ value, label: `${value} scores` }));
const UNFILLED_LABELS = { Redistribute: "Share it among those chosen", Cash: "Keep it in cash" } as const;
const UNFILLED_OPTIONS = UNFILLED_SLOTS.map((value) => ({ value, label: UNFILLED_LABELS[value] }));
const UNIT_OPTIONS = [{ value: "", label: "Not declared" }, ...PARAMETER_UNITS.map((value) => ({ value, label: value }))];

const rowKey = (index: number, length: number) => `${index}/${length}`;

function useOptionalList(path: string) {
  const { editStructure } = useBuilderEditor();
  return {
    add: (item: unknown) => editStructure((current) => appendOptionalItem(current, path, item)),
    remove: (index: number) => editStructure((current) => removeOptionalItem(current, path, index))
  };
}

interface OptionalFieldProps {
  path: string;
  label: string;
  context: string;
  hint?: string;
}

/** A date that may be left out. Clearing it removes it from the definition. */
function DateField({ path, label, context, hint }: OptionalFieldProps) {
  const { definition, setField } = useBuilderEditor();
  return (
    <FieldFrame path={path} label={label} context={context} hint={hint}>
      {(control) => (
        <Input id={control.id} type="date" aria-label={control.ariaLabel} aria-describedby={control.describedBy} error={control.invalid}
          value={readText(definition, path)} onChange={(event) => setField(path, event.target.value || undefined)} />
      )}
    </FieldFrame>
  );
}

/** A number that may be left out. Clearing it removes it; text that is not a number is not saved. */
function OptionalNumberField({ path, label, context, hint }: OptionalFieldProps) {
  const { definition, setField } = useBuilderEditor();
  const value = getDefinitionValue(definition, path);
  const [text, setText] = useState(() => (typeof value === "number" ? String(value) : ""));
  const problem = text.trim() !== "" && parseNumberText(text) === null;
  return (
    <FieldFrame path={path} label={label} context={context} hint={problem ? "Enter a number, or leave it blank." : hint}>
      {(control) => (
        <Input id={control.id} inputMode="decimal" className="font-mono" aria-label={control.ariaLabel} aria-describedby={control.describedBy}
          error={control.invalid || problem} value={text} autoComplete="off"
          onChange={(event) => {
            const next = event.target.value;
            setText(next);
            const parsed = parseNumberText(next);
            if (next.trim() === "") setField(path, undefined);
            else if (parsed !== null) setField(path, parsed);
          }} />
      )}
    </FieldFrame>
  );
}

function ArgumentNamesField({ path, context }: { path: string; context: string }) {
  const { definition, setField } = useBuilderEditor();
  const value = getDefinitionValue(definition, path);
  return (
    <FieldFrame path={path} label="Arguments" context={context} hint="Names separated by commas. An instrument argument is read as name.close.">
      {(control) => (
        <Input id={control.id} className="font-mono" aria-label={control.ariaLabel} aria-describedby={control.describedBy} error={control.invalid}
          value={Array.isArray(value) ? value.join(", ") : ""} placeholder="instrument, days" autoComplete="off" spellCheck={false}
          onChange={(event) => setField(path, parseArgumentNames(event.target.value))} />
      )}
    </FieldFrame>
  );
}

function groupOptions(groups: readonly string[], value: string, none: string) {
  return [
    { value: "", label: none },
    ...(value && !groups.includes(value) ? [{ value, label: `${value} (not declared)` }] : []),
    ...groups.map((group) => ({ value: group, label: group }))
  ];
}

/** Chooses whether a series is calculated once or for each member of a group. Hidden until there is a group. */
export function ForEachField({ path, context }: { path: string; context: string }) {
  const { definition } = useBuilderEditor();
  const groups = declaredGroups(definition);
  const value = readText(definition, path);
  if (groups.length === 0 && !value) return null;
  return (
    <SelectField path={path} label="Calculate for" context={context} options={groupOptions(groups, value, "The strategy, once")}
      hint={value ? "The expression reads the instrument as member; the result is read as Alias.name." : undefined} />
  );
}

export function GroupRows() {
  const { definition } = useBuilderEditor();
  const list = useOptionalList("groups");
  const rows = definition.groups ?? [];
  return (
    <RowList path="groups" title="Groups" addLabel="Add group" empty="No groups." onAdd={() => list.add(createGroup())}>
      {rows.map((_, index) => (
        <GroupRow key={rowKey(index, rows.length)} index={index} onRemove={() => list.remove(index)} />
      ))}
    </RowList>
  );
}

function GroupRow({ index, onRemove }: { index: number; onRemove: () => void }) {
  const { definition, aliases, editStructure } = useBuilderEditor();
  const path = `groups[${index}]`;
  const context = `Group ${index + 1}`;
  const members = definition.groups?.[index].members ?? [];
  const unused = aliases.filter((alias) => !members.some((member) => member.instrument === alias));
  const setMembers = (next: typeof members) => editStructure((current) => ({
    ...current, groups: current.groups?.map((group, position) => (position === index ? { ...group, members: next } : group))
  }));
  return (
    <Row path={path} actions={<RowActions subject={context.toLowerCase()} onRemove={onRemove} />}>
      <TextField path={`${path}.name`} label="Name" context={context} placeholder="sectors" />
      <RowList path={`${path}.members`} title="Members" addLabel="Add member" empty="No members."
        description="Earlier members win ties. Dates limit when a member can be ranked or held; leave them blank for always."
        onAdd={() => setMembers([...members, createGroupMember(unused[0] ?? "")])}>
        {members.map((_, position) => {
          const itemPath = `${path}.members[${position}]`;
          const itemContext = `${context} member ${position + 1}`;
          return (
            <Row key={rowKey(position, members.length)} path={itemPath} className="grid-cols-1 sm:grid-cols-3"
              actions={<RowActions subject={itemContext.toLowerCase()} onRemove={() => setMembers(members.filter((__, at) => at !== position))} />}>
              <InstrumentField path={`${itemPath}.instrument`} label="Instrument" context={itemContext} />
              <DateField path={`${itemPath}.from`} label="From" context={itemContext} />
              <DateField path={`${itemPath}.to`} label="To" context={itemContext} />
            </Row>
          );
        })}
      </RowList>
      {unused.length > 1 ? (
        <div>
          <AddButton label="Add every other instrument" onClick={() => setMembers([...members, ...unused.map((alias) => createGroupMember(alias))])} />
        </div>
      ) : null}
    </Row>
  );
}

export function ComponentRows() {
  const { definition } = useBuilderEditor();
  const list = useOptionalList("components");
  const rows = definition.components ?? [];
  return (
    <RowList path="components" title="Components" addLabel="Add component" empty="No components." onAdd={() => list.add(createComponent())}>
      {rows.map((_, index) => {
        const path = `components[${index}]`;
        const context = `Component ${index + 1}`;
        return (
          <Row key={rowKey(index, rows.length)} path={path} actions={<RowActions subject={context.toLowerCase()} onRemove={() => list.remove(index)} />}>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
              <TextField path={`${path}.name`} label="Name" context={context} placeholder="annual_volatility" />
              <ArgumentNamesField path={`${path}.parameters`} context={context} />
            </div>
            <TextField path={`${path}.description`} label="Description" context={context} />
            <ExpressionField path={`${path}.expression`} label="Expression" context={context}
              placeholder="stdev(pct_change(instrument.close, 1), days) * sqrt(252)" />
          </Row>
        );
      })}
    </RowList>
  );
}

export function SelectionRows() {
  const { definition } = useBuilderEditor();
  const list = useOptionalList("selections");
  const groups = declaredGroups(definition);
  const rows = definition.selections ?? [];
  return (
    <RowList path="selections" title="Selections" addLabel="Add selection" empty="No selections." onAdd={() => list.add(createSelection(groups[0]))}>
      {rows.map((selection, index) => {
        const path = `selections[${index}]`;
        const context = `Selection ${index + 1}`;
        return (
          <Row key={rowKey(index, rows.length)} path={path} actions={<RowActions subject={context.toLowerCase()} onRemove={() => list.remove(index)} />}>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
              <TextField path={`${path}.name`} label="Name" context={context} placeholder="monthly_rotation" />
              <SelectField path={`${path}.group`} label="Group" context={context} options={groupOptions(groups, selection.group, "Choose a group")} />
              <ExpressionField path={`${path}.when`} label="When" context={context} hint="Rank again only on days this is true, for example new_month." />
              <NumberField path={`${path}.everyDays`} label="Every (days)" context={context} integer min={0} hint="Least number of trading days between rankings." />
            </div>
            <ExpressionField path={`${path}.eligible`} label="Eligible if" context={context} placeholder="member.momentum > 0" hint="Optional. Checked for each member before ranking." />
            <ExpressionField path={`${path}.score`} label="Score" context={context} placeholder="member.momentum" hint="Members are ranked by this." />
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
              <SelectField path={`${path}.prefer`} label="Buy the" context={context} options={PREFERENCE_OPTIONS} />
              <ExpressionField path={`${path}.count`} label="How many" context={context} />
              <ExpressionField path={`${path}.keepWithin`} label="Keep while ranked within" context={context} hint="Optional. Keeps a holding that slips a little." />
            </div>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
              <ExpressionField path={`${path}.exposure`} label="Share of portfolio" context={context} />
              <ExpressionField path={`${path}.weightBy`} label="Size in proportion to" context={context} placeholder="1 / member.volatility" hint="Optional. Equal sizes when blank." />
              <ExpressionField path={`${path}.maxWeight`} label="Largest weight" context={context} hint="Optional limit on one member." />
            </div>
            {definition.allowShort || selection.shortCount || selection.shortExposure ? (
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <ExpressionField path={`${path}.shortCount`} label="How many to sell short" context={context} hint="Optional. Taken from the other end of the ranking." />
                <ExpressionField path={`${path}.shortExposure`} label="Share sold short" context={context} hint="Optional. The same as the share bought when blank." />
              </div>
            ) : null}
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
              <SelectField path={`${path}.unfilled`} label="Unused share" context={context} options={UNFILLED_OPTIONS} hint="When fewer members qualify than may be held." />
              <NumberField path={`${path}.minimumMembers`} label="Fewest to rank" context={context} integer min={1} hint="With fewer, nothing trades." />
              <NumberField path={`${path}.tolerance`} label="Tolerance" context={context} min={0} hint="Smaller changes of weight are left alone." />
            </div>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
              <SelectField path={`${path}.order.type`} label="Order type" context={context} options={ORDER_TYPES.map((value) => ({ value, label: value }))} />
              <NumberField path={`${path}.order.limitOffsetBps`} label="Limit offset (bps)" context={context} hint="Used by limit orders; ignored for market orders." />
            </div>
          </Row>
        );
      })}
    </RowList>
  );
}

/** Additions and partial closes of one trade rule. */
export function StageRows({ path, context }: { path: string; context: string }) {
  const { definition } = useBuilderEditor();
  const ins = useOptionalList(`${path}.scaleIns`);
  const outs = useOptionalList(`${path}.scaleOuts`);
  const count = (key: string) => {
    const list = getDefinitionValue(definition, `${path}.${key}`);
    return Array.isArray(list) ? list.length : 0;
  };
  const stages = (key: "scaleIns" | "scaleOuts", noun: string, size: string, sizeLabel: string, remove: (index: number) => void) =>
    Array.from({ length: count(key) }, (_, position) => {
      const itemPath = `${path}.${key}[${position}]`;
      const itemContext = `${context} ${noun} ${position + 1}`;
      return (
        <Row key={rowKey(position, count(key))} path={itemPath} className="grid-cols-1 md:grid-cols-3"
          actions={<RowActions subject={itemContext.toLowerCase()} onRemove={() => remove(position)} />}>
          <TextField path={`${itemPath}.reason`} label="Reason" context={itemContext} />
          <ExpressionField path={`${itemPath}.when`} label="When" context={itemContext} placeholder="trade_return >= 0.05" />
          <ExpressionField path={`${itemPath}.${size}`} label={sizeLabel} context={itemContext} />
        </Row>
      );
    });
  return (
    <>
      <RowList path={`${path}.scaleIns`} title="Additions" addLabel="Add addition" empty="No additions."
        description="Each adds to the open trade once, on the first day its condition holds." onAdd={() => ins.add(createScaleIn())}>
        {stages("scaleIns", "addition", "notional", "Amount added", ins.remove)}
      </RowList>
      <RowList path={`${path}.scaleOuts`} title="Partial closes" addLabel="Add partial close" empty="No partial closes."
        description="Each closes a fraction of what is still open, once." onAdd={() => outs.add(createScaleOut())}>
        {stages("scaleOuts", "partial close", "fraction", "Fraction closed", outs.remove)}
      </RowList>
    </>
  );
}

/** What each parameter may be, and relations between them. */
export function ParameterRuleRows() {
  const { definition, editStructure } = useBuilderEditor();
  const constraints = useOptionalList("parameterConstraints");
  const specifications = definition.parameterSpecifications ?? {};
  const names = [...new Set([...Object.keys(definition.parameters), ...Object.keys(specifications)])];
  const unlimited = names.filter((name) => !(name in specifications));
  const rows = definition.parameterConstraints ?? [];
  return (
    <>
      {names.length > 0 ? (
        <div className="min-w-0 space-y-2" role="group" aria-label="Parameter limits">
          <h4 className="text-sm font-semibold text-foreground">Limits and units</h4>
          {Object.keys(specifications).map((name) => {
            const path = `parameterSpecifications.${name}`;
            const context = `Limits of ${name}`;
            return (
              <Row key={name} path={path} className="grid-cols-1 sm:grid-cols-3"
                actions={<RowActions subject={`limits of ${name}`} onRemove={() => editStructure((current) => setParameterSpecification(current, name, null))} />}>
                <p className="min-w-0 text-sm sm:col-span-3"><code className="font-mono">{name}</code></p>
                <OptionalNumberField path={`${path}.min`} label="Smallest" context={context} />
                <OptionalNumberField path={`${path}.max`} label="Largest" context={context} />
                <SelectField path={`${path}.unit`} label="Unit" context={context} options={UNIT_OPTIONS} />
                <div className="sm:col-span-3"><CheckboxField path={`${path}.wholeNumber`} label="Whole numbers only" context={context} /></div>
              </Row>
            );
          })}
          {unlimited.length > 0 ? (
            <div className="flex flex-wrap gap-2">
              {unlimited.map((name) => (
                <Button key={name} type="button" variant="outline" size="sm"
                  onClick={() => editStructure((current) => setParameterSpecification(current, name, {}))}>
                  Set limits for {name}
                </Button>
              ))}
            </div>
          ) : null}
        </div>
      ) : null}
      <RowList path="parameterConstraints" title="Constraints" addLabel="Add constraint" empty="No constraints."
        description="Relations the parameters must satisfy, such as fast_days < slow_days. A sweep does not rank a combination that breaks one."
        onAdd={() => constraints.add(createParameterConstraint())}>
        {rows.map((_, index) => {
          const path = `parameterConstraints[${index}]`;
          const context = `Constraint ${index + 1}`;
          return (
            <Row key={rowKey(index, rows.length)} path={path} className="grid-cols-1 md:grid-cols-2"
              actions={<RowActions subject={context.toLowerCase()} onRemove={() => constraints.remove(index)} />}>
              <TextField path={`${path}.reason`} label="Reason" context={context} />
              <ExpressionField path={`${path}.require`} label="Require" context={context} />
            </Row>
          );
        })}
      </RowList>
    </>
  );
}
