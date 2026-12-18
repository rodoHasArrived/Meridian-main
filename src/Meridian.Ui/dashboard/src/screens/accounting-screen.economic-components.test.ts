import { describe, expect, it } from "vitest";
import type { PostingRule } from "@/types";
import {
  parseEconomicComponentInputs,
  resolveRuleEconomicComponentFields,
  ruleUsesEconomicComponentTotal
} from "@/screens/accounting-screen.economic-components";

const loanPaymentRule: PostingRule = {
  ruleId: "posting.loan-payment",
  displayName: "Loan payment received",
  sourceEventType: "LoanPaymentReceived",
  templateId: "generated",
  ruleVersion: "v1",
  isArchived: false,
  priority: 100,
  formulas: [
    { formulaId: "cash-received", kind: "SourceAmount", value: 0, currency: "USD" },
    { formulaId: "component.interest", kind: "EconomicComponent", value: 0, currency: "USD" },
    { formulaId: "component.principal", kind: "EconomicComponent", value: 0, currency: "USD" },
    // Declared but posted by no line: not an input.
    { formulaId: "component.fee", kind: "EconomicComponent", value: 0, currency: "USD" }
  ],
  generatedPostings: [
    { lineId: "cash", accountPath: "assets/cash", side: "Debit", amountFormulaId: "cash-received", amount: 0, currency: "USD" },
    { lineId: "principal", accountPath: "assets/loans", side: "Credit", amountFormulaId: "component.principal", amount: 0, currency: "USD" },
    { lineId: "interest", accountPath: "income/interest", side: "Credit", amountFormulaId: "component.interest", amount: 0, currency: "USD" }
  ]
};

describe("economic component dry-run inputs", () => {
  it("offers one input per component the rule's lines post, in vocabulary order", () => {
    expect(resolveRuleEconomicComponentFields(loanPaymentRule).map((field) => field.componentId))
      .toEqual(["component.principal", "component.interest"]);
    expect(resolveRuleEconomicComponentFields({ ...loanPaymentRule, formulas: [], generatedPostings: [] })).toEqual([]);
    expect(resolveRuleEconomicComponentFields(null)).toEqual([]);
  });

  it("treats a blank component as not supplied and parses the rest", () => {
    const fields = resolveRuleEconomicComponentFields(loanPaymentRule);
    const parsed = parseEconomicComponentInputs(fields, { "component.principal": "1000", "component.interest": " " }, "1200");

    expect(parsed.error).toBeNull();
    expect(parsed.components).toEqual({ "component.principal": 1000 });
    expect(parsed.eventAmount).toBe(1200);
  });

  it("accepts an explicit zero but refuses negative or non-numeric amounts", () => {
    const fields = resolveRuleEconomicComponentFields(loanPaymentRule);

    expect(parseEconomicComponentInputs(fields, { "component.interest": "0" }, "").components)
      .toEqual({ "component.interest": 0 });
    expect(parseEconomicComponentInputs(fields, { "component.interest": "-5" }, "").error).toContain("Interest");
    expect(parseEconomicComponentInputs(fields, { "component.principal": "abc" }, "").error).toContain("Principal");
    expect(parseEconomicComponentInputs(fields, {}, "0").error).toContain("positive event amount");
  });

  it("detects rules that post the components' total", () => {
    expect(ruleUsesEconomicComponentTotal(loanPaymentRule)).toBe(false);
    expect(ruleUsesEconomicComponentTotal({
      ...loanPaymentRule,
      formulas: [...(loanPaymentRule.formulas ?? []), { formulaId: "cash-total", kind: "EconomicComponentTotal", value: 0, currency: "USD" }],
      generatedPostings: [
        ...(loanPaymentRule.generatedPostings ?? []),
        { lineId: "cash-out", accountPath: "assets/cash", side: "Credit", amountFormulaId: "cash-total", amount: 0, currency: "USD" }
      ]
    })).toBe(true);
  });
});
