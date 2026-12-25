import { beforeEach, describe, expect, it, vi } from "vitest";
import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { TodayBooksBrief } from "@/components/meridian/today-books-brief";
import { getOperatorBooksBrief } from "@/lib/api/operator-books-brief.api";
import { renderWithRouter } from "@/test/render";
import type { OperatorBooksBrief } from "@/types/operator-books-brief.types";

vi.mock("@/lib/api/operator-books-brief.api", () => ({ getOperatorBooksBrief: vi.fn() }));

const SINCE = "2026-12-23T17:40:00Z";
const nothing: OperatorBooksBrief = {
  since: SINCE,
  asOf: "2026-12-25T08:00:00Z",
  breaks: { state: "Read", reason: null, counts: { opened: 0, reopened: 0, resolved: 0, waived: 0, superseded: 0, dismissed: 0, foundAgain: 0 }, rows: [], hasMore: false },
  corrections: { state: "Read", reason: null, count: 0, rows: [], hasMore: false }
};
const changed: OperatorBooksBrief = {
  ...nothing,
  breaks: {
    ...nothing.breaks,
    counts: { opened: 6, reopened: 0, resolved: 0, waived: 0, superseded: 1, dismissed: 0, foundAgain: 0 },
    hasMore: true,
    rows: [
      { breakId: "case/1", runId: "run-1", fundAccountId: null, ledgerBookId: "book-1", accountingPeriodId: null, title: "Cash difference: custodian balance is higher",
        change: "Superseded", alsoOpened: true, at: "2026-12-24T09:00:00Z", difference: { valueExact: "12345678901234567.123456789", currency: "USD" } },
      { breakId: "case-2", runId: "run-1", fundAccountId: null, ledgerBookId: null, accountingPeriodId: null, title: "Timing difference: late posting",
        change: "Opened", alsoOpened: false, at: "2026-12-24T08:00:00Z", difference: null }
    ]
  },
  corrections: {
    state: "Partial", reason: "Journals are kept by fund, not by account, so this list covers the whole company.", count: null, hasMore: false,
    rows: [{ journalEntryId: "je-1", fundProfileId: "fund-a", ledgerBookId: "book-1", kind: "PriorPeriodAdjustment", postedAt: "2026-12-24T10:00:00Z",
      amount: { valueExact: "450", currency: "USD" } }]
  }
};

const read = vi.mocked(getOperatorBooksBrief);
const summary = () => screen.getByText(/^What changed in your books since/);

async function open() {
  renderWithRouter(<main><TodayBooksBrief since={SINCE} fundAccountId="account-1" /></main>);
  await userEvent.click(summary());
}

