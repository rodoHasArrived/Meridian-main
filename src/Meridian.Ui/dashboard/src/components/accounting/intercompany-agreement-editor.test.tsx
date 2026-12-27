import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { IntercompanyAgreementEditor, newAgreementDraft } from "./intercompany-agreement-editor";
import { StructuredTermsSummary } from "./intercompany-structured-terms-summary";

describe("IntercompanyAgreementEditor exact terms", () => {
  it("retains exact rate text and additional evidence when saving a draft", () => {
    const save = vi.fn();
    const initial = { ...newAgreementDraft("entity", "2026-11-12"), code: "loan", name: "Loan", partyTwoId: "other", currency: "USD",
      terms: { fixedAnnualRate: "0.0312345678901234567890123456", settlementDays: 30 },
      evidence: [{ reference: "evidence://evidence-vault/first" }, { reference: "evidence://evidence-vault/second", artifactId: "second-artifact", contentHash: "server-retained-hash" }] };
    render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
    fireEvent.change(screen.getByLabelText("Change rationale"), { target: { value: "Reviewed exact terms" } });
    fireEvent.click(screen.getByRole("button", { name: "Save agreement draft" }));
    expect(save).toHaveBeenCalled();
    expect(save.mock.calls[0][0].terms.fixedAnnualRate).toBe("0.0312345678901234567890123456");
    expect(save.mock.calls[0][0].terms.settlementDays).toBe(30);
    expect(save.mock.calls[0][0].evidence[1]).toEqual(initial.evidence[1]);
  });
  it("rejects settlement days outside the integer contract range", () => {
    const save = vi.fn(); const initial = { ...newAgreementDraft("entity", "2026-11-12"), code: "loan", name: "Loan", partyTwoId: "other", currency: "USD" };
    render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
    fireEvent.change(screen.getByLabelText("Settlement days"), { target: { value: "9007199254740993" } });
    fireEvent.change(screen.getByLabelText("Change rationale"), { target: { value: "Reviewed terms" } });
    fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
    expect(screen.getByRole("alert")).toHaveTextContent("Settlement days must be a nonnegative whole number");
    expect(save).not.toHaveBeenCalled();
  });
});

