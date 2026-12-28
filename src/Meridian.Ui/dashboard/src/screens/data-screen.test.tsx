import { ActivityLogProvider, useActivityLog } from "@/lib/activity-log/store";
import { ToastProvider } from "@/components/ui/toast";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { vi } from "vitest";
import * as api from "@/lib/api";
import * as authApi from "@/lib/api/auth.api";
import * as ownershipApi from "@/lib/api/provider-ownership.api";
import * as templateApi from "@/lib/api/provider-connection-templates.api";
import * as dataOpsApi from "@/lib/api/data-operations-assurance.api";
import * as plaidLink from "@/lib/plaid-link";
import * as tableApi from "@/lib/table-workbench";
import { CrossScreenCountsProvider } from "@/lib/cross-screen-counts-context";
import { DataScreen } from "@/screens/data-screen";
import {
  DATA_BACKFILL_DETAIL_PANEL_ID,
  DATA_EXPORT_DETAIL_PANEL_ID,
  DATA_PROVIDER_DETAIL_PANEL_ID
} from "@/screens/data-screen.view-model";
import { renderWithRouter } from "@/test/render";
import type {
  BackfillProgressResponse,
  BackfillPreviewResult,
  BackfillTriggerResult,
  DataWorkspaceResponse,
  ProviderConnectionRow,
  ProviderCredentialVerificationResult,
  ProviderReadinessSummary,
  ProviderRoutingConnection,
  ProviderSetupResult,
  SessionInfo
} from "@/types";

const data: DataWorkspaceResponse = {
  metrics: [
    { id: "providers", label: "Providers Healthy", value: "4", delta: "0", tone: "success" },
    { id: "backfills", label: "Backfills Running", value: "2", delta: "+1", tone: "default" },
    { id: "review", label: "Needs Review", value: "1", delta: "+1", tone: "warning" }
  ],
  providers: [
    {
      providerId: "polygon",
      displayName: "Polygon.io",
      provider: "Polygon",
      status: "Healthy",
      capability: "Streaming equities",
      latency: "18ms p50",
      note: "Realtime subscriptions are stable.",
      trustScore: "98%",
      signalSource: "Provider heartbeat",
      reasonCode: "TRUST_OK",
      recommendedAction: "Keep provider active.",
      gateImpact: "No gate impact"
    }
  ],
  backfills: [
    {
      jobId: "BF-1042",
      scope: "US equities / 30d",
      provider: "Databento",
      status: "Running",
      progress: "62%",
      updatedAt: "2m ago"
    },
    {
      jobId: "BF-1044",
      scope: "Options chains / 7d",
      provider: "Databento",
      status: "Review",
      progress: "95%",
      updatedAt: "5m ago"
    }
  ],
  exports: [
    {
      exportId: "EX-2201",
      profile: "python-pandas",
      target: "strategy pack",
      status: "Ready",
      rows: "124k",
      updatedAt: "4m ago"
    }
  ]
};

const polygonConnection: ProviderConnectionRow = {
  providerId: "polygon",
  displayName: "Polygon.io",
  capability: "Data",
  credentialState: "Verified",
  credentialSource: "LocalEncryptedStore",
  verificationState: "Verified",
  health: "Healthy",
  fallbackActive: false,
  lastVerifiedAt: "2026-05-20T18:20:00Z",
  lastSuccessfulAt: "2026-05-20T18:25:00Z",
  lastFailureAt: null,
  lastError: null,
  maskedKeyPreview: "pk_live_****7F3A",
  environment: "paper",
  externalAccountId: null,
  affectedWorkflows: ["Strategy", "Backfill"],
  recommendedAction: "Keep provider active.",
  actionHref: "/settings#provider-polygon"
};

const polygonOwnedConnection: ProviderRoutingConnection = {
  providerFamilyId: "polygon", connectionId: "Polygon-Paper-1", tenantId: "tenant-01",
  externalAccountId: "acct-provider-01", credentialEnvironment: "paper", displayName: "Polygon paper 1",
  enabled: true, connectionMode: "ReadOnly", connectionType: "Data", institutionId: null,
  scope: null, tags: [], description: null, credentialReference: null, productionReady: false
};

const successfulVerification: ProviderCredentialVerificationResult = {
  providerId: "polygon",
  success: true,
  verificationState: "Verified",
  health: "Healthy",
  lastVerifiedAt: "2026-05-20T18:30:00Z",
  lastError: null,
  externalAccountId: "acct-provider-01",
  warnings: []
};

const providerReadiness: ProviderReadinessSummary = {
  asOf: "2026-06-02T16:50:00Z",
  status: "Blocked",
  totalProviders: 2,
  readyProviders: 1,
  reviewProviders: 0,
  degradedProviders: 0,
  blockedProviders: 1,
  summary: "1 provider blocks dependent workflows.",
  recommendedAction: "Repair Plaid credentials before routing accounting evidence workflows.",
  providers: [
    {
      providerId: "plaid",
      displayName: "Plaid",
      capability: "Data",
      status: "Blocked",
      credentialState: "Missing",
      credentialSource: "None",
      verificationState: "NotVerified",
      connectionHealth: "Warning",
      isEnabled: true,
      isConnected: false,
      fallbackActive: false,
      degradationScore: null,
      lastVerifiedAt: null,
      lastSuccessfulAt: null,
      lastFailureAt: null,
      lastError: "Sandbox client credentials have not been configured.",
      maskedKeyPreview: null,
      environment: "sandbox",
      externalAccountId: null,
      affectedWorkflows: ["Accounting evidence", "Brokerage sync"],
      recommendedAction: "Connect Plaid sandbox credentials before bank-account evidence can be retained.",
      actionHref: "/data/providers",
      evidence: [
        {
          kind: "Credential",
          label: "Credential",
          status: "Blocked",
          detail: "Required Plaid client fields are missing."
        }
      ],
      recoveryActions: [
        {
          actionId: "provider.plaid.open-setup",
          label: "Open setup",
          target: "/data/providers",
          requiresMutation: false
        }
      ],
      credentialFields: [
        {
          name: "ClientId",
          label: "Client ID",
          required: true,
          inputKind: "Password",
          placeholder: "PLAID_CLIENT_ID",
          helpText: "Used server-side to create Plaid link tokens and retain bank evidence."
        },
        {
          name: "Secret",
          label: "Secret",
          required: true,
          inputKind: "Password",
          placeholder: "PLAID_SECRET",
          helpText: "Used server-side to create Plaid link tokens and retain bank evidence."
        }
      ],
      environmentOptions: [
        { value: "sandbox", label: "Sandbox", isDefault: true },
        { value: "development", label: "Development", isDefault: false },
        { value: "production", label: "Production", isDefault: false }
      ]
    },
    {
      providerId: "polygon",
      displayName: "Polygon.io",
      capability: "Data",
      status: "Ready",
      credentialState: "Verified",
      credentialSource: "LocalEncryptedStore",
      verificationState: "Verified",
      connectionHealth: "Healthy",
      isEnabled: true,
      isConnected: true,
      fallbackActive: false,
      degradationScore: 0.08,
      lastVerifiedAt: "2026-06-02T16:40:00Z",
      lastSuccessfulAt: "2026-06-02T16:45:00Z",
      lastFailureAt: null,
      lastError: null,
      maskedKeyPreview: "pk_live_****7F3A",
      environment: "paper",
      externalAccountId: null,
      affectedWorkflows: ["Import", "Validate", "Backfill"],
      recommendedAction: "No provider readiness action required.",
      actionHref: "/settings#provider-polygon",
      evidence: [],
      recoveryActions: [
        {
          actionId: "provider.polygon.verify",
          label: "Verify credentials",
          target: "/api/providers/polygon/verify",
          requiresMutation: true
        }
      ],
      credentialFields: [
        {
          name: "ApiKey",
          label: "API key",
          required: true,
          inputKind: "Password",
          placeholder: "POLYGON_API_KEY",
          helpText: "Stored in Meridian's encrypted local provider store and masked after save."
        }
      ],
      environmentOptions: []
    }
  ]
};

