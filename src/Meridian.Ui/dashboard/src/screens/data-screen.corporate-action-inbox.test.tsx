import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { CorporateActionInboxRegion, CORPORATE_ACTION_CASE_WORKSPACE_ID } from "@/screens/data-screen.corporate-action-inbox";
import { useCorporateActionInboxPanel } from "@/screens/data-screen.corporate-action-inbox.view-model";
import type {
  CorporateActionInboxAcceptResult,
  CorporateActionInboxAcceptRequest,
  CorporateActionInboxResponse,
  CorporateActionProcessingCaseDto,
  CorporateActionProposalEntry
} from "@/types";

const FAN_OUT_BLOCKER =
  "Corporate-action source decisions are read-only until an authoritative service can enumerate every affected tenant/company scope and apply the decision atomically.";

function proposal(overrides: Partial<CorporateActionProposalEntry> = {}): CorporateActionProposalEntry {
  return {
    securityId: "sec-aapl",
    ticker: "AAPL",
    actionType: "Dividend",
    exDate: "2026-07-20",
    recordDate: "2026-07-21",
    payableDate: "2026-08-01",
    amount: 0.25,
    currency: "USD",
    splitFromFactor: null,
    splitToFactor: null,
    winningSource: "exchange-feed",
    agreeingSources: ["exchange-feed", "custodian-feed"],
    dissentingSources: [],
    autoApplied: false,
    proposalId: "proposal-aapl-dividend-v3",
    version: 3,
    proposalState: "ReviewRequired",
    acceptanceScope: {
      tenantId: "tenant-meridian",
      companyId: "company-alpha"
    },
    actionAvailability: {
      canAccept: true,
      canReject: true,
      canCompareEvidence: true,
      blockers: []
    },
    ...overrides
  };
}

function inbox(): CorporateActionInboxResponse {
  return {
    lastIngestAt: "2026-07-05T12:00:00Z",
    stagedCount: 2,
    appliedLastRun: 0,
    duplicatesSkippedLastRun: 1,
    staged: [
      proposal(),
      proposal({
        securityId: "sec-gme",
        ticker: "GME",
        exDate: "2026-08-14",
        amount: 0.24,
        agreeingSources: ["finnhub"],
        dissentingSources: ["custodian-feed"],
        winningSource: "finnhub",
        proposalId: "proposal-gme-dividend-v2",
        version: 2,
        actionAvailability: null
      })
    ],
    errors: ["custodian-feed: timed out"],
    cases: [processingCase()]
  };
}

function processingCase(overrides: Partial<CorporateActionProcessingCaseDto> = {}): CorporateActionProcessingCaseDto {
  return {
    caseId: "case-aapl-dividend",
    proposalId: "proposal-aapl-dividend-v3",
    corporateActionId: "ca-aapl-dividend",
    securityId: "sec-aapl",
    scope: {
      tenantId: "tenant-meridian",
      companyId: "company-alpha"
    },
    state: "AccountingReview",
    version: 1,
    methodologyProfileId: "clearwater-corporate-actions/v1",
    assignedTo: "Avery Reviewer",
    blockedReason: null,
    createdBy: "avery.reviewer",
    createdAtUtc: "2026-07-05T12:05:00Z",
    updatedBy: "avery.reviewer",
    updatedAtUtc: "2026-07-05T12:05:00Z",
    actionAvailability: {
      canAddEvidence: true,
      canRecordConflict: true,
      canResolveConflict: true,
      canManageOptions: false,
      canTransition: true,
      canApproveAccounting: false,
      allowedTransitionTargets: ["ElectionPending"],
      blockers: []
    },
    sourceSnapshot: {
      proposedAction: {
        corpActId: "observed-aapl-dividend",
        securityId: "sec-aapl",
        eventType: "Dividend",
        exDate: "2026-07-20",
        payDate: "2026-08-01",
        dividendPerShare: 0.25,
        currency: "USD",
        splitRatio: null,
        newSecurityId: null,
        distributionRatio: null,
        acquirerSecurityId: null,
        exchangeRatio: null,
        subscriptionPricePerShare: null,
        rightsPerShare: null,
        recordDate: "2026-07-21",
        lifecycleState: "Announced",
        supersedesCorpActId: null,
        redemptionPricePercentOfPar: null,
        payload: { declaredAmount: 0.25 },
        payloadSchemaVersion: 1
      },
      providerIdentity: {
        providerId: "exchange-feed",
        sourceEventId: "event-aapl-dividend",
        sourceEventVersion: "v3",
        observedAtUtc: "2026-07-05T09:55:00Z",
        evidenceHash: "sha256:evidence-dividend-25",
        evidenceReference: "evidence://dividend-25",
        releaseStatus: "AcceptanceEligible"
      },
      displayMetadata: {
        ticker: "AAPL",
        winningSource: "exchange-feed",
        agreeingSources: ["exchange-feed", "custodian-feed"],
        dissentingSources: []
      }
    },
    ...overrides
  };
}

