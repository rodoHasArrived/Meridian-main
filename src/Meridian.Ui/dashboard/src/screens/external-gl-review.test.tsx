import { fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";
import { ExternalGlReviewPanel } from "./external-gl-review";

const providers = [{ providerId: "xero", displayName: "Xero", state: "Available" as const, supportsTrialBalance: true }];
const initial = { ledgerBookId: "book-a", providerId: "xero", fundProfileId: "fund-a", periodId: "period-a" };
const period = { periodId: "period-a", startDate: "2026-01-01", endDate: "2026-01-31", label: "January", status: "SoftClosed" };
const revision = { kind: "Import", recordId: "provider-record", sequence: 1, revisionId: "a".repeat(64), status: "Imported",
  recordedAtUtc: "2026-02-01T01:02:00Z", periodStart: period.startDate, periodEnd: period.endDate };
const bridge = { opening: "0", debit: "9007199254740993.0123", credit: "0", closing: "9007199254740993.0123", unexplained: "0" };
const summary = { runId: "run-a", status: "Partial", total: 2, completed: 1, differences: 1, createdAtUtc: revision.recordedAtUtc, requestedBy: "operator" };
const run = { ...summary, periods: [
  { selection: { periodId: period.periodId }, label: "January", status: "Completed", attempts: 1,
    comparison: { isReconciled: false, balanceBasis: "Cumulative", currency: "USD", issues: [], ledgerActivity: [], accounts: [
      { externalAccountId: "100", externalAccountName: "Deposits", meridianAccounts: ["Cash", "Bank"], meridian: bridge,
        provider: { ...bridge, opening: null }, difference: { ...bridge, closing: "0", opening: null },
        meridianJournalIds: ["ledger-1"], externalJournalIds: ["external-1"], issues: ["OffsettingGrossActivity"], firstObserved: period.startDate }
    ] } },
  { selection: { periodId: "period-b" }, status: "Failed", label: "February", attempts: 2, recovery: "Retry after the cooldown." }
] };
const transfer = { packageId: "package-a", periodId: "period-a", currency: "USD", fileHash: "hash-1", format: "XeroManualJournalCsvV1",
  preparedBy: "maker", status: "PendingApproval", debits: "12.25", credits: "12.25", evidenceLinks: ["evidence-1"],
  documents: [{ journalId: "ledger-1", reference: "MRD-demo", accountingDate: period.startDate, lines: [] }] };

function mockWorkspace(options: { result?: unknown; admin?: boolean; failed?: boolean; approved?: boolean; verified?: boolean } = {}) {
  const requests: { url: URL; method: string; body: unknown }[] = [];
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const url = new URL(input, "https://example.test");
    requests.push({ url, method: init?.method ?? "GET", body: init?.body ? JSON.parse(String(init.body)) : null });
    switch (url.pathname) {
      case routes.LedgerBooks: return Response.json([{ ledgerBookId: initial.ledgerBookId, fundProfileId: initial.fundProfileId, baseCurrency: "USD", displayName: "Main" }]);
      case routes.ExternalGlReviewWorkspace: return options.failed ? Response.json({ message: "internal-data" }, { status: 403 }) :
        Response.json({ periods: [period], policies: [], history: { total: 1, offset: 0, limit: 50, revisions: [revision] },
          runs: [summary], transfers: [options.approved ? { ...transfer, status: "Approved", approvedBy: "reviewer" } : transfer],
          canCertify: options.admin ?? true });
      case routes.ExternalGlReviewRevision: return Response.json({ revision, import: {
        summary: { journalCoverage: options.verified ? { source: "xero:journals:v1" } : null }, chartAccounts: [
        { externalAccountId: "100", accountCode: "100", displayName: "Deposits", currency: "USD", isActive: true }
      ], journalEntries: [], trialBalance: [] } });
      case routes.ExternalGlReviewRun:
      case routes.ExternalGlReviewStart:
      case routes.ExternalGlReviewResume: return Response.json(options.result ?? run);
      case routes.ExternalGlReviewDraftPolicy:
      case routes.ExternalGlReviewApproveTransfer: return Response.json({});
      default: throw new Error("Unexpected endpoint " + url.pathname);
    }
  }));
  return requests;
}
const choose = (name: string, value: string) => fireEvent.change(screen.getByLabelText(name), { target: { value } });
afterEach(() => vi.unstubAllGlobals());

