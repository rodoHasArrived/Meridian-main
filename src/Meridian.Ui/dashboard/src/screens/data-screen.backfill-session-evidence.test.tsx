import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { BackfillBatchReceipts } from "@/screens/data-screen.backfill-batch-receipts";
import { WorkstationBackfillReceipts } from "@/screens/data-screen.backfill-quota";
import { renderWithRouter } from "@/test/render";
import type { BackfillBatchReceipt, BackfillBatchReceiptSummary, BackfillExecutionHistoryRow } from "@/types";

const receipt: BackfillBatchReceipt = {
  revisionId: "a".repeat(64), contentHash: "b".repeat(64), instrument: "MSFT",
  requestedProvider: "composite", servingProvider: "tiingo", granularity: "daily", feed: "daily",
  from: "2026-11-23", to: "2026-11-27", rowCount: 4, calendar: "us-equity-sessions-v1", status: "Partial",
  expectedSessions: ["2026-11-23", "2026-11-24", "2026-11-25", "2026-11-27"],
  receivedSessions: ["2026-11-23", "2026-11-24", "2026-11-26", "2026-11-27"]
};

function summarize({ expectedSessions, receivedSessions, ...evidence }: BackfillBatchReceipt): BackfillBatchReceiptSummary {
  return { ...evidence, expectedSessionCount: expectedSessions?.length ?? null, receivedSessionCount: receivedSessions.length };
}

const run: BackfillExecutionHistoryRow = {
  executionId: "0f23656a059c", scheduleName: "Daily close", trigger: "workstation", scheduleId: "daily-close",
  status: "Completed", startedAt: "2026-11-28T16:00:00Z", completedAt: "2026-11-28T16:00:02Z",
  symbolsProcessed: 1, barsDownloaded: 4, errorMessage: null, fromDate: "2026-11-23", toDate: "2026-11-27",
  symbols: ["MSFT"], autoRemediationTriggerReason: null, autoRemediationAttemptCount: 0,
  autoRemediationLastOutcome: null, autoRemediationIdempotencyKey: null, autoRemediationSla: null,
  requestedProvider: "composite", batchReceipts: [summarize(receipt)]
};

async function inspect(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByText(/Retained batch receipts/));
  const button = await screen.findByRole("button", { name: /^Inspect sessions/ });
  button.focus();
  await user.keyboard("{Enter}");
  return button;
}

afterEach(() => vi.unstubAllGlobals());

describe("Retained session investigation", () => {
  it("explains equal observed and expected counts with different dates, entirely from the run result", async () => {
    const user = userEvent.setup();
    const fetch = vi.fn();
    vi.stubGlobal("fetch", fetch);
    renderWithRouter(<BackfillBatchReceipts receipts={[receipt]} />);
    const origin = await inspect(user);
    expect(screen.getByRole("heading", { name: "MSFT · Session evidence" })).toHaveFocus();
    const select = screen.getByRole("combobox", { name: "Session dates" });
    expect(select).toHaveValue("missing");
    expect(screen.getByRole("list", { name: "missing session dates" })).toHaveTextContent("2026-11-25");
    await user.selectOptions(select, "additional");
    expect(screen.getByRole("list", { name: "additional session dates" })).toHaveTextContent("2026-11-26");
    await user.selectOptions(select, "observed");
    expect(within(screen.getByRole("list", { name: "observed session dates" })).getAllByRole("listitem")).toHaveLength(4);
    await user.click(screen.getByRole("button", { name: "Close session evidence" }));
    expect(origin).toHaveFocus();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("pages observed dates with unknown expectations without calculating missing or additional sessions", async () => {
    const user = userEvent.setup();
    const observed = Array.from({ length: 31 }, (_, day) => `2026-10-${String(day + 1).padStart(2, "0")}`);
    renderWithRouter(<BackfillBatchReceipts receipts={[{
      ...receipt, from: observed[0]!, to: observed[30]!, expectedSessions: null, receivedSessions: observed,
      granularity: "minute", calendar: null, status: "Unknown", rowCount: 5800
    }]} />);
    await inspect(user);
    expect(screen.getAllByRole("option")).toHaveLength(1);
    expect(screen.getByText(/Expected sessions were unavailable/)).toBeVisible();
    expect(screen.getByText(/Showing 1–20 of 31/)).toBeVisible();
    expect(within(screen.getByRole("list", { name: "observed session dates" })).getAllByRole("listitem")).toHaveLength(20);
    await user.click(screen.getByRole("button", { name: "Next dates" }));
    expect(screen.getByText(/Showing 21–31 of 31/)).toBeVisible();
    expect(screen.getByRole("button", { name: "Next dates" })).toBeDisabled();
    expect(screen.getByText("2026-10-31", { selector: "time" })).toBeVisible();
  });

  it("distinguishes a known empty schedule from an unavailable schedule", async () => {
    const user = userEvent.setup();
    renderWithRouter(<BackfillBatchReceipts receipts={[{ ...receipt, expectedSessions: [], receivedSessions: [], rowCount: 0, status: "Complete" }]} />);
    await inspect(user);
    expect(screen.getByRole("option", { name: "Missing (0)" })).toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox"), "missing");
    expect(screen.getByText("No missing dates in this batch.")).toBeVisible();
  });

  it("loads a history receipt on demand and retries an unavailable read without resubmitting the acquisition", async () => {
    const user = userEvent.setup();
    const intradayReceipt: BackfillBatchReceipt = {
      ...receipt, granularity: "5Min", intradayCoverage: { status: "Partial", completeSessions: [] }
    };
    const summary = { ...summarize(receipt), granularity: intradayReceipt.granularity, intradayCoverageStatus: "Partial" };
    const fetch = vi.fn()
      .mockResolvedValueOnce(Response.json({ error: "Receipt store unavailable." }, { status: 503 }))
      .mockResolvedValueOnce(Response.json(intradayReceipt));
    vi.stubGlobal("fetch", fetch);
    renderWithRouter(<WorkstationBackfillReceipts rows={[{ ...run, batchReceipts: [summary] }]} error={null} />);
    await user.click(screen.getByText("Completed"));
    expect(fetch).not.toHaveBeenCalled();
    await inspect(user);
    expect(screen.getByText("Intraday intervals: partial")).toBeVisible();
    expect(screen.getByText("4 observed sessions · 4 expected")).toBeVisible();
    expect(await screen.findByRole("alert")).toHaveTextContent("Session dates could not be loaded.");
    await user.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByRole("list", { name: "missing session dates" })).toHaveTextContent("2026-11-25");
    expect(fetch).toHaveBeenCalledTimes(2);
    for (const [path, options] of fetch.mock.calls) {
      expect(path).toBe(`/api/backfill/executions/0f23656a059c/receipts/${receipt.revisionId}`);
      expect(options.method ?? "GET").toBe("GET");
    }
  });

  it("aborts a pending history read when the operator returns to the summary", async () => {
    const user = userEvent.setup();
    const fetch = vi.fn((_url: string, _options: RequestInit) => new Promise<Response>(() => {}));
    vi.stubGlobal("fetch", fetch);
    renderWithRouter(<BackfillBatchReceipts receipts={[summarize(receipt)]} executionId={run.executionId} />);
    await inspect(user);
    expect(screen.getByText("Loading retained session dates…")).toBeVisible();
    const signal = fetch.mock.calls[0]![1].signal;
    await user.click(screen.getByRole("button", { name: "Close session evidence" }));
    expect(signal?.aborted).toBe(true);
    expect(screen.queryByRole("region", { name: "Session evidence" })).toBeNull();
  });
});
