import { describe, expect, it } from "vitest";
import {
  EMPTY_FEE_FORM, buildFeeInput, continueForm, endOptions, feeFormProblem, feePreviewDetail, hasEnded, readableBasis, scheduleText, signedAmount, termsText, type FeeForm
} from "@/screens/fund-fees.view-model";
import { feePreview, feeRun, feeSchedule, performanceTerms } from "@/screens/fund-fees.fixtures";

const management: FeeForm = { ...EMPTY_FEE_FORM, entityId: "entity-1", firstRunOn: "2026-10-31", ratePercent: "1.35", yearBasisDays: "365" };

describe("fund fee decisions", () => {
  it("asks for each kind's own terms and guesses none of them", () => {
    expect(feeFormProblem(management)).toBeNull();
    expect(feeFormProblem({ ...management, yearBasisDays: "" })).toMatch(/year basis/);
    expect(feeFormProblem({ ...management, ratePercent: "0" })).toMatch(/percentage above 0/);
    expect(feeFormProblem({ ...management, ratePercent: "101" })).toMatch(/percentage above 0/);
    expect(feeFormProblem({ ...management, firstRunOn: "2026-10-30" })).toMatch(/last day of a month/);
    expect(feeFormProblem({ ...management, endsOn: "2026-12-30" })).toMatch(/month end/);
    expect(feeFormProblem({ ...management, cadence: "Quarterly", endsOn: "2027-03-31" })).toMatch(/own run dates/);
    expect(feeFormProblem({ ...management, cadence: "Quarterly", endsOn: "2027-01-31" })).toBeNull();
    expect(feeFormProblem({ ...management, accrueFrom: "2026-11-01" })).toMatch(/first accrual day/);
    const performance: FeeForm = { ...management, kind: "performance-fee-accrual", yearBasisDays: "" };
    expect(feeFormProblem(performance)).toMatch(/high-water mark/);
    expect(feeFormProblem({ ...performance, highWaterMark: "10000000" })).toMatch(/date the high-water mark was measured/);
    const marked = { ...performance, highWaterMark: "10000000", highWaterMarkDate: "2026-09-30" };
    expect(feeFormProblem(marked)).toMatch(/hurdle/);
    expect(feeFormProblem({ ...marked, hurdleAmount: "0" })).toBeNull();
    expect(feeFormProblem({ ...marked, hurdleAmount: "0", highWaterMarkDate: "2026-10-31" })).toMatch(/before the first run/);
    const dated = { ...marked, hurdleAmount: "0" };
    for (const openingBalanceDate of ["2026-09-29", "2026-10-31"]) expect(feeFormProblem({ ...dated, openingBalanceDate })).toMatch(/opening balance date/);
    expect(feeFormProblem({ ...dated, openingBalanceDate: "2026-10-01" })).toBeNull();
    expect(feeFormProblem({ ...management, kind: "fund-expense-accrual" })).toMatch(/Name the expense/);
    expect(feeFormProblem({ ...management, kind: "fund-expense-accrual", expenseId: "audit" })).toMatch(/annual amount/);
  });

  it("sends the rate as the percentage entered and drops terms the kind does not use", () => {
    const input = buildFeeInput({ ...management, highWaterMark: "5", highWaterMarkDate: "2026-09-30", openingBalanceDate: "2026-10-01", crystallize: true, expenseId: "old", annualAmount: "9" }, { fundProfileId: "fund", ledgerBookId: "book" }, { evidenceId: "ima" });
    expect(input).toMatchObject({ ratePercent: 1.35, yearBasisDays: 365, highWaterMark: null, highWaterMarkDate: null, openingBalanceDate: null, crystallize: false, expenseId: null, annualAmount: null, evidence: [{ evidenceId: "ima" }] });
    expect(buildFeeInput({ ...management, kind: "performance-fee-accrual", highWaterMark: "5", highWaterMarkDate: "2026-09-30", hurdleAmount: "0", accrueFrom: "2026-10-05" }, { fundProfileId: "f", ledgerBookId: "b" }, {}))
      .toMatchObject({ accrueFrom: null, yearBasisDays: null, highWaterMark: 5, highWaterMarkDate: "2026-09-30", openingBalanceDate: null, hurdleAmount: 0 });
  });

  it("offers an end only from the latest run that has a journal, on month ends", () => {
    expect(endOptions(feeSchedule(), [])).toMatchObject({ beforeAny: true, dates: expect.arrayContaining(["2026-10-31", "2026-11-30", "2027-02-28"]) });
    const after = endOptions(feeSchedule(), [feeRun({ effectiveDate: "2026-11-30" }), feeRun(), feeRun({ effectiveDate: "2026-12-31", journalEntryId: null })]);
    expect(after.beforeAny).toBe(false);
    expect(after.dates[0]).toBe("2026-11-30");
    expect(endOptions(feeSchedule({ lastRunOn: "2026-12-31" }), []).dates).toEqual(["2026-10-31", "2026-11-30", "2026-12-31"]);
  });

  it("continues an ended schedule from the next day without a gap or an overlap", () => {
    expect(continueForm(feeSchedule({ lastRunOn: "2027-01-31" }))).toMatchObject({ accrueFrom: "2027-02-01", firstRunOn: "2027-02-28", ratePercent: "2", endsOn: "" });
    expect(continueForm(feeSchedule({ cadence: "Quarterly", lastRunOn: "2026-12-31" }))).toMatchObject({ accrueFrom: "2027-01-01", firstRunOn: "2027-03-31" });
    // One that never ran starts again where it would have started.
    expect(continueForm(feeSchedule({ lastRunOn: "2026-10-30", accrueFrom: "2026-10-12" }))).toMatchObject({ accrueFrom: "2026-10-12", firstRunOn: "2026-10-31" });
    expect(continueForm(feeSchedule({ kind: "performance-fee-accrual", lastRunOn: "2026-12-31", terms: performanceTerms }))).toMatchObject({
      accrueFrom: "", highWaterMark: "10000000", highWaterMarkDate: "2025-12-31", openingBalanceDate: "2026-01-01"
    });
    // A year-end crystallization usually continues as a monthly accrual, which would otherwise crystallize every month.
    expect(continueForm(feeSchedule({ kind: "performance-fee-accrual", lastRunOn: "2026-12-31", terms: { ...performanceTerms, crystallize: true } })).crystallize).toBe(false);
  });

  it("ends and continues schedules the API created on another rhythm", () => {
    const daily = feeSchedule({ cadence: "Daily", monthEnd: false, firstRunOn: "2026-10-30" });
    expect(endOptions(daily, []).dates.slice(0, 3)).toEqual(["2026-10-30", "2026-10-31", "2026-11-01"]);
    expect(scheduleText(daily)).toBe("Every day from 2026-10-30");
    expect(continueForm({ ...daily, lastRunOn: "2026-11-10" })).toMatchObject({ cadence: "Monthly", accrueFrom: "2026-11-11", firstRunOn: "2026-11-30" });
    const midMonth = feeSchedule({ monthEnd: false, firstRunOn: "2026-10-31" });
    expect(endOptions(midMonth, []).dates.slice(0, 5)).toEqual(["2026-10-31", "2026-11-30", "2026-12-31", "2027-01-31", "2027-02-28"]);
    expect(endOptions({ ...midMonth, firstRunOn: "2026-10-15" }, []).dates.slice(0, 2)).toEqual(["2026-10-15", "2026-11-15"]);
    expect(continueForm({ ...midMonth, firstRunOn: "2026-10-15", lastRunOn: "2026-11-15" })).toMatchObject({ accrueFrom: "2026-11-16", firstRunOn: "2026-11-30" });
  });

  it("says what a figure is, and never shows an unknown one as zero", () => {
    const [exact, later] = feePreview().runs as [ReturnType<typeof feePreview>["runs"][number], ReturnType<typeof feePreview>["runs"][number]];
    expect(readableBasis("Management fee accrual for fund-a period 7c059a4d-19fc-479b-9613-8e405875296d (16438.36 on 30/365 days); rate 0.02"))
      .toBe("Management fee accrual (16438.36 on 30/365 days); rate 0.02");
    expect(signedAmount(later, "USD")).toBe("Not known yet");
    expect(feePreviewDetail(later)).toMatch(/once the run before it is posted/);
    expect(feePreviewDetail({ ...exact, certainty: "Estimate" })).toMatch(/^Estimate from the ledger as it stands now/);
    expect(signedAmount({ amount: 100, reduces: true }, "USD")).toMatch(/^[-−(]/);
    expect(termsText(feeSchedule(), "USD")).toBe("2% a year of opening net assets, 365-day year");
    const performance = feeSchedule({ kind: "performance-fee-accrual", terms: { ...performanceTerms, crystallize: true } });
    expect(termsText(performance, "USD")).toMatch(/^20% above a high-water mark of \$10,000,000\.00 at 2025-12-31 and a hurdle of \$0\.00, books opened 2026-01-01, crystallized$/);
    expect(termsText({ ...performance, terms: { ...performanceTerms, highWaterMarkDate: null, openingBalanceDate: null } }, "USD")).toMatch(/with no date/);
    expect(scheduleText(feeSchedule({ lastRunOn: "2026-10-30" }))).toBe("Ended before any run");
    expect(hasEnded(feeSchedule({ lastRunOn: "2026-12-31" }), "2026-12-24")).toBe(false);
    expect(hasEnded(feeSchedule({ lastRunOn: "2026-12-31", endedBy: "controller" }), "2026-12-24")).toBe(false);
    expect(hasEnded(feeSchedule({ lastRunOn: "2026-10-30", endedBy: "controller" }), "2026-10-01")).toBe(true);
  });
});
