// Pure logic for the Strategy Builder: definition defaults, immutable edits addressed by the same
// paths the validator reports, diagnostic placement, JSON import, request building and result
// formatting. Nothing here touches React, the DOM or the network.
import { isApiError } from "@/lib/api-errors";
import type { SecurityMasterEntry } from "@/types";
import { formatCount, formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import type {
  StrategyBaseAllocation,
  StrategyBuilderAttribution,
  StrategyBuilderBacktestRequest,
  StrategyBuilderBacktestSummary,
  StrategyBuilderCashEvent,
  StrategyBuilderCatalog,
  StrategyBuilderCorporateActionSource,
  StrategyBuilderDataQualityReport,
  StrategyBuilderDataSource,
  StrategyBuilderEquityPoint,
  StrategyBuilderJournalAction,
  StrategyBuilderJournalDay,
  StrategyBuilderSaveRequest,
  StrategyBuilderTrade,
  StrategyBuilderTradeStatistics,
  StrategyBuilderTradeStatus,
  StrategyBuilderValidation,
  StrategyDataPolicy,
  StrategyDefinition,
  StrategyDefinitionDiagnostic,
  StrategyEntryFilter,
  StrategyExitCondition,
  StrategyExpressionSemantics,
  StrategyHalt,
  StrategyInstrument,
  StrategyInstrumentCard,
  StrategyInstrumentStatus,
  StrategyLegSide,
  StrategyOrderSettings,
  StrategyOrderType,
  StrategyRebalance,
  StrategyRebalanceTarget,
  StrategySeries,
  StrategyTradeLeg,
  StrategyTradeRule
} from "@/types";
import {
  COMPOSITION_KEYS,
  describeSelection,
  readComposition,
  readStages,
  STAGE_KEYS
} from "@/screens/strategy-builder-composition.reader";

// --- Defaults (mirror the server's defaults for omitted properties, except the expression
// semantics version: an omitted version is builder-v1 on the server, but a definition created here
// from nothing is deliberately aligned-v2, so a blank definition always writes it out) ---

export const ORDER_TYPES: readonly StrategyOrderType[] = ["Market", "Limit"];
export const EXPRESSION_SEMANTICS: readonly StrategyExpressionSemantics[] = ["builder-v1", "aligned-v2"];
/** What a definition created from nothing is evaluated under. */
export const NEW_DEFINITION_SEMANTICS: StrategyExpressionSemantics = "aligned-v2";
/** What a definition without a version is evaluated under, on the server and here. */
export const LEGACY_SEMANTICS: StrategyExpressionSemantics = "builder-v1";
export const LEG_SIDES: readonly StrategyLegSide[] = ["Buy", "Sell"];

export function createOrderSettings(): StrategyOrderSettings {
  return { type: "Market", limitOffsetBps: 0 };
}

export function createDataPolicy(): StrategyDataPolicy {
  return { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false };
}

export function createBlankDefinition(): StrategyDefinition {
  return {
    name: "",
    description: "",
    version: "1",
    instruments: [],
    parameters: {},
    series: [],
    baseAllocations: [],
    rules: [],
    rebalances: [],
    halts: [],
    data: createDataPolicy(),
    maxOpenTrades: 1,
    allowShort: false,
    expressionSemantics: NEW_DEFINITION_SEMANTICS
  };
}

/** The rules `definition` is evaluated under; an absent version is builder-v1, as on the server. */
export function expressionSemanticsOf(definition: StrategyDefinition): StrategyExpressionSemantics {
  return definition.expressionSemantics ?? LEGACY_SEMANTICS;
}

/**
 * The definition moved to aligned-v2. The expressions are untouched: what no longer compiles is
 * for validation to report, not for the upgrade to rewrite silently.
 */
export function upgradeExpressionSemantics(definition: StrategyDefinition): StrategyDefinition {
  return expressionSemanticsOf(definition) === "aligned-v2" ? definition : { ...definition, expressionSemantics: "aligned-v2" };
}

export function createInstrument(): StrategyInstrument {
  return { alias: "", symbol: "", constants: {} };
}

export function createSeries(): StrategySeries {
  return { name: "", expression: "" };
}

export function createBaseAllocation(instrument = ""): StrategyBaseAllocation {
  return { instrument, weight: 1 };
}

export function createFilter(): StrategyEntryFilter {
  return { reason: "", require: "" };
}

export function createLeg(instrument = ""): StrategyTradeLeg {
  return { instrument, side: "Buy", weight: 1 };
}

export function createExit(): StrategyExitCondition {
  return { reason: "", when: "" };
}

export function createRule(): StrategyTradeRule {
  return {
    name: "",
    entry: "",
    filters: [],
    notional: "",
    legs: [],
    exits: [],
    entryOrderWorkingDays: 3,
    cooldownDays: 0,
    balanceLegs: false,
    entryOrder: createOrderSettings(),
    exitOrder: createOrderSettings()
  };
}

export function createRebalanceTarget(instrument = ""): StrategyRebalanceTarget {
  return { instrument, weight: "" };
}

export function createRebalance(): StrategyRebalance {
  return { name: "", when: "true", everyDays: 0, targets: [], tolerance: 0.01, order: createOrderSettings() };
}

export function createHalt(): StrategyHalt {
  return { reason: "", when: "", resumeAfterDays: 0, closeOpenTrades: false };
}

/** Aliases the instrument pickers offer: declared, non-blank, first occurrence only. */
export function declaredAliases(definition: StrategyDefinition): string[] {
  const seen = new Set<string>();
  for (const instrument of definition.instruments) {
    const alias = instrument.alias.trim();
    if (alias) seen.add(alias);
  }
  return [...seen];
}

// --- Paths ---

export type DefinitionPathToken = string | number;

/** `rules[0].exits[1].when` -> `["rules", 0, "exits", 1, "when"]`. */
export function parseDefinitionPath(path: string): DefinitionPathToken[] {
  const tokens: DefinitionPathToken[] = [];
  const pattern = /\[(\d+)\]|\.?([^.[\]]+)/g;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(path)) !== null) {
    tokens.push(match[1] !== undefined ? Number(match[1]) : match[2]);
  }
  return tokens;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function readTokens(root: unknown, tokens: readonly DefinitionPathToken[]): unknown {
  let current: unknown = root;
  for (const token of tokens) {
    if (typeof token === "number") {
      if (!Array.isArray(current)) return undefined;
      current = current[token];
    } else {
      if (!isRecord(current)) return undefined;
      current = current[token];
    }
  }
  return current;
}

function writeTokens(root: unknown, tokens: readonly DefinitionPathToken[], value: unknown): unknown {
  if (tokens.length === 0) return value;
  const [head, ...rest] = tokens;
  if (typeof head === "number") {
    if (!Array.isArray(root) || head < 0 || head >= root.length) return root;
    const next = [...root];
    next[head] = writeTokens(root[head], rest, value);
    return next;
  }
  if (!isRecord(root)) return root;
  return { ...root, [head]: writeTokens(root[head], rest, value) };
}

export function getDefinitionValue(definition: StrategyDefinition, path: string): unknown {
  return readTokens(definition, parseDefinitionPath(path));
}

/** Returns a new definition with the value at `path` replaced; a path that does not exist is a no-op. */
export function setDefinitionValue(definition: StrategyDefinition, path: string, value: unknown): StrategyDefinition {
  return writeTokens(definition, parseDefinitionPath(path), value) as StrategyDefinition;
}

function readList(definition: StrategyDefinition, listPath: string): unknown[] | null {
  const list = getDefinitionValue(definition, listPath);
  return Array.isArray(list) ? list : null;
}

export function appendDefinitionItem(definition: StrategyDefinition, listPath: string, item: unknown): StrategyDefinition {
  const list = readList(definition, listPath);
  return list ? setDefinitionValue(definition, listPath, [...list, item]) : definition;
}

export function removeDefinitionItem(definition: StrategyDefinition, listPath: string, index: number): StrategyDefinition {
  const list = readList(definition, listPath);
  if (!list || index < 0 || index >= list.length) return definition;
  return setDefinitionValue(definition, listPath, list.filter((_, position) => position !== index));
}

/** Moves an item up (`-1`) or down (`+1`); out-of-range moves return the same definition. */
export function moveDefinitionItem(definition: StrategyDefinition, listPath: string, index: number, delta: -1 | 1): StrategyDefinition {
  const list = readList(definition, listPath);
  const target = index + delta;
  if (!list || index < 0 || index >= list.length || target < 0 || target >= list.length) return definition;
  const next = [...list];
  [next[index], next[target]] = [next[target], next[index]];
  return setDefinitionValue(definition, listPath, next);
}

// --- Name/value maps (parameters, instrument constants) ---

function readMap(definition: StrategyDefinition, mapPath: string): Record<string, number> | null {
  const map = getDefinitionValue(definition, mapPath);
  return isRecord(map) ? (map as Record<string, number>) : null;
}

/** Adds an entry under the first unused `prefix1`, `prefix2`, ... name. */
export function addMapEntry(definition: StrategyDefinition, mapPath: string, prefix: string): StrategyDefinition {
  const map = readMap(definition, mapPath);
  if (!map) return definition;
  let counter = 1;
  while (`${prefix}${counter}` in map) counter += 1;
  return setDefinitionValue(definition, mapPath, { ...map, [`${prefix}${counter}`]: 0 });
}

export function setMapEntryValue(definition: StrategyDefinition, mapPath: string, key: string, value: number): StrategyDefinition {
  const map = readMap(definition, mapPath);
  if (!map || !(key in map)) return definition;
  return setDefinitionValue(definition, mapPath, { ...map, [key]: value });
}

