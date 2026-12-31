import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { apiGetJson, apiPostJson } from "@/lib/api";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerBookOperation } from "@/types/ledger-book-operation";
import { BookApprovalPanel } from "./accounting-screen.book-approval";
import { targetBook } from "./accounting-screen.prepare-next-period.test-fixtures";

vi.mock("@/lib/api", async importOriginal => ({ ...await importOriginal<typeof import("@/lib/api")>(), apiGetJson: vi.fn(), apiPostJson: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn() }));

const route = `/api/ledger/books/${targetBook.ledgerBookId}/operation`;
const separate: LedgerBookOperation = { ledgerBookId: targetBook.ledgerBookId, mode: "SeparateReviewers", sequence: 0, canChange: true, history: [] };
const single: LedgerBookOperation = {
  ...separate, mode: "SinglePerson", sequence: 1, history: [{
    ledgerBookId: targetBook.ledgerBookId, sequence: 1, mode: "SinglePerson", declaredBy: "owner", reason: "I run this book alone.",
    recordedAtUtc: "2026-12-30T12:00:00Z"
  }]
};

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
  vi.mocked(apiGetJson).mockResolvedValue(separate);
});

async function openPanel() {
  const user = userEvent.setup();
  render(<BookApprovalPanel />);
  await user.click(screen.getByRole("button", { name: "Review approval setting" }));
  return user;
}

it("lets an administrator turn on one-person approval only with a written reason", async () => {
  vi.mocked(apiPostJson).mockResolvedValue(single);
  const user = await openPanel();
  expect(await screen.findByText("A second person must approve.")).toBeInTheDocument();
  const change = screen.getByRole("button", { name: "Let one person approve" });
  expect(change).toBeDisabled();

  await user.type(screen.getByLabelText("Reason for the change"), " I run this book alone. ");
  await user.click(change);

  expect(apiPostJson).toHaveBeenCalledWith(route, { mode: "SinglePerson", expectedSequence: 0, reason: "I run this book alone." }, expect.anything());
  expect(await screen.findByText("One person may prepare and approve.")).toBeInTheDocument();
  expect(screen.getByText(/Self-attested, not independently reviewed/)).toBeInTheDocument();
  expect(within(screen.getByRole("table", { name: "Approval setting changes" })).getByText("I run this book alone.")).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Require a second person" })).toBeDisabled();
});

it("keeps the typed reason when the setting changed elsewhere and offers a refresh", async () => {
  vi.mocked(apiPostJson).mockRejectedValue(new Error("The setting changed. Refresh and try again."));
  const user = await openPanel();
  await user.type(await screen.findByLabelText("Reason for the change"), "Alone");
  await user.click(screen.getByRole("button", { name: "Let one person approve" }));

  expect(await screen.findByRole("alert")).toHaveTextContent("The setting changed.");
  expect(screen.getByLabelText("Reason for the change")).toHaveValue("Alone");
  vi.mocked(apiGetJson).mockResolvedValue(single);
  await user.click(screen.getByRole("button", { name: "Refresh setting" }));
  expect(await screen.findByText("One person may prepare and approve.")).toBeInTheDocument();
});

it("shows the setting without letting a reader change it", async () => {
  vi.mocked(apiGetJson).mockResolvedValue({ ...single, canChange: false });
  await openPanel();
  expect(await screen.findByText("Only an administrator can change this setting.", { selector: "p" })).toBeInTheDocument();
  expect(screen.getByLabelText("Reason for the change")).toBeDisabled();
  expect(screen.getByRole("button", { name: "Require a second person" })).toBeDisabled();
});
