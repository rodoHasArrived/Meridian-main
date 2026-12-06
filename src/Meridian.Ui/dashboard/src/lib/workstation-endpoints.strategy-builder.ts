import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { queryString } from "./endpoint-query-string";
import { pathSegment } from "./workstation-endpoints";

// Strategy builder routes live in their own module so the shared endpoints file stays within
// the repository's file-size limit.
export const STRATEGY_BUILDER_API_ENDPOINTS = {
  catalog: UI_API_ROUTES.WorkstationStrategyBuilderCatalog,
  examples: UI_API_ROUTES.WorkstationStrategyBuilderExamples,
  validate: UI_API_ROUTES.WorkstationStrategyBuilderValidate,
  definitions: UI_API_ROUTES.WorkstationStrategyBuilderDefinitions,
  definitionById: UI_API_ROUTES.WorkstationStrategyBuilderDefinitionById,
  runBacktest: UI_API_ROUTES.WorkstationStrategyBuilderRunBacktest,
  sweep: UI_API_ROUTES.WorkstationStrategyBuilderSweep,
  walkForward: UI_API_ROUTES.WorkstationStrategyBuilderWalkForward,
  costSensitivity: UI_API_ROUTES.WorkstationStrategyBuilderCostSensitivity,
  periods: UI_API_ROUTES.WorkstationStrategyBuilderPeriods,
  combination: UI_API_ROUTES.WorkstationStrategyBuilderCombination,
  scanUniverse: UI_API_ROUTES.WorkstationStrategyBuilderScanUniverse,
  scanSignals: UI_API_ROUTES.WorkstationStrategyBuilderScanSignals,
  scanPairs: UI_API_ROUTES.WorkstationStrategyBuilderScanPairs,
  scanSymbols: UI_API_ROUTES.WorkstationStrategyBuilderScanSymbols,
  savedScans: UI_API_ROUTES.WorkstationStrategyBuilderSavedScans,
  savedScanById: UI_API_ROUTES.WorkstationStrategyBuilderSavedScanById,
  savedScanRun: UI_API_ROUTES.WorkstationStrategyBuilderSavedScanRun,
  dividends: UI_API_ROUTES.WorkstationStrategyBuilderDividends,
  dividendsBySymbol: UI_API_ROUTES.WorkstationStrategyBuilderDividendsBySymbol
} as const;

/** One saved strategy definition; `revision` names the revision a delete applies to. */
export function strategyBuilderDefinitionEndpoint(definitionId: string, revision?: string): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.definitionById.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
  return `${path}${queryString({ revision })}`;
}

/** The imported dividend history of one symbol. */
export function strategyBuilderDividendsEndpoint(symbol: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.dividendsBySymbol.replace("{symbol}", pathSegment(symbol, "symbol"));
}

/** Symbols with stored daily bars between two days (yyyy-MM-dd), for a scan's universe. */
export function strategyBuilderScanSymbolsEndpoint(from: string, to: string): string {
  return `${STRATEGY_BUILDER_API_ENDPOINTS.scanSymbols}${queryString({ from, to })}`;
}

/** One saved scan. */
export function strategyBuilderSavedScanEndpoint(scanId: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.savedScanById.replace("{scanId}", pathSegment(scanId, "scanId"));
}

/** Runs a saved scan as of a day (yyyy-MM-dd); today on the server when omitted. */
export function strategyBuilderSavedScanRunEndpoint(scanId: string, asOf?: string): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.savedScanRun.replace("{scanId}", pathSegment(scanId, "scanId"));
  return `${path}${queryString({ asOf })}`;
}