export type MapRenameResult =
  | { ok: true; definition: StrategyDefinition }
  | { ok: false; reason: "blank" | "duplicate" | "missing" };

/** Renames an entry in place, keeping its position; refuses a blank or already-used name. */
export function renameMapEntry(definition: StrategyDefinition, mapPath: string, key: string, nextKey: string): MapRenameResult {
  const map = readMap(definition, mapPath);
  if (!map || !(key in map)) return { ok: false, reason: "missing" };
  const trimmed = nextKey.trim();
  if (!trimmed) return { ok: false, reason: "blank" };
  if (trimmed === key) return { ok: true, definition };
  if (trimmed in map) return { ok: false, reason: "duplicate" };
  const renamed = Object.fromEntries(Object.entries(map).map(([name, value]) => [name === key ? trimmed : name, value]));
  return { ok: true, definition: setDefinitionValue(definition, mapPath, renamed) };
}

export function removeMapEntry(definition: StrategyDefinition, mapPath: string, key: string): StrategyDefinition {
  const map = readMap(definition, mapPath);
  if (!map || !(key in map)) return definition;
  return setDefinitionValue(definition, mapPath, Object.fromEntries(Object.entries(map).filter(([name]) => name !== key)));
}

// --- Normalising untrusted definitions (JSON view, file import, server payloads) ---

export type DefinitionParseResult =
  | { ok: true; definition: StrategyDefinition; ignored: string[] }
  | { ok: false; errors: string[] };

export class DefinitionReader {
  readonly errors: string[] = [];
  readonly ignored: string[] = [];

  object(value: unknown, path: string, known: readonly string[]): Record<string, unknown> | null {
    if (value === undefined || value === null) return {};
    if (!isRecord(value)) {
      this.errors.push(`${path || "The definition"} must be an object.`);
      return null;
    }
    for (const key of Object.keys(value)) {
      if (!known.includes(key)) this.ignored.push(path ? `${path}.${key}` : key);
    }
    return value;
  }

  text(source: Record<string, unknown>, key: string, path: string, fallback: string): string {
    const value = source[key];
    if (value === undefined || value === null) return fallback;
    if (typeof value === "string") return value;
    this.errors.push(`${join(path, key)} must be text.`);
    return fallback;
  }

  number(source: Record<string, unknown>, key: string, path: string, fallback: number): number {
    const value = source[key];
    if (value === undefined || value === null) return fallback;
    if (typeof value === "number" && Number.isFinite(value)) return value;
    this.errors.push(`${join(path, key)} must be a number.`);
    return fallback;
  }

  flag(source: Record<string, unknown>, key: string, path: string, fallback: boolean): boolean {
    const value = source[key];
    if (value === undefined || value === null) return fallback;
    if (typeof value === "boolean") return value;
    this.errors.push(`${join(path, key)} must be true or false.`);
    return fallback;
  }

  choice<T extends string>(source: Record<string, unknown>, key: string, path: string, allowed: readonly T[], fallback: T): T {
    const value = source[key];
    if (value === undefined || value === null) return fallback;
    if (typeof value === "string" && (allowed as readonly string[]).includes(value)) return value as T;
    this.errors.push(`${join(path, key)} must be one of ${allowed.join(", ")}.`);
    return fallback;
  }

  list<T>(source: Record<string, unknown>, key: string, path: string, read: (item: unknown, itemPath: string) => T): T[] {
    const value = source[key];
    if (value === undefined || value === null) return [];
    if (!Array.isArray(value)) {
      this.errors.push(`${join(path, key)} must be a list.`);
      return [];
    }
    return value.map((item, index) => read(item, `${join(path, key)}[${index}]`));
  }

  numberMap(source: Record<string, unknown>, key: string, path: string): Record<string, number> {
    const value = source[key];
    if (value === undefined || value === null) return {};
    if (!isRecord(value)) {
      this.errors.push(`${join(path, key)} must be an object of numbers.`);
      return {};
    }
    const result: Record<string, number> = {};
    for (const [name, entry] of Object.entries(value)) {
      if (typeof entry === "number" && Number.isFinite(entry)) result[name] = entry;
      else this.errors.push(`${join(path, key)}.${name} must be a number.`);
    }
    return result;
  }

  order(source: Record<string, unknown>, key: string, path: string): StrategyOrderSettings {
    const order = this.object(source[key], join(path, key), ["type", "limitOffsetBps"]) ?? {};
    return {
      type: this.choice(order, "type", join(path, key), ORDER_TYPES, "Market"),
      limitOffsetBps: this.number(order, "limitOffsetBps", join(path, key), 0)
    };
  }
}

function join(path: string, key: string): string {
  return path ? `${path}.${key}` : key;
}

/**
 * The definition's expression semantics version, read as the server reads it: trimmed and
 * case-insensitive, with an absent or blank version meaning builder-v1. The canonical spelling is
 * kept, so the badge and a re-save show "aligned-v2" whatever the document spelt.
 */
function readExpressionSemantics(reader: DefinitionReader, root: Record<string, unknown>): StrategyExpressionSemantics {
  const value = root.expressionSemantics;
  if (value === undefined || value === null) return LEGACY_SEMANTICS;
  if (typeof value === "string") {
    const normalized = value.trim().toLowerCase();
    if (normalized === "") return LEGACY_SEMANTICS;
    const known = EXPRESSION_SEMANTICS.find((semantics) => semantics === normalized);
    if (known) return known;
  }
  reader.errors.push(`expressionSemantics must be one of ${EXPRESSION_SEMANTICS.join(", ")}.`);
  return LEGACY_SEMANTICS;
}

const DEFINITION_KEYS = [
  "name", "description", "version", "instruments", "parameters", "series", "baseAllocations",
  "rules", "rebalances", "halts", "data", "maxOpenTrades", "allowShort", "expressionSemantics", ...COMPOSITION_KEYS
];

/**
 * Reads any value as a definition: omitted properties take the server's defaults, properties
 * the server would reject are dropped (and reported in `ignored`), and wrong-typed values are
 * errors. The result holds exactly the properties the service accepts.
 */
export function normalizeDefinition(value: unknown): DefinitionParseResult {
  const reader = new DefinitionReader();
  if (!isRecord(value)) return { ok: false, errors: ["The definition must be a JSON object."] };
  // A saved definition or an example wraps the definition; accept either form on import.
  const source = isRecord(value.definition) && !("name" in value) ? value.definition : value;
  const root = reader.object(source, "", DEFINITION_KEYS) ?? {};
  const data = reader.object(root.data, "data", ["maxStaleDays", "resetWindowsOnGap", "requireFreshPrices"]) ?? {};

  const definition: StrategyDefinition = {
    name: reader.text(root, "name", "", ""),
    description: reader.text(root, "description", "", ""),
    version: reader.text(root, "version", "", "1"),
    instruments: reader.list(root, "instruments", "", (item, path) => {
      const instrument = reader.object(item, path, ["alias", "symbol", "constants"]) ?? {};
      return {
        alias: reader.text(instrument, "alias", path, ""),
        symbol: reader.text(instrument, "symbol", path, ""),
        constants: reader.numberMap(instrument, "constants", path)
      };
    }),
    parameters: reader.numberMap(root, "parameters", ""),
    series: reader.list(root, "series", "", (item, path) => {
      const series = reader.object(item, path, ["name", "expression", "economicInput", "forEach"]) ?? {};
      const binding = series.economicInput == null ? null
        : reader.object(series.economicInput, path + ".economicInput", ["receiptSha256", "nativeUnits", "maxObservationAgeDays"]);
      const bindingPath = path + ".economicInput";
      return { name: reader.text(series, "name", path, ""), expression: reader.text(series, "expression", path, ""),
        ...(series.forEach == null ? {} : { forEach: reader.text(series, "forEach", path, "") }),
        ...(binding === null ? {} : { economicInput: {
          receiptSha256: reader.text(binding, "receiptSha256", bindingPath, ""),
          nativeUnits: reader.text(binding, "nativeUnits", bindingPath, ""),
          maxObservationAgeDays: reader.number(binding, "maxObservationAgeDays", bindingPath, -1)
        } }) };
    }),
    baseAllocations: reader.list(root, "baseAllocations", "", (item, path) => {
      const allocation = reader.object(item, path, ["instrument", "weight"]) ?? {};
      return { instrument: reader.text(allocation, "instrument", path, ""), weight: reader.number(allocation, "weight", path, 1) };
    }),
    rules: reader.list(root, "rules", "", (item, path) => {
      const rule = reader.object(item, path, [
        "name", "entry", "filters", "notional", "legs", "exits", "entryOrderWorkingDays", "cooldownDays", "balanceLegs", "entryOrder", "exitOrder", ...STAGE_KEYS
      ]) ?? {};
      return {
        name: reader.text(rule, "name", path, ""),
        entry: reader.text(rule, "entry", path, ""),
        filters: reader.list(rule, "filters", path, (entry, entryPath) => {
          const filter = reader.object(entry, entryPath, ["reason", "require"]) ?? {};
          return { reason: reader.text(filter, "reason", entryPath, ""), require: reader.text(filter, "require", entryPath, "") };
        }),
        notional: reader.text(rule, "notional", path, ""),
        legs: reader.list(rule, "legs", path, (entry, entryPath) => {
          const leg = reader.object(entry, entryPath, ["instrument", "side", "weight"]) ?? {};
          return {
            instrument: reader.text(leg, "instrument", entryPath, ""),
            side: reader.choice(leg, "side", entryPath, LEG_SIDES, "Buy"),
            weight: reader.number(leg, "weight", entryPath, 1)
          };
        }),
        exits: reader.list(rule, "exits", path, (entry, entryPath) => {
          const exit = reader.object(entry, entryPath, ["reason", "when"]) ?? {};
          return { reason: reader.text(exit, "reason", entryPath, ""), when: reader.text(exit, "when", entryPath, "") };
        }),
        entryOrderWorkingDays: reader.number(rule, "entryOrderWorkingDays", path, 3),
        cooldownDays: reader.number(rule, "cooldownDays", path, 0),
        balanceLegs: reader.flag(rule, "balanceLegs", path, false),
        ...readStages(reader, rule, path),
        entryOrder: reader.order(rule, "entryOrder", path),
        exitOrder: reader.order(rule, "exitOrder", path)
      };
    }),
    rebalances: reader.list(root, "rebalances", "", (item, path) => {
      const rebalance = reader.object(item, path, ["name", "when", "everyDays", "targets", "tolerance", "order"]) ?? {};
      return {
        name: reader.text(rebalance, "name", path, ""),
        when: reader.text(rebalance, "when", path, "true"),
        everyDays: reader.number(rebalance, "everyDays", path, 0),
        targets: reader.list(rebalance, "targets", path, (entry, entryPath) => {
          const target = reader.object(entry, entryPath, ["instrument", "weight"]) ?? {};
          return { instrument: reader.text(target, "instrument", entryPath, ""), weight: reader.text(target, "weight", entryPath, "") };
        }),
        tolerance: reader.number(rebalance, "tolerance", path, 0.01),
        order: reader.order(rebalance, "order", path)
      };
    }),
    halts: reader.list(root, "halts", "", (item, path) => {
      const halt = reader.object(item, path, ["reason", "when", "resumeAfterDays", "closeOpenTrades"]) ?? {};
      return {
        reason: reader.text(halt, "reason", path, ""),
        when: reader.text(halt, "when", path, ""),
        resumeAfterDays: reader.number(halt, "resumeAfterDays", path, 0),
        closeOpenTrades: reader.flag(halt, "closeOpenTrades", path, false)
      };
    }),
    data: {
      maxStaleDays: reader.number(data, "maxStaleDays", "data", 3),
      resetWindowsOnGap: reader.flag(data, "resetWindowsOnGap", "data", true),
      requireFreshPrices: reader.flag(data, "requireFreshPrices", "data", false)
    },
    maxOpenTrades: reader.number(root, "maxOpenTrades", "", 1),
    allowShort: reader.flag(root, "allowShort", "", false),
    // The engine omits the legacy version from canonical JSON. Preserve that shape
    // across a read and re-save. expressionSemanticsOf still evaluates it as builder-v1.
    ...(root.expressionSemantics == null ? {} : { expressionSemantics: readExpressionSemantics(reader, root) }),
    ...readComposition(reader, root)
  };

  return reader.errors.length > 0
    ? { ok: false, errors: reader.errors }
    : { ok: true, definition, ignored: reader.ignored };
}

