import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { financialSync, type FinancialConnection, type FinancialRun, type FinancialRunView } from "@/lib/api/financial-sync.api";
import { MemoryRouter } from "react-router-dom";
import { FinancialSyncPanel } from "./data-screen.financial-sync";

const timestamp = "2026-01-08T19:00:00Z";
const run: FinancialRun = {
  runId: "run", itemId: "bank", connectionId: "operating", environment: "sandbox",
  version: 7, startedAt: timestamp, updatedAt: timestamp, status: "NeedsReview",
  retrievalComplete: true, receiptId: null, failureCode: null, verification: "Unavailable", attempt: 1, pageCount: 1,
  counts: { received: 3, accepted: 2, quarantined: 1, excluded: 0, duplicates: 0, pending: 1, posted: 1, removed: 0 }
};

const connection: FinancialConnection = {
  delivery: { outstanding: 3, exhausted: 1, pendingReviewDates: 2, suggestedRunId: "run" },
  itemId: "bank", connectionId: "operating", institution: "Synthetic Bank", accountIds: ["checking"],
  environment: "sandbox", accessStatus: "Linked", canSync: false, lastAttempt: run, lastSuccessfulAt: null, nextDueAt: null
};

function fixture() {
  const detail: FinancialRunView = {
    canRetry: false, canRevalidate: true, canReview: true, canRefetch: true, guidance: "Review missing evidence.",
    excludableIssueIds: ["issue"], detail: {
      run, attempts: [{ number: 1, requestedBy: "operator", refetchReason: null, checkpointVersion: 3, outcome: "Retrieved", pageCount: 1 }],
      pages: [{ attempt: 1, ordinal: 1, requestId: "req-1", received: 3, hasMore: false, digest: "abc" }],
      controls: [{ accountId: "checking", currency: "USD", from: null, through: null, opening: null, inflows: "98765432101234.99999999",
        outflows: "0", expectedClosing: null, observedClosing: null, variance: null, verification: "Unavailable" }],
      exceptions: [{ issueId: "issue", code: "unknown-removal", accountId: "checking", sourceOrdinal: 3, blocking: true, resolved: false }],
      decisions: [], revisions: []
    }
  };
  const api = {
    connections: vi.fn<typeof financialSync.connections>().mockResolvedValue([connection]),
    runs: vi.fn<typeof financialSync.runs>().mockResolvedValue([run]),
    detail: vi.fn<typeof financialSync.detail>().mockResolvedValue(detail),
    sync: vi.fn<typeof financialSync.sync>().mockResolvedValue({}),
    recover: vi.fn<typeof financialSync.recover>().mockResolvedValue(detail),
    decide: vi.fn<typeof financialSync.decide>().mockResolvedValue(detail)
  };
  return { detail, api };
}

afterEach(() => vi.unstubAllGlobals());

