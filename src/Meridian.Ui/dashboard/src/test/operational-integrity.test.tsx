import { act, fireEvent, renderHook, screen, within } from "@testing-library/react";
import { beforeAll, describe, expect, it, vi } from "vitest";
import { buildWorkflowContinuityViewModel } from "@/app-shell.workflow-continuity-view-model";
import * as api from "@/lib/api";
import { resolveDevFixture } from "@/lib/dev-fixtures";
import { workspaceForPath } from "@/lib/workspace";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import {
  PROVIDER_API_ENDPOINTS, QUALITY_API_ENDPOINTS, SECURITY_MASTER_API_ENDPOINTS,
  SYMBOL_API_ENDPOINTS, WORKSTATION_API_ENDPOINTS
} from "@/lib/workstation-endpoints";
import { accountingPayload } from "@/scenarios/accounting-payload";
import { DataScreen } from "@/screens/data-screen";
import { useCellActions } from "@/screens/data-screen.cell-actions";
import { buildBackfillResultCardState, buildBackfillTriggerState, buildProviderSection } from "@/screens/data-screen.view-model";
import { ReportRunParametersScreen } from "@/screens/report-run-parameters-screen";
import { buildPortfolioLedgerContinuityStatus } from "@/screens/portfolio-screen.workflow-continuity";
import { buildPortfolioLinkedContextItem } from "@/screens/portfolio-screen.linked-context";
import { integrityPortfolio, pendingRemediation } from "@/test/financial-integrity-fixtures";
import { requirePresent } from "@/test/fixtures";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { installScenario } from "@/test/scenarios";
import type { DataWorkspaceResponse, ProviderConnectionRow, SystemOverviewResponse } from "@/types";

describe("0.09 · Accounting outage with an unrelated Trading event", () => {
  const overview = requirePresent(resolveDevFixture<SystemOverviewResponse>(WORKSTATION_API_ENDPOINTS.systemStatus), "overview");
  const shell = buildWorkflowContinuityViewModel("/", "", "", workspaceForPath("/"), {
    loading: false, error: null, workflowError: null,
    workspaceErrors: { accounting: "Ledger service unavailable" },
    payload: {
      session: null, strategy: null, trading: null, portfolio: null, data: null, accounting: null,
      reporting: null, workflowSummary: null,
      overview: { ...overview, recentEvents: [{
        id: "fill-1", type: "info", message: "Paper fill received", source: "Trading", timestamp: "2026-11-30T21:00:00Z"
      }] }
    }
  });

  it("keeps the Accounting issue and the global event visible", () => {
    expect(shell.decisionBrief.reason).toBe("Ledger service unavailable");
    expect(shell.evidenceTimelineItems[0].workspaceLabel).toBe("Trading");
  });

  it("does not attribute the Trading fill to the Accounting issue", () => {
    expect(shell.decisionBrief.evidenceLabel).toBe("No evidence linked to this item");
    expect(shell.operatorFocusItems[0].proof).toBeNull();
  });
});

describe.each(["journals", "reconciliation"] as const)("0.14 · Unavailable %s during report setup", (missing) => {
  let readiness: string | null;
  let presetActions: number;
  beforeAll(async () => {
    const path = `${WORKSTATION_API_ENDPOINTS.manualJournalEntryWorkbench}?fundProfileId=default-fund`;
    const scenario = installScenario({
      id: "integrity.reporting", previewPath: "/reporting/run", waitForTexts: [],
      responses: [{ method: "GET", path, response: missing === "journals"
        ? { status: 503, body: { title: "Journal service unavailable" } }
        : { status: 200, body: {
            fundProfileId: "default-fund", loadedAtUtc: "2026-11-30T21:00:00Z",
            ledgerBooks: [], chartOfAccounts: [], drafts: [], auditTrail: []
          } }
      }]
    }, { expectedRequests: [`GET ${path}`] });
    const accounting = missing === "reconciliation" ? null : { ...accountingPayload, reconciliationQueue: [] };
    const view = renderWithRouter(<ReportRunParametersScreen data={accountingPayload} accounting={accounting} />,
      { initialEntries: ["/reporting/run"] });
    try {
      await waitForAsyncEffects();
      expect(screen.getByRole("combobox", { name: "Choose a report template to run" })).toBeInTheDocument();
      expect(screen.getByText("Run not evaluated")).toBeInTheDocument();
      const scan = screen.getByRole("region", { name: "Report run setup scan band" });
      readiness = within(scan).getByRole("status").textContent;
      const presets = screen.queryByRole("region", { name: "Saved report run views" });
      presetActions = presets ? within(presets).queryAllByRole("button", { name: "Open" }).length : 0;
    } finally {
      view.unmount();
      scenario.restore();
    }
  });

  it("withholds all-clear advice when one source is missing", () => {
    expect(readiness).toBe("Readiness information incomplete");
  });

  it("offers no Open actions without persisted configurations", () => {
    expect(presetActions).toBe(0);
  });
});

const data = requirePresent(resolveDevFixture<DataWorkspaceResponse>(WORKSTATION_API_ENDPOINTS.data), "data");
const connections = requirePresent(resolveDevFixture<ProviderConnectionRow[]>(PROVIDER_API_ENDPOINTS.connections), "connections");

