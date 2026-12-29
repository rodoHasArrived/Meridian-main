// Loads what each panel shows. Every loader takes only the context that is in force for its panel and
// returns plain content, so one frame renders every panel type.
//
// A loader never widens its scope: no context value is guessed, defaulted to another record, or
// swapped for a current one when an as-of date is set.
import type { ApiRequestOptions } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { getAccountBalanceHistory } from "@/lib/api/account-balance-history.api";
import { getHistoricalBars } from "@/lib/api/market-data.api";
import { getObligationAgenda } from "@/lib/api/obligation-agenda.api";
import {
  MAX_SECURITY_CHANGES,
  getRetainedRuns,
  getRiskRuleStatuses,
  getSecurityChanges,
  getSecurityDefinitionRecord,
  getSecurityFieldSources,
  getSecurityTermsAsOf,
  type SecurityDefinitionRecord
} from "@/lib/api/panel-workspace.api";
import { getNavTrend } from "@/lib/api/period-comparison.api";
import { getBrokerageHouseholdPortfolio } from "@/lib/api/provider-management.api";
import { getResearchWorkingSets } from "@/lib/api/research-working-sets.api";
import { getCorporateActions, searchSecurities } from "@/lib/api/security-master.api";
import { getReconciliationBreakQueue } from "@/lib/api/statement-connectors.api";
import { getRunEquityCurve } from "@/lib/api/trading-strategy.api";
import { VALUE_STATE_LABELS, formatCurrencyAmount, formatNumber as formatSharedNumber, formatQuantity, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import { identityKey } from "./context";
import type { ContextDimension, ContextValues } from "./model";

export interface PanelColumn {
  id: string;
  label: string;
  numeric?: boolean;
}

export interface PanelRow {
  id: string;
  cells: Record<string, string>;
  /** What choosing this row publishes to the panel's linked group. */
  selection?: ContextValues;
}

export interface PanelFact {
  label: string;
  value: string;
}

export interface PanelContent {
  /** Which moment and scope the content describes, printed on the panel. */
  basis: string;
  facts?: PanelFact[];
  series?: { label: string; dates: string[]; values: number[]; format: "price" | "amount" };
  table?: { label: string; columns: PanelColumn[]; rows: PanelRow[]; empty: string };
  /** Limits on completeness the reader needs to know. */
  notes: string[];
  /** Where the content came from. */
  evidence: PanelFact[];
}

/** The record a panel's context names no longer exists for this user. */
export class StaleIdentityError extends Error {
  constructor(readonly key: string, message: string) {
    super(message);
    this.name = "StaleIdentityError";
  }
}

export interface LoadRequest {
  values: ContextValues;
  /** Search text, for panels that find records. */
  query: string;
  /** Today's date (UTC). */
  today: string;
  signal: AbortSignal;
}

type Loader = (request: LoadRequest, options: ApiRequestOptions) => Promise<PanelContent>;

const RECENT_RUNS = 200;
/** The most the host returns. It keeps the oldest bars, so a range is never asked for that could exceed it. */
const MAX_DAILY_BARS = 5_000;
const DAY_MINUTES = 1_440;
const NONE = VALUE_STATE_LABELS.unavailable;

const loaders: Record<string, Loader> = {
  "instrument-finder": async ({ query }, options) => {
    const text = query.trim();
    if (text.length < 2) {
      return { basis: "Current records", notes: ["Type at least two characters of a name, ticker, CUSIP or ISIN."], evidence: [] };
    }
    const results = await searchSecurities(text, 25, true, options);
    return {
      basis: "Current records",
      table: {
        label: "Matching instruments",
        columns: [column("name", "Name"), column("identifier", "Identifier"), column("assetClass", "Asset class"), column("currency", "Currency")],
        rows: results.map((entry) => {
          const { primaryIdentifierKind: kind, primaryIdentifierValue: value, assetClass } = entry.classification;
          return {
            id: entry.securityId,
            cells: { name: entry.displayName, identifier: value ?? NONE, assetClass, currency: entry.economicDefinition.currency || NONE },
            selection: {
              instrument: {
                id: entry.securityId.toLowerCase(),
                label: entry.displayName,
                ...(kind?.toLowerCase() === "ticker" && value ? { symbol: value } : {})
              }
            }
          };
        }),
        empty: `No active instrument matches "${text}".`
      },
      notes: results.length === 25 ? ["Only the first 25 matches are listed. Add more of the name to narrow them."] : [],
      evidence: [fact("Source", "Security Master")]
    };
  },

  "price-history": async ({ values, today }, options) => {
    const instrument = values.instrument!;
    // The ticker is read from the record each time. A saved label can be out of date.
    const definition = await readDefinition(instrument.id, options);
    const last = values.asOf ?? today;
    const to = values.dateRange && values.dateRange.to < last ? values.dateRange.to : last;
    const asked = values.dateRange?.from ?? addDays(to, -365);
    const earliest = addDays(to, 1 - MAX_DAILY_BARS);
    const from = asked < earliest ? earliest : asked;
    const ticker = tickerOn(definition, to);
    if (!ticker) {
      return { basis: "No price series", notes: [`This instrument has no single ticker recorded for ${to}, so stored prices cannot be looked up.`], evidence: [] };
    }
    const response = await getHistoricalBars(ticker.value, { intervalMinutes: DAY_MINUTES, from, to, maxBars: MAX_DAILY_BARS }, options);
    // Figures outside the stated range are never shown, whatever the host returns.
    const bars = response.bars.filter((bar) => bar.start.slice(0, 10) >= from && bar.start.slice(0, 10) <= to);
    const latest = bars.at(-1);
    return {
      basis: `${ticker.value}, ${from} to ${to}`,
      facts: latest ? [
        fact("Last close", formatPrice(latest.close)),
        fact("Last bar", latest.start.slice(0, 10)),
        fact("High", formatPrice(bars.reduce((most, bar) => Math.max(most, bar.high), latest.high))),
        fact("Low", formatPrice(bars.reduce((least, bar) => Math.min(least, bar.low), latest.low)))
      ] : undefined,
      series: bars.length > 1
        ? { label: `${ticker.value} daily close`, dates: bars.map((bar) => bar.start.slice(0, 10)), values: bars.map((bar) => bar.close), format: "price" }
        : undefined,
      notes: [
        ...(bars.length === 0 ? [response.message ?? `No stored prices for ${ticker.value} in this range.`] : []),
        ...(response.isPartial ? ["Some stored files could not be read, so bars may be missing."] : []),
        ...(from > asked ? [`Prices before ${from} are left out. Choose a range that ends earlier to see them.`] : []),
        ...(ticker.since && ticker.since > from ? [`${ticker.value} is recorded for this instrument from ${ticker.since}. Earlier prices are whatever was stored under that ticker.`] : [])
      ],
      evidence: [
        fact("Bars", String(response.totalBars)),
        fact("Stored files read", `${response.filesProcessed} of ${response.totalFiles}`),
        fact("Sources", response.sources.length ? response.sources.join(", ") : NONE)
      ]
    };
  },

  "contract-terms": async ({ values }, options) => {
    const terms = await readTerms(values, options);
    if (!terms) return nothingRecorded(values, "terms");
    const { definition } = terms;
    return {
      basis: terms.basis,
      facts: [
        fact("Name", definition.displayName),
        fact("Type", definition.typeName || definition.assetClass),
        fact("Currency", definition.currency || NONE),
        fact("Status", String(definition.status)),
        ...identifierFacts(definition),
        ...flattenTerms(definition.economicTerms)
      ],
      notes: [],
      evidence: terms.evidence
    };
  },

  "issuer-profile": async ({ values }, options) => {
    const terms = await readTerms(values, options);
    if (!terms) return nothingRecorded(values, "issuer details");
    const { definition } = terms;
    const issuer = readFirstText(["issuerName", "institutionName", "borrower"], definition.commonTerms, definition.economicTerms);
    return {
      basis: terms.basis,
      facts: [
        fact("Issuer", issuer ?? NONE),
        fact("Issuer type", definition.issuerType ?? NONE),
        fact("Country of risk", definition.riskCountry ?? NONE),
        ...flattenTerms(definition.classification),
        ...flattenTerms(definition.commonTerms).filter((entry) => entry.label !== "Issuer name")
      ],
      notes: issuer ? [] : ["The record does not name an issuer."],
      evidence: terms.evidence
    };
  },

  "financial-events": async ({ values }, options) => {
    const instrument = values.instrument!;
    const range = values.dateRange;
    const events = await withStale("instrument", values, () => getCorporateActions(instrument.id, authoritative(options)));
    const shown = events
      .filter((event) => !range || (event.exDate.slice(0, 10) >= range.from && event.exDate.slice(0, 10) <= range.to))
      .sort((left, right) => right.exDate.localeCompare(left.exDate));
    return {
      basis: range ? `Ex-dates ${range.from} to ${range.to}, as recorded now` : "All recorded events, as recorded now",
      table: {
        label: "Financial events",
        columns: [column("event", "Event"), column("exDate", "Ex-date"), column("payDate", "Pay date"), column("detail", "Detail"), column("state", "State")],
        rows: shown.map((event) => ({
          id: event.corpActId,
          cells: {
            event: humanize(event.eventType),
            exDate: event.exDate.slice(0, 10),
            payDate: event.payDate?.slice(0, 10) ?? NONE,
            detail: describeEvent(event),
            state: event.lifecycleState ? humanize(event.lifecycleState) : NONE
          }
        })),
        empty: range ? "No events with an ex-date in this range." : "No events are recorded for this instrument."
      },
      notes: [],
      evidence: [fact("Source", "Security Master corporate actions"), fact("Recorded events", String(events.length))]
    };
  },

  "source-evidence": async ({ values }, options) => {
    const instrument = values.instrument!;
    const cutoff = values.asOf ? endOfDay(values.asOf) : null;
    const [changes, sources] = await Promise.all([
      withStale("instrument", values, () => getSecurityChanges(instrument.id, options)),
      // Field sources describe the record now, so they are not read for an earlier date.
      cutoff ? Promise.resolve([]) : getSecurityFieldSources(instrument.id, options).catch((error: unknown) => {
        if (isApiError(error)) return null;
        throw error;
      })
    ]);
    const known = changes.filter((change) => !cutoff || Date.parse(change.eventTimestamp) <= Date.parse(cutoff));
    return {
      basis: values.asOf ? `Changes recorded by the end of ${values.asOf} (UTC)` : "Every recorded change",
      facts: (sources ?? []).slice(0, 12).map((source) => fact(humanize(source.fieldPath.split(".").at(-1) ?? source.fieldPath), `${source.sourceSystem}, recorded ${source.recordedAt.slice(0, 10)}`)),
      table: {
        label: "Recorded changes",
        columns: [column("change", "Change"), column("recorded", "Recorded (UTC)"), column("by", "By"), column("version", "Version", true)],
        rows: [...known].reverse().map((change) => ({
          id: String(change.streamVersion),
          cells: {
            change: humanize(change.eventType),
            recorded: formatUtc(change.eventTimestamp),
            by: change.actor || NONE,
            version: String(change.streamVersion)
          }
        })),
        empty: "Nothing had been recorded for this instrument by then."
      },
      notes: [
        ...(sources === null ? ["Field sources could not be read."] : []),
        ...(sources && sources.length > 12 ? [`12 of ${sources.length} field sources are listed. Open the instrument record for the rest.`] : []),
        ...(changes.length >= MAX_SECURITY_CHANGES ? [`Only the first ${MAX_SECURITY_CHANGES} changes are available here, so later ones may be missing.`] : [])
      ],
      evidence: [fact("Source", "Security Master change history")]
    };
  },

  "strategy-runs": async ({ values }, options) => {
    const runs = await getRetainedRuns(RECENT_RUNS, options);
    const account = values.account?.id;
    const shown = runs.filter((run) => !account || run.fundAccountId?.toLowerCase() === account);
    return {
      basis: values.account ? `Runs booked to ${values.account.label}` : "Runs in every account you may read",
      table: {
        label: "Strategy runs",
        columns: [column("strategy", "Strategy"), column("mode", "Mode"), column("status", "Status"), column("started", "Started (UTC)"), column("return", "Total return", true)],
        rows: shown.map((run) => ({
          id: run.runId,
          cells: {
            strategy: run.strategyName,
            mode: humanize(run.mode),
            status: humanize(run.status),
            started: formatUtc(run.startedAt),
            return: formatRatioAsPercent(run.totalReturn)
          },
          selection: { strategy: { id: run.strategyId, label: `${run.strategyName}, started ${run.startedAt.slice(0, 10)}`, runId: run.runId } }
        })),
        empty: values.account ? "No retained runs for this account." : "No retained runs."
      },
      notes: runs.length >= RECENT_RUNS ? [`Only the ${RECENT_RUNS} most recent runs were checked.`] : [],
      evidence: [fact("Source", "Retained run history")]
    };
  },

  "run-performance": async ({ values, signal }) => {
    const strategy = values.strategy!;
    if (!strategy.runId) {
      return { basis: strategy.label, notes: ["Choose one run of this strategy to see its performance."], evidence: [] };
    }
    const curve = await withStale("strategy", values, () => getRunEquityCurve(strategy.runId!, signal));
    const range = values.dateRange;
    const points = curve.points.filter((point) => !range || (point.date.slice(0, 10) >= range.from && point.date.slice(0, 10) <= range.to));
    return {
      basis: range ? `Curve ${range.from} to ${range.to}; statistics cover the whole run` : "Whole run",
      facts: [
        fact("Final equity", formatNumber(curve.finalEquity)),
        fact("Initial equity", formatNumber(curve.initialEquity)),
        fact("Largest drawdown", formatRatioAsPercent(curve.maxDrawdownPercent)),
        fact("Sharpe ratio", formatNumber(curve.sharpeRatio)),
        fact("Sortino ratio", formatNumber(curve.sortinoRatio))
      ],
      series: points.length > 1
        ? { label: "Run equity", dates: points.map((point) => point.date.slice(0, 10)), values: points.map((point) => point.totalEquity), format: "amount" }
        : undefined,
      notes: [
        ...(points.length < 2 ? ["There are not enough points in this range to draw a curve."] : []),
        ...(curve.sharpeMethodology ? [curve.sharpeMethodology] : [])
      ],
      evidence: [fact("Run", strategy.runId), fact("Points", String(curve.points.length))]
    };
  },

  "research-datasets": async (_request, options) => {
    const listing = await getResearchWorkingSets(authoritative(options));
    return {
      basis: "Sealed working sets on this host",
      table: {
        label: "Research datasets",
        columns: [column("name", "Name"), column("range", "Range"), column("symbols", "Symbols", true), column("coverage", "Weekdays covered", true), column("state", "State")],
        rows: listing.workingSets.map((set) => ({
          id: set.workingSetId,
          cells: {
            name: set.name,
            range: `${set.from} to ${set.to}`,
            symbols: String(set.symbols.length),
            coverage: `${set.coveredWeekdays} of ${set.expectedWeekdays}`,
            state: set.isActive ? "Active" : "Retired"
          },
          selection: { dataset: { id: set.workingSetId, label: set.name, identity: set.datasetIdentity } }
        })),
        empty: "No datasets have been sealed on this host."
      },
      notes: listing.complete ? [] : [`${pluralizeCount(listing.problems.length, "working-set file")} could not be read, so this list is incomplete.`],
      evidence: [fact("Source", "Research working sets")]
    };
  },

  "dataset-evidence": async ({ values }, options) => {
    const dataset = values.dataset!;
    const listing = await getResearchWorkingSets(authoritative(options));
    const set = listing.workingSets.find((entry) => entry.workingSetId === dataset.id);
    if (!set) {
      if (!listing.complete) throw new Error("Some working-set files could not be read, so this dataset cannot be confirmed.");
      throw new StaleIdentityError(identityKey("dataset", dataset)!, "This dataset is no longer on this host.");
    }
    return {
      basis: `Sealed ${formatUtc(set.sealedAtUtc)} UTC`,
      facts: [
        fact("Name", set.name),
        fact("Purpose", set.purpose ?? NONE),
        fact("Range", `${set.from} to ${set.to}`),
        fact("Symbols", set.symbols.join(", ") || NONE),
        fact("Event types", set.eventTypes.join(", ") || NONE),
        fact("Weekdays covered", `${set.coveredWeekdays} of ${set.expectedWeekdays}`),
        fact("State", set.isActive ? "Active" : `Retired${set.retireReason ? `: ${set.retireReason}` : ""}`)
      ],
      notes: [
        ...(dataset.identity && dataset.identity !== set.datasetIdentity ? ["The contents changed since this workspace was saved."] : []),
        ...(set.coveredWeekdays < set.expectedWeekdays ? ["Some weekdays in the range have no stored data."] : [])
      ],
      evidence: [
        fact("Dataset identity", set.datasetIdentity),
        fact("Stored files", String(set.partitionCount)),
        fact("Sources", set.sources.join(", ") || NONE),
        fact("Sealed by", set.sealedBy)
      ]
    };
  },

  "account-positions": async ({ values }, options) => {
    const account = values.account!;
    const portfolio = await getBrokerageHouseholdPortfolio("", { ...authoritative(options), fundAccountId: account.id });
    const positions = portfolio.positions.filter((position) => position.fundAccountId.toLowerCase() === account.id);
    const links = portfolio.accounts.filter((entry) => entry.fundAccountId.toLowerCase() === account.id);
    return {
      // The response's own time is when it was read, not when the broker was. The oldest sync is the honest date.
      basis: links[0]?.comparisonAsOf ? `Read-only comparison of ${formatUtc(links[0].comparisonAsOf)} UTC`
        : links.length > 0 ? `Broker sync of ${formatUtc(links.map((entry) => entry.syncedAt).sort()[0])} UTC` : "No broker sync",
      table: {
        label: `Positions in ${account.label}`,
        columns: [column("symbol", "Symbol"), column("quantity", "Quantity", true), column("price", "Price", true), column("value", "Market value", true), column("pnl", "Unrealized P&L", true)],
        rows: positions.map((position, index) => ({
          id: position.positionId ?? `${position.symbol}-${index}`,
          cells: {
            symbol: position.symbol,
            quantity: formatQuantity(position.quantity),
            price: formatCurrencyAmount(position.marketPrice, position.currency),
            value: formatCurrencyAmount(position.marketValue, position.currency),
            pnl: formatCurrencyAmount(position.unrealizedPnl, position.currency)
          },
          // Only a position matched to a Security Master record can be linked. A ticker is not an identity.
          ...(position.security ? {
            selection: { instrument: { id: position.security.securityId.toLowerCase(), label: position.security.displayName, symbol: position.symbol } }
          } : {})
        })),
        empty: links.some(link => link.comparisonAsOf || link.health === "Failed") ? "No positions available in this report."
          : links.length > 0 ? "The account holds no positions." : "No broker sync is available for this account."
      },
      notes: [
        ...links.filter((entry) => entry.health !== "Healthy").map((entry) => `The ${humanize(entry.providerId)} sync is ${humanize(entry.health).toLowerCase()}. These positions may be out of date.`),
        ...(links.length > 0 ? portfolio.warnings : []),
        ...links.flatMap((entry) => entry.warnings),
        ...(positions.some((position) => !position.security) ? ["Positions without a Security Master match cannot be opened in linked panels."] : [])
      ],
      evidence: links.map((entry) => fact(`${humanize(entry.providerId)} ${entry.comparisonAsOf ? "comparison" : "synced"}`, `${formatUtc(entry.comparisonAsOf ?? entry.syncedAt)} UTC`))
    };
  },

  "account-balances": async ({ values }, options) => {
    const account = values.account!;
    const history = await withStale("account", values, () => getAccountBalanceHistory(account.id, options));
    const range = values.dateRange;
    const cutoff = values.asOf ? Date.parse(endOfDay(values.asOf)) : null;
    // With an as-of date, both the balance date and the moment it was recorded must have passed.
    const points = history.points.filter((point) =>
      (!range || (point.asOfDate >= range.from && point.asOfDate <= range.to))
      && (cutoff === null || (point.asOfDate <= values.asOf! && Date.parse(point.recordedAtUtc) <= cutoff)));
    return {
      basis: values.asOf ? `Balances recorded by the end of ${values.asOf} (UTC)` : "Recorded balances",
      table: {
        label: `Balances for ${account.label}`,
        columns: [column("date", "Balance date"), column("cash", "Cash", true), column("securities", "Securities", true), column("source", "Source"), column("recorded", "Recorded (UTC)")],
        rows: [...points].sort((left, right) => right.asOfDate.localeCompare(left.asOfDate) || right.recordedAtUtc.localeCompare(left.recordedAtUtc)).map((point) => ({
          id: point.snapshotId,
          cells: {
            date: point.asOfDate,
            cash: formatCurrencyAmount(point.cashBalance, point.currency),
            securities: formatCurrencyAmount(point.securitiesMarketValue, point.currency),
            source: point.source,
            recorded: formatUtc(point.recordedAtUtc)
          }
        })),
        empty: "No balances were recorded in this scope."
      },
      notes: history.isTruncated ? ["Older balances exist but are not included."] : [],
      evidence: [fact("Source", "Retained account balances"), fact("Read", `${formatUtc(history.asOfUtc)} UTC`)]
    };
  },

  "nav-trend": async ({ values }, options) => {
    const portfolio = values.portfolio!;
    const trend = await getNavTrend({ fundProfileId: portfolio.id, months: 12, ...(values.asOf ? { asOf: endOfDay(values.asOf) } : {}) }, options);
    const latest = trend.points.at(-1);
    return {
      basis: values.asOf ? `Month-ends up to ${values.asOf}, as posted now` : "Month-ends up to now",
      facts: latest ? [fact(`NAV on ${latest.asOf.slice(0, 10)}`, formatCurrencyAmount(latest.totalNav, trend.currency))] : undefined,
      series: trend.points.length > 1
        ? { label: `NAV, ${trend.currency}`, dates: trend.points.map((point) => point.asOf.slice(0, 10)), values: trend.points.map((point) => Number(point.totalNav)), format: "amount" }
        : undefined,
      table: {
        label: `NAV for ${portfolio.label}`,
        columns: [column("date", "As of"), column("nav", "NAV", true)],
        rows: [...trend.points].reverse().map((point) => ({
          id: point.asOf, cells: { date: point.asOf.slice(0, 10), nav: formatCurrencyAmount(point.totalNav, trend.currency) }
        })),
        empty: "The ledger has no NAV for this fund in the period."
      },
      notes: trend.notes,
      evidence: [fact("Source", "Posted ledger"), fact("Generated", `${formatUtc(trend.generatedAt)} UTC`)]
    };
  },

  "risk-controls": async (_request, options) => {
    const rules = await getRiskRuleStatuses(options);
    return {
      basis: "Every rule on this installation, now",
      table: {
        label: "Risk controls",
        columns: [column("rule", "Rule"), column("state", "State"), column("current", "Current"), column("limit", "Limit"), column("used", "Used", true)],
        rows: [...rules].sort((left, right) => Number(right.isBreached) - Number(left.isBreached)).map((rule) => ({
          id: rule.ruleName,
          cells: {
            rule: humanize(rule.ruleName),
            state: rule.isBreached ? "Breached" : rule.state,
            current: rule.currentValue || NONE,
            limit: rule.threshold || NONE,
            used: rule.utilizationPercent == null ? NONE : `${formatNumber(rule.utilizationPercent)}%`
          }
        })),
        empty: "No risk rules are reporting."
      },
      notes: rules.filter((rule) => rule.isBreached).map((rule) => `${humanize(rule.ruleName)}: ${rule.summary}`),
      evidence: [fact("Source", "Risk rule runtime"), fact("Observed", rules[0] ? `${formatUtc(rules[0].asOf)} UTC` : NONE)]
    };
  },

  "reconciliation-breaks": async ({ values }, options) => {
    const breaks = await getReconciliationBreakQueue(undefined, values.account?.id, authoritative(options));
    const open = breaks.filter((entry) => entry.status === "Open" || entry.status === "InReview");
    return {
      basis: values.account ? `Unresolved breaks for ${values.account.label}` : "Unresolved breaks in every account you may read",
      table: {
        label: "Reconciliation breaks",
        columns: [column("reason", "Reason"), column("category", "Category"), column("variance", "Variance", true), column("status", "Status"), column("detected", "Detected (UTC)")],
        rows: open.map((entry) => ({
          id: entry.breakId,
          cells: {
            reason: entry.reason,
            category: humanize(entry.category),
            variance: entry.varianceExact ?? formatNumber(entry.variance),
            status: humanize(entry.status),
            detected: formatUtc(entry.detectedAt)
          },
          ...(entry.instrumentId ? { selection: { instrument: { id: entry.instrumentId.toLowerCase(), label: `Instrument ${entry.instrumentId.slice(0, 8)}` } } } : {})
        })),
        empty: "No unresolved breaks."
      },
      notes: open.some((entry) => !entry.instrumentId) ? ["Breaks without an instrument identity cannot be opened in linked panels."] : [],
      evidence: [fact("Source", "Reconciliation break queue"), fact("All statuses", String(breaks.length))]
    };
  },

  obligations: async ({ values }, options) => {
    const agenda = await getObligationAgenda({ asOf: values.asOf ?? null }, options);
    const unread = agenda.sources.filter((source) => source.status !== "Included");
    return {
      basis: `As of ${agenda.asOf}, next ${agenda.horizonDays} days`,
      table: {
        label: "Obligations",
        columns: [column("due", "Due"), column("subject", "Subject"), column("kind", "Kind"), column("amount", "Outstanding", true), column("attention", "Attention")],
        rows: agenda.items.map((item) => ({
          id: item.itemId,
          cells: {
            due: item.dueDate,
            subject: item.subject,
            kind: humanize(item.eventKind),
            amount: item.outstandingAmount == null ? NONE : formatCurrencyAmount(item.outstandingAmount, item.currency),
            attention: humanize(item.attention)
          }
        })),
        empty: "Nothing is due in this window from the sources that could be read."
      },
      notes: [
        ...(unread.length ? [`${pluralizeCount(unread.length, "source")} could not be fully read, so items may be missing.`] : []),
        ...agenda.warnings
      ],
      evidence: [fact("Status", agenda.statusDetail || agenda.status), fact("Generated", `${formatUtc(agenda.generatedAt)} UTC`)]
    };
  }
};

/** Panel types with something to load. A test keeps this equal to the browser entries in the registry. */
export const LOADABLE_PANEL_TYPES: readonly string[] = Object.keys(loaders);

/** Panels that search for records, and so need text from the user. */
export const SEARCH_PANEL_TYPES: ReadonlySet<string> = new Set(["instrument-finder"]);

export async function loadPanelContent(type: string, request: LoadRequest): Promise<PanelContent> {
  const loader = loaders[type];
  if (!loader) throw new Error("This panel is not available in the browser.");
  try {
    return await loader(request, { signal: request.signal, allowDevelopmentFallback: false });
  } catch (error) {
    // A response this build does not recognise is reported in words, never shown in part.
    if (error instanceof TypeError && !isApiError(error)) throw new Error("The host's answer could not be read.", { cause: error });
    throw error;
  }
}

// --- Shared reads ---------------------------------------------------------------

/**
 * The ticker in use on a day. A ticker can pass to another instrument, so one recorded for other dates
 * is used only when it is the only ticker this instrument has had.
 */
function tickerOn(definition: SecurityDefinitionRecord, day: string): { value: string; since: string | null } | null {
  const tickers = definition.identifiers.filter((entry) => entry.kind.toLowerCase() === "ticker");
  const found = tickers
    .filter((entry) => (entry.validFrom?.slice(0, 10) ?? "") <= day && (!entry.validTo || entry.validTo.slice(0, 10) > day))
    .sort((left, right) => Number(right.isPrimary) - Number(left.isPrimary))[0]
    ?? (new Set(tickers.map((entry) => entry.value)).size === 1 ? tickers[0] : undefined);
  return found ? { value: found.value, since: found.validFrom?.slice(0, 10) ?? null } : null;
}

async function readDefinition(securityId: string, options: ApiRequestOptions): Promise<SecurityDefinitionRecord> {
  return withStale("instrument", { instrument: { id: securityId, label: "" } }, () => getSecurityDefinitionRecord(securityId, options));
}

/** Current terms, or the terms in force and known at the end of the as-of day. Null when there were none. */
async function readTerms(values: ContextValues, options: ApiRequestOptions) {
  const instrument = values.instrument!;
  if (!values.asOf) {
    const definition = await readDefinition(instrument.id, options);
    return {
      definition,
      basis: "Current terms",
      evidence: [fact("Record version", String(definition.version)), fact("Effective from", definition.effectiveFrom.slice(0, 10))]
    };
  }
  const instant = endOfDay(values.asOf);
  try {
    const terms = await getSecurityTermsAsOf(instrument.id, { validAt: instant, knownAt: instant }, options);
    return {
      definition: terms.definition,
      basis: `In force and known at the end of ${values.asOf} (UTC)`,
      evidence: [
        fact("Recorded", `${formatUtc(terms.recordedAt)} UTC`),
        fact("Valid from", terms.assertedValidFrom.slice(0, 10)),
        fact("Change number", String(terms.streamVersion))
      ]
    };
  } catch (error) {
    // Missing at that date is an answer about the date, not proof that the record is gone.
    if (isApiError(error) && error.status === 404) return null;
    if (isApiError(error) && error.status === 501) {
      throw new Error("This host keeps no term history, so an as-of date cannot be applied. Clear it to see current terms.", { cause: error });
    }
    throw error;
  }
}

function nothingRecorded(values: ContextValues, noun: string): PanelContent {
  return {
    basis: `End of ${values.asOf} (UTC)`,
    notes: [`No ${noun} had been recorded for this instrument by then.`],
    evidence: []
  };
}

/** Turns "not found" for the record named by the context into a stale identity. */
async function withStale<T>(dimension: ContextDimension, values: ContextValues, read: () => Promise<T>): Promise<T> {
  try {
    return await read();
  } catch (error) {
    const key = identityKey(dimension, values[dimension]);
    if (key && isApiError(error) && error.status === 404) {
      throw new StaleIdentityError(key, "The saved record no longer exists or is no longer available to you.");
    }
    throw error;
  }
}

// --- Formatting -------------------------------------------------------------------

function authoritative(options: ApiRequestOptions): ApiRequestOptions {
  return { ...options, allowDevelopmentFallback: false };
}

function column(id: string, label: string, numeric = false): PanelColumn {
  return { id, label, ...(numeric ? { numeric } : {}) };
}

function fact(label: string, value: string): PanelFact {
  return { label, value };
}

export function endOfDay(date: string): string {
  return `${date}T23:59:59.999Z`;
}

function addDays(date: string, days: number): string {
  const value = new Date(`${date}T00:00:00Z`);
  value.setUTCDate(value.getUTCDate() + days);
  return value.toISOString().slice(0, 10);
}

function formatUtc(value: string): string {
  const parsed = Date.parse(value);
  return Number.isNaN(parsed) ? NONE : new Date(parsed).toISOString().slice(0, 16).replace("T", " ");
}

function formatNumber(value: number | null | undefined): string {
  return formatSharedNumber(value, { fallback: NONE });
}

function formatPrice(value: number): string {
  return formatSharedNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 4, fallback: NONE });
}