export function parseDefinitionJson(text: string): DefinitionParseResult {
  if (!text.trim()) return { ok: false, errors: ["Enter a definition as JSON."] };
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch (error) {
    return { ok: false, errors: [`This is not valid JSON: ${error instanceof Error ? error.message : "it could not be read"}.`] };
  }
  return normalizeDefinition(parsed);
}

export function serializeDefinition(definition: StrategyDefinition): string {
  return JSON.stringify(definition, null, 2);
}

/** Identity of a definition's content, for dirty tracking and matching a validation to its input. */
export function definitionFingerprint(definition: StrategyDefinition): string {
  return JSON.stringify(definition);
}

/** `baseline` is the fingerprint last loaded or saved; null means the content was never stored. */
export function isDefinitionDirty(definition: StrategyDefinition, baseline: string | null): boolean {
  return baseline === null || definitionFingerprint(definition) !== baseline;
}

/** True when two definitions say the same thing, whichever order their properties were written in. */
export function sameDefinition(left: StrategyDefinition, right: StrategyDefinition): boolean {
  const canonical = (definition: StrategyDefinition) => {
    const parsed = normalizeDefinition(definition);
    return parsed.ok ? definitionFingerprint(parsed.definition) : null;
  };
  const leftKey = canonical(left);
  return leftKey !== null && leftKey === canonical(right);
}

// --- Diagnostics ---

type SchemaNode =
  | { kind: "leaf" }
  | { kind: "map" }
  | { kind: "list"; item: SchemaNode }
  | { kind: "object"; props: Record<string, SchemaNode> };

const LEAF: SchemaNode = { kind: "leaf" };
const MAP: SchemaNode = { kind: "map" };
const list = (item: SchemaNode): SchemaNode => ({ kind: "list", item });
const object = (props: Record<string, SchemaNode>): SchemaNode => ({ kind: "object", props });
const ORDER = object({ type: LEAF, limitOffsetBps: LEAF });

const DEFINITION_SCHEMA = object({
  name: LEAF,
  description: LEAF,
  version: LEAF,
  maxOpenTrades: LEAF,
  allowShort: LEAF,
  expressionSemantics: LEAF,
  strictUnits: LEAF,
  groups: list(object({ name: LEAF, members: list(object({ instrument: LEAF, from: LEAF, to: LEAF })) })),
  components: list(object({ name: LEAF, description: LEAF, parameters: LEAF, expression: LEAF })),
  selections: list(object({ order: ORDER, ...Object.fromEntries([
    "name", "group", "when", "everyDays", "eligible", "score", "prefer", "count", "keepWithin", "shortCount", "weightBy",
    "exposure", "shortExposure", "maxWeight", "unfilled", "minimumMembers", "tolerance"
  ].map((key) => [key, LEAF])) })),
  parameterSpecifications: MAP,
  parameterConstraints: list(object({ reason: LEAF, require: LEAF })),
  data: object({ maxStaleDays: LEAF, resetWindowsOnGap: LEAF, requireFreshPrices: LEAF }),
  instruments: list(object({ alias: LEAF, symbol: LEAF, constants: MAP })),
  parameters: MAP,
  series: list(object({ name: LEAF, expression: LEAF, forEach: LEAF,
    economicInput: object({ receiptSha256: LEAF, nativeUnits: LEAF, maxObservationAgeDays: LEAF }) })),
  baseAllocations: list(object({ instrument: LEAF, weight: LEAF })),
  rules: list(object({
    name: LEAF,
    entry: LEAF,
    notional: LEAF,
    entryOrderWorkingDays: LEAF,
    cooldownDays: LEAF,
    balanceLegs: LEAF,
    entryOrder: ORDER,
    exitOrder: ORDER,
    filters: list(object({ reason: LEAF, require: LEAF })),
    legs: list(object({ instrument: LEAF, side: LEAF, weight: LEAF })),
    exits: list(object({ reason: LEAF, when: LEAF })),
    scaleIns: list(object({ reason: LEAF, when: LEAF, notional: LEAF })),
    scaleOuts: list(object({ reason: LEAF, when: LEAF, fraction: LEAF }))
  })),
  rebalances: list(object({
    name: LEAF,
    when: LEAF,
    everyDays: LEAF,
    tolerance: LEAF,
    order: ORDER,
    targets: list(object({ instrument: LEAF, weight: LEAF }))
  })),
  halts: list(object({ reason: LEAF, when: LEAF, resumeAfterDays: LEAF, closeOpenTrades: LEAF }))
});

/**
 * The editor location that shows a diagnostic: the field its path addresses, or the nearest
 * enclosing row or list that exists in this definition (a finding about `rules[4].name` when
 * there is one rule lands on the rule list). Null means nothing in the editor matches, so the
 * finding belongs in the summary.
 */
export function resolveDiagnosticTarget(definition: StrategyDefinition, path: string): string | null {
  let rest = path.trim();
  let node: SchemaNode = DEFINITION_SCHEMA;
  let value: unknown = definition;
  let resolved = "";

  while (rest && node.kind !== "leaf") {
    if (node.kind === "object") {
      const match = /^\.?([A-Za-z_][A-Za-z0-9_]*)/.exec(rest);
      const child: SchemaNode | undefined = match ? node.props[match[1]] : undefined;
      if (!match || !child || !isRecord(value)) break;
      resolved = resolved ? `${resolved}.${match[1]}` : match[1];
      value = value[match[1]];
      node = child;
      rest = rest.slice(match[0].length);
    } else if (node.kind === "list") {
      const match = /^\[(\d+)\]/.exec(rest);
      const index = match ? Number(match[1]) : -1;
      if (!match || !Array.isArray(value) || index >= value.length) break;
      resolved = `${resolved}[${index}]`;
      value = value[index];
      node = node.item;
      rest = rest.slice(match[0].length);
    } else {
      // A map key is everything after the dot, so names containing dots still resolve.
      const key = rest.startsWith(".") ? rest.slice(1) : "";
      if (!key || !isRecord(value) || !(key in value)) break;
      resolved = `${resolved}.${key}`;
      node = LEAF;
      rest = "";
    }
  }

  return resolved || null;
}

export interface GroupedDiagnostics {
  /** Findings keyed by the editor location that shows them. */
  byPath: Record<string, StrategyDefinitionDiagnostic[]>;
  /** Findings no editor location shows (whole-definition findings, unknown paths). */
  unmapped: StrategyDefinitionDiagnostic[];
}

export function groupDiagnostics(definition: StrategyDefinition, diagnostics: readonly StrategyDefinitionDiagnostic[]): GroupedDiagnostics {
  const byPath: Record<string, StrategyDefinitionDiagnostic[]> = {};
  const unmapped: StrategyDefinitionDiagnostic[] = [];
  for (const diagnostic of diagnostics) {
    const target = resolveDiagnosticTarget(definition, diagnostic.path ?? "");
    if (target === null) unmapped.push(diagnostic);
    else (byPath[target] ??= []).push(diagnostic);
  }
  return { byPath, unmapped };
}

