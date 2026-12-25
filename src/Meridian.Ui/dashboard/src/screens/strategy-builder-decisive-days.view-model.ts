// Words and rows for "Which days mattered?": what one disputed day's prices did to the result, and
// how the days and everything else add up to the difference between two sources. Unknown figures stay
// unknown, and no source is called right.
import { formatNumber, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderDecisiveDay, StrategyBuilderDecisiveDaysResponse } from "@/types";

export const MAX_TESTED_DAYS = 30;

export interface DaysHeadline {
  tone: "info" | "warning";
  title: string;
}

const failedDays = (days: readonly StrategyBuilderDecisiveDay[]) => days.filter((day) => day.effect == null).length;

export function daysHeadline(result: StrategyBuilderDecisiveDaysResponse): DaysHeadline {
  const days = result.days ?? [];
  if (days.length === 0) {
    return { tone: "info", title: `No close differs by more than ${result.priceToleranceBasisPoints} bp, so there is no day to test.` };
  }
  const failed = failedDays(days);
  const untested = failed > 0 ? ` ${pluralizeCount(failed, "day")} could not be tested.` : "";
  const from = `Starting from ${result.baseSource}: `;
  const changed = days.filter((day) => day.agreement && day.agreement !== "Identical").length;
  if (changed > 0) {
    return { tone: "warning", title: `${from}${changed} of ${pluralizeCount(days.length, "disputed day")} changed the trades or the result.${untested}` };
  }
  if (failed === days.length) return { tone: "warning", title: `${from}no disputed day could be tested.` };
  if (result.allDaysAgreement == null) {
    return { tone: "warning", title: `${from}no single day made a material change. What the days do together is unknown.${untested}` };
  }
  if (result.allDaysAgreement !== "Identical") {
    // With a day untested, it may be that one day rather than several together.
    return {
      tone: "warning",
      title: failed > 0
        ? `${from}no tested day made a material change, but all the disputed days together did.${untested}`
        : `${from}no short list. The difference comes from several days together.`
    };
  }
  return { tone: "info", title: `${from}the disputed days made no material change.${untested}` };
}

export function describeDayChange(day: StrategyBuilderDecisiveDay): string {
  if (day.effect == null || !day.agreement) return day.error ? `Not tested: ${day.error}` : "Not tested";
  if (day.agreement === "DifferentTrades") return "Different trades";
  return day.agreement === "SameTradesDifferentResult" ? "Same trades, different result" : "No material change";
}

export function describeDayPrices(day: StrategyBuilderDecisiveDay, baseSource: string, otherSource: string): string {
  const close = (value: number) => formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 6 });
  return day.prices
    .map((price) => `${price.symbol}: ${baseSource} ${close(price.baseClose)}, ${otherSource} ${close(price.otherClose)}, ${price.differenceBasisPoints} bp`)
    .join("; ");
}

export interface DifferencePart {
  id: string;
  label: string;
  amount: number | null;
  detail: string;
}

/** The parts of the difference between the two sources' net P&L, and the difference itself last. */
export function differenceParts(result: StrategyBuilderDecisiveDaysResponse): DifferencePart[] {
  const failed = failedDays(result.days ?? []);
  return [
    {
      id: "own", label: "Each day on its own", amount: result.sumOfDayEffects ?? null,
      detail: failed > 0 ? "The effects of the days that were tested, added up." : "The effects in the table above, added up."
    },
    failed > 0
      ? {
          id: "together", label: "Not separated, includes failed days", amount: result.actingTogether ?? null,
          detail: "What the days do in combination, and the effect of each day whose run failed."
        }
      : {
          id: "together", label: "Days acting together", amount: result.actingTogether ?? null,
          detail: "What replacing every disputed day at once changes beyond their own effects. One day can cancel or enable another."
        },
    {
      id: "outside", label: "Everything outside the disputed days", amount: result.outsideDisputedDays ?? null,
      detail: "Differences within the tolerance, opens, highs, lows and volumes on other days, days only one source has, and warm-up bars."
    },
    {
      id: "total", label: `${result.otherSource} less ${result.baseSource}`, amount: result.totalDifference ?? null,
      detail: "The difference between the two sources' net P&L."
    }
  ];
}