describe("TodayBooksBrief", () => {
  beforeEach(() => { read.mockReset(); });

  it("asks for nothing until it is opened, then reads once", async () => {
    read.mockResolvedValue(nothing);
    renderWithRouter(<TodayBooksBrief since={SINCE} fundAccountId="account-1" />);
    expect(summary()).toHaveTextContent("What changed in your books since Dec 23, 2026, 17:40 UTC");
    expect(read).not.toHaveBeenCalled();

    await userEvent.click(summary());
    expect(await screen.findByText("No break opened or closed.")).toBeInTheDocument();
    expect(screen.getByText("No correction was posted.")).toBeInTheDocument();
    expect(read).toHaveBeenCalledWith(SINCE, "account-1", expect.objectContaining({ signal: expect.any(AbortSignal) }));

    await userEvent.click(summary());
    await userEvent.click(summary());
    expect(read).toHaveBeenCalledTimes(1);
  });

  it("lists each change with its exact amount, its record and what may remain", async () => {
    read.mockResolvedValue(changed);
    await open();

    const breaks = within(await screen.findByRole("list", { name: "Reconciliation breaks" })).getAllByRole("listitem");
    expect(breaks[0]).toHaveTextContent("Opened, then replaced by another case; the difference may remain");
    expect(breaks[0]).toHaveTextContent("12,345,678,901,234,567.123456789 USD");
    expect(within(breaks[0]).getByRole("link")).toHaveAttribute("href",
      "/accounting/reconciliation?reconciliationRun=run-1&reconciliationBreak=case%2F1&ledgerBookId=book-1");
    expect(breaks[1]).toHaveTextContent("Amount not known");
    expect(screen.getByText("6 opened, 1 replaced by another case. Each break is counted once, by its latest change.")).toBeInTheDocument();
    expect(screen.getByText("Only the latest 2 are listed.")).toBeInTheDocument();

    const [correction] = within(screen.getByRole("list", { name: "Corrections posted" })).getAllByRole("listitem");
    expect(correction).toHaveTextContent("450.00 USD");
    expect(within(correction).getByRole("link", { name: "Prior-period adjustment" })).toHaveAttribute("href",
      "/accounting/journal-entries/detail?journalEntryId=je-1&fundProfileId=fund-a&ledgerBookId=book-1");
    expect(screen.getByText(/covers the whole company/)).toBeInTheDocument();
    expect(screen.queryByText(/^Posted \d/)).toBeNull();
    expect(screen.getByText(/Lending and automatic adjustments and consolidation eliminations are not included/)).toBeInTheDocument();
    expect(screen.getByText(/Not listed here/)).toBeInTheDocument();
    expect((await axe(document.body)).violations).toEqual([]);
  });

  it("says that an earlier difference has a new case, instead of calling it opened", async () => {
    read.mockResolvedValue({ ...nothing, breaks: { ...nothing.breaks, counts: { ...nothing.breaks.counts!, foundAgain: 12 } } });
    await open();
    expect(await screen.findByText(
      "No break opened or closed. 12 earlier differences were found again and have new cases. They are not counted as opened."
    )).toBeInTheDocument();
  });

  it("never shows a refused, failed or incomplete part as nothing changed", async () => {
    read.mockResolvedValue({
      ...nothing,
      breaks: { state: "Unavailable", reason: null, counts: null, rows: [], hasMore: false },
      corrections: { state: "NotPermitted", reason: null, count: null, rows: [], hasMore: false }
    });
    await open();

    expect(await screen.findByText(/This part could not be read. This does not mean nothing changed./)).toBeInTheDocument();
    expect(screen.getByText("You do not have access to the journal workbench.")).toBeInTheDocument();
    expect(screen.queryByText(/No break opened|No correction was posted/)).toBeNull();

    read.mockResolvedValue({ ...nothing, breaks: { ...nothing.breaks, state: "Partial", reason: "Some closed breaks record no closing time, so they are not listed.", counts: null } });
    await userEvent.click(screen.getByRole("button", { name: "Retry: Reconciliation breaks" }));
    expect(await screen.findByText(/None was found in what could be checked. Some closed breaks record no closing time/)).toBeInTheDocument();
    expect(screen.queryByText("No break opened or closed.")).toBeNull();
  });

  it("offers a retry when the whole read fails", async () => {
    read.mockRejectedValueOnce(new Error("offline")).mockResolvedValueOnce(nothing);
    await open();
    expect(await screen.findByRole("alert")).toHaveTextContent("What changed could not be read. This does not mean nothing changed.");
    await userEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByText("No break opened or closed.")).toBeInTheDocument();
  });

  it("stops reading when it leaves the page", async () => {
    read.mockReturnValue(new Promise(() => undefined));
    const view = renderWithRouter(<TodayBooksBrief since={SINCE} fundAccountId={null} />);
    const details = screen.getByTestId<HTMLDetailsElement>("today-books-brief");
    details.open = true;
    fireEvent(details, new Event("toggle"));
    await waitFor(() => expect(read).toHaveBeenCalled());
    view.unmount();
    expect(read.mock.calls[0][2]?.signal?.aborted).toBe(true);
  });
});