export type BuilderSectionId =
  | "basics" | "instruments" | "groups" | "parameters" | "components" | "series" | "baseAllocations" | "rules" | "rebalances" | "selections" | "halts";

export const BUILDER_SECTIONS: ReadonlyArray<{ id: BuilderSectionId; title: string }> = [
  { id: "basics", title: "Basics" },
  { id: "instruments", title: "Instruments" },
  { id: "groups", title: "Groups" },
  { id: "parameters", title: "Parameters" },
  { id: "components", title: "Components" },
  { id: "series", title: "Series" },
  { id: "baseAllocations", title: "Base allocations" },
  { id: "rules", title: "Trade rules" },
  { id: "rebalances", title: "Rebalances" },
  { id: "selections", title: "Selections" },
  { id: "halts", title: "Halts" }
];

export function sectionForPath(path: string): BuilderSectionId {
  const root = parseDefinitionPath(path)[0];
  if (root === "parameterSpecifications" || root === "parameterConstraints") return "parameters";
  const section = BUILDER_SECTIONS.find((candidate) => candidate.id === root);
  return section ? section.id : "basics";
}

export interface SectionDiagnosticCount {
  errors: number;
  warnings: number;
}

export function countDiagnosticsBySection(grouped: GroupedDiagnostics): Record<BuilderSectionId, SectionDiagnosticCount> {
  const counts = Object.fromEntries(BUILDER_SECTIONS.map((section) => [section.id, { errors: 0, warnings: 0 }])) as
    Record<BuilderSectionId, SectionDiagnosticCount>;
  for (const [path, diagnostics] of Object.entries(grouped.byPath)) {
    const count = counts[sectionForPath(path)];
    for (const diagnostic of diagnostics) {
      if (diagnostic.severity === "Error") count.errors += 1;
      else count.warnings += 1;
    }
  }
  return counts;
}

export interface ValidationSummary {
  errors: number;
  warnings: number;
  /** True only when the result is for the definition as it is now and has no errors. */
  runnable: boolean;
  /** The definition changed since the shown result; a fresh check is on its way. */
  checking: boolean;
  /** Severity for `StatusBadge`. */
  status: "ready" | "review" | "blocked" | "info";
  label: string;
  detail: string;
}

/**
 * `current` is false while the definition has changed since `validation` was produced. The last
 * result stays on screen meanwhile (so findings do not flicker with every keystroke) but never
 * counts as runnable. `failure` is why the check of the current definition could not be made.
 */
export function summarizeValidation(
  validation: StrategyBuilderValidation | null,
  current: boolean,
  failure: string | null = null
): ValidationSummary {
  const errors = validation?.diagnostics.filter((diagnostic) => diagnostic.severity === "Error").length ?? 0;
  const warnings = validation?.diagnostics.filter((diagnostic) => diagnostic.severity !== "Error").length ?? 0;
  if (failure) {
    return { errors, warnings, runnable: false, checking: false, status: "blocked", label: "Not checked", detail: failure };
  }
  if (!validation) {
    return { errors: 0, warnings: 0, runnable: false, checking: true, status: "info", label: "Checking", detail: "Checking the definition." };
  }
  const counts = `${pluralizeCount(errors, "error")}, ${pluralizeCount(warnings, "warning")}.`;
  if (!validation.isRunnable) {
    return { errors, warnings, runnable: false, checking: !current, status: "blocked", label: "Not runnable", detail: `${counts} Fix the errors to run a backtest.` };
  }
  return { errors, warnings, runnable: current, checking: !current, status: warnings > 0 ? "review" : "ready", label: "Runnable", detail: counts };
}

/** DOM id of the control (or list, or row) that edits `path`; stable so labels and focus can target it. */
export function fieldDomId(path: string): string {
  return `sb-${path.replace(/[^A-Za-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "") || "definition"}`;
}

// --- Vocabulary ---

export type VocabularyKind = "function" | "field" | "reference" | "variable" | "operator";

export interface VocabularyEntry {
  id: string;
  kind: VocabularyKind;
  name: string;
  signature: string;
  description: string;
  seriesOnly: boolean;
}

export interface VocabularyGroup {
  id: string;
  title: string;
  /** A caveat that applies to every entry in the group. */
  note?: string;
  entries: VocabularyEntry[];
}

export const REFERENCE_DATA_NOTE =
  "Read from the Security Master. Each exists only for an instrument that has it on record; a constant typed on the instrument with the same name overrides it.";

/** Functions grouped by category (in catalog order), then fields, variables and operators; filtered by `query`. */
export function buildVocabularyGroups(catalog: StrategyBuilderCatalog | null, query: string): VocabularyGroup[] {
  if (!catalog) return [];
  const needle = query.trim().toLowerCase();
  const matches = (...parts: string[]) => !needle || parts.some((part) => part.toLowerCase().includes(needle));
  const groups: VocabularyGroup[] = [];

  const byCategory = new Map<string, VocabularyEntry[]>();
  for (const fn of catalog.functions ?? []) {
    const category = fn.category?.trim() || "Other";
    if (!byCategory.has(category)) byCategory.set(category, []);
    if (matches(fn.name, fn.signature, fn.description, category)) {
      byCategory.get(category)?.push({
        id: `function:${fn.name}`, kind: "function", name: fn.name, signature: fn.signature || `${fn.name}()`,
        description: fn.description, seriesOnly: fn.seriesOnly === true
      });
    }
  }
  for (const [category, entries] of byCategory) {
    groups.push({ id: `functions:${category}`, title: `${category} functions`, entries });
  }

  const terms: Array<[VocabularyKind, string, StrategyBuilderCatalog["fields"], (name: string) => string, string?]> = [
    ["field", "Fields", catalog.fields ?? [], (name) => `Alias.${name}`],
    ["reference", "Reference data", catalog.referenceFields ?? [], (name) => `Alias.${name}`, REFERENCE_DATA_NOTE],
    ["variable", "Variables", catalog.variables ?? [], (name) => name],
    ["operator", "Operators", catalog.operators ?? [], (name) => name]
  ];
  for (const [kind, title, items, signature, note] of terms) {
    groups.push({
      id: `${kind}s`,
      title,
      ...(note ? { note } : {}),
      entries: items
        .filter((item) => matches(item.name, item.description, title))
        .map((item) => ({ id: `${kind}:${item.name}`, kind, name: item.name, signature: signature(item.name),
          description: item.unit ? `${item.description} Unit: ${item.unit}.` : item.description, seriesOnly: false }))
    });
  }

  return groups.filter((group) => group.entries.length > 0);
}

export interface TextInsertion {
  text: string;
  /** Caret position after the inserted text. */
  caret: number;
}

export function insertAtCursor(text: string, start: number, end: number, insert: string): TextInsertion {
  const from = Math.max(0, Math.min(start, text.length));
  const to = Math.max(from, Math.min(end, text.length));
  return { text: text.slice(0, from) + insert + text.slice(to), caret: from + insert.length };
}

/**
 * What clicking a vocabulary entry writes. A function opens its argument list; a field follows
 * the alias already typed before the cursor (`A` -> `A.close`), or the first declared alias when
 * there is none; an operator is spaced from its operands.
 */
export function vocabularyInsertText(entry: Pick<VocabularyEntry, "kind" | "name">, before: string, aliases: readonly string[]): string {
  switch (entry.kind) {
    case "function":
      return `${entry.name}(`;
    case "field":
    case "reference": {
      if (/[A-Za-z0-9_]$/.test(before)) return `.${entry.name}`;
      if (before.endsWith(".")) return entry.name;
      return aliases.length > 0 ? `${aliases[0]}.${entry.name}` : `.${entry.name}`;
    }
    case "operator": {
      const lead = before.length === 0 || /\s$/.test(before) ? "" : " ";
      return `${lead}${entry.name} `;
    }
    default:
      return entry.name;
  }
}

// --- Saved definitions ---

const DEFINITION_ID_PATTERN = /^[a-z0-9-]{1,64}$/;

export function isValidDefinitionId(id: string): boolean {
  return DEFINITION_ID_PATTERN.test(id);
}

/** A storage identifier suggested from a name: lower-case letters, digits and hyphens, at most 64. */
export function deriveDefinitionId(name: string): string {
  return name
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 64)
    .replace(/-+$/g, "");
}

export interface SavedIdentity {
  definitionId: string;
  revision: string;
}

/**
 * `identity` set: overwrite that definition, from that revision. `newId` set: create under that
 * identifier. Neither: create under an identifier the service derives from the name. A create
 * never carries `expectedRevision`, so it cannot overwrite an existing definition.
 */
export function buildSaveRequest(definition: StrategyDefinition, target: { identity?: SavedIdentity | null; newId?: string | null }): StrategyBuilderSaveRequest {
  if (target.newId) return { definition, definitionId: target.newId };
  if (target.identity) return { definition, definitionId: target.identity.definitionId, expectedRevision: target.identity.revision };
  return { definition };
}

// --- Backtest request ---

export interface CashEventDraft {
  symbol: string;
  date: string;
  cashPerShare: string;
}

