import { render, screen, within } from "@testing-library/react";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { ExpectedBehaviourMeasureReading, StrategyRunExpectedBehaviour } from "@/types/strategy-governance-evidence";
import { StrategyRunExpectedBehaviourPanel } from "./strategy-screen.expected-behaviour";
import {
  buildExpectedBehaviourFan,
  buildExpectedBehaviourRows,
  fanValue,
  formatEnvelopeValue
} from "./strategy-screen.expected-behaviour.view-model";

const daily = { p5: -80, p25: -20, p50: 5, p75: 30, p95: 90 };

function measure(overrides: Partial<ExpectedBehaviourMeasureReading>): ExpectedBehaviourMeasureReading {
  return {
    measure: "daily-return-bps", status: "placed", realizedSampleSize: 24, envelopeSampleSize: 120,
    realized: 12, expected: 5, envelope: daily, band: "p25-p75", realizedBelowP5Fraction: 0.05, realizedAboveP95Fraction: 0.1,
    detail: "The realized median of 24 day-end observations falls in the p25-p75 band of the envelope.", ...overrides
  };
}

function reading(overrides: Partial<StrategyRunExpectedBehaviour> = {}): StrategyRunExpectedBehaviour {
  return {
    runId: "run-paper-7",
    runMode: "Paper",
    status: "compared",
    promotionId: "promo-1",
    envelope: {
      basis: "walk-forward-out-of-sample", isInSample: false, sourceRunIds: ["bt-1", "bt-2"], walkForwardReportId: "wf-1",
      tradeCount: 60, fillCount: 120, tradeReturnBps: { p5: -150, p25: -40, p50: 10, p75: 60, p95: 200 }, hitRate: 0.52,
      meanHoldingPeriodHours: 30, dayCount: 120, dailyReturnBps: daily, meanDailyTurnover: 0.08, commissionCostBps: 1.5,
      slippageAssumptionBps: 5, recordedAt: "2026-11-01T12:00:00Z"
    },
    comparison: {
      basis: "walk-forward-out-of-sample", envelopeIsInSample: false, minimumTrades: 20, minimumDays: 20,
      measures: [
        measure({}),
        measure({
          measure: "trade-return-bps", status: "insufficient-sample", realizedSampleSize: 5, envelopeSampleSize: 60,
          realized: -12, expected: 10, envelope: { p5: -150, p25: -40, p50: 10, p75: 60, p95: 200 }, band: null,
          realizedBelowP5Fraction: null, realizedAboveP95Fraction: null,
          detail: "Insufficient sample: 5 realized and 60 envelope closed trades; at least 20 are needed on each side before a figure is placed."
        }),
        measure({
          measure: "hit-rate", status: "placed", realizedSampleSize: 25, envelopeSampleSize: 60, realized: 0.4, expected: 0.52,
          envelope: null, band: null, realizedBelowP5Fraction: null, realizedAboveP95Fraction: null,
          detail: "The realized and envelope figures are stated side by side; no band applies to a single figure."
        }),
        measure({
          measure: "commission-cost-bps", status: "unavailable", realizedSampleSize: 0, envelopeSampleSize: 120, realized: null,
          expected: 1.5, envelope: null, band: null, realizedBelowP5Fraction: null, realizedAboveP95Fraction: null,
          detail: "The realized run has no figure for this measure yet."
        })
      ],
      method: "Placement describes where the figures fall; it is not a statistical test and claims no significance."
    },
    detail: "Read against the out-of-sample test windows of the research run's walk-forward report.",
    realizedPath: {
      dayCount: 25, thinned: false,
      days: [
        { date: "2026-11-02", dayIndex: 0, equity: 100000, cumulativePnl: 0, cumulativeReturnBps: 0 },
        { date: "2026-11-03", dayIndex: 1, equity: 100100, cumulativePnl: 100, cumulativeReturnBps: 10 },
        { date: "2026-11-30", dayIndex: 24, equity: 101500, cumulativePnl: 1500, cumulativeReturnBps: 150 }
      ]
    },
    ...overrides
  };
}

