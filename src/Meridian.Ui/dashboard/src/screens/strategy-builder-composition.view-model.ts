// Defaults and edits for the composition parts of a strategy definition: groups, components,
// selections, staged trades and parameter rules. Each is absent from a definition that does not use it, so an
// older definition reads, compares and saves exactly as it did.
import type {
  StrategyComponent,
  StrategyDefinition,
  StrategyGroup,
  StrategyGroupMember,
  StrategyParameterConstraint,
  StrategyParameterSpecification,
  StrategyScaleIn,
  StrategyScaleOut,
  StrategySelection
} from "@/types";
import {
  createOrderSettings,
  getDefinitionValue,
  setDefinitionValue
} from "@/screens/strategy-builder-screen.view-model";

export const PARAMETER_UNITS = ["ratio", "money", "shares", "price", "days"] as const;

export function createGroup(): StrategyGroup {
  return { name: "", members: [] };
}

export function createGroupMember(instrument = ""): StrategyGroupMember {
  return { instrument };
}

export function createComponent(): StrategyComponent {
  return { name: "", description: "", parameters: [], expression: "" };
}

export function createSelection(group = ""): StrategySelection {
  return {
    name: "", group, when: "true", everyDays: 0, score: "", prefer: "Highest", count: "1", exposure: "1",
    unfilled: "Redistribute", minimumMembers: 1, tolerance: 0.01, order: createOrderSettings()
  };
}

export function createScaleIn(): StrategyScaleIn {
  return { reason: "", when: "", notional: "" };
}

export function createScaleOut(): StrategyScaleOut {
  return { reason: "", when: "", fraction: "0.5" };
}

export function createParameterConstraint(): StrategyParameterConstraint {
  return { reason: "", require: "" };
}

/** Adds to a list the definition may not have yet. */
export function appendOptionalItem(definition: StrategyDefinition, listPath: string, item: unknown): StrategyDefinition {
  const list = getDefinitionValue(definition, listPath);
  return setDefinitionValue(definition, listPath, Array.isArray(list) ? [...list, item] : [item]);
}

/** Removes an item, and the list with its last one, so the definition goes back to not using it. */
export function removeOptionalItem(definition: StrategyDefinition, listPath: string, index: number): StrategyDefinition {
  const list = getDefinitionValue(definition, listPath);
  if (!Array.isArray(list) || index < 0 || index >= list.length) return definition;
  return setDefinitionValue(definition, listPath, list.length === 1 ? undefined : list.filter((_, position) => position !== index));
}

/** Declares limits for a parameter, or drops them. */
export function setParameterSpecification(
  definition: StrategyDefinition, name: string, specification: StrategyParameterSpecification | null
): StrategyDefinition {
  const others = Object.entries(definition.parameterSpecifications ?? {}).filter(([key]) => key !== name);
  const next = specification ? [...others, [name, specification] as const] : others;
  return { ...definition, parameterSpecifications: next.length > 0 ? Object.fromEntries(next) : undefined };
}

/** Names of the groups the pickers offer. */
export function declaredGroups(definition: StrategyDefinition): string[] {
  return [...new Set((definition.groups ?? []).map((group) => group.name.trim()).filter(Boolean))];
}

/** "a, b" -> ["a", "b"]; what is being typed after the last comma is kept. */
export function parseArgumentNames(text: string): string[] {
  const names = text.split(",").map((name) => name.trim());
  return names.length === 1 && names[0] === "" ? [] : names;
}