export interface BacktestForm {
  from: string;
  to: string;
  initialCash: string;
  maxParticipationRate: string;
  slippageBasisPoints: string;
  commissionPerShare: string;
  commissionMinimum: string;
  cashEvents: CashEventDraft[];
  corporateActions: StrategyBuilderCorporateActionSource;
  requireSecurityMaster: boolean;
  /** Fall back to an instrument's imported dividend history; on by default, as on the server. */
  useStoredDividends: boolean;
  /** Name of the series to split trades by; blank for none. */
  regimeSeries: string;
  /** Sealed research working set the run must read; blank reads the live data root. */
  workingSetId: string;
  /** Symbol to measure the run against (SPY, for example); blank measures no benchmark. */
  benchmarkSymbol: string;
  /** Instant (ISO, UTC) after which received data is ignored; blank reads everything stored. */
  dataReceivedThrough: string;
}

export const CORPORATE_ACTION_OPTIONS: ReadonlyArray<{ value: StrategyBuilderCorporateActionSource; label: string; hint: string }> = [
  {
    value: "SecurityMaster",
    label: "Security Master",
    hint: "Unadjusted prices, with the confirmed dividends and splits on record applied. Cash events below are added on top. A definition with rules or series is refused across a split; use adjusted prices for that window."
  },
  {
    value: "CashEventsOnly",
    label: "Cash events only",
    hint: "Unadjusted prices, with only the cash events entered below. Nothing is taken from the Security Master."
  },
  {
    value: "AdjustedPrices",
    label: "Adjusted prices",
    hint: "Back-adjusted prices. No cash is credited, so cash events cannot be used."
  }
];

/** Whether the chosen source accepts cash events; the service refuses them with adjusted prices. */
export function cashEventsAllowed(source: StrategyBuilderCorporateActionSource): boolean {
  return source !== "AdjustedPrices";
}

export function cashEventsDescription(source: StrategyBuilderCorporateActionSource): string {
  switch (source) {
    case "SecurityMaster":
      return "Optional additions on top of the dividends and splits the Security Master supplies. Do not repeat a dividend that is already on record.";
    case "CashEventsOnly":
      return "The only cash credited in this run: dividends or other cash paid per share held.";
    default:
      return "Not used with adjusted prices: the price history already reflects distributions, so crediting cash would count them twice. Rows entered here are kept but not sent.";
  }
}

/** Starts from the service's defaults so the operator sees the assumptions the run will use. */
export function createBacktestForm(): BacktestForm {
  return {
    from: "",
    to: "",
    initialCash: "100000",
    maxParticipationRate: "0.10",
    slippageBasisPoints: "5",
    commissionPerShare: "0.005",
    commissionMinimum: "1",
    cashEvents: [],
    corporateActions: "SecurityMaster",
    requireSecurityMaster: false,
    useStoredDividends: true,
    regimeSeries: "",
    workingSetId: "",
    benchmarkSymbol: "",
    dataReceivedThrough: ""
  };
}

/**
 * The settings a study, scan, discovery check or evidence record runs on: the backtest's, without
 * the benchmark. None of them reports a benchmark figure (the service removes the field from them
 * too), so sending it would only read the benchmark's bars again on every run, and changing it
 * alone leaves their results current.
 */
export function studyBacktestForm(form: BacktestForm): BacktestForm {
  return { ...form, benchmarkSymbol: "" };
}

export type BacktestRequestResult =
  | { ok: true; request: StrategyBuilderBacktestRequest }
  | { ok: false; errors: Record<string, string> };

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;
/** Mirrors the service's benchmark check: a stored-history symbol. */
const BENCHMARK_SYMBOL = /^[A-Z][A-Z0-9.-]{0,31}$/;

export function isRealDate(value: string): boolean {
  if (!ISO_DATE.test(value)) return false;
  const date = new Date(`${value}T00:00:00Z`);
  return !Number.isNaN(date.getTime()) && date.toISOString().slice(0, 10) === value;
}

/** A finite number from operator text, or null. Blank is not zero. */
export function parseNumberText(text: string): number | null {
  const trimmed = text.trim();
  if (!trimmed) return null;
  const value = Number(trimmed);
  return Number.isFinite(value) ? value : null;
}

/** Builds the request, or reports what is wrong keyed by form field (`from`, `cashEvents[1].date`, ...). */
export function buildBacktestRequest(definition: StrategyDefinition, form: BacktestForm): BacktestRequestResult {
  const errors: Record<string, string> = {};
  const from = form.from.trim();
  const to = form.to.trim();
  if (!isRealDate(from)) errors.from = "Choose the first day.";
  if (!isRealDate(to)) errors.to = "Choose the last day.";
  if (!errors.from && !errors.to && from > to) errors.to = "The last day must be on or after the first day.";

  const numeric = (field: keyof BacktestForm & string, label: string, check: (value: number) => string | null): number => {
    const value = parseNumberText(form[field] as string);
    if (value === null) {
      errors[field] = `Enter ${label} as a number.`;
      return 0;
    }
    const problem = check(value);
    if (problem) errors[field] = problem;
    return value;
  };
  const nonNegative = (label: string) => (value: number) => (value < 0 ? `${label} cannot be negative.` : null);

  const initialCash = numeric("initialCash", "the initial cash", (value) => (value <= 0 ? "Initial cash must be greater than zero." : null));
  const maxParticipationRate = numeric("maxParticipationRate", "the participation rate",
    (value) => (value < 0 || value > 1 ? "Enter a fraction between 0 and 1 (0.10 is 10% of the day's volume)." : null));
  const slippageBasisPoints = numeric("slippageBasisPoints", "slippage", nonNegative("Slippage"));
  const commissionPerShare = numeric("commissionPerShare", "the commission per share", nonNegative("Commission per share"));
  const commissionMinimum = numeric("commissionMinimum", "the minimum commission", nonNegative("Minimum commission"));

  const cashEvents: StrategyBuilderCashEvent[] = [];
  // With adjusted prices the rows are neither checked nor sent; the service would refuse them.
  (cashEventsAllowed(form.corporateActions) ? form.cashEvents : []).forEach((draft, index) => {
    const symbol = draft.symbol.trim();
    const date = draft.date.trim();
    if (!symbol && !date && !draft.cashPerShare.trim()) return;
    const cashPerShare = parseNumberText(draft.cashPerShare);
    if (!symbol) errors[`cashEvents[${index}].symbol`] = "Enter the symbol.";
    if (!isRealDate(date)) errors[`cashEvents[${index}].date`] = "Choose the payment date.";
    if (cashPerShare === null) errors[`cashEvents[${index}].cashPerShare`] = "Enter the cash per share as a number.";
    if (symbol && isRealDate(date) && cashPerShare !== null) cashEvents.push({ symbol, date, cashPerShare });
  });

  // The service refuses a name that is not one of the definition's series, so a series renamed or
  // removed after it was chosen is caught here.
  const regimeSeries = form.regimeSeries.trim();
  if (regimeSeries && !definition.series.some((series) => series.name === regimeSeries)) {
    errors.regimeSeries = `"${regimeSeries}" is no longer a series of the definition. Choose another, or none.`;
  }

  // The host re-checks the id, the symbols, the dates and every sealed file; this only rejects a malformed id.
  const workingSetId = (form.workingSetId ?? "").trim();
  if (workingSetId && !/^ws-[0-9a-f]{32}$/.test(workingSetId)) {
    errors.workingSetId = "Choose a working set from the list, or the live data root.";
  }

  // The same shape the service accepts; it re-checks the symbol and reports a benchmark it cannot read.
  const benchmarkSymbol = (form.benchmarkSymbol ?? "").trim().toUpperCase();
  if (benchmarkSymbol && (!BENCHMARK_SYMBOL.test(benchmarkSymbol) || benchmarkSymbol.includes(".."))) {
    errors.benchmarkSymbol = "Enter a symbol of letters, digits, '.' or '-', starting with a letter (at most 32).";
  }
  const dataReceivedThroughUtc = (form.dataReceivedThrough ?? "").trim();
  if (dataReceivedThroughUtc && Number.isNaN(Date.parse(dataReceivedThroughUtc))) {
    errors.dataReceivedThrough = "Enter a date and time, or leave it blank.";
  }

  if (Object.keys(errors).length > 0) return { ok: false, errors };
  return {
    ok: true,
    request: {
      definition,
      from,
      to,
      initialCash,
      maxParticipationRate,
      slippageBasisPoints,
      commissionPerShare,
      commissionMinimum,
      corporateActions: form.corporateActions,
      useStoredDividends: form.useStoredDividends,
      ...(form.requireSecurityMaster ? { requireSecurityMaster: true } : {}),
      ...(cashEvents.length > 0 ? { cashEvents } : {}),
      ...(regimeSeries ? { regimeSeries } : {}),
      ...(workingSetId ? { workingSetId } : {}),
      ...(benchmarkSymbol ? { benchmarkSymbol } : {}),
      ...(dataReceivedThroughUtc ? { dataReceivedThroughUtc } : {})
    }
  };
}

// --- Backtest results ---

export interface BacktestTile {
  id: string;
  label: string;
  value: string;
  tone: "neutral" | "success" | "danger";
}

// The response carries no currency, so amounts are grouped decimals without a symbol.
function amountText(value: number | null | undefined): string {
  return formatDecimal(value, 2);
}

