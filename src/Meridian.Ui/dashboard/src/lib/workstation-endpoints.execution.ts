// Execution route constants, split out of workstation-endpoints.ts to keep it under the
// 2,000-line ratchet. Re-exported from there.
import { UI_API_ROUTES } from "./ui-api-routes.generated";

export const EXECUTION_API_ENDPOINTS = {
  ordersSubmit: UI_API_ROUTES.ExecutionOrderSubmit,
  ordersCancelAll: UI_API_ROUTES.ExecutionOrdersCancelAll,
  positionsActionClose: UI_API_ROUTES.ExecutionPositionActionClose,
  sessions: UI_API_ROUTES.ExecutionSessions,
  sessionsCreate: UI_API_ROUTES.ExecutionSessionCreate,
  audit: UI_API_ROUTES.ExecutionAudit,
  cancelIncidents: "/api/execution/cancel-incidents",
  controls: UI_API_ROUTES.ExecutionControls,
  circuitBreaker: UI_API_ROUTES.ExecutionControlsCircuitBreaker,
  defaultPositionLimit: UI_API_ROUTES.ExecutionControlsDefaultPositionLimit,
  symbolPositionLimits: "/api/execution/controls/position-limits",
  manualOverrides: UI_API_ROUTES.ExecutionControlsManualOverrides,
  health: "/api/execution/health",
  account: "/api/execution/account",
  positionsBlotter: "/api/execution/positions/blotter",
  positionsActionUpsize: "/api/execution/positions/actions/upsize"
} as const;