/** "TermsAmended" and "couponRate" become "Terms amended" and "Coupon rate". */
export function humanize(value: string): string {
  const words = value
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/([A-Z]+)([A-Z][a-z])/g, "$1 $2")
    .replace(/[_-]+/g, " ")
    .trim()
    .split(/\s+/)
    .map((word) => (/^[A-Z]{2,}$/.test(word) ? word : word.toLowerCase()))
    .join(" ");
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** Every recorded scalar term, labelled by its path. Lists are counted, never dropped silently. */
export function flattenTerms(terms: Record<string, unknown> | null | undefined, prefix = ""): PanelFact[] {
  if (!terms || typeof terms !== "object") return [];
  return Object.entries(terms).flatMap(([key, value]): PanelFact[] => {
    const label = prefix ? `${prefix}: ${humanize(key).toLowerCase()}` : humanize(key);
    if (value === null || value === undefined || value === "" || key.toLowerCase() === "schemaversion") return [];
    if (Array.isArray(value)) {
      return value.every((entry) => typeof entry !== "object")
        ? value.length ? [fact(label, value.join(", "))] : []
        : [fact(label, pluralizeCount(value.length, "entry", { plural: "entries" }))];
    }
    if (typeof value === "object") return flattenTerms(value as Record<string, unknown>, label);
    return [fact(label, typeof value === "boolean" ? (value ? "Yes" : "No") : String(value))];
  });
}

