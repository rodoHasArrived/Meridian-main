import { describe, expect, it } from "vitest";
import { buildRouteFocusState } from "@/app-shell.route-focus";
import { EMPTY_LOSS_STUDY_FORM } from "@/screens/portfolio-loss-study.form";
import {
  EMPTY_PERIOD_REPLAY_FORM,
  KNOWN_PERIODS,
  parsePeriodReplayForm,
  periodChoice,
  periodReplayHrefAfterDay,
  readPeriodReplayForm,
  withPeriodChoice,
  writePeriodReplayForm,
  periodReplayFormFor,
  type PeriodReplayForm
} from "@/screens/portfolio-period-replay.form";

const dates: PeriodReplayForm = { ...EMPTY_PERIOD_REPLAY_FORM, mode: "dates", from: "2020-02-19", to: "2020-03-23" };
import type { HoldingsPeriodReplayRequest } from "@/types/holdings-period-replay";

describe("period replay inputs", () => {
  it("sends either two dates or a length to look for, never both", () => {
    const worst = parsePeriodReplayForm({ ...dates, mode: "worst", stretch: "63", search: "500" });
    expect(worst.ok && worst.request).toMatchObject({ from: null, to: null, stretchSessions: 63, searchSessions: 500 });
    const chosen = parsePeriodReplayForm({ ...dates, volatility: "+15", standIns: "abnb qqq; SPX SPY", trades: "AAPL -50" });
    expect(chosen.ok && chosen.request).toMatchObject({ from: "2020-02-19", to: "2020-03-23", stretchSessions: null, volatilityChangePoints: 15,
      standIns: [{ symbol: "ABNB", movesLike: "QQQ" }, { symbol: "SPX", movesLike: "SPY" }], trades: [{ symbol: "AAPL", quantity: -50 }] });
  });

  it("names every input it cannot read", () => {
    const parsed = parsePeriodReplayForm({ ...dates, from: "", to: "2020", volatility: "", standIns: "ABNB, SPX SPY, spx IVV" });
    expect(parsed.ok === false && parsed.problems).toEqual([
      "Enter the period's first date.",
      "Enter the period's last date.",
      "Enter a number for the option volatility change.",
      "\"ABNB\" is not a stand-in. Write the symbol and the one it moves like, such as ABNB QQQ.",
      "SPX has more than one stand-in. Keep one."
    ]);
    const reversed = parsePeriodReplayForm({ ...dates, to: "2020-02-19" });
    expect(reversed.ok === false && reversed.problems).toEqual(["The last date must be after the first."]);
  });

  it("keeps the period list and the dates in step", () => {
    expect(periodChoice(dates)).toBe("covid");
    expect(periodChoice({ ...dates, to: "2020-03-24" })).toBe("dates");
    expect(withPeriodChoice(EMPTY_PERIOD_REPLAY_FORM, "financial-crisis")).toMatchObject({ mode: "dates", from: "2007-10-09", to: "2009-03-09" });
    expect(withPeriodChoice(dates, "worst").mode).toBe("worst");
    for (const period of KNOWN_PERIODS) expect(parsePeriodReplayForm(withPeriodChoice(EMPTY_PERIOD_REPLAY_FORM, period.id)).ok).toBe(true);
  });

  it("survives a round trip through the address, ignores unknown choices, and does not count as another page", () => {
    const form = { ...dates, standIns: "ABNB QQQ", barSource: "alpha" };
    const written = writePeriodReplayForm(new URLSearchParams("fundAccountId=abc&scenarioPrice=-20"), form);
    expect(readPeriodReplayForm(new URLSearchParams(written.toString()))).toEqual(form);
    expect(written.get("scenarioPrice")).toBe("-20");
    expect(readPeriodReplayForm(new URLSearchParams("replayMode=best&replayStretch=7"))).toEqual(EMPTY_PERIOD_REPLAY_FORM);
    expect(readPeriodReplayForm(new URLSearchParams("fundAccountId=abc"))).toBeNull();
    expect(buildRouteFocusState("/portfolio", `?${written}`, "").routeKey).toBe(buildRouteFocusState("/portfolio", "?fundAccountId=abc", "").routeKey);
  });

  it("replays a bad day from the close before it, with the loss study's own choices", () => {
    const url = new URL(periodReplayHrefAfterDay("2020-03-01", "2026-12-18", { ...EMPTY_LOSS_STUDY_FORM, priceBasis: "as-traded", barSource: "beta", trades: "AAPL -50" }, new URLSearchParams("fundAccountId=abc")), "http://host");
    expect(url.hash).toBe("#portfolio-period-replay");
    expect(url.searchParams.get("fundAccountId")).toBe("abc");
    expect(readPeriodReplayForm(url.searchParams)).toMatchObject({ mode: "dates", from: "2020-02-29", to: "2020-03-31", priceBasis: "as-traded", barSource: "beta", trades: "AAPL -50" });
    const recent = new URL(periodReplayHrefAfterDay("2026-11-27", "2026-12-01", EMPTY_LOSS_STUDY_FORM, new URLSearchParams()), "http://host");
    expect(recent.searchParams.get("replayTo")).toBe("2026-12-01");
  });

  it("asks a kept replay again with the same period and assumptions", () => {
    const dates: HoldingsPeriodReplayRequest = { from: "2020-02-19", to: "2020-03-23", stretchSessions: null, searchSessions: 1000, priceBasis: "as-traded", barSource: "alpha", volatilityChangePoints: 12.5,
      optionRatePercent: 3, optionDividendYieldPercent: 1, standIns: [{ symbol: "ABNB", movesLike: "QQQ" }], trades: [{ symbol: "AAPL", quantity: -50 }] };
    expect(parsePeriodReplayForm(periodReplayFormFor(dates))).toEqual({ ok: true, request: dates });
    const search = { ...dates, from: null, to: null, stretchSessions: 63, searchSessions: 500, barSource: null, standIns: [], trades: [] };
    expect(parsePeriodReplayForm(periodReplayFormFor(search))).toEqual({ ok: true, request: search });
  });
});
