/**
 * Operator-facing copy for the Strategy Builder that must read the same in the header, the
 * backtest panel and the tests.
 */

/** A builder backtest replays stored bars in memory: it records no run and authorizes nothing. */
export const RESEARCH_BACKTEST_NOTICE =
  "This is a research backtest. It replays stored daily bars through the definition, records no run, and grants no authority to trade, paper trade, or promote the strategy.";

export const DISCARD_CHANGES_PROMPT = "Discard the unsaved changes to this definition?";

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

export const STUDY_SETTINGS_INVALID = "Fix the backtest settings above first: the study reuses them.";

export const STUDY_STALE_TITLE = "These results are from an earlier version of the definition";

export const COMBINATION_STALE_DETAIL = "The definition, the backtest settings, the sleeves or their capital have changed since this combination ran. Run it again to see results for what is entered now.";

export const PERIOD_STALE_DETAIL = "The definition, the backtest settings or the period have changed since this study ran. Run it again to see results for what is entered now.";

export const STUDY_STALE_DETAIL = "The definition has changed since this study ran. Run it again to see results for what is in the editor now.";

export const USE_STORED_DIVIDENDS_HINT =
  "An instrument with no Security Master dividends and no cash events entered here takes its imported dividend history, when one is recorded below.";

export const DIVIDEND_IMPORT_REPLACES_NOTE =
  "An import replaces the symbol's whole history; nothing is merged. Histories are shared by everyone using this data store.";

export const DIVIDEND_CSV_FORMAT_NOTE =
  "The CSV needs a date column (Date or Ex-Date) and an amount-per-share column (Dividend, Dividends or Amount), or the two in that order with no header row.";

export const DIVIDEND_SYMBOL_RULE = "The symbol must start with a letter and hold only letters, digits, hyphens and dots (at most 32).";
