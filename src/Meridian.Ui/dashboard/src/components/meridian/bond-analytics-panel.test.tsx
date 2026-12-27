import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import { BondAnalyticsPanel } from "./bond-analytics-panel";
import type { BondAnalyticsResult } from "@/types/bond-analytics.types";

const SECURITY_ID = "11111111-1111-1111-1111-111111111111";
const OTHER_ID = "22222222-2222-2222-2222-222222222222";
function result(securityId = SECURITY_ID): BondAnalyticsResult {
  return {
    securityId,
    currency: "USD",
    modelVersion: "bond-analytics-v2",
    context: { asOf: "2026-10-29T00:00:00Z", settlementDate: "2026-10-30" },
    yieldConvention: "NominalPeriodic",
    cleanPrice: "99.125",
    dirtyPrice: "100.125",
    accruedInterest: "1",
    yieldToMaturity: "0.0512345",
    currentYield: "0.05044",
    macaulayDuration: "3.2",
    modifiedDuration: "3.1",
    convexity: "12.5",
    dv01: "0.031",
    yieldToWorst: "0.04",
    cashFlows: [
      {
        flowId: "flow",
        paymentDate: "2027-01-31",
        accrualStart: "2026-07-31",
        accrualEnd: "2027-01-31",
        interest: "2.5",
        principal: "100",
        timeInYears: "0.25"
      }
    ],
    exerciseYields: [],
    inputs: [
      {
        kind: "SecurityTerms",
        key: SECURITY_ID,
        version: 7,
        contentSha256: "abc123"
      }
    ],
    blockers: [],
    capabilities: [
      { operation: "Analytics", supported: true },
      { operation: "Posting", supported: false, reason: "Analysis only" }
    ],
    diagnostics: [],
    isBlocked: false
  };
}

function floatingResult(): BondAnalyticsResult {
  // Presentation fixture: arithmetic and retained input selection are exercised by the service integration tests.
  return {
    ...result(),
    modelVersion: "bond-analytics-v3",
    context: { asOf: "2026-02-15T00:00:00Z", settlementDate: "2026-02-15" },
    yieldToMaturity: "0.03",
    accruedInterest: "0.333333333333",
    spreadDv01: "0.019123456789",
    inputs: [
      ...result().inputs,
      {
        kind: "ForwardCurveVersion",
        key: "Synthetic SOFR",
        version: 4,
        versionId: "bbbbbbbb-0000-0000-0000-000000000002",
        contentSha256: "curve-content-hash"
      }
    ],
    cashFlows: [
      {
        flowId: "observed-sofr",
        paymentDate: "2026-07-15",
        accrualStart: "2026-01-15",
        accrualEnd: "2026-07-15",
        interest: "2",
        principal: "0",
        timeInYears: "0.416666666667",
        floatingCoupon: {
          resetDate: "2026-01-15",
          isObserved: true,
          indexName: "SOFR",
          indexRate: "0.03",
          spreadBps: "100",
          couponRate: "0.04",
          source: "Retained reset schedule"
        }
      },
      {
        flowId: "forecast-sofr",
        paymentDate: "2027-01-15",
        accrualStart: "2026-07-15",
        accrualEnd: "2027-01-15",
        interest: "1.5",
        principal: "0",
        timeInYears: "0.916666666667",
        floatingCoupon: {
          resetDate: "2026-07-15",
          isObserved: false,
          indexName: "SOFR",
          indexRate: "0.02",
          spreadBps: "100",
          couponRate: "0.03",
          source: "Synthetic retained SOFR curve"
        }
      }
    ]
  };
}

function submitPrice() {
  fireEvent.change(screen.getByLabelText("Clean price / 100"), { target: { value: "100" } });
  fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
}

