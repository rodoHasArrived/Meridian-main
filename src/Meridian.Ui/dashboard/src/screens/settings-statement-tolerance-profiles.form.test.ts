import { describe, expect, it } from "vitest";
import {
  describeChange,
  describeCandidateWindow,
  describeVarianceCap,
  formatSettlementWindow,
  formFromRules,
  parseSettlementWindow,
  profileIdProblem,
  rulesFromForm
} from "@/screens/settings-statement-tolerance-profiles.form";
import type { StatementToleranceRules } from "@/types/statement-tolerance-profiles";

const builtIn: StatementToleranceRules = {
  cashRules: [{ ruleId: "cash-default-absolute-v1", absoluteCashTolerance: 0.01, basisPointCashTolerance: null, settlementDateToleranceDays: 5 / 1440 }],
  positionRules: [{ ruleId: "position-default-v1", quantityTolerance: 0.0001, marketValueTolerance: 0, priceTolerance: 0 }],
  transactionRules: [{ ruleId: "transaction-default-v1", absoluteCashTolerance: 0.01, settlementDateToleranceDays: 0, priceTolerance: 0 }]
};

describe("statement tolerance profile form", () => {
  it("shows settlement windows in the shortest exact unit and reads them back", () => {
    expect(formatSettlementWindow(5 / 1440)).toBe("5m");
    expect(formatSettlementWindow(2 / 24)).toBe("2h");
    expect(formatSettlementWindow(1.5)).toBe("1.5d");
    expect(formatSettlementWindow(0)).toBe("0d");
    expect(parseSettlementWindow("5m")).toBeCloseTo(5 / 1440, 12);
    expect(parseSettlementWindow("2 h")).toBeCloseTo(2 / 24, 12);
    expect(parseSettlementWindow("3")).toBe(3);
    expect(parseSettlementWindow("soon")).toBeNaN();
  });

  it("round-trips the built-in thresholds through the editor", () => {
    const parsed = rulesFromForm(formFromRules(builtIn));

    expect(parsed.ok).toBe(true);
    if (parsed.ok) {
      expect(parsed.rules.cashRules[0]!.settlementDateToleranceDays).toBeCloseTo(5 / 1440, 12);
      expect(parsed.rules.positionRules[0]!.quantityTolerance).toBe(0.0001);
      expect(parsed.rules.cashRules[0]!.basisPointCashTolerance).toBeNull();
    }
  });

  it("rejects negative amounts, long windows, duplicate ids and empty categories before a round trip", () => {
    const form = formFromRules(builtIn);
    form.cash = [
      { ruleId: "a", absolute: "-1", basisPoints: "", window: "40d" },
      { ruleId: "a", absolute: "1", basisPoints: "20000", window: "1d" }
    ];
    form.position = [];

    const parsed = rulesFromForm(form);

    expect(parsed.ok).toBe(false);
    if (parsed.ok === false) {
      expect(parsed.problems).toEqual(expect.arrayContaining([
        expect.stringContaining("cannot be negative"),
        expect.stringContaining("at most 31 days"),
        expect.stringContaining("used twice"),
        expect.stringContaining("at most 10000"),
        expect.stringContaining("Add at least one position rule")
      ]));
    }
  });

  it("reads blank profile-wide settings as the default window and no cap, and round-trips set values", () => {
    const blank = rulesFromForm(formFromRules(builtIn));
    expect(blank.ok && blank.rules.candidateDateWindowDays).toBeNull();
    expect(blank.ok && blank.rules.absorbedVarianceCap).toBeNull();

    const form = formFromRules({ ...builtIn, candidateDateWindowDays: 5, absorbedVarianceCap: 250.5 });
    expect(form.candidateDateWindowDays).toBe("5");
    expect(form.absorbedVarianceCap).toBe("250.5");
    const parsed = rulesFromForm(form);
    expect(parsed.ok && parsed.rules.candidateDateWindowDays).toBe(5);
    expect(parsed.ok && parsed.rules.absorbedVarianceCap).toBe(250.5);

    const zero = rulesFromForm({ ...form, candidateDateWindowDays: "0", absorbedVarianceCap: "0" });
    expect(zero.ok && zero.rules.candidateDateWindowDays).toBe(0);
    expect(zero.ok && zero.rules.absorbedVarianceCap).toBe(0);
  });

  it("reads a blank value basis-point allowance as none and round-trips a set one", () => {
    const blank = rulesFromForm(formFromRules(builtIn));
    expect(blank.ok && blank.rules.positionRules[0]!.basisPointMarketValueTolerance).toBeNull();

    const form = formFromRules({ ...builtIn, positionRules: [{ ...builtIn.positionRules[0]!, basisPointMarketValueTolerance: 10 }] });
    expect(form.position[0]!.valueBasisPoints).toBe("10");
    const parsed = rulesFromForm(form);
    expect(parsed.ok && parsed.rules.positionRules[0]!.basisPointMarketValueTolerance).toBe(10);

    const tooLarge = rulesFromForm({ ...form, position: [{ ...form.position[0]!, valueBasisPoints: "10001" }] });
    expect(tooLarge.ok === false && tooLarge.problems).toEqual([expect.stringContaining("at most 10000")]);
  });

  it.each([["32"], ["-1"], ["1.5"], ["two"]])("rejects a candidate date window of %s", value => {
    const parsed = rulesFromForm({ ...formFromRules(builtIn), candidateDateWindowDays: value });
    expect(parsed.ok).toBe(false);
    if (parsed.ok === false) expect(parsed.problems).toEqual([expect.stringContaining("whole number of business days from 0 to 31")]);
  });

  it("rejects a negative or unreadable absorbed variance cap", () => {
    const negative = rulesFromForm({ ...formFromRules(builtIn), absorbedVarianceCap: "-0.01" });
    expect(negative.ok === false && negative.problems).toEqual([expect.stringContaining("Absorbed variance cap: cannot be negative")]);
    const unreadable = rulesFromForm({ ...formFromRules(builtIn), absorbedVarianceCap: "lots" });
    expect(unreadable.ok === false && unreadable.problems).toEqual([expect.stringContaining("enter an amount")]);
  });

  it("checks new profile ids against the host's shape and existing ids", () => {
    expect(profileIdProblem("Custody Cash", [])).toMatch(/lowercase letters/);
    expect(profileIdProblem("statement-default", ["statement-default"])).toMatch(/already exists/);
    expect(profileIdProblem("custody-cash", ["statement-default"])).toBeNull();
  });

  it("describes preview changes in operator terms", () => {
    expect(describeChange({ category: "Cash", ruleId: "c1", setting: "absoluteCashTolerance", before: 1, after: 5, direction: "Looser" }))
      .toBe('Cash rule "c1" amount: 1 → 5 (looser).');
    expect(describeChange({ category: "Cash", ruleId: "c1", setting: "settlementDateToleranceDays", before: 1, after: 5 / 1440, direction: "Tighter" }))
      .toBe('Cash rule "c1" settlement window: 1d → 5m (tighter).');
    expect(describeChange({ category: "Position", ruleId: "p2", setting: "rule", direction: "Added" }))
      .toContain("another way for rows to match");
    expect(describeChange({ category: "Matching", ruleId: "profile", setting: "candidateDateWindowDays", before: null, after: 5, direction: "Looser" }))
      .toBe("Candidate date window: default (2 business days) → 5 business days (looser).");
    expect(describeChange({ category: "Matching", ruleId: "profile", setting: "absorbedVarianceCap", before: 100, after: null, direction: "Looser" }))
      .toBe("Absorbed variance cap: 100 → no limit (looser).");
    expect(describeCandidateWindow(1)).toBe("1 business day");
    expect(describeVarianceCap(null)).toBe("no limit");
  });
});
