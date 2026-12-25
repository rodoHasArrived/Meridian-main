/**
 * Everyday questions and the pages that answer them, for the command palette. Page names and
 * keywords live in workstation-features.ts; this map only covers wording that shares no words with
 * them. A phrase matches when the query holds all of its words, in any order and any grammar.
 */
interface TaskWords {
  phrases: readonly string[];
  /** Feature ids from workstation-features.ts, best answer first. */
  featureIds: readonly string[];
}

export const WORKSTATION_TASK_WORDS: readonly TaskWords[] = [
  { phrases: ["portfolio change", "why change", "nav change", "today performance"], featureIds: ["portfolio-attribution", "portfolio-nav"] },
  { phrases: ["owe", "i pay", "payment due"], featureIds: ["portfolio-obligations", "portfolio-cash-ladder"] },
  { phrases: ["data good", "data stale", "data missing", "price stale"], featureIds: ["data-assurance", "data-providers"] },
  { phrases: ["connect broker", "connect account", "connect data"], featureIds: ["settings-providers", "settings-provider-setup", "portfolio-brokerage-sync"] },
  { phrases: ["close month", "month end", "close book", "close quarter", "close year"], featureIds: ["accounting-operations-continuity", "accounting-close-calendar"] },
  { phrases: ["compare backtest", "compare strategy", "which backtest"], featureIds: ["strategy-promotions"] },
  { phrases: ["could lose", "can lose", "might lose", "how lose", "worst day", "market fall"], featureIds: ["portfolio-loss-study", "portfolio-scenario", "trading-risk"] },
  { phrases: ["reconcile"], featureIds: ["accounting-reconciliation", "accounting-statement-import"] },
  { phrases: ["blocked", "need attention", "do next", "do today"], featureIds: ["operational-readiness", "today", "accounting-exceptions"] },
  { phrases: ["number from", "where number", "source number", "prove number", "number wrong"], featureIds: ["reporting-evidence", "reporting-operations-record"] },
  { phrases: ["margin call", "cost borrow"], featureIds: ["accounting-margin-control"] }
];

const SYNONYMS: Readonly<Record<string, string>> = {
  accurate: "good", backtests: "backtest", balance: "number", blocker: "blocked", blocking: "blocked",
  brokerage: "broker", brokers: "broker", changed: "change", clean: "good", correct: "good", debt: "owe",
  dropped: "change", drop: "change", fell: "change", figure: "number", figures: "number", finish: "close",
  fresh: "good", holdings: "portfolio", investments: "portfolio", late: "stale", link: "connect", losing: "lose", loss: "lose",
  losses: "lose", monthly: "month", move: "change", moved: "change", needs: "need", old: "stale", owed: "owe",
  owing: "owe", periods: "month", period: "month", quality: "good", reliable: "good", right: "good", runs: "backtest",
  simulation: "backtest", simulations: "backtest", stuck: "blocked", total: "number", trust: "good",
  usable: "good", value: "number", vs: "compare", versus: "compare", waiting: "blocked"
};

/** Endings only, so "reconciling", "closes" and "connected" meet the phrase's plain form. */
function plainWord(word: string): string {
  const known = SYNONYMS[word];
  if (known) return known;
  for (const [ending, replacements] of [["ing", ["", "e"]], ["ed", ["", "e"]], ["es", ["", "e"]], ["s", [""]]] as const) {
    if (!word.endsWith(ending)) continue;
    const stem = word.slice(0, -ending.length);
    const plain = replacements.map((suffix) => stem + suffix).find((candidate) => PHRASE_WORDS.has(candidate) || candidate in SYNONYMS);
    if (plain) return SYNONYMS[plain] ?? plain;
  }
  return word;
}

const PHRASES = WORKSTATION_TASK_WORDS.flatMap(({ phrases, featureIds }) =>
  phrases.map((phrase) => ({ words: phrase.split(" "), featureIds })));
const PHRASE_WORDS = new Set(PHRASES.flatMap(({ words }) => words));

/** Pages that answer the question, most specific phrase first; empty when nothing here applies. */
export function findTaskFeatureIds(query: string): string[] {
  const words = new Set(query.toLowerCase().replace(/['’]/g, "").split(/[^a-z0-9]+/).filter(Boolean).map(plainWord));
  return [...new Set(PHRASES
    .filter((phrase) => phrase.words.every((word) => words.has(word)))
    .sort((left, right) => right.words.length - left.words.length)
    .flatMap((phrase) => phrase.featureIds))];
}