describe("bond analytics panel", () => {
  it("provides accessible labels and semantic input groups", async () => {
    const { container } = render(<BondAnalyticsPanel securityId={SECURITY_ID} />);
    expect((await axe(container)).violations).toEqual([]);
  });
  it("requires user price input and displays server-calculated values and inspectable provenance", async () => {
    const calculate = vi.fn().mockResolvedValue(result());
    const user = userEvent.setup();
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    expect(calculate).not.toHaveBeenCalled();
    await user.type(screen.getByLabelText("Clean price / 100"), "99.125");
    await user.click(screen.getByRole("button", { name: "Calculate bond analytics" }));
    await screen.findByText("Calculation ready.");
    expect(calculate).toHaveBeenCalledWith(
      SECURITY_ID,
      expect.objectContaining({
        cleanPrice: "99.125",
        calculationVersion: "bond-analytics-v2",
        yieldConvention: "NominalPeriodic"
      }),
      expect.objectContaining({ allowDevelopmentFallback: false })
    );
    expect(screen.getByText("0.0512345")).toBeInTheDocument();
    expect(screen.getByText("SHA-256 abc123")).toBeInTheDocument();
    expect(screen.getByText(/Imported Pricing & Risk fields above remain separate/)).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Projected bond payments" })).toBeInTheDocument();
    await user.type(screen.getByLabelText("Clean price / 100"), "1");
    expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Projected bond payments" })).not.toBeInTheDocument();
  });

  it("requests the independent check only when opted in and shows a divergence as an alert", async () => {
    const diverged: BondAnalyticsResult = {
      ...result(),
      independentCheck: {
        status: "Diverged",
        engine: "QLNet",
        engineVersion: "1.13.2",
        meridianModelVersion: "bond-pricing-math-v1",
        method: "QLNet InterestRate discounting",
        comparisons: [
          { measure: "DirtyPrice", meridian: "100.125", independent: "100.1251", absoluteDifference: "0.0001", tolerance: "0.000001", withinTolerance: false },
          { measure: "Dv01", meridian: "0.031", independent: "0.031", absoluteDifference: "0", tolerance: "0.00000001", withinTolerance: true }
        ],
        reason: "Measures outside tolerance: DirtyPrice.",
        scope: "Independent analytical cross-check of the pricing kernel."
      }
    };
    const calculate = vi.fn().mockResolvedValueOnce(result()).mockResolvedValueOnce(diverged);
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    submitPrice();
    await screen.findByText("Calculation ready.");
    expect(calculate.mock.calls[0][1]).not.toHaveProperty("independentCheck");
    expect(screen.queryByRole("region", { name: "Independent pricing check" })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("checkbox", { name: /Independent check/ }));
    submitPrice();
    await screen.findByText("Calculation ready.");
    expect(calculate.mock.calls[1][1]).toEqual(expect.objectContaining({ independentCheck: "true" }));
    const section = screen.getByRole("region", { name: "Independent pricing check" });
    expect(within(section).getByRole("alert")).toHaveTextContent("Independent check diverged");
    expect(within(section).getByText(/Engine QLNet 1.13.2/)).toBeInTheDocument();
    expect(within(section).getByText("Outside tolerance")).toBeInTheDocument();
    // Meridian's own figures are still the headline values.
    expect(screen.getAllByText("100.125").length).toBeGreaterThan(0);
  });
  it("shows the schedule-level check and lists only the differing payment dates", async () => {
    const checked: BondAnalyticsResult = {
      ...result(),
      independentScheduleCheck: {
        status: "Diverged",
        engine: "QLNet",
        engineVersion: "1.13.2",
        method: "QLNet Schedule + FixedRateBond from declared terms",
        comparisons: [
          { measure: "AccruedInterest", meridian: "1.25", independent: "1.25", absoluteDifference: "0", tolerance: "0.000000001", withinTolerance: true }
        ],
        cashFlows: [
          { meridianPaymentDate: "2026-07-15", independentPaymentDate: "2026-07-15", meridianInterest: "2.5", independentInterest: "2.5", meridianPrincipal: "0", independentPrincipal: "0", tolerance: "0.000000001", matches: true },
          { meridianPaymentDate: null, independentPaymentDate: "2027-01-15", meridianInterest: null, independentInterest: "2.5", meridianPrincipal: null, independentPrincipal: "0", tolerance: "0.000000001", matches: false }
        ],
        reason: "1 cash-flow date(s) differ.",
        scope: "Independent re-derivation from the declared contract terms."
      }
    };
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={vi.fn().mockResolvedValue(checked)} />);
    submitPrice();
    await screen.findByText("Calculation ready.");
    const section = screen.getByRole("region", { name: "Independent schedule check" });
    expect(within(section).getByRole("alert")).toHaveTextContent("Schedule check diverged");
    const payments = within(section).getByRole("table", { name: "Independent schedule payments" });
    expect(within(payments).getByText("2027-01-15")).toBeInTheDocument();
    expect(within(payments).queryByText("2026-07-15")).not.toBeInTheDocument();
    expect(within(payments).getAllByText("Missing")).toHaveLength(2);
    expect(within(section).getByText("1 of 2 payment dates differ")).toBeInTheDocument();
  });
  it("lists the floating reset that differs even when every payment matches", async () => {
    const reset = {
      resetDate: "2026-01-15", meridianObserved: true, independentObserved: true, meridianIndexRate: "0.09", independentIndexRate: "0.03",
      meridianCouponRate: "0.035", independentCouponRate: "0.035", meridianSpreadBps: "100", independentSpreadBps: "100", tolerance: "0.00000000001", matches: false
    };
    const checked: BondAnalyticsResult = {
      ...result(),
      independentScheduleCheck: {
        status: "Diverged",
        engine: "QLNet",
        engineVersion: "1.13.2",
        method: "QLNet FloatingRateCoupon",
        comparisons: [],
        cashFlows: [],
        floatingCoupons: [
          reset,
          { ...reset, resetDate: "2026-07-15", meridianObserved: false, independentObserved: null, independentIndexRate: null, independentCouponRate: null },
          { ...reset, resetDate: "2027-01-15", meridianObserved: false, independentObserved: false, matches: true }
        ],
        reason: "2 floating reset(s) differ.",
        scope: "Independent re-derivation from the declared floating terms."
      }
    };
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={vi.fn().mockResolvedValue(checked)} />);
    submitPrice();
    await screen.findByText("Calculation ready.");
    const section = screen.getByRole("region", { name: "Independent schedule check" });
    const resets = within(section).getByRole("table", { name: "Independent floating resets" });
    expect(within(resets).getAllByText("0.09")).toHaveLength(2);
    expect(within(resets).getByText("0.03")).toBeInTheDocument();
    expect(within(resets).getByText("Observed / Observed")).toBeInTheDocument();
    expect(within(resets).getAllByText("100 / 100")).toHaveLength(2);
    expect(within(resets).getByText("Projected / Missing")).toBeInTheDocument();
    expect(within(resets).getAllByText("Missing")).toHaveLength(2);
    expect(within(resets).queryByText("2027-01-15")).not.toBeInTheDocument();
    expect(within(section).getByText(/2 of 3 floating resets differ/)).toBeInTheDocument();
  });
  it("shows unsupported reasons without substituting calculated metrics", async () => {
    const blocked = {
      ...result(),
      isBlocked: true,
      blockers: [
        {
          code: "UnsupportedCoupon",
          reason: "Inflation index projection requires an authoritative provider."
        }
      ]
    };
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={vi.fn().mockResolvedValue(blocked)} />);
    fireEvent.change(screen.getByLabelText("Clean price / 100"), {
      target: { value: "100" }
    });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    expect(await screen.findByText(/UnsupportedCoupon:/)).toBeInTheDocument();
    expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
  });

  it("aborts a previous security request and ignores a late response", async () => {
    let resolve: (value: BondAnalyticsResult) => void;
    const calculate = vi.fn().mockReturnValue(
      new Promise<BondAnalyticsResult>((done) => {
        resolve = done;
      })
    );
    const { rerender } = render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    fireEvent.change(screen.getByLabelText("Clean price / 100"), {
      target: { value: "100" }
    });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    rerender(<BondAnalyticsPanel securityId={OTHER_ID} calculate={calculate} />);
    expect(calculate.mock.calls[0][2].signal.aborted).toBe(true);
    await act(async () => resolve(result()));
    expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
    expect(screen.getByLabelText("Clean price / 100")).toHaveValue("");
  });

  it("rejects cross-security responses", async () => {
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={vi.fn().mockResolvedValue(result(OTHER_ID))} />);
    fireEvent.change(screen.getByLabelText("Clean price / 100"), {
      target: { value: "100" }
    });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("different security");
    expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
  });
});

