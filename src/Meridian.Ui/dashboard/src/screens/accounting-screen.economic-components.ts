import type { AccountingEconomicComponentId, PostingRule } from "@/types";

/**
 * Supported economic components (mirrors `AccountingEconomicComponents` on the server). The server
 * remains the authority: it rejects any id not in its vocabulary.
 */
export const ECONOMIC_COMPONENT_DEFINITIONS: ReadonlyArray<{
  componentId: AccountingEconomicComponentId;
  label: string;
  meaning: string;
}> = [
  { componentId: "component.principal", label: "Principal", meaning: "Principal bought, sold or repaid." },
  { componentId: "component.interest", label: "Interest", meaning: "Interest not recognized before this event." },
  { componentId: "component.accruedInterest", label: "Accrued interest", meaning: "Interest already in, or added to, a receivable." },
  { componentId: "component.commission", label: "Commission", meaning: "Brokerage commission on the event." },
  { componentId: "component.fee", label: "Fee", meaning: "Another transaction fee on the event." },
  { componentId: "component.withholdingTax", label: "Withholding tax", meaning: "Tax withheld at source from income." }
];

export interface EconomicComponentField {
  componentId: AccountingEconomicComponentId;
  label: string;
  meaning: string;
}

/** The components a rule's generated lines post, in vocabulary order. Empty for rules without components. */
export function resolveRuleEconomicComponentFields(rule: PostingRule | null | undefined): EconomicComponentField[] {
  if (!rule) {
    return [];
  }
  const lineFormulaIds = new Set((rule.generatedPostings ?? []).map((line) => line.amountFormulaId?.trim().toLowerCase()));
  const referenced = new Set(
    (rule.formulas ?? [])
      .filter((formula) => formula.kind === "EconomicComponent" && lineFormulaIds.has(formula.formulaId.trim().toLowerCase()))
      .map((formula) => formula.formulaId.trim().toLowerCase())
  );
  return ECONOMIC_COMPONENT_DEFINITIONS.filter((definition) => referenced.has(definition.componentId.toLowerCase()));
}

/** Whether the rule posts the total of the event's components (for a single settlement line). */
export function ruleUsesEconomicComponentTotal(rule: PostingRule | null | undefined): boolean {
  if (!rule) {
    return false;
  }
  const lineFormulaIds = new Set((rule.generatedPostings ?? []).map((line) => line.amountFormulaId?.trim().toLowerCase()));
  return (rule.formulas ?? []).some((formula) =>
    formula.kind === "EconomicComponentTotal" && lineFormulaIds.has(formula.formulaId.trim().toLowerCase()));
}

export interface ParsedEconomicComponentInputs {
  /** Components to send; a blank field is omitted, so the server reports it as missing rather than zero. */
  components: Partial<Record<AccountingEconomicComponentId, number>> | null;
  /** The operator's event amount, when entered. */
  eventAmount: number | null;
  error: string | null;
}

/**
 * Reads the dry-run inputs. Blank means "not supplied" (never zero); anything else must be a finite,
 * non-negative number. Sign and precision beyond that are the server's to judge.
 */
export function parseEconomicComponentInputs(
  fields: readonly EconomicComponentField[],
  values: Readonly<Record<string, string>>,
  eventAmountText: string
): ParsedEconomicComponentInputs {
  const components: Partial<Record<AccountingEconomicComponentId, number>> = {};
  for (const field of fields) {
    const text = (values[field.componentId] ?? "").trim();
    if (text === "") {
      continue;
    }
    const amount = Number(text);
    if (!Number.isFinite(amount) || amount < 0) {
      return { components: null, eventAmount: null, error: `Enter a non-negative amount for ${field.label}, or leave it blank to treat it as not supplied.` };
    }
    components[field.componentId] = amount;
  }

  const eventText = eventAmountText.trim();
  let eventAmount: number | null = null;
  if (eventText !== "") {
    eventAmount = Number(eventText);
    if (!Number.isFinite(eventAmount) || eventAmount <= 0) {
      return { components: null, eventAmount: null, error: "Enter a positive event amount, or leave it blank to use the rule's sample amount." };
    }
  }

  return {
    components: fields.length > 0 ? components : null,
    eventAmount,
    error: null
  };
}
