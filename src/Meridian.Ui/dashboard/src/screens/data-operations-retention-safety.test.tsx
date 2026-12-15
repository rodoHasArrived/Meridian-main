import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as lifecycleApi from "@/lib/api/market-data-lifecycle.api";
import { MarketDataRetentionSafety } from "@/screens/data-operations-retention-safety";
import type {
  MarketDataArchiveIntegrityReport,
  MarketDataArchiveRetrievalPreview,
  MarketDataDispositionPreview,
  MarketDataDispositionReceiptLog,
  MarketDataPreservationHold,
  MarketDataPreservationHoldRegister,
  StorageUsageReport
} from "@/types/market-data-lifecycle.types";

vi.mock("@/lib/api/market-data-lifecycle.api", () => ({
  getMarketDataDispositionPreview: vi.fn(),
  getMarketDataPreservationHolds: vi.fn(),
  placeMarketDataPreservationHold: vi.fn(),
  releaseMarketDataPreservationHold: vi.fn(),
  getMarketDataDispositionReceipts: vi.fn(),
  getMarketDataArchiveIntegrity: vi.fn(),
  getMarketDataArchiveRetrievalPreview: vi.fn(),
  retrieveMarketDataArchive: vi.fn(),
  getStorageUsageByInformationClass: vi.fn()
}));

const api = vi.mocked(lifecycleApi);

const activeHold: MarketDataPreservationHold = {
  holdId: "hold-gld",
  reason: "Vendor price challenge",
  symbols: ["GLD"],
  from: "2024-01-01",
  to: "2024-03-31",
  eventTypes: [],
  placedBy: "ops-lead",
  placedAtUtc: "2026-12-01T09:00:00Z",
  releasedBy: null,
  releasedAtUtc: null,
  releaseReason: null
};

const releasedHold: MarketDataPreservationHold = {
  ...activeHold,
  holdId: "hold-old",
  reason: "Year-end audit",
  releasedBy: "controller",
  releasedAtUtc: "2026-11-01T09:00:00Z",
  releaseReason: "Audit closed"
};

function register(holds: MarketDataPreservationHold[], revision = 4): MarketDataPreservationHoldRegister {
  return { revision, activeCount: holds.filter((hold) => !hold.releasedAtUtc).length, holds };
}

