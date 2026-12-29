import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { expect, it, vi } from "vitest";
import type { FundNavKnownOn } from "@/lib/api/period-comparison.api";
import { downloadCsv } from "@/lib/csv";
import { renderWithRouter } from "@/test/render";
import { NavComparisonScreen } from "./nav-comparison-screen";

vi.mock("@/lib/table-workbench", async (load) => ({ ...await load<typeof import("@/lib/table-workbench")>(), loadTableViews: vi.fn(async () => []), saveTableView: vi.fn() }));
vi.mock("@/lib/csv", async (load) => ({ ...await load<typeof import("@/lib/csv")>(), downloadCsv: vi.fn(() => true) }));

const NOTE = "This is not the NAV that was reported or approved on that date.";

function knownOn(overrides: Partial<FundNavKnownOn> = {}): FundNavKnownOn {
  return {
    status: "Ready", reason: null, subject: "Alpha Fund", currency: "USD", basis: "Posted ledger, configured Primary projection",
    current: { label: "As of Nov 30, 2026", start: null, end: "2026-11-30", isPartial: false },
    baseline: { label: "As of Nov 30, 2026", start: null, end: "2026-11-30", isPartial: false },
    lines: [{ key: "total", label: "Total NAV", current: "1054.25", prior: "1050", change: "4.25", percentChange: "0.40", isTotal: true }],
    notes: ["Source: configured Primary posted-ledger projection.", NOTE], generatedAt: "2026-12-20T12:00:00Z",
    lateJournalCount: 1, lateJournalsWithheld: false,
    lateJournals: [{ journalEntryId: "journal-1", periodId: "period-1", accountingTimestamp: "2026-11-30T12:00:00Z",
      recordedAt: "2026-12-10T09:00:00Z", description: "Late fee", totalDebits: "4.25" }],
    ...overrides
  };
}

const pending = () => new Promise<never>(() => undefined);
const BOTH = "/portfolio/nav?navDate=2026-11-30&knownOn=2026-12-05";
function show(service: () => Promise<FundNavKnownOn>, entry = BOTH) {
  const knownOnService = vi.fn(service);
  const view = renderWithRouter(<NavComparisonScreen defaultFundProfileId="fund-alpha" service={pending} trendService={pending}
    booksService={pending} headlineService={pending} knownOnService={knownOnService} />, { initialEntries: [entry] });
  return { ...view, knownOnService, section: within(screen.getByRole("region", { name: "NAV as known on an earlier date" })) };
}

it("asks for nothing until both dates are chosen", () => {
  for (const entry of ["/portfolio/nav", "/portfolio/nav?navDate=2026-11-30", "/portfolio/nav?knownOn=2026-12-05"]) {
    const { knownOnService, section, unmount } = show(pending, entry);
    expect(section.getByText(/Choose both dates/)).toBeVisible();
    expect(knownOnService).not.toHaveBeenCalled();
    unmount();
  }
  const { knownOnService, section } = show(pending, "/portfolio/nav?navDate=2026-11-31&knownOn=2026-12-05");
  expect(section.getByRole("alert")).toHaveTextContent("Invalid date");
  expect(knownOnService).not.toHaveBeenCalled();
});

it("names both sides by when they were recorded and lists the later journals", async () => {
  const { knownOnService, section, container } = show(async () => knownOn());
  const table = await section.findByRole("table", { name: "Recorded then and now" });
  expect(knownOnService).toHaveBeenCalledWith({ fundProfileId: "fund-alpha", navDate: "2026-11-30", knownOn: "2026-12-05" }, expect.anything());
  expect(within(table).getByRole("columnheader", { name: /Recorded by now · USD/ })).toBeVisible();
  expect(within(table).getByRole("columnheader", { name: /Recorded by Dec 5, 2026 · USD/ })).toBeVisible();
  const frame = section.getByRole("group", { name: "What is compared" });
  expect(frame).toHaveTextContent("Recorded by now minus recorded by Dec 5, 2026");
  expect(frame).not.toHaveTextContent("Prior");
  expect(section.getByText(NOTE)).toBeVisible();
  expect(section.getByRole("heading", { name: "Journals recorded after Dec 5, 2026: 1" })).toBeVisible();
  expect(section.getByText(/account for the whole difference. Some may not change NAV/)).toBeVisible();
  const journals = section.getByRole("table", { name: "Journals recorded after Dec 5, 2026" });
  expect(journals).toHaveTextContent("Nov 30, 2026");
  expect(journals).toHaveTextContent("Dec 10, 2026, 09:00 UTC");
  expect(within(journals).getByRole("link", { name: "Late fee" })).toHaveAttribute("href",
    "/accounting/journal-entries/detail?journalEntryId=journal-1&periodId=period-1&fundProfileId=fund-alpha");
  expect((await axe(container)).violations).toEqual([]);
});