describe("DataScreen", () => {
  it("renders an accessible route-aware loading panel when bootstrap data is unavailable", () => {
    renderWithRouter(<DataScreen data={null} />, { initialEntries: ["/data/backfills"] });

    const loading = screen.getByRole("status", { name: "Data backfill loading state" });
    expect(loading).toHaveAttribute("aria-busy", "true");
    expect(screen.getByText("Loading backfill queue")).toBeInTheDocument();
    expect(screen.getByText("Workspace data pending")).toBeInTheDocument();
    expect(screen.getByText("Backfills")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /open alpaca paper provider setup/i }))
      .toHaveAttribute("href", "/settings#alpaca-provider-setup");
    expect(screen.getByRole("link", { name: /open live quotes while data workspace loads/i })).toHaveAttribute("href", "/data/quotes");
  });

  it("renders provider setup and status on the provider route", () => {
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });

    expect(screen.queryByText("Upload data template")).not.toBeInTheDocument();
    expect(screen.queryByRole("combobox", { name: "Data upload template" })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Provider route focus" })).toBeInTheDocument();
    expect(screen.getAllByText("Provider health").length).toBeGreaterThan(0);
    const providerScanBand = screen.getByLabelText("Provider management scan band");
    expect(providerScanBand).toHaveTextContent("Connection Health");
    expect(within(providerScanBand).getByText("Keep provider active. No gate impact."))
      .toHaveClass("break-words");
    expect(within(providerScanBand).getByText("Keep provider active. No gate impact."))
      .not.toHaveClass("line-clamp-1");
    expect(within(providerScanBand).getByText("Keep provider active."))
      .toHaveClass("break-words");
    expect(within(providerScanBand).getByText("Keep provider active."))
      .not.toHaveClass("truncate");
    expect(screen.getByRole("treegrid", { name: "Provider health" })).toBeInTheDocument();
    const providerRow = screen.getByRole("row", { name: "Inspect provider Polygon.io" });
    expect(providerRow).toHaveAttribute("aria-selected", "true");
    expect(providerRow).toHaveAttribute("aria-expanded", "true");
    expect(providerRow).toHaveAttribute("aria-controls", DATA_PROVIDER_DETAIL_PANEL_ID);
    expect(providerRow).toHaveClass("bg-success/5");
    const providerDetail = screen.getByRole("region", { name: /provider detail for Polygon\.io/i });
    expect(providerDetail).toBeInTheDocument();
    expect(within(providerDetail).getByText("Trust score")).toBeInTheDocument();
    expect(within(providerDetail).getByText("98%")).toBeInTheDocument();
    expect(within(providerDetail).getByText("Keep provider active.")).toBeInTheDocument();
    expect(within(providerDetail).getByText("Reason: Trust OK")).toBeInTheDocument();
    expect(within(providerDetail).getByText("Gate: No gate impact")).toBeInTheDocument();
    const systemDetails = within(providerDetail).getByText("System details").closest("details");
    expect(systemDetails).not.toHaveAttribute("open");
    expect(within(systemDetails as HTMLDetailsElement).getByText("TRUST_OK")).toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Backfill queue" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Recent exports" })).not.toBeInTheDocument();
  });

  it("renders backfill and export workstreams on their own routes", () => {
    const backfills = renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    const runningBackfill = screen.getByRole("row", { name: "Inspect backfill BF-1042" });
    expect(runningBackfill).toHaveAttribute("aria-controls", DATA_BACKFILL_DETAIL_PANEL_ID);
    expect(runningBackfill).toHaveClass("bg-paper/5");
    const backfillDetail = screen.getByRole("region", { name: /backfill detail for BF-1042/i });
    expect(backfillDetail).toHaveAttribute("id", DATA_BACKFILL_DETAIL_PANEL_ID);
    expect(within(backfillDetail).getByText("US equities / 30d")).toBeInTheDocument();
    expect(within(backfillDetail).getByText(/Replay is currently advancing/i)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Backfill route focus" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Provider health" })).not.toBeInTheDocument();

    backfills.unmount();
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/exports"] });

    const exportTable = screen.getByRole("treegrid", { name: "Recent exports" });
    expect(exportTable).toBeInTheDocument();
    const exportRow = screen.getByRole("row", { name: "Inspect export EX-2201" });
    expect(exportRow).toHaveAttribute("aria-selected", "true");
    expect(exportRow).toHaveAttribute("aria-expanded", "true");
    expect(exportRow).toHaveAttribute("aria-controls", DATA_EXPORT_DETAIL_PANEL_ID);
    expect(exportRow).toHaveClass("bg-success/5");
    const exportDetail = screen.getByRole("region", { name: /export detail for EX-2201/i });
    expect(exportDetail).toHaveAttribute("id", DATA_EXPORT_DETAIL_PANEL_ID);
    expect(within(exportDetail).getByText("python-pandas")).toBeInTheDocument();
    expect(within(exportDetail).getByText("strategy pack")).toBeInTheDocument();
    expect(within(exportDetail).queryByText("research pack")).not.toBeInTheDocument();
    expect(within(exportDetail).getByText("Next action")).toBeInTheDocument();
    expect(within(exportDetail).getByRole("link", { name: "Open Reporting exports for EX-2201" }))
      .toHaveAttribute("href", "/reporting/exports?exportId=EX-2201");
    expect(within(exportDetail).getByText("Attach export to the report pack or hand off the package.")).toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Provider health" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Backfill queue" })).not.toBeInTheDocument();
  });

  it("renders ingestion operations and storage assurance workstreams on their own routes", async () => {
    vi.spyOn(dataOpsApi, "getIngestionOperations").mockResolvedValue({
      generatedAt: "2026-07-14T18:00:00Z",
      summary: { total: 1, queued: 0, running: 1, paused: 0, failed: 0, completed: 0, cancelled: 0, resumable: 1 },
      providers: ["databento"],
      jobs: [{
        jobId: "ING-4102",
        workloadType: "Historical backfill",
        state: "Running",
        provider: "databento",
        symbols: ["AAPL"],
        createdAt: "2026-07-14T16:40:00Z",
        startedAt: "2026-07-14T16:41:00Z",
        completedAt: null,
        progressPercent: 62.5,
        isResumable: true,
        attemptCount: 1,
        maxRetries: 3,
        nextRetryAt: null,
        errorMessage: null,
        evidenceRoute: "/data/evidence?subjectId=ING-4102",
        actions: [{ action: "pause", label: "Pause", enabled: true, disabledReason: null }]
      }]
    });
    vi.spyOn(dataOpsApi, "getStorageAssurance").mockResolvedValue({
      generatedAt: "2026-07-14T18:00:00Z",
      health: { status: "Healthy", rootLabel: "meridian-data", totalBytes: 2048, fileCount: 2, readable: true, writable: true, orphanCount: 0, temporaryFileCount: 1, message: null },
      quality: { status: "Available", filesAnalyzed: 2, averageScore: 0.98, lowQualityFileCount: 0, recommendations: [], message: null },
      canonicalization: { enabled: true, version: 2, eventsTotal: 100, successTotal: 99, softFailTotal: 1, hardFailTotal: 0, matchRatePercent: 99, providers: [] },
      capacity: { usedBytes: 2048, availableBytes: 4096, usedPercent: 33.3, estimatedDaysRemaining: null, status: "Healthy" },
      tiers: [],
      alerts: [],
      permissions: { canView: true, canRunQualityCheck: true, canMigrate: true, canDelete: true }
    });

    const operations = renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/operations"] });

    expect(await screen.findByText("Ingestion Operations Center")).toBeInTheDocument();
    expect(await screen.findByText("ING-4102")).toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Provider health" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Backfill queue" })).not.toBeInTheDocument();

    operations.unmount();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/assurance"] });

    expect(await screen.findByText("Storage & Data Assurance")).toBeInTheDocument();
    expect(screen.getByText("Assurance signals")).toBeInTheDocument();
    expect(screen.getByText("Guarded maintenance")).toBeInTheDocument();
  });

  it("runs SQL queries with paged results and export actions", async () => {
    const user = userEvent.setup();
    const rows = Array.from({ length: 102 }, (_, index) => [`SYM${index}`, String(index)]);
    const runDataQuery = vi.spyOn(api, "runDataQuery").mockResolvedValueOnce({
      success: true,
      error: null,
      columns: ["symbol", "event_count"],
      columnTypes: ["VARCHAR", "BIGINT"],
      rows,
      rowCount: rows.length,
      truncated: false,
      elapsedMs: 18
    });

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/query"] });

    await user.click(screen.getByRole("button", { name: "Run query" }));

    expect(runDataQuery).toHaveBeenCalledWith({ sql: expect.stringContaining("FROM meridian_files") });
    expect(await screen.findByText("SYM0")).toBeInTheDocument();
    expect(screen.queryByText("SYM101")).not.toBeInTheDocument();
    expect(screen.getByText("Showing 100 of 102 returned rows on this page.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Copy CSV" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Export result preview CSV" })).toBeEnabled();

    await user.click(screen.getByRole("button", { name: "Page 2" }));

    expect(screen.getByText("SYM101")).toBeInTheDocument();
  });

  it("explains the catalog boundary and withdraws the previous preview when a file is refused", async () => {
    const user = userEvent.setup();
    const message = "Only current, catalogued market data files can be queried.";
    const run = vi.spyOn(api, "runDataQuery")
      .mockResolvedValueOnce({
        success: true, error: null, columns: ["symbol"], columnTypes: ["VARCHAR"], rows: [["SPY"]],
        rowCount: 1, truncated: false, elapsedMs: 1, executionId: "market-preview"
      })
      .mockResolvedValueOnce({
        success: false, error: message, columns: [], columnTypes: [], rows: [],
        rowCount: 0, truncated: false, elapsedMs: 1
      });
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/query"] });
    const section = screen.getByRole("region", { name: "SQL query" });
    const panel = within(section);
    expect(section).toHaveTextContent("Use a path from meridian_files in read_parquet or read_json_auto.");
    await user.click(panel.getByRole("button", { name: "Run query" }));
    expect(await panel.findByRole("table", { name: "Query results" })).toHaveTextContent("SPY");
    await user.click(panel.getByRole("button", { name: "Run query" }));
    expect(await panel.findByText(message)).toBeInTheDocument();
    expect(panel.queryByRole("table", { name: "Query results" })).not.toBeInTheDocument();
    expect(panel.getByRole("button", { name: "Copy CSV" })).toBeDisabled();
    expect(panel.getByRole("button", { name: "Export result preview CSV" })).toBeDisabled();
    run.mockRestore();
  });

  it("exports the exact retained SQL execution after editor text changes", async () => {
    const user = userEvent.setup();
    const run = vi.spyOn(api, "runDataQuery").mockResolvedValueOnce({
      success: true, error: null, columns: ["symbol"], columnTypes: ["VARCHAR"], rows: [["AAPL"]],
      rowCount: 1, truncated: true, elapsedMs: 2, executionId: "retained-execution-1", retainedRowCount: 500
    });
    const exported = vi.spyOn(tableApi, "exportTableQuery").mockResolvedValue(undefined);
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/query"] });
    await user.click(screen.getByRole("button", { name: "Run query" }));
    await screen.findByRole("table", { name: "Query results" });
    fireEvent.change(screen.getByRole("textbox", { name: "SQL statement" }), { target: { value: "SELECT 'edited statement'" } });
    const controls = screen.getByRole("group", { name: "Query results table controls" });
    await user.type(within(controls).getByRole("searchbox"), "AAPL");
    await user.click(within(controls).getByRole("button", { name: "Export CSV" }));
    expect(exported).toHaveBeenCalledWith("data-query-results", ["0:symbol"], "AAPL", undefined, undefined,
      expect.any(AbortSignal), { executionId: "retained-execution-1" });
    expect(run).toHaveBeenCalledTimes(1);
    exported.mockRestore();
  });

  it("loads a synthetic decimal recipe for review without executing it", async () => {
    const user = userEvent.setup();
    const lookup = vi.spyOn(api, "runDataQuery").mockResolvedValueOnce({
      success: true, error: null, columns: ["recipe", "policy", "example_sql"],
      columnTypes: ["VARCHAR", "VARCHAR", "VARCHAR"],
      rows: [["vwap", "Volume-weighted price", "SELECT 100.005 AS vwap"]],
      rowCount: 1, truncated: false, elapsedMs: 1
    });
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/query"] });
    await user.click(screen.getByText("Query library"));
    await user.click(screen.getByRole("button", { name: "Browse decimal recipes" }));
    await user.selectOptions(await screen.findByRole("combobox", { name: "Decimal recipe" }), "vwap");
    expect(screen.getByRole("textbox", { name: "SQL statement" })).toHaveValue("SELECT 100.005 AS vwap");
    expect(lookup).toHaveBeenCalledWith({ sql: expect.stringContaining("FROM meridian_recipes") });
    expect(lookup).toHaveBeenCalledTimes(1);
    lookup.mockRestore();
  });

  it("keeps the SQL query library secondary until requested", async () => {
    const user = userEvent.setup();
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/query"] });

    const disclosure = screen.getByText("Query library").closest("details");
    expect(disclosure).not.toHaveAttribute("open");

    await user.click(screen.getByText("Query library"));

    expect(disclosure).toHaveAttribute("open");
    expect(screen.getByRole("textbox", { name: "Saved SQL query name" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Recent SQL query history" })).toBeInTheDocument();
  });

  it("has no basic accessibility violations on the provider-management route", async () => {
    const { container } = renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });

    expect(screen.getByRole("treegrid", { name: "Provider health" })).toBeInTheDocument();
    const results = await axe(container);
    expect(results.violations.map((violation) => ({
      id: violation.id,
      targets: violation.nodes.map((node) => node.target),
      summaries: violation.nodes.map((node) => node.failureSummary)
    }))).toEqual([]);
  });

  it("previews a data upload file through the shared upload endpoint", async () => {
    const user = userEvent.setup();
    const previewDataUpload = vi.spyOn(api, "previewDataUpload").mockResolvedValueOnce({
      uploadId: "UP-1",
      templateId: "trade-data",
      templateLabel: "Trade data",
      fileName: "trades.csv",
      fileSizeBytes: 96,
      contentType: "text/csv",
      uploadedBy: "ops-user",
      uploadedAtUtc: "2026-06-08T12:00:00Z",
      retainedPath: "workstation/data-uploads/UP-1/trades.csv",
      parsedRowCount: 1,
      previewRowCount: 1,
      headers: ["trade_id", "trade_date", "account_code", "symbol"],
      previewRows: [{ trade_id: "TRD-1", trade_date: "2026-06-01", account_code: "FUND-A", symbol: "AAPL" }],
      issues: [],
      status: "ReadyForReview",
      nextAction: "Review the preview rows, then route this retained source file into validation and reconciliation."
    });
    const file = new File([
      "trade_id,trade_date,account_code,symbol\nTRD-1,2026-06-01,FUND-A,AAPL\n"
    ], "trades.csv", { type: "text/csv" });

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/import"] });

    expect(screen.getByRole("region", { name: "Data import route focus" })).toBeInTheDocument();
    expect(screen.getByText("Upload data template")).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Data upload template" })).toHaveValue("trade-data");
    expect(screen.getByRole("link", { name: "Download Trade data CSV template" }))
      .toHaveAttribute("download", "meridian-trade-data-template.csv");

    await user.upload(screen.getByLabelText("Upload Trade data CSV file for preview"), file);

    await waitFor(() => expect(previewDataUpload).toHaveBeenCalledWith(
      { templateId: "trade-data", file },
      expect.objectContaining({ signal: expect.any(AbortSignal) })
    ));
    expect(await screen.findByText(/1 rows parsed from trades\.csv/i)).toBeInTheDocument();
    expect(screen.getByText("workstation/data-uploads/UP-1/trades.csv")).toBeInTheDocument();
    expect(screen.getByText("SFTP file drop")).toBeInTheDocument();
    expect(screen.getByText(/pinned host-key fingerprint/i)).toBeInTheDocument();
    expect(screen.getByText("4 of 7 required mapping fields matched in trades.csv.")).toBeInTheDocument();
    expect(screen.getAllByText("AAPL").length).toBeGreaterThanOrEqual(1);
    expect(screen.getByRole("button", { name: "Export preview CSV" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Export preview CSV" })).toHaveAttribute("title", expect.stringContaining("not the full uploaded file"));

    previewDataUpload.mockRestore();
  });

  it("counts the providers somebody set up, as the shared count does", async () => {
    const untouched = { ...data.providers[0], providerId: "xero", displayName: "Xero", provider: "Xero", status: "Warning" as const, setupNotStarted: true };
    const missing: ProviderConnectionRow = { ...polygonConnection, providerId: "xero", displayName: "Xero", credentialState: "Missing",
      verificationState: "NotVerified", health: "Warning", lastVerifiedAt: null, lastSuccessfulAt: null };
    const counts = (total: number) => ({ asOf: "2026-05-20T18:30:00Z", openOrders: null, openBreaks: null,
      providers: { healthy: 1, total, definition: "" } });
    const page = (total: number, connections: ProviderConnectionRow[]) => (
      <CrossScreenCountsProvider counts={counts(total)}>
        <DataScreen data={{ ...data, providers: [data.providers[0], untouched] }} providerConnections={connections} />
      </CrossScreenCountsProvider>
    );

    const first = renderWithRouter(page(1, [missing]), { initialEntries: ["/data"] });
    expect(await screen.findByRole("article", { name: "Polygon.io health" })).toBeInTheDocument();
    expect(screen.queryByRole("article", { name: "Xero health" })).not.toBeInTheDocument();
    expect(screen.queryByText(/Providers healthy counts every provider in use/)).not.toBeInTheDocument();
    first.unmount();

    // Credentials saved after the list was read put it in use before the server count catches up.
    renderWithRouter(page(1, [{ ...missing, credentialState: "Configured" }]), { initialEntries: ["/data"] });
    expect(await screen.findByRole("article", { name: "Xero health" })).toBeInTheDocument();
    expect(screen.getByText(/Providers healthy counts every provider in use/)).toBeInTheDocument();
  });

  it("renders shared provider readiness and the next action for each provider", async () => {
    const user = userEvent.setup();
    const { container } = renderWithRouter(
      <DataScreen data={data} providerConnections={[polygonConnection]} providerReadiness={providerReadiness} />,
      { initialEntries: ["/data/providers"] }
    );

    expect(container.querySelector(".data-provider-table-detail-layout")).toHaveClass("workspace-table-stack");
    expect(screen.getByText(/1 provider blocks dependent workflows/i)).toBeInTheDocument();
    expect(screen.getByText(/Next action: Repair Plaid credentials/i)).toBeInTheDocument();
    expect(screen.getByRole("treegrid", { name: "Provider health" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Credential status" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Trust / last good" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Next Action" })).toBeInTheDocument();
    const recovery = within(screen.getByRole("region", { name: "Provider recovery" }));
    await user.click(recovery.getByRole("button", { name: /In use/ }));
    await user.click(recovery.getByRole("button", { name: /Inspect and verify/ }));
    expect(screen.getByRole("tab", { name: "Diagnostics" })).toHaveAttribute("aria-selected", "true");
    await user.click(screen.getByRole("tab", { name: "Overview" }));
    const plaidRow = screen.getByRole("row", { name: /Inspect provider Plaid/i });
    expect(plaidRow).toHaveClass("bg-danger/5");
    expect(within(plaidRow).getByText("Blocked")).toBeInTheDocument();
    expect(within(plaidRow).getByText("Open setup")).toHaveClass("whitespace-nowrap");
    // "Trust / last good" keeps the last-good fallback when no latency is reported.
    const plaidTrustCell = within(plaidRow).getByText("Trust score not reported").closest("td");
    expect(plaidTrustCell).not.toBeNull();
    expect(within(plaidTrustCell as HTMLElement).getByText("Never")).toBeInTheDocument();
    const plaidDetail = screen.getByRole("region", { name: /provider detail for Plaid/i });
    expect(plaidDetail).toHaveTextContent("Reason: Readiness blocked");
    expect(within(plaidDetail).getByRole("button", { name: "Review Plaid connections" })).toHaveAttribute("aria-expanded", "false");
    expect(within(plaidDetail).getByText("READINESS_BLOCKED").closest("details")).not.toHaveAttribute("open");
    await user.click(screen.getByRole("tab", { name: "Credentials" }));
    expect(plaidDetail).toHaveTextContent("Client ID");
    expect(plaidDetail).toHaveTextContent("Required field");
    expect(plaidDetail).toHaveTextContent("Secret");
    expect(plaidDetail).toHaveTextContent("Sandbox, Development, Production");
    await user.click(screen.getByRole("tab", { name: "Diagnostics" }));
    expect(screen.getByRole("region", { name: /provider detail for Plaid/i }))
      .toHaveTextContent("Required Plaid client fields are missing.");
    await user.click(screen.getByRole("row", { name: "Inspect provider Polygon.io" }));
    expect(screen.queryByRole("region", { name: "Saved Plaid connections" })).not.toBeInTheDocument();
  });

  it("renders explicit empty guidance when provider, backfill, and export arrays are empty", () => {
    const emptyData: DataWorkspaceResponse = {
      metrics: [],
      providers: [],
      backfills: [],
      exports: []
    };

    const providers = renderWithRouter(<DataScreen data={emptyData} />, { initialEntries: ["/data/providers"] });

    expect(screen.getByText("No providers configured")).toBeInTheDocument();
    providers.unmount();

    const backfills = renderWithRouter(<DataScreen data={emptyData} />, { initialEntries: ["/data/backfills"] });
    expect(screen.getByText("No backfills queued")).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Backfill detail empty state" })).toHaveTextContent("No backfill activity yet");
    backfills.unmount();

    renderWithRouter(<DataScreen data={emptyData} />, { initialEntries: ["/data/exports"] });
    expect(screen.getByText("No exports available")).toBeInTheDocument();
    expect(screen.getAllByRole("status").length).toBeGreaterThanOrEqual(1);
  });

  it("supports keyboard provider selection and updates the provider detail panel", async () => {
    const user = userEvent.setup();
    const providerData: DataWorkspaceResponse = {
      ...data,
      providers: [
        ...data.providers,
        {
          providerId: "databento",
          displayName: "Databento",
          provider: "Databento",
          status: "Degraded",
          capability: "Historical futures",
          latency: "2.4s p95",
          note: "Backfill pressure is elevated.",
          trustScore: "72%",
          signalSource: "Replay audit",
          reasonCode: "LATENCY_ELEVATED",
          recommendedAction: "Route fresh requests to Polygon until replay clears.",
          gateImpact: "Blocks promotion gates"
        }
      ]
    };

    renderWithRouter(<DataScreen data={providerData} />, { initialEntries: ["/data/providers"] });

    const polygonProvider = screen.getByRole("row", { name: "Inspect provider Polygon.io" });
    const databentoProvider = screen.getByRole("row", { name: "Inspect provider Databento" });

    expect(polygonProvider).toHaveAttribute("aria-selected", "true");
    expect(databentoProvider).toHaveAttribute("aria-expanded", "false");
    expect(databentoProvider).toHaveClass("bg-danger/5");

    databentoProvider.focus();
    await user.keyboard("{Enter}");

    expect(databentoProvider).toHaveAttribute("aria-selected", "true");
    expect(databentoProvider).toHaveAttribute("aria-expanded", "true");
    expect(polygonProvider).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: /provider detail for Databento/i })).toHaveTextContent("Route fresh requests");
    const databentoDetail = screen.getByRole("region", { name: /provider detail for Databento/i });
    expect(databentoDetail).toHaveTextContent("Reason: Latency elevated");
    expect(within(databentoDetail).getByText("LATENCY_ELEVATED").closest("details")).not.toHaveAttribute("open");
  });

  it("lets a read-only operator inspect diagnostics without credential verification", async () => {
    const verify = vi.spyOn(api, "verifyProviderConnection").mockResolvedValue(successfulVerification);
    try {
      renderWithRouter(<DataScreen data={data} providerConnections={[polygonConnection]}
        providerRoutingConnections={[polygonOwnedConnection]} canManageCredentials={false} />,
        { initialEntries: ["/data/providers"] });
      await userEvent.click(screen.getByRole("button", { name: /view diagnostics for polygon/i }));
      expect(screen.getByRole("tab", { name: "Diagnostics" })).toHaveAttribute("aria-selected", "true");
      expect(document.querySelectorAll(`#${DATA_PROVIDER_DETAIL_PANEL_ID}-diagnostics`)).toHaveLength(1);
      expect(screen.getByRole("button", { name: /verify credentials for .*unavailable/i })).toBeDisabled();
      expect(screen.getByText(/requires permission to manage credentials/i)).toBeVisible();
      expect(verify).not.toHaveBeenCalled();
    } finally {
      verify.mockRestore();
    }
  });

  it("requires a specific connection before Settings or verification and keeps the selected ID", async () => {
    const other = { ...polygonOwnedConnection, displayName: "Polygon paper 2", connectionId: "Desk B+2", externalAccountId: "acct-02" };
    const verify = vi.spyOn(api, "verifyProviderConnection").mockResolvedValue({ ...successfulVerification, externalAccountId: other.externalAccountId });
    try {
      renderWithRouter(<DataScreen data={data} providerConnections={[polygonConnection]}
        providerRoutingConnections={[polygonOwnedConnection, other]} canManageCredentials />,
        { initialEntries: ["/data/providers"] });
      expect(screen.getByRole("button", { name: /open settings for polygon/i })).toBeDisabled();
      await userEvent.click(screen.getByRole("button", { name: /view diagnostics for polygon/i }));
      expect(screen.getByRole("button", { name: /verify credentials for .*unavailable/i })).toBeDisabled();
      await userEvent.selectOptions(screen.getByLabelText("Configured Provider"), screen.getByRole("option", { name: /Polygon paper 2/ }));
      expect(screen.getByRole("link", { name: /Open Settings for Polygon paper 2/ })).toHaveAttribute("href",
        "/settings/providers/polygon/setup?connectionId=Desk%20B%2B2");
      expect(verify).not.toHaveBeenCalled();
      await userEvent.click(screen.getByRole("button", { name: /verify credentials/i }));
      expect(verify).toHaveBeenCalledWith("polygon", { connectionId: "Desk B+2", allowDevelopmentFallback: false });
      expect(await screen.findByText("Verification passed.")).toBeVisible();
      await userEvent.selectOptions(screen.getByLabelText("Configured Provider"), screen.getByRole("option", { name: /Polygon paper 1/ }));
      expect(screen.queryByText("Verification passed.")).not.toBeInTheDocument();
      expect(screen.queryByText(/acct-02/)).not.toBeInTheDocument();
    } finally {
      verify.mockRestore();
    }
  });

  it("identifies the owned verification target even when the provider catalog describes another account", async () => {
    const user = userEvent.setup();
    const verifyProviderConnection = vi.spyOn(api, "verifyProviderConnection").mockResolvedValueOnce(successfulVerification);
    const refreshProviderRouting = vi.fn();

    renderWithRouter(
      <DataScreen
        data={data}
        canManageCredentials
        providerConnections={[{ ...polygonConnection, environment: "live", externalAccountId: "provider-wide-acct" }]}
        providerRoutingConnections={[polygonOwnedConnection]}
        onProviderRoutingRefresh={refreshProviderRouting}
      />,
      { initialEntries: ["/data/providers"] }
    );

    expect(screen.getByRole("combobox", { name: "Configured Provider" })).toHaveValue("provider-row-polygon");

    await user.click(screen.getByRole("tab", { name: "Credentials" }));
    const credentials = screen.getByRole("tabpanel", { name: "Credentials" });
    expect(credentials).toHaveTextContent("Polygon-Paper-1");
    expect(credentials).toHaveTextContent("acct-provider-01");
    expect(credentials).toHaveTextContent("paper");
    expect(credentials).not.toHaveTextContent(/provider-wide-acct|live|7F3A|Verified/i);

    await user.click(screen.getByRole("tab", { name: "Diagnostics" }));
    const verify = screen.getByRole("button", { name: /verify credentials/i });
    expect(verify).toHaveAccessibleDescription("Connection Polygon-Paper-1 · Account acct-provider-01 · Environment paper");
    expect(screen.getByText("Provider diagnostics can include other accounts.")).toBeVisible();
    expect(verifyProviderConnection).not.toHaveBeenCalled();
    await user.click(verify);

    await waitFor(() => expect(verifyProviderConnection).toHaveBeenCalledWith("polygon", { connectionId: "Polygon-Paper-1", allowDevelopmentFallback: false }));
    await waitFor(() => expect(refreshProviderRouting).toHaveBeenCalledTimes(1));
    expect(await screen.findByText("Verification passed.")).toBeInTheDocument();
    expect(screen.getByText("External account: acct-provider-01")).toBeInTheDocument();

    verifyProviderConnection.mockRestore();
  });

  it("renders a diagnostics empty state when provider evidence has not loaded", async () => {
    const user = userEvent.setup();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });

    await user.click(screen.getByRole("tab", { name: "Diagnostics" }));

    expect(screen.getByRole("status", { name: "Polygon.io diagnostics empty state" }))
      .toHaveTextContent("Diagnostics not loaded yet");
    expect(screen.getByRole("button", { name: "Verify credentials for Polygon.io (unavailable)" })).toBeDisabled();
  });

  it("reviews the template before opening the vault and requires a test before saving", async () => {
    const user = userEvent.setup();
    const draft = {
      setupId: "synthetic-draft", providerKind: "tiingo", environment: "production",
      credentialFields: [{ name: "ApiKey", label: "API key", required: true, inputKind: "Password" as const }]
    };
    const catalogue = vi.spyOn(templateApi, "listConnectionTemplates").mockResolvedValue([
      {
        template: { name: "Historical equities", providerKind: "tiingo", environment: "production", connectionMode: "ReadOnly" }, revision: "example-revision",
        isBuiltIn: true, requiresExternalAccount: false,
        reviewRows: [{ field: "Required capabilities", value: "Historical Bars" }],
        verificationChecks: ["Check sample price adjustments."], credentialFields: draft.credentialFields
      }
    ]);
    const begin = vi.spyOn(templateApi, "beginTemplateSetup").mockResolvedValue(draft);
    const vault = vi.spyOn(templateApi, "putTemplateSetupCredentials").mockResolvedValue({} as Awaited<ReturnType<typeof templateApi.putTemplateSetupCredentials>>);
    const test = vi.spyOn(templateApi, "testTemplateSetup").mockResolvedValue({ canSave: true, detail: "The provider returned a sample." });
    const saved = vi.spyOn(templateApi, "saveTemplateSetup").mockResolvedValue({
      connectionId: "new-connection", displayName: "Historical equities", providerKind: "tiingo"
    });

    try {
      renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });
      await user.click(screen.getByRole("button", { name: "Add a provider connection" }));
      const dialog = screen.getByRole("dialog", { name: "Add provider connection" });
      expect(within(dialog).queryByLabelText(/API key/i)).toBeNull();
      const useTemplate = within(dialog).getByRole("button", { name: "Use template" });
      await waitFor(() => expect(useTemplate).toBeEnabled());
      await user.click(useTemplate);
      expect(within(dialog).getByRole("row", { name: /Required capabilities.*Historical Bars/ })).toBeInTheDocument();
      expect(within(dialog).getByText("Check sample price adjustments.")).toBeVisible();
      expect(begin).not.toHaveBeenCalled();
      await user.click(within(dialog).getByRole("button", { name: "Continue to vault" }));
      const key = await within(dialog).findByLabelText("API key (required)");
      expect(key).toHaveAttribute("type", "password");
      const save = within(dialog).getByRole("button", { name: "Save connection" });
      expect(save).toBeDisabled();
      await user.type(key, "synthetic-provider-key");
      await user.click(within(dialog).getByRole("button", { name: "Test connection" }));
      await waitFor(() => expect(save).toBeEnabled());
      expect(key).toHaveValue("");
      expect(vault).toHaveBeenCalledWith(draft, { ApiKey: "synthetic-provider-key" }, expect.any(AbortSignal));
      expect(test).toHaveBeenCalledWith(draft.setupId, expect.any(AbortSignal));
      await user.click(save);
      expect(await within(dialog).findByRole("heading", { name: "Historical equities saved" })).toBeVisible();
    } finally {
      for (const mock of [catalogue, begin, vault, test, saved]) mock.mockRestore();
    }
  });

  it("finds the account from credentials during template setup and asks for them only once", async () => {
    const user = userEvent.setup();
    const field = { name: "KeyId", label: "Key ID", required: true, inputKind: "Password" as const };
    const draft = { setupId: "synthetic-draft", providerKind: "alpaca", environment: "paper", credentialFields: [field] };
    const mocks = [
      vi.spyOn(templateApi, "listConnectionTemplates").mockResolvedValue([{
        template: { name: "Paper brokerage", providerKind: "alpaca", environment: "paper", connectionMode: "Paper" }, revision: "example-revision",
        isBuiltIn: true, requiresExternalAccount: true, reviewRows: [], verificationChecks: [], credentialFields: [field]
      }]),
      vi.spyOn(ownershipApi, "lookUpProviderAccount").mockResolvedValue({
        providerId: "alpaca", status: "Verified", message: "Belongs to PA-9.", environment: "paper", externalAccountId: "PA-9" })
    ];
    const begin = vi.spyOn(templateApi, "beginTemplateSetup").mockResolvedValue(draft);

    try {
      renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });
      await user.click(screen.getByRole("button", { name: "Add a provider connection" }));
      const dialog = screen.getByRole("dialog", { name: "Add provider connection" });
      await waitFor(() => expect(within(dialog).getByRole("button", { name: "Use template" })).toBeEnabled());
      await user.click(within(dialog).getByRole("button", { name: "Use template" }));
      expect(within(dialog).getByRole("button", { name: "Continue to vault" })).toBeDisabled();
      await user.click(within(dialog).getByText("Find the account number from its credentials"));
      await user.type(within(dialog).getByLabelText("Account lookup Key ID"), "synthetic-key");
      await user.click(within(dialog).getByRole("button", { name: "Find account" }));
      await waitFor(() => expect(within(dialog).getByLabelText(/Provider account ID/)).toHaveValue("PA-9"));
      await user.click(within(dialog).getByRole("button", { name: "Continue to vault" }));
      expect(await within(dialog).findByLabelText("Key ID (required)")).toHaveValue("synthetic-key");
      expect(begin).toHaveBeenCalledWith(expect.objectContaining({ externalAccountId: "PA-9" }), expect.any(AbortSignal));
    } finally {
      for (const mock of [...mocks, begin]) mock.mockRestore();
    }
  });

  it("clears provider credentials after setup and suppresses browser autocomplete", async () => {
    const user = userEvent.setup();

    vi.spyOn(api, "setupProvider").mockResolvedValueOnce({
      success: true,
      providerId: "provider-alpaca",
      providerName: "Alpaca paper",
      message: "Provider configured.",
      error: null,
      connectionId: "provider-alpaca",
      bindingIds: ["provider-alpaca-RealtimeMarketData", "provider-alpaca-HistoricalBars"],
      credentialState: "Configured",
      credentialSource: "ExternalVaultReference",
      credentialReference: "vault:alpaca/paper",
      environment: "paper",
      warnings: ["Credential verification still needs to run."]
    });
    const refreshProviderRouting = vi.fn();

    renderWithRouter(
      <DataScreen data={data} onProviderSetupConfigured={refreshProviderRouting} />,
      { initialEntries: ["/data/providers"] }
    );

    await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
    await user.click(screen.getByRole("button", { name: "Configure manually" }));

    expect(screen.getByRole("region", { name: "Yahoo Finance setup summary" })).toHaveTextContent("No key needed");
    expect(screen.getByRole("region", { name: "Yahoo Finance setup summary" })).toHaveTextContent("Preview a historical backfill");
    expect(screen.getByRole("region", { name: "Data integration workflow" }))
      .toHaveTextContent("Connect Source");
    expect(screen.getByRole("region", { name: "Data integration workflow" }))
      .toHaveTextContent("Publish Data");

    await user.selectOptions(screen.getByLabelText("Select provider type"), "alpaca");

    const apiKey = screen.getByLabelText("Provider API key");
    const apiSecret = screen.getByLabelText("Provider API secret");
    expect(apiKey).toHaveAttribute("autocomplete", "new-password");
    expect(apiSecret).toHaveAttribute("autocomplete", "new-password");

    await user.type(apiKey, "key-123");
    await user.type(apiSecret, "secret-456");
    await user.click(screen.getByRole("button", { name: /configure and register provider/i }));

    await waitFor(() => expect(api.setupProvider).toHaveBeenCalledWith(expect.objectContaining({
      kind: "alpaca",
      apiKey: "key-123",
      apiSecret: "secret-456"
    })));

    expect(await screen.findByText("Alpaca paper configured")).toBeInTheDocument();
    const posture = screen.getByRole("region", { name: "Provider setup routing and credential status" });
    expect(posture).toHaveTextContent("provider-alpaca");
    expect(posture).toHaveTextContent("provider-alpaca-RealtimeMarketData");
    expect(posture).toHaveTextContent("Configured");
    expect(posture).toHaveTextContent("External vault reference");
    expect(posture).toHaveTextContent("PAPER");
    expect(screen.getByRole("status", { name: "Provider setup warnings" }))
      .toHaveTextContent("Credential verification still needs to run.");
    expect(screen.getByRole("region", { name: "Data integration workflow" }))
      .toHaveTextContent("Connected");
    expect(screen.getByRole("region", { name: "Data integration workflow" }))
      .toHaveTextContent("Acquire Data");
    expect(screen.getByRole("region", { name: "Data integration workflow" }))
      .toHaveTextContent("Next");
    expect(screen.queryByText("key-123")).not.toBeInTheDocument();
    expect(screen.queryByText("secret-456")).not.toBeInTheDocument();
    expect(screen.queryByText("vault:alpaca/paper")).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Provider setup next validation" }))
      .toHaveTextContent("Next validation");
    expect(screen.getByRole("link", { name: "Validate live quotes after configuring Alpaca" }))
      .toHaveAttribute("href", "/data/quotes?symbol=AAPL");
    expect(screen.getByRole("link", { name: "Preview a historical backfill after configuring Alpaca" }))
      .toHaveAttribute("href", "/data/operations");
    expect(screen.getByRole("link", { name: "Check Trading readiness after configuring Alpaca" }))
      .toHaveAttribute("href", "/trading/readiness");
    await waitFor(() => expect(refreshProviderRouting).toHaveBeenCalledTimes(1));

    await user.click(screen.getByRole("button", { name: "Configure another" }));

    expect(screen.getByLabelText("Provider API key")).toHaveValue("");
    expect(screen.getByLabelText("Provider API secret")).toHaveValue("");
  });

  it("submits Plaid setup with client credentials and account-evidence capabilities", async () => {
    const user = userEvent.setup();
    const setupProvider = vi.spyOn(api, "setupProvider").mockResolvedValueOnce({
      success: true,
      providerId: "plaid",
      providerName: "Plaid",
      message: "Plaid credentials were configured.",
      error: null,
      connectionId: null,
      bindingIds: [],
      credentialState: "Configured",
      credentialSource: "LocalEncryptedStore",
      credentialReference: "vault:plaid/sandbox",
      environment: "sandbox",
      warnings: []
    });

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });

    await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
    await user.click(screen.getByRole("button", { name: "Configure manually" }));
    await user.selectOptions(screen.getByLabelText("Select provider type"), "plaid");

    const clientId = screen.getByLabelText("Plaid client ID");
    const secret = screen.getByLabelText("Plaid secret");
    expect(screen.getByRole("region", { name: "Plaid setup summary" }))
      .toHaveTextContent("Bank account evidence, Identity verification, Investment holdings");
    expect(screen.getByRole("checkbox", { name: "Investment holdings" }))
      .toHaveAccessibleDescription("Review holdings for one account. Confirm each read to retain the latest snapshot.");

    await user.type(clientId, "client-sandbox-123");
    await user.type(secret, "secret-sandbox-456");
    await user.click(screen.getByRole("button", { name: /configure and register provider/i }));

    await waitFor(() => expect(setupProvider).toHaveBeenCalledWith(expect.objectContaining({
      kind: "plaid",
      displayName: "Plaid",
      apiKey: "client-sandbox-123",
      apiSecret: "secret-sandbox-456",
      capabilities: ["banking", "identity", "investments"],
      environment: "sandbox"
    })));

    expect(await screen.findByText("Plaid configured")).toBeInTheDocument();
    const posture = screen.getByRole("region", { name: "Provider setup routing and credential status" });
    expect(posture).toHaveTextContent("No routing binding returned");
    expect(posture).toHaveTextContent("Local encrypted store");
    expect(screen.queryByText("client-sandbox-123")).not.toBeInTheDocument();
    expect(screen.queryByText("secret-sandbox-456")).not.toBeInTheDocument();
    expect(screen.queryByText("vault:plaid/sandbox")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Link account evidence after configuring Plaid" }))
      .toHaveAttribute("href", "/data/providers");

    setupProvider.mockRestore();
  });

  describe("Plaid Link environment", () => {
    afterEach(() => { vi.restoreAllMocks(); });

    async function selectBank(live = false) {
      vi.spyOn(api, "searchPlaidInstitutions").mockResolvedValue({
        query: "Sample",
        institutions: [{ institutionId: "sample", name: "Sample", products: ["Transactions"], countryCodes: ["US"] }]
      });
      const user = userEvent.setup();
      renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });
      await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
      await user.click(screen.getByRole("button", { name: "Configure manually" }));
      await user.selectOptions(screen.getByLabelText("Select provider type"), "plaid");
      if (live) await user.selectOptions(screen.getByLabelText("Provider environment"), "live");
      await user.type(screen.getByRole("searchbox", { name: "Search supported financial institutions" }), "Sample{Enter}");
      await user.click(await screen.findByRole("row", { name: "Select Sample" }));
      return user;
    }

    it.each(["Production", "Development", null])("keeps Sandbox closed for a %s token", async environment => {
      vi.spyOn(api, "createPlaidLinkToken").mockResolvedValue({ linkToken: "private-test-link", products: [], environment });
      const open = vi.spyOn(plaidLink, "openPlaidLink").mockRejectedValue(new Error("Unexpected Link call"));
      const exchange = vi.spyOn(api, "exchangePlaidPublicToken").mockRejectedValue(new Error("Unexpected exchange"));
      const user = await selectBank();
      await user.click(screen.getByRole("button", { name: "Open secure bank connection for Sample" }));
      const refusal = await screen.findByText(/Plaid Link stayed closed/);
      expect(refusal).toHaveTextContent("Check the saved credentials for Sandbox");
      expect(refusal).toHaveAttribute("role", "alert");
      expect(open).not.toHaveBeenCalled();
      expect(exchange).not.toHaveBeenCalled();
      expect(screen.queryByText(/private-test-link|user_good/)).not.toBeInTheDocument();
    });

    it("names investment access throughout Link and requests only the selected product", async () => {
      const search = vi.spyOn(api, "searchPlaidInstitutions").mockResolvedValue({
        query: "Sample",
        institutions: [{ institutionId: "sample", name: "Sample", products: ["Investments"], countryCodes: ["US"] }]
      });
      const create = vi.spyOn(api, "createPlaidLinkToken").mockResolvedValue({
        linkToken: "test-investment-link", products: ["Investments"], environment: "Sandbox"
      });
      const open = vi.spyOn(plaidLink, "openPlaidLink").mockRejectedValue(new Error("Closed without linking"));
      const exchange = vi.spyOn(api, "exchangePlaidPublicToken").mockRejectedValue(new Error("Unexpected exchange"));
      const user = userEvent.setup();
      renderWithRouter(<DataScreen data={data} providerRoutingConnections={[{
        ...polygonOwnedConnection, providerFamilyId: "plaid", displayName: "Sample",
        connectionId: "owned", credentialEnvironment: "sandbox"
      }]} />, { initialEntries: ["/data/providers"] });
      await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
      await user.click(screen.getByRole("button", { name: "Configure manually" }));
      await user.selectOptions(screen.getByLabelText("Select provider type"), "plaid");
      await user.selectOptions(screen.getByLabelText("Plaid connection for a new bank"), "owned");
      const access = screen.getByLabelText(/Account access/);
      await user.selectOptions(access, "investments");
      const dialog = screen.getByRole("dialog", { name: "Link an investment account" });
      expect(dialog).not.toHaveTextContent(/bank connection|new bank/i);
      expect(within(dialog).getByRole("region", { name: "Plaid sandbox investment connection" })).toBeInTheDocument();
      const input = within(dialog).getByRole("searchbox", { name: "Search supported financial institutions" });
      await user.type(input, "Sample{Enter}");
      await user.click(await screen.findByRole("row", { name: "Select Sample" }));
      expect(search).toHaveBeenCalledWith("Sample", { connectionId: "owned", investmentOnly: true });
      await user.click(screen.getByRole("button", { name: "Open secure investment connection for Sample" }));
      await waitFor(() => expect(open).toHaveBeenCalledOnce());
      expect(create).toHaveBeenCalledWith(expect.objectContaining({
        connectionId: "owned", institutionId: "sample", products: ["Investments"]
      }));
      expect(exchange).not.toHaveBeenCalled();
      await user.selectOptions(access, "bank");
      expect(input).toHaveValue("");
      expect(screen.getByRole("button", { name: /Open secure bank connection unavailable/ })).toBeDisabled();
      expect(screen.queryByRole("row", { name: "Select Sample" })).not.toBeInTheDocument();
    });

    it("requires live acknowledgement and discards the callback after withdrawal", async () => {
      const create = vi.spyOn(api, "createPlaidLinkToken").mockResolvedValue({
        linkToken: "private-test-link", products: [], environment: "Production"
      });
      let resolve!: (result: plaidLink.PlaidLinkSuccessResult) => void;
      const open = vi.spyOn(plaidLink, "openPlaidLink").mockImplementation(() => new Promise(done => { resolve = done; }));
      const exchange = vi.spyOn(api, "exchangePlaidPublicToken").mockRejectedValue(new Error("Unexpected exchange"));
      const user = await selectBank(true);
      expect(screen.getByRole("button", { name: /Open secure bank connection unavailable: Acknowledge/ })).toBeDisabled();
      expect(create).not.toHaveBeenCalled();
      const consent = screen.getByLabelText("Acknowledge live provider access before setup");
      await user.click(consent);
      await user.click(screen.getByRole("button", { name: "Open secure bank connection for Sample" }));
      await waitFor(() => expect(open).toHaveBeenCalledOnce());
      await user.click(screen.getByLabelText("Acknowledge live provider access before setup"));
      await act(async () => resolve({ publicToken: "private-test-return", metadata: {} }));
      expect(exchange).not.toHaveBeenCalled();
      expect(screen.queryByText(/private-test-return/)).not.toBeInTheDocument();
    });
  });

  it.each([
    ["Linked", "Chase account evidence was linked and stored by Meridian."],
    ["PendingMapping", "Chase is waiting for account mapping. Sync and transfers are blocked."]
  ])("searches Plaid-supported institutions and shows the %s result", async (status, message) => {
    const user = userEvent.setup();
    const searchPlaidInstitutions = vi.spyOn(api, "searchPlaidInstitutions").mockResolvedValueOnce({
      query: "Chase",
      requestId: "req-plaid-institutions",
      institutions: [
        {
          institutionId: "ins_business",
          name: "Chase Business",
          products: ["Transactions"],
          countryCodes: ["US"],
          url: null,
          primaryColor: null,
          logo: null
        },
        {
          institutionId: "ins_3",
          name: "Chase",
          products: ["Transactions", "Auth", "Identity"],
          countryCodes: ["US"],
          url: "https://www.chase.com",
          primaryColor: "#117ACA",
          logo: null
        }
      ]
    });
    const createPlaidLinkToken = vi.spyOn(api, "createPlaidLinkToken").mockResolvedValueOnce({
      linkToken: "link-sandbox-1234567890abcdef",
      expiration: "2026-06-01T18:00:00Z",
      requestId: "req-link-token",
      products: ["Transactions", "Auth", "Identity"],
      institutionId: "ins_3",
      institutionName: "Chase",
      environment: status === "PendingMapping" ? "Production" : "Sandbox"
    });
    const openPlaidLink = vi.spyOn(plaidLink, "openPlaidLink").mockResolvedValueOnce({
      publicToken: "public-sandbox-token",
      metadata: {
        institution: {
          institution_id: "ins_3",
          name: "Chase"
        },
        accounts: [
          {
            id: "plaid-account-1",
            name: "Plaid Checking",
            official_name: "Plaid Gold Checking",
            mask: "0000",
            type: "depository",
            subtype: "checking"
          }
        ],
        link_session_id: "link-session-1"
      }
    });
    let finishExchange!: () => void;
    const inFlight = new Promise<void>(resolve => { finishExchange = resolve; });
    const exchange: Awaited<ReturnType<typeof api.exchangePlaidPublicToken>> = {
      item: {
        itemId: "item-1",
        institutionId: "ins_3",
        institutionName: "Chase",
        status: status === "PendingMapping" ? 4 : "Linked",
        statusName: status,
        linkedAt: "2026-06-01T18:00:00Z"
      },
      accounts: [
        {
          plaidAccountId: "plaid-account-1",
          itemId: "item-1",
          meridianAccountId: null,
          name: "Plaid Checking",
          mask: "0000",
          type: "depository",
          subtype: "checking"
        }
      ],
      requestId: "req-exchange"
    };
    const exchangePlaidPublicToken = vi.spyOn(api, "exchangePlaidPublicToken")
      .mockReturnValueOnce(inFlight.then(() => exchange));

    // The session label is a desk name, not the person: requests carry the signed-in username.
    const signedIn = vi.spyOn(authApi, "getSignedInUsername").mockResolvedValue("avery.chen");
    const session: SessionInfo = {
      displayName: "Avery Chen",
      role: "Fund operations",
      environment: "paper",
      activeWorkspace: "data",
      commandCount: 3
    };
    const target = status === "PendingMapping" ? { connectionId: "bank-1" } : undefined;
    renderWithRouter(<DataScreen data={data} session={session} providerRoutingConnections={target ? [{
      ...polygonOwnedConnection, ...target, providerFamilyId: "plaid", displayName: "Bank", credentialEnvironment: "production"
    }] : []} />, { initialEntries: ["/data/providers"] });
    await waitFor(() => expect(signedIn).toHaveBeenCalled());

    await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
    await user.click(screen.getByRole("button", { name: "Configure manually" }));
    await user.selectOptions(screen.getByLabelText("Select provider type"), "plaid");
    if (target) {
      await user.selectOptions(screen.getByLabelText("Plaid connection for a new bank"), target.connectionId);
      expect(screen.getByRole("dialog", { name: "Link a bank" })).toHaveTextContent("credentials saved for Bank (production)");
      await user.selectOptions(screen.getByLabelText(/Account access/), "investments");
      expect(screen.getByRole("dialog", { name: "Link an investment account" })).toHaveTextContent("Select one investment account");
      await user.selectOptions(screen.getByLabelText(/Account access/), "bank");
      expect(screen.queryByLabelText("Plaid client ID")).not.toBeInTheDocument();
      expect(screen.queryByLabelText("Plaid secret")).not.toBeInTheDocument();
      await user.click(screen.getByLabelText("Acknowledge live Plaid access for this connection"));
    } else {
      await user.type(screen.getByLabelText("Plaid client ID"), "client-sandbox-123");
      await user.type(screen.getByLabelText("Plaid secret"), "secret-sandbox-456");
    }
    const bankSearch = screen.getByRole("searchbox", { name: "Search supported financial institutions" });
    await user.type(bankSearch, "Chase");
    expect(searchPlaidInstitutions).not.toHaveBeenCalled();
    await user.keyboard("{Enter}");

    await waitFor(() => expect(searchPlaidInstitutions).toHaveBeenCalledWith("Chase", ...(target ? [target] : [])));
    const institutions = await screen.findByRole("table", { name: "Supported financial institutions" });
    const firstInstitution = within(institutions).getByRole("row", { name: "Select Chase Business" });
    const chase = within(institutions).getByRole("row", { name: "Select Chase" });
    expect(chase).toHaveTextContent("ins_3 | US | Transactions, Auth, Identity");
    firstInstitution.focus();
    await user.keyboard("{End}");
    expect(chase).toHaveFocus();
    await user.keyboard("{Home}");
    expect(firstInstitution).toHaveFocus();
    await user.keyboard("{ArrowDown}{Enter}");
    expect(chase).toHaveFocus();
    expect(chase).toHaveAttribute("aria-selected", "true");
    expect(searchPlaidInstitutions).toHaveBeenCalledTimes(1);

    expect(screen.getByText("Chase is selected for the next bank connection step.")).toBeInTheDocument();
    expect(bankSearch).toHaveValue("Chase");
    const region = screen.getByRole("region", { name: target ? "Plaid bank connection" : "Plaid sandbox bank connection" });
    if (target) {
      expect(region).not.toHaveTextContent("user_good");
    } else {
      expect(region).toHaveTextContent("user_good");
      expect(region).toHaveTextContent("pass_good");
    }

    await user.click(screen.getByRole("button", { name: "Open secure bank connection for Chase" }));

    await waitFor(() => expect(createPlaidLinkToken).toHaveBeenCalledWith(expect.objectContaining({
      ...target,
      institutionId: "ins_3",
      institutionName: "Chase",
      products: ["Transactions", "Auth", "Identity"],
      countryCodes: ["US"]
    })));
    await waitFor(() => expect(openPlaidLink).toHaveBeenCalledWith("link-sandbox-1234567890abcdef"));
    await waitFor(() => expect(exchangePlaidPublicToken).toHaveBeenCalledWith(expect.objectContaining({
      ...target,
      publicToken: "public-sandbox-token",
      institutionId: "ins_3",
      institutionName: "Chase",
      accounts: [
        expect.objectContaining({
          plaidAccountId: "plaid-account-1",
          name: "Plaid Checking",
          officialName: "Plaid Gold Checking",
          mask: "0000",
          type: "depository",
          subtype: "checking"
        })
      ]
    })));
    // The session's displayName is a desk label, not the operator: no actor travels in either body.
    // The Plaid routes take userId/requestedBy from the authenticated session.
    expect(vi.mocked(createPlaidLinkToken).mock.calls[0]?.[0]).not.toHaveProperty("userId");
    expect(vi.mocked(exchangePlaidPublicToken).mock.calls[0]?.[0]).not.toHaveProperty("requestedBy");
    expect(screen.getByRole("searchbox", { name: "Search supported financial institutions" })).toBeDisabled();
    expect(screen.queryByRole("row", { name: "Select Chase Business" })).not.toBeInTheDocument();
    if (target) {
      expect(screen.getByLabelText("Plaid connection for a new bank")).toBeDisabled();
      await user.keyboard("{Escape}");
      expect(screen.getByRole("dialog")).toBeInTheDocument();
    }
    await act(async () => { finishExchange(); });
    const evidence = await screen.findByRole("status", {
      name: target ? "Plaid accounts awaiting mapping" : "Plaid linked account evidence"
    });
    expect(screen.getByRole("dialog")).toHaveTextContent(message);
    if (status === "PendingMapping") {
      expect(screen.getByRole("dialog", { name: "Review bank accounts" })).toHaveTextContent("bank-1");
      expect(screen.queryByRole("searchbox", { name: "Search supported financial institutions" })).not.toBeInTheDocument();
      expect(screen.queryByText(/link-sandbox/)).not.toBeInTheDocument();
      expect(evidence).toHaveTextContent("1 account awaiting mapping");
      await user.click(within(evidence).getByText("Plaid account ID"));
      expect(within(evidence).getByText("plaid-account-1")).toBeVisible();
    } else {
      expect(screen.getByText(/link-sandbox/)).toBeInTheDocument();
    }
    expect(evidence).toHaveTextContent("item-1");
    expect(evidence).toHaveTextContent("Plaid Checking");
    expect(evidence).toHaveTextContent("mask 0000 | depository | checking");

    expect(screen.queryByText(/1234567890abcdef/)).not.toBeInTheDocument();
    if (!target) {
      expect(evidence).toHaveTextContent("Unmapped");
      expect(screen.getByText("Requested products")).toBeInTheDocument();
      expect(screen.getByText("Link token expiry")).toBeInTheDocument();
      expect(screen.getByText("Consent expiry")).toBeInTheDocument();

      // Link temporarily replaces the setup form. Type into the restored search box.
      const restoredSearch = screen.getByRole("searchbox", { name: "Search supported financial institutions" });
      expect(restoredSearch).toBeEnabled();
      fireEvent.change(restoredSearch, { target: { value: "Chase Bank" } });
      expect(restoredSearch).toHaveValue("Chase Bank");
      expect(screen.queryByRole("status", { name: "Plaid linked account evidence" })).not.toBeInTheDocument();
    }
    expect(screen.queryByRole("table", { name: "Supported financial institutions" })).not.toBeInTheDocument();

    searchPlaidInstitutions.mockRestore();
    createPlaidLinkToken.mockRestore();
    openPlaidLink.mockRestore();
    exchangePlaidPublicToken.mockRestore();
  });

  it("explains why provider setup cannot be cancelled while save is pending", async () => {
    const user = userEvent.setup();
    let resolveSetup!: (value: ProviderSetupResult) => void;

    vi.spyOn(api, "setupProvider").mockReturnValueOnce(new Promise<ProviderSetupResult>((resolve) => {
      resolveSetup = resolve;
    }));

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/providers"] });

    await user.click(screen.getByRole("button", { name: /configure a new data provider/i }));
    await user.click(screen.getByRole("button", { name: "Configure manually" }));
    await user.selectOptions(screen.getByLabelText("Select provider type"), "alpaca");
    await user.type(screen.getByLabelText("Provider API key"), "key-123");
    await user.type(screen.getByLabelText("Provider API secret"), "secret-456");
    await user.click(screen.getByRole("button", { name: /configure and register provider/i }));

    const cancelButton = await screen.findByRole("button", { name: /cancel provider setup unavailable/i });
    expect(cancelButton).toBeDisabled();
    expect(cancelButton).toHaveAttribute("title", "Provider setup is in progress; wait before closing.");

    await act(async () => {
      resolveSetup({
        success: true,
        providerId: "provider-alpaca",
        providerName: "Alpaca paper",
        message: "Provider configured.",
        error: null
      });
    });
  });

  it("adapts the hero copy for deep-link routes without duplicating selected backfill detail", () => {
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    expect(screen.getByRole("heading", { name: "Backfill queue", level: 2 })).toBeInTheDocument();
    expect(screen.getByText("Selected Backfill")).toBeInTheDocument();
    expect(screen.getByText(/Replay is currently advancing/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Backfill route focus" })).not.toBeInTheDocument();
  });

  it("counts Providers healthy over the same in-use providers its health cards show", () => {
    const yahooConnection: ProviderConnectionRow = { ...polygonConnection, providerId: "yahoo", displayName: "Yahoo Finance", health: "Warning" };
    renderWithRouter(
      <DataScreen data={data} providerConnections={[polygonConnection, yahooConnection]} providerReadiness={providerReadiness} />,
      { initialEntries: ["/data"] }
    );

    // Plaid is known only from the readiness catalog: available to set up, not in use, so it has
    // no health card and does not count. Polygon and Yahoo are in use.
    const overview = screen.getByRole("region", { name: "Provider health overview" });
    const cards = within(overview).getAllByRole("article");
    expect(cards.map((card) => card.getAttribute("aria-label"))).toEqual(["Polygon.io health", "Yahoo Finance health"]);
    // Whatever each card's status (stale evidence caps a healthy one at review), the figure is a
    // count of these cards.
    const healthyCards = cards.filter((card) => within(card).queryByText("Healthy")).length;
    expect(within(screen.getByLabelText("Data headline metrics")).getByText(`${healthyCards} of ${cards.length} providers`)).toBeInTheDocument();
  });

  it("shows the workspace headline figures on the overview only", () => {
    const overview = renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data"] });
    expect(screen.getByLabelText("Data headline metrics")).toBeInTheDocument();
    overview.unmount();

    for (const route of ["/data/providers", "/data/exports", "/data/query"]) {
      const page = renderWithRouter(<DataScreen data={data} />, { initialEntries: [route] });
      expect(screen.queryByLabelText("Data headline metrics")).not.toBeInTheDocument();
      expect(screen.queryByTestId("provider-count-difference")).not.toBeInTheDocument();
      page.unmount();
    }
  });

  it("never lets a ready readiness row hide a listed warning, nor a healthy listing hide blocked readiness", () => {
    const blockedPolygon: ProviderReadinessSummary = {
      ...providerReadiness,
      providers: providerReadiness.providers.map((row) => row.providerId === "polygon" ? { ...row, status: "Blocked" } : row)
    };
    expect(blockedPolygon.providers.some((row) => row.providerId === "polygon")).toBe(true);
    renderWithRouter(
      <DataScreen data={data} providerConnections={[polygonConnection]} providerReadiness={blockedPolygon} />,
      { initialEntries: ["/data"] }
    );

    const card = within(screen.getByRole("region", { name: "Provider health overview" })).getByRole("article", { name: "Polygon.io health" });
    expect(within(card).getByText("Blocked")).toBeInTheDocument();
    expect(within(screen.getByLabelText("Data headline metrics")).getByText("0 of 1 provider")).toBeInTheDocument();
  });

  it("leads Data with provider health before repair work and keeps focused tools available", async () => {
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data"] });

    expect(screen.getByRole("treegrid", { name: "Historical repair jobs" })).toBeInTheDocument();
    const health = screen.getByRole("region", { name: "Provider health overview" });
    const repairs = screen.getByRole("treegrid", { name: "Historical repair jobs" });
    expect(health.compareDocumentPosition(repairs) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.queryByText("Diagnostics ready")).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByText("Data tools and connections"));
    expect(screen.getByRole("link", { name: "Open Import retained files: Import retained files" })).toHaveAttribute("href", "/data/import");
    expect(screen.getAllByRole("link", { name: "Open Provider connections: Provider connections" })[0]).toHaveAttribute("href", "/data/providers");
    expect(screen.queryByRole("treegrid", { name: "Provider health" })).not.toBeInTheDocument();
    expect(screen.queryByRole("textbox", { name: /search securities/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("tab", { name: /show overview/i })).not.toBeInTheDocument();
    expect(screen.queryByText("Security Master command deck")).not.toBeInTheDocument();
  });

  it("shows Latency not reported, not a timestamp, under Latency on the Data overview", () => {
    const alpacaConnection: ProviderConnectionRow = {
      ...polygonConnection,
      providerId: "alpaca",
      displayName: "Alpaca paper",
      capability: "Brokerage",
      lastVerifiedAt: "2026-07-13T18:55:00Z",
      lastSuccessfulAt: "2026-07-13T18:55:00Z"
    };

    renderWithRouter(
      <DataScreen data={data} providerConnections={[polygonConnection, alpacaConnection]} />,
      { initialEntries: ["/data"] }
    );

    const overview = screen.getByRole("region", { name: "Provider health overview" });
    const latencyValue = (providerName: string) => {
      const card = within(overview).getByRole("article", { name: `${providerName} health` });
      return within(card).getByText("Latency", { selector: "dt" }).nextElementSibling;
    };

    const alpacaLatency = latencyValue("Alpaca paper");
    expect(alpacaLatency?.tagName).toBe("DD");
    expect(alpacaLatency).toHaveTextContent(/^Latency not reported$/);
    expect(latencyValue("Polygon.io")).toHaveTextContent(/^18ms p50$/);
  });

  it("switches the detail panel when a backfill row is selected", async () => {
    const user = userEvent.setup();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    expect(screen.getByRole("treegrid", { name: "Backfill queue" })).toBeInTheDocument();

    const reviewBackfill = screen.getByRole("row", { name: "Inspect backfill BF-1044" });
    const runningBackfill = screen.getByRole("row", { name: "Inspect backfill BF-1042" });

    expect(runningBackfill).toHaveAttribute("aria-selected", "true");
    expect(runningBackfill).toHaveAttribute("aria-expanded", "true");
    expect(runningBackfill).toHaveAttribute("aria-controls", DATA_BACKFILL_DETAIL_PANEL_ID);
    expect(reviewBackfill).toHaveAttribute("aria-controls", DATA_BACKFILL_DETAIL_PANEL_ID);
    expect(reviewBackfill).toHaveAttribute("aria-expanded", "false");
    expect(reviewBackfill).toHaveClass("bg-warning/5");

    await user.click(reviewBackfill);

    expect(reviewBackfill).toHaveAttribute("aria-selected", "true");
    expect(reviewBackfill).toHaveAttribute("aria-expanded", "true");
    expect(runningBackfill).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: /backfill detail for BF-1044/i })).toBeInTheDocument();
    expect(screen.getAllByText("Options chains / 7d").length).toBeGreaterThan(0);
    expect(screen.getAllByText(/waiting on operator review/i).length).toBeGreaterThan(0);
    expect(screen.getAllByText("5m ago").length).toBeGreaterThan(0);
  });

  it("supports keyboard selection in the backfill queue table", async () => {
    const user = userEvent.setup();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    const reviewBackfill = screen.getByRole("row", { name: "Inspect backfill BF-1044" });
    reviewBackfill.focus();

    await user.keyboard("{Enter}");

    expect(reviewBackfill).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: /backfill detail for BF-1044/i })).toBeInTheDocument();
  });

  it("switches the export detail panel from keyboard row selection", async () => {
    const exportData: DataWorkspaceResponse = {
      ...data,
      exports: [
        ...data.exports,
        {
          exportId: "EX-2202",
          profile: "report-pack",
          target: "board packet",
          status: "Attention",
          rows: "42k",
          updatedAt: "9m ago"
        }
      ]
    };

    renderWithRouter(<DataScreen data={exportData} />, { initialEntries: ["/data/exports"] });

    const readyExport = screen.getByRole("row", { name: "Inspect export EX-2201" });
    const attentionExport = screen.getByRole("row", { name: "Inspect export EX-2202" });

    expect(readyExport).toHaveAttribute("aria-selected", "true");
    expect(attentionExport).toHaveAttribute("aria-expanded", "false");
    expect(attentionExport).toHaveAttribute("aria-controls", DATA_EXPORT_DETAIL_PANEL_ID);
    expect(attentionExport).toHaveClass("bg-warning/5");

    attentionExport.focus();
    expect(attentionExport).toHaveFocus();
    fireEvent.keyDown(attentionExport, { key: "Enter", code: "Enter" });

    await waitFor(() => expect(attentionExport).toHaveAttribute("aria-selected", "true"));
    expect(attentionExport).toHaveAttribute("aria-expanded", "true");
    await waitFor(() => expect(readyExport).toHaveAttribute("aria-expanded", "false"));
    const detail = screen.getByRole("region", { name: /export detail for EX-2202/i });
    expect(detail).toHaveTextContent("report-pack");
    expect(detail).toHaveTextContent("Review export profile and target before report-pack use.");
  });

  it("opens the trigger backfill dialog when the Trigger backfill button is clicked", async () => {
    const user = userEvent.setup();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));

    expect(screen.getByRole("dialog")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Trigger backfill" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("textbox", { name: "Backfill symbols" })).toHaveFocus());
    expect(screen.getByRole("group", { name: "Backfill request form" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Backfill provider" })).toHaveValue("polygon");
    expect(screen.getByRole("button", { name: /Polygon Configured/i })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText(/Polygon is configured for Streaming equities/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Close backfill dialog" })).toBeInTheDocument();
    expect(screen.getByText("Enter at least one symbol before previewing a backfill.")).toBeInTheDocument();
  });

  it("opens the form filled in from a setup link, submits nothing, and does not reopen once closed", async () => {
    const user = userEvent.setup();
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills?load=history&provider=polygon&symbols=SPY"] });

    expect(await screen.findByRole("dialog", { name: "Trigger backfill" })).toBeInTheDocument();
    expect(screen.getByRole("textbox", { name: "Backfill symbols" })).toHaveValue("SPY");
    expect(screen.getByRole("combobox", { name: "Backfill provider" })).toHaveValue("polygon");

    await user.click(screen.getByRole("button", { name: "Close backfill dialog" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  });

  it("leaves the provider unselected when a setup link names one this host does not offer", async () => {
    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills?load=history&provider=synthetic&symbols=SPY"] });

    expect(await screen.findByRole("dialog", { name: "Trigger backfill" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Backfill provider" })).toHaveValue("");
  });

  it("keeps preview disabled until the backfill symbols are valid", async () => {
    const user = userEvent.setup();

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));

    const disabledPreview = screen.getByRole("button", { name: /preview backfill unavailable/i });
    expect(disabledPreview).toBeDisabled();
    expect(disabledPreview).toHaveAttribute("title", "Enter at least one symbol before previewing a backfill.");

    fireEvent.change(screen.getByRole("textbox", { name: "Backfill symbols" }), {
      target: { value: "AAPL" }
    });

    expect(screen.getByRole("button", { name: "Preview backfill request" })).toBeEnabled();
    expect(screen.getByText("Backfill request is ready to preview.")).toBeInTheDocument();
  });

  it("calls previewBackfill and shows preview result", async () => {
    const user = userEvent.setup();

    const mockPreview: BackfillPreviewResult = {
      provider: "polygon",
      providerDisplayName: "Polygon",
      symbols: [{ symbol: "AAPL", estimatedBars: 2100, hasMarketHoursData: true, notes: [] }],
      from: "2024-01-01",
      to: "2024-01-31",
      totalDays: 31,
      estimatedTradingDays: 21,
      estimatedDurationSeconds: 5,
      notes: []
    };

    vi.spyOn(api, "previewBackfill").mockResolvedValueOnce(mockPreview);

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));
    await user.type(screen.getByRole("textbox", { name: "Backfill symbols" }), "AAPL");
    await user.click(screen.getByRole("button", { name: "Preview backfill request" }));

    await waitFor(() => {
      const previewStatus = screen.getByRole("status", { name: /preview ready — polygon/i });
      expect(previewStatus).toHaveTextContent("Preview only");
      expect(previewStatus).toHaveTextContent("Bars");
      expect(previewStatus).toHaveTextContent("2,100");
      expect(previewStatus).toHaveTextContent("2024-01-01 to 2024-01-31");
    });
    expect(screen.getByText("Preview is ready. Review the summary before running.")).toBeInTheDocument();
    expect(screen.getByText("Limit unavailable")).toBeInTheDocument();
    expect(screen.queryByText("Estimated duration")).not.toBeInTheDocument();
  });

  it("shows observed quota and submits an over-budget plan with explicit throttling", async () => {
    const user = userEvent.setup();
    const quota = {
      expectedRequests: 5,
      requestsPerWindow: 5,
      windowSeconds: 60,
      observedRemainingRequests: 2,
      observedAt: "2024-01-31T10:00:00Z",
      resetAt: null,
      backfillRequestsPerWindow: 4,
      backfillRemainingRequests: 1,
      reservedHeadroomPercent: 20,
      maxConcurrentRequests: 1,
      estimatedDurationSeconds: 65,
      exceedsBudget: true,
      uncertainty: "Pagination and retries can increase usage."
    };
    vi.spyOn(api, "previewBackfill").mockResolvedValueOnce({
      provider: "polygon", providerDisplayName: "Polygon", from: "2024-01-01", to: "2024-01-31",
      totalDays: 31, estimatedTradingDays: 21, estimatedDurationSeconds: 65, notes: [], quota,
      symbols: [{ symbol: "AAPL", estimatedBars: 21, hasMarketHoursData: true, notes: [] }]
    });
    const submit = vi.spyOn(api, "submitBackfill").mockImplementationOnce(async ({ submissionId }) => ({
      executionId: submissionId.replaceAll("-", ""), httpStatus: 202, status: "Queued", provider: "polygon",
      scheduledAt: "2024-01-31T10:00:00Z", quota
    }));
    vi.spyOn(api, "getBackfillExecutionHistory").mockResolvedValue({
      executions: [], total: 0, autoRemediation: { total: 0, withReason: 0, lastOutcome: null, defaultProvider: "stooq" },
      timestamp: "2024-01-31T10:00:00Z"
    });

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });
    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));
    await user.type(screen.getByRole("textbox", { name: "Backfill symbols" }), "AAPL");
    await user.click(screen.getByRole("button", { name: "Preview backfill request" }));
    const quotaPanel = await screen.findByRole("region", { name: "Provider quota" });
    expect(quotaPanel).toHaveTextContent("Expected requests");
    expect(quotaPanel).toHaveTextContent("5 requests / 1 min");
    expect(quotaPanel).toHaveTextContent("Observed remaining2 requests");
    expect(quotaPanel).toHaveTextContent("20% headroom target");
    expect(quotaPanel).toHaveTextContent("Pagination and retries can increase usage.");
    expect(screen.getByRole("checkbox", { name: "Schedule for later" })).toBeEnabled();
    await user.click(screen.getByRole("button", { name: "Queue with throttling" }));
    expect(submit).toHaveBeenCalledWith(expect.objectContaining({
      provider: "polygon", symbols: ["AAPL"], executionPolicy: "queued", scheduledAt: null,
      from: "2024-01-01", to: "2024-01-31", submissionId: expect.any(String)
    }));
    expect(await screen.findByText("Queued · polygon")).toBeInTheDocument();
    expect(document.querySelector("#backfill-form-status")).toHaveTextContent("Backfill request accepted. Status Queued.");
    expect(screen.getByText("Requests are paced to the shared provider budget.")).toBeInTheDocument();
  });

  it("locks backfill request fields while preview is pending", async () => {
    const user = userEvent.setup();

    const mockPreview: BackfillPreviewResult = {
      provider: "polygon",
      providerDisplayName: "Polygon",
      symbols: [{ symbol: "AAPL", estimatedBars: 2100, hasMarketHoursData: true, notes: [] }],
      from: "2024-01-01",
      to: "2024-01-31",
      totalDays: 31,
      estimatedTradingDays: 21,
      estimatedDurationSeconds: 5,
      notes: []
    };
    let resolvePreview!: (value: BackfillPreviewResult) => void;

    vi.spyOn(api, "previewBackfill").mockReturnValueOnce(new Promise<BackfillPreviewResult>((resolve) => {
      resolvePreview = resolve;
    }));

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));
    fireEvent.change(screen.getByRole("textbox", { name: "Backfill symbols" }), {
      target: { value: "AAPL" }
    });
    await user.click(screen.getByRole("button", { name: "Preview backfill request" }));

    await waitFor(() => expect(screen.getByRole("textbox", { name: "Backfill symbols" })).toBeDisabled());
    expect(screen.getByRole("combobox", { name: "Backfill provider" })).toBeDisabled();
    expect(screen.getByLabelText("Backfill start date")).toBeDisabled();
    expect(screen.getByLabelText("Backfill end date")).toBeDisabled();
    expect(screen.getByRole("textbox", { name: "Backfill symbols" }))
      .toHaveAccessibleDescription("Separate symbols with spaces or commas. At least one symbol is required. Backfill request status Previewing the backfill request. Backfill request is running; wait for the current request to finish before editing.");
    expect(screen.getAllByText("Backfill request is running; wait for the current request to finish before editing.").length).toBeGreaterThan(0);

    await act(async () => {
      resolvePreview(mockPreview);
    });

    await waitFor(() => expect(screen.getByRole("textbox", { name: "Backfill symbols" })).toBeEnabled());
    expect(screen.getByRole("status", { name: /preview ready — polygon/i })).toHaveTextContent("Preview only");
  });

  it.each([false, true])("previews an anomaly backfill and reports its business outcome (success %s)", async (success) => {
    const user = userEvent.setup();
    const timestamp = "2026-07-03T14:00:00Z";
    const dashboard = vi.fn(async () => ({
      timestamp, composite: null, recentGaps: [],
      recentAnomalies: [{
        id: "a-1", timestamp, symbol: "AAPL", type: 1, severity: 2, description: "Price spike",
        expectedValue: 100, actualValue: 150, deviationPercent: 50, zScore: 4,
        provider: "polygon", isAcknowledged: false, detectedAt: timestamp
      }]
    }));
    const request = { provider: "polygon", symbols: ["AAPL"], from: "2026-07-01", to: "2026-07-03" };
    const preview = vi.spyOn(api, "previewBackfill").mockResolvedValueOnce({
      ...request, providerDisplayName: "Polygon", estimatedDurationSeconds: 5, notes: [],
      totalDays: 3, estimatedTradingDays: 3,
      symbols: [{ symbol: "AAPL", estimatedBars: 3, hasMarketHoursData: true, notes: [] }]
    });
    const trigger = vi.spyOn(api, "triggerBackfill").mockResolvedValueOnce({
      ...request, httpStatus: 200, success, error: success ? null : "Source refused the range.",
      barsWritten: success ? 3 : 0, startedUtc: timestamp, completedUtc: timestamp
    });
    vi.spyOn(api, "getBackfillProgress").mockResolvedValue({ isActive: false, timestamp });
    vi.spyOn(api, "getBackfillExecutionHistory").mockResolvedValue({
      executions: [], total: 0, autoRemediation: { total: 0, withReason: 0, lastOutcome: null, defaultProvider: "polygon" },
      timestamp
    });
    function History() {
      const { entries } = useActivityLog();
      return <output data-testid="history">{entries.map(row => [row.tone, row.title, row.detail].join(" "))}</output>;
    }
    renderWithRouter(<ActivityLogProvider storage={null}><ToastProvider>
      <History /><DataScreen data={data} dataQualityFetcher={dashboard} />
    </ToastProvider></ActivityLogProvider>, { initialEntries: ["/data"] });

    await user.click(screen.getByText("Review data diagnostics"));
    await user.click(await screen.findByRole("button", { name: "Actions for the AAPL anomaly" }));
    await user.click(await screen.findByRole("menuitem", { name: /Backfill symbol/ }));
    const dialog = await screen.findByRole("dialog", { name: "Trigger backfill" });
    expect(within(dialog).getByLabelText("Backfill provider")).toHaveValue("polygon");
    expect(within(dialog).getByLabelText("Backfill symbols")).toHaveValue("AAPL");
    expect(preview).not.toHaveBeenCalled();
    expect(trigger).not.toHaveBeenCalled();
    fireEvent.change(within(dialog).getByLabelText("Backfill start date"), { target: { value: request.from } });
    fireEvent.change(within(dialog).getByLabelText("Backfill end date"), { target: { value: request.to } });
    await user.click(within(dialog).getByRole("button", { name: "Preview backfill request" }));
    expect(preview).toHaveBeenCalledWith(request);
    expect(trigger).not.toHaveBeenCalled();
    await user.click(await within(dialog).findByRole("button", { name: "Run previewed backfill request" }));
    expect(trigger).toHaveBeenCalledExactlyOnceWith(request);
    const message = success ? "Backfill completed. Verification pending." : "Backfill unsuccessful. Source refused the range.";
    await waitFor(() => expect(dialog.querySelector("#backfill-form-status")).toHaveTextContent(message));
    expect(dialog.querySelector("span.sr-only[aria-live]")).toHaveTextContent(message);
    expect(document.querySelector('[aria-label="Notifications"]')).toHaveTextContent(message);
    expect(screen.getByTestId("history")).toHaveTextContent(`${success ? "warning" : "danger"} ${message} AAPL · polygon · 2026-07-01 to 2026-07-03`);
    expect(dashboard).toHaveBeenCalledTimes(success ? 2 : 1);
    if (!success) expect(dialog).not.toHaveTextContent(/Backfill complete/i);
  });

  it("calls triggerBackfill after preview and shows success result", async () => {
    const user = userEvent.setup();

    const mockPreview: BackfillPreviewResult = {
      provider: "polygon",
      providerDisplayName: "Polygon",
      symbols: [{ symbol: "MSFT", estimatedBars: 500, hasMarketHoursData: true, notes: [] }],
      from: "2024-01-01",
      to: "2024-01-31",
      totalDays: 31,
      estimatedTradingDays: 21,
      estimatedDurationSeconds: 5,
      notes: []
    };

    const mockResult: BackfillTriggerResult = {
      success: true,
      provider: "polygon",
      symbols: ["MSFT"],
      from: "2024-01-01",
      to: "2024-01-31",
      barsWritten: 512,
      startedUtc: "2024-01-31T10:00:00Z",
      completedUtc: "2024-01-31T10:00:05Z",
      error: null
    };

    const mockProgress: BackfillProgressResponse = {
      isActive: false,
      providerProgress: {
        symbols: {
          MSFT: {
            symbol: "MSFT",
            rangeStart: "2024-01-01",
            rangeEnd: "2024-01-31",
            totalDays: 31,
            completedDays: 31,
            percentComplete: 100,
            isCompleted: true,
            isFailed: false,
            isSkipped: false,
            currentProvider: "polygon",
            currentStatus: "Completed",
            providerAttempt: 1,
            retryRound: 0,
            operation: "daily-bars",
            attemptStartedAt: "2024-01-31T10:00:00Z",
            lastUpdatedAt: "2024-01-31T10:00:05Z",
            error: null
          }
        },
        recentProviderAttempts: [],
        overallPercentComplete: 100,
        totalSymbols: 1,
        completedSymbols: 1,
        failedSymbols: 0,
        droppedProviderNotifications: 0,
        timestamp: "2024-01-31T10:00:05Z"
      },
      timestamp: "2024-01-31T10:00:05Z"
    };

    vi.spyOn(api, "previewBackfill").mockResolvedValueOnce(mockPreview);
    const trigger = vi.spyOn(api, "triggerBackfill").mockResolvedValueOnce({ ...mockResult, httpStatus: 200 });
    vi.spyOn(api, "getBackfillProgress").mockResolvedValue(mockProgress);

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));
    await user.type(screen.getByRole("textbox", { name: "Backfill symbols" }), "MSFT");
    await user.click(screen.getByRole("button", { name: "Preview backfill request" }));

    await waitFor(() => expect(screen.getByRole("button", { name: "Run previewed backfill request" })).toBeInTheDocument());

    await user.click(screen.getByRole("button", { name: "Run previewed backfill request" }));

    await waitFor(() => {
      const resultStatus = screen.getByRole("status", { name: /backfill complete — polygon/i });
      expect(resultStatus).toHaveTextContent("Verification pending");
      expect(trigger).toHaveBeenCalledWith({ provider: "polygon", symbols: ["MSFT"], from: "2024-01-01", to: "2024-01-31" });
      expect(resultStatus).toHaveTextContent("MSFT");
      expect(resultStatus).toHaveTextContent("512");
    });
    const progressStatus = screen.getByRole("status", { name: /live backfill provider progress/i });
    expect(progressStatus).toHaveTextContent("Final provider progress");
    expect(progressStatus).toHaveTextContent("MSFT");
    expect(progressStatus).toHaveTextContent("2024-01-01 to 2024-01-31");
    expect(progressStatus).toHaveTextContent("polygon");
    expect(screen.getByRole("progressbar", { name: "Overall backfill progress" })).toHaveAttribute("aria-valuenow", "100");
  });

  it("shows an error banner when previewBackfill rejects", async () => {
    const user = userEvent.setup();

    vi.spyOn(api, "previewBackfill").mockRejectedValueOnce(new Error("Provider offline"));

    renderWithRouter(<DataScreen data={data} />, { initialEntries: ["/data/backfills"] });

    await user.click(screen.getByRole("button", { name: /trigger backfill/i }));
    await user.type(screen.getByRole("textbox", { name: "Backfill symbols" }), "SPY");
    await user.click(screen.getByRole("button", { name: "Preview backfill request" }));

    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent("Provider offline");
    });
  });
});
