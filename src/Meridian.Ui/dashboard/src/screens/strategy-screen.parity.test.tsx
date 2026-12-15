import { screen } from "@testing-library/react";
import { afterEach } from "vitest";
import * as api from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { renderWithRouter } from "@/test/render";
import { StrategyRunParityPanel } from "./strategy-screen.parity";

const report = {
  runId: "paper", baselineRunId: "backtest", inputMode: "bars", status: "not-comparable",
  baselineNetPnlValue: { exactValue: "9007199254740993.125", basis: "NetPnl", availability: "Complete" },
  observedNetPnl: 5000, checks: [], journalRoute: "/trading/orders"
};

afterEach(() => vi.restoreAllMocks());

it("shows only exact monetary evidence without assuming dollars or using a numeric default", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue(report);
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(`9,007,199,254,740,993.125 · Currency unavailable / ${VALUE_STATE_LABELS.unavailable}`)).toBeVisible();
  expect(screen.queryByText(/5,000/)).toBeNull();
});

it("withholds comparison evidence and journal links returned for another run", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({ ...report, runId: "different" });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(/comparison evidence is unavailable/)).toBeVisible();
  expect(screen.queryByRole("link")).toBeNull();
});
