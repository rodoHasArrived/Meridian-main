import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as evidenceApi from "@/lib/api/financial-arrangement-evidence.api";
import { ARRANGEMENT_EVIDENCE_MAX_BYTES, FinancialArrangementEvidencePanel } from "./financial-arrangement-evidence-panel";
import type { FinancialArrangementPreview, FinancialArrangementPreviewRequest } from "@/types/financial-arrangement.types";
import type { FinancialArrangementEvidenceReplay } from "@/types/financial-arrangement-evidence.types";

vi.mock("@/lib/api/financial-arrangement-evidence.api", () => ({
  exportFinancialArrangementEvidence: vi.fn(), replayFinancialArrangementEvidence: vi.fn()
}));
const api = vi.mocked(evidenceApi);
const createObjectURL = vi.fn((_blob: Blob) => "blob:arrangement-evidence");
const request: FinancialArrangementPreviewRequest = {
  definition: {
    templateId: "fixed-rate-bullet", name: "Synthetic bullet", currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01",
    principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6"
  }
};
const preview: FinancialArrangementPreview = {
  definition: request.definition, definitionHash: "definition-original", asOfDate: "2026-01-01", diagnostics: [],
  capabilities: [{ capability: "Accounting", level: "Unsupported", reason: "No accounting policy is attached." }],
  cashFlows: [
    { date: "2026-01-01", component: "Fee", componentId: "upfront", amount: "1000.1234567890123456789", accrualStart: null, accrualEnd: null, openingBalance: null, closingBalance: null, rateBasis: "FixedAmount" },
    { date: "2027-01-01", component: "Interest", componentId: "main", amount: "6000", accrualStart: "2026-01-01", accrualEnd: "2027-01-01", openingBalance: "100000", closingBalance: "100000", rateBasis: "FixedContractRate" }
  ],
  totals: { interest: "12000", capitalizedInterest: "0", principal: "100000", fees: "1000.1234567890123456789", totalPayments: "113000.1234567890123456789", finalBalance: "0", weightedAverageLifeYears: "2", firstPaymentDate: "2026-01-01", lastPaymentDate: "2028-01-01" },
  engineResult: null, assumptions: [], isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
};
const verified = (name = "Synthetic bullet"): FinancialArrangementEvidenceReplay => ({
  verified: true,
  packet: { schemaVersion: 1, builderVersion: "financial-arrangement-builder-v1", calculationCulture: "", request, preview, contentHash: `hash-${name}` },
  replay: { ...preview, definition: { ...preview.definition, name } }, diagnostics: []
});

function fileWithText(raw: string, name = "arrangement.json") {
  const file = new File([raw], name, { type: "application/json" });
  Object.defineProperty(file, "text", { value: async () => raw });
  return file;
}
const selectFile = (file: File) => fireEvent.change(screen.getByLabelText("Open arrangement evidence"), { target: { files: [file] } });
function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((done) => { resolve = done; });
  return { promise, resolve };
}

beforeEach(() => {
  vi.resetAllMocks();
  createObjectURL.mockReturnValue("blob:arrangement-evidence");
  Object.defineProperty(URL, "createObjectURL", { configurable: true, value: createObjectURL });
  Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: vi.fn() });
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
});
afterEach(() => vi.restoreAllMocks());