function ratioText(value: number | null | undefined, signed: boolean): string {
  // Engine returns and drawdown are fractions (0.15 = 15%), whatever the field name says.
  return formatRatioAsPercent(value, { signed, minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function signTone(value: number): BacktestTile["tone"] {
  return value > 0 ? "success" : value < 0 ? "danger" : "neutral";
}

export function buildBacktestTiles(summary: StrategyBuilderBacktestSummary): BacktestTile[] {
  return [
    { id: "final-equity", label: "Final equity", value: amountText(summary.finalEquity), tone: "neutral" },
    { id: "net-pnl", label: "Net P&L", value: formatDecimal(summary.netPnl, 2, { signed: true }), tone: signTone(summary.netPnl) },
    { id: "total-return", label: "Total return", value: ratioText(summary.totalReturn, true), tone: signTone(summary.totalReturn) },
    { id: "annualized-return", label: "Annualized return", value: ratioText(summary.annualizedReturn, true), tone: signTone(summary.annualizedReturn) },
    { id: "sharpe", label: "Sharpe ratio", value: formatDecimal(summary.sharpeRatio, 2), tone: "neutral" },
    { id: "max-drawdown", label: "Max drawdown", value: ratioText(Math.abs(summary.maxDrawdownPercent), false), tone: "neutral" },
    { id: "trades", label: "Completed trades", value: formatCount(summary.totalTrades), tone: "neutral" },
    { id: "win-rate", label: "Win rate", value: ratioText(summary.winRate, false), tone: "neutral" },
    { id: "commissions", label: "Commissions", value: amountText(summary.totalCommissions), tone: "neutral" },
    { id: "cash-event-income", label: "Cash event income", value: amountText(summary.cashEventIncome), tone: "neutral" },
    { id: "fills", label: "Fills", value: formatCount(summary.fillCount), tone: "neutral" },
    { id: "trading-days", label: "Trading days", value: formatCount(summary.tradingDays), tone: "neutral" }
  ];
}

const JOURNAL_ACTION_LABELS: Record<StrategyBuilderJournalAction, string> = {
  EstablishBase: "Establish base",
  Blocked: "Entry blocked",
  Enter: "Enter",
  Exit: "Exit",
  Rebalance: "Rebalance",
  Halt: "Halt",
  Resume: "Resume",
  Unavailable: "Gate unavailable",
  Select: "Select",
  ScaleIn: "Add to trade",
  ScaleOut: "Close part"
};

const JOURNAL_ACTION_VARIANTS: Record<StrategyBuilderJournalAction, DecisionRow["variant"]> = {
  EstablishBase: "outline",
  Blocked: "warning",
  Enter: "success",
  Exit: "default",
  Rebalance: "outline",
  Halt: "danger",
  Resume: "success",
  Unavailable: "warning",
  Select: "outline",
  ScaleIn: "success",
  ScaleOut: "default"
};

export interface DecisionRow {
  id: string;
  date: string;
  rule: string | null;
  action: string;
  variant: "default" | "outline" | "success" | "warning" | "danger";
  reason: string | null;
  notional: number | null;
  /** What a selection holds and dropped; null for every other decision. */
  selection: string | null;
  series: Record<string, number | null>;
}

/** One row per decision; the day's series values repeat on each of that day's decisions. */
export function buildDecisionRows(journal: readonly StrategyBuilderJournalDay[] | null | undefined): DecisionRow[] {
  const rows: DecisionRow[] = [];
  for (const [dayIndex, day] of (journal ?? []).entries()) {
    const series = day.series ?? {};
    for (const [eventIndex, event] of (day.events ?? []).entries()) {
      rows.push({
        id: `${day.date}:${dayIndex}:${eventIndex}`,
        date: day.date,
        rule: event.rule ?? null,
        action: JOURNAL_ACTION_LABELS[event.action] ?? String(event.action),
        variant: JOURNAL_ACTION_VARIANTS[event.action] ?? "outline",
        reason: event.reason ?? null,
        notional: event.notional ?? null,
        selection: describeSelection(event.members),
        series
      });
    }
  }
  return rows;
}

/** Series columns for the decisions table: declared order first, then any name only the journal carries. */
export function decisionSeriesNames(seriesNames: readonly string[] | null | undefined, rows: readonly DecisionRow[]): string[] {
  const names = [...(seriesNames ?? [])];
  const seen = new Set(names);
  for (const row of rows) {
    for (const name of Object.keys(row.series)) {
      if (!seen.has(name)) {
        seen.add(name);
        names.push(name);
      }
    }
  }
  return names;
}

export function formatAmount(value: number | null | undefined): string {
  return amountText(value);
}

export function formatSeriesValue(value: number | null | undefined): string {
  return formatNumber(value, { maximumFractionDigits: 4 });
}

export function formatPrice(value: number | null | undefined): string {
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 4 });
}

const MAX_ACCESSIBLE_EQUITY_ROWS = 60;

export interface EquityChartModel {
  points: number[];
  /** Baseline equity aligned to `points`; null when the run has no baseline for every drawn day. */
  baselinePoints: number[] | null;
  labels: string[];
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Null when there are too few points to draw a line. */
export function buildEquityChart(equity: readonly StrategyBuilderEquityPoint[] | null | undefined): EquityChartModel | null {
  const points = (equity ?? []).filter((point) => Number.isFinite(point.equity));
  if (points.length < 2) return null;
  const first = points[0];
  const last = points[points.length - 1];
  let low = first;
  let high = first;
  for (const point of points) {
    if (point.equity < low.equity) low = point;
    if (point.equity > high.equity) high = point;
  }
  // Every point is drawn; the screen-reader table samples long runs so it stays readable.
  const step = Math.max(1, Math.ceil(points.length / MAX_ACCESSIBLE_EQUITY_ROWS));
  const sampled = points.filter((_, index) => index % step === 0 || index === points.length - 1);
  // The two lines share an x axis, so the baseline is drawn only when every drawn day has one.
  const hasBaseline = points.every((point) => isFiniteNumber(point.baselineEquity));
  const baselinePoints = hasBaseline ? points.map((point) => point.baselineEquity as number) : null;
  const description =
    `Equity from ${amountText(first.equity)} on ${first.date} to ${amountText(last.equity)} on ${last.date}; ` +
    `low ${amountText(low.equity)} on ${low.date}, high ${amountText(high.equity)} on ${high.date}.`;
  return {
    points: points.map((point) => point.equity),
    baselinePoints,
    labels: points.map((point) => point.date),
    description: baselinePoints
      ? `${description} ${BASELINE_LABEL} from ${amountText(baselinePoints[0])} to ${amountText(baselinePoints[baselinePoints.length - 1])}.`
      : description,
    accessibleData: {
      caption: step > 1 ? `Backtest equity, every ${step} trading days` : "Backtest equity by day",
      columns: baselinePoints ? ["Date", "Equity", BASELINE_LABEL] : ["Date", "Equity"],
      rows: sampled.map((point) => (baselinePoints
        ? [point.date, amountText(point.equity), amountText(point.baselineEquity)]
        : [point.date, amountText(point.equity)]))
    }
  };
}

// --- Baseline, attribution, trades and data quality ---

/** The baseline is the same definition with its trade rules switched off. */
export const BASELINE_LABEL = "Baseline";
export const BASELINE_EXPLANATION =
  "The baseline is the same strategy without its trade rules: base allocation, rebalances and halts kept, over the same period with the same costs.";

function isFiniteNumber(value: number | null | undefined): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

function signedAmountText(value: number | null | undefined): string {
  return formatDecimal(value, 2, { signed: true });
}

function toneOf(value: number | null | undefined): BacktestTile["tone"] {
  return isFiniteNumber(value) ? signTone(value) : "neutral";
}

export interface BaselineComparisonRow {
  id: string;
  label: string;
  strategy: string;
  baseline: string;
  /** Strategy less baseline, where a difference means something; null otherwise. */
  difference: string | null;
}

/** The strategy's headline figures beside the baseline's. */
export function buildBaselineComparison(
  summary: StrategyBuilderBacktestSummary,
  baseline: StrategyBuilderBacktestSummary | null | undefined
): BaselineComparisonRow[] {
  if (!baseline) return [];
  const diff = (a: number | null | undefined, b: number | null | undefined) => (isFiniteNumber(a) && isFiniteNumber(b) ? a - b : null);
  const amount = (id: string, label: string, pick: (s: StrategyBuilderBacktestSummary) => number, signed = false): BaselineComparisonRow => ({
    id, label,
    strategy: signed ? signedAmountText(pick(summary)) : amountText(pick(summary)),
    baseline: signed ? signedAmountText(pick(baseline)) : amountText(pick(baseline)),
    difference: signedAmountText(diff(pick(summary), pick(baseline)))
  });
  // A difference between two percentages is in percentage points, not percent.
  const points = (value: number | null) => (value === null ? NOT_AVAILABLE : `${formatDecimal(value * 100, 2, { signed: true })} pts`);
  const ratio = (id: string, label: string, pick: (s: StrategyBuilderBacktestSummary) => number, signed: boolean): BaselineComparisonRow => ({
    id, label, strategy: ratioText(pick(summary), signed), baseline: ratioText(pick(baseline), signed),
    difference: points(diff(pick(summary), pick(baseline)))
  });
  return [
    amount("final-equity", "Final equity", (s) => s.finalEquity),
    amount("net-pnl", "Net P&L", (s) => s.netPnl, true),
    ratio("total-return", "Total return", (s) => s.totalReturn, true),
    ratio("annualized-return", "Annualized return", (s) => s.annualizedReturn, true),
    {
      id: "sharpe", label: "Sharpe ratio", strategy: formatDecimal(summary.sharpeRatio, 2), baseline: formatDecimal(baseline.sharpeRatio, 2),
      difference: formatDecimal(diff(summary.sharpeRatio, baseline.sharpeRatio), 2, { signed: true })
    },
    ratio("max-drawdown", "Max drawdown", (s) => Math.abs(s.maxDrawdownPercent), false),
    amount("commissions", "Commissions", (s) => s.totalCommissions),
    amount("cash-event-income", "Cash event income", (s) => s.cashEventIncome),
    { id: "fills", label: "Fills", strategy: formatCount(summary.fillCount), baseline: formatCount(baseline.fillCount), difference: null }
  ];
}

export interface AttributionTile extends BacktestTile {
  /** The baseline's figure for the same measure, where there is one. */
  context?: string;
}

export function buildAttributionTiles(attribution: StrategyBuilderAttribution | null | undefined): AttributionTile[] {
  if (!attribution) return [];
  return [
    { id: "net-pnl", label: "Net P&L", value: signedAmountText(attribution.netPnl), tone: toneOf(attribution.netPnl) },
    { id: "baseline-net-pnl", label: "Baseline net P&L", value: signedAmountText(attribution.baselineNetPnl), tone: toneOf(attribution.baselineNetPnl) },
    { id: "rule-contribution", label: "Rule contribution", value: signedAmountText(attribution.ruleContribution), tone: toneOf(attribution.ruleContribution) },
    { id: "closed-trade-pnl", label: "Closed-trade P&L", value: signedAmountText(attribution.closedTradePnl), tone: toneOf(attribution.closedTradePnl) },
    {
      id: "cash-event-income", label: "Cash event income", value: amountText(attribution.cashEventIncome), tone: "neutral",
      context: `Baseline ${amountText(attribution.baselineCashEventIncome)}`
    },
    {
      id: "commissions", label: "Commissions", value: amountText(attribution.commissions), tone: "neutral",
      context: `Baseline ${amountText(attribution.baselineCommissions)}`
    }
  ];
}

/** Trade returns are fractions of the trade's notional. */
export function formatTradeReturn(value: number | null | undefined): string {
  return ratioText(value, true);
}

export function buildTradeStatisticTiles(statistics: StrategyBuilderTradeStatistics | null | undefined): BacktestTile[] {
  if (!statistics) return [];
  return [
    { id: "closed-trades", label: "Closed trades", value: formatCount(statistics.closedTrades), tone: "neutral" },
    { id: "unfinished-trades", label: "Unfinished trades", value: formatCount(statistics.unfinishedTrades), tone: "neutral" },
    { id: "win-rate", label: "Win rate", value: ratioText(statistics.winRate, false), tone: "neutral" },
    { id: "average-return", label: "Average return", value: formatTradeReturn(statistics.averageReturn), tone: toneOf(statistics.averageReturn) },
    { id: "median-return", label: "Median return", value: formatTradeReturn(statistics.medianReturn), tone: toneOf(statistics.medianReturn) },
    { id: "best-return", label: "Best trade", value: formatTradeReturn(statistics.bestReturn), tone: toneOf(statistics.bestReturn) },
    { id: "worst-return", label: "Worst trade", value: formatTradeReturn(statistics.worstReturn), tone: toneOf(statistics.worstReturn) },
    { id: "average-holding-days", label: "Average holding days", value: formatDecimal(statistics.averageHoldingDays, 1), tone: "neutral" }
  ];
}

export interface ExitReasonRow {
  id: string;
  reason: string;
  trades: number;
  wins: number;
  winRate: number | null;
  relativePnl: number;
  averageReturn: number | null;
}

export function buildExitReasonRows(statistics: StrategyBuilderTradeStatistics | null | undefined): ExitReasonRow[] {
  return (statistics?.byExitReason ?? []).map((entry, index) => ({
    id: `${index}:${entry.reason}`,
    reason: entry.reason || "No reason recorded",
    trades: entry.trades,
    wins: entry.wins,
    winRate: entry.trades > 0 ? entry.wins / entry.trades : null,
    relativePnl: entry.relativePnl,
    averageReturn: entry.averageReturn ?? null
  }));
}

const TRADE_STATUS: Record<StrategyBuilderTradeStatus, { label: string; variant: DecisionRow["variant"] }> = {
  Open: { label: "Open", variant: "warning" },
  Exiting: { label: "Exiting", variant: "warning" },
  Closed: { label: "Closed", variant: "outline" }
};

export interface TradeLegLine {
  id: string;
  /** `alias · symbol`, or just the symbol when they are the same. */
  instrument: string;
  side: string;
  entryQuantity: string;
  exitQuantity: string;
}

export interface TradeRow {
  id: string;
  rule: string;
  status: string;
  statusVariant: DecisionRow["variant"];
  /** False while the trade is open or exiting: its P&L is marked at the latest close, not final. */
  final: boolean;
  entryDate: string;
  exitDate: string | null;
  exitReason: string | null;
  holdingDays: number | null;
  notional: number | null;
  relativePnl: number | null;
  /** Fraction of notional. */
  return: number | null;
  commissions: number | null;
  legs: TradeLegLine[];
}

export function buildTradeRows(trades: readonly StrategyBuilderTrade[] | null | undefined): TradeRow[] {
  return (trades ?? []).map((trade, index) => {
    const status = TRADE_STATUS[trade.status] ?? { label: String(trade.status), variant: "outline" as const };
    const relativePnl = isFiniteNumber(trade.relativePnl) ? trade.relativePnl : null;
    const notional = isFiniteNumber(trade.notional) ? trade.notional : null;
    // The service sends the return; a body without it gets the same definition, P&L over notional.
    const computed = relativePnl !== null && notional !== null && notional > 0 ? relativePnl / notional : null;
    return {
      id: `${index}:${trade.rule}:${trade.entryDate}`,
      rule: trade.rule,
      status: status.label,
      statusVariant: status.variant,
      final: trade.status === "Closed",
      entryDate: trade.entryDate,
      exitDate: trade.exitDate ?? null,
      exitReason: trade.exitReason ?? null,
      holdingDays: trade.holdingDays ?? null,
      notional,
      relativePnl,
      return: isFiniteNumber(trade.return) ? trade.return : computed,
      commissions: isFiniteNumber(trade.commissions) ? trade.commissions : null,
      legs: (trade.legs ?? []).map((leg, legIndex) => ({
        id: `${legIndex}:${leg.instrument}`,
        instrument: leg.instrument && leg.instrument !== leg.symbol ? `${leg.instrument} · ${leg.symbol}` : leg.symbol,
        side: leg.side,
        entryQuantity: formatCount(leg.entryQuantity),
        exitQuantity: formatCount(leg.exitQuantity)
      }))
    };
  });
}

export interface DataQualityRow {
  id: string;
  instrument: string;
  tradingDays: number;
  printedDays: number;
  /** Printed days as a fraction of trading days; null when the run had no trading days. */
  coverage: number | null;
  carriedForwardDays: number;
  staleDays: number;
  daysBeforeFirstBar: number;
  zeroVolumeDays: number;
  firstBar: string | null;
  lastBar: string | null;
  wholeCentCloseShare: number | null;
  suspectAdjustedYears: string;
}

export function buildDataQualityRows(report: StrategyBuilderDataQualityReport | null | undefined): DataQualityRow[] {
  return (report?.instruments ?? []).map((entry, index) => ({
    id: `${index}:${entry.instrument}`,
    instrument: entry.instrument && entry.instrument !== entry.symbol ? `${entry.instrument} · ${entry.symbol}` : entry.symbol,
    tradingDays: entry.tradingDays,
    printedDays: entry.printedDays,
    coverage: entry.tradingDays > 0 ? entry.printedDays / entry.tradingDays : null,
    carriedForwardDays: entry.carriedForwardDays,
    staleDays: entry.staleDays,
    daysBeforeFirstBar: entry.daysBeforeFirstBar,
    zeroVolumeDays: entry.zeroVolumeDays,
    firstBar: entry.firstBar ?? null,
    lastBar: entry.lastBar ?? null,
    wholeCentCloseShare: entry.wholeCentCloseShare ?? null,
    suspectAdjustedYears: (entry.suspectAdjustedYears ?? []).join(", ")
  }));
}

/** Coverage and whole-cent shares are fractions; one decimal is enough to tell 99.6% from 100%. */
export interface DataSourceLine {
  symbol: string;
  /** Each source with its bar count, e.g. "ALPACA (200 bars), STOOQ (52 bars)". */
  sources: string;
  /** Bars came from more than one source, so the series may shift where the source changes. */
  mixed: boolean;
}

/** One line per instrument saying where its bars came from; empty when the engine recorded none. */
export function buildDataSourceLines(sources: readonly StrategyBuilderDataSource[] | null | undefined): DataSourceLine[] {
  const bySymbol = new Map<string, StrategyBuilderDataSource[]>();
  for (const row of sources ?? []) bySymbol.set(row.symbol, [...(bySymbol.get(row.symbol) ?? []), row]);
  return [...bySymbol.entries()].map(([symbol, rows]) => ({
    symbol,
    sources: rows.map((row) => `${row.source} (${pluralizeCount(row.bars, "bar")})`).join(", "),
    mixed: rows.length > 1
  }));
}

export function formatShare(value: number | null | undefined): string {
  return formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

export interface BacktestWarnings {
  /** Findings about the input data, from the data-quality report. */
  dataQuality: string[];
  /** Everything else the run reported. */
  other: string[];
}

/**
 * The response's `warnings` repeats the data-quality report's findings. They are shown once, under
 * their own heading, so the remaining list is what the run itself reported.
 */
export function splitBacktestWarnings(
  warnings: readonly string[] | null | undefined,
  report: StrategyBuilderDataQualityReport | null | undefined
): BacktestWarnings {
  const dataQuality = [...new Set(report?.warnings ?? [])];
  const repeated = new Set(dataQuality);
  return { dataQuality, other: (warnings ?? []).filter((warning) => !repeated.has(warning)) };
}

// --- Security Master ---

const INSTRUMENT_STATUS: Record<StrategyInstrumentStatus, { label: string; severity: "ready" | "review" | "blocked" | "info" }> = {
  Resolved: { label: "Resolved", severity: "ready" },
  Inactive: { label: "Inactive", severity: "review" },
  NotFound: { label: "Not found", severity: "blocked" },
  Unavailable: { label: "Security Master unavailable", severity: "info" }
};

export function instrumentStatusPresentation(status: StrategyInstrumentStatus | string) {
  return INSTRUMENT_STATUS[status as StrategyInstrumentStatus] ?? { label: String(status), severity: "info" as const };
}

/** True only when the service said so; an older response that omits the flag is "unknown", not "unavailable". */
export function isSecurityMasterUnavailable(validation: StrategyBuilderValidation | null): boolean {
  return validation?.securityMasterAvailable === false;
}

export interface RecordedValueModel {
  name: string;
  value: string;
  /** `A.dividend_rate`; null while the instrument has no alias to read it through. */
  insertText: string | null;
  /** The constant typed on the instrument under the same name, which overrides the recorded value. */
  typedValue: string | null;
  typedDiffers: boolean;
}

export interface RecordedDateModel {
  name: string;
  date: string;
  /** `A.days_to_call`; null while the instrument has no alias. */
  insertText: string | null;
}

export interface DividendHistoryModel {
  count: number;
  lastExDate: string;
  lastAmount: string;
  /** Sum of amounts with an ex-date in the 365 days up to `today`; a display aid computed here, not by the engine. */
  trailingYearTotal: string;
  trailingYearCount: number;
}

export interface InstrumentCardModel {
  /** Index of the instrument in the definition. */
  index: number;
  alias: string;
  symbol: string;
  status: { label: string; severity: "ready" | "review" | "blocked" | "info" };
  displayName: string | null;
  facts: Array<{ label: string; value: string }>;
  identifiers: Array<{ kind: string; value: string }>;
  values: RecordedValueModel[];
  dates: RecordedDateModel[];
  dividends: DividendHistoryModel | null;
  unsupportedActions: string[];
}

function sameText(left: string, right: string): boolean {
  return left.trim().toLowerCase() === right.trim().toLowerCase();
}

function referenceValueText(value: number): string {
  return formatNumber(value, { maximumFractionDigits: 6 });
}

function daysBefore(day: string, days: number): string {
  const date = new Date(`${day}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() - days);
  return date.toISOString().slice(0, 10);
}

/** `today` is yyyy-MM-dd. Distributions dated after it are announced, not paid, and are left out of the trailing total. */
export function summarizeDistributions(distributions: StrategyInstrumentCard["distributions"] | null | undefined, today: string): DividendHistoryModel | null {
  const sorted = [...(distributions ?? [])]
    .filter((item) => ISO_DATE.test(item.exDate) && Number.isFinite(item.amountPerShare))
    .sort((left, right) => left.exDate.localeCompare(right.exDate));
  if (sorted.length === 0) return null;
  const last = sorted[sorted.length - 1];
  const from = daysBefore(today, 365);
  const trailing = sorted.filter((item) => item.exDate > from && item.exDate <= today);
  return {
    count: sorted.length,
    lastExDate: last.exDate,
    lastAmount: referenceValueText(last.amountPerShare),
    trailingYearTotal: referenceValueText(trailing.reduce((total, item) => total + item.amountPerShare, 0)),
    trailingYearCount: trailing.length
  };
}

/**
 * Cards for the instruments in the editor, from the latest validation. A card is matched by
 * position and kept only while its alias and symbol still match what is typed, so a card never
 * describes a symbol the operator has since changed. Returns one entry per instrument; null where
 * nothing current is known.
 */
export function buildInstrumentCards(
  definition: StrategyDefinition,
  validation: StrategyBuilderValidation | null,
  today: string
): Array<InstrumentCardModel | null> {
  const cards = validation?.instruments ?? null;
  return definition.instruments.map((instrument, index) => {
    const card = cards?.[index];
    if (!card || !sameText(card.symbol ?? "", instrument.symbol) || (card.alias ?? "").trim() !== instrument.alias.trim()) return null;
    const alias = instrument.alias.trim();
    const typed = instrument.constants ?? {};
    const facts: Array<[string, string | null | undefined]> = [
      ["Asset class", [card.assetClass, card.classification].filter(Boolean).join(" · ") || null],
      ["Currency", card.currency],
      ["Issuer", card.issuer],
      ["Exchange", card.exchange],
      ["Country", card.country],
      ["Credit rating", card.creditRating],
      ["Dividends", [card.dividendCalculation ?? (card.dividendAccumulation ? null : card.dividendType),
        card.dividendAccumulation, card.dividendFrequency].filter(Boolean).join(" · ") || null]
    ];
    return {
      index,
      alias,
      symbol: card.symbol,
      status: instrumentStatusPresentation(card.status),
      displayName: card.displayName?.trim() || null,
      facts: facts.filter((fact): fact is [string, string] => Boolean(fact[1]?.trim())).map(([label, value]) => ({ label, value })),
      identifiers: (card.identifiers ?? []).filter((identifier) => identifier.value),
      values: Object.entries(card.referenceConstants ?? {}).map(([name, value]) => ({
        name,
        value: referenceValueText(value),
        insertText: alias ? `${alias}.${name}` : null,
        typedValue: name in typed ? referenceValueText(typed[name]) : null,
        typedDiffers: name in typed && typed[name] !== value
      })),
      dates: Object.entries(card.referenceDates ?? {}).map(([name, date]) => ({
        name,
        date,
        insertText: alias ? `${alias}.days_to_${name}` : null
      })),
      dividends: summarizeDistributions(card.distributions, today),
      unsupportedActions: card.unsupportedActions ?? []
    };
  });
}

export interface InstrumentStatusLine {
  id: string;
  alias: string;
  symbol: string;
  label: string;
  severity: "ready" | "review" | "blocked" | "info";
}

/** Status of each instrument as the service saw it for a backtest. Empty when the response does not say. */
export function buildInstrumentStatusLines(validation: StrategyBuilderValidation | null | undefined): InstrumentStatusLine[] {
  return (validation?.instruments ?? []).map((card, index) => ({
    id: `${index}:${card.alias}`,
    alias: card.alias,
    symbol: card.symbol,
    ...instrumentStatusPresentation(card.status)
  }));
}

export interface SecuritySearchOption {
  securityId: string;
  symbol: string;
  /** Kind of identifier `symbol` is, when it is not a ticker (so the operator can judge it). */
  symbolKind: string | null;
  displayName: string;
  detail: string;
}

/**
 * Search hits that can fill a symbol. The ticker is preferred: the one the query matched, else the
 * primary identifier. A hit with no identifier at all cannot fill anything and is dropped.
 */
export function buildSecuritySearchOptions(entries: readonly SecurityMasterEntry[] | null | undefined): SecuritySearchOption[] {
  const seen = new Set<string>();
  const options: SecuritySearchOption[] = [];
  for (const entry of entries ?? []) {
    const classification = entry.classification;
    const matchedTicker = classification?.matchedIdentifierKind === "Ticker" ? classification.matchedIdentifierValue : null;
    const symbol = (matchedTicker ?? classification?.primaryIdentifierValue ?? "").trim();
    if (!symbol || seen.has(entry.securityId)) continue;
    seen.add(entry.securityId);
    const kind = matchedTicker ? "Ticker" : classification?.primaryIdentifierKind ?? null;
    options.push({
      securityId: entry.securityId,
      symbol,
      symbolKind: kind && kind !== "Ticker" ? kind : null,
      displayName: entry.displayName,
      detail: [classification?.assetClass, entry.economicDefinition?.currency, entry.status !== "Active" ? entry.status : null]
        .filter(Boolean)
        .join(" · ")
    });
  }
  return options;
}

/** The first unused single letter (A, B, ...), then `I27`, `I28`, ... */
export function suggestAlias(definition: StrategyDefinition): string {
  const used = new Set(definition.instruments.map((instrument) => instrument.alias.trim().toUpperCase()));
  for (let code = 65; code <= 90; code += 1) {
    const letter = String.fromCharCode(code);
    if (!used.has(letter)) return letter;
  }
  let counter = definition.instruments.length + 1;
  while (used.has(`I${counter}`)) counter += 1;
  return `I${counter}`;
}

export interface SecuritySearchFailure {
  /** True when retrying cannot help (not signed in, or no permission): stop searching for this visit. */
  permanent: boolean;
  message: string;
}

export function describeSecuritySearchFailure(error: unknown): SecuritySearchFailure {
  if (isApiError(error) && (error.status === 401 || error.status === 403)) {
    return {
      permanent: true,
      message: "Security Master search is not available with your permissions. Type the symbol instead; it is still checked when the definition is validated."
    };
  }
  return { permanent: false, message: "Security Master search is unavailable right now. Type the symbol instead." };
}

// --- Errors ---

export type BuilderAction = "read" | "manage";

/**
 * Operator copy for a failed request. Reading needs strategy view or manage permission; saving,
 * deleting and running need manage permission, and the service answers 403 otherwise.
 */
export function describeBuilderError(error: unknown, action: BuilderAction, fallback: string): string {
  if (isApiError(error)) {
    if (error.status === 403) {
      return action === "manage"
        ? "Your role can view strategies but cannot save, delete or backtest them. Ask an administrator for permission to manage strategies."
        : "Your role does not include permission to view strategies.";
    }
    if (error.status === 401) return "Your session has ended. Sign in again to continue.";
    return error.detail ?? error.message;
  }
  return error instanceof Error && error.message ? error.message : fallback;
}

export const NOT_AVAILABLE = VALUE_STATE_LABELS.unavailable;