describe("External ledger period review", () => {
  it("keeps the close book pinned and compares only explicitly selected revisions", async () => {
    const requests = mockWorkspace();
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    await screen.findByText("Source history");
    expect(screen.getByLabelText("Book to reconcile")).toBeDisabled();
    expect(requests.every(r => r.method === "GET")).toBe(true);
    choose("Current period source", revision.revisionId);
    fireEvent.click(screen.getByRole("button", { name: "Add period" }));
    fireEvent.click(screen.getByRole("button", { name: "Compare 1 selected period" }));
    await screen.findByText("Retry after the cooldown.");
    const match = requests.find(r => r.url.pathname === routes.ExternalGlReviewStart);
    expect(match?.url.searchParams.get("fundProfileId")).toBe(initial.fundProfileId);
    expect(match?.url.searchParams.get("ledgerBookId")).toBe(initial.ledgerBookId);
    expect(match?.body).toEqual({ requestId: expect.any(String), periods: [{ periodId: period.periodId, importRevisionId: revision.revisionId, fetchProvider: false }] });
    expect(screen.getByText("Offsetting Gross Activity")).toBeInTheDocument();
    expect(screen.getByText("First observed 2026-01-01")).toBeInTheDocument();
    expect(screen.getAllByText(/9,007,199,254,740,993.0123/).length).toBeGreaterThan(0);
    fireEvent.click(screen.getByRole("button", { name: "Resume unfinished periods" }));
    await waitFor(() => expect(requests.find(r => r.url.pathname === routes.ExternalGlReviewResume)?.url.searchParams.get("runId")).toBe("run-a"));
    expect(requests.filter(r => r.url.pathname === routes.ExternalGlReviewStart)).toHaveLength(1);
  });

  it("shows aggregate-only agreement, exports the retained receipt and keeps exact component decimals", async () => {
    const group = { definition: { reportingPurpose: "Liquidity", members: ["Cash", "Bank"] },
      contributions: [{ meridianAccount: "Cash", balance: bridge }, { meridianAccount: "Bank", balance: { ...bridge, debit: "0", closing: "0" } }] };
    const account = { ...run.periods[0].comparison!.accounts[0], group, provider: bridge, isMatched: true, issues: [] };
    const result = { ...run, status: "Completed", periods: [{ ...run.periods[0], sourceReceipt: revision, policyId: "revision-1",
      comparison: { ...run.periods[0].comparison, isReconciled: true, accounts: [account] } }] };
    mockWorkspace({ result });
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    await screen.findByText("Source history");
    choose("Current period source", revision.revisionId);
    fireEvent.click(screen.getByRole("button", { name: "Add period" }));
    fireEvent.click(screen.getByRole("button", { name: "Compare 1 selected period" }));
    fireEvent.click(await screen.findByText(/Aggregate agreement only/));
    expect(screen.getByText("Contribution · Cash")).toBeInTheDocument();
    expect(screen.getByText(/Offsetting differences between individual accounts/)).toBeInTheDocument();
    const create = vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:review");
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    try {
      fireEvent.click(screen.getByRole("button", { name: "Download reconciliation evidence (JSON)" }));
      const blob = create.mock.calls[0][0] as Blob;
      expect(JSON.parse(await blob.text())).toEqual(result);
    } finally {
      create.mockRestore();
      click.mockRestore();
    }
  });

  it.each(["trial-balance-file", "quickbooks-fixture", "xero-fixture", "netsuite-fixture", "quickbooks"])(
    "keeps %s without complete retained journal coverage out of mandatory controls", async providerId => {
    mockWorkspace();
    const file = { ...providers[0], providerId };
    renderWithRouter(<ExternalGlReviewPanel providers={[file]} initial={{ ...initial, providerId: file.providerId }}/>);
    await screen.findByText("Source history");
    choose("Retained revision", revision.revisionId);
    fireEvent.click(await screen.findByText("Prepare a mapping from import 1"));
    expect(screen.getByRole("checkbox", { name: "Require reconciliation before closing this book" })).toBeDisabled();
    if (providerId === "trial-balance-file")
      expect(screen.queryByText("Import selected period")).not.toBeInTheDocument();
    else
      expect(screen.getByText("Import selected period")).toBeInTheDocument();
  });

  it("permits a required mapping from a verified live revision", async () => {
    mockWorkspace({ verified: true });
    const live = { ...providers[0], providerId: "xero" };
    renderWithRouter(<ExternalGlReviewPanel providers={[live]} initial={{ ...initial, providerId: live.providerId }}/>);
    await screen.findByText("Source history");
    choose("Retained revision", revision.revisionId);
    fireEvent.click(await screen.findByText("Prepare a mapping from import 1"));
    expect(screen.getByRole("checkbox", { name: "Require reconciliation before closing this book" })).toBeEnabled();
  });

  it("requires a retained chart and rejects duplicate source account names before drafting", async () => {
    const requests = mockWorkspace();
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    await screen.findByText("Source history");
    choose("Retained revision", revision.revisionId);
    fireEvent.click(await screen.findByText("Prepare a mapping from import 1"));
    choose("Mapping name", "Monthly");
    choose("Meridian account 1", "Cash");
    choose("Provider account 1", "100");
    fireEvent.click(screen.getByRole("button", { name: "Add account" }));
    choose("Meridian account 2", "cash ");
    choose("Provider account 2", "100");
    expect(screen.getByRole("button", { name: "Save mapping draft" })).toBeDisabled();
    choose("Meridian account 2", "Bank");
    expect(screen.getByRole("button", { name: "Save mapping draft" })).toBeDisabled();
    choose("Reporting purpose for 100", "Cash reporting");
    fireEvent.click(screen.getByRole("button", { name: "Save mapping draft" }));
    await waitFor(() => expect(requests.find(r => r.url.pathname === routes.ExternalGlReviewDraftPolicy)?.body)
      .toMatchObject({ chartRevisionId: revision.revisionId,
        groups: [{ externalAccountId: "100", reportingPurpose: "Cash reporting" }], accounts: [
        { meridianAccount: "Cash", externalAccountId: "100" }, { meridianAccount: "Bank", externalAccountId: "100" }
      ] }));
  });

  it("sends the reviewed digest, keeps the actor server-owned and hides unapproved downloads", async () => {
    const requests = mockWorkspace();
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    fireEvent.click(await screen.findByText(/January · 1 journal ·/));
    expect(screen.queryByText("Download approved CSV")).not.toBeInTheDocument();
    const approve = screen.getByRole("button", { name: "Approve this file" });
    expect(approve).toBeDisabled();
    choose("Independent transfer approval reference", "approval-1");
    fireEvent.click(approve);
    await waitFor(() => expect(requests.find(r => r.url.pathname === routes.ExternalGlReviewApproveTransfer)?.body)
      .toEqual({ packageId: "package-a", expectedFileHash: "hash-1", approvalReference: "approval-1" }));
  });

  it("offers no certification or download to a non-administrator", async () => {
    mockWorkspace({ admin: false, approved: true });
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    await screen.findByText("Reviewed CSV transfers");
    expect(screen.queryByText("Download approved CSV")).not.toBeInTheDocument();
    expect(screen.queryByText("Approve this file")).not.toBeInTheDocument();
  });

  it("clears inaccessible data and never falls back to sample balances", async () => {
    mockWorkspace({ failed: true });
    renderWithRouter(<ExternalGlReviewPanel providers={providers} initial={initial}/>);
    await screen.findByText(/This review could not be loaded/);
    expect(screen.queryByText("Source history")).not.toBeInTheDocument();
    expect(screen.queryByText(/internal-data/)).not.toBeInTheDocument();
  });
});
