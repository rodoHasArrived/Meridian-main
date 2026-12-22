import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { BrokerAccountChangesPanel, flattenBrokerChanges } from "@/screens/margin-control-center-screen.broker-changes";
import { renderWithRouter } from "@/test/render";
import type { BrokerAccountChangeLog } from "@/types/provider-ownership.types";

const log: BrokerAccountChangeLog = {
  generatedAt: "2026-12-21T16:00:00Z",
  retainedConditionLimit: 200,
  attentionCount: 2,
  accountsWithUnreadableHistory: 0,
  totalTransitionCount: 2,
  transitions: [
    {
      fundAccountId: "22222222-2222-4222-8222-222222222222", providerId: "ibkr", externalAccountId: "U200", connectionId: "ib-live",
      environment: "Live", currency: "USD", previousReportedAt: "2026-12-21T14:00:00Z", previousConfirmedAt: "2026-12-21T15:00:00Z",
      reportedAt: "2026-12-21T15:30:00Z", currentReadComplete: false, needsAttention: true,
      changes: [
        {
          subject: "Margin borrowing", kind: "StoppedReporting", previous: "12,500.00 USD", current: null, needsAttention: true,
          summary: "Margin borrowing: the broker's figures showed 12,500.00 USD borrowed and the later figures cannot show whether there is a loan. Unknown is not repaid."
        }
      ]
    },
    {
      fundAccountId: "11111111-1111-4111-8111-111111111111", providerId: "alpaca", externalAccountId: "PA-1", connectionId: "alpaca-live",
      environment: "Live", currency: "USD", previousReportedAt: "2026-12-21T13:00:00Z", previousConfirmedAt: "2026-12-21T14:30:00Z",
      reportedAt: "2026-12-21T15:00:00Z", currentReadComplete: true, needsAttention: true,
      changes: [
        {
          subject: "Trading block", kind: "Narrowed", previous: "Not blocked", current: "Blocked", needsAttention: true,
          summary: "Trading block: the broker reported \"Not blocked\" and now reports \"Blocked\"."
        },
        {
          subject: "Options trading level", kind: "Widened", previous: "1", current: "2", needsAttention: false,
          summary: "Options trading level: the broker reported level 1 and now reports level 2."
        }
      ]
    }
  ],
  accounts: [
    {
      fundAccountId: "11111111-1111-4111-8111-111111111111", providerId: "alpaca", externalAccountId: "PA-1", environment: "Live",
      retainedConditionCount: 2, earliestReportedAt: "2026-12-21T13:00:00Z", latestConfirmedAt: "2026-12-21T15:45:00Z",
      historyReadable: true, earlierHistoryDropped: false
    },
    {
      fundAccountId: "22222222-2222-4222-8222-222222222222", providerId: "ibkr", externalAccountId: "U200", environment: "Live",
      retainedConditionCount: 2, earliestReportedAt: "2026-12-21T14:00:00Z", latestConfirmedAt: "2026-12-21T15:30:00Z",
      historyReadable: true, earlierHistoryDropped: true
    },
    {
      fundAccountId: "33333333-3333-4333-8333-333333333333", providerId: "robinhood", externalAccountId: "RH-9", environment: "Unknown",
      retainedConditionCount: 0, earliestReportedAt: null, latestConfirmedAt: null, historyReadable: true, earlierHistoryDropped: false
    }
  ],
  notes: ["This is a record of what brokers reported. It authorizes nothing and blocks nothing: order admission and the risk rules apply their own checks."]
};

function rowFor(table: HTMLElement, text: string): HTMLElement {
  const row = within(table).getAllByRole("row").find(candidate => candidate.textContent?.includes(text));
  if (!row) throw new Error(`No row containing ${text}`);
  return row;
}

