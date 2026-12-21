import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { Link } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { developmentFixtureHeader } from "@/lib/api/http-client";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { renderWithRouter, TestMemoryRouter } from "@/test/render";
import type { StatementImportCommitResult } from "@/types/statement-import.types";
import { StatementImportPanel } from "./statement-import-panel";
import { StatementReportContinuation } from "./statement-import-panel.report";

const workflowId = "statement-reconciliation-report-0123456789abcdef0123456789abcdef";
const route = `/accounting/statement-import?statementReport=${workflowId}`;
const statusRoute = `/api/workstation/reconciliation/statement-reconciliation-report/${workflowId}`;
const accountingScope = {
  fundProfileId: "fund-profile-alpha",
  ledgerBookId: "5dca0d66-b576-44d9-a24a-9f2651bf163c",
  accountingPeriodId: "44a5b4ac-7068-4775-8978-d76138a9428e",
  asOfDate: "2026-06-30"
};
const operationsWorkflowId = "35995e0d-4726-41c2-9b18-275129868c6a";
const statement = {
  sourceInstitution: "Interactive Brokers", externalAccountId: "U-100", fundAccountId: "1b803ea5-b37a-4f3e-b1a4-96a33632a835",
  periodStart: "2026-06-01", periodEnd: "2026-06-30"
};
const report = {
  ...statement, workflowId, statusRoute, operationsWorkflowId, accountingScope, statementRunId: "stmt-run-77",
  tenantId: "test-tenant", companyId: "test-company", status: "Completed", version: 7,
  updatedAtUtc: "2026-07-02T10:00:00Z", completedAtUtc: "2026-07-02T10:00:00Z",
  artifactGeneration: 2, breakCount: 0, caseCount: 0,
  retainedArtifacts: [{
    artifactId: "reconciliation-report-json", artifactKind: "StatementReconciliationReport",
    fileName: "statement-reconciliation-report.json", byteLength: 1709, retainedAtUtc: "2026-07-02T09:59:00Z",
    contentHashSha256: "a".repeat(64), downloadRoute: "https://example.invalid/artifact"
  }, {
    artifactId: "kind-summary-csv", artifactKind: "StatementKindSummary",
    fileName: "statement-kind-summary.csv", byteLength: 344, retainedAtUtc: "2026-07-02T09:59:00Z",
    contentHashSha256: "c".repeat(64)
  }],
  artifactHistory: [{ generation: 1, manifestContentHashSha256: "b".repeat(64), archivedAtUtc: "2026-07-01T11:00:00Z" }],
  resumeRoute: "https://example.invalid/resume"
};
const waiting = {
  ...report, status: "AwaitingReconciliation", completedAtUtc: null, retainedArtifacts: [],
  breakCount: 2, caseCount: 1, recoveryAction: "Resolve the linked cash break."
};
const receipt: StatementImportCommitResult = {
  runId: "stmt-run-77", status: "Imported", duplicate: false, recordCount: 5, kindSummaries: [],
  breakCount: 1, caseCount: 1, retainedSourcePath: "original", retainedCanonicalPath: "canonical", nextAction: "Review cases",
  statementReconciliationReportWorkflowId: workflowId, statementReconciliationReportStatusRoute: statusRoute,
  operationsWorkflowId, accountingScope
};
const form = { ...statement, sourceKind: "broker" as const, toleranceProfileId: "" };

