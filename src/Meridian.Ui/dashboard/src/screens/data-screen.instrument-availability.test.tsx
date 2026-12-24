import { act, render, renderHook, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { InstrumentAvailabilityRegion } from "./data-screen.instrument-availability";
import {
  buildInstrumentAvailabilityModel,
  useInstrumentAvailabilityPanel,
  type InstrumentAvailabilityViewModel
} from "./data-screen.instrument-availability.view-model";
import type { InstrumentCapabilityAvailabilityReport } from "@/types";

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<T>((complete, fail) => {
    resolve = complete;
    reject = fail;
  });
  return { promise, resolve, reject };
}

function report(): InstrumentCapabilityAvailabilityReport {
  return {
    asOf: "2026-12-15T10:00:00Z",
    readinessAsOf: "2026-12-15T09:59:00Z",
    knownInstrumentTypes: ["Equity", "Bond"],
    limitations: ["Availability does not prove a symbol is entitled."],
    instrumentTypes: [{
      instrumentType: "Equity",
      summary: "Equity: 1 of 5 workflows available now (backfill (synthetic only)); 1 impaired; 3 unsupported.",
      workflows: [
        {
          workflow: "Streaming", state: "Impaired", syntheticOnly: false,
          detail: "streaming for Equity is implemented but impaired.",
          recommendedAction: "Start the Polygon stream.", actionHref: "/data/providers",
          providers: [
            { providerId: "polygon", displayName: "Polygon", state: "NotConnected", readinessStatus: "Review", detail: "Not connected.", recommendedAction: "Start the Polygon stream.", actionHref: "/data/providers" },
            { providerId: "alpaca", displayName: "Alpaca", state: "CredentialsMissing", readinessStatus: "Review", detail: "Missing.", recommendedAction: "Add keys.", actionHref: "/settings#providers" }
          ]
        },
        {
          workflow: "Backfill", state: "Available", syntheticOnly: true,
          detail: "backfill for Equity is available only from the synthetic provider; it produces generated data, not market evidence.",
          recommendedAction: "Add a Tiingo API token.", actionHref: "/settings#providers",
          providers: [{ providerId: "synthetic", displayName: "Synthetic", state: "Ready", readinessStatus: "Ready", detail: "Enabled.", recommendedAction: null, actionHref: null }]
        },
        { workflow: "OptionsChain", state: "Unsupported", syntheticOnly: false, detail: "No provider in this build implements options chain for Equity.", recommendedAction: null, actionHref: null, providers: [] }
      ]
    }]
  };
}

describe("instrument availability", () => {
  it("labels a synthetic-only workflow as such and never as plainly available", () => {
    const model = buildInstrumentAvailabilityModel(report())!;

    const backfill = model.rows.find((row) => row.workflow === "Backfill")!;
    expect(backfill.stateLabel).toBe("Available (synthetic only)");
    expect(backfill.severity).toBe("review");
    expect(model.rows.find((row) => row.workflow === "Streaming")!.providersText).toBe("Polygon (NotConnected), Alpaca (CredentialsMissing)");
    const unsupported = model.rows.find((row) => row.workflow === "OptionsChain")!;
    expect(unsupported.providersText).toBe("No provider implements it in this build.");
    expect(unsupported.action).toBeNull();
  });

  it("shows which backtests can price the type, with the reason beside each", () => {
    const base = report();
    base.instrumentTypes[0].backtesting = [
      { path: "NativeReplay", state: "SupportedWithLimits", reason: "Accrued interest is not modelled." },
      { path: "StrategyDefinition", state: "Unsupported", reason: "It can trade only shares and funds." }
    ];
    const panel: InstrumentAvailabilityViewModel = {
      instrumentType: "Equity", setInstrumentType: vi.fn(), loading: false, error: null,
      model: buildInstrumentAvailabilityModel(base), refresh: vi.fn()
    };

    render(<MemoryRouter><InstrumentAvailabilityRegion panel={panel} instrumentTypes={[]} /></MemoryRouter>);

    const rows = within(screen.getByRole("list", { name: "Equity backtest support" })).getAllByRole("listitem");
    expect(rows.map((row) => row.textContent)).toEqual([
      expect.stringMatching(/Coded strategy.*Supported with limits.*Accrued interest is not modelled\./),
      expect.stringMatching(/Strategy Builder.*Unsupported.*It can trade only shares and funds\./)
    ]);
  });

  it("says nothing about backtests when the host does not report them", () => {
    const model = buildInstrumentAvailabilityModel(report())!;
    expect(model.backtesting).toEqual([]);

    render(<MemoryRouter><InstrumentAvailabilityRegion
      panel={{ instrumentType: "Equity", setInstrumentType: vi.fn(), loading: false, error: null, model, refresh: vi.fn() }}
      instrumentTypes={[]} /></MemoryRouter>);
    expect(screen.queryByText("Backtests that can price it")).toBeNull();
  });

  it("returns no model when the report has no instrument", () => {
    expect(buildInstrumentAvailabilityModel({ ...report(), instrumentTypes: [] })).toBeNull();
  });

  it("fetches the selected instrument type", async () => {
    const fetcher = vi.fn().mockResolvedValue(report());
    const { result } = renderHook(() => useInstrumentAvailabilityPanel(true, "Bond", fetcher));

    await waitFor(() => expect(result.current.loading).toBe(false));
    expect(fetcher).toHaveBeenCalledWith("Bond", { signal: expect.any(AbortSignal) });
    expect(result.current.model?.instrumentType).toBe("Equity");
  });

  it.each(["success", "error"])("ignores a superseded request's late %s", async (outcome) => {
    const first = deferred<InstrumentCapabilityAvailabilityReport>();
    const second = deferred<InstrumentCapabilityAvailabilityReport>();
    const fetcher = vi.fn().mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    const { result } = renderHook(() => useInstrumentAvailabilityPanel(true, "Equity", fetcher));

    act(() => result.current.setInstrumentType("Bond"));
    expect(fetcher.mock.calls[0][1].signal.aborted).toBe(true);
    await act(async () => {
      const equity = report();
      second.resolve({ ...equity, instrumentTypes: [{ ...equity.instrumentTypes[0], instrumentType: "Bond" }] });
    });
    await act(async () => {
      if (outcome === "success") first.resolve(report());
      else first.reject(new Error("old request failed"));
    });

    expect(result.current.model?.instrumentType).toBe("Bond");
    expect(result.current.error).toBeNull();
    expect(result.current.loading).toBe(false);
  });

  it("renders each workflow with its state and the next step as a link", () => {
    const panel: InstrumentAvailabilityViewModel = {
      instrumentType: "Equity", setInstrumentType: vi.fn(), loading: false, error: null,
      model: buildInstrumentAvailabilityModel(report()), refresh: vi.fn()
    };
    render(<MemoryRouter><InstrumentAvailabilityRegion panel={panel} instrumentTypes={[]} /></MemoryRouter>);

    const list = screen.getByRole("list", { name: "Equity workflow availability" });
    expect(within(list).getAllByRole("listitem")).toHaveLength(3);
    expect(screen.getByText("Available (synthetic only)")).toBeTruthy();
    expect(screen.getByRole("link", { name: "Start the Polygon stream." }).getAttribute("href")).toBe("/data/providers");
    expect(screen.getByRole("combobox", { name: "Instrument type" })).toBeTruthy();
    expect(screen.getByText("Availability does not prove a symbol is entitled.")).toBeTruthy();
  });
});
