import { fireEvent, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { financialBatchApi, type FinancialBatch } from "@/lib/api/financial-batches.api";
import { renderWithRouter } from "@/test/render";
import { FinancialBatchPanel } from "./financial-batch-panel";
import { StatementFetchProgress } from "./statement-fetch-progress";
import type { StatementFetchSchedule } from "@/types";

const account = { accountId: "account-a", accountCode: "CASH-1", institution: "Test bank" };
const at = "2026-06-30T14:00:00Z";
const source = { accountId: "account-a", externalAccountId: "CASH-1", institution: "Test bank", sourceKind: "broker" as const,
  start: "2026-06-01", end: "2026-06-30",
  scope: { fundAccountId: "account-a", ledgerBookId: "book-a", entityId: "entity-a", fundProfileId: "fund-a", periodId: "period-a" } };
const amount = "9007199254740993.01";
const row = { externalTransactionId: "provider-1", tradeDate: source.start, activityType: "fee", cashAmount: "-1", quantity: "0", symbol: "", currency: "USD" };
const draft: FinancialBatch = {
  batchId: "batch-1", version: 5, status: "NeedsAttention", subject: source, reviews: [],
  segments: [{ id: "segment", name: "source.csv", start: source.start, end: source.end, records: 2, pages: 0,
    connectorId: "csv", sourceDigest: "a", canonicalDigest: "b", mappingRevision: "c", stagedAt: at }],
  history: [{ version: 1, actor: "operator", at, action: "Create", status: "Created" }],
  assessment: { selectionDigest: "selection", populationId: "population", included: 2, excluded: 0, duplicates: 0, corrections: 0,
    findings: [{ code: "PossibleDuplicate", message: "Review both activity rows.", candidateId: "match-1",
      incoming: { ...row, externalTransactionId: "provider-2" }, prior: row, segmentId: "segment", sourceRow: 3 }],
    controls: [],
    totals: [{ currency: "USD", count: 2, increase: "0", decrease: "2", issue: "Missing control" }] }
};

async function load() {
  const user = userEvent.setup();
  renderWithRouter(<FinancialBatchPanel accounts={[account]} connectors={[]} profiles={[]} />);
  await user.selectOptions(screen.getByLabelText("Statement account"), account.accountId);
  fireEvent.change(screen.getByLabelText("Accounting period start"), { target: { value: source.start } });
  fireEvent.change(screen.getByLabelText("Accounting period end"), { target: { value: source.end } });
  await user.click(screen.getByRole("button", { name: "Load period" }));
  return user;
}

afterEach(() => vi.restoreAllMocks());

describe("Period statement batches", () => {
  it("keeps exact amounts and explicit decisions, confirms publication and links the server-owned close scope", async () => {
    vi.spyOn(financialBatchApi, "list").mockResolvedValue([draft]);
    const complete: FinancialBatch = { ...draft, status: "Complete", version: 7,
      assessment: { ...draft.assessment!, findings: [], included: 1, duplicates: 1, excluded: 1,
        totals: [{ currency: "USD", count: 1, increase: "0", decrease: "1", residual: "0" }],
        controls: [{ currency: "USD", opening: amount, closing: "9007199254740992.01", evidence: "Report" }] } };
    const change = vi.spyOn(financialBatchApi, "change").mockResolvedValueOnce(complete)
      .mockResolvedValueOnce({ ...complete, version: 9, status: "Accepted", receipt: { acceptedAt: at,
        operationsWorkflowId: "ops-a", runId: "verified-run", closeHandoff: { fundAccountId: account.accountId, entityId: "entity-a", workflowVersion: 8 } } });
    const user = await load();
    await screen.findByLabelText("Opening");
    expect(screen.queryByText("Review publication")).toBeNull();
    await user.selectOptions(screen.getByLabelText("Resolution for row 3"), "Duplicate");
    await user.type(screen.getByLabelText("Opening"), amount);
    await user.type(screen.getByLabelText("Closing"), "9007199254740992.01");
    await user.type(screen.getByLabelText("Evidence reference"), "Report");
    await user.click(screen.getByRole("button", { name: "Save decisions and recheck" }));
    expect(change).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent("enter a reason");
    await user.type(screen.getByLabelText("Reason for row 3"), "Duplicate export");
    await user.click(screen.getByRole("button", { name: "Save decisions and recheck" }));
    expect(change).toHaveBeenCalledWith(expect.objectContaining({ fundAccountId: account.accountId }), draft,
      expect.objectContaining({ action: "Validate", controls: [expect.objectContaining({ opening: amount })],
        decisions: [{ candidateId: "match-1", decision: "Duplicate", rationale: "Duplicate export" }] }));
    await user.click(await screen.findByRole("button", { name: "Review publication" }));
    expect(change).toHaveBeenCalledTimes(1);
    await user.click(screen.getByRole("button", { name: "Publish to reconciliation" }));
    const link = await screen.findByRole("link", { name: "Review close readiness" });
    expect(link.getAttribute("href")).toContain("workflowVersion=8");
    expect(link.getAttribute("href")).toContain("entityId=entity-a");
    expect(link.getAttribute("href")).toContain("periodId=period-a");
  });

  it.each(["Complete", "Accepted", "Interrupted"] as const)("keeps closed %s batches available for inspection only", async status => {
    vi.spyOn(financialBatchApi, "list").mockResolvedValue([{ ...draft, status, isReadOnly: true }]);
    await load();
    expect(await screen.findByText(/This period is closed/)).toBeVisible();
    expect(screen.getByLabelText("Batch history")).toBeVisible();
    expect(screen.queryByRole("button", { name: /Publish|publication|replacement|Cancel batch|Create batch|recheck/i })).toBeNull();
    expect(screen.getByLabelText("Opening")).toBeDisabled();
  });

  it("retains a stale draft until explicit discard and shows omissions in the source inspector", async () => {
    vi.spyOn(financialBatchApi, "list").mockResolvedValue([draft]);
    vi.spyOn(financialBatchApi, "change").mockRejectedValue(new Error("Version changed"));
    vi.spyOn(financialBatchApi, "rows").mockResolvedValue({ total: 1, offset: 0,
      rows: [{ segmentId: "segment", number: 3, outcome: "ReviewedDuplicate", record: row }] });
    const user = await load();
    await user.click(await screen.findByRole("button", { name: "Inspect source rows" }));
    expect(await screen.findByText("ReviewedDuplicate")).toBeVisible();
    await user.type(screen.getByLabelText("Opening"), "5");
    await user.type(screen.getByLabelText("Closing"), "3");
    await user.type(screen.getByLabelText("Evidence reference"), "Report");
    await user.click(screen.getByRole("button", { name: "Save decisions and recheck" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Check statement batch");
    expect(screen.getByLabelText("Opening")).toHaveValue("5");
    await user.click(screen.getByRole("button", { name: "Change period" }));
    await user.click(screen.getByRole("button", { name: "Discard edits" }));
    expect(screen.getByLabelText("Statement account")).toBeVisible();
    expect(screen.queryByText("ReviewedDuplicate")).toBeNull();
  });

  it("does not display a late result under a different period", async () => {
    let resolve!: (rows: FinancialBatch[]) => void;
    vi.spyOn(financialBatchApi, "list").mockImplementationOnce(() => new Promise(r => { resolve = r; })).mockResolvedValueOnce([]);
    const user = await load();
    await user.click(screen.getByRole("button", { name: "Change period" }));
    fireEvent.change(screen.getByLabelText("Accounting period end"), { target: { value: "2026-07-31" } });
    await user.click(screen.getByRole("button", { name: "Load period" }));
    resolve([draft]);
    expect(await screen.findByText("No batch has been opened for this source and period.")).toBeVisible();
    expect(screen.queryByText("Review both activity rows.")).toBeNull();
  });

  it("releases a failed retrieval only with the observed version and a reason", async () => {
    const schedule: StatementFetchSchedule = { scheduleId: "scheduled", accountingScope: null, sourceKind: "broker",
      periodStart: source.start, periodEnd: source.end, sourceInstitution: source.institution, fundAccountId: account.accountId,
      externalAccountId: account.accountCode, enabled: true, lastRunStatus: null, lastRunAtUtc: null, nextDueAtUtc: null,
      cadenceHours: 24, connectorId: "test", mappingProfileId: null, toleranceProfileId: "standard",
      progress: { version: 4, attemptedAt: at, retrievedAt: at, status: "ImportFailed", pages: 2, records: 5,
        hasRetainedDocument: true, attempt: 2 } };
    const release = vi.spyOn(financialBatchApi, "release").mockResolvedValue({ ...schedule.progress!, status: "Released" });
    const refresh = vi.fn().mockResolvedValue(undefined);
    const user = userEvent.setup();
    renderWithRouter(<StatementFetchProgress schedule={schedule} refresh={refresh} />);
    expect(screen.getByText("Run now retries the retained document.")).toBeVisible();
    await user.click(screen.getByText("Request a new delivery instead"));
    expect(screen.getByRole("button", { name: "Release failed delivery" })).toBeDisabled();
    await user.type(screen.getByLabelText("Reason for replacement"), "Corrected source");
    await user.click(screen.getByRole("button", { name: "Release failed delivery" }));
    expect(release).toHaveBeenCalledWith("scheduled", 4, "Corrected source");
    await waitFor(() => expect(refresh).toHaveBeenCalledOnce());
  });
});