function respond(body: unknown, init?: ResponseInit) {
  const fetch = vi.fn().mockResolvedValue(Response.json(body, init));
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

const page = (sequence = 0) => <GlobalRefreshProvider sequence={sequence}><StatementImportPanel /></GlobalRefreshProvider>;
const openPage = (url = route) => renderWithRouter(page(), { initialEntries: [url] });

afterEach(() => vi.unstubAllGlobals());

describe("statement reconciliation report", () => {
  it("reads only the generated status endpoint and preserves evidence and close scope on a direct visit", async () => {
    const user = userEvent.setup();
    const fetch = respond(report);
    const { container } = openPage();
    expect(await screen.findByText("Report retained · generation 2")).toBeInTheDocument();
    expect(fetch).toHaveBeenCalledExactlyOnceWith(statusRoute, expect.objectContaining({ signal: expect.any(AbortSignal), cache: "no-store" }));
    expect(fetch.mock.calls[0][1].method).toBeUndefined();
    expect(screen.getByText("Interactive Brokers · ID ending 32a835")).toBeInTheDocument();
    expect(screen.getByText("2026-06-01 to 2026-06-30")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Review reconciliation cases" })).toHaveAttribute("href",
      `/accounting/reconciliation/match?runId=stmt-run-77&fundAccountId=${statement.fundAccountId}&recordScope=1`);
    expect(screen.getByRole("link", { name: "Review close workflow" })).toHaveAttribute("href",
      `/accounting/operations-continuity?workflowId=${operationsWorkflowId}&ledgerBookId=${accountingScope.ledgerBookId}&periodId=${accountingScope.accountingPeriodId}&fundProfileId=${accountingScope.fundProfileId}&fundAccountId=${statement.fundAccountId}&recordScope=1`);
    await user.click(screen.getByText("Audit details"));
    expect(screen.getByText(/statement-reconciliation-report.json/)).toBeVisible();
    expect(screen.getByText(`SHA-256 ${"a".repeat(64)}`)).toBeVisible();
    expect(screen.getByText(/Historical generation 1/)).toBeVisible();
    expect(container.innerHTML).not.toContain("example.invalid");
    expect(container.innerHTML).not.toContain(statement.externalAccountId);
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("loads from the receipt on demand, then hides superseded metadata when refreshed at the same version", async () => {
    const user = userEvent.setup();
    const fetch = respond(report);
    const inline = (sequence: number) => (
      <GlobalRefreshProvider sequence={sequence}>
        <StatementReportContinuation result={receipt} form={form} />
      </GlobalRefreshProvider>
    );
    const { rerender } = renderWithRouter(inline(0));
    expect(fetch).not.toHaveBeenCalled();
    await user.tab();
    await user.keyboard("{Enter}");
    expect(await screen.findByRole("link", { name: "Open report in a new tab" })).toHaveAttribute("href", route);
    fetch.mockResolvedValueOnce(Response.json(waiting));
    rerender(<TestMemoryRouter>{inline(1)}</TestMemoryRouter>);
    expect(await screen.findByText("Reconciliation reopened")).toBeInTheDocument();
    expect(screen.getByText(/Generation 2 is historical/)).toBeInTheDocument();
    expect(screen.getByText(waiting.recoveryAction)).toBeInTheDocument();
    expect(screen.queryByText(/statement-reconciliation-report.json/)).not.toBeInTheDocument();
    expect(fetch).toHaveBeenCalledTimes(2);
    await user.click(screen.getByRole("button", { name: "Hide statement report" }));
    expect(screen.queryByText("Reconciliation reopened")).not.toBeInTheDocument();
  });

  it.each([
    { statementRunId: "another-run" }, { operationsWorkflowId: "77777777-7777-7777-7777-777777777777" },
    { accountingScope: { ...accountingScope, asOfDate: "2026-06-29" } }, { accountingScope: null },
    { externalAccountId: "U-200" }, { fundAccountId: "7b803ea5-b37a-4f3e-b1a4-96a33632a837" }, { sourceInstitution: "Other broker" }, { periodStart: "2026-06-02" }
  ])("withholds metadata if the receipt no longer matches %o", async (fields) => {
    const user = userEvent.setup();
    respond({ ...report, ...fields });
    renderWithRouter(<StatementReportContinuation result={receipt} form={form} />);
    await user.click(screen.getByRole("button", { name: "Review statement report" }));
    expect(await screen.findByText("Report scope mismatch")).toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    expect(screen.queryByText("Audit details")).not.toBeInTheDocument();
  });

  it("does not substitute a bank comparison in progress for the run on an earlier receipt", async () => {
    const user = userEvent.setup();
    const fetch = respond({ ...waiting, statementRunId: "stmt-run-78", operationsWorkflowId: null, artifactGeneration: 1 });
    renderWithRouter(<StatementReportContinuation result={receipt} form={form} />);
    await user.click(screen.getByRole("button", { name: "Review statement report" }));
    expect(await screen.findByText("Report scope mismatch")).toBeInTheDocument();
    expect(screen.queryByText("Audit details")).not.toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it("preserves an exact run selection from the reconciliation workspace", async () => {
    respond(report);
    openPage(`${route}&runId=stmt-run-77`);
    expect(await screen.findByText("Report retained · generation 2")).toBeInTheDocument();
  });

  it.each([
    "runId=previous", "runId=stmt-run-77&runId=previous", "fundAccountId=FUND-B", "ledgerBookId=other",
    "periodId=elsewhere", "statementRunId=unrelated", "fundProfileId=other", "asOfDate=2026-06-28"
  ])("refuses a conflicting scope on a bookmark %s", async filter => {
    respond(report);
    openPage(`${route}&${filter}`);
    expect(await screen.findByText("Report scope mismatch")).toBeInTheDocument();
    expect(screen.queryByText("Audit details")).not.toBeInTheDocument();
  });

  it("does not fetch a mismatched status URL supplied by a receipt", () => {
    const fetch = respond(report);
    renderWithRouter(<StatementReportContinuation result={{ ...receipt, statementReconciliationReportStatusRoute: "//example.invalid" }} form={form} />);
    expect(screen.getByText(/Report unavailable/)).toBeInTheDocument();
    expect(fetch).not.toHaveBeenCalled();
  });

  it.each(["", "bad%2Fid", `${workflowId}&statementReport=${workflowId}`])("rejects an invalid or ambiguous address %s", address => {
    const fetch = respond(report);
    openPage(`/accounting/statement-import?statementReport=${address}`);
    expect(screen.getByText("Invalid statement report link")).toBeInTheDocument();
    expect(fetch).not.toHaveBeenCalled();
  });

  it.each([
    [{ ...report, workflowId: "unrelated" }], [{ ...report, statusRoute: "//example.invalid" }], [{ ...report, retainedArtifacts: [] }],
    [{ ...report, fundAccountId: "all" }], [{ ...report, artifactHistory: [] }],
    [{ ...report, retainedArtifacts: [...report.retainedArtifacts, report.retainedArtifacts[0]] }],
    [{ ...report, artifactGeneration: 3, artifactHistory: [...report.artifactHistory, ...report.artifactHistory] }],
    [{ ...report, caseCount: 1 }], [{ ...report, breakCount: null }], [{ ...report, status: "AwaitingReconciliation" }],
    [report, { status: 206 }], [report, { headers: { [developmentFixtureHeader]: "true" } }]
  ] as [unknown, ResponseInit?][])("rejects incomplete or contradictory report evidence %#", async (body, init) => {
    respond(body, init);
    openPage();
    expect(await screen.findByText(/response is incomplete/)).toBeInTheDocument();
    expect(screen.queryByText("Audit details")).not.toBeInTheDocument();
  });

  it.each([
    ["InputRetained", "Input retained · import pending"], ["Importing", "Import in progress"],
    ["RenderingReconciliationReport", "Generating report"], ["Failed", "Report workflow failed"],
    ["AwaitingReconciliation", "Awaiting reconciliation"]
  ])("distinguishes %s from a completed report", async (status, message) => {
    const importing = status === "InputRetained" || status === "Importing";
    respond({ ...waiting, status, artifactGeneration: 0, artifactHistory: [], failureReason: "/private/exception",
      ...(importing ? { statementRunId: null, operationsWorkflowId: null } : {}) });
    openPage();
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.queryByText(/private/)).not.toBeInTheDocument();
    expect(screen.queryByText("Report completed")).not.toBeInTheDocument();
    if (importing) expect(screen.queryByText("Review close workflow")).not.toBeInTheDocument();
  });

  it("removes evidence on access loss and retries the same read without replaying a command", async () => {
    const user = userEvent.setup();
    const fetch = respond(report);
    const { rerender } = openPage();
    expect(await screen.findByText("Audit details")).toBeInTheDocument();
    fetch.mockResolvedValueOnce(Response.json({ detail: "internal details" }, { status: 403 }));
    rerender(<TestMemoryRouter initialEntries={[route]}>{page(1)}</TestMemoryRouter>);
    expect(await screen.findByText(/reconciliation permissions/)).toBeInTheDocument();
    expect(screen.queryByText("Audit details")).not.toBeInTheDocument();
    expect(screen.queryByText(/internal details/)).not.toBeInTheDocument();
    fetch.mockResolvedValueOnce(Response.json(waiting));
    await user.click(screen.getByRole("button", { name: "Retry loading statement report" }));
    expect(await screen.findByText("Reconciliation reopened")).toBeInTheDocument();
    expect(fetch.mock.calls.map(([path, init]) => [path, init.method ?? "GET"])).toEqual(Array(3).fill([statusRoute, "GET"]));
  });

  it("aborts an earlier read and ignores a late completion after navigation", async () => {
    let finish: (response: Response) => void;
    const fetch = respond(report);
    fetch.mockImplementationOnce(() => new Promise<Response>(resolve => { finish = resolve; }));
    const otherId = "statement-report-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    fetch.mockResolvedValueOnce(Response.json({ ...waiting, workflowId: otherId, statusRoute: statusRoute.replace(workflowId, otherId) }));
    renderWithRouter(<><Link to={route.replace(workflowId, otherId)}>Other report</Link><StatementImportPanel /></>, { initialEntries: [route] });
    await waitFor(() => expect(fetch).toHaveBeenCalledTimes(1));
    await userEvent.setup().click(screen.getByRole("link", { name: "Other report" }));
    expect(await screen.findByText("Reconciliation reopened")).toBeInTheDocument();
    expect(fetch.mock.calls[0][1].signal.aborted).toBe(true);
    await act(async () => finish(Response.json(report)));
    expect(screen.queryByText("Report completed")).not.toBeInTheDocument();
  });
});