const hostPreview: MarketDataDispositionPreview = {
  generatedAtUtc: "2026-12-07T12:00:00Z",
  policy: { retentionDays: 365, authority: "ImplicitDefault", explanation: "365 days is the maintenance sweep's built-in fallback; no retention period is configured on the host." },
  cutoffUtc: "2025-12-07T12:00:00Z",
  holdRevision: 4,
  holdRegisterProblem: null,
  activeHoldCount: 1,
  coverage: [{ sourceName: "Retained backtests", status: "Complete", dependencyCount: 1, detail: null }],
  dependencyCoverageComplete: true,
  basisFingerprint: "basis-abc",
  candidateCount: 3,
  truncated: false,
  eligibleCount: 1,
  eligibleBytes: 1024,
  blockedCount: 2,
  blockedBytes: 3072,
  items: [
    {
      relativePath: "IWM/Trade/2024-01-03.jsonl", sizeBytes: 1024, lastWriteUtc: "2024-01-03T21:00:00Z",
      scope: { symbol: "IWM", eventType: "Trade", periodStart: "2024-01-03", periodEnd: "2024-01-03" },
      decision: "Eligible", blockingReferences: [], explanation: "No hold or retained dependent covers this file.", fileFingerprint: "f1"
    },
    {
      relativePath: "GLD/Trade/2024-01-02.jsonl", sizeBytes: 1024, lastWriteUtc: "2024-01-02T21:00:00Z",
      scope: { symbol: "GLD", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
      decision: "BlockedByPreservationHold", blockingReferences: ["hold-gld"], explanation: "Preserved by 1 active preservation hold(s).", fileFingerprint: "f2"
    },
    {
      relativePath: "SPY/Trade/2024-01-02.jsonl", sizeBytes: 2048, lastWriteUtc: "2024-01-02T21:00:00Z",
      scope: { symbol: "SPY", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
      decision: "BlockedByRetainedDependency", blockingReferences: ["strategy-run:run-7"], explanation: "Read by 1 retained record(s).", fileFingerprint: "f3"
    }
  ],
  limitations: ["Receipts do not make deleted files recoverable."]
};

const receiptLog: MarketDataDispositionReceiptLog = {
  totalReceipts: 2,
  interruptedReceiptIds: ["r-9"],
  receipts: [
    {
      schemaVersion: 1, receiptId: "r-9", executionId: "exec-9", phase: "Intent", recordedAtUtc: "2026-12-06T02:00:00Z",
      policy: { retentionDays: 365, authority: "ImplicitDefault", explanation: "" }, basisFingerprint: "b", holdRevision: 3, coverage: [],
      preservedCount: 2, files: [{ relativePath: "QQQ/Trade/2023-01-03.jsonl", sizeBytes: 512, contentSha256: "abc123", outcome: "Planned", detail: null }], note: ""
    },
    {
      schemaVersion: 1, receiptId: "r-8", executionId: "exec-8", phase: "Outcome", recordedAtUtc: "2026-12-05T02:00:00Z",
      policy: { retentionDays: 365, authority: "ImplicitDefault", explanation: "" }, basisFingerprint: "b", holdRevision: 3, coverage: [],
      preservedCount: 1, files: [{ relativePath: "DIA/Trade/2023-01-03.jsonl", sizeBytes: 256, contentSha256: "def456", outcome: "Deleted", detail: null }], note: ""
    }
  ]
};

const archiveReport: MarketDataArchiveIntegrityReport = {
  checkedAtUtc: "2026-12-10T08:00:00Z",
  totalReceipts: 3,
  archivedPartitionCount: 2,
  checkedCount: 2,
  truncated: false,
  verifiedCount: 1,
  missingCount: 0,
  alteredCount: 1,
  unreadableCount: 0,
  unverifiableCount: 0,
  items: [
    {
      logicalPath: "GLD/Trade/2024-01-02.jsonl", scope: { symbol: "GLD", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
      targetTier: "Warm", targetRelativePath: "warm/GLD/Trade/2024-01-02.jsonl.gz", receiptId: "tr-1", archivedAtUtc: "2026-12-01T03:00:00Z",
      expectedSha256: "aaa", actualSha256: "aaa", sourceStillPresent: false, status: "Verified",
      explanation: "The archived data matches the hash recorded when it was archived."
    },
    {
      logicalPath: "SLV/Trade/2024-01-02.jsonl", scope: { symbol: "SLV", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
      targetTier: "Warm", targetRelativePath: "warm/SLV/Trade/2024-01-02.jsonl.gz", receiptId: "tr-2", archivedAtUtc: "2026-12-02T03:00:00Z",
      expectedSha256: "bbb", actualSha256: "ccc", sourceStillPresent: false, status: "Altered",
      explanation: "The archived data no longer matches the hash recorded when it was archived."
    }
  ],
  failedTransitions: [
    { logicalPath: "USO/Trade/2024-01-02.jsonl", sourceRelativePath: "hot/USO/Trade/2024-01-02.jsonl", targetTier: "Warm", sourceRetained: true, recordedAtUtc: "2026-12-03T03:00:00Z", detail: "IOException: disk full" }
  ],
  limitations: ["Read-only: archived files were opened and hashed; nothing was moved, deleted or changed."]
};

const usageReport: StorageUsageReport = {
  measuredAtUtc: "2026-12-14T12:00:00Z",
  totalBytes: 3072,
  totalFiles: 3,
  truncated: false,
  classes: [
    { informationClass: "MarketData", description: "Market-data partitions.", bytes: 2048, files: 2, contributors: [{ name: "hot", bytes: 2048, files: 2 }] },
    { informationClass: "FinancialAndOperationalRecords", description: "Ledgers and other records.", bytes: 1024, files: 1, contributors: [{ name: "ledger", bytes: 1024, files: 1 }] }
  ],
  marketData: {
    logicalPartitions: 1, multiTierPartitions: 1, additionalCopyBytes: 1024,
    byTier: [{ name: "Hot", bytes: 1024, files: 1 }, { name: "Warm", bytes: 1024, files: 1 }],
    byEventType: [{ name: "Trade", bytes: 2048, files: 2 }],
    byAge: [{ name: "Under 7 days", bytes: 2048, files: 2 }],
    multiTierExamples: ["GLD/Trade/2024-01-02.jsonl"]
  },
  limitations: ["Read-only: file sizes were listed; nothing was opened, moved or deleted."]
};

function primeReads(holds: MarketDataPreservationHold[] = [activeHold, releasedHold]) {
  api.getMarketDataDispositionPreview.mockResolvedValue(hostPreview);
  api.getMarketDataPreservationHolds.mockResolvedValue(register(holds));
  api.getMarketDataDispositionReceipts.mockResolvedValue(receiptLog);
  api.getMarketDataArchiveIntegrity.mockResolvedValue(archiveReport);
  api.getStorageUsageByInformationClass.mockResolvedValue(usageReport);
}

function renderPanel() {
  return render(<MemoryRouter><MarketDataRetentionSafety /></MemoryRouter>);
}

afterEach(() => {
  vi.resetAllMocks();
});

describe("MarketDataRetentionSafety", () => {
  it("shows the host's decisions with their authority, and links a preserved file to the backtest that needs it", async () => {
    primeReads();
    renderPanel();

    const summary = await screen.findByLabelText("Retention disposition summary");
    expect(within(summary).getByText("365 days")).toBeInTheDocument();
    expect(within(summary).getByText("Built-in fallback (not configured)")).toBeInTheDocument();
    expect(within(summary).getByText("Complete")).toBeInTheDocument();

    const table = screen.getByLabelText("Expired market-data files and their retention decisions");
    expect(within(table).getByText("Eligible for disposal")).toBeInTheDocument();
    expect(within(table).getByText("Preserved by hold")).toBeInTheDocument();
    expect(within(table).getByText("Hold: Vendor price challenge")).toBeInTheDocument();
    const runLink = within(table).getByRole("link", { name: "Retained backtest run" });
    expect(runLink).toHaveAttribute("href", "/strategy/promotions?runId=run-7");
    expect(runLink.closest("li")).toHaveAttribute("title", "strategy-run:run-7");
    expect(screen.getByText("Receipts do not make deleted files recoverable.")).toBeInTheDocument();
    expect(api.getMarketDataDispositionPreview).toHaveBeenCalledWith(undefined);
  });

  it("previews a what-if period without treating it as host policy, then returns to the host's policy", async () => {
    const user = userEvent.setup();
    primeReads();
    renderPanel();
    await screen.findByLabelText("Retention disposition summary");

    const period = screen.getByLabelText("What-if period (days)");
    await user.type(period, "0");
    await user.click(screen.getByRole("button", { name: "Preview" }));
    expect(screen.getByRole("alert")).toHaveTextContent("at least 1");
    expect(api.getMarketDataDispositionPreview).toHaveBeenCalledTimes(1);

    await user.clear(period);
    await user.type(period, "30");
    await user.click(screen.getByRole("button", { name: "Preview" }));
    await waitFor(() => expect(api.getMarketDataDispositionPreview).toHaveBeenLastCalledWith(30));

    await user.click(screen.getByRole("button", { name: "Use host policy" }));
    await waitFor(() => expect(api.getMarketDataDispositionPreview).toHaveBeenLastCalledWith(undefined));
  });

  it("places a hold the host records, then refreshes the preview against the new register", async () => {
    const user = userEvent.setup();
    primeReads();
    api.placeMarketDataPreservationHold.mockResolvedValue({ ...activeHold, holdId: "hold-new", reason: "Audit request", symbols: ["IWM"], from: null, to: null, placedBy: "ops-lead" });
    renderPanel();
    await screen.findByLabelText("Retention disposition summary");

    const form = screen.getByRole("form", { name: "Place a preservation hold" });
    await user.click(within(form).getByRole("button", { name: "Place hold" }));
    expect(within(form).getByRole("alert")).toHaveTextContent("Give a reason");
    expect(api.placeMarketDataPreservationHold).not.toHaveBeenCalled();

    await user.type(within(form).getByLabelText("Reason"), "Audit request");
    await user.type(within(form).getByLabelText("Symbols"), "iwm");
    expect(within(form).getByText("Covers: IWM · every event type · all dates")).toBeInTheDocument();
    await user.click(within(form).getByRole("button", { name: "Place hold" }));

    await waitFor(() => expect(api.placeMarketDataPreservationHold).toHaveBeenCalledWith({
      reason: "Audit request", symbols: ["IWM"], from: null, to: null, eventTypes: []
    }));
    expect(await screen.findByText(/Hold placed by ops-lead on IWM/)).toBeInTheDocument();
    expect(api.getMarketDataDispositionPreview).toHaveBeenCalledTimes(2);
  });

  it("requires a release reason, keeps the released record, and explains a refused release", async () => {
    const user = userEvent.setup();
    primeReads();
    api.releaseMarketDataPreservationHold.mockRejectedValueOnce(new ApiError({ path: "/api/storage/lifecycle/holds/hold-gld/release", status: 403 }));
    renderPanel();

    const active = await screen.findByLabelText("Active preservation holds");
    await user.click(within(active).getByRole("button", { name: "Release…" }));
    expect(within(active).getByRole("button", { name: "Release hold" })).toBeDisabled();
    await user.type(within(active).getByLabelText("Release reason"), "Challenge resolved");
    await user.click(within(active).getByRole("button", { name: "Release hold" }));

    expect(await screen.findByText(/needs the Manage storage permission/)).toBeInTheDocument();
    expect(api.releaseMarketDataPreservationHold).toHaveBeenCalledWith("hold-gld", "Challenge resolved");
    // The operator's reason is still there to retry with.
    expect(within(active).getByLabelText("Release reason")).toHaveValue("Challenge resolved");

    await user.click(screen.getByRole("button", { name: "Show 1 released hold" }));
    const released = screen.getByLabelText("Released preservation holds");
    expect(within(released).getByText(/Released by controller/)).toHaveTextContent("Audit closed");
  });

  it("distinguishes a writer capacity limit from an age rule in the same receipt log", async () => {
    primeReads();
    api.getMarketDataDispositionReceipts.mockResolvedValue({
      ...receiptLog,
      receipts: [
        {
          ...receiptLog.receipts[0],
          policy: { retentionDays: 0, maxTotalBytes: 4097, authority: "HostConfiguration", explanation: "" }
        },
        receiptLog.receipts[1]
      ]
    });
    renderPanel();

    const receipts = within(await screen.findByLabelText("Retained disposal receipts"));
    expect(receipts.getByText(/Storage limit of 4,097 bytes · Host configuration/)).toBeInTheDocument();
    expect(receipts.getByText(/365 days · Built-in fallback/)).toBeInTheDocument();
    expect(receipts.queryByText(/0 days/)).not.toBeInTheDocument();
    expect(screen.getByText(/The host checks any storage limit separately/)).toBeInTheDocument();
  });

  it("flags an intent receipt without an outcome and lists each deleted file with its hash", async () => {
    const user = userEvent.setup();
    primeReads();
    renderPanel();

    expect(await screen.findByText("1 retention run did not record an outcome")).toBeInTheDocument();
    const receipts = screen.getByLabelText("Retained disposal receipts");
    expect(within(receipts).getByText("Intent · no outcome")).toBeInTheDocument();
    expect(within(receipts).getByText(/1 of 1 files deleted/)).toBeInTheDocument();

    const showButtons = within(receipts).getAllByRole("button", { name: "Show files" });
    await user.click(showButtons[1]);
    expect(within(receipts).getByText(/DIA\/Trade\/2023-01-03.jsonl .* Deleted · sha256 def456/)).toBeInTheDocument();
  });

  it("says the capability is unavailable instead of showing empty results when the host does not register it", async () => {
    const unavailable = new ApiError({ path: "/api/storage/lifecycle/holds", status: 503 });
    api.getMarketDataDispositionPreview.mockRejectedValue(unavailable);
    api.getMarketDataPreservationHolds.mockRejectedValue(unavailable);
    api.getMarketDataDispositionReceipts.mockRejectedValue(unavailable);
    api.getMarketDataArchiveIntegrity.mockRejectedValue(unavailable);
    api.getStorageUsageByInformationClass.mockRejectedValue(unavailable);
    renderPanel();

    expect(await screen.findByText("The disposition preview is not available on this host")).toBeInTheDocument();
    expect(screen.getByText("The hold register is not available on this host")).toBeInTheDocument();
    expect(screen.getByText("Archive checks are not available on this host")).toBeInTheDocument();
    expect(await screen.findByText("Storage lifecycle services are not registered on this host.")).toBeInTheDocument();
    expect(screen.queryByLabelText("Retention disposition summary")).not.toBeInTheDocument();
    expect(screen.queryByText(/No retention run has deleted/)).not.toBeInTheDocument();
    // Unavailable is not a failed read, so there is nothing to retry.
    expect(screen.queryByRole("button", { name: "Retry loading market-data retention safety" })).not.toBeInTheDocument();
  });

  it("puts an archive that changed since it was archived first, and lists a migration that did not complete", async () => {
    primeReads();
    renderPanel();

    const archive = await screen.findByLabelText("Archived partitions");
    expect(screen.getByText("1 archived partition no longer matches what was archived")).toBeInTheDocument();
    const rows = within(archive).getAllByRole("listitem");
    expect(rows[0]).toHaveTextContent("Changed since archived");
    expect(rows[0]).toHaveTextContent("SLV Trade · 2024-01-02 · Warm tier");
    expect(rows[1]).toHaveTextContent("Matches archived hash");
    const failed = screen.getByLabelText("Failed tier migrations");
    expect(within(failed).getByText(/to the Warm tier .* original kept/)).toBeInTheDocument();
    // The check itself is read-only; only the verified archive whose original is gone offers a retrieval preview.
    expect(screen.getByRole("button", { name: "Check again" })).toBeInTheDocument();
    expect(within(rows[0]).queryByRole("button", { name: "Preview retrieval" })).not.toBeInTheDocument();
    expect(within(rows[1]).getByRole("button", { name: "Preview retrieval" })).toBeInTheDocument();
  });

  it("retrieves only after a read-only preview and a reason, bound to the reviewed receipt", async () => {
    primeReads();
    const preview: MarketDataArchiveRetrievalPreview = {
      preparedAtUtc: "2026-12-10T08:05:00Z", logicalPath: "GLD/Trade/2024-01-02.jsonl",
      scope: { symbol: "GLD", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
      receiptId: "tr-1", archivedAtUtc: "2026-12-01T03:00:00Z", archiveTier: "Warm",
      archiveRelativePath: "warm/GLD/Trade/2024-01-02.jsonl.gz", archiveBytes: 120, destinationTier: "Hot",
      destinationRelativePath: "hot/GLD/Trade/2024-01-02.jsonl", expectedSha256: "aaa", actualSha256: "aaa",
      readiness: "Retrievable", canRetrieve: true,
      explanation: "The archive matches its receipt and the original location is free.",
      limitations: ["Retrieval copies the archive back; the archived copy is never removed or changed."]
    };
    api.getMarketDataArchiveRetrievalPreview.mockResolvedValue(preview);
    api.retrieveMarketDataArchive.mockResolvedValue({
      status: "Retrieved", retrievalId: "rv-1", destinationRelativePath: "hot/GLD/Trade/2024-01-02.jsonl",
      materializedSha256: "aaa", materializedBytes: 60, explanation: "The archive was kept.", assessment: preview
    });
    const user = userEvent.setup();
    renderPanel();

    await user.click(await screen.findByRole("button", { name: "Preview retrieval" }));
    const panel = await screen.findByLabelText("Retrieval preview for GLD/Trade/2024-01-02.jsonl");
    expect(api.getMarketDataArchiveRetrievalPreview).toHaveBeenCalledWith("GLD/Trade/2024-01-02.jsonl");
    expect(within(panel).getByText("Can be retrieved")).toBeInTheDocument();
    expect(within(panel).getByText("hot/GLD/Trade/2024-01-02.jsonl")).toBeInTheDocument();

    const submit = within(panel).getByRole("button", { name: "Retrieve verified copy" });
    expect(submit).toBeDisabled();
    expect(api.retrieveMarketDataArchive).not.toHaveBeenCalled();

    await user.type(within(panel).getByLabelText("Reason for retrieval"), "Re-run Q1 attribution");
    await user.click(submit);

    await waitFor(() => expect(api.retrieveMarketDataArchive).toHaveBeenCalledWith({
      logicalPath: "GLD/Trade/2024-01-02.jsonl", expectedReceiptId: "tr-1", reason: "Re-run Q1 attribution"
    }));
    expect(await screen.findByText("Retrieved to hot/GLD/Trade/2024-01-02.jsonl")).toBeInTheDocument();
  });

  it("shows a stale-preview refusal from the host and the refreshed assessment", async () => {
    primeReads();
    const preview: MarketDataArchiveRetrievalPreview = {
      preparedAtUtc: "2026-12-10T08:05:00Z", logicalPath: "GLD/Trade/2024-01-02.jsonl", scope: null, receiptId: "tr-1",
      archivedAtUtc: null, archiveTier: "Warm", archiveRelativePath: "warm/GLD/Trade/2024-01-02.jsonl.gz", archiveBytes: 1,
      destinationTier: "Hot", destinationRelativePath: "hot/GLD/Trade/2024-01-02.jsonl", expectedSha256: "aaa", actualSha256: "aaa",
      readiness: "Retrievable", canRetrieve: true, explanation: "ok", limitations: []
    };
    api.getMarketDataArchiveRetrievalPreview.mockResolvedValue(preview);
    api.retrieveMarketDataArchive.mockRejectedValue(new ApiError({
      path: "/api/storage/lifecycle/archive-retrieval",
      status: 409,
      responseBody: JSON.stringify({
        status: "StalePreview", retrievalId: null, destinationRelativePath: null, materializedSha256: null, materializedBytes: null,
        explanation: "The archive record changed since the preview was prepared.",
        assessment: { ...preview, receiptId: "tr-9", readiness: "AlreadyAvailable", canRetrieve: false, explanation: "A file already exists at the original location." }
      })
    }));
    const user = userEvent.setup();
    renderPanel();

    await user.click(await screen.findByRole("button", { name: "Preview retrieval" }));
    const panel = await screen.findByLabelText("Retrieval preview for GLD/Trade/2024-01-02.jsonl");
    await user.type(within(panel).getByLabelText("Reason for retrieval"), "audit");
    await user.click(within(panel).getByRole("button", { name: "Retrieve verified copy" }));

    expect(await screen.findByText("The archive record changed; nothing was retrieved")).toBeInTheDocument();
    expect(screen.getByText("Already in place")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retrieve verified copy" })).not.toBeInTheDocument();
  });

  it("measures storage use by information class, keeping financial records apart from market data", async () => {
    primeReads();
    renderPanel();

    const classes = await screen.findByLabelText("Storage use by information class");
    const rows = within(classes).getAllByRole("listitem");
    expect(rows[0]).toHaveTextContent("Market data");
    expect(rows[0]).toHaveTextContent("66.7%");
    expect(rows[1]).toHaveTextContent("Financial and operational records");
    expect(screen.getByText(/1 partition is stored in more than one tier/)).toBeInTheDocument();
    expect(within(screen.getByLabelText("Partitions stored in more than one tier")).getByText("GLD/Trade/2024-01-02.jsonl")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Measure again" })).toBeInTheDocument();
  });
});
