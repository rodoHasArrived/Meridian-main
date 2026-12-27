/**
 * Operator-facing copy for the Strategy Builder that must read the same in the header, the
 * backtest panel and the tests.
 */

/** A builder backtest replays stored bars in memory: it records no run and authorizes nothing. */
export const RESEARCH_BACKTEST_NOTICE =
  "This is a research backtest. It replays stored daily bars through the definition, records no run, and grants no authority to trade, paper trade, or promote the strategy.";

export const DISCARD_CHANGES_CONFIRMATION = {
  title: "Discard the unsaved changes to this definition?",
  consequence: "The editor will show the other definition. Changes you have not saved will be lost.",
  confirmLabel: "Discard changes",
  destructive: true
} as const;

export const CONFLICT_TITLE = "This definition changed elsewhere";

export const CONFLICT_DETAIL =
  "Someone saved a newer revision after you opened it, so your save was not applied and nothing was overwritten. Reload the latest revision, or keep your edits by saving them as a new definition.";

export const CONFLICT_GONE_DETAIL =
  "The saved definition no longer exists, so your save was not applied. Keep your edits by saving them as a new definition.";

export const ID_TAKEN_TITLE = "That identifier is already in use";

export const ID_TAKEN_DETAIL =
  "A saved definition already has this identifier, so nothing was overwritten. Choose a different identifier with Save as, or open the saved definition and edit it.";

export const NO_EXPRESSION_FOCUS_HINT = "Click into an expression field first, then choose an entry to insert it at the cursor.";

export const DEFINITION_ID_RULE = "Use lower-case letters, digits and hyphens, at most 64 characters.";

export const SECURITY_MASTER_UNAVAILABLE_TITLE = "The Security Master is not available";

export const SECURITY_MASTER_UNAVAILABLE_DETAIL =
  "Instruments are not being checked against it, and no recorded terms or dividends are available. Expressions that read recorded values have nothing to read, and a backtest applies only the cash events you enter.";

/** Studies rerun the same research backtest many times; like it, they record nothing. */
export const RESEARCH_STUDIES_NOTICE =
  "Studies rerun the research backtest above many times with the same window, cash, costs and cash events. They record no run and grant no authority to trade, paper trade, or promote the strategy.";

export const STUDY_RUNNING_BLOCKER = "Wait for the study to finish. Studies run many backtests and can take a while.";

export const STUDY_RUNNING_STATUS = "The study is running. It reruns the backtest many times, so it can take a while; the page can be left open.";

export const BACKGROUND_START_HINT =
  "Run in background: you can leave this page. The study keeps running while the host is running, and reads the stored bars from when it starts. Bars replaced while it runs can affect it unless you use a sealed working set.";

export const BACKGROUND_RESULT_NOTICE =
  "Kept here for reference. It is not recorded evidence and gives no authority to trade. Recording evidence runs the study again.";

export const BACKGROUND_NOT_ACCEPTING =
  "This host is not running background studies right now, so none can be started or cancelled here.";

export const STUDY_SETTINGS_INVALID = "Fix the backtest settings above first: the study reuses them.";

export const STUDY_STALE_TITLE = "These results are from an earlier version of the definition";

export const COMBINATION_STALE_DETAIL = "The definition, the backtest settings, the sleeves or their capital have changed since this combination ran. Run it again to see results for what is entered now.";

export const PERIOD_STALE_DETAIL = "The definition, the backtest settings or the period have changed since this study ran. Run it again to see results for what is entered now.";

export const PLACEBO_STALE_DETAIL = "The definition, the backtest settings, the number of draws or the seed have changed since this comparison ran. Run it again to see results for what is entered now.";

export const PLACEBO_RUNNING_STATUS = "The comparison is running. It runs the backtest once and then draws the random entry dates; the page can be left open.";

export const PLACEBO_LIMITS =
  "This describes the timing of past trades in this sample only. It ignores costs, capital limits and overlapping positions, treats trades as independent, "
  + "and does not correct for how many rule variants were tried: use the sweep's selection evidence for that. It is not a forecast and gives no authority to trade.";

export const STUDY_STALE_DETAIL = "The definition has changed since this study ran. Run it again to see results for what is in the editor now.";

export const USE_STORED_DIVIDENDS_HINT =
  "An instrument with no Security Master dividends and no cash events entered here takes its imported dividend history, when one is recorded below.";

export const DIVIDEND_IMPORT_REPLACES_NOTE =
  "An import replaces the symbol's whole history; nothing is merged. Histories are shared by everyone using this data store.";

export const DIVIDEND_CSV_FORMAT_NOTE =
  "The CSV needs a date column (Date or Ex-Date) and an amount-per-share column (Dividend, Dividends or Amount), or the two in that order with no header row.";

export const DIVIDEND_SYMBOL_RULE = "The symbol must start with a letter and hold only letters, digits, hyphens and dots (at most 32).";

export const BALANCE_LEGS_HINT =
  "Buy legs are placed only as the sell legs fill, and are sized by what those sells raised, so a thin sell leg limits the whole trade.";

export const REGIME_SERIES_HINT =
  "Optional. Trades entered while this series was above zero are reported apart from those entered while it was not.";

/** Scans replay the same definition over other instruments; like a backtest, they record nothing. */
export const RESEARCH_SCANS_NOTICE =
  "Scans try the definition being edited on other instruments. They replay stored daily bars, place no orders, and grant no authority to trade, paper trade, or promote the strategy.";

export const SCAN_RUNNING_STATUS = "The scan is running. It replays every candidate, so it can take a while; the page can be left open.";

export const SCAN_SETTINGS_INVALID = "Fix the backtest settings above first: the universe scan reuses them.";

export const SCAN_STALE_TITLE = "These results are from an earlier version of the definition";

export const SCAN_STALE_DETAIL = "The definition has changed since this scan ran. Run it again to see results for what is in the editor now.";

export const SAVED_SCANS_NOTE =
  "A saved scan keeps the definition, the universe and the lookback as they were when it was saved. It runs only when you run it here; each run is compared with the one before.";

export const SAVED_SCAN_FIRST_RUN =
  "There is no earlier run to compare with, so every signal below counts as new.";

export const OFFLINE_DRAFTS_NOTICE =
  "Changes are kept on this browser as you make them; edits to the JSON text are kept once you apply them. Checking, saving and backtesting need the host. When it returns your drafts sync, but none is saved over a definition until you choose Save.";

export const EXPRESSION_SEMANTICS_LEGACY_DETAIL =
  "builder-v1: the original builder rules. Arithmetic is in double precision, any non-zero number counts as true, and a known answer on either side of && or || decides it. Saved research on this definition was computed under these rules.";

export const EXPRESSION_SEMANTICS_ALIGNED_DETAIL =
  "aligned-v2: the Strategy Designer's rules for everything the two share. Arithmetic is decimal, a number is not a condition, and && and || read left to right, so a missing left side makes the result missing. Exponent literals, true/false and function calls are builder-only and are flagged as not portable.";

export const EXPRESSION_SEMANTICS_UPGRADE_HINT =
  "Upgrading changes how the expressions are evaluated, so saving it creates a new revision with its own research history; the builder-v1 revision's results stay as they were. Validate after upgrading: a number used as a condition must become a comparison such as X.traded == 1. A halt or exit written as a || b no longer fires on a day a is missing, even when b is true; validation warns about each one, the run journals those days as Gate unavailable, and coalesce(a, false) || b restores the old firing.";
