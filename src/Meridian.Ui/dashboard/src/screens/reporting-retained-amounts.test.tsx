import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { getAmountPassport } from "@/lib/amount-passport-api";
import { ApiError } from "@/lib/api-errors";
import { getReportAmountBindings } from "@/lib/report-amount-proof-api";
import { ReportingRetainedAmountsPanel } from "@/screens/reporting-retained-amounts";
import { createAmountPassport, passportIdentity } from "@/test/amount-passport-fixtures";
import type { AmountPassport } from "@/types/amount-passport";
import type { ReportLedgerAmountBinding } from "@/types/report-amount-proof";

vi.mock("@/lib/amount-passport-api", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/amount-passport-api")>(), getAmountPassport: vi.fn()
}));
vi.mock("@/lib/report-amount-proof-api", () => ({ getReportAmountBindings: vi.fn() }));

const run = {
  normalizedParameters: { asOfDate: "2026-07-31", accountingBasis: "Management" as const, presentationCurrency: "USD" },
  runId: "run-1",
  scope: { tenantId: "tenant-1", organizationId: "org-1", companyId: "company-1", fundId: "fund-1", bookId: "book-1", periodId: "period-1" },
  snapshot: { snapshotId: "snapshot-1", snapshotHash: "b".repeat(64), reconciliationCheckpointId: "recon-1",
    capturedAtUtc: "2026-07-31T12:00:00Z", sourceCheckpointHash: "a".repeat(64) }
};
const identity = passportIdentity({ asOf: "2026-07-31T23:59:59.9999999+00:00", subjectId: "report:run-1:account-cash", revision: "a".repeat(64) });
identity.scope.organizationId = run.scope.organizationId;
const proof = createAmountPassport(identity, "Cash report balance", "250");
const binding: ReportLedgerAmountBinding = {
  amountId: "account-cash", subjectId: "report:run-1:account-cash", label: "Cash", amount: 250, currency: "USD",
  scope: { tenantId: "tenant-1", companyId: "company-1", fundProfileId: "fund-1", ledgerBookId: "book-1", periodId: "period-1" },
  journalEntryIds: ["22222222-2222-2222-2222-222222222222"], ledgerEntryIds: ["33333333-3333-3333-3333-333333333333"], sourceSnapshotHash: "a".repeat(64),
  proofAvailable: true, amountPassport: proof.reference
};

function cashFigure(key: string, exactValue: string, options: {
  id?: string; prior?: string; link?: string; measure?: string; label?: string
} = {}): ReportLedgerAmountBinding {
  const amountId = options.id ?? `${options.prior ?? "current"}-${key}`;
  const subjectId = `report:${run.runId}:${amountId}`;
  const statement = key === "cash-bridge" ? "Agreement Controls" : "Cash Bridge";
  const measure = options.measure ?? (key === "cash-bridge" ? "Variance" : "Total");
  const label = options.label ?? `${statement} / ${key} / ${measure}`;
  return {
    ...binding, amountId, subjectId, label, amount: Number(exactValue), amountText: exactValue,
    statementRow: { statement, rowKey: key, measure, comparisonPeriodId: options.prior },
    comparativeAmountId: options.link,
    amountPassport: createAmountPassport({ ...identity, subjectId }, label, exactValue).reference
  };
}