describe("changes in broker account reports", () => {
  it("gives one row per change, newest first, with both values and the kind of change", async () => {
    const load = vi.fn().mockResolvedValue(log);
    renderWithRouter(<BrokerAccountChangesPanel api={{ load }} />);

    const table = await screen.findByRole("table", { name: "Changes in broker account reports" });
    expect(flattenBrokerChanges(log).map(row => row.change.subject)).toEqual(["Margin borrowing", "Trading block", "Options trading level"]);
    const block = rowFor(table, "Trading block");
    expect(block).toHaveTextContent("alpaca · PA-1");
    expect(block).toHaveTextContent("More restrictive");
    const cells = within(block).getAllByRole("cell").map(cell => cell.textContent);
    expect(cells.indexOf("Not blocked")).toBeGreaterThan(-1);
    expect(cells.indexOf("Blocked")).toBe(cells.indexOf("Not blocked") + 1);
    const subjects = within(table).getAllByRole("row").map(row => row.textContent ?? "");
    expect(subjects.findIndex(text => text.includes("Margin borrowing")))
      .toBeLessThan(subjects.findIndex(text => text.includes("Trading block")));
    expect(rowFor(table, "Options trading level")).toHaveTextContent("Less restrictive");
    expect(screen.getByText(/3 changes shown; 2 flagged for reading\./)).toBeInTheDocument();
    expect(screen.getByText(/No broker was contacted\./)).toBeInTheDocument();
  });

  it("shows a figure the broker stopped reporting as not reported, never as zero or repaid", async () => {
    const load = vi.fn().mockResolvedValue(log);
    renderWithRouter(<BrokerAccountChangesPanel api={{ load }} />);

    const table = await screen.findByRole("table", { name: "Changes in broker account reports" });
    const loan = rowFor(table, "Margin borrowing");
    expect(loan).toHaveTextContent("No longer reported");
    expect(loan).toHaveTextContent("12,500.00 USD");
    expect(loan).toHaveTextContent("Not reported");
    expect(loan).toHaveTextContent("Unknown is not repaid.");
    expect(within(loan).getAllByRole("cell").map(cell => cell.textContent)).not.toContain("0.00 USD");
    expect(loan).toHaveTextContent("The broker did not certify this read as complete.");
  });

  it("says how far back each account was compared, and when nothing is retained yet", async () => {
    const load = vi.fn().mockResolvedValue(log);
    renderWithRouter(<BrokerAccountChangesPanel api={{ load }} />);

    const coverage = await screen.findByRole("region", { name: "How far back each account's history goes" });
    expect(within(coverage).getByText(/alpaca · PA-1 \(Live\): compared from/)).toBeInTheDocument();
    expect(within(coverage).getByText(/ibkr · U200 \(Live\): compared from .*older history was dropped/)).toBeInTheDocument();
    expect(within(coverage).getByText("robinhood · RH-9 (Unknown): No answered report retained yet")).toBeInTheDocument();
    expect(screen.getByLabelText("What to know about these changes")).toHaveTextContent("It authorizes nothing and blocks nothing");
  });

  it("says a history that could not be read is unknown, and does not call it no change", async () => {
    const unreadable: BrokerAccountChangeLog = {
      ...log,
      attentionCount: 0,
      accountsWithUnreadableHistory: 1,
      totalTransitionCount: 0,
      transitions: [],
      accounts: [{ ...log.accounts[0], retainedConditionCount: 0, earliestReportedAt: null, latestConfirmedAt: null, historyReadable: false }]
    };
    renderWithRouter(<BrokerAccountChangesPanel api={{ load: vi.fn().mockResolvedValue(unreadable) }} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("1 account's retained history could not be read. Its changes are unknown, not absent.");
    expect(screen.getByText("alpaca · PA-1 (Live): History could not be read; changes are unknown")).toBeInTheDocument();
    expect(screen.queryByText(/No change is retained/)).not.toBeInTheDocument();
    expect(screen.queryByText(/No change between retained reports/)).not.toBeInTheDocument();
    expect(screen.getByText(/No change could be read for the accounts you may see\./)).toBeInTheDocument();
  });

  it("says when only the newest changes were returned", async () => {
    renderWithRouter(<BrokerAccountChangesPanel api={{ load: vi.fn().mockResolvedValue({ ...log, totalTransitionCount: 300 }) }} />);

    expect(await screen.findByText(/Only the newest 2 of 300 changed reports are shown\./)).toBeInTheDocument();
  });

  it("offers a retry after a failed load and shows the changes once it succeeds", async () => {
    const load = vi.fn().mockRejectedValueOnce(new Error("Gateway timeout")).mockResolvedValueOnce(log);
    renderWithRouter(<BrokerAccountChangesPanel api={{ load }} />);
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Retry loading broker account changes" }));

    expect(await screen.findByRole("table", { name: "Changes in broker account reports" })).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole("alert")).not.toBeInTheDocument());
  });

  it("has no accessibility violations", async () => {
    const { container } = renderWithRouter(<BrokerAccountChangesPanel api={{ load: vi.fn().mockResolvedValue(log) }} />);
    await screen.findByRole("table", { name: "Changes in broker account reports" });

    expect((await axe(container)).violations).toHaveLength(0);
  });
});
