// Reads the composition parts of a definition and describes selection decisions. Only types come
// from the view model, which uses these functions, so neither module waits on the other to load.
import { formatRatioAsPercent } from "@/lib/format";
import type {
  StrategyBuilderJournalEvent,
  StrategyComponent,
  StrategyDefinition,
  StrategyGroup,
  StrategyParameterConstraint,
  StrategyScaleIn,
  StrategyScaleOut,
  StrategySelection,
  StrategySelectionPreference,
  StrategyTradeRule,
  StrategyUnfilledSlots
} from "@/types";
import type { DefinitionReader } from "@/screens/strategy-builder-screen.view-model";

export const SELECTION_PREFERENCES: readonly StrategySelectionPreference[] = ["Highest", "Lowest"];
export const UNFILLED_SLOTS: readonly StrategyUnfilledSlots[] = ["Redistribute", "Cash"];

// --- Reading ---

type Source = Record<string, unknown>;

function optionalText(reader: DefinitionReader, source: Source, key: string, path: string): Record<string, string> {
  return source[key] === undefined || source[key] === null ? {} : { [key]: reader.text(source, key, path, "") };
}

function optionalNumber(reader: DefinitionReader, source: Source, key: string, path: string): Record<string, number> {
  return source[key] === undefined || source[key] === null ? {} : { [key]: reader.number(source, key, path, 0) };
}

function optionalList<T>(reader: DefinitionReader, source: Source, key: string, path: string, read: (item: Source, itemPath: string) => T, known: readonly string[]): Record<string, T[]> {
  if (source[key] === undefined || source[key] === null) return {};
  return { [key]: reader.list(source, key, path, (item, itemPath) => read(reader.object(item, itemPath, known) ?? {}, itemPath)) };
}

export const COMPOSITION_KEYS = ["groups", "components", "selections", "parameterSpecifications", "parameterConstraints", "strictUnits"] as const;

export const STAGE_KEYS = ["scaleIns", "scaleOuts"] as const;

/** The stages of a trade rule, holding only the lists that are present. */
export function readStages(reader: DefinitionReader, rule: Source, path: string): Pick<StrategyTradeRule, "scaleIns" | "scaleOuts"> {
  return {
    ...optionalList(reader, rule, "scaleIns", path, (stage, stagePath): StrategyScaleIn => ({
      reason: reader.text(stage, "reason", stagePath, ""), when: reader.text(stage, "when", stagePath, ""), notional: reader.text(stage, "notional", stagePath, "")
    }), ["reason", "when", "notional"]),
    ...optionalList(reader, rule, "scaleOuts", path, (stage, stagePath): StrategyScaleOut => ({
      reason: reader.text(stage, "reason", stagePath, ""), when: reader.text(stage, "when", stagePath, ""), fraction: reader.text(stage, "fraction", stagePath, "0.5")
    }), ["reason", "when", "fraction"])
  };
}

function readSpecifications(reader: DefinitionReader, root: Source): Pick<StrategyDefinition, "parameterSpecifications"> {
  if (root.parameterSpecifications === undefined || root.parameterSpecifications === null) return {};
  const names = Object.keys(root.parameterSpecifications as object);
  const source = reader.object(root.parameterSpecifications, "parameterSpecifications", names) ?? {};
  return {
    parameterSpecifications: Object.fromEntries(Object.entries(source).map(([name, value]) => {
      const path = `parameterSpecifications.${name}`;
      const item = reader.object(value, path, ["description", "unit", "min", "max", "wholeNumber"]) ?? {};
      return [name, {
        ...optionalText(reader, item, "description", path), ...optionalText(reader, item, "unit", path),
        ...optionalNumber(reader, item, "min", path), ...optionalNumber(reader, item, "max", path),
        ...(reader.flag(item, "wholeNumber", path, false) ? { wholeNumber: true } : {})
      }];
    }))
  };
}

/** The composition parts of a definition, holding only those that are present. */
export function readComposition(reader: DefinitionReader, root: Source): Partial<StrategyDefinition> {
  return {
    ...optionalList(reader, root, "groups", "", (group, path): StrategyGroup => ({
      name: reader.text(group, "name", path, ""),
      members: reader.list(group, "members", path, (item, memberPath) => {
        const member = reader.object(item, memberPath, ["instrument", "from", "to"]) ?? {};
        return {
          instrument: reader.text(member, "instrument", memberPath, ""),
          ...optionalText(reader, member, "from", memberPath), ...optionalText(reader, member, "to", memberPath)
        };
      })
    }), ["name", "members"]),
    ...optionalList(reader, root, "components", "", (component, path): StrategyComponent => ({
      name: reader.text(component, "name", path, ""),
      description: reader.text(component, "description", path, ""),
      parameters: reader.list(component, "parameters", path, (item, itemPath) => reader.text({ item }, "item", itemPath, "")),
      expression: reader.text(component, "expression", path, "")
    }), ["name", "description", "parameters", "expression"]),
    ...optionalList(reader, root, "selections", "", (selection, path): StrategySelection => ({
      name: reader.text(selection, "name", path, ""),
      group: reader.text(selection, "group", path, ""),
      when: reader.text(selection, "when", path, "true"),
      everyDays: reader.number(selection, "everyDays", path, 0),
      ...optionalText(reader, selection, "eligible", path),
      score: reader.text(selection, "score", path, ""),
      prefer: reader.choice(selection, "prefer", path, SELECTION_PREFERENCES, "Highest"),
      count: reader.text(selection, "count", path, "1"),
      ...optionalText(reader, selection, "keepWithin", path),
      ...optionalText(reader, selection, "shortCount", path),
      ...optionalText(reader, selection, "weightBy", path),
      exposure: reader.text(selection, "exposure", path, "1"),
      ...optionalText(reader, selection, "shortExposure", path),
      ...optionalText(reader, selection, "maxWeight", path),
      unfilled: reader.choice(selection, "unfilled", path, UNFILLED_SLOTS, "Redistribute"),
      minimumMembers: reader.number(selection, "minimumMembers", path, 1),
      tolerance: reader.number(selection, "tolerance", path, 0.01),
      order: reader.order(selection, "order", path)
    }), [
      "name", "group", "when", "everyDays", "eligible", "score", "prefer", "count", "keepWithin", "shortCount", "weightBy", "exposure",
      "shortExposure", "maxWeight", "unfilled", "minimumMembers", "tolerance", "order"
    ]),
    ...readSpecifications(reader, root),
    ...optionalList(reader, root, "parameterConstraints", "", (constraint, path): StrategyParameterConstraint => ({
      reason: reader.text(constraint, "reason", path, ""), require: reader.text(constraint, "require", path, "")
    }), ["reason", "require"]),
    ...(reader.flag(root, "strictUnits", "", false) ? { strictUnits: true } : {})
  };
}

// --- Results ---

const MEMBER_STATUS = { Added: "added", Kept: "kept", LeftUnranked: "left as is, no data", Dropped: "dropped" } as const;

/** What a selection decided, in one line: "S1 added, rank 1, 40.0%; S2 dropped, rank 4". */
export function describeSelection(members: StrategyBuilderJournalEvent["members"]): string | null {
  if (!members || members.length === 0) return null;
  return members.map((member) => [
    `${member.instrument} ${MEMBER_STATUS[member.status] ?? member.status}`,
    member.side === "Sell" ? "short" : null,
    member.rank === null ? null : `rank ${member.rank}`,
    member.weight === null || member.status === "Dropped" ? null : formatRatioAsPercent(member.weight)
  ].filter(Boolean).join(", ")).join("; ");
}