describe.each(["polygon", "databento"])("0.15 · Selected provider %s", (providerId) => {
  const connection = requirePresent(connections.find(row => row.providerId === providerId), providerId);
  const section = buildProviderSection(data.providers, providerId, { providerConnections: connections });
  const settings = requirePresent(section.commandActions.find(action => action.id === "settings"), "settings");

  it("preserves the selected identity in provider details", () => {
    expect(section.selectedDetail?.providerId).toBe(providerId);
  });

  it("routes Settings to the selected connection", () => {
    expect(settings.href).toBe(connection.actionHref);
  });
});

describe("0.15 · Inspecting provider diagnostics", () => {
  let verificationCalls: number;
  beforeAll(async () => {
    // The provider selection comes from loaded workspace data. Other panels have no live services.
    const panels = [
      PROVIDER_API_ENDPOINTS.catalog, PROVIDER_API_ENDPOINTS.rateLimits, PROVIDER_API_ENDPOINTS.health,
      SYMBOL_API_ENDPOINTS.registry, QUALITY_API_ENDPOINTS.dashboard,
      SECURITY_MASTER_API_ENDPOINTS.corporateActionInbox, SECURITY_MASTER_API_ENDPOINTS.qualityReportLatest,
      "/api/config/changes", "/api/providers/activation", UI_API_ROUTES.ConfigAlpacaFeed,
      UI_API_ROUTES.FinancialSyncConnections, UI_API_ROUTES.ResilienceCircuitBreakers,
      UI_API_ROUTES.WorkstationTableViews.replace("{tableId}", "data-provider-health"), UI_API_ROUTES.AuthApiMe
    ];
    const scenario = installScenario({
      id: "integrity.diagnostics", previewPath: "/data/providers", waitForTexts: [],
      responses: panels.map(path => ({ method: "GET", path, response: { status: 503, body: { title: "Unavailable" } } }))
    });
    const verify = vi.spyOn(api, "verifyProviderConnection").mockRejectedValue(new Error("Unexpected credential check"));
    const view = renderWithRouter(<DataScreen data={data} providerConnections={connections} />,
      { initialEntries: ["/data/providers"] });
    try {
      fireEvent.click(screen.getByRole("button", { name: /View diagnostics for/i }));
      await waitForAsyncEffects();
      const bankActivity = within(screen.getByRole("region", { name: "Bank activity sync" }));
      expect(await bankActivity.findByRole("alert")).toHaveTextContent("Bank activity is unavailable");
      expect(screen.getByRole("tab", { name: "Diagnostics" })).toHaveAttribute("aria-selected", "true");
      verificationCalls = verify.mock.calls.length;
    } finally {
      verify.mockRestore();
      view.unmount();
      scenario.restore();
    }
  });

  it("does not submit a credential verification", () => {
    expect(verificationCalls).toBe(0);
  });
});

describe("0.15 · Accepted gap repair", () => {
  const notices: string[] = [];
  beforeAll(async () => {
    const notify = (title: unknown) => {
      notices.push(String(title));
      return "toast-id";
    };
    const toast = { success: notify, show: vi.fn(), dismiss: vi.fn(), warning: notify, info: notify, danger: notify };
    const remediateQualityGap = vi.fn().mockResolvedValue({ ...pendingRemediation, httpStatus: 202 });
    const hook = renderHook(() => useCellActions({ toast, api: { remediateQualityGap } }));
    await act(async () => hook.result.current.run({
      ...pendingRemediation, kind: "quality-gap", eventType: "Trade", dashboardVersion: "rev-1",
      canBackfill: true, disabledReason: null
    }, "backfill"));
    hook.unmount();
    expect(remediateQualityGap).toHaveBeenCalledWith("AAPL", { gapId: "gap-AAPL", dashboardVersion: "rev-1" });
    expect(notices).toHaveLength(1);
  });

  it("does not announce a completed backfill on acceptance", () => {
    expect(notices[0]).toMatch(/accepted.*pending/i);
    expect(notices[0]).not.toMatch(/completed|resolved/i);
  });
});

describe("0.15 · Failed backfill in a successful HTTP response", () => {
  const form = { provider: "polygon", symbols: "AAPL", from: "2026-11-29", to: "2026-11-30" };
  const result = {
    ...form, symbols: ["AAPL"], success: false, barsWritten: 0, error: "Data unavailable",
    startedUtc: "2026-11-30T21:00:00Z", completedUtc: "2026-11-30T21:00:01Z"
  };
  const state = buildBackfillTriggerState({
    form, result, configuredProviders: data.providers, phase: "idle", busy: false, preview: null, error: null
  });

  it("identifies the failed result on the visible card", () => {
    expect(buildBackfillResultCardState(result, "result").statusLabel).toBe("Failed");
  });

  it("announces the same business failure to screen readers", () => {
    expect(state.statusAnnouncement).toMatch(/failed|unsuccessful/i);
  });
});

it("withholds the ready state across linked workspaces when risk cannot be evaluated", () => {
  const portfolio = integrityPortfolio();
  portfolio.risk = { ...portfolio.risk, state: "Unavailable", summary: "Account risk cannot be evaluated." };
  expect(buildPortfolioLedgerContinuityStatus(portfolio)).toEqual({ label: "Unavailable", tone: "review" });
  expect(buildPortfolioLinkedContextItem(portfolio, "AAPL")).toMatchObject({
    statusLabel: "Risk unavailable", detail: portfolio.risk.summary, tone: "review"
  });
});