function respondWith(body: unknown, status = 200) {
  const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

afterEach(() => vi.unstubAllGlobals());

describe("expected-behaviour rows", () => {
  it("shows a placed distribution with its percentiles, sample sizes and band, and a single figure side by side", () => {
    const [dailyRow, tradeRow, hitRow, commissionRow] = buildExpectedBehaviourRows(reading().comparison!.measures);

    expect(dailyRow).toMatchObject({
      label: "Daily return",
      realized: "Median 12 bps",
      envelope: "-80 bps · -20 bps · 5 bps · 30 bps · 90 bps",
      sample: "24 realized / 120 envelope days",
      reading: { label: "Placed", severity: "info" },
      placement: "25th to 75th percentile"
    });
    expect(dailyRow!.detail).toContain("5% of realized days below the 5th, 10% above the 95th.");
    expect(hitRow).toMatchObject({ realized: "40.0%", envelope: "52.0%", placement: "Side by side; no band applies" });

    // An insufficient sample places nothing, whatever its medians are.
    expect(tradeRow).toMatchObject({ reading: { label: "Insufficient sample", severity: "review" }, placement: "Not placed", sample: "5 realized / 60 envelope trades" });
    expect(tradeRow!.detail).not.toContain("below the 5th");
    expect(commissionRow).toMatchObject({ realized: VALUE_STATE_LABELS.unavailable, envelope: "1.5 bps", placement: "Not placed" });
  });

  it("formats each unit and keeps a missing figure distinct from zero", () => {
    expect(formatEnvelopeValue(0, "bps")).toBe("0 bps");
    expect(formatEnvelopeValue(0.125, "fraction")).toBe("12.5%");
    expect(formatEnvelopeValue(30, "hours")).toBe("30 h");
    expect(formatEnvelopeValue(null, "bps")).toBe(VALUE_STATE_LABELS.unavailable);
  });
});

describe("expected-behaviour fan", () => {
  it("spreads the daily percentiles in log terms by the square root of elapsed days around a compounding median", () => {
    const log = (bps: number) => Math.log1p(bps / 10_000);
    expect(fanValue(daily, "p50", 4)).toBeCloseTo((1.0005 ** 4 - 1) * 10_000, 9);
    expect(fanValue(daily, "p95", 4)).toBeCloseTo(Math.expm1(4 * log(5) + 2 * (log(90) - log(5))) * 10_000, 9);
    expect(fanValue(daily, "p5", 0)).toBe(0);
    expect(fanValue(daily, "p50", 1)).toBeCloseTo(5, 9);
    expect(fanValue(daily, "p95", 1)).toBeCloseTo(90, 9);
    // A path that earns the median every day stays on the median line, however long the run.
    expect(fanValue(daily, "p50", 250)).toBeCloseTo((1.0005 ** 250 - 1) * 10_000, 6);
    expect(fanValue(daily, "p50", 250)).toBeGreaterThan(250 * 5);
    // A daily loss of the whole equity is held finite instead of turning the band into NaN.
    expect(Number.isFinite(fanValue({ p5: -10_000, p25: -10_000, p50: -10_000, p75: 0, p95: 10 }, "p5", 3))).toBe(true);

    const fan = buildExpectedBehaviourFan(reading());
    if (fan.state !== "ready") throw new Error(fan.state);
    expect(fan.labels).toEqual(["2026-11-02", "2026-11-03", "2026-11-30"]);
    expect(fan.series.map((line) => line.label)).toEqual([
      "Envelope 95th percentile", "Envelope 75th percentile", "Envelope median", "Envelope 25th percentile", "Envelope 5th percentile", "Realized"
    ]);
    expect(fan.series[5]!.dashed).toBeUndefined();
    expect(fan.series[5]!.points.map((point) => point.value)).toEqual([0, 10, 150]);
    const median = fan.series[2]!.points.map((point) => point.value);
    expect(median[0]).toBe(0);
    expect(median[1]).toBeCloseTo(5, 9);
    expect(median[2]).toBeCloseTo((1.0005 ** 24 - 1) * 10_000, 9);
    expect(fan.notes).toEqual([]);
    expect(fan.accessibleData.rows[2]).toEqual(["2026-11-30", "150 bps", `${Math.round(fanValue(daily, "p5", 24))} bps`,
      `${Math.round(fanValue(daily, "p25", 24))} bps`, "121 bps", `${Math.round(fanValue(daily, "p75", 24))} bps`, `${Math.round(fanValue(daily, "p95", 24))} bps`]);
  });

  it("draws no spread from an envelope with too few days and says why", () => {
    const fan = buildExpectedBehaviourFan(reading({ envelope: { ...reading().envelope!, dayCount: 12 } }));
    expect(fan).toEqual({
      state: "insufficient-sample",
      reason: "Insufficient sample: the envelope recorded 12 day-end observations; at least 20 are needed before a spread is drawn."
    });
  });

  it("draws a short realized path but says it is not placed, and names thinning and an in-sample envelope", () => {
    const short = reading({ envelope: { ...reading().envelope!, isInSample: true }, realizedPath: { ...reading().realizedPath!, dayCount: 900, thinned: true } });
    const thin = buildExpectedBehaviourFan(short);
    if (thin.state !== "ready") throw new Error(thin.state);
    expect(thin.notes).toEqual([
      "The path is thinned to 3 of 900 day-ends, keeping the first and last.",
      "The envelope is in-sample: its figures were seen when the strategy was chosen."
    ]);

    const fan = buildExpectedBehaviourFan(reading({ realizedPath: { ...reading().realizedPath!, dayCount: 6 } }));
    if (fan.state !== "ready") throw new Error(fan.state);
    expect(fan.notes[0]).toBe("Insufficient realized sample: 5 day-on-day observations; at least 20 are needed before the daily figures are placed. The path is shown, not placed.");
  });

  it("is unavailable without daily envelope returns, without a realized path, or before a comparison", () => {
    expect(buildExpectedBehaviourFan(reading({ envelope: { ...reading().envelope!, dailyReturnBps: null } })).state).toBe("unavailable");
    expect(buildExpectedBehaviourFan(reading({ realizedPath: null }))).toEqual({
      state: "unavailable", reason: "The run has fewer than two retained day-ends, so there is no realized path to draw yet."
    });
    expect(buildExpectedBehaviourFan(reading({ status: "no-realized-result", comparison: null, detail: "No result yet." })))
      .toEqual({ state: "unavailable", reason: "No result yet." });
  });
});

describe("StrategyRunExpectedBehaviourPanel", () => {
  it("draws the realized path against the envelope and lists realized figures against its percentiles", async () => {
    const fetchMock = respondWith(reading());
    render(<StrategyRunExpectedBehaviourPanel runId="run-paper-7" />);

    const panel = screen.getByRole("region", { name: "Expected behaviour" });
    const chart = await within(panel).findByRole("img", { name: "Realized cumulative return against the expected-behaviour envelope" });
    expect(fetchMock.mock.calls[0][0]).toBe("/api/workstation/runs/run-paper-7/expected-behaviour");
    expect(chart).toHaveAccessibleDescription(/The realized path ends at 150 bps after 24 days/);
    const table = within(panel).getByRole("table", { name: "Realized figures against the envelope" });
    expect(within(table).getByRole("rowheader", { name: "Return per trade" }).closest("tr")).toHaveTextContent("Insufficient sample");
    expect(within(panel).getByText(/Out-of-sample walk-forward test windows: 60 closed trades and 120 day-end observations from 2 run\(s\)/)).toBeInTheDocument();
    expect(within(panel).getByText("How this is read").closest("details")).toHaveTextContent("not a confidence interval or a test");
  });

  it("shows the insufficient-sample state instead of a chart when the envelope has too few days", async () => {
    respondWith(reading({ envelope: { ...reading().envelope!, dayCount: 8 } }));
    render(<StrategyRunExpectedBehaviourPanel runId="run-paper-7" />);

    expect(await screen.findByText(/^Insufficient sample: the envelope recorded 8 day-end observations/)).toBeInTheDocument();
    expect(screen.queryByRole("img", { name: /Realized cumulative/ })).not.toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Realized figures against the envelope" })).toBeInTheDocument();
  });

  it("shows only the server's reason when the run was not compared", async () => {
    respondWith({ runId: "run-paper-7", runMode: "Paper", status: "no-envelope", promotionId: "promo-1", envelope: null, comparison: null,
      detail: "The promotion that created this run recorded no expected-behaviour envelope." });
    render(<StrategyRunExpectedBehaviourPanel runId="run-paper-7" />);

    expect(await screen.findByText("The promotion that created this run recorded no expected-behaviour envelope.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByText("How this is read")).not.toBeInTheDocument();
  });

  it("shows an error line when the request fails", async () => {
    respondWith({ error: "Strategy run read services are not registered." }, 501);
    render(<StrategyRunExpectedBehaviourPanel runId="run-paper-7" />);

    expect(await screen.findByText(/^The expected-behaviour reading could not be loaded: /)).toBeInTheDocument();
  });
});
