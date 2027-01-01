// Shared currency, number, percent, count, quantity and date formatting for workstation screens.
// This is the one Intl-backed formatting module: screens call it instead of Intl.NumberFormat or
// toLocale*String directly (scripts/design-system-ratchets.mjs and the ESLint rule enforce that).
// All helpers pin the en-US locale so operator machines render identical values
// regardless of host locale, and all accept null/undefined/non-finite input,
// rendering the configurable `fallback` instead.
//
// MONEY: `formatMoney` below is the one money formatter. It reads numbers and decimal strings
// exactly through `@/lib/exact-decimal` (the single rounding, sign and grouping implementation)
// and spells them in one of two conventions: `screen` (Intl symbols, "-") for workstation screens
// and `statement` (the accounting symbol table, U+2212 "−", optional parentheses and zero-dash)
// for ledgers, statements and journal grids. `components/accounting/money.ts` is a thin
// statement-convention wrapper over it.
//
// STYLE GUIDE: the "Number style" and "Formatting" sections of the dashboard README are the
// operator-facing contract these helpers implement (signed P&L, the "P&L" spelling, currency
// codes, decimals, timestamps and the display time zone).

import { DEFAULT_DISPLAY_TIME_ZONE, getDisplayTimeZone } from "@/lib/display-time-zone";
import { currencyMinorUnits, formatExactMagnitude, parseExactDecimal, type MoneyValue } from "@/lib/exact-decimal";

export type { MoneyValue } from "@/lib/exact-decimal";

const FORMAT_LOCALE = "en-US";
/** Rendered for a missing value: the same "Not available" as `VALUE_STATE_LABELS.unavailable`, never "—". */
const DEFAULT_FALLBACK = "Not available";

export type NullableNumber = number | null | undefined;

export interface NumberFormatOptions {
  minimumFractionDigits?: number;
  maximumFractionDigits?: number;
  /** Scientific notation preserves tiny nonzero observations without rounding them to zero. */
  notation?: Intl.NumberFormatOptions["notation"];
  /** Thousands separators; false for a value typed back into an input, e.g. "1234.5". @default true */
  useGrouping?: boolean;
  /** Rendered when the value is null, undefined, or not finite. */
  fallback?: string;
}

export interface SignableNumberFormatOptions extends NumberFormatOptions {
  /** Explicit "+" on positives and "-" on negatives; zero (including -0) stays unsigned, e.g. "+1,234.5". */
  signed?: boolean;
}

/** "+" for a positive value, "-" for a negative one, "" for zero, so the sign follows the value, not its rounding. */
function signPrefix(value: number): string {
  return value > 0 ? "+" : value < 0 ? "-" : "";
}

export interface CurrencyFormatOptions extends NumberFormatOptions {
  /** ISO 4217 code; blank or unknown codes render as "CODE 1,234.56". */
  currency?: string;
  /** "compact" abbreviates large amounts for axes and chips, e.g. "$1.2M". @default "standard" */
  notation?: "standard" | "compact";
}

export interface SignedCurrencyFormatOptions extends NumberFormatOptions {
  /** Rendered for exactly zero when provided, e.g. "$0". */
  zeroLabel?: string;
}

function isRenderable(value: NullableNumber): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

const numberFormatters = new Map<string, Intl.NumberFormat>();

// `toLocaleString` with options builds a formatter on every call, which dominates a screen that
// formats hundreds of prices a second. The option sets in use are few, so each is built once.
function numberFormatter(options: Pick<Intl.NumberFormatOptions, "minimumFractionDigits" | "maximumFractionDigits" | "notation" | "useGrouping">): Intl.NumberFormat {
  const key = `${options.minimumFractionDigits}|${options.maximumFractionDigits}|${options.notation}|${options.useGrouping}`;
  let formatter = numberFormatters.get(key);
  if (!formatter) {
    formatter = new Intl.NumberFormat(FORMAT_LOCALE, options);
    numberFormatters.set(key, formatter);
  }
  return formatter;
}

