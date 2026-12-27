import { fireEvent, render, screen, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import * as evidenceApi from "@/lib/api/financial-arrangement-evidence.api";
import { FinancialArrangementBuilder } from "./financial-arrangement-builder";
import { readArrangementDefinition, toArrangementDefinition } from "./financial-arrangement-draft";
import type { ArrangementFee, FinancialArrangementDefinition, FinancialArrangementPreview, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";
import type { FinancialArrangementEvidenceReplay } from "@/types/financial-arrangement-evidence.types";

vi.mock("@/lib/api/financial-arrangement.api", () => ({
  listFinancialArrangementTemplates: vi.fn(),
  previewFinancialArrangement: vi.fn(),
  compareFinancialArrangements: vi.fn(),
  previewFinancialArrangementCallScenarios: vi.fn(),
  listFinancialArrangementFixingRequirements: vi.fn()
}));
vi.mock("@/lib/api/financial-arrangement-evidence.api", () => ({
  exportFinancialArrangementEvidence: vi.fn(), replayFinancialArrangementEvidence: vi.fn()
}));
const api = vi.mocked(arrangementApi);
const evidence = vi.mocked(evidenceApi);
afterEach(() => vi.resetAllMocks());

const base = { description: "", floatingRate: false, repayments: ["Bullet" as const], allowsCalls: false, allowsPrepayment: false, limitations: [] };
const templates: FinancialArrangementTemplate[] = [
  { ...base, templateId: "fixed-rate-bullet", title: "Bullet", calculableFees: ["Upfront", "PeriodicFixed", "Exit"], allowsCalls: true, allowsPuts: true },
  { ...base, templateId: "fixed-rate-delayed-draw-loan", title: "Delayed draw", calculableFees: ["Upfront", "PeriodicFixed", "Exit", "Commitment", "PerDraw", "PerCancellation"], usesDelayedDraw: true }
];
const common = { currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent" as const,
  repayment: { kind: "Bullet" as const, interestOnlyPeriods: null }, fixedRate: "6", floating: null, fees: null, calls: null, perspective: "Borrower" as const, schemaVersion: 1 };
const bond: FinancialArrangementDefinition = {
  ...common, templateId: "fixed-rate-bullet", name: "Saved bond",
  fees: [{ feeId: "upfront", kind: "Upfront", basis: "PercentOfOriginalPrincipal", amount: "1" }, { feeId: "agency", kind: "PeriodicFixed", basis: "FixedAmount", amount: "300.50" }, { feeId: "exit", kind: "Exit", basis: "PercentOfOriginalPrincipal", amount: "2" }],
  calls: [{ firstCallDate: "2027-01-01", cleanPricePercentOfPar: "102" }, { firstCallDate: "2028-01-01", cleanPricePercentOfPar: "101" }],
  puts: [{ firstPutDate: "2027-01-01", cleanPricePercentOfPar: "98" }, { firstPutDate: "2028-01-01", cleanPricePercentOfPar: "99" }],
  rateRevisions: [{ effectiveDate: "2027-01-01", rate: "6.5", reason: "Step-up" }, { effectiveDate: "2028-01-01", rate: "7", reason: "Second step-up" }]
};
const facility: FinancialArrangementDefinition = {
  ...common, templateId: "fixed-rate-delayed-draw-loan", name: "Saved facility",
  fees: [
    { feeId: "undrawn", kind: "Commitment", basis: "AnnualRateOnUndrawnCommitment", amount: "1" }, { feeId: "handling", kind: "PerDraw", basis: "FixedAmount", amount: "250" },
    { feeId: "draw", kind: "PerDraw", basis: "PercentOfEventAmount", amount: "0.5" }, { feeId: "break", kind: "PerCancellation", basis: "FixedAmount", amount: "750" }
  ],
  delayedDraw: { commitmentTerminationDate: "2027-01-01", draws: [{ date: "2026-01-01", amount: "60000" }] }
};
const read = (definition: unknown) => readArrangementDefinition(JSON.stringify(definition), templates);
const templateOf = (definition: FinancialArrangementDefinition) => templates.find((t) => t.templateId === definition.templateId);

describe("saved terms that need a row", () => {
  it.each([
    ["a bond with three fees, two calls, two puts and two rate changes", bond],
    ["a facility whose fees use their own identifiers and fixed amounts", facility],
    ["the same fees in another order", { ...facility, fees: [...facility.fees!].reverse() }],
    ["a solved break-even fee", { ...bond, fees: [{ feeId: "break-even-upfront-fee", kind: "Upfront", basis: "FixedAmount", amount: "1234.56" }] as ArrangementFee[] }],
    ["a second fee of a kind that has its own field", { ...bond, fees: [bond.fees![0], { ...bond.fees![0], feeId: "arranger" }] }]
  ])("reopens %s exactly", (_, saved) => {
    const { draft, unmapped } = read(saved);
    expect(unmapped).toEqual([]);
    expect(toArrangementDefinition(draft!, templateOf(saved))).toEqual(saved);
  });

  it("names a fee whose percentage has no such choice, rather than showing another charge", () => {
    const opened = read({ ...facility, fees: [facility.fees![0], { feeId: "odd", kind: "PerDraw", basis: "PercentOfCommitment", amount: "1" }] });
    expect(opened.draft).toBeNull();
    expect(opened.unmapped).toEqual(["fees[1]"]);
  });

  it("names dated fee changes, which a fee row cannot show, instead of dropping them", () => {
    const stepped = { ...bond.fees![1], steps: [{ effectiveDate: "2028-01-01", amount: "400", reason: "Agency fee letter" }] };
    const opened = read({ ...bond, fees: [bond.fees![0], stepped] });
    expect(opened.draft).toBeNull();
    expect(opened.unmapped).toEqual(["fees[1].steps"]);
  });

  it("does not carry rate changes into a floating loan", () => {
    const floating = { ...templates[0], templateId: "floating-rate-loan", floatingRate: true };
    expect("rateRevisions" in toArrangementDefinition(read(bond).draft!, floating)).toBe(false);
  });
});

const calculated = (definition: FinancialArrangementDefinition) => ({
  definition, definitionHash: "hash", asOfDate: "2026-01-01", diagnostics: [], capabilities: [], cashFlows: [], totals: null, engineResult: null, assumptions: [],
  isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
}) as FinancialArrangementPreview;
const set = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
const click = (name: string | RegExp) => fireEvent.click(screen.getByRole("button", { name }));
const choose = (label: string, raw: string) => fireEvent.change(screen.getByLabelText(label), { target: { files: [new File([raw], "saved.json")] } });
const sent = () => api.previewFinancialArrangement.mock.calls.at(-1)![0].definition;

async function start() {
  api.listFinancialArrangementTemplates.mockResolvedValue(templates);
  api.previewFinancialArrangement.mockImplementation(({ definition }) => Promise.resolve(calculated(definition)));
  render(<FinancialArrangementBuilder />);
  await screen.findByRole("option", { name: "Delayed draw" });
}

describe("authoring rows", () => {
  it("changes one term of a reopened bond and sends every other term as saved", async () => {
    await start();
    choose("Open saved definition", JSON.stringify(bond));
    await screen.findByText(/Every saved term was copied/);
    expect(screen.getByLabelText("Fee 1 charge")).toHaveDisplayValue("Every payment date: fixed amount");
    expect(screen.getByLabelText("Call 2 price (% of par)")).toHaveValue("101");
    expect((await axe(document.body)).violations).toEqual([]);
    set("Rate change 2 rate", "7.25");
    click("Preview cash flows");
    await screen.findByLabelText("Arrangement preview");
    expect(sent()).toEqual({ ...bond, rateRevisions: [bond.rateRevisions![0], { ...bond.rateRevisions![1], rate: "7.25" }] });
  });

  it("asks for a complete row, and drops fees the next template cannot calculate", async () => {
    await start();
    choose("Open saved definition", JSON.stringify(facility));
    await screen.findByText(/Every saved term was copied/);
    click("Add rate change");
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Complete every added row");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();
    click("Remove rate change 1");
    set("Fee 2 charge", "Exit:FixedAmount");
    set("Template", "fixed-rate-bullet");
    expect(screen.getByLabelText("Fee 1 identifier")).toHaveValue("handling");
    expect(screen.queryByLabelText("Fee 2 identifier")).toBeNull();
  });

  it("edits a copy of a compared arrangement and leaves the comparison alone", async () => {
    await start();
    choose("Open saved definition", JSON.stringify(facility));
    await screen.findByText(/Every saved term was copied/);
    click("Preview cash flows");
    await screen.findByLabelText("Arrangement preview");
    click(/Add to comparison/);
    set("Name", "Something else");
    click("Edit a copy of arrangement 1: Saved facility");
    expect(screen.getByLabelText("Name")).toHaveValue("Saved facility");
    expect(screen.getByLabelText("Copied terms")).toHaveTextContent("The comparison keeps the original.");
    expect(within(screen.getByLabelText("Arrangement comparison")).getByText("Saved facility")).toBeInTheDocument();
  });

  it("copies reproduced evidence terms, or says which one does not fit", async () => {
    await start();
    const replay = (definition: FinancialArrangementDefinition) => {
      const preview = calculated(definition);
      evidence.replayFinancialArrangementEvidence.mockResolvedValue({ verified: true, replay: preview, diagnostics: [],
        packet: { schemaVersion: 1, builderVersion: "v1", calculationCulture: "", request: { definition }, preview, contentHash: definition.name } } as FinancialArrangementEvidenceReplay);
    };
    replay(bond);
    choose("Open arrangement evidence", "{}");
    fireEvent.click(await screen.findByRole("button", { name: "Edit a copy of these terms" }));
    expect(screen.getByLabelText("Copied terms")).toHaveTextContent("forward curves and saved scenarios were not copied");
    expect(screen.getByLabelText("Name")).toHaveValue("Saved bond");

    replay({ ...bond, name: "Quarter-month", paymentMonths: 2 });
    choose("Open arrangement evidence", "{ }");
    await screen.findByText(/Quarter-month ·/);
    click("Edit a copy of these terms");
    expect(screen.getByRole("alert")).toHaveTextContent("paymentMonths");
    expect(screen.getByLabelText("Name")).toHaveValue("Saved bond");
  });
});