it("saves structured loan declarations as exact decimal text and clears legacy scalar alternatives", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-11-13"), code: "loan", name: "Loan", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  expect(screen.getByLabelText("Declared business calendar")).toHaveValue("");
  fireEvent.change(screen.getByLabelText("Accrual schedule end"), { target: { value: "2027-11-13" } });
  fireEvent.change(screen.getByLabelText("Declared business calendar"), { target: { value: "WEEKENDS" } });
  fireEvent.change(screen.getByLabelText("Structured annual rate (fraction)"), { target: { value: "0.0312345678901234567890123456" } });
  fireEvent.change(screen.getByLabelText("Declared day count"), { target: { value: "Actual360" } });
  fireEvent.change(screen.getByLabelText("Declared compounding"), { target: { value: "Simple" } });
  fireEvent.change(screen.getByLabelText("Change rationale"), { target: { value: "Signed structured terms" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms).toMatchObject({ fixedAnnualRate: null, settlementDays: null, structuredTerms: { fixedAnnualRate: "0.0312345678901234567890123456", rateBasis: "Fixed", dayCount: "Actual360", compounding: "Simple", schedule: { calendarId: "WEEKENDS" } } });
});

it("keeps a floating declaration free of the former fixed rate", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-11-13"), code: "loan", name: "Loan", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  fireEvent.change(screen.getByLabelText("Structured annual rate (fraction)"), { target: { value: "0.05" } });
  fireEvent.change(screen.getByLabelText("Declared rate basis"), { target: { value: "Floating" } });
  fireEvent.change(screen.getByLabelText("Floating index reference"), { target: { value: "SOFR-declared" } });
  fireEvent.change(screen.getByLabelText("Declared spread (basis points)"), { target: { value: "123.4567890123456789012345678" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms.structuredTerms).toMatchObject({ rateBasis: "Floating", fixedAnnualRate: null, floatingIndexReference: "SOFR-declared", spreadBps: "123.4567890123456789012345678" });
});

it("declares a floating fixing lag as a whole number and clears it when the basis returns to Fixed", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-11-13"), code: "loan", name: "Loan", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  expect(screen.queryByLabelText("Fixing lag (business days before each period start)")).not.toBeInTheDocument();
  fireEvent.change(screen.getByLabelText("Declared rate basis"), { target: { value: "Floating" } });
  const lag = screen.getByLabelText("Fixing lag (business days before each period start)");
  expect(lag).toHaveValue(null);
  fireEvent.change(lag, { target: { value: "2" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms.structuredTerms).toMatchObject({ rateBasis: "Floating", fixingLagBusinessDays: 2 });
  fireEvent.change(screen.getByLabelText("Fixing lag (business days before each period start)"), { target: { value: "" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[1][0].terms.structuredTerms.fixingLagBusinessDays).toBeNull();
  fireEvent.change(screen.getByLabelText("Fixing lag (business days before each period start)"), { target: { value: "3" } });
  fireEvent.change(screen.getByLabelText("Declared rate basis"), { target: { value: "Fixed" } });
  expect(screen.queryByLabelText("Fixing lag (business days before each period start)")).not.toBeInTheDocument();
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[2][0].terms.structuredTerms).toMatchObject({ rateBasis: "Fixed", fixingLagBusinessDays: null });
});

it("declares exact index bounds on a floating loan and clears them when the basis returns to Fixed", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-12-24"), code: "loan", name: "Loan", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  expect(screen.queryByLabelText("Index floor (fraction, optional)")).not.toBeInTheDocument();
  fireEvent.change(screen.getByLabelText("Declared rate basis"), { target: { value: "Floating" } });
  fireEvent.change(screen.getByLabelText("Index floor (fraction, optional)"), { target: { value: "0" } });
  fireEvent.change(screen.getByLabelText("Index cap (fraction, optional)"), { target: { value: "0.07250000000000000000000001" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms.structuredTerms).toMatchObject({ indexFloor: "0", indexCap: "0.07250000000000000000000001" });
  fireEvent.change(screen.getByLabelText("Declared rate basis"), { target: { value: "Fixed" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[1][0].terms.structuredTerms).toMatchObject({ indexFloor: null, indexCap: null });
});

it("summarises declared index bounds", () => {
  render(<StructuredTermsSummary terms={{ schemaVersion: 1, rateBasis: "Floating", floatingIndexReference: "SOFR", spreadBps: "125", indexFloor: "0", indexCap: "0.0725" }} />);
  expect(screen.getByText("Index floor (fraction)").nextElementSibling).toHaveTextContent("0");
  expect(screen.getByText("Index cap (fraction)").nextElementSibling).toHaveTextContent("0.0725");
});

it("summarises a declared fixing lag, including zero", () => {
  render(<StructuredTermsSummary terms={{ schemaVersion: 1, rateBasis: "Floating", floatingIndexReference: "SOFR", spreadBps: "125", fixingLagBusinessDays: 0 }} />);
  expect(screen.getByText("Fixing lag (business days before each period start)").nextElementSibling).toHaveTextContent("0");
});

it("records guarantee beneficiary and an unknown limit without forcing a payment schedule", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-11-13"), code: "guarantee", name: "Guarantee", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Agreement type"), { target: { value: "Guarantee" } });
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  fireEvent.change(screen.getByLabelText("Guarantee beneficiary reference"), { target: { value: "External lender" } });
  expect(screen.queryByLabelText("Accrual schedule start")).not.toBeInTheDocument();
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms.structuredTerms).toEqual({ schemaVersion: 1, guarantee: { beneficiaryReference: "External lender", limitAmount: null } });
});

it("declares a per-annum fixed management fee with its day count and clears both when the fee becomes a percentage", () => {
  const save = vi.fn(); const initial = { ...newAgreementDraft("entity-a", "2026-11-17"), code: "fee", name: "Management fee", partyTwoId: "entity-b", currency: "USD" };
  render(<IntercompanyAgreementEditor initial={initial} fixedIdentity={false} busy={false} onSave={save} onCancel={vi.fn()} />);
  fireEvent.change(screen.getByLabelText("Agreement type"), { target: { value: "ManagementFee" } });
  fireEvent.change(screen.getByLabelText("Legal terms format"), { target: { value: "StructuredV1" } });
  fireEvent.change(screen.getByLabelText("Accrual schedule end"), { target: { value: "2027-11-17" } });
  fireEvent.change(screen.getByLabelText("Declared business calendar"), { target: { value: "WEEKENDS" } });
  fireEvent.change(screen.getByLabelText("Fixed fee amount in agreement currency"), { target: { value: "120000.005" } });
  expect(screen.getByLabelText("Fixed fee covers")).toHaveValue("");
  expect(screen.queryByLabelText("Declared day count")).not.toBeInTheDocument();
  fireEvent.change(screen.getByLabelText("Fixed fee covers"), { target: { value: "PerAnnum" } });
  fireEvent.change(screen.getByLabelText("Declared day count"), { target: { value: "Actual365" } });
  fireEvent.change(screen.getByLabelText("Change rationale"), { target: { value: "Signed fee terms" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[0][0].terms.structuredTerms).toMatchObject({ fixedFeeAmount: "120000.005", fixedFeeBasis: "PerAnnum", dayCount: "Actual365" });

  // A per-period fee carries no day count.
  fireEvent.change(screen.getByLabelText("Fixed fee covers"), { target: { value: "PerPeriod" } });
  expect(screen.queryByLabelText("Declared day count")).not.toBeInTheDocument();
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[1][0].terms.structuredTerms).toMatchObject({ fixedFeeBasis: "PerPeriod", dayCount: null });

  // Percentage fees are not calculated, so the basis and day count are withdrawn.
  fireEvent.change(screen.getByLabelText("Fixed fee covers"), { target: { value: "PerAnnum" } });
  fireEvent.change(screen.getByLabelText("Declared day count"), { target: { value: "Actual360" } });
  fireEvent.change(screen.getByLabelText("Fee calculation basis"), { target: { value: "Rate" } });
  expect(screen.queryByLabelText("Fixed fee covers")).not.toBeInTheDocument();
  fireEvent.change(screen.getByLabelText("Structured annual fee rate (fraction)"), { target: { value: "0.01" } });
  fireEvent.change(screen.getByLabelText("Fee calculation base reference"), { target: { value: "NAV" } });
  fireEvent.submit(screen.getByRole("form", { name: "Create agreement draft" }));
  expect(save.mock.calls[2][0].terms.structuredTerms).toMatchObject({ fixedFeeAmount: null, fixedFeeBasis: null, dayCount: null, annualFeeRate: "0.01" });
});

it("summarizes the declared fixed fee basis and day count", () => {
  render(<StructuredTermsSummary terms={{ schemaVersion: 1, fixedFeeAmount: "120000", fixedFeeBasis: "PerAnnum", dayCount: "Actual365" }} />);
  expect(screen.getByText("Fixed fee covers").nextSibling).toHaveTextContent("One year (per annum)");
  expect(screen.getByText("Day count").nextSibling).toHaveTextContent("Actual365");
  expect(screen.getByText("120000")).toBeVisible();
});
