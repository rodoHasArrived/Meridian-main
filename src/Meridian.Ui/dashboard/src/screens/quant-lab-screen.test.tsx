import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";

import { QuantLabScreen } from "@/screens/quant-lab-screen";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import * as api from "@/lib/api";
import type { QuantParametersResponse, QuantRunResponse, QuantTemplatesResponse } from "@/types";

const templates: QuantTemplatesResponse = {
  templates: [
    {
      id: "hello",
      title: "Hello, Quant Lab",
      description: "Print a metric",
      source: "Print(\"hi\");"
    }
  ]
};

const successfulRun: QuantRunResponse = {
  success: true,
  elapsedMs: 12,
  compileTimeMs: 30,
  peakMemoryBytes: 1024 * 16,
  runtimeError: null,
  consoleOutput: "Hello from the Quant Lab.\n",
  compilationErrors: [],
  runtimeDiagnostics: [],
  metrics: [{ label: "answer", value: "42" }],
  plots: [
    {
      title: "Sine",
      type: "Line",
      series: [
        { date: "2026-01-01", value: 0 },
        { date: "2026-01-02", value: 1 }
      ],
      multiSeries: null,
      candlestick: null,
      heatmapData: null,
      heatmapLabels: null
    }
  ],
  trades: [],
  runtimeParameters: []
};

const noEvidenceSuccessfulRun: QuantRunResponse = {
  success: true,
  elapsedMs: 7,
  compileTimeMs: 18,
  peakMemoryBytes: 1024 * 8,
  runtimeError: null,
  consoleOutput: "",
  compilationErrors: [],
  runtimeDiagnostics: [],
  metrics: [],
  plots: [],
  trades: [],
  runtimeParameters: []
};

const successfulRunWithTrades: QuantRunResponse = {
  ...noEvidenceSuccessfulRun,
  consoleOutput: "",
  trades: [
    {
      timestamp: "2026-01-02T14:31:00Z",
      symbol: "SPY",
      side: "buy",
      quantity: 10,
      price: 512.35,
      commission: 1.25
    },
    {
      timestamp: "2026-01-02T15:45:00Z",
      symbol: "SPY",
      side: "sell",
      quantity: 10,
      price: 514.1,
      commission: 1.25
    }
  ]
};

const failedRun: QuantRunResponse = {
  success: false,
  elapsedMs: 0,
  compileTimeMs: 5,
  peakMemoryBytes: 0,
  runtimeError: null,
  consoleOutput: "",
  compilationErrors: [
    { severity: "Error", message: "missing semicolon", line: 1, column: 1 }
  ],
  runtimeDiagnostics: [],
  metrics: [],
  plots: [],
  trades: [],
  runtimeParameters: []
};

const emptyParameters: QuantParametersResponse = { parameters: [] };

function createDeferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((promiseResolve, promiseReject) => {
    resolve = promiseResolve;
    reject = promiseReject;
  });
  return { promise, resolve, reject };
}

async function getEnabledRunButton() {
  const runButton = screen.getByRole("button", { name: /Run script/i });
  await waitFor(() => expect(runButton).toBeEnabled(), { timeout: 2_000 });
  return runButton;
}

