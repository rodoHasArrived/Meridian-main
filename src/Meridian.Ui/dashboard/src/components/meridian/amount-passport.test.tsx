import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { AmountPassportProvider, AmountPassportTrigger } from "./amount-passport";
// Exercise the real rail without making navigation assertions depend on cold Vite chunk transforms.
import "./amount-passport-drawer";
import { amountPassportHref, getAmountPassport, readAmountPassportLink } from "@/lib/amount-passport-api";
import { ApiError } from "@/lib/api-errors";
import { createAmountPassport, passportIdentity } from "@/test/amount-passport-fixtures";
import { TestMemoryRouter } from "@/test/render";
import { useLocation, useNavigate } from "react-router-dom";

vi.mock("@/lib/amount-passport-api", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/amount-passport-api")>(), getAmountPassport: vi.fn()
}));

describe("Amount passport rail", () => {
  beforeEach(() => vi.resetAllMocks());

  it("forwards a shared condition description to the keyboard-operable passport button", async () => {
    const proof = createAmountPassport();
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<>
      <p id="amount-condition">The source has not supplied a reconciliation condition.</p>
      <AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} ariaDescribedBy="amount-condition" />
    </>);
    const trigger = screen.getByRole("button", { name: /Inspect Posting/ });
    expect(trigger).toHaveAttribute("aria-describedby", "amount-condition");
    expect(trigger).toHaveAccessibleDescription("The source has not supplied a reconciliation condition.");
    trigger.focus();
    await userEvent.keyboard("{Enter}");
    expect(await screen.findByRole("dialog", { name: "Amount passport" })).toBeVisible();
    expect(getAmountPassport).toHaveBeenCalledWith(proof.reference.identity, expect.anything());
  });

  it.each([false, true])("discards the selected passport when the dossier tab changes within the same route and scope (incoming hash: %s)", async (incomingHash) => {
    const proof = createAmountPassport();
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    function SwitchTab() {
      const navigate = useNavigate();
      const location = useLocation();
      return <button type="button" onClick={() => { void navigate({ search: "?tab=ledger", hash: location.hash }); }}>Ledger tab</button>;
    }
    const hash = incomingHash ? new URL(amountPassportHref(proof.reference.identity), "https://meridian.invalid").hash : "";
    render(<TestMemoryRouter initialEntries={[`/records/instrument/security-1?tab=positions${hash}`]}>
      <AmountPassportProvider enabled scopeKey="same-book-period" session="operator">
        <SwitchTab />
        <AmountPassportTrigger selection={{ label: "Position source", reference: proof.reference }} />
      </AmountPassportProvider>
    </TestMemoryRouter>);
    const tab = screen.getByRole("button", { name: "Ledger tab" });
    if (!incomingHash) await userEvent.click(screen.getByRole("button", { name: /Inspect Position source/ }));
    expect(await screen.findByRole("heading", { name: proof.label })).toBeVisible();
    fireEvent.click(tab);
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Amount passport" })).not.toBeInTheDocument());
    expect(screen.queryByText(proof.exactValue!)).not.toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledOnce();
  });

  it("opens by keyboard, copies a reusable address, preserves the work surface and compares a second period", async () => {
    const before = createAmountPassport();
    const nextIdentity = passportIdentity({ revision: "2", subjectId: "new:line:debit",
      scope: { ...before.reference.identity.scope, periodId: "period-2" } });
    const after = createAmountPassport(nextIdentity, "Cash debit in August", "175");
    vi.mocked(getAmountPassport).mockImplementation(async identity => identity.revision === "1" ? before : after);
    const user = userEvent.setup();
    render(<TestMemoryRouter><AmountPassportProvider enabled scopeKey="scope" session="operator">
      <input aria-label="Filter postings" defaultValue="cash" />
      <AmountPassportTrigger selection={{ label: "July posting", displayValue: "$125.50", reference: before.reference }} />
      <AmountPassportTrigger selection={{ label: "August posting", displayValue: "$175.00", reference: after.reference }} />
    </AmountPassportProvider></TestMemoryRouter>);
    const trigger = screen.getByRole("button", { name: /Inspect July posting/ });
    trigger.focus();
    await user.keyboard("{Enter}");
    const rail = await screen.findByRole("dialog", { name: "Amount passport" });
    await within(rail).findByText("Complete");
    expect(rail).toHaveTextContent("HardClosed");
    expect(rail).toHaveTextContent("View allowed");
    expect(rail).toHaveTextContent("Cannot amend");
    expect(screen.getByRole("textbox", { name: "Filter postings" })).toHaveValue("cash");
    const width = within(rail).getByRole("slider", { name: "Rail width" });
    fireEvent.change(width, { target: { value: "33" } });
    expect(rail.style.width).toBe("33rem");
    const copy = within(rail).getByRole("button", { name: "Copy stable link" });
    copy.focus();
    await user.keyboard("{Enter}");
    await within(rail).findByText("Link copied.");
    const link = new URL(await navigator.clipboard.readText());
    expect(readAmountPassportLink(link.hash)).toEqual(before.reference.identity);
    expect(link.href).not.toContain("July");
    await user.click(within(rail).getByRole("button", { name: "Pin for comparison" }));
    await user.keyboard("{Escape}");
    await waitFor(() => expect(trigger).toHaveFocus());

    await user.click(screen.getByRole("button", { name: /Inspect August posting/ }));
    const comparison = await screen.findByRole("region", { name: "Comparison baseline" });
    expect(await within(comparison).findByText("125.50")).toBeVisible();
    expect(screen.getByText("175")).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Open full investigation" }));
    expect(screen.getByRole("button", { name: "Return to rail" })).toBeVisible();
    expect((await axe(screen.getByRole("dialog"))).violations).toEqual([]);
  });

  it("reopens a stable link, withholds cached proof after a session change and checks authority again", async () => {
    const proof = createAmountPassport(passportIdentity(), "Private posting name", "7789.75");
    const initialEntries = [amountPassportHref(proof.reference.identity).replace("/workstation", "")];
    vi.mocked(getAmountPassport).mockResolvedValueOnce(proof).mockRejectedValueOnce(new ApiError({ path: "passport", status: 403 }));
    const viewFor = (session: string) => <TestMemoryRouter initialEntries={initialEntries}>
      <AmountPassportProvider enabled scopeKey="same" session={session}><main>Ledger Explorer</main></AmountPassportProvider>
    </TestMemoryRouter>;
    const view = render(viewFor("earlier operator"));
    expect(await screen.findByRole("heading", { name: "Private posting name" })).toBeVisible();
    view.rerender(viewFor("different operator"));
    expect(screen.queryByText("7789.75")).not.toBeInTheDocument();
    const denial = await screen.findByRole("alert");
    expect(denial).toHaveTextContent("Permission denied");
    expect(denial).toHaveTextContent("Posted ledger amount");
    expect(screen.queryByText("Private posting name")).not.toBeInTheDocument();
  });

  it("does not display complete proof with an omitted component", async () => {
    const proof = createAmountPassport();
    proof.components = proof.components.filter(component => component.component !== "permissions");
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Scope mismatch");
    expect(screen.getByRole("dialog")).toHaveTextContent("$125.50");
    expect(screen.queryByText("Complete")).not.toBeInTheDocument();
  });

  it("refuses a passport contract version this workstation does not understand", async () => {
    const proof = { ...createAmountPassport(), schemaVersion: 2 };
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Unsupported passport version");
    expect(screen.queryByText("Complete")).not.toBeInTheDocument();
  });

  it("does not display proof whose shared evidence verdict disagrees with its lifecycle", async () => {
    const proof = { ...createAmountPassport(), evidenceStatus: "ReviewRequired" as const };
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Scope mismatch");
    expect(screen.queryByText("Complete")).not.toBeInTheDocument();
  });

  it("shows retained accounting decisions and reconciliation links, and says when none are linked", async () => {
    const proof = createAmountPassport();
    proof.approvals = [{ kind: "accounting-decision:PreparerAttestation", id: "decision-1", label: "Preparer attested; not independent approval." }];
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    const decisions = await screen.findByRole("region", { name: "Accounting decisions" });
    expect(decisions).toHaveTextContent("Preparer attested; not independent approval.");
    expect(screen.getByRole("region", { name: "Reconciliation" })).toHaveTextContent("No records supplied.");
  });

  it("shows a retained prior-period change and follows it to the prior figure's passport", async () => {
    const proof = createAmountPassport();
    const prior = { ...proof.reference.identity, subjectId: "report:run:prior" };
    proof.change = { basis: "retained-comparative", priorExactValue: "100", changeExactValue: "25.50", priorPeriodId: "prior-period",
      priorStartDate: "2026-06-01", priorEndDate: "2026-06-30", closeSnapshotVersion: 3, closeSnapshotHashSha256: "b".repeat(64),
      priorPassport: prior };
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    const change = await screen.findByRole("region", { name: "Change from prior period" });
    expect(change).toHaveTextContent("2026-06-01 to 2026-06-30");
    expect(change).toHaveTextContent("25.50");
    expect(within(change).getByRole("link", { name: "Open the prior-period figure" })).toHaveAttribute("href", expect.stringContaining("report%3Arun%3Aprior"));
  });

  it("does not display proof whose change points at a different revision or scope", async () => {
    const proof = createAmountPassport();
    proof.change = { basis: "retained-comparative", priorExactValue: "100", changeExactValue: "25.50", priorPeriodId: "prior-period",
      priorStartDate: "2026-06-01", priorEndDate: "2026-06-30", closeSnapshotVersion: 3, closeSnapshotHashSha256: "b".repeat(64),
      priorPassport: { ...proof.reference.identity, subjectId: "report:run:prior", revision: "other-revision" } };
    vi.mocked(getAmountPassport).mockResolvedValue(proof);
    render(<AmountPassportTrigger selection={{ label: "Posting", displayValue: "$125.50", reference: proof.reference }} />);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Posting/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Scope mismatch");
  });
});
