import type { AccountingWorkspaceResponse } from "../types";
import { RECONCILIATION_API_ENDPOINTS, WORKSTATION_API_ENDPOINTS } from "../lib/workstation-endpoints";
import { UI_API_ROUTES } from "../lib/ui-api-routes.generated";
import { accountingPayload, type AccountingScenarioPayload } from "./accounting-payload";
import { createAccountingSupportRoutes } from "./accounting-support";
import { eurManualJournalWorkbench } from "./accounting-journal-workbench";
import type { ApiScenario, ScenarioResponse, ScenarioProblem, ScenarioRoute } from "./types";

export { accountingPayload } from "./accounting-payload";

const emptyAccountingPayload: AccountingScenarioPayload = {
  ...accountingPayload,
  metrics: [],
  reconciliationQueue: [],
  breakQueue: [],
  closePlans: [],
  cashFlow: {
    totalCash: 0,
    totalLedgerCash: 0,
    netVariance: 0,
    totalFinancing: 0,
    runsWithCashSignals: 0,
    runsWithCashVariance: 0,
    tone: "default",
    summary: "No cash-flow signals are available for this accounting scope."
  }
};

const scenarioOperator = {
  username: "scenario-operator",
  role: "Admin",
  roleProfileName: null,
  companyId: null,
  passwordResetRequired: false,
  permissions: "None",
  permissionNames: []
};

/**
 * The populated accounting payload rebooked in EUR, so screenshots and scenario tests show a
 * non-USD book. Any screen that still assumes "$" shows up here as a visible defect.
 */
function rebookPayload<T>(value: T, currency: string): T {
  if (Array.isArray(value)) return value.map((item) => rebookPayload(item, currency)) as T;
  if (value && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [
      key,
      (/currency$/i.test(key) || key === "unit") && item === "USD" ? currency : rebookPayload(item, currency)
    ])) as T;
  }
  return value;
}

export const eurAccountingPayload: AccountingScenarioPayload = rebookPayload(accountingPayload, "EUR");

function accountingScenario(
  state: string,
  response: ScenarioResponse<AccountingWorkspaceResponse | ScenarioProblem>,
  waitForTexts: string[],
  extraRoutes: ScenarioRoute[] = []
): ApiScenario {
  return {
    id: `accounting.${state}`,
    previewPath: "/accounting/reconciliation",
    responses: [
      // The shell and Accounting read the signed-in operator for per-operator state. It is
      // signed in for every scenario: these states describe accounting data, not authentication.
      { method: "GET", path: UI_API_ROUTES.AuthApiMe, response: { status: 200, body: scenarioOperator } },
      { method: "GET", path: WORKSTATION_API_ENDPOINTS.accounting, response },
      // Accounting reads this queue independently. Keep the state consistent
      // when that read replaces the workspace's embedded queue.
      { method: "GET", path: RECONCILIATION_API_ENDPOINTS.breakQueue, response: {
        ...response,
        body: "breakQueue" in response.body ? response.body.breakQueue : response.body
      } },
      ...createAccountingSupportRoutes(response, { empty: state === "empty" }),
      ...extraRoutes
    ],
    waitForTexts
  };
}

// Readiness follows the asynchronously loaded queue and selected inspector. Other
// run names live in closed disclosures or select options and are not visible evidence.
const selectedBreak = accountingPayload.breakQueue[0];
const populatedTexts = ["Reconciliation run", "Reconciliation break queue", selectedBreak.strategyName, selectedBreak.reason];

export const accountingScenarios = {
  "accounting.normal": accountingScenario("normal", { status: 200, body: accountingPayload }, populatedTexts),
  "accounting.empty": accountingScenario("empty", { status: 200, body: emptyAccountingPayload }, [
    "No reconciliation breaks in the current queue."
  ]),
  "accounting.non-usd": accountingScenario("non-usd", { status: 200, body: eurAccountingPayload }, populatedTexts, [
    // A EUR manual journal draft and book, so Journal Entries renders a non-USD book too.
    { method: "GET", path: WORKSTATION_API_ENDPOINTS.manualJournalEntryWorkbench, response: { status: 200, body: eurManualJournalWorkbench } },
    { method: "GET", path: `${WORKSTATION_API_ENDPOINTS.manualJournalEntryWorkbench}?fundProfileId=${eurManualJournalWorkbench.fundProfileId}`,
      response: { status: 200, body: eurManualJournalWorkbench } }
  ]),
  "accounting.delayed": accountingScenario("delayed", { status: 200, body: accountingPayload, delayMs: 1500 }, populatedTexts),
  "accounting.forbidden": accountingScenario("forbidden", {
    status: 403,
    body: { status: 403, title: "Forbidden", detail: "Accounting scenario access is forbidden." }
  }, ["Some workspace data is unavailable"]),
  "accounting.failed": accountingScenario("failed", {
    status: 500,
    body: { status: 500, title: "Accounting unavailable", detail: "Accounting scenario service failed." }
  }, ["Some workspace data is unavailable"])
} satisfies Record<string, ApiScenario>;
