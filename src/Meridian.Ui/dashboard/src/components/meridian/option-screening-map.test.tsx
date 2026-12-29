import { useState } from "react";
import { fireEvent, render, screen } from "@testing-library/react";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { OptionScreeningMap } from "./option-screening-map";
import type { CoveredCallChainPreview } from "@/types/covered-call.types";

const preview: CoveredCallChainPreview = {
  underlyingSymbol: "SPY", asOf: "2026-11-12", underlyingPrice: 520,
  totalContractsScanned: 3, filtersPassed: 1, coverageKnown: true,
  requestedExpirations: ["2026-12-12", "2027-01-12"], loadedExpirations: ["2026-12-12"],
  snapshotTimes: ["2026-11-01T12:00:00Z"], maxStrikesPerExpiration: 80,
  candidates: [
    { strike: 525, expiration: "2026-12-12", daysToExpiration: 30, bid: 2, ask: 2.05, delta: .3, impliedVolatility: .2, openInterest: 2000, volume: 200, meetsAllFilters: true, rejectReason: null },
    { strike: 530, expiration: "2026-12-12", daysToExpiration: 30, bid: 1, ask: 2, delta: .2, impliedVolatility: .2, openInterest: 20, volume: 10, meetsAllFilters: false, rejectReason: "Spread too wide" },
    { strike: 535, expiration: "2026-12-12", daysToExpiration: 30, bid: 1, ask: 2, delta: 0, deltaAvailable: false, impliedVolatility: null, openInterest: 20, volume: 10, meetsAllFilters: false, rejectReason: "Delta unavailable" }
  ]
};
describe("options screening map", () => {
  it("retains source-index selection and quote evidence when rejected contracts are hidden", () => {
    function Harness() {
      const [index, setIndex] = useState(0);
      return <OptionScreeningMap preview={preview} filters={{ minDte: 7, maxDte: 60, maxDelta: .35 }} selectedIndex={index} onSelect={setIndex} />;
    }
    render(<Harness />);
    fireEvent.change(screen.getByRole("combobox", { name: "Inspect returned option contract" }), { target: { value: "1" } });
    expect(screen.getByRole("button", { name: /Select SPY 530 call/ })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText("1 / 2")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("checkbox", { name: "Show rejected contracts" }));
    expect(screen.queryByRole("button", { name: /Select SPY 530 call/ })).not.toBeInTheDocument();
    expect(screen.getByText(/selected candidate is hidden by the map filter/)).toHaveTextContent("Spread too wide");
    fireEvent.change(screen.getByRole("combobox", { name: "Inspect returned option contract" }), { target: { value: "0" } });
    expect(screen.getByText("Passes all configured filters")).toBeInTheDocument();
  });

  it("uses absolute-delta mode for both delta signs without changing the retained values", () => {
    const signedPreview = { ...preview, candidates: [preview.candidates[0], { ...preview.candidates[0], strike: 530, delta: -.3 }] };
    render(<OptionScreeningMap preview={signedPreview} filters={{ minDte: 7, maxDte: 60, maxDelta: .35 }} selectedIndex={0} onSelect={vi.fn()} />);
    fireEvent.change(screen.getByRole("combobox", { name: "Options delta axis" }), { target: { value: "absolute" } });
    expect(screen.getByRole("group", { name: "Option contracts by days to expiry and absolute delta" })).toBeInTheDocument();
    const positive = screen.getByRole("button", { name: /Select SPY 525 call.*delta 0.3/ });
    const negative = screen.getByRole("button", { name: /Select SPY 530 call.*delta -0.3/ });
    expect(negative.querySelector("circle")?.getAttribute("cy")).toBe(positive.querySelector("circle")?.getAttribute("cy"));
  });

  it("keeps rejected contracts selectable, excludes unknown delta, and reports partial stale snapshots", async () => {
    const select = vi.fn();
    const { container } = render(<OptionScreeningMap preview={preview} filters={{ minDte: 7, maxDte: 60, maxDelta: .35 }} selectedIndex={0} onSelect={select} />);
    const rejected = screen.getByRole("button", { name: /Select SPY 530 call.*Spread too wide/ });
    fireEvent.keyDown(rejected, { key: "Enter" });
    expect(select).toHaveBeenCalledWith(1);
    expect(screen.queryByRole("button", { name: /Select SPY 535/ })).not.toBeInTheDocument();
    expect(screen.getByText(/Partial coverage/)).toHaveTextContent(/Stale snapshot/);
    expect(screen.getByText(/1 candidates have unavailable/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });
});
