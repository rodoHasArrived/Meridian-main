import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as integrityApi from "@/lib/api/audit-integrity.api";
import { ApiError } from "@/lib/api-errors";
import { LedgerAuditCheckPanel } from "@/screens/accounting-screen.ledger-audit-check";
import type { LedgerAuditCheckStatusDto } from "@/types";

vi.mock("@/lib/api/audit-integrity.api", () => ({
  getLedgerAuditCheckStatus: vi.fn(),
  runLedgerAuditCheck: vi.fn()
}));

const api = vi.mocked(integrityApi);
const path = "/api/ledger/audit-checks";

const passed: LedgerAuditCheckStatusDto = {
  intervalHours: 24,
  newJournalsLimit: 1000,
  newJournals: 12,
  isOverdue: false,
  postingBlocked: false,
  latest: {
    checkId: 7,
    trigger: "Scheduled",
    startedAtUtc: "2026-12-25T08:59:00Z",
    completedAtUtc: "2026-12-25T09:00:00Z",
    succeeded: true,
    chainedEvents: 4210
  }
};

afterEach(() => {
  vi.resetAllMocks();
});

describe("LedgerAuditCheckPanel", () => {
  it("shows the latest result on load without starting a check", async () => {
    api.getLedgerAuditCheckStatus.mockResolvedValue(passed);
    render(<LedgerAuditCheckPanel />);

    expect(await screen.findByText(/4,210 audit events checked; 12 journals posted since/)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.queryByText(/overdue/)).not.toBeInTheDocument();
    expect(api.runLedgerAuditCheck).not.toHaveBeenCalled();
  });

  it("warns that an overdue check leaves changes unnoticed, without claiming posting is blocked", async () => {
    api.getLedgerAuditCheckStatus.mockResolvedValue({ ...passed, isOverdue: true });
    render(<LedgerAuditCheckPanel />);

    expect(await screen.findByText("The full ledger check is overdue")).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("says posting is blocked after a failed check, and clears it when a new check passes", async () => {
    api.getLedgerAuditCheckStatus.mockResolvedValue({
      ...passed,
      postingBlocked: true,
      latest: { ...passed.latest!, succeeded: false, failureKind: "CoverageMismatch", detail: "Retained facts disagree." }
    });
    api.runLedgerAuditCheck.mockResolvedValue({ ...passed, latest: { ...passed.latest!, trigger: "OnDemand", requestedBy: "controller" } });
    render(<LedgerAuditCheckPanel />);
    expect(await screen.findByRole("alert")).toHaveTextContent("new postings are blocked");
    expect(screen.getByRole("alert")).toHaveTextContent("Retained facts disagree.");

    await userEvent.click(screen.getByRole("button", { name: "Run full check" }));

    expect(await screen.findByText(/on request by controller/)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("keeps the latest result when another check is already running", async () => {
    api.getLedgerAuditCheckStatus.mockResolvedValue(passed);
    api.runLedgerAuditCheck.mockRejectedValue(new ApiError({ path, status: 409 }));
    render(<LedgerAuditCheckPanel />);
    await screen.findByText(/4,210 audit events checked/);

    await userEvent.click(screen.getByRole("button", { name: "Run full check" }));

    expect(await screen.findByText("Check already running")).toBeInTheDocument();
    expect(screen.getByText(/4,210 audit events checked/)).toBeInTheDocument();
  });

  it.each([403, 501])("stays out of the way when the server answers %i", async (status) => {
    api.getLedgerAuditCheckStatus.mockRejectedValue(new ApiError({ path, status }));
    const { container } = render(<LedgerAuditCheckPanel />);

    await waitFor(() => expect(container).toBeEmptyDOMElement());
  });
});