describe("QuantLabScreen", () => {
  beforeEach(() => {
    vi.spyOn(api, "getQuantTemplates").mockResolvedValue(templates);
    vi.spyOn(api, "extractQuantParameters").mockResolvedValue(emptyParameters);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("says before anything runs that a backtest made here cannot be promoted", async () => {
    renderWithRouter(<QuantLabScreen />);
    expect(await screen.findByText("Backtests run here cannot be promoted to paper today")).toBeInTheDocument();
    expect(screen.getByText(/Quant Lab does not record one/)).toBeInTheDocument();
  });

  it("loads templates and lets the user pick one", async () => {
    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);

    await waitForAsyncEffects();

    const templateButton = await screen.findByRole("button", { name: /Load Hello, Quant Lab template/i });
    await user.click(templateButton);

    const editor = screen.getByLabelText("Script source") as HTMLTextAreaElement;
    expect(editor.value).toContain("Print(\"hi\");");
  });

  it("executes the visible corporate-action mode edit and offers the retained run ledger explorer", async () => {
    const runSpy = vi.spyOn(api, "runQuantScript").mockResolvedValue(successfulRun);
    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();
    await user.selectOptions(screen.getByLabelText("Backtest corporate actions"), "RawPricesWithCanonicalEvents");
    const editor = screen.getByLabelText("Script source") as HTMLTextAreaElement;
    expect(editor.value).toContain('Backtest.WithCorporateActionMode("RawPricesWithCanonicalEvents");');
    await user.click(await getEnabledRunButton());
    await waitFor(() => expect(runSpy).toHaveBeenCalledTimes(1));
    expect(runSpy.mock.calls[0][0].source).toBe(editor.value);
    expect(screen.getByRole("link", { name: "Open run ledger explorer" })).toHaveAttribute("href", "/strategy/run-ledger");
  });

  it("runs a script and renders metrics, console output, and plot", async () => {
    const runSpy = vi.spyOn(api, "runQuantScript").mockResolvedValue(successfulRun);

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    await user.click(await getEnabledRunButton());

    await waitFor(() => expect(runSpy).toHaveBeenCalledTimes(1));
    expect(await screen.findByRole("heading", { name: /Run succeeded/i })).toBeInTheDocument();
    const metricsTable = screen.getByRole("table", { name: "Quant Lab metrics" });
    expect(metricsTable).toHaveTextContent(/Metrics emitted by the Quant Lab script run/i);
    expect(screen.getByText("answer")).toBeInTheDocument();
    expect(screen.getByText("42")).toBeInTheDocument();
    const consoleBlock = screen.getByText("Hello from the Quant Lab.", { selector: "pre" });
    expect(consoleBlock).toBeInTheDocument();
    expect(screen.getByRole("group", { name: "Sine" })).toBeInTheDocument();
  });

  it("labels run evidence when the editor changes before the run completes", async () => {
    const deferredRun = createDeferred<QuantRunResponse>();
    vi.spyOn(api, "runQuantScript").mockReturnValue(deferredRun.promise);

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    const editor = screen.getByLabelText("Script source") as HTMLTextAreaElement;
    await user.clear(editor);
    await user.type(editor, "Print(\"submitted\");");
    await user.click(await getEnabledRunButton());

    await user.clear(editor);
    await user.type(editor, "Print(\"edited\");");

    expect(screen.getByText("Editor changed during this run")).toBeInTheDocument();

    await act(async () => {
      deferredRun.resolve(successfulRun);
      await Promise.resolve();
    });

    expect(await screen.findByRole("heading", { name: /Run succeeded for previous source/i })).toBeInTheDocument();
    expect(screen.getByText("Evidence is for previous source")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Run current edited script source/i })).toHaveTextContent("Run current source");
  });

  it("renders an actionable empty-evidence state for successful runs with no output", async () => {
    vi.spyOn(api, "runQuantScript").mockResolvedValue(noEvidenceSuccessfulRun);

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    await user.click(await getEnabledRunButton());

    expect(await screen.findByRole("heading", { name: /Run succeeded/i })).toBeInTheDocument();
    const emptyEvidenceTitle = screen.getByText("Run completed without runtime evidence");
    expect(emptyEvidenceTitle.closest('[role="status"]')).toHaveTextContent(/Add Print, PrintMetric, or plot calls/i);
  });

  it("renders returned trades as selectable dense rows with a linked detail inspector", async () => {
    vi.spyOn(api, "runQuantScript").mockResolvedValue(successfulRunWithTrades);

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    await user.click(await getEnabledRunButton());

    expect(await screen.findByRole("heading", { name: /Run succeeded/i })).toBeInTheDocument();
    const buyRow = screen.getByRole("row", { name: /select spy buy trade/i });
    const sellRow = screen.getByRole("row", { name: /select spy sell trade/i });

    expect(buyRow).toHaveAttribute("aria-controls", "quant-lab-selected-trade-detail");
    expect(buyRow).toHaveAttribute("aria-expanded", "true");
    expect(sellRow).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: /spy buy trade detail/i })).toHaveTextContent("Net cash impact -$5,124.75");

    await user.click(sellRow);

    expect(sellRow).toHaveAttribute("aria-expanded", "true");
    expect(buyRow).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: /spy sell trade detail/i })).toHaveTextContent("Net cash impact +$5,139.75");
  });

  it("surfaces compilation errors when the script fails", async () => {
    vi.spyOn(api, "runQuantScript").mockResolvedValue(failedRun);

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    await user.click(await getEnabledRunButton());

    expect(await screen.findByRole("heading", { name: /Run finished with errors/i })).toBeInTheDocument();
    expect(screen.getByText(/missing semicolon/i)).toBeInTheDocument();
  });

  it("shows a friendly error when the request fails", async () => {
    vi.spyOn(api, "runQuantScript").mockRejectedValue(new Error("503 — Quant Lab is not enabled"));

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    await user.click(await getEnabledRunButton());

    expect(await screen.findByRole("heading", { name: /Run failed/i })).toBeInTheDocument();
    expect(screen.getAllByText(/Quant Lab is not enabled/i).length).toBeGreaterThan(0);
  });

  it("disables running an empty script with a disabled reason", async () => {
    const runSpy = vi.spyOn(api, "runQuantScript");

    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    const editor = screen.getByLabelText("Script source") as HTMLTextAreaElement;
    await user.clear(editor);
    const runButton = screen.getByRole("button", { name: /Run script/i });

    expect(runButton).toBeDisabled();
    expect(runButton).toHaveAttribute("title", "Enter some script source first.");
    expect(runSpy).not.toHaveBeenCalled();
  });

  it("keeps the parameter panel visible when no runtime parameters are detected", async () => {
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    expect(screen.getByRole("heading", { name: "Parameters" })).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByText("No runtime parameters detected in the current script.")).toBeInTheDocument()
    );
  });

  it("links runtime parameter descriptions to editable controls", async () => {
    vi.mocked(api.extractQuantParameters).mockResolvedValue({
      parameters: [
        {
          name: "lookback",
          label: "Lookback",
          typeName: "int",
          defaultValue: "20",
          description: "Rolling window length",
          min: 1,
          max: 252
        }
      ]
    });

    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    const lookback = await screen.findByLabelText("Lookback parameter");
    expect(lookback).toHaveAttribute("id", "quant-param-lookback");
    expect(lookback).toHaveAttribute("aria-describedby", "quant-param-lookback-description");
    expect(screen.getByText("Rolling window length")).toHaveAttribute("id", "quant-param-lookback-description");
  });

  it("retains but disables stale parameter controls when current-source extraction fails", async () => {
    vi.mocked(api.extractQuantParameters)
      .mockResolvedValueOnce({
        parameters: [
          {
            name: "lookback",
            label: "Lookback",
            typeName: "int",
            defaultValue: "20",
            description: "Rolling window length",
            min: 1,
            max: 252
          }
        ]
      })
      .mockRejectedValueOnce(new Error("extractor unavailable"));
    const runSpy = vi.spyOn(api, "runQuantScript");
    const user = userEvent.setup();
    renderWithRouter(<QuantLabScreen />);
    await waitForAsyncEffects();

    const lookback = await screen.findByLabelText("Lookback parameter");
    expect(lookback).toBeEnabled();

    const editor = screen.getByLabelText("Script source") as HTMLTextAreaElement;
    await user.type(editor, "\nPrint(\"new source\");");

    expect(await screen.findByText(
      /retained values are shown for reference and will not be submitted/i,
      undefined,
      { timeout: 2_000 }
    ))
      .toHaveAttribute("role", "alert");
    expect(lookback).toBeDisabled();
    const runButton = screen.getByRole("button", { name: /Run script/i });
    expect(runButton).toBeDisabled();
    expect(runButton).toHaveAttribute("title", expect.stringMatching(/unavailable for the current source/i));
    expect(runSpy).not.toHaveBeenCalled();
  });
});