describe("Bank activity sync", () => {
  it("links lapsed bank access to the form that restores it", async () => {
    const { api } = fixture();
    api.connections.mockResolvedValue([{ ...connection, accessStatus: "Reconnect" }]);
    render(<MemoryRouter><FinancialSyncPanel services={api} /></MemoryRouter>);
    expect(await screen.findByRole("link", { name: "Restore bank access in provider setup" })).toHaveAttribute("href", "/data/providers?setup=bank");
  });

  it("separates later comparisons from original controls and exposes both revisions", async () => {
    const { api, detail } = fixture();
    api.detail.mockResolvedValue({ ...detail, detail: { ...detail.detail, balanceAssessments: [{
      assessmentId: "new-proof", previousAssessmentId: "prior-proof", recordedAt: timestamp,
      feedReceiptId: "feed-receipt", checkpointVersion: 3, openingRevision: 1, closingRevision: 2,
      movementCount: 2, evidenceDigest: "digest", reason: "Compared",
      control: { accountId: "checking", currency: "USD", from: "2026-01-01", through: "2026-01-31",
        opening: "100", inflows: "12", outflows: "2", expectedClosing: "110", observedClosing: "109.999999",
        variance: "-0.000001", verification: "Variance", openingBatchId: "opening-v1", closingBatchId: "closing-v2" }
    }] } });
    render(<FinancialSyncPanel services={api} />);
    expect(await screen.findByText("Current statement comparisons")).toBeVisible();
    expect(screen.getByText("Original run controls")).toBeVisible();
    expect(screen.getByText("-0.000001")).toBeVisible();
    fireEvent.click(screen.getByText("Statement and feed evidence"));
    expect(screen.getByText(/closing-v2/)).toHaveTextContent("Revision 2");
    expect(screen.getByText(/prior-proof/)).toBeVisible();
    expect(screen.getByText(/feed-receipt/)).toBeVisible();
  });

  it("rejects an unverified comparison that also claims a zero variance", async () => {
    const { api, detail } = fixture();
    api.detail.mockResolvedValue({ ...detail, detail: { ...detail.detail, balanceAssessments: [{
      assessmentId: "missing", previousAssessmentId: null, recordedAt: timestamp,
      feedReceiptId: "feed-receipt", checkpointVersion: 4, openingRevision: null, closingRevision: null,
      movementCount: 0, evidenceDigest: "digest", reason: "MissingClosing",
      control: { ...detail.detail.controls[0], variance: "0" }
    }] } });
    render(<FinancialSyncPanel services={api} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("unavailable");
    expect(screen.queryByText("Current statement comparisons")).not.toBeInTheDocument();
  });

  it("keeps stale comparisons out of the current results while refresh is pending", async () => {
    const { api, detail } = fixture();
    api.detail.mockResolvedValue({ ...detail, detail: { ...detail.detail, balanceRefreshPending: true } });
    render(<FinancialSyncPanel services={api} />);
    expect(await screen.findByText(/Bank evidence changed/)).toBeVisible();
    expect(screen.queryByRole("table", { name: "Current balances by statement window" })).toBeNull();
    expect(api.sync).not.toHaveBeenCalled();
  });

  it("only retries delivery for the account and cycle shown by the server", async () => {
    const { api, detail } = fixture();
    const failure = { accountId: "checking", currency: "USD", code: "worker-expired", attempts: 5, cycle: 2 };
    const published = { ...run, status: "Completed", receiptId: "receipt" };
    api.runs.mockResolvedValue([published]);
    api.detail.mockResolvedValue({ ...detail, canRefetch: false, canReview: false, canRevalidate: false,
      retryableDelivery: failure, detail: { ...detail.detail, run: published, failedDeliveries: [failure] } });
    render(<FinancialSyncPanel services={api} />);
    const retry = await screen.findByRole("button", { name: /Retry delivery/ });
    expect(retry).toBeDisabled();
    expect(screen.getByText(/worker expired/)).toBeInTheDocument();
    fireEvent.change(screen.getByRole("textbox", { name: /Review reason/ }), { target: { value: " Restored worker " } });
    fireEvent.click(retry);
    await waitFor(() => expect(api.recover).toHaveBeenCalledExactlyOnceWith(published, false, expect.any(AbortSignal), undefined,
      { accountId: "checking", currency: "USD", cycle: 2, reason: "Restored worker" }));
    expect(api.sync).not.toHaveBeenCalled();
  });

  it("keeps exact decimals, shows separate outcomes and requires a reason for exclusions", async () => {
    const { api } = fixture();
    const { container } = render(<FinancialSyncPanel services={api} />);
    expect(await screen.findByText("98765432101234.99999999")).toBeInTheDocument();
    expect(screen.getByText(/Reconciliation delivery/)).toHaveTextContent("3 waiting · 2 account dates for review");
    expect(screen.getByText(/1 failed/)).toBeInTheDocument();
    expect(screen.getAllByText("Not available").length).toBeGreaterThanOrEqual(4);
    expect(screen.getByText("0")).toBeInTheDocument();
    expect(screen.getByText("Needs review")).toBeInTheDocument();
    expect(screen.getByText("Unpublished")).toBeInTheDocument();
    expect(screen.getByText("Retrieval complete")).toBeInTheDocument();
    expect(screen.queryByText("Retry run")).not.toBeInTheDocument();
    const exclude = screen.getByRole("button", { name: "Exclude unknown removal" });
    expect(exclude).toBeDisabled();
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.change(screen.getByRole("textbox", { name: /Review reason/ }), { target: { value: "Checked history" } });
    fireEvent.click(exclude);
    await waitFor(() => expect(api.detail).toHaveBeenCalledTimes(2));
    expect(api.decide).toHaveBeenCalledWith(run, "issue", "Exclude", "Checked history", expect.any(AbortSignal));
    expect(api.sync).not.toHaveBeenCalled();
  });

  it("uses server permissions, rejects mismatched evidence and never shows stale actions", async () => {
    const { api, detail } = fixture();
    api.detail.mockResolvedValueOnce({ ...detail, canRevalidate: false, canReview: false, canRefetch: false });
    api.runs.mockResolvedValueOnce(Array.from({ length: 11 }, (_, index) => ({ ...run, runId: index ? "r" + index : run.runId })));
    render(<FinancialSyncPanel services={api} />);
    await screen.findByText("Review missing evidence.");
    expect(screen.queryByText("Exclude unknown removal")).not.toBeInTheDocument();
    expect(screen.queryByText("Revalidate saved rows")).not.toBeInTheDocument();
    api.detail.mockResolvedValueOnce({ ...detail, detail: { ...detail.detail, run: { ...run, itemId: "different" } } });
    fireEvent.click(screen.getByText("Older runs"));
    expect(await screen.findByRole("alert")).toHaveTextContent("unavailable");
    expect(api.runs).toHaveBeenLastCalledWith("bank", 10, 11, expect.any(AbortSignal));
    expect(screen.queryByText("98765432101234.99999999")).not.toBeInTheDocument();
  });

  it("does not resubmit a stale review and reloads via GET only", async () => {
    const { api } = fixture();
    api.recover.mockRejectedValue(new ApiError({ path: "/synthetic", status: 409, detail: "private" }));
    render(<FinancialSyncPanel services={api} />);
    const button = await screen.findByText("Revalidate saved rows");
    fireEvent.click(button);
    fireEvent.click(button);
    expect(await screen.findByRole("alert")).toHaveTextContent("run or connection changed");
    expect(screen.queryByText("private")).not.toBeInTheDocument();
    fireEvent.click(screen.getByText("Reload activity"));
    await screen.findByText("Revalidate saved rows");
    expect(api.recover).toHaveBeenCalledExactlyOnceWith(run, true, expect.any(AbortSignal));
  });

  it("requires an explicit reason to start a fresh retrieval for corrected provider data", async () => {
    const { api } = fixture();
    const { unmount } = render(<FinancialSyncPanel services={api} />);
    const refetch = await screen.findByText("Fetch corrected rows");
    expect(refetch).toBeDisabled();
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "Provider fixed the date" } });
    fireEvent.click(refetch);
    await waitFor(() => expect(api.detail).toHaveBeenCalledTimes(2));
    expect(api.recover).toHaveBeenCalledExactlyOnceWith(run, false, expect.any(AbortSignal), "Provider fixed the date");
    unmount();
  });

  it("aborts evidence reads on navigation and does not substitute development or partial responses", async () => {
    const { api } = fixture();
    api.connections.mockImplementation(() => new Promise(() => {}));
    const { unmount } = render(<FinancialSyncPanel services={api} />);
    const signal = api.connections.mock.calls[0][0];
    act(() => unmount());
    expect(signal.aborted).toBe(true);
    const fetch = vi.fn().mockResolvedValueOnce(new Response("[]", { status: 206 }))
      .mockResolvedValueOnce(new Response("[]", { headers: { "x-meridian-dev-fixture": "true" } }));
    vi.stubGlobal("fetch", fetch);
    const active = new AbortController().signal;
    await expect(financialSync.connections(active)).rejects.toThrow();
    await expect(financialSync.runs("bank/a&b", 0, 11, active)).rejects.toThrow();
    expect(fetch).toHaveBeenLastCalledWith(expect.stringContaining("bank%2Fa%26b"), expect.objectContaining({ cache: "no-store" }));
  });
});
