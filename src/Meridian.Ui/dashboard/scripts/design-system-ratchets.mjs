#!/usr/bin/env node
/* global process, console */
// Design-system ratchets for the browser workstation.
//
// Each ratchet counts one legacy pattern per file in production rendering and feature modules (tests excluded) and
// compares it with a checked-in baseline that may only shrink:
//   - adHocStatusBadges: hand-styled status chips (a class string with uppercase, tracking,
//     a border or radius, and horizontal padding) instead of the design-system StatusBadge.
//   - directIntlFormatting: Intl.NumberFormat / Intl.DateTimeFormat / toLocale*String calls
//     instead of the shared `@/lib/format` module.
//   - rawTables: hand-built <table> elements instead of the table system (DenseDataTable, or
//     DenseDataTableHeaderCell inside a `dense-data-table` for grouped rows).
//   - handRolledNumberFormatting: `.toFixed(` calls, which build a displayed number without
//     thousands separators, a pinned locale or the shared sign convention.
//   - localMoneyFormatters: money and P&L formatters defined in a screen (formatMoney,
//     formatCurrency, formatPnl, formatSigned*, fmtMoney, ...) instead of imported from
//     `@/lib/format`; each one can round, sign or abbreviate differently from its neighbours.
//   - pascalCaseRenderedText: PascalCase enum identifiers ("PartiallyFilled", "ControlEvaluated")
//     in JSX text or in a label-like string (label, title, description, summary, ...). Wire
//     values are shown through `formatEnumLabel` / a display-label map from `@/lib/display-labels`.
//   - isoTimestampsInJsx: a raw timestamp field (`{entry.occurredAt}`, a `render` that returns
//     `row.createdAt`, `.toISOString()` in a JSX expression, or an ISO literal) rendered without
//     `@/lib/format` (`formatTimestamp`, `<TimeText>`), so one screen never mixes time formats.
//
// `design-system-ratchets.test.ts` fails when a file exceeds its baseline, when a file not in
// the baseline gains an occurrence, or when a file drops below its baseline (lock the progress
// in by rerunning with --write). Usage:
//   - rawSelects: a hand-styled native `<select>` instead of `Select` from
//     `@/components/ui/select`, which owns the border, chevron, focus ring and error state.
//   - prefixedCurrency: `formatPrefixedCurrency`, `formatSignedCurrency` or `formatCompactCurrency`,
//     which always print "$" whatever the figure's currency. Use `formatCurrencyAmount(value,
//     currency)` (with `signed` or `compact` as needed), whose currency argument is required.
//   - assumedMoneyDefaults: a money field defaulted to a number (`balance ?? 0`, `nav || 0`) or a
//     currency defaulted to USD (`?? "USD"`). Missing is not zero and is not dollars: keep the
//     value null and render "Not available", or refuse to build the request.
//   - placeholderVocabulary: ad hoc placeholder literals ("—", "Unavailable", "Not supplied",
//     "Not recorded", "Not retained") instead of `VALUE_STATE_LABELS` from `@/lib/format`.
//     Comparisons and `case` labels are not counted (they match server statuses); a server status
//     enum value assigned in a screen carries a `placeholder-vocabulary-ignore` comment on its line
//     or the line above. Compare rendered labels with `isUnavailableLabel`, not a literal.
//
//   - literalDecisionRationale: a `rationale:` property set to a string or template literal. An
//     audit trail must not record a rationale nobody wrote; collect it in `DecisionReviewDialog`.
//
//   node scripts/design-system-ratchets.mjs            # report
//   node scripts/design-system-ratchets.mjs --write    # record reductions only; never allow growth
//   node scripts/design-system-ratchets.mjs --initialize-visual # seed newly added visual categories once
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { presentationFiles, sourceFiles } from "./workstation-source-files.mjs";