it("says when nothing was recorded later", async () => {
  const { section } = show(async () => knownOn({ lateJournalCount: 0, lateJournals: [] }));
  expect(await section.findByText("No journal for this date was recorded later. Both figures are the same.")).toBeVisible();
});

it("gives the count but not the journals without ledger access, and says when the list is cut", async () => {
  const first = show(async () => knownOn({ lateJournalCount: 3, lateJournals: [], lateJournalsWithheld: true }));
  expect(await first.section.findByText("You need ledger report access to see the journals.")).toBeVisible();
  expect(first.section.getByRole("heading", { name: /: 3$/ })).toBeVisible();
  expect(first.section.queryByRole("table", { name: /Journals recorded/ })).toBeNull();
  first.unmount();
  const second = show(async () => knownOn({ lateJournalCount: 140 }));
  expect(await second.section.findByText("Showing the 1 most recently recorded.")).toBeVisible();
});

it("shows an unavailable result as unavailable, without a zero or a claim of no change", async () => {
  const { section } = show(async () => knownOn({ status: "Unavailable", reason: "This needs the posted ledger.", basis: null, lines: [], lateJournalCount: null, lateJournals: [] }));
  expect(await section.findByText("This needs the posted ledger.")).toBeVisible();
  expect(section.queryByRole("table")).toBeNull();
  expect(section.queryByText(/recorded later/)).toBeNull();
  expect(section.getByRole("group", { name: "What is compared" })).toHaveTextContent("BasisNot stated");
});

it("marks both sides by their own names while the NAV date is unfinished", async () => {
  const today = { label: "As of Dec 5, 2026", start: null, end: "2026-12-05", isPartial: true };
  const { section } = show(async () => knownOn({ currency: "EUR", current: today, baseline: today }));
  const table = await section.findByRole("table", { name: "Recorded then and now" });
  expect(section.getByText(/Not final: Recorded by now and Recorded by Dec 5, 2026/)).toBeVisible();
  const frame = section.getByRole("group", { name: "What is compared" });
  expect(frame).toHaveTextContent("CurrencyEUR");
  expect(within(frame).getAllByText("As of Dec 5, 2026 · not final")).toHaveLength(2);
  expect(within(table).getByRole("columnheader", { name: /Recorded by now · EUR/ })).toBeVisible();
  const exportButton = section.getByRole("button", { name: "Export CSV" });
  expect(exportButton).toHaveAttribute("title", expect.stringContaining("Recorded by now: As of Dec 5, 2026 · Recorded by Dec 5, 2026: As of Dec 5, 2026"));
  await userEvent.click(exportButton);
  const header = vi.mocked(downloadCsv).mock.calls.at(-1)![1].split("\n")[0];
  expect(header).toContain("Context · Recorded by now");
  expect(header).toContain("Context · Recorded by Dec 5, 2026");
  expect(header).not.toContain("Context · Current");
});

it("withholds figures and exports when the store cannot prove commit visibility", async () => {
  const reason = "Historical NAV is unavailable because this ledger cannot verify which journals had committed by the cutoff.";
  const { section } = show(async () => knownOn({ status: "Unavailable", reason, lines: [], lateJournalCount: null, lateJournals: [] }));
  expect(await section.findByText(reason)).toBeVisible();
  expect(section.queryByRole("table")).toBeNull();
  expect(section.queryByRole("button", { name: "Export CSV" })).toBeNull();
  expect(section.queryByText(/Both figures are the same/)).toBeNull();
});

it("retries a failed read", async () => {
  const service = vi.fn().mockRejectedValueOnce(new Error("Ledger offline")).mockResolvedValue(knownOn());
  const { section } = show(service);
  expect(await section.findByText(/Ledger offline/)).toBeVisible();
  await userEvent.click(section.getByRole("button", { name: "Retry comparison" }));
  expect(await section.findByRole("table", { name: "Recorded then and now" })).toBeVisible();
});
