import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { buildCorporateActionCalendarEvents, CorporateActionEventCalendar } from "@/screens/corporate-action-event-calendar";
import { buildCorporateActionInboxModel } from "@/screens/data-screen.corporate-action-inbox.view-model";
import type { CorporateActionCaseProjection, CorporateActionProposalEntry } from "@/types";

function row(overrides: Partial<CorporateActionProposalEntry> = {}) {
  return buildCorporateActionInboxModel({
    lastIngestAt: "2026-07-05T12:00:00Z", stagedCount: 1, appliedLastRun: 0, duplicatesSkippedLastRun: 0, errors: [], cases: [],
    staged: [{ securityId: "sec-aapl", ticker: "AAPL", actionType: "Dividend", exDate: "2026-07-20", recordDate: "2026-07-21", payableDate: "2026-08-01",
      amount: 0.25, currency: "USD", splitFromFactor: null, splitToFactor: null, winningSource: "exchange-feed", agreeingSources: ["exchange-feed"], dissentingSources: [], autoApplied: false,
      proposalId: "proposal-aapl", ...overrides }]
  }).rows[0];
}

it("keeps ex, record, payment and true election deadlines distinct without inventing a deadline", () => {
  const source = row();
  expect(buildCorporateActionCalendarEvents([source]).map((event) => [event.kind, event.date])).toEqual([
    ["Ex-date", "2026-07-20"], ["Record date", "2026-07-21"], ["Payable date", "2026-08-01"]
  ]);
  source.durableCase = { dueAt: "2026-07-22", elections: [{ optionLabel: "Cash option", quantity: "2", deadline: "2026-07-19T16:30:00Z", status: "Pending" }] } as CorporateActionCaseProjection;
  expect(buildCorporateActionCalendarEvents([source]).some((event) => event.kind === "Election deadline")).toBe(false);
  source.electionCalendar = { evidenceState: "Available", messages: [], cutoffs: [{ id: "custodian", label: "Cash option", deadlineAt: "2026-07-19T16:30:00Z", source: "Custodian notice", evidenceReference: "document://notice/v2" }] };
  const events = buildCorporateActionCalendarEvents([source]);
  expect(events[0]).toMatchObject({ kind: "Election deadline", date: "2026-07-19" });
  expect(events[0].retainedValue).toContain("2026-07-19T16:30:00Z");
  expect(events[0].retainedValue).toContain("document://notice/v2");
  expect(events.some((event) => event.date === "2026-07-22")).toBe(false);
});

it("changes month and sends keyboard event selection to the existing case workspace", async () => {
  const select = vi.fn();
  const source = row();
  const { rerender, container } = render(<><CorporateActionEventCalendar rows={[source]} selectedRowId={null} onSelectRow={select} workspaceId="case-workspace" /><div id="case-workspace">Case workspace</div></>);
  const exDate = screen.getByRole("button", { name: /Inspect Ex-date for AAPL/ });
  exDate.focus();
  await userEvent.keyboard("{ArrowRight}");
  expect(screen.getByRole("button", { name: /Inspect Record date for AAPL/ })).toHaveFocus();
  await userEvent.keyboard("{ArrowLeft}");
  expect(exDate).toHaveFocus();
  await userEvent.keyboard("{Enter}");
  expect(select).toHaveBeenCalledWith(source.rowId);
  expect(exDate).toHaveAttribute("aria-controls", "case-workspace");
  rerender(<><CorporateActionEventCalendar rows={[source]} selectedRowId={source.rowId} onSelectRow={select} workspaceId="case-workspace" /><div id="case-workspace">Case workspace</div></>);
  expect(screen.getByRole("button", { name: /Inspect Ex-date for AAPL/ })).toHaveAttribute("aria-pressed", "true");
  await userEvent.selectOptions(screen.getByRole("combobox", { name: "Corporate action calendar month" }), "2026-08");
  expect(screen.queryByRole("button", { name: /Inspect Ex-date/ })).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: /Inspect Payable date for AAPL/ })).toBeVisible();
  expect(within(screen.getByRole("grid")).getByText("2026-08-01")).toBeVisible();
  expect((await axe(container)).violations).toEqual([]);
});

it("withholds invalid dates and clears a month that is no longer in the filtered records", async () => {
  const { rerender } = render(<CorporateActionEventCalendar rows={[row()]} selectedRowId={null} onSelectRow={vi.fn()} workspaceId="case" />);
  await userEvent.selectOptions(screen.getByRole("combobox"), "2026-08");
  const invalid = row({ exDate: "2026-02-30", recordDate: null, payableDate: null });
  rerender(<CorporateActionEventCalendar rows={[invalid]} selectedRowId={null} onSelectRow={vi.fn()} workspaceId="case" />);
  expect(screen.getByText("No valid retained event dates in the filtered cases.")).toBeVisible();
  expect(screen.queryByRole("combobox")).not.toBeInTheDocument();
  expect(buildCorporateActionCalendarEvents([invalid])).toEqual([]);
});