describe("portable arrangement evidence", () => {
  it("downloads only a calculated request and preserves the returned Blob", async () => {
    const blob = new Blob(['{"principal":100000.1234567890123456789}']);
    api.exportFinancialArrangementEvidence.mockResolvedValue(blob);
    const { rerender } = render(<FinancialArrangementEvidencePanel request={null} />);
    expect(screen.getByRole("button", { name: "Download arrangement evidence" })).toBeDisabled();
    rerender(<FinancialArrangementEvidencePanel request={request} />);
    fireEvent.click(screen.getByRole("button", { name: "Download arrangement evidence" }));
    await screen.findByText("Arrangement evidence downloaded.");
    expect(api.exportFinancialArrangementEvidence.mock.calls[0][0]).toBe(request);
    expect(createObjectURL).toHaveBeenCalledWith(blob);
  });

  it("reopens complete advanced terms unchanged and shows only server-reproduced amounts", async () => {
    const raw = '{\n"principal":100000.1234567890123456789,"conventions":{"paymentLagBusinessDays":2},"repayment":{"schedule":[{"paymentDate":"2027-01-01","amount":20000}]},"calls":[{"firstCallDate":"2027-01-01"}],"rateRevisions":[{"rate":6}]\n}';
    const file = fileWithText(raw);
    api.replayFinancialArrangementEvidence.mockResolvedValue(verified());
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(file);
    await screen.findByText("Cash flows reproduced");
    expect(api.replayFinancialArrangementEvidence.mock.calls[0][0]).toBe(raw);
    expect(screen.getByLabelText("Complete arrangement evidence JSON").textContent).toBe(raw);
    expect(screen.getByLabelText("Reproduced arrangement totals")).toHaveTextContent("113,000.1234567890123456789");
    expect(screen.getByLabelText("Reproduced capability assessment")).toHaveTextContent("Unsupported Accounting");
    expect(screen.getByLabelText("Source calculation culture")).toHaveTextContent("Source calculation culture: Invariant");
    fireEvent.click(screen.getByRole("button", { name: "Download original evidence file" }));
    const saved = createObjectURL.mock.calls.at(-1)![0];
    expect(saved.type).toBe("application/json");
    const reader = new FileReader();
    const downloaded = new Promise(resolve => { reader.onload = () => resolve(reader.result); });
    reader.readAsText(saved);
    expect(await downloaded).toBe(raw);
    expect((await axe(document.body)).violations).toEqual([]);
  });

  it("withholds all financial output when imported evidence is unsupported or inconsistent", async () => {
    api.replayFinancialArrangementEvidence.mockResolvedValue({ ...verified(), verified: false, diagnostics: [{ code: "EvidenceVersionUnsupported", severity: "Error", field: "builderVersion", message: "This calculation version cannot be replayed." }] });
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("{}"));
    await screen.findByText("Cash flows could not be reproduced");
    expect(screen.getByRole("alert")).toHaveTextContent("EvidenceVersionUnsupported");
    expect(screen.queryByLabelText("Reproduced arrangement totals")).toBeNull();
    expect(screen.queryByRole("button", { name: "Download original evidence file" })).toBeNull();
  });

  it("keeps reproduced diagnostics, assumptions, calendar warnings and the default cutoff visible", async () => {
    const result = verified();
    result.replay = {
      ...preview,
      diagnostics: [{ code: "FutureFixingIgnored", severity: "Warning", field: "floating.fixings", message: "A future fixing was retained but was not used as an observed rate." }],
      assumptions: ["Future resets use the retained forward curve; they are projections."],
      engineResult: {
        events: [], exerciseEligibility: [], exerciseCalculations: [], blockers: [], isCalculated: true, isPostable: false,
        evidence: {
          engineVersion: "contractual-cash-flow-v1", mappingVersion: "mapping-v1", prepaymentVersion: "prepayment-v1", kernelVersion: "schedule-v1",
          inputHash: "input", outputHash: "output", sourceTermsHash: "terms", sourceVersion: "financial-arrangement-builder-v1", hasContractOverride: true,
          calendars: [{}], curves: [{}], warnings: ["CalendarCoverageExceeded:SYNTHETIC:2026-01-01:2028-01-01"]
        }
      }
    };
    result.packet = { ...result.packet!, preview: result.replay };
    api.replayFinancialArrangementEvidence.mockResolvedValue(result);
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("retained package"));
    await screen.findByText("Cash flows reproduced");
    expect(screen.getByLabelText("Reproduced contract diagnostics")).toBeVisible();
    expect(screen.getByLabelText("Reproduced contract diagnostics")).toHaveTextContent("Warning · FutureFixingIgnored · floating.fixings: A future fixing was retained but was not used as an observed rate.");
    expect(screen.getByLabelText("Reproduced calculation warnings")).toBeVisible();
    expect(screen.getByLabelText("Reproduced calculation warnings")).toHaveTextContent("CalendarCoverageExceeded:SYNTHETIC:2026-01-01:2028-01-01");
    expect(screen.getByLabelText("Reproduced calculation assumptions")).toBeVisible();
    expect(screen.getByLabelText("Reproduced calculation assumptions")).toHaveTextContent("Future resets use the retained forward curve; they are projections.");
    expect(screen.getByLabelText("Reproduced knowledge cutoff")).toHaveTextContent("Knowledge cutoff defaults to the end of 2026-01-01 in UTC.");
  });

  it("displays an explicit saved knowledge cutoff without replacing it with the default policy", async () => {
    const result = verified();
    result.packet = { ...result.packet!, calculationCulture: "ar-SA", request: { ...request, knowledgeCutoff: "2026-01-01T13:00:00-07:00" } };
    api.replayFinancialArrangementEvidence.mockResolvedValue(result);
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("retained package"));
    await screen.findByText("Cash flows reproduced");
    expect(screen.getByLabelText("Reproduced knowledge cutoff")).toHaveTextContent("Knowledge cutoff 2026-01-01T13:00:00-07:00");
    expect(screen.getByLabelText("Source calculation culture")).toHaveTextContent("Source calculation culture: ar-SA");
    expect(screen.queryByText(/Knowledge cutoff defaults/)).toBeNull();
  });

  it("rejects an oversized file before sending it to the server", async () => {
    const file = fileWithText("{}");
    Object.defineProperty(file, "size", { value: ARRANGEMENT_EVIDENCE_MAX_BYTES + 1 });
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(file);
    expect(await screen.findByRole("alert")).toHaveTextContent("4 MiB");
    expect(api.replayFinancialArrangementEvidence).not.toHaveBeenCalled();
  });

  it("ignores late results from an earlier file even when the transport ignores abort", async () => {
    const first = deferred<FinancialArrangementEvidenceReplay>();
    api.replayFinancialArrangementEvidence.mockReturnValueOnce(first.promise).mockResolvedValueOnce(verified("Second arrangement"));
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("first"));
    await waitFor(() => expect(api.replayFinancialArrangementEvidence).toHaveBeenCalledTimes(1));
    selectFile(fileWithText("second"));
    await screen.findByText(/Second arrangement · USD/);
    expect(api.replayFinancialArrangementEvidence.mock.calls[0][1]?.signal?.aborted).toBe(true);
    await act(async () => { first.resolve(verified("First arrangement")); });
    expect(screen.queryByText(/First arrangement · USD/)).toBeNull();
    expect(screen.getByLabelText("Complete arrangement evidence JSON")).toHaveTextContent("second");
  });

  it("cancels replay and discards its late result", async () => {
    const pending = deferred<FinancialArrangementEvidenceReplay>();
    api.replayFinancialArrangementEvidence.mockReturnValue(pending.promise);
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("{}"));
    await waitFor(() => expect(api.replayFinancialArrangementEvidence).toHaveBeenCalledTimes(1));
    fireEvent.click(screen.getByRole("button", { name: "Cancel evidence request" }));
    await act(async () => { pending.resolve(verified()); });
    expect(screen.queryByText("Cash flows reproduced")).toBeNull();
    expect(screen.getByText("Evidence request cancelled.")).toBeInTheDocument();
  });

  it("cancels a pending export when the current arrangement changes", async () => {
    const pending = deferred<Blob>();
    api.exportFinancialArrangementEvidence.mockReturnValue(pending.promise);
    const { rerender } = render(<FinancialArrangementEvidencePanel request={request} />);
    fireEvent.click(screen.getByRole("button", { name: "Download arrangement evidence" }));
    rerender(<FinancialArrangementEvidencePanel request={null} />);
    await act(async () => { pending.resolve(new Blob(["stale"])); });
    expect(api.exportFinancialArrangementEvidence.mock.calls[0][1]?.signal?.aborted).toBe(true);
    expect(createObjectURL).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Download arrangement evidence" })).toBeDisabled();
  });

  it("retains calculated scenarios in the download only while they are selected", async () => {
    api.exportFinancialArrangementEvidence.mockResolvedValue(new Blob(["{}"]));
    const scenarios = {
      calls: { discountRate: null, discountRateUnit: null },
      prepayment: { prepayments: [{ date: "2027-01-01", amount: "30000" }], application: "PreserveInstallments" as const }
    };
    render(<FinancialArrangementEvidencePanel request={request} scenarios={scenarios} />);
    const include = screen.getByRole("checkbox", { name: /Include the calculated hypothetical calls and the hypothetical prepayment/ });
    expect(include).toBeChecked();

    fireEvent.click(screen.getByRole("button", { name: "Download arrangement evidence" }));
    await screen.findByText("Arrangement evidence downloaded with hypothetical calls and the hypothetical prepayment.");
    expect(api.exportFinancialArrangementEvidence.mock.calls[0][0]).toEqual({ ...request, scenarios });

    fireEvent.click(include);
    fireEvent.click(screen.getByRole("button", { name: "Download arrangement evidence" }));
    await screen.findByText("Arrangement evidence downloaded.");
    expect(api.exportFinancialArrangementEvidence.mock.calls[1][0]).toBe(request);
  });

  it("shows saved scenarios only after the server reproduced them", async () => {
    const callTotals = (interest: string, premium: string, total: string) => ({
      interest, capitalizedInterest: "0", principal: "100000", fees: "0", redemptionPremium: premium, totalPayments: total,
      finalBalance: "0", weightedAverageLifeYears: "1", firstPaymentDate: "2027-01-01", lastPaymentDate: "2027-01-01"
    });
    const call = (id: string, date: string | null, total: string, delta: string | null) => ({
      scenarioId: id, exerciseDate: date, callEntryStartDate: date, callPricePercentOfPar: date ? "102" : null, cashFlows: [],
      totals: callTotals(date ? "6000" : "18000", date ? "2000" : "0", total), presentValue: null, effectiveAnnualRate: null,
      interestDeltaVsMaturity: null, totalPaymentsDeltaVsMaturity: delta, engineOutputHash: "h", isHypothetical: true, isConfirmedRedemption: false
    });
    const result = verified();
    result.packet = {
      ...result.packet!, schemaVersion: 2,
      scenarios: {
        callSelection: { exerciseDates: null, discountRate: null, discountRateUnit: null },
        calls: {
          definitionHash: "h", asOfDate: "2026-01-01", discountRateFraction: null, methodology: "m",
          toMaturity: call("to-maturity", null, "118000", null), calls: [call("call:2027-01-01", "2027-01-01", "108000.123456789", "-9999.876543211")],
          lowestEffectiveRateScenarioId: null, diagnostics: [], isHypothetical: true, isOptionValue: false, isFairValue: false, grantsTransactionAuthority: false
        },
        prepaymentSelection: null, prepayment: null, isHypothetical: true, isPostable: false, grantsTransactionAuthority: false
      }
    };
    api.replayFinancialArrangementEvidence.mockResolvedValue(result);
    render(<FinancialArrangementEvidencePanel request={null} />);
    selectFile(fileWithText("{}"));

    const table = await screen.findByRole("table", { name: "Reproduced call scenarios" });
    expect(table).toHaveTextContent("Hypothetical call 2027-01-01 at 102% of par");
    expect(table).toHaveTextContent("108,000.123456789");
    expect(table).toHaveTextContent("-9,999.876543211");
    expect(screen.getByLabelText("Reproduced hypothetical scenarios")).toHaveTextContent("not a confirmed redemption or prepayment");
    expect((await axe(document.body)).violations).toEqual([]);
  });
});