/** Grouped plain number, e.g. "1,234.56"; `signed` gives "+1,234.56" / "-1,234.56". */
export function formatNumber(value: NullableNumber, options: SignableNumberFormatOptions = {}): string {
  const { minimumFractionDigits, maximumFractionDigits = 2, notation, useGrouping, signed = false, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const formatter = numberFormatter({ minimumFractionDigits, maximumFractionDigits, notation, useGrouping });
  if (signed) {
    return `${signPrefix(value)}${formatter.format(Math.abs(value))}`;
  }
  return formatter.format(value);
}

/**
 * Display number with exactly `digits` fraction digits, grouped and locale-pinned, e.g.
 * `formatDecimal(1234.5, 2)` -> "1,234.50", `formatDecimal(0.84, 2)` -> "0.84". This is the
 * replacement for a displayed `value.toFixed(digits)`; `signed` gives "+0.84" / "-0.84".
 * Ties round on the shortest decimal form, so 0.35 at one digit reads "0.4" (toFixed gives "0.3").
 */
export function formatDecimal(
  value: NullableNumber,
  digits: number,
  options: Omit<SignableNumberFormatOptions, "minimumFractionDigits" | "maximumFractionDigits"> = {}
): string {
  // -0 reads "0.00" as it did under toFixed, not "-0.00".
  return formatNumber(value === 0 ? 0 : value, { ...options, minimumFractionDigits: digits, maximumFractionDigits: digits });
}

/**
 * Machine-readable fixed-point string for values a browser parses rather than an operator reads:
 * SVG path coordinates, polyline points and CSS lengths, e.g. `formatFixed(12.5, 2)` -> "12.50".
 * Never grouped and never localized, with exactly `Number#toFixed` digits (exact binary rounding,
 * "NaN" for NaN) so geometry stays byte-stable. Do not use it for a displayed figure: a number an
 * operator reads goes through `formatDecimal`, `formatNumber`, `formatPercent` or `formatMoney`.
 */
export function formatFixed(value: number, digits: number): string {
  return value.toFixed(digits);
}

// PERCENT UNITS: the workstation carries percent-like values in two different units,
// and picking the wrong helper is a silent 100x error in financial output. Read the
// producing field before choosing:
//   - `formatPercent`        takes PERCENT units  (42.5 -> "42.5%")
//   - `formatRatioAsPercent` takes FRACTION units (0.425 -> "42.5%")
// A `…Percent` suffix on a field name is NOT reliable evidence of its unit — see
// `maxDrawdownPercent`, which arrives as a fraction from the walk-forward path and
// as percent units from the live-metrics path.

/** Percent display for values already expressed in percent units, e.g. 42.5 -> "42.5%"; `signed` gives "+42.5%". */
export function formatPercent(value: NullableNumber, options: SignableNumberFormatOptions = {}): string {
  const { fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  return `${formatNumber(value, options)}%`;
}

/** Percent display for values expressed as a fraction of 1, e.g. 0.425 -> "42.5%"; `signed` gives "+42.5%". */
export function formatRatioAsPercent(value: NullableNumber, options: SignableNumberFormatOptions = {}): string {
  const { fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  return formatPercent(value * 100, options);
}

// Reuse only formatting rules, never amounts. Bound retained Intl objects even when
// successive books use different currencies and precision settings.
const currencyFormatters = new Map<string, Intl.NumberFormat>();
const MAX_CURRENCY_FORMATTERS = 32;

/**
 * Symbol-style currency via Intl, e.g. "$1,234.56"; unknown codes render as "CODE 1,234.56". At most
 * two decimals by default, or the currency's minor units when it has more ("KWD 1,234.500").
 */
export function formatCurrency(value: NullableNumber, options: CurrencyFormatOptions = {}): string {
  const { currency = "USD", notation, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const code = currency.trim() || "USD";
  // Compact amounts ("$1.25M") are abbreviated, so they do not follow the currency's minor units.
  const minorUnits = notation === "compact" ? undefined : currencyMinorUnits(code);
  const maximumFractionDigits = options.maximumFractionDigits ?? Math.max(2, minorUnits ?? 0);
  const minimumFractionDigits = options.minimumFractionDigits
    ?? (minorUnits === undefined ? undefined : Math.min(minorUnits, maximumFractionDigits));
  try {
    const key = `${code}|${notation}|${minimumFractionDigits}|${maximumFractionDigits}`;
    let formatter = currencyFormatters.get(key);
    if (!formatter) {
      formatter = new Intl.NumberFormat(FORMAT_LOCALE, {
        style: "currency",
        currency: code,
        notation,
        minimumFractionDigits,
        maximumFractionDigits
      });
      if (currencyFormatters.size >= MAX_CURRENCY_FORMATTERS) {
        const oldest = currencyFormatters.keys().next();
        if (!oldest.done) currencyFormatters.delete(oldest.value);
      }
      currencyFormatters.set(key, formatter);
    }
    return formatter.format(value);
  } catch {
    // Unknown code: the amount after the code, still abbreviated when compact, e.g. "XYZ 1.2M".
    const amount = value.toLocaleString(
      FORMAT_LOCALE,
      notation === "compact" ? { notation, maximumFractionDigits } : { maximumFractionDigits: 2 }
    );
    return `${code} ${amount}`;
  }
}

/**
 * Dollar amount with a hand-built prefix, e.g. "$1,234.56" / "-$1,234.56".
 *
 * @deprecated It always prints "$", whatever currency the figure is in. Use
 * `formatCurrencyAmount(value, currency)`, which takes the currency as a required argument and
 * never assumes USD. The `prefixedCurrency` design-system ratchet counts the remaining callers.
 */
export function formatPrefixedCurrency(value: NullableNumber, options: NumberFormatOptions = {}): string {
  const { fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const prefix = value < 0 ? "-$" : "$";
  return `${prefix}${formatNumber(Math.abs(value), { ...options, signed: false })}`;
}

/**
 * Explicitly signed dollar amount, e.g. "+$1,234" / "-$1,234".
 *
 * @deprecated It always prints "$". Use `formatCurrencyAmount(value, currency, { signed: true })`.
 * Counted by the `prefixedCurrency` design-system ratchet.
 */
export function formatSignedCurrency(value: NullableNumber, options: SignedCurrencyFormatOptions = {}): string {
  const { zeroLabel, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  if (value === 0 && zeroLabel !== undefined) {
    return zeroLabel;
  }

  const prefix = value < 0 ? "-$" : "+$";
  return `${prefix}${formatNumber(Math.abs(value), { ...options, signed: false })}`;
}

/**
 * Compact dollar amount, e.g. "$1.2M", "$3.4K", "-$512".
 *
 * @deprecated It always prints "$". Use `formatCurrencyAmount(value, currency, { compact: true })`.
 * Counted by the `prefixedCurrency` design-system ratchet.
 */
export function formatCompactCurrency(value: NullableNumber, options: Pick<NumberFormatOptions, "fallback"> = {}): string {
  const { fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const absoluteValue = Math.abs(value);
  const sign = value < 0 ? "-" : "";
  if (absoluteValue >= 1_000_000) {
    return `${sign}$${(absoluteValue / 1_000_000).toFixed(1)}M`;
  }

  if (absoluteValue >= 1_000) {
    return `${sign}$${(absoluteValue / 1_000).toFixed(1)}K`;
  }

  return `${sign}$${absoluteValue.toFixed(0)}`;
}

export interface PluralizeCountOptions {
  /** Explicit plural noun for irregular words, e.g. "entries", "anomalies". Defaults to `${singular}s`. */
  plural?: string;
  /** Group the count with the en-US locale separator, e.g. "1,234 rows". Defaults to `false`. */
  localizeCount?: boolean;
}

/**
 * Count followed by a singular/plural noun, e.g. "1 item" / "3 items".
 *
 * This is the single home for the `count === 1 ? …` decision that view-models and
 * screens previously reimplemented under a dozen different local helper names. Pass
 * `plural` for irregular nouns ("1 entry" / "2 entries") and `localizeCount` when the
 * count should carry thousands separators.
 */
export function pluralizeCount(count: number, singular: string, options: PluralizeCountOptions = {}): string {
  const { plural = `${singular}s`, localizeCount = false } = options;
  const renderedCount = localizeCount ? count.toLocaleString(FORMAT_LOCALE) : String(count);
  return `${renderedCount} ${count === 1 ? singular : plural}`;
}

// Vowel-initial words that start with a consonant sound ("a user", "a one-time", "a European").
const CONSONANT_SOUND_VOWEL_START = /^(?:uni|us[aeu]|ut[eio]|eu|one|once|ubiq)/i;
// Consonant-initial words that start with a vowel sound ("an hour", "an honest").
const VOWEL_SOUND_CONSONANT_START = /^(?:hour|honest|honou?r|heir)/i;

/**
 * A word or phrase with the right indefinite article: "an Operator session", "a Viewer session".
 * Use it wherever a generated sentence puts "a" before a name it does not control.
 */
export function withIndefiniteArticle(phrase: string): string {
  const word = phrase.trim();
  const vowelSound = /^[aeiou]/i.test(word)
    ? !CONSONANT_SOUND_VOWEL_START.test(word)
    : VOWEL_SOUND_CONSONANT_START.test(word);
  return `${vowelSound ? "an" : "a"} ${word}`;
}

/**
 * A count out of a named population, e.g. "1 of 5 providers". Every KPI that shows a part of a
 * whole uses this, so the denominator always says what it counts and two figures over different
 * populations cannot be read as contradicting each other.
 */
export function formatCountOfTotal(count: number, total: number, singular: string, options: PluralizeCountOptions = {}): string {
  return `${count} of ${pluralizeCount(total, singular, options)}`;
}

/** Amount with an ISO code suffix and no symbol, e.g. "1,234.56 USD"; `signed` gives "+1,234.56 USD". */
export function formatAmountWithCode(
  value: NullableNumber,
  currency: string | null | undefined,
  options: SignableNumberFormatOptions = {}
): string {
  const { minimumFractionDigits = 2, maximumFractionDigits = 2, signed = false, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const text = formatNumber(value, { minimumFractionDigits, maximumFractionDigits, signed });
  const code = currency?.trim();
  return code ? `${text} ${code}` : text;
}

export interface CurrencyWithCodeFormatOptions {
  /** Explicit "+" on positives and two fraction digits on every non-zero amount, e.g. "+€100.00 EUR". */
  signed?: boolean;
}

/**
 * Symbol-style currency that keeps the ISO code visible when the symbol alone is ambiguous,
 * e.g. "$100 USD", "-£100 GBP", "AED 100" (the code is not repeated when Intl already shows it).
 * Unsigned amounts drop trailing zero cents ("€100 EUR"); `signed` pins two decimals on non-zero
 * amounts ("+€100.00 EUR") and leaves zero, including -0, unsigned ("€0 EUR"). A blank code means USD.
 */
export function formatCurrencyWithCode(value: number, currency: string | null | undefined, options: CurrencyWithCodeFormatOptions = {}): string {
  const { signed = false } = options;
  if (!Number.isFinite(value)) {
    // A missing amount reads "Not available", not "Not available EUR".
    return DEFAULT_FALLBACK;
  }
  const code = currency?.trim().toUpperCase() ?? "";
  const normalizedValue = value === 0 ? 0 : value;
  const prefix = signed && value > 0 && Number.isFinite(value) ? "+" : "";
  const minimumFractionDigits = signed && normalizedValue !== 0 ? 2 : 0;
  if (!code) {
    // No currency is known, so none is assumed: the amount renders bare rather than as USD.
    return `${prefix}${formatNumber(normalizedValue, { minimumFractionDigits, maximumFractionDigits: 2 })}`;
  }
  const amount = formatCurrency(normalizedValue, { currency: code, minimumFractionDigits });
  return !amount.includes(code) ? `${prefix}${amount} ${code}` : `${prefix}${amount}`;
}

/**
 * One amount per currency, never summed across currencies. A single currency renders as a plain
 * amount; several render code-qualified and joined with " · ". A null amount says the value is
 * unavailable for that currency instead of showing zero.
 */
export function formatCurrencyAmountsByCurrency(
  amounts: readonly { currency: string; amount: number | null }[] | null | undefined,
  options: CurrencyAmountFormatOptions = {}
): string {
  if (!amounts || amounts.length === 0) return options.fallback ?? VALUE_STATE_LABELS.unavailable;
  if (amounts.length === 1) return formatCurrencyAmount(amounts[0].amount, amounts[0].currency, options);
  return amounts
    .map(({ currency, amount }) => amount === null
      ? `${currency} ${VALUE_STATE_LABELS.unavailable.toLowerCase()}`
      : formatCurrencyAmount(amount, currency, { ...options, showCode: true }))
    .join(" · ");
}

/**
 * The one currency a set of amounts shares, for labelling their total: the code when every
 * supplied code is the same, otherwise null (none supplied, or mixed). A null result renders the
 * total as a bare amount instead of borrowing one line's currency or assuming USD.
 */
export function sharedCurrency(codes: Iterable<string | null | undefined>): string | null {
  let shared: string | null = null;
  for (const code of codes) {
    const normalized = code?.trim().toUpperCase();
    if (!normalized) return null;
    if (shared !== null && shared !== normalized) return null;
    shared = normalized;
  }
  return shared;
}

/**
 * An amount whose currency the source has not supplied: the bare number plus an explicit
 * "(currency unavailable)", e.g. "1,250 (currency unavailable)". It is never printed as dollars.
 */
export function formatUnknownCurrencyAmount(value: NullableNumber): string {
  if (!isRenderable(value)) {
    return VALUE_STATE_LABELS.unavailable;
  }
  return `${formatNumber(value)} (currency unavailable)`;
}

/** Grouped count, e.g. 1234 -> "1,234"; the same output as `value.toLocaleString("en-US")`. `signed` gives "+1,234". */
export function formatCount(value: NullableNumber, options: Pick<SignableNumberFormatOptions, "fallback" | "signed"> = {}): string {
  const { signed = false, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  return signed ? `${signPrefix(value)}${Math.abs(value).toLocaleString(FORMAT_LOCALE)}` : value.toLocaleString(FORMAT_LOCALE);
}

/**
 * Where a money value is read, which sets its precision and sign convention:
 *  - `accounting`: the currency's minor units (2 for USD, 0 for JPY), negatives in parentheses.
 *  - `trading`: instrument precision (`decimals`, else the currency's minor units), minus sign.
 *  - `summary`: whole units for headline figures, minus sign.
 */
export type MoneyContext = "accounting" | "trading" | "summary";

/**
 * How a money figure is spelled, independent of its reading context:
 *  - `screen`: Intl en-US symbols ("$", "€", "CA$", "CHF "), "-" for negatives. The default.
 *  - `statement`: the accounting statement symbol table (`currencySymbol`: "$", "€", "CHF ",
 *    "CODE" + narrow no-break space for unmapped codes) and U+2212 "−" for negatives, as ledgers,
 *    statements and journal grids print them.
 */
export type MoneyConvention = "screen" | "statement";

export interface MoneyFormatOptions {
  /** ISO 4217 code; `null` (or "" under `statement`) renders a bare amount with no symbol. @default "USD" */
  currency?: string | null;
  /** @default "trading" */
  context?: MoneyContext;
  /** Fraction digits; overrides the context default (instrument precision for trading). */
  decimals?: number;
  /** Positives get an explicit "+". A value that rounds to zero is always unsigned. */
  signed?: boolean;
  /** Negatives in parentheses, e.g. "($1,234.00)". @default true for the accounting context, else false */
  parens?: boolean;
  /** An exact zero renders as an em dash. @default false */
  zeroDash?: boolean;
  /** @default "screen" */
  convention?: MoneyConvention;
  /** Rendered when the value is null, undefined, not finite, or a string that is not a number. */
  fallback?: string;
}

const STATEMENT_SYMBOLS: Record<string, string> = {
  USD: "$",
  EUR: "€",
  GBP: "£",
  JPY: "¥",
  CNY: "¥",
  CHF: "CHF ",
  CAD: "$",
  AUD: "$"
};

/**
 * Statement-convention currency symbol: code -> leading symbol. Unmapped codes render as "CODE"
 * plus a narrow no-break space (U+202F); a blank code renders no symbol.
 */
export function currencySymbol(code?: string | null): string {
  if (!code) return "";
  return STATEMENT_SYMBOLS[code] ?? code + " ";
}

interface ScreenCurrencyLayout {
  prefix: string;
  suffix: string;
  minorUnits: number;
}

const screenCurrencyLayouts = new Map<string, ScreenCurrencyLayout>();

/**
 * Intl's en-US symbol placement for a code, read once per code from a sample. Minor units come from
 * the shared table: Intl reports 0 decimals for IQD, HUF and others that have them in ISO 4217.
 */
function screenCurrencyLayout(code: string): ScreenCurrencyLayout {
  let layout = screenCurrencyLayouts.get(code);
  if (layout) {
    return layout;
  }
  try {
    const formatter = new Intl.NumberFormat(FORMAT_LOCALE, { style: "currency", currency: code });
    const parts = formatter.formatToParts(1);
    const first = parts.findIndex((part) => part.type === "integer");
    const last = parts.length - 1 - [...parts].reverse().findIndex((part) => part.type === "integer" || part.type === "fraction");
    layout = {
      prefix: parts.slice(0, first).map((part) => part.value).join(""),
      suffix: parts.slice(last + 1).map((part) => part.value).join(""),
      minorUnits: currencyMinorUnits(code)
    };
  } catch {
    // A code Intl rejects outright renders after the amount's code, e.g. "US-D 1,234.56".
    layout = { prefix: `${code} `, suffix: "", minorUnits: 2 };
  }
  screenCurrencyLayouts.set(code, layout);
  return layout;
}

/**
 * The one money formatter. A decimal string is formatted exactly from its digits (never through a
 * float), and a number from its shortest decimal form; both round half away from zero. Examples:
 * trading "-$1,234.56", summary "$1,235", accounting "($1,234.00)",
 * `formatMoney("12345678901234.565")` -> "$12,345,678,901,234.57", and the statement convention
 * `formatMoney(-42.5, { convention: "statement", currency: null })` -> "−42.50".
 */
export function formatMoney(value: MoneyValue, options: MoneyFormatOptions = {}): string {
  const {
    currency,
    context = "trading",
    decimals,
    signed = false,
    parens = context === "accounting",
    zeroDash = false,
    convention = "screen",
    fallback = DEFAULT_FALLBACK
  } = options;
  const parsed = parseExactDecimal(value);
  if (!parsed) {
    return fallback;
  }
  if (zeroDash && parsed.units === 0n) {
    return "—";
  }

  const code = currency === null ? null : currency === undefined ? "USD" : currency.trim() || (convention === "statement" ? null : "USD");
  let prefix = "";
  let suffix = "";
  let minorUnits = 2;
  if (code !== null && convention === "statement") {
    prefix = currencySymbol(code);
  } else if (code !== null) {
    ({ prefix, suffix, minorUnits } = screenCurrencyLayout(code));
  }

  const digits = decimals ?? (context === "summary" ? 0 : minorUnits);
  const magnitude = formatExactMagnitude(parsed, digits);
  const amount = `${prefix}${magnitude.text}${suffix}`;
  // A value that rounds to zero at this precision is shown unsigned.
  if (magnitude.roundsToZero) {
    return amount;
  }
  if (parsed.negative) {
    return parens ? `(${amount})` : `${convention === "statement" ? "−" : "-"}${amount}`;
  }
  return signed ? `+${amount}` : amount;
}

/**
 * The one placeholder vocabulary for a financial value that is not a number. Every amount on a
 * screen is in exactly one state: a value, a confirmed zero ("0.00"), or one of these. None of
 * them is ever rendered as 0, and none is "—", "Unavailable", "Not supplied" or "Not recorded".
 */
export const VALUE_STATE_LABELS = {
  /** Not loaded, not supplied, or not retained by the source. */
  unavailable: DEFAULT_FALLBACK,
  /** The figure has no meaning for this row (e.g. a basis the account is not on). */
  notApplicable: "n/a",
  /** The viewer is not permitted to read the figure. */
  restricted: "No access"
} as const;

/** Every spelling a missing value has had: the current "Not available" and the legacy "—" / "Unavailable". */
const UNAVAILABLE_LABEL_SPELLINGS = new Set<string>([DEFAULT_FALLBACK, "—", "Unavailable"]);

/**
 * True when a display label says the value is missing (or the label is empty). Compare rendered labels
 * with this rather than with a literal, so a check keeps working whichever spelling a producer uses.
 */
export function isUnavailableLabel(label: string | null | undefined): boolean {
  const text = label?.trim();
  return !text || UNAVAILABLE_LABEL_SPELLINGS.has(text);
}

export type FinancialValueState = "value" | "zero" | "unavailable" | "not-applicable" | "restricted";

/** The state of an amount: present, an exact zero, or missing. Missing is never zero. */
export function financialValueState(value: MoneyValue): FinancialValueState {
  const parsed = parseExactDecimal(value);
  if (!parsed) return "unavailable";
  return parsed.units === 0n ? "zero" : "value";
}

export interface CurrencyAmountFormatOptions extends Omit<MoneyFormatOptions, "currency" | "fallback"> {
  /**
   * Append the ISO code after the amount ("1,250.00 USD") instead of a symbol. Set it whenever
   * more than one currency is in scope on the screen, so "$" can never be read as the wrong dollar.
   */
  showCode?: boolean;
  /** @default VALUE_STATE_LABELS.unavailable */
  fallback?: string;
  /**
   * Abbreviate with one decimal for headline tiles, e.g. "€1.2M", "$3.4K", "512"; the currency's
   * own symbol is used, and an unknown currency renders the bare abbreviation ("1.2M").
   */
  compact?: boolean;
}

/**
 * Money with a required currency. A missing currency never becomes "$": the amount renders bare
 * ("1,250.00"), so an unknown-currency figure cannot be read as dollars. A missing amount renders
 * "Not available", never 0. Prefer this over `formatPrefixedCurrency`, which always prints "$".
 */
export function formatCurrencyAmount(value: MoneyValue, currency: string | null | undefined, options: CurrencyAmountFormatOptions = {}): string {
  const { showCode = false, fallback = VALUE_STATE_LABELS.unavailable, compact = false, ...moneyOptions } = options;
  const code = currency?.trim().toUpperCase() || null;
  if (compact) {
    const numeric = typeof value === "number" ? value : parseExactDecimal(value) ? Number(value) : null;
    if (!isRenderable(numeric)) return fallback;
    const prefix = moneyOptions.signed && numeric > 0 ? "+" : "";
    // Pin the minimum explicitly: Intl's default for compact currency differs between runtimes
    // (Node 22 prints "$10.0M", Node 24 "$10M"). One decimal for K/M/B, none below a thousand.
    const minimumFractionDigits = Math.abs(numeric) >= 1_000 ? 1 : 0;
    const amount = code && !showCode
      ? formatCurrency(numeric, { currency: code, notation: "compact", minimumFractionDigits, maximumFractionDigits: 1 })
      : formatNumber(numeric, { notation: "compact", minimumFractionDigits, maximumFractionDigits: 1 });
    return `${prefix}${amount}${code && showCode ? ` ${code}` : ""}`;
  }
  if (code && showCode) {
    const decimals = moneyOptions.decimals ?? (moneyOptions.context === "summary" ? 0 : screenCurrencyLayout(code).minorUnits);
    const amount = formatMoney(value, { ...moneyOptions, decimals, currency: null, fallback: "" });
    return amount ? `${amount} ${code}` : fallback;
  }
  return formatMoney(value, { ...moneyOptions, currency: code, fallback });
}

/** Tone of a signed P&L figure: gain, loss, or flat/unknown. */
export type PnlTone = "success" | "danger" | "default";

/** Green for a gain, red for a loss, neutral for zero or a missing value. */
export function pnlToneForValue(value: NullableNumber): PnlTone {
  if (!isRenderable(value) || value === 0) {
    return "default";
  }
  return value > 0 ? "success" : "danger";
}

export interface PnlFormatOptions {
  /** ISO 4217 code. @default "USD" */
  currency?: string;
  /** Fraction digits. @default 2; pass 0 for a headline figure. */
  decimals?: number;
  fallback?: string;
}

/**
 * The one signed P&L style: an explicit sign on every non-zero amount, thousands separators and
 * fixed decimals, e.g. "+$1,234.56" / "-$1,234.56" / "$0.00". Pair it with `pnlToneForValue` so
 * the sign and the color always agree.
 */
export function formatPnl(value: NullableNumber, options: PnlFormatOptions = {}): string {
  const { currency, decimals = 2, fallback } = options;
  return formatMoney(value, { context: "trading", signed: true, decimals, currency, fallback });
}

const PROFIT_AND_LOSS_SPELLING = /\bP(?:n|N|\/|\s?&\s?|\sand\s)L\b/g;

/**
 * Operator-facing spelling of financial terms in a label. Profit and loss is always "P&L", never
 * "PnL", "P/L" or "P & L", so a label that arrives from a read model or a fixture reads the same
 * as one written in a screen. Shared label seams (stat strip, metric card, record explorer) apply
 * it; identifiers and field names are not labels and are left alone.
 */
export function normalizeFinancialLabel(label: string): string {
  return label.replace(PROFIT_AND_LOSS_SPELLING, "P&L");
}

export interface QuantityFormatOptions {
  /** Maximum fraction digits (instrument precision). @default 4 */
  maxDecimals?: number;
  /** Minimum fraction digits. @default 0 */
  minDecimals?: number;
  signed?: boolean;
  fallback?: string;
}

/** Quantity or price at instrument precision, e.g. "1,250", "0.0125", "+12.5". */
export function formatQuantity(value: NullableNumber, options: QuantityFormatOptions = {}): string {
  const { maxDecimals = 4, minDecimals = 0, signed = false, fallback = DEFAULT_FALLBACK } = options;
  if (!isRenderable(value)) {
    return fallback;
  }

  const text = value.toLocaleString(FORMAT_LOCALE, { minimumFractionDigits: minDecimals, maximumFractionDigits: maxDecimals });
  return signed && value > 0 ? `+${text}` : text;
}

const UTC_MONTH_LABELS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"] as const;


// TIMESTAMPS: an instant renders as "Jun 30, 2026, 18:05 UTC" — month, day and year, a fixed
// 24-hour clock and the zone label — in the operator's display time zone (Settings > Preferences,
// "UTC" until they pick one). `formatTimestamp` is that format; `formatRelativeTime` is the "5m ago"
// form, and `<TimeText>` (components/ui/time-text) renders one with the other on hover.
export {
  COMMON_DISPLAY_TIME_ZONES,
  DEFAULT_DISPLAY_TIME_ZONE,
  getDisplayTimeZone,
  isValidTimeZone,
  setDisplayTimeZone,
  subscribeDisplayTimeZone
} from "@/lib/display-time-zone";

/** An instant as a formatter accepts it: a `Date`, epoch milliseconds, or an ISO datetime string. */
export type TimestampInput = Date | number | string;

function toDate(value: TimestampInput): Date {
  return value instanceof Date ? value : new Date(value);
}

/**
 * The finest clock unit a timestamp shows. "minute" is the default ("18:05"); "second" ("18:05:07")
 * is for audit and alert evidence; "millisecond" ("18:05:07.123") is for market-data ticks.
 */
export type TimestampPrecision = "minute" | "second" | "millisecond";

export interface TimestampFormatOptions {
  /** IANA zone to render in, overriding the operator's display zone, e.g. "UTC" for a UTC-defined label. */
  timeZone?: string;
  /** Finest clock unit shown; defaults to "minute". */
  precision?: TimestampPrecision;
}

const timestampFormatters = new Map<string, Intl.DateTimeFormat>();

function timestampFormatter(timeZone: string, precision: TimestampPrecision): Intl.DateTimeFormat {
  const key = `${timeZone}|${precision}`;
  let formatter = timestampFormatters.get(key);
  if (!formatter) {
    try {
      formatter = new Intl.DateTimeFormat(FORMAT_LOCALE, {
        timeZone,
        year: "numeric",
        month: "short",
        day: "numeric",
        hour: "2-digit",
        minute: "2-digit",
        ...(precision === "minute" ? {} : { second: "2-digit" as const }),
        ...(precision === "millisecond" ? { fractionalSecondDigits: 3 as const } : {}),
        hourCycle: "h23",
        timeZoneName: "short"
      });
    } catch {
      // An unknown zone (a stale preference from another runtime) reads in UTC rather than failing.
      return timestampFormatter(DEFAULT_DISPLAY_TIME_ZONE, precision);
    }
    timestampFormatters.set(key, formatter);
  }
  return formatter;
}

/**
 * The one timestamp format: "Jun 30, 2026, 18:05 UTC" in the operator's display time zone, e.g.
 * "Jun 30, 2026, 14:05 EDT" for America/New_York or "Jul 1, 2026, 03:05 GMT+9" for Asia/Tokyo.
 * The clock is always 24-hour and the year is never dropped: a ledger or evidence timestamp has to
 * be unambiguous. The zone label is the runtime's short name (an abbreviation where en-US has one,
 * else a GMT offset). `precision` adds seconds ("18:05:07 UTC") or milliseconds ("18:05:07.123 UTC")
 * to the same layout. An invalid date renders "Invalid Date", as `toLocaleString` does.
 */
export function formatTimestamp(value: TimestampInput, options: TimestampFormatOptions = {}): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) {
    return "Invalid Date";
  }
  const fields: Partial<Record<Intl.DateTimeFormatPartTypes, string>> = {};
  const precision = options.precision ?? "minute";
  for (const part of timestampFormatter(options.timeZone ?? getDisplayTimeZone(), precision).formatToParts(date)) {
    fields[part.type] = part.value;
  }
  const seconds = precision === "minute" ? "" : `:${fields.second}`;
  const fraction = precision === "millisecond" ? `.${fields.fractionalSecond}` : "";
  return `${fields.month} ${fields.day}, ${fields.year}, ${fields.hour}:${fields.minute}${seconds}${fraction} ${fields.timeZoneName}`;
}

/**
 * Timestamp fixed to UTC whatever the operator's display zone, e.g. "Jun 30, 2026, 18:05 UTC".
 * Only for labels defined on the UTC clock (a UTC cut-off, a column headed "UTC"); an
 * operator-facing time goes through `formatTimestamp`.
 */
export function formatUtcTimestamp(date: Date, options: Pick<TimestampFormatOptions, "precision"> = {}): string {
  return formatTimestamp(date, { ...options, timeZone: DEFAULT_DISPLAY_TIME_ZONE });
}

/**
 * A timestamp for a narrow cell or tile: "Jan 1 '26 00:00Z" in UTC, "Jan 1 '26 09:00 GMT+9" in
 * another display zone. It never wraps mid-value; pair it with the full `formatTimestamp` on hover
 * (`<TimeText display="compact">` does). The zone is always shown: "Z" for UTC, else the short name.
 */
export function formatCompactTimestamp(value: TimestampInput, options: Pick<TimestampFormatOptions, "timeZone"> = {}): string {
  const date = toDate(value);
  if (Number.isNaN(date.getTime())) {
    return "Invalid Date";
  }
  const fields: Partial<Record<Intl.DateTimeFormatPartTypes, string>> = {};
  for (const part of timestampFormatter(options.timeZone ?? getDisplayTimeZone(), "minute").formatToParts(date)) {
    fields[part.type] = part.value;
  }
  const zone = fields.timeZoneName === "UTC" ? "Z" : ` ${fields.timeZoneName}`;
  return `${fields.month} ${fields.day} '${(fields.year ?? "").slice(-2)} ${fields.hour}:${fields.minute}${zone}`;
}

const FULL_TIMESTAMP_LABEL = /^([A-Z][a-z]{2}) (\d{1,2}), (\d{4}), (\d{2}:\d{2})(?::\d{2}(?:\.\d{3})?)? (\S.*)$/;

/**
 * The compact form of text already produced by `formatTimestamp` ("Jan 1, 2026, 00:00 UTC" →
 * "Jan 1 '26 00:00Z"), for a tile or badge whose view model hands it a formatted string. Any other
 * text is returned unchanged, so it is safe on a value that is only sometimes a timestamp. Show
 * the original as the hover title.
 */
export function compactTimestampLabel(label: string): string {
  const match = FULL_TIMESTAMP_LABEL.exec(label.trim());
  if (!match) {
    return label;
  }
  const [, month, day, year, clock, zone] = match;
  return `${month} ${day} '${year.slice(-2)} ${clock}${zone === "UTC" ? "Z" : ` ${zone}`}`;
}

/**
 * Compact relative time from `now`, e.g. "30s ago", "5m ago", "36h ago", "3d ago", or "in 2h" for a
 * future instant. Hours run up to 48h and whole days up to 60d; an older past instant reads
 * "since May 8, 2026" so very old ages ("4643h ago", "195d ago") never appear. Pair it with the absolute
 * `formatTimestamp` (`<TimeText>` puts that in the hover title). An invalid date renders "Invalid Date".
 */
const RELATIVE_HOURS_LIMIT = 48;
const RELATIVE_DAYS_LIMIT = 60;

export function formatRelativeTime(value: TimestampInput, now: TimestampInput = Date.now()): string {
  const timestamp = toDate(value).getTime();
  const reference = toDate(now).getTime();
  if (Number.isNaN(timestamp) || Number.isNaN(reference)) {
    return "Invalid Date";
  }
  const diff = reference - timestamp;
  const seconds = Math.round(Math.abs(diff) / 1000);
  const minutes = Math.round(seconds / 60);
  const hours = Math.round(minutes / 60);
  const days = Math.floor(hours / 24);
  if (diff > 0 && hours >= RELATIVE_HOURS_LIMIT && days >= RELATIVE_DAYS_LIMIT) {
    return `since ${formatUtcDate(new Date(timestamp))}`;
  }
  const amount = seconds < 60 ? `${seconds}s` : minutes < 60 ? `${minutes}m` : hours < RELATIVE_HOURS_LIMIT ? `${hours}h` : `${days}d`;
  return diff < 0 && seconds > 0 ? `in ${amount}` : `${amount} ago`;
}

/** UTC calendar date with the year, e.g. "Jun 30, 2026". */
export function formatUtcDate(date: Date): string {
  return `${UTC_MONTH_LABELS[date.getUTCMonth()]} ${date.getUTCDate()}, ${date.getUTCFullYear()}`;
}

const MONTH_NAMES = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"] as const;

/** UTC calendar month with the year, e.g. "June 2026", for a period label. */
export function formatUtcMonthYear(date: Date): string {
  return `${MONTH_NAMES[date.getUTCMonth()]} ${date.getUTCFullYear()}`;
}

const dateTimeFormatters = new Map<string, Intl.DateTimeFormat>();

/** Precision for authoring a governed policy. The server refuses any other value for the currency. */
export function currencyMinorUnitPrecision(currency: string): number {
  return currencyMinorUnits(currency.trim());
}

/**
 * A date or time in a layout the fixed helpers above do not cover, through one pinned-locale
 * Intl.DateTimeFormat per option set, e.g. `formatDateTime(date, { month: "short", day: "numeric",
 * hour: "2-digit", minute: "2-digit", timeZone: "UTC" })`. Workstation times are shown in UTC, so
 * pass `timeZone: "UTC"`; without it the formatter falls back to the operator's local clock. An
 * invalid date renders "Invalid Date", as `toLocaleString` does.
 */
export function formatDateTime(date: Date, options: Intl.DateTimeFormatOptions): string {
  if (Number.isNaN(date.getTime())) {
    return "Invalid Date";
  }
  const key = JSON.stringify(options);
  let formatter = dateTimeFormatters.get(key);
  if (!formatter) {
    formatter = new Intl.DateTimeFormat(FORMAT_LOCALE, options);
    dateTimeFormatters.set(key, formatter);
  }
  return formatter.format(date);
}