describe("retained report amounts", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getReportAmountBindings).mockResolvedValue([binding]);
    vi.mocked(getAmountPassport).mockResolvedValue(createAmountPassport(identity, "Cash report balance", "250"));
  });

  it.each(["organization", "revision", "amount", "basis", "cutoff", "currency"])("withholds a mismatched passport %s", async field => {
    const candidate = structuredClone(binding);
    const reference = candidate.amountPassport!;
    if (field === "revision") reference.identity.revision = "f".repeat(64);
    if (field === "organization") reference.identity.scope.organizationId = "other";
    if (field === "amount") reference.exactValue = "250.00000000000000001";
    if (field === "basis") reference.identity.scope.basis = "Cash";
    if (field === "cutoff") reference.identity.asOf = "2026-06-30T23:59:59.9999999+00:00";
    if (field === "currency") reference.currency = "CAD";
    vi.mocked(getReportAmountBindings).mockResolvedValue([candidate]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Blocked:");
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it("opens verified exact report support, preserves accounting identity and returns keyboard focus", async () => {
    const user = userEvent.setup();
    const { container } = render(<ReportingRetainedAmountsPanel run={run} />);
    const amount = await screen.findByRole("button", { name: "Inspect Cash balance 250.00 USD" });
    expect(getReportAmountBindings).toHaveBeenCalledWith("run-1", { signal: expect.any(AbortSignal) });
    await user.click(screen.getByText("1 journal entry · 1 ledger entry"));
    expect(screen.getByText(binding.journalEntryIds[0]!)).toBeVisible();
    expect(screen.getByText(binding.ledgerEntryIds[0]!)).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
    await user.click(amount);
    const dialog = await screen.findByRole("dialog", { name: "Amount passport" });
    await within(dialog).findByRole("link", { name: /^Retained journal line/ });
    expect(getAmountPassport).toHaveBeenCalledWith(identity, { signal: expect.any(AbortSignal) });
    expect(dialog).toHaveTextContent("Retained server calculation.");
    expect(dialog).toHaveTextContent("book-1");
    expect(dialog).toHaveTextContent("period-1");
    expect((await axe(container)).violations).toEqual([]);
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(amount).toHaveFocus();
  });

  it.each([false, undefined])("shows balances with a restricted passport when proofAvailable is %s", async (proofAvailable) => {
    vi.mocked(getReportAmountBindings).mockResolvedValue([{ ...binding, proofAvailable }]);
    const { container } = render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByText("250.00 USD")).toBeVisible();
    expect(screen.getByText("Amount proof needs ledger report access")).toBeVisible();
    expect(screen.queryByRole("button", { name: /^Inspect/ })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Amount passport restricted for Cash balance" }));
    expect(await screen.findByRole("dialog")).toHaveTextContent("Permission denied");
    expect(getAmountPassport).not.toHaveBeenCalled();
    expect((await axe(container)).violations).toEqual([]);
  });

  it.each(["tenantId", "companyId", "fundProfileId", "ledgerBookId", "periodId"] as const)("blocks a foreign binding %s before exposing its amount", async (field) => {
    vi.mocked(getReportAmountBindings).mockResolvedValue([{ ...binding, scope: { ...binding.scope, [field]: "foreign" } }]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("accounting scope or checkpoint do not match");
    expect(screen.queryByRole("button", { name: /^Inspect/ })).not.toBeInTheDocument();
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it.each(["checkpoint", "subject", "duplicate", "missing-journals", "missing-entries", "invalid-amount", "invalid-currency"])("blocks %s binding evidence", async (condition) => {
    const altered = structuredClone(binding);
    if (condition === "checkpoint") altered.sourceSnapshotHash = "c".repeat(64);
    if (condition === "subject") altered.subjectId = "report:foreign-run:account-cash";
    if (condition === "missing-journals") altered.journalEntryIds = [];
    if (condition === "missing-entries") altered.ledgerEntryIds = [];
    if (condition === "invalid-amount") altered.amount = NaN;
    if (condition === "invalid-currency") altered.currency = "";
    vi.mocked(getReportAmountBindings).mockResolvedValue(condition === "duplicate" ? [binding, binding] : [altered]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Blocked:");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it.each(["missing", "altered", "foreign", "unavailable", "restricted", "partial"] as const)("keeps %s source evidence blocked in the report drawer", async (condition) => {
    const packet = createAmountPassport(identity, "Cash report balance", "250");
    if (condition === "partial") {
      packet.status = "blocked";
      packet.evidenceStatus = "Blocked";
      packet.evidence = [];
      packet.gaps = ["A contributing retained source is missing."];
    }
    if (condition === "altered") packet.exactValue = "250.0000000000000000001";
    if (condition === "foreign") packet.reference.identity = { ...identity, scope: { ...identity.scope, fundProfileId: "foreign" } };
    if (condition === "missing" || condition === "restricted" || condition === "unavailable") {
      vi.mocked(getAmountPassport).mockRejectedValue(new ApiError({ path: "amount-passport", status:
        condition === "missing" ? 404 : condition === "restricted" ? 403 : 503 }));
    } else vi.mocked(getAmountPassport).mockResolvedValue(packet);
    const user = userEvent.setup();
    render(<ReportingRetainedAmountsPanel run={run} />);
    await user.click(await screen.findByRole("button", { name: /^Inspect Cash balance/ }));
    const dialog = await screen.findByRole("dialog");
    const posture = { missing: "Source unavailable", altered: "Scope mismatch", foreign: "Scope mismatch", unavailable: "Unavailable", restricted: "Permission denied", partial: "Blocked" }[condition];
    await waitFor(() => expect(dialog).toHaveTextContent(posture));
    expect(within(dialog).queryByRole("link")).not.toBeInTheDocument();
  });

  it("shows absent retention as blocked and retries a failed authoritative read", async () => {
    vi.mocked(getReportAmountBindings).mockRejectedValueOnce(new Error("404")).mockResolvedValueOnce([]);
    const user = userEvent.setup();
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("retained report amounts are unavailable");
    await user.click(screen.getByRole("button", { name: "Retry retained amounts" }));
    expect(await screen.findByRole("status")).toHaveTextContent("No retained amount bindings are available");
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it("displays zero and negative retained balances without inferring new evidence", async () => {
    vi.mocked(getReportAmountBindings).mockResolvedValue([
      { ...binding, amount: 0, amountPassport: null },
      { ...binding, amountId: "account-capital", subjectId: "report:run-1:account-capital", label: "Capital", amount: -250, amountPassport: null }
    ]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("button", { name: "Inspect Cash balance 0.00 USD" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Inspect Capital balance -250.00 USD" })).toBeInTheDocument();
  });

  it("explains retained cash in ledger order, distinguishes missing support from zero and opens the linked close by keyboard", async () => {
    const user = userEvent.setup();
    const prior = cashFigure("ending-cash", "105", { prior: "period-0" });
    const closing = cashFigure("ending-cash", "110", { link: prior.amountId });
    vi.mocked(getReportAmountBindings).mockResolvedValue([
      prior, cashFigure("financing-cash", "40.25"), cashFigure("cash-bridge", "0"), closing,
      cashFigure("operating-cash", "-10.25"), cashFigure("investing-cash", "-25"),
      cashFigure("opening-cash", "105"), cashFigure("dividend", "-10.25", { measure: "Operating" }),
      cashFigure("prior-only", "2", { prior: "period-0", measure: "Operating" }), binding
    ]);
    const currentPacket = createAmountPassport(closing.amountPassport!.identity, closing.label, "110");
    currentPacket.change = {
      basis: "retained-comparative", priorExactValue: "105", changeExactValue: "5", priorPeriodId: "period-0",
      priorStartDate: "2026-06-01", priorEndDate: "2026-06-30", closeSnapshotVersion: 3,
      closeSnapshotHashSha256: "c".repeat(64), priorPassport: prior.amountPassport!.identity
    };
    vi.mocked(getAmountPassport).mockResolvedValueOnce(createAmountPassport(prior.amountPassport!.identity, prior.label, "105"))
      .mockResolvedValueOnce(currentPacket);
    const { container } = render(<ReportingRetainedAmountsPanel run={run} />);
    const table = await screen.findByRole("table", { name: "Retained cash movement" });
    expect(within(table).getAllByRole("rowheader").map(header => header.textContent)).toEqual([
      "Opening cash", "Operating cash flow", "Investing cash flow", "Financing cash flow",
      "Exchange-rate effects", "Ending cash", "Unexplained residual"
    ]);
    expect(screen.getByText(/6 of 7 report measures retained/)).toBeVisible();
    expect(within(table).getByRole("row", { name: /^Exchange-rate effects/ })).toHaveTextContent("Not available");
    expect(within(table).getByRole("row", { name: /^Unexplained residual/ })).toHaveTextContent("0.00 USD");
    expect(within(table).getByRole("row", { name: /^Operating cash flow/ })).toHaveTextContent("-10.25 USD");
    expect(screen.getByText(/Primary basis/)).toHaveTextContent("USD");
    await user.click(screen.getByText("Cash scope and period IDs"));
    expect(screen.getByText("period-0")).toBeVisible();
    expect(screen.getByText("period-1")).toBeVisible();
    expect(screen.getByText("book-1")).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
    const previous = within(table).getByRole("button", { name: "Inspect prior period · Ending cash 105.00 USD" });
    previous.focus();
    await user.keyboard("{Enter}");
    const dialog = await screen.findByRole("dialog");
    await within(dialog).findByRole("link", { name: /^Retained journal line/ });
    expect(getAmountPassport).toHaveBeenCalledWith(prior.amountPassport!.identity, { signal: expect.any(AbortSignal) });
    await user.keyboard("{Escape}");
    expect(previous).toHaveFocus();
    await user.click(within(table).getByRole("button", { name: "Inspect report period · Ending cash 110.00 USD" }));
    const change = await screen.findByRole("region", { name: "Change from prior period" });
    expect(change).toHaveTextContent("2026-06-01 to 2026-06-30");
    expect(change).toHaveTextContent("Version 3");
    expect(within(change).getByText("5")).toBeVisible();
    await user.keyboard("{Escape}");
    const toggle = screen.getByRole("button", { name: "Current cash-flow lines only (1)" });
    await user.click(toggle);
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    const filtered = screen.getByRole("table", { name: "Current cash-flow lines" });
    expect(within(filtered).getAllByRole("rowheader")).toHaveLength(1);
    expect(filtered).toHaveTextContent("dividend");
    expect(screen.getByText(/Journal support spans all period cash activity/)).toBeVisible();
    await user.click(toggle);
    expect(screen.getByRole("table", { name: "Retained report amounts" })).toHaveTextContent("prior-only");
    expect(getReportAmountBindings).toHaveBeenCalledOnce();
  });

  it("preserves the exact server digits and flags an unexpected retained residual without computing a replacement", async () => {
    vi.mocked(getReportAmountBindings).mockResolvedValue([
      cashFigure("ending-cash", "9007199254740993.125"),
      cashFigure("cash-bridge", "-1E-05")
    ]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    const table = await screen.findByRole("table", { name: "Retained cash movement" });
    expect(screen.getAllByText("9,007,199,254,740,993.125 USD")).toHaveLength(2);
    expect(table).toHaveTextContent("-0.00001 USD");
    expect(screen.getByRole("alert")).toHaveTextContent("Unexpected cash control difference");
    expect(within(table).queryByRole("columnheader", { name: "Prior period" })).not.toBeInTheDocument();
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it.each(["missing link", "wrong measure", "same period", "duplicate", "currency", "basis", "cutoff", "stale"])(
    "withholds a prior comparison with %s without suppressing the current amounts", async issue => {
      const prior = cashFigure(issue === "wrong measure" ? "opening-cash" : "ending-cash", "120",
        { prior: issue === "same period" ? run.scope.periodId : "period-0" });
      const current = cashFigure("ending-cash", "210", { link: issue === "missing link" ? undefined : prior.amountId });
      if (issue === "currency") prior.currency = prior.amountPassport!.currency = "EUR";
      if (issue === "basis") prior.amountPassport!.identity.scope = { ...identity.scope, basis: "Tax" };
      if (issue === "cutoff") prior.amountPassport!.identity.asOf = "2026-06-30T12:00:00Z";
      if (issue === "stale") prior.amountPassport!.freshness = "stale";
      const duplicate = cashFigure("ending-cash", "115", { prior: "period-0", id: "another-prior" });
      vi.mocked(getReportAmountBindings).mockResolvedValue(issue === "duplicate" ? [current, prior, duplicate] : [current, prior]);
      render(<ReportingRetainedAmountsPanel run={run} />);
      const table = await screen.findByRole("table", { name: "Retained cash movement" });
      expect(screen.getByText("Prior cash comparison withheld")).toBeVisible();
      expect(table).toHaveTextContent("210.00 USD");
      expect(table).not.toHaveTextContent("120.00");
      if (["currency", "basis", "cutoff"].includes(issue)) {
        const details = screen.getByRole("table", { name: "Retained report amounts" });
        expect(details).toHaveTextContent("210.00 USD");
        expect(details).not.toHaveTextContent("120.00");
        expect(within(details).getAllByRole("rowheader")).toHaveLength(1);
      }
      expect(within(table).queryByRole("columnheader", { name: "Prior period" })).not.toBeInTheDocument();
    }
  );

  it("blocks the whole report when a prior amount belongs to another organization", async () => {
    const prior = cashFigure("ending-cash", "120", { prior: "period-0" });
    prior.amountPassport!.identity.scope = { ...identity.scope, organizationId: "other" };
    const current = cashFigure("ending-cash", "210", { link: prior.amountId });
    vi.mocked(getReportAmountBindings).mockResolvedValue([current, prior]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Blocked:");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it.each(["missing exact", "duplicate", "zero conflict", "value conflict", "unit"])("withholds a cash explanation with %s", async issue => {
    const current = cashFigure("ending-cash", "210");
    if (issue === "missing exact") current.amountPassport!.exactValue = null;
    if (issue === "zero conflict") current.amountPassport!.isZero = true;
    if (issue === "value conflict") current.amountPassport!.exactValue = "12";
    if (issue === "unit") current.amountPassport!.unit = "shares";
    const duplicate = cashFigure("ending-cash", "115", { id: "another-current" });
    vi.mocked(getReportAmountBindings).mockResolvedValue(issue === "duplicate" ? [current, duplicate] : [current]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    if (issue === "duplicate") {
      expect(await screen.findByText("Cash movement needs review")).toBeVisible();
    } else {
      expect(await screen.findByRole("alert")).toHaveTextContent("Blocked:");
      expect(screen.queryByRole("button", { name: /^Inspect/ })).not.toBeInTheDocument();
    }
    expect(screen.queryByRole("table", { name: "Retained cash movement" })).not.toBeInTheDocument();
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it("does not infer cash from account labels, a zero control alone or a restricted proof", async () => {
    const control = cashFigure("cash-bridge", "0");
    vi.mocked(getReportAmountBindings).mockResolvedValueOnce([binding, control]);
    const view = render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByText("Cash movement unavailable")).toBeVisible();
    expect(screen.queryByRole("table", { name: "Retained cash movement" })).not.toBeInTheDocument();
    view.unmount();
    vi.mocked(getReportAmountBindings).mockResolvedValue([{ ...cashFigure("opening-cash", "100"), proofAvailable: false, amountPassport: null }]);
    render(<ReportingRetainedAmountsPanel run={run} />);
    expect(await screen.findByText("Amount proof needs ledger report access")).toBeVisible();
    expect(screen.queryByRole("table", { name: "Retained cash movement" })).not.toBeInTheDocument();
    expect(getAmountPassport).not.toHaveBeenCalled();
  });

  it("discards an old selected amount and a late proof after a run and scope round trip", async () => {
    let resolveOld!: (packet: AmountPassport) => void;
    let proofSignal: AbortSignal | undefined;
    vi.mocked(getAmountPassport).mockImplementation((_selection, options) => {
      proofSignal = options?.signal;
      return new Promise((resolve) => { resolveOld = resolve; });
    });
    const user = userEvent.setup();
    const view = render(<ReportingRetainedAmountsPanel run={run} />);
    await user.click(await screen.findByRole("button", { name: /^Inspect Cash balance/ }));
    expect(await screen.findByRole("dialog")).toHaveTextContent("Loading amount passport");
    const foreignRun = { ...run, runId: "run-2", scope: { ...run.scope, fundId: "fund-2", bookId: "book-2" } };
    const foreignBinding = { ...binding, amountPassport: null, subjectId: "report:run-2:account-cash", scope: { ...binding.scope, fundProfileId: "fund-2", ledgerBookId: "book-2" } };
    vi.mocked(getReportAmountBindings).mockResolvedValueOnce([foreignBinding]).mockResolvedValueOnce([binding]);
    view.rerender(<ReportingRetainedAmountsPanel run={foreignRun} />);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(proofSignal?.aborted).toBe(true);
    await screen.findByRole("button", { name: /^Inspect Cash balance/ });
    view.rerender(<ReportingRetainedAmountsPanel run={run} />);
    await screen.findByRole("button", { name: /^Inspect Cash balance/ });
    await act(async () => resolveOld(createAmountPassport(identity, "Cash report balance", "250")));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledOnce();
  });

  it("aborts an old run read and ignores its late same-name account bindings", async () => {
    let resolveOld!: (bindings: ReportLedgerAmountBinding[]) => void;
    let oldSignal: AbortSignal | undefined;
    vi.mocked(getReportAmountBindings).mockImplementationOnce((_runId, options) => {
      oldSignal = options?.signal;
      return new Promise((resolve) => { resolveOld = resolve; });
    }).mockResolvedValueOnce([]);
    const view = render(<ReportingRetainedAmountsPanel run={run} />);
    view.rerender(<ReportingRetainedAmountsPanel run={{ ...run, runId: "run-2" }} />);
    expect(oldSignal?.aborted).toBe(true);
    await screen.findByText(/No retained amount bindings/);
    await act(async () => resolveOld([binding]));
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