function acceptResult(): CorporateActionInboxAcceptResult {
  return {
    corporateAction: {
      corpActId: "ca-aapl-dividend",
      securityId: "sec-aapl",
      eventType: "Dividend",
      exDate: "2026-07-20",
      payDate: "2026-08-01",
      dividendPerShare: 0.25,
      currency: "USD",
      splitRatio: null,
      newSecurityId: null,
      distributionRatio: null,
      acquirerSecurityId: null,
      exchangeRatio: null,
      subscriptionPricePerShare: null,
      rightsPerShare: null,
      recordDate: "2026-07-21",
      lifecycleState: "Announced",
      supersedesCorpActId: null,
      redemptionPricePercentOfPar: null,
      payload: { declaredAmount: 0.25 },
      payloadSchemaVersion: 1
    },
    audit: {
      auditId: "audit-aapl-dividend",
      securityId: "sec-aapl",
      corporateActionId: "ca-aapl-dividend",
      eventType: "Dividend",
      sourceSystem: "exchange-feed",
      actor: "avery.reviewer",
      recordedAtUtc: "2026-07-05T12:05:00Z",
      sourceRecordId: "proposal-aapl-dividend-v3",
      reason: "Accepted canonical fact",
      correlationId: "correlation-aapl"
    },
    restatement: {
      restatementRequired: true,
      candidates: [{
        reportId: "report-june-v2",
        priorVersionReportId: "report-june-v1",
        periodLabel: "2026-06",
        summary: "Dividend disclosure changed",
        changedLines: [{
          lineKey: "dividend-income",
          previousValue: "0",
          currentValue: "250"
        }]
      }]
    }
  };
}

async function defaultFetchInbox() {
  return inbox();
}

async function defaultAcceptProposal() {
  return acceptResult();
}

function defaultIdempotencyKey() {
  return "test-a";
}

function Harness({
  fetchInbox = defaultFetchInbox,
  acceptProposal = defaultAcceptProposal,
  rejectProposal
}: {
  fetchInbox?: () => Promise<CorporateActionInboxResponse>;
  rejectProposal?: typeof import("@/lib/api").rejectCorporateActionInboxProposal;
  acceptProposal?: (request: CorporateActionInboxAcceptRequest) => Promise<CorporateActionInboxAcceptResult>;
}) {
  const panel = useCorporateActionInboxPanel(fetchInbox, acceptProposal, defaultIdempotencyKey, rejectProposal);
  return <CorporateActionInboxRegion panel={panel} />;
}