describe("bond analytics calculation versions", () => {
  it("keeps v2 as the default and explicitly supports legacy v1 without floating measures", async () => {
    const calculate = vi.fn().mockResolvedValue({ ...result(), modelVersion: "bond-analytics-v1" });
    const user = userEvent.setup();
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    const selector = screen.getByLabelText("Calculation version");
    expect(selector).toHaveValue("bond-analytics-v2");
    await user.selectOptions(selector, "bond-analytics-v1");
    submitPrice();
    await screen.findByText("Calculation ready.");
    expect(calculate.mock.calls[0][1]).toMatchObject({ calculationVersion: "bond-analytics-v1" });
    expect(screen.getByText("Model: bond-analytics-v1")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Callable-bond horizon" })).toBeInTheDocument();
    expect(screen.getByText("YTM (annual fraction)")).toBeInTheDocument();
    expect(screen.queryByText(/SpreadDv01/)).not.toBeInTheDocument();
    expect(screen.queryByText("Fixing / source")).not.toBeInTheDocument();
  });

  it("requests v3 and displays source-selected fixings, projected-flow yield and distinct spread sensitivity", async () => {
    const calculate = vi.fn().mockResolvedValue(floatingResult());
    const user = userEvent.setup();
    const { container } = render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    await user.selectOptions(screen.getByLabelText("Calculation version"), "bond-analytics-v3");
    fireEvent.change(screen.getByLabelText("Calculation date (UTC)"), { target: { value: "2026-02-15" } });
    fireEvent.change(screen.getByLabelText("Settlement date"), { target: { value: "2026-02-15" } });
    fireEvent.change(screen.getByLabelText("Input basis"), { target: { value: "yield" } });
    fireEvent.change(screen.getByLabelText("Annual yield (0.05 = 5%)"), { target: { value: "0.03" } });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    await screen.findByText("Calculation ready.");
    expect(calculate).toHaveBeenCalledWith(SECURITY_ID, {
      asOf: "2026-02-15T00:00:00Z",
      settlementDate: "2026-02-15",
      calculationVersion: "bond-analytics-v3",
      yield: "0.03",
      yieldConvention: "NominalPeriodic"
    }, expect.objectContaining({ allowDevelopmentFallback: false }));
    expect(screen.getByText("Model: bond-analytics-v3")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Callable-bond horizon" })).not.toBeInTheDocument();
    expect(screen.getByText("Projected-flow yield (annual fraction)")).toBeInTheDocument();
    expect(screen.getByText(/not a discount margin/)).toBeInTheDocument();
    expect(screen.getByText("DV01 (price points / 100 / bp)")).toBeInTheDocument();
    expect(screen.getByText("SpreadDv01 (price points / 100 / +1 bp)")).toBeInTheDocument();
    expect(screen.getByText("0.019123456789")).toBeInTheDocument();
    expect(screen.queryByText("Yield to worst (annual fraction)")).not.toBeInTheDocument();
    await user.click(screen.getByText("Projected contractual payments (2)"));
    const payments = within(screen.getByRole("table", { name: "Projected bond payments" }));
    expect(payments.getByText("Observed fixing · SOFR")).toBeInTheDocument();
    expect(payments.getByText("Forecast fixing · SOFR")).toBeInTheDocument();
    expect(payments.getByText("Reset 2026-01-15")).toBeInTheDocument();
    expect(payments.getByText("Reset 2026-07-15")).toBeInTheDocument();
    expect(payments.getByText("Index fraction: 0.03")).toBeInTheDocument();
    expect(payments.getByText("Index fraction: 0.02")).toBeInTheDocument();
    expect(payments.getAllByText("Spread: 100 bp")).toHaveLength(2);
    expect(payments.getByText("Coupon fraction: 0.04")).toBeInTheDocument();
    expect(payments.getByText("Retained reset schedule")).toBeInTheDocument();
    expect(payments.getByText("Synthetic retained SOFR curve")).toBeInTheDocument();
    await user.click(screen.getByText("Input provenance and operation support"));
    expect(screen.getByText("Version ID bbbbbbbb-0000-0000-0000-000000000002")).toBeInTheDocument();
    expect(screen.getByText(/Synthetic SOFR · version 4/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it.each(["MissingFixing", "ForwardCurveRequired", "UnsupportedCouponStructure"])(
    "displays a %s refusal without metrics, payments or a retry using a different model",
    async (code) => {
      const calculate = vi.fn().mockResolvedValue({
        ...floatingResult(),
        isBlocked: true,
        blockers: [{ code, reason: "Retained inputs do not support this calculation." }]
      });
      render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
      fireEvent.change(screen.getByLabelText("Calculation version"), { target: { value: "bond-analytics-v3" } });
      submitPrice();
      expect(await screen.findByText(`${code}: Retained inputs do not support this calculation.`)).toBeInTheDocument();
      expect(screen.getByLabelText("Calculation version")).toHaveValue("bond-analytics-v3");
      expect(calculate).toHaveBeenCalledTimes(1);
      expect(calculate.mock.calls[0][1].calculationVersion).toBe("bond-analytics-v3");
      expect(screen.queryByText("Projected-flow yield (annual fraction)")).not.toBeInTheDocument();
      expect(screen.queryByText("0.019123456789")).not.toBeInTheDocument();
      expect(screen.queryByRole("table", { name: "Projected bond payments" })).not.toBeInTheDocument();
    }
  );

  it("cancels a pending request on model selection and ignores its late result", async () => {
    let resolve: (value: BondAnalyticsResult) => void;
    const calculate = vi.fn().mockReturnValue(new Promise<BondAnalyticsResult>((done) => { resolve = done; }));
    const user = userEvent.setup();
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    await user.selectOptions(screen.getByLabelText("Calculation version"), "bond-analytics-v3");
    submitPrice();
    await user.selectOptions(screen.getByLabelText("Calculation version"), "bond-analytics-v2");
    expect(calculate.mock.calls[0][2].signal.aborted).toBe(true);
    await act(async () => resolve(floatingResult()));
    expect(screen.queryByText("Calculation ready.")).not.toBeInTheDocument();
    expect(screen.queryByText("0.019123456789")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Calculate bond analytics" })).toBeEnabled();
  });

  it("refuses a response from a different model without displaying or retrying it", async () => {
    const calculate = vi.fn().mockResolvedValue(result());
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    fireEvent.change(screen.getByLabelText("Calculation version"), { target: { value: "bond-analytics-v3" } });
    submitPrice();
    expect(await screen.findByRole("alert")).toHaveTextContent("different model version");
    expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
    expect(calculate).toHaveBeenCalledTimes(1);
  });

  it("shows unavailable evidence and sensitivity without deriving a fixing or inserting zero", async () => {
    const floating = floatingResult();
    const calculate = vi.fn().mockResolvedValue({
      ...floating,
      spreadDv01: null,
      cashFlows: floating.cashFlows.map((flow) => ({ ...flow, floatingCoupon: null }))
    });
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    fireEvent.change(screen.getByLabelText("Calculation version"), { target: { value: "bond-analytics-v3" } });
    submitPrice();
    await screen.findByText("Calculation ready.");
    const spreadMetric = screen.getByText("SpreadDv01 (price points / 100 / +1 bp)").parentElement!;
    expect(within(spreadMetric).getByText("Unavailable")).toBeInTheDocument();
    expect(screen.getAllByText("Fixing evidence unavailable")).toHaveLength(2);
    expect(screen.queryByText("Observed fixing · SOFR")).not.toBeInTheDocument();
    expect(screen.queryByText("Forecast fixing · SOFR")).not.toBeInTheDocument();
  });
});

describe("bond analytics inputs", () => {
  it("accepts a leading-dot decimal and normalizes a cutoff without seconds to a UTC instant", async () => {
    const calculate = vi.fn().mockResolvedValue(result());
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    fireEvent.change(screen.getByLabelText("Input basis"), { target: { value: "yield" } });
    fireEvent.change(screen.getByLabelText("Annual yield (0.05 = 5%)"), { target: { value: ".05" } });
    fireEvent.change(screen.getByLabelText("Recorded cutoff (UTC, optional)"), { target: { value: "2026-10-29T09:30" } });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    await waitFor(() => expect(calculate).toHaveBeenCalledTimes(1));
    expect(calculate.mock.calls[0][1]).toMatchObject({ yield: ".05", knownAt: "2026-10-29T09:30:00Z" });
  });

  it("displays retained decimal strings exactly, digit-grouped, without float conversion", async () => {
    const calculate = vi.fn().mockResolvedValue({ ...result(), dirtyPrice: "1234567.123456789012" });
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} />);
    fireEvent.change(screen.getByLabelText("Clean price / 100"), { target: { value: "99" } });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    expect(await screen.findByText("1,234,567.123456789012")).toBeInTheDocument();
  });
});

describe("retained bond observations", () => {
  it("routes observed and forward blockers separately and preserves inputs when a fixing receipt is selected", async () => {
    const onSelectFixing = vi.fn();
    const onSelectForwardCurve = vi.fn();
    const calculate = vi.fn().mockResolvedValue({ ...floatingResult(), isBlocked: true, blockers: [{ code: "MissingFixing", reason: "No observed fixing for 2026-01-15." }] });
    const props = { securityId: SECURITY_ID, calculate, onSelectFixing, onSelectForwardCurve };
    const { rerender } = render(<BondAnalyticsPanel {...props} />);
    fireEvent.change(screen.getByLabelText("Calculation version"), { target: { value: "bond-analytics-v3" } });
    fireEvent.change(screen.getByLabelText("Calculation date (UTC)"), { target: { value: "2026-02-15" } });
    fireEvent.change(screen.getByLabelText("Settlement date"), { target: { value: "2026-02-16" } });
    fireEvent.change(screen.getByLabelText("Recorded cutoff (UTC, optional)"), { target: { value: "2026-02-16T12:00" } });
    fireEvent.change(screen.getByLabelText("Clean price / 100"), { target: { value: "98.123456789012345678" } });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    fireEvent.click(await screen.findByRole("button", { name: "Select observed fixing" }));
    expect(onSelectFixing).toHaveBeenCalledOnce(); expect(onSelectForwardCurve).not.toHaveBeenCalled();
    calculate.mockResolvedValue({ ...floatingResult(), isBlocked: true, blockers: [{ code: "ForwardCurveRequired", reason: "Future resets require a curve." }] });
    rerender(<BondAnalyticsPanel {...props} observedFixingReceiptIds={["fixing-receipt"]} />);
    expect(screen.getByLabelText("Calculation version")).toHaveValue("bond-analytics-v3");
    expect(screen.getByLabelText("Clean price / 100")).toHaveValue("98.123456789012345678");
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    fireEvent.click(await screen.findByRole("button", { name: "Select forward curve" }));
    expect(onSelectForwardCurve).toHaveBeenCalledOnce();
    expect(calculate.mock.calls[1][1]).toMatchObject({ calculationVersion: "bond-analytics-v3", asOf: "2026-02-15T00:00:00Z",
      settlementDate: "2026-02-16", knownAt: "2026-02-16T12:00:00Z", cleanPrice: "98.123456789012345678", observedFixingReceiptIds: "fixing-receipt" });
  });

  it("shows provider quotation evidence and submits only the immutable receipt", async () => {
    const calculate = vi.fn().mockResolvedValue(result());
    const loadObservations = vi.fn().mockResolvedValue([{
      securityId: SECURITY_ID, selectedSource: "Dealer A", goldenCopyPrice: "98.500000000000000001",
      priceAsOf: "2026-10-29T00:00:00Z", selectionReceiptId: "receipt-a", unit: "PercentOfPar",
      isStaleFallback: false, daysStale: 0,
      quotation: { basis: "Clean", convention: "Per100Face", status: "Bid", settlementDate: "2026-10-30", settlementBasis: "T+1 US government" }
    }]);
    const user = userEvent.setup();
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} loadObservations={loadObservations} />);
    await user.selectOptions(screen.getByLabelText("Input basis"), "retained");
    await user.click(screen.getByRole("button", { name: "Load retained observations" }));
    await screen.findByRole("option", { name: /Dealer A.*Fresh.*Bid.*Clean.*T\+1/ });
    await user.selectOptions(screen.getByLabelText("Use retained observation"), "receipt-a");
    expect(screen.getByLabelText("Retained observation evidence")).toHaveTextContent("98.500000000000000001");
    await user.click(screen.getByRole("button", { name: "Calculate bond analytics" }));
    await screen.findByText("Calculation ready.");
    const query = calculate.mock.calls[0][1];
    expect(query.selectionReceiptId).toBe("receipt-a");
    expect(query).not.toHaveProperty("cleanPrice");
    expect(query).not.toHaveProperty("yield");
    fireEvent.change(screen.getByLabelText("Calculation date (UTC)"), { target: { value: "2026-10-30" } });
    expect(screen.getByLabelText("Use retained observation")).toHaveValue("");
    expect(screen.queryByLabelText("Retained observation evidence")).not.toBeInTheDocument();
  });

  it("keeps calculation inputs while an actionable blocker opens convention review", async () => {
    const onReviewConventions = vi.fn();
    const calculate = vi.fn().mockResolvedValue({ ...result(), isBlocked: true,
      blockers: [{ code: "DeclaredScheduleRequired", reason: "Explicit day count required." }] });
    render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} onReviewConventions={onReviewConventions} />);
    fireEvent.change(screen.getByLabelText("Clean price / 100"), { target: { value: "98.5" } });
    fireEvent.submit(screen.getByRole("form", { name: "Bond analytics inputs" }));
    fireEvent.click(await screen.findByRole("button", { name: "Review conventions" }));
    expect(onReviewConventions).toHaveBeenCalledOnce();
    expect(screen.getByLabelText("Clean price / 100")).toHaveValue("98.5");
    expect(screen.getByText(/DeclaredScheduleRequired:/)).toBeInTheDocument();
  });
});

it("clears the prior calculation when source observations are reloaded", async () => {
  const calculate = vi.fn().mockResolvedValue(result());
  const loadObservations = vi.fn().mockResolvedValue([{
    securityId: SECURITY_ID, selectedSource: "Source", goldenCopyPrice: "100", priceAsOf: "2026-10-29T00:00:00Z",
    selectionReceiptId: "receipt", isStaleFallback: false, unit: "PercentOfPar"
  }]);
  const user = userEvent.setup();
  render(<BondAnalyticsPanel securityId={SECURITY_ID} calculate={calculate} loadObservations={loadObservations} />);
  await user.selectOptions(screen.getByLabelText("Input basis"), "retained");
  await user.click(screen.getByRole("button", { name: "Load retained observations" }));
  await screen.findByRole("option", { name: /Source.*Fresh/ });
  await user.selectOptions(screen.getByLabelText("Use retained observation"), "receipt");
  await user.click(screen.getByRole("button", { name: "Calculate bond analytics" }));
  await screen.findByText("Calculation ready.");
  await user.click(screen.getByRole("button", { name: "Load retained observations" }));
  expect(screen.queryByText("0.0512345")).not.toBeInTheDocument();
  expect(screen.getByLabelText("Use retained observation")).toHaveValue("");
});
