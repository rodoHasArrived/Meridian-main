// The vocabulary a Strategy Builder expression may use, as `/api/workstation/strategy/builder/catalog` returns it.

export interface StrategyBuilderFunctionParameter {
  name: string;
  description: string;
  optional: boolean;
  constant: boolean;
}

export interface StrategyBuilderCatalogFunction {
  name: string;
  category: string;
  signature: string;
  description: string;
  parameters: StrategyBuilderFunctionParameter[];
  /** May only be used inside a series expression. */
  seriesOnly: boolean;
}

export interface StrategyBuilderCatalogTerm {
  name: string;
  description: string;
  /** Financial unit, when known: ratio, money, shares, price or days. */
  unit?: string;
}

export interface StrategyBuilderCatalog {
  functions: StrategyBuilderCatalogFunction[];
  fields: StrategyBuilderCatalogTerm[];
  variables: StrategyBuilderCatalogTerm[];
  operators: StrategyBuilderCatalogTerm[];
  /** Read as `Alias.name`; each exists only for instruments that have it on record. */
  referenceFields?: StrategyBuilderCatalogTerm[];
}