describe("CorporateActionInboxRegion", () => {
  it("requires an audited reason, reuses the retry key and refreshes after rejection", async () => {
    const user = userEvent.setup();
    const open = { ...inbox(), staged: [proposal()], stagedCount: 1, cases: [], errors: [] };
    const fetchInbox = vi.fn().mockResolvedValueOnce(open).mockResolvedValue({ ...open, staged: [], stagedCount: 0 });
    const rejectProposal = vi.fn().mockRejectedValueOnce(new Error("Timeout")).mockResolvedValue({
      proposal: { proposalId: "proposal-aapl-dividend-v3", state: "Rejected", version: 4 }, replayed: true
    });
    const acceptProposal = vi.fn();
    render(<Harness fetchInbox={fetchInbox} acceptProposal={acceptProposal} rejectProposal={rejectProposal} />);
    await user.click(await screen.findByRole("button", { name: "Reject proposal" }));
    const dialog = await screen.findByRole("dialog", { name: "Reject Dividend for AAPL?" });
    const confirm = within(dialog).getByRole("button", { name: "Confirm rejection" });
    expect(confirm).toBeDisabled();
    await user.type(within(dialog).getByLabelText("Reason for rejection"), "  Incorrect date  ");
    await user.click(confirm);
    await within(dialog).findByRole("alert");
    await user.click(confirm);
    await screen.findByText("Proposal rejected");
    expect(rejectProposal.mock.calls).toEqual(Array(2).fill([{
      proposalId: "proposal-aapl-dividend-v3", expectedVersion: 3, reason: "Incorrect date", idempotencyKey: "test-a"
    }]));
    expect(acceptProposal).not.toHaveBeenCalled();
    expect(fetchInbox).toHaveBeenCalledTimes(2);
    expect(screen.queryByRole("button", { name: "Reject proposal" })).not.toBeInTheDocument();
  });

  it("preserves source and case review while the server locks source decisions", async () => {
    const user = userEvent.setup();
    const acceptProposal = vi.fn().mockResolvedValue(acceptResult());
    const fetchInbox = vi.fn().mockResolvedValue({
      ...inbox(),
      stagedCount: 1,
      staged: [proposal({
        actionAvailability: {
          canAccept: false,
          canReject: false,
          canCompareEvidence: true,
          blockers: [FAN_OUT_BLOCKER]
        }
      })],
      errors: []
    });
    render(<Harness fetchInbox={fetchInbox} acceptProposal={acceptProposal} />);

    const row = await screen.findByRole("row", { name: /Inspect corporate action case for Dividend on AAPL/i });
    await user.click(row);

    expect(screen.getAllByText("case-aapl-dividend").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Denied by server policy").length).toBeGreaterThan(0);
    const sourceFacts = screen.getByRole("table", { name: "Corporate action source facts and provenance" });
    expect(within(sourceFacts).getByText("0.25 USD")).toBeInTheDocument();
    const accept = screen.getByRole("button", { name: "Accept canonical fact" });
    expect(accept).toBeDisabled();
    expect(accept).toHaveAttribute("title", FAN_OUT_BLOCKER);
    expect(screen.queryByRole("button", { name: /reject/i })).not.toBeInTheDocument();

    await user.click(accept);
    expect(screen.queryByRole("dialog", { name: /Accept Dividend as a canonical fact/i })).not.toBeInTheDocument();
    expect(acceptProposal).not.toHaveBeenCalled();
  });

  it("supports dense keyboard drill-in, locked server actions, precise acceptance, and receipt proof", async () => {
    const user = userEvent.setup();
    const acceptProposal = vi.fn().mockResolvedValue(acceptResult());
    render(<Harness acceptProposal={acceptProposal} />);

    expect((await screen.findAllByText("case-aapl-dividend")).length).toBeGreaterThan(0);
    expect(screen.getByText("Provider ingest partially succeeded")).toBeInTheDocument();
    expect(screen.getAllByText("AccountingReview").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Avery Reviewer").length).toBeGreaterThan(0);
    expect(screen.getAllByText("v3").length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Bulk accept" })).toBeDisabled();

    const aaplRow = screen.getByRole("row", { name: /Inspect corporate action case for Dividend on AAPL/i });
    aaplRow.focus();
    await user.keyboard("{ArrowDown}");
    const gmeRow = screen.getByRole("row", { name: /Inspect corporate action case for Dividend on GME/i });
    expect(gmeRow).toHaveAttribute("aria-selected", "true");
    await user.keyboard("{Enter}");
    await waitFor(() => expect(document.getElementById(CORPORATE_ACTION_CASE_WORKSPACE_ID)).toHaveFocus());
    expect(screen.getAllByText("Authorization not supplied").length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Accept canonical fact" })).toBeDisabled();
    await user.keyboard("{Escape}");
    expect(gmeRow).toHaveFocus();

    await user.click(aaplRow);
    expect(screen.getByText("Entitlement not supplied")).toBeInTheDocument();
    expect(screen.getByText("Basis treatment not supplied")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Submit election" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Approve treatment" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Post accounting" })).not.toBeInTheDocument();
    expect(screen.getByText(/Election submission, treatment approval, and accounting posting remain outside/i)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Accept canonical fact" }));

    const dialog = screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" });
    expect(within(dialog).getByText(/does not confirm entitlement/i)).toBeInTheDocument();
    expect(within(dialog).getByText(/does not confirm entitlement, submit an election, approve GAAP, STAT, tax, or management treatment, change lots, or post journals/i)).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: /Accept Dividend for AAPL as a canonical Security Master fact/i }));

    expect(await screen.findByText("Canonical fact accepted")).toBeInTheDocument();
    expect(screen.getByText(/audit audit-aapl-dividend/i)).toBeInTheDocument();
    expect(screen.getByText(/Restatement review required · 1 candidate/i)).toBeInTheDocument();
    expect(acceptProposal).toHaveBeenCalledWith({
      proposalId: "proposal-aapl-dividend-v3",
      expectedVersion: 3,
      idempotencyKey: "test-a",
      scope: {
        tenantId: "tenant-meridian",
        companyId: "company-alpha"
      }
    });
  });

  it("asks for the pending proposal's impact, and a failed preview leaves acceptance available", async () => {
    const user = userEvent.setup();
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockRejectedValue(new TypeError("Failed to fetch"));
    const acceptProposal = vi.fn().mockResolvedValue(acceptResult());
    render(<Harness acceptProposal={acceptProposal} />);
    await screen.findAllByText("case-aapl-dividend");
    await user.click(screen.getByRole("button", { name: "Accept canonical fact" }));

    const dialog = screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" });
    expect(await within(dialog).findByText("Affected lots and journals are unknown")).toBeInTheDocument();
    expect(fetchSpy.mock.calls.some(([url]) => String(url).endsWith("/source-proposals/proposal-aapl-dividend-v3/impact"))).toBe(true);
    await user.click(within(dialog).getByRole("button", { name: /Accept Dividend for AAPL/ }));
    expect(acceptProposal).toHaveBeenCalledTimes(1);
    fetchSpy.mockRestore();
  });

  it("re-reads the queue on a header refresh but never under an open acceptance confirmation", async () => {
    const user = userEvent.setup();
    const fetchInbox = vi.fn(defaultFetchInbox);
    const view = render(<GlobalRefreshProvider sequence={0}><Harness fetchInbox={fetchInbox} /></GlobalRefreshProvider>);
    const headerRefresh = (sequence: number) => view.rerender(<GlobalRefreshProvider sequence={sequence}><Harness fetchInbox={fetchInbox} /></GlobalRefreshProvider>);
    expect((await screen.findAllByText("case-aapl-dividend")).length).toBeGreaterThan(0);
    expect(screen.queryByRole("button", { name: /Refresh/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retry loading corporate action case queue" })).not.toBeInTheDocument();
    headerRefresh(1);
    await waitFor(() => expect(fetchInbox).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByRole("button", { name: "Accept canonical fact" })).toBeEnabled());

    await user.click(screen.getByRole("button", { name: "Accept canonical fact" }));
    expect(screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" })).toBeInTheDocument();
    headerRefresh(2);
    expect(fetchInbox).toHaveBeenCalledTimes(2);
    expect(screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" })).toBeInTheDocument();
  });

  it("has no automated accessibility violations in loaded case-workspace state", async () => {
    const { container } = render(<Harness />);
    await screen.findAllByText("case-aapl-dividend");
    await waitFor(() => expect(screen.getByRole("treegrid", { name: "Corporate action case queue" })).toBeInTheDocument());

    const results = await axe(container);
    expect(results.violations).toEqual([]);
  });

  it("surfaces accepted provider dissent and pending period validation in the receipt", async () => {
    const user = userEvent.setup();
    const result = acceptResult();
    const acceptProposal = vi.fn().mockResolvedValue({
      ...result,
      sourceConflict: {
        conflictId: "conflict-provider-dissent",
        caseId: "case-aapl-dividend",
        field: "ProviderConsensus",
        description: "Provider observations disagree on the event economics.",
        candidates: [
          { source: "exchange-feed", value: { amount: 0.25 } },
          { source: "custodian-feed", value: { amount: 0.24 } }
        ],
        state: "Open",
        resolution: null,
        caseVersion: 1,
        recordedBy: "avery.reviewer",
        recordedAtUtc: "2026-07-05T12:05:00Z"
      },
      restatement: {
        ...result.restatement!,
        evaluationStatus: "PendingPeriodValidation"
      }
    });
    render(<Harness acceptProposal={acceptProposal} />);

    const row = await screen.findByRole("row", { name: /Inspect corporate action case for Dividend on AAPL/i });
    await user.click(row);
    await user.click(screen.getByRole("button", { name: "Accept canonical fact" }));
    const dialog = screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" });
    await user.click(within(dialog).getByRole("button", { name: /Accept Dividend for AAPL as a canonical Security Master fact/i }));

    expect(await screen.findByText("Canonical fact accepted; source conflict requires resolution")).toBeInTheDocument();
    expect(screen.getByText("Open source conflict · ProviderConsensus")).toBeInTheDocument();
    expect(screen.getByText(/conflict-provider-dissent · exchange-feed, custodian-feed/i)).toBeInTheDocument();
    expect(screen.getByText(/Period validation pending · 1 candidate/i)).toBeInTheDocument();
  });

  it("renders accepted durable cases returned outside the staged collection", async () => {
    const fetchInbox = vi.fn().mockResolvedValue({
      ...inbox(),
      stagedCount: 0,
      staged: [],
      cases: [processingCase({
        caseId: "case-accepted-aapl-dividend",
        proposalId: "proposal-accepted-aapl-dividend",
        state: "TermsConfirmed"
      })]
    });
    render(<Harness fetchInbox={fetchInbox} />);

    expect((await screen.findAllByText("case-accepted-aapl-dividend")).length).toBeGreaterThan(0);
    expect(screen.getAllByText("TermsConfirmed").length).toBeGreaterThan(0);
    expect(screen.getByText(/1 durable processing case; no staged corporate actions awaiting review/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Accept canonical fact" })).toBeDisabled();
  });

  it("renders supplied calendar dates as time elements with unchanged text and leaves unsupplied dates as plain text", async () => {
    const user = userEvent.setup();
    const fetchInbox = vi.fn().mockResolvedValue({
      ...inbox(),
      stagedCount: 1,
      staged: [proposal({ recordDate: null })],
      cases: [],
      errors: []
    });
    render(<Harness fetchInbox={fetchInbox} />);

    const row = await screen.findByRole("row", { name: /Inspect corporate action case for Dividend on AAPL/i });
    const queueExDate = within(row).getByText("2026-07-20");
    expect(queueExDate.tagName).toBe("TIME");
    expect(queueExDate).toHaveAttribute("datetime", "2026-07-20");
    expect(queueExDate).toHaveClass("block", "font-mono", "text-foreground");

    await user.click(row);
    const workspace = document.getElementById(CORPORATE_ACTION_CASE_WORKSPACE_ID) as HTMLElement;
    const summaryValue = (label: string) => {
      const term = within(workspace).getAllByText(label).find((element) => element.tagName === "DT") as HTMLElement;
      return term.nextElementSibling as HTMLElement;
    };

    const exDate = summaryValue("Ex-date");
    expect(exDate.textContent).toMatch(/^2026-07-20 \(.+\)$/);
    expect(within(exDate).getByText("2026-07-20")).toHaveAttribute("datetime", "2026-07-20");

    const payableDate = summaryValue("Payable date");
    expect(payableDate).toHaveTextContent(/^2026-08-01$/);
    expect(within(payableDate).getByText("2026-08-01").tagName).toBe("TIME");

    const recordDate = summaryValue("Record date");
    expect(recordDate).toHaveTextContent(/^Not available$/);
    expect(recordDate.querySelector("time")).toBeNull();

    const sourceFacts = within(workspace).getByRole("table", { name: "Corporate action source facts and provenance" });
    expect(within(sourceFacts).getByText("2026-07-20")).toHaveAttribute("datetime", "2026-07-20");
    expect(within(sourceFacts).getByText("2026-08-01")).toHaveAttribute("datetime", "2026-08-01");
    const recordDateFact = within(sourceFacts).getByRole("row", { name: /Record date/ });
    // The winning value is the cell after the field name, whether the field is a row header or a cell.
    const recordDateCells = within(recordDateFact).getAllByRole("cell");
    const recordDateValue = recordDateCells[recordDateCells.findIndex((cell) => cell.textContent === "Record date") + 1];
    expect(recordDateValue).toHaveTextContent(/^Not available$/);
    expect(recordDateFact.querySelector("time")).toBeNull();
    expect(within(sourceFacts).getByText("0.25 USD").tagName).toBe("TD");

    await user.click(screen.getByRole("button", { name: "Accept canonical fact" }));
    const dialog = screen.getByRole("dialog", { name: "Accept Dividend as a canonical fact?" });
    const dialogExDate = within(dialog).getByText("2026-07-20");
    expect(dialogExDate.tagName).toBe("TIME");
    expect(dialogExDate).toHaveAttribute("datetime", "2026-07-20");
  });

  it("keeps the unsupplied ex-date of a durable case without a source snapshot as plain text", async () => {
    const fetchInbox = vi.fn().mockResolvedValue({
      ...inbox(),
      stagedCount: 0,
      staged: [],
      cases: [processingCase({ sourceSnapshot: null })],
      errors: []
    });
    const { container } = render(<Harness fetchInbox={fetchInbox} />);

    const row = await screen.findByRole("row", { name: /Inspect corporate action case/i });
    const exDate = within(row).getAllByText("Not available").find((element) => element.classList.contains("block") && element.classList.contains("font-mono")) as HTMLElement;
    expect(exDate.tagName).toBe("SPAN");
    expect(exDate).toHaveClass("block", "font-mono", "text-foreground");
    expect(container.querySelector("time")).toBeNull();
  });

  it("has no automated accessibility violations with date elements in an open case workspace", async () => {
    const user = userEvent.setup();
    const { container } = render(<Harness />);

    await user.click(await screen.findByRole("row", { name: /Inspect corporate action case for Dividend on AAPL/i }));
    expect(container.querySelectorAll("time[datetime]").length).toBeGreaterThan(0);

    expect((await axe(container)).violations).toEqual([]);
  });
});