const DASHBOARD_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
export const BASELINE_PATH = path.join(DASHBOARD_ROOT, "scripts", "design-system-ratchets.baseline.json");
const VISUAL_RATCHETS = [
  "hardCodedColorLiterals",
  "hardCodedRadii",
  "directFontFamilies",
  "nonRoleFocusStyles",
  "nonRoleSelectionStyles",
  "localTabRoles",
  "localTableRoles"
];

function stylesheetFiles(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const file = path.join(directory, entry.name);
    if (entry.isDirectory()) return stylesheetFiles(file);
    return entry.isFile() && /\.css$/i.test(entry.name) ? [file] : [];
  }).sort();
}

const STRING_LITERAL = /"([^"\n]*)"|'([^'\n]*)'|`([^`]*)`/g;
// `\b` keeps type references such as `Intl.DateTimeFormatOptions` out of the count.
const DIRECT_INTL = /Intl\.(?:NumberFormat|DateTimeFormat)\b|\.toLocaleString\(|\.toLocaleDateString\(|\.toLocaleTimeString\(/g;
const TO_FIXED = /\.toFixed\(/g;
// A request's `rationale` assigned a non-empty string or template literal instead of
// operator-typed text. An empty literal is an unfilled form field, not a made-up rationale.
const LITERAL_RATIONALE = /\brationale:\s*(["'`])(?!\1)/g;
// A function or const declaration whose name marks it as a money or P&L formatter.
const LOCAL_MONEY_FORMATTER = /\b(?:function|const)\s+(?:format|fmt)(?:Money|Currency|Pnl|PnL|Usd|Dollars?|Notional|Signed|Compact)\w*/g;
const PREFIXED_CURRENCY = /\b(?:formatPrefixedCurrency|formatSignedCurrency|formatCompactCurrency)\b/g;
// A money-named field or variable defaulted to a numeric literal, or any value defaulted to "USD".
const ZERO_MONEY_DEFAULT = /\b\w*(?:balance|amount|nav|capital|contributions|distributions|gainloss|pnl|equity|variance|notional)\w*\s*(?:\?\?|\|\|)\s*-?\d+(?:\.\d+)?(?![\w.])/gi;
const USD_DEFAULT = /(?:\?\?|\|\|)\s*["'`]USD["'`]/g;
const PLACEHOLDER_WORDS = new Set(["—", "Unavailable", "Not supplied", "Not recorded", "Not retained"]);
const PLACEHOLDER_IGNORE = /placeholder-vocabulary-ignore/;
const JSX_PLACEHOLDER_TEXT = />\s*(?:—|Unavailable|Not supplied|Not recorded|Not retained)\s*</g;
// A <table opening tag that is not styled as the table system's `dense-data-table`.
const RAW_TABLE = /<table\b(?![^>]*\bclassName="[^"]*\bdense-data-table\b)/g;

// Product and technology names that are legitimately written in PascalCase.
const PASCAL_CASE_NAMES = new Set([
  "PlotTool", "QuantConnect", "JavaScript", "TypeScript", "PostgreSQL", "OpenFIGI", "GitHub", "PowerShell",
  "NinjaTrader", "StockSharp", "MetaTrader", "TradingView", "QuickBooks", "NetSuite", "WebSocket", "DataFrame",
  "BlackRock", "PayPal", "MasterCard", "LinkedIn", "YouTube", "DocuSign", "OpenAPI", "FactSet", "PitchBook"
]);
const PASCAL_CASE_TOKEN = /\b[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]+)+\b/g;
// Text between a tag's `>` and the next `<`, on one line and free of code punctuation.
const JSX_TEXT = />([^<>{}=;|&\n]*[A-Za-z][^<>{}=;|&\n]*)</g;
// A string assigned to a property or attribute whose value is shown to the operator.
const LABEL_STRING = /\b(?:label|title|description|detail|summary|message|emptyText|caption|placeholder|statusLabel|statusBadgeLabel|eyebrow|heading|helpText|tooltip|aria-label|ariaLabel)\s*[:=]\s*\{?\s*(?:"([^"\n]*)"|'([^'\n]*)')/g;

/** PascalCase enum identifiers left in text an operator reads. */
export function countPascalCaseRenderedText(source) {
  const count = (text) => [...text.matchAll(PASCAL_CASE_TOKEN)].filter(([token]) => !PASCAL_CASE_NAMES.has(token)).length;
  let total = 0;
  for (const match of source.matchAll(JSX_TEXT)) total += count(match[1]);
  for (const match of source.matchAll(LABEL_STRING)) total += count(match[1] ?? match[2] ?? "");
  return total;
}

const TIMESTAMP_FIELD = "(?:[A-Za-z]*(?:At|AtUtc|Utc|Timestamp)|asOf|timestamp|lastHeartbeat)";
const MEMBER_CHAIN = "[A-Za-z_$][\\w$]*(?:\\??\\.[A-Za-z_$][\\w$]*)*\\??\\.";
// `{entry.occurredAt}` as JSX content. A prop value (`value={...}`) or template hole (`${...}`) is not content.
const ISO_JSX_CHILD = new RegExp(`(?<![=\\w$])\\{\\s*${MEMBER_CHAIN}${TIMESTAMP_FIELD}\\s*\\}`, "g");
// A table column whose `render` returns the raw field.
const ISO_RENDER = new RegExp(`\\brender:\\s*\\([^)]*\\)\\s*=>\\s*${MEMBER_CHAIN}${TIMESTAMP_FIELD}\\s*[,}]`, "g");
const ISO_TO_STRING_IN_JSX = /(?<![=\w$])\{[^{}\n]*\.toISOString\(\)[^{}\n]*\}/g;
const ISO_LITERAL_IN_JSX = />[^<>{}\n]*\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}[^<>{}\n]*</g;

/** Raw ISO timestamps rendered without the shared formatter. */
export function countIsoTimestampsInJsx(source) {
  return [ISO_JSX_CHILD, ISO_RENDER, ISO_TO_STRING_IN_JSX, ISO_LITERAL_IN_JSX]
    .reduce((total, pattern) => total + [...source.matchAll(pattern)].length, 0);
}

/** A string literal styled like a status chip: tracked uppercase text in a bordered/rounded box. */
export function isAdHocBadgeClass(value) {
  return /\buppercase\b/.test(value)
    && /\btracking-/.test(value)
    && /\b(border|rounded)\b|\b(border|rounded)-/.test(value)
    && /\bpx-/.test(value);
}

const RAW_SELECT = /<select\b/g;
const DIRECT_COLOR_LITERAL = /#[\da-f]{3,4}\b|#[\da-f]{6}(?:[\da-f]{2})?\b|\b(?:rgb|rgba|hsl|hsla)\(\s*(?:\d|\.)/gi;
const ARBITRARY_RADIUS = /\brounded-\[-?\d*\.?\d+(?:px|rem)\]/g;
const CSS_RADIUS = /border-radius\s*:\s*([^;}]+)/gi;
const DIRECT_FONT_FAMILY = /font-family\s*:\s*([^;}]+)/gi;
const ARBITRARY_FONT_FAMILY = /\bfont-\[[^\]]+\]/g;
const FOCUS_COLOR_CLASS = /\b(?:focus|focus-visible|focus-within):((?:ring|outline|border)-[^\s"'`]+)/g;
const SELECTION_COLOR_CLASS = /\b(?:aria-selected|aria-pressed|data-\[state=active\])(?::[^:\s"'`]+)*:((?:bg|text|border)-[^\s"'`]+)/g;
const CSS_FOCUS_RULE = /[^{}]*:focus(?:-visible)?[^{}]*\{([^{}]*)\}/gi;
const CSS_SELECTION_RULE = /[^{}]*(?:::selection|aria-selected|is-selected|\.selected)[^{}]*\{([^{}]*)\}/gi;

export const RATCHETS = {
  adHocStatusBadges: {
    description: "hand-styled status chips in screens/ (use StatusBadge from @/design-system/status)",
    count(source) {
      let total = 0;
      for (const match of source.matchAll(STRING_LITERAL)) {
        const value = match[1] ?? match[2] ?? match[3] ?? "";
        if (isAdHocBadgeClass(value)) {
          total += 1;
        }
      }
      return total;
    }
  },
  directIntlFormatting: {
    description: "direct Intl / toLocale*String formatting in screens/ (use @/lib/format)",
    count(source) {
      return [...source.matchAll(DIRECT_INTL)].length;
    }
  },
  rawTables: {
    description: "hand-built <table> elements in screens/ (use DenseDataTable from ui-kit-primitives)",
    count(source) {
      return [...source.matchAll(RAW_TABLE)].length;
    }
  },
  handRolledNumberFormatting: {
    description: ".toFixed() number formatting in screens/ (use formatNumber, formatPercent, formatMoney or formatPnl from @/lib/format)",
    count(source) {
      return [...source.matchAll(TO_FIXED)].length;
    }
  },
  localMoneyFormatters: {
    description: "money and P&L formatters defined in screens/ (import formatMoney, formatPnl or formatCurrency from @/lib/format)",
    count(source) {
      return [...source.matchAll(LOCAL_MONEY_FORMATTER)].length;
    }
  },
  pascalCaseRenderedText: {
    description: "PascalCase enum identifiers in rendered text in screens/ (use formatEnumLabel or a label map from @/lib/display-labels)",
    count: countPascalCaseRenderedText
  },
  isoTimestampsInJsx: {
    description: "raw ISO timestamps rendered in screens/ (use formatTimestamp or <TimeText> from @/lib/format)",
    count: countIsoTimestampsInJsx
  },
  monospaceCapsLabels: {
    description: "class strings that set a label in uppercase monospace in screens/ (labels use the body face; font-mono is for figures, IDs and code)",
    count(source) {
      let total = 0;
      for (const match of source.matchAll(STRING_LITERAL)) {
        const value = match[1] ?? match[2] ?? match[3] ?? "";
        if (/\bfont-mono\b/.test(value) && /\buppercase\b/.test(value)) {
          total += 1;
        }
      }
      return total;
    }
  },
  rawSelects: {
    description: "hand-styled native <select> elements in screens/ (use Select from @/components/ui/select)",
    count(source) {
      return [...source.matchAll(RAW_SELECT)].length;
    }
  },
  rawScreenInputs: {
    description: "native <input> elements in screens/ (review for the shared Input adapter)",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/<input\b/g)].length;
    }
  },
  rawScreenTextareas: {
    description: "native <textarea> elements in screens/ (use the shared TextArea adapter)",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/<textarea\b/g)].length;
    }
  },
  rawScreenButtons: {
    description: "native <button> elements in screens/ (review for the shared Button adapter)",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/<button\b/g)].length;
    }
  },
  rawScreenTables: {
    description: "native <table> elements in screens/ (review for the shared table adapters)",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/<table\b/g)].length;
    }
  },
  hardCodedColorLiterals: {
    description: "explicit hexadecimal or numeric rgb/hsl color literals in screens and workstation styles",
    visualOnly: true,
    count(source) {
      return [...source.matchAll(DIRECT_COLOR_LITERAL)].length;
    }
  },
  hardCodedRadii: {
    description: "pixel/rem radius values in screen classes and workstation styles",
    visualOnly: true,
    count(source) {
      const cssRadii = [...source.matchAll(CSS_RADIUS)].filter((match) => /-?\d*\.?\d+(?:px|rem)\b/i.test(match[1])).length;
      return [...source.matchAll(ARBITRARY_RADIUS)].length + cssRadii;
    }
  },
  directFontFamilies: {
    description: "direct font-family declarations and arbitrary font-family utilities in screens and styles",
    visualOnly: true,
    count(source) {
      const cssFamilies = [...source.matchAll(DIRECT_FONT_FAMILY)]
        .filter((match) => !/var\(\s*--font-(?:body|data)\b/.test(match[1])).length;
      return cssFamilies + [...source.matchAll(ARBITRARY_FONT_FAMILY)].length;
    }
  },
  nonRoleFocusStyles: {
    description: "focus color classes or CSS rules that do not use --interaction-focus",
    visualOnly: true,
    count(source) {
      const classes = [...source.matchAll(FOCUS_COLOR_CLASS)].filter((match) => {
        const utility = match[1];
        const value = utility.slice(utility.indexOf("-") + 1);
        return !/^(?:\d+|solid|dashed|dotted|double|none|hidden|offset-\d+)$/.test(value)
          && !utility.includes("--interaction-focus");
      }).length;
      const cssRules = [...source.matchAll(CSS_FOCUS_RULE)].filter((match) =>
        /(?:outline|box-shadow|border-color)\s*:/.test(match[1]) && !match[1].includes("--interaction-focus")).length;
      return classes + cssRules;
    }
  },
  nonRoleSelectionStyles: {
    description: "selected-state color classes or CSS rules that do not use --interaction-selected",
    visualOnly: true,
    count(source) {
      const classes = [...source.matchAll(SELECTION_COLOR_CLASS)]
        .filter((match) => !match[1].includes("--interaction-selected")).length;
      const cssRules = [...source.matchAll(CSS_SELECTION_RULE)].filter((match) =>
        /(?:background|color|border-color)\s*:/.test(match[1]) && !match[1].includes("--interaction-selected")).length;
      return classes + cssRules;
    }
  },
  localTabRoles: {
    description: "screen-local ARIA tab/tablist implementations rather than shared Tabs",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/\brole\s*=\s*["'](?:tab|tablist)["']/g)].length;
    }
  },
  localTableRoles: {
    description: "screen-local ARIA table/grid implementations",
    screensOnly: true,
    count(source) {
      return [...source.matchAll(/\brole\s*=\s*["'](?:table|grid)["']/g)].length;
    }
  },
  prefixedCurrency: {
    description: "formatPrefixedCurrency, formatSignedCurrency or formatCompactCurrency in screens/, which always print \"$\" (use formatCurrencyAmount(value, currency) from @/lib/format)",
    count(source) {
      return [...source.matchAll(PREFIXED_CURRENCY)].length;
    }
  },
  assumedMoneyDefaults: {
    description: "money defaulted to a number or currency defaulted to \"USD\" in screens/ (keep it null and render VALUE_STATE_LABELS.unavailable)",
    count(source) {
      // Counts and indexes ("capitalAccountCount ?? 0") are not money; only amounts are counted.
      const moneyDefaults = [...source.matchAll(ZERO_MONEY_DEFAULT)]
        .filter((match) => !/(?:count|length|index|size|days)\s*(?:\?\?|\|\|)/i.test(match[0]));
      return moneyDefaults.length + [...source.matchAll(USD_DEFAULT)].length;
    }
  },
  literalDecisionRationale: {
    description: "a decision `rationale:` sent as a fixed string in screens/ (the rationale is what the operator typed in the review step; see DecisionReviewDialog)",
    count(source) {
      return [...source.matchAll(LITERAL_RATIONALE)].length;
    }
  },
  placeholderVocabulary: {
    description: "ad hoc placeholder literals (\"—\", \"Unavailable\", \"Not supplied\", \"Not recorded\", \"Not retained\") in screens/ (use VALUE_STATE_LABELS from @/lib/format)",
    count(source) {
      let total = 0;
      for (const match of source.matchAll(STRING_LITERAL)) {
        if (!PLACEHOLDER_WORDS.has(match[1] ?? match[2] ?? match[3] ?? "")) {
          continue;
        }
        const lineStart = source.lastIndexOf("\n", match.index - 1) + 1;
        const lineEnd = source.indexOf("\n", match.index);
        const line = source.slice(lineStart, lineEnd === -1 ? undefined : lineEnd);
        const previousLine = source.slice(source.lastIndexOf("\n", lineStart - 2) + 1, Math.max(lineStart - 1, 0));
        const before = source.slice(lineStart, match.index);
        const after = source.slice(match.index + match[0].length, lineEnd === -1 ? undefined : lineEnd);
        // A literal compared with a value (or a `case` label) matches a server status rather than
        // rendering a placeholder; a server status assigned elsewhere carries an explicit marker.
        if (/(===|!==|==|!=)\s*$|\bcase\s*$/.test(before) || /^\s*(===|!==|==|!=)/.test(after)
          || PLACEHOLDER_IGNORE.test(line) || PLACEHOLDER_IGNORE.test(previousLine)) {
          continue;
        }
        total += 1;
      }
      // Placeholder words written as JSX text, e.g. `<span>—</span>`.
      return total + [...source.matchAll(JSX_PLACEHOLDER_TEXT)].length;
    }
  }
};

/** Current per-file counts for every ratchet, keyed by dashboard-relative POSIX path. */
export function scanRatchets(dashboardRoot = DASHBOARD_ROOT) {
  const result = Object.fromEntries(Object.keys(RATCHETS).map((name) => [name, {}]));
  const screenStyles = stylesheetFiles(path.join(dashboardRoot, "src", "styles"));
  for (const file of [...presentationFiles(dashboardRoot), ...screenStyles]) {
    const source = fs.readFileSync(file, "utf8");
    const relative = path.relative(dashboardRoot, file).split(path.sep).join("/");
    for (const [name, ratchet] of Object.entries(RATCHETS)) {
      if (ratchet.screensOnly && !relative.startsWith("src/screens/")) continue;
      if (ratchet.visualOnly && !relative.startsWith("src/screens/") && !relative.startsWith("src/styles/")) continue;
      const count = ratchet.count(source);
      if (count > 0) {
        result[name][relative] = count;
      }
    }
  }
  return result;
}

function validateCounts(counts, label) {
  const object = (value) => value !== null && typeof value === "object" && !Array.isArray(value);
  if (!object(counts) || Object.keys(counts).length !== Object.keys(RATCHETS).length
      || Object.keys(counts).some((name) => !Object.hasOwn(RATCHETS, name))) {
    throw new Error(`${label}: expected exactly the known ratchet categories`);
  }
  for (const name of Object.keys(RATCHETS)) {
    if (!object(counts[name])) throw new Error(`${label}: ${name} must be a file/count object`);
    const ratchet = RATCHETS[name];
    for (const [file, count] of Object.entries(counts[name])) {
      const stylePath = ratchet.visualOnly && /^src\/styles\/.+\.css$/i.test(file);
      const sourcePath = /\.[cm]?[jt]sx?$/.test(file) && !/\.(?:test|spec|d)\.[cm]?[jt]sx?$/.test(file);
      if ((!stylePath && !sourcePath) || !file.startsWith("src/") || file.includes("\\") || file.includes("\0")
          || file.split("/").some((part) => !part || part === "." || part === "..")
          || file.startsWith("src/styles/") && !stylePath) {
        throw new Error(`${label}: unsafe or non-presentation source path ${file}`);
      }
      if (!Number.isSafeInteger(count) || count <= 0) {
        throw new Error(`${label}: ${name}/${file} must have a positive integer count`);
      }
    }
  }
  return counts;
}

export function readBaseline(baselinePath = BASELINE_PATH) {
  try {
    return validateCounts(JSON.parse(fs.readFileSync(baselinePath, "utf8")), "Baseline");
  } catch (error) {
    throw new Error(`Cannot use ratchet baseline ${baselinePath}: ${error.message}`, { cause: error });
  }
}

/** Atomically record improvements. A rejected update never writes to the baseline. */
export function writeReducedBaseline(current = scanRatchets(), baselinePath = BASELINE_PATH) {
  const baseline = readBaseline(baselinePath);
  validateCounts(current, "Current counts");
  const { regressions, improvements } = compareWithBaseline(current, baseline);
  if (regressions.length) {
    throw new Error(`Refusing to increase the ratchet baseline:\n${regressions.join("\n")}`);
  }
  if (!improvements.length) return false;

  const sorted = Object.fromEntries(Object.keys(RATCHETS).map((name) => [
    name, Object.fromEntries(Object.entries(current[name]).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0))
  ]));
  writeBaselineAtomically(sorted, baselinePath);
  return true;
}

/** Seed newly added visual ratchets once; later changes must use the reduction-only updater. */
export function initializeVisualBaseline(current = scanRatchets(), baselinePath = BASELINE_PATH) {
  const baseline = readBaseline(baselinePath);
  validateCounts(current, "Current counts");
  if (VISUAL_RATCHETS.some((name) => Object.keys(baseline[name]).length > 0)) {
    throw new Error("Refusing to initialize visual ratchets: visual baseline is already seeded");
  }
  const initialized = Object.fromEntries(Object.keys(RATCHETS).map((name) => [
    name,
    VISUAL_RATCHETS.includes(name) ? current[name] : baseline[name]
  ]));
  const sorted = Object.fromEntries(Object.keys(RATCHETS).map((name) => [
    name, Object.fromEntries(Object.entries(initialized[name]).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0))
  ]));
  writeBaselineAtomically(sorted, baselinePath);
}

function writeBaselineAtomically(sorted, baselinePath) {
  const temporaryDirectory = fs.mkdtempSync(path.join(path.dirname(baselinePath), ".ratchet-update-"));
  try {
    const temporaryFile = path.join(temporaryDirectory, "baseline.json");
    fs.writeFileSync(temporaryFile, `${JSON.stringify(sorted, null, 2)}\n`, { flag: "wx" });
    fs.renameSync(temporaryFile, baselinePath);
  } finally {
    fs.rmSync(temporaryDirectory, { recursive: true, force: true });
  }
}

/** Differences between the tree and the baseline: regressions and unrecorded improvements. */
export function compareWithBaseline(current = scanRatchets(), baseline = readBaseline()) {
  const regressions = [];
  const improvements = [];
  for (const name of Object.keys(RATCHETS)) {
    const now = current[name] ?? {};
    const allowed = baseline[name] ?? {};
    for (const [file, count] of Object.entries(now)) {
      const limit = allowed[file] ?? 0;
      if (count > limit) {
        regressions.push(`${name}: ${file} has ${count} (baseline ${limit})`);
      }
    }
    for (const [file, limit] of Object.entries(allowed)) {
      const count = now[file] ?? 0;
      if (count < limit) {
        improvements.push(`${name}: ${file} has ${count} (baseline ${limit})`);
      }
    }
  }
  return { regressions, improvements };
}

function totals(scan) {
  return Object.fromEntries(Object.entries(scan).map(([name, files]) => [
    name,
    { files: Object.keys(files).length, occurrences: Object.values(files).reduce((sum, value) => sum + value, 0) }
  ]));
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    if (process.argv.slice(2).some((arg) => !["--write", "--initialize-visual"].includes(arg))
        || process.argv.includes("--write") && process.argv.includes("--initialize-visual")) {
      throw new Error("Usage: design-system-ratchets.mjs [--write | --initialize-visual]");
    }
    const scan = scanRatchets();
    if (process.argv.includes("--initialize-visual")) {
      initializeVisualBaseline(scan);
      console.log(`Initialized visual categories in ${path.relative(DASHBOARD_ROOT, BASELINE_PATH)}`, JSON.stringify(totals(scan)));
      process.exitCode = 0;
    } else if (process.argv.includes("--write")) {
      const changed = writeReducedBaseline(scan);
      console.log(`${changed ? "Reduced" : "Unchanged"} ${path.relative(DASHBOARD_ROOT, BASELINE_PATH)}`, JSON.stringify(totals(scan)));
    } else {
      const { regressions, improvements } = compareWithBaseline(scan);
      console.log(JSON.stringify(totals(scan)));
      for (const line of regressions) console.log(`REGRESSION ${line}`);
      for (const line of improvements) console.log(`IMPROVED   ${line} (rerun with --write to lock it in)`);
      process.exitCode = regressions.length > 0 ? 1 : 0;
    }
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