function identifierFacts(definition: SecurityDefinitionRecord): PanelFact[] {
  return definition.identifiers.filter((entry) => !entry.validTo).slice(0, 6).map((entry) => fact(entry.kind, entry.value));
}

function readFirstText(keys: string[], ...sources: (Record<string, unknown> | null)[]): string | null {
  for (const source of sources) {
    for (const key of keys) {
      const value = source?.[key];
      if (typeof value === "string" && value.trim()) return value.trim();
    }
  }
  return null;
}

function describeEvent(event: Awaited<ReturnType<typeof getCorporateActions>>[number]): string {
  if (event.dividendPerShare !== null && event.dividendPerShare !== undefined) return `${event.dividendPerShare} ${event.currency ?? ""} per share`.replace("  ", " ");
  if (event.splitRatio !== null && event.splitRatio !== undefined) return `Ratio ${event.splitRatio}`;
  if (event.redemptionPricePercentOfPar !== null && event.redemptionPricePercentOfPar !== undefined) return `${event.redemptionPricePercentOfPar}% of par`;
  if (event.exchangeRatio !== null && event.exchangeRatio !== undefined) return `Exchange ratio ${event.exchangeRatio}`;
  if (event.distributionRatio !== null && event.distributionRatio !== undefined) return `Distribution ratio ${event.distributionRatio}`;
  return NONE;
}
