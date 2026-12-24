import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { StatementFetchPanel } from "@/screens/statement-fetch-panel";
import {
  validateStatementFetchDraft,
  type StatementFetchDraft,
  type StatementFetchPanelServices
} from "@/screens/statement-fetch-panel.view-model";
import { renderWithRouter } from "@/test/render";
import { FundScopeNarrowingProvider, type FundScopeNarrowingContextValue } from "@/lib/operating-scope/fund-scope-context";
import { collectScopeStructureOptions, UNAVAILABLE_SCOPE_STRUCTURE } from "@/lib/operating-scope/structure-options";
import type {
  StatementConnectorDescriptor,
  StatementFetchSchedule,
  StatementImportCommitResult,
  StatementImportPreview,
  StatementMappingProfile
} from "@/types";

const connectors: StatementConnectorDescriptor[] = [
  {
    connectorId: "alpaca-activity",
    displayName: "Alpaca account activity",
    fileExtensions: [".json"],
    supportsFileImport: true,
    supportsRemoteFetch: true,
    requiresMappingProfile: false,
    defaultProfileId: "alpaca-activity-v1"
  },
  {
    connectorId: "csv-mapped",
    displayName: "Mapped CSV",
    fileExtensions: [".csv"],
    supportsFileImport: true,
    supportsRemoteFetch: false,
    requiresMappingProfile: true,
    defaultProfileId: "canonical-csv-v1"
  }
];

const profiles: StatementMappingProfile[] = [
  {
    schemaVersion: 1,
    profileId: "alpaca-activity-v1",
    displayName: "Alpaca activity",
    format: "json",
    csv: null,
    culture: null,
    dateFormats: null,
    fields: [],
    activityCodes: [],
    lastAcceptedFingerprint: null,
    isBuiltIn: true,
    notes: null
  }
];

const preview: StatementImportPreview = {
  connectorId: "alpaca-activity",
  connectorDisplayName: "Alpaca account activity",
  profileId: "alpaca-activity-v1",
  fileName: "alpaca-PA3ALPACA01-20260718.json",
  fileSizeBytes: 512,
  detectedColumns: ["activity_type", "symbol", "qty"],
  columnMappings: [
    { sourceColumn: "activity_type", canonicalField: "ActivityType", confidence: "Alias", score: 0.95, rationale: "Known Alpaca alias." },
    { sourceColumn: "symbol", canonicalField: "SecurityIdentifier", confidence: "Exact", score: 1, rationale: "Exact field." },
    { sourceColumn: "qty", canonicalField: "Quantity", confidence: "Alias", score: 0.9, rationale: "Known Alpaca alias." }
  ],
  recordCount: 2,
  kindSummaries: [
    {
      kind: "Transaction",
      recordCount: 2,
      sampleRecords: [
        {
          kind: "Transaction",
          account: "PA3ALPACA01",
          symbol: "AAPL",
          quantity: 2,
          price: 190,
          cashAmount: -380,
          activityType: "Buy",
          tradeDate: "2026-07-17",
          settlementDate: null,
          currency: "USD",
          feesCommission: 0,
          externalTransactionId: "alpaca-activity-1"
        }
      ]
    }
  ],
  issues: [],
  profileSuggestions: [],
  status: "ReadyToImport",
  nextAction: "Save or run the schedule to import these records."
};

const schedule: StatementFetchSchedule = {
  scheduleId: "alpaca-daily",
  connectorId: "alpaca-activity",
  externalAccountId: "PA3ALPACA01",
  fundAccountId: "FUND-ALPHA-BROKERAGE",
  sourceInstitution: "Alpaca",
  mappingProfileId: "alpaca-activity-v1",
  toleranceProfileId: "statement-default",
  cadenceHours: 24,
  enabled: true,
  lastRunAtUtc: "2026-07-17T06:00:00Z",
  lastRunStatus: "Imported run stmt-run-88: 2 record(s), 1 case(s).",
  nextDueAtUtc: "2026-07-18T06:00:00Z",
  sourceKind: "broker",
  periodStart: "2026-07-01",
  periodEnd: "2026-07-31",
  accountingScope: {
    fundProfileId: "fund-alpha",
    ledgerBookId: "11111111-1111-1111-1111-111111111111",
    accountingPeriodId: "22222222-2222-2222-2222-222222222222",
    asOfDate: "2026-07-31"
  }
};

const runResult: StatementImportCommitResult = {
  runId: "stmt-run-99",
  duplicate: false,
  recordCount: 2,
  kindSummaries: preview.kindSummaries,
  breakCount: 1,
  caseCount: 1,
  retainedSourcePath: "reconciliation/statement-connector-imports/stmt-run-99/alpaca.json",
  retainedCanonicalPath: "reconciliation/statement-connector-imports/stmt-run-99/canonical.csv",
  status: "Imported",
  nextAction: "Review the reconciliation queue.",
  evidenceWorkbenchRoute: "/accounting/evidence?subjectId=stmt-run-99",
  reconciliationRoute: "/accounting/reconciliation/match?runId=stmt-run-99"
};

function makeServices(): StatementFetchPanelServices {
  return {
    deleteSchedule: vi.fn(async () => undefined),
    fetchPreview: vi.fn(async () => preview),
    listSchedules: vi.fn(async () => [schedule]),
    runSchedule: vi.fn(async () => runResult),
    upsertSchedule: vi.fn(async (request) => ({
      ...schedule,
      ...request,
      scheduleId: request.scheduleId ?? "generated-schedule"
    }))
  };
}

const validDraft: StatementFetchDraft = {
  cadenceHours: "24",
  connectorId: "alpaca-activity",
  datasets: "all",
  enabled: true,
  externalAccountId: "PA3ALPACA01",
  fundAccountId: "FUND-ALPHA-BROKERAGE",
  mappingProfileId: "alpaca-activity-v1",
  periodEnd: "2026-07-31",
  rollForward: false,
  scheduleId: "alpaca-daily",
  sinceDate: "2026-07-17",
  sourceInstitution: "Alpaca",
  sourceKind: "broker",
  toleranceProfileId: "statement-default"
};

describe("validateStatementFetchDraft", () => {
  it("requires a remote connector and exact account scope before previewing or scheduling", () => {
    expect(validateStatementFetchDraft(validDraft, connectors, "preview")).toEqual({});
    expect(validateStatementFetchDraft(validDraft, connectors, "schedule")).toEqual({});
    expect(validateStatementFetchDraft({
      ...validDraft,
      cadenceHours: "0",
      connectorId: "csv-mapped",
      externalAccountId: "",
      fundAccountId: "",
      sourceInstitution: ""
    }, connectors, "schedule")).toMatchObject({
      cadenceHours: expect.any(String),
      connectorId: expect.any(String),
      externalAccountId: expect.any(String),
      fundAccountId: expect.any(String),
      sourceInstitution: expect.any(String)
    });
    expect(validateStatementFetchDraft({
      ...validDraft,
      fundAccountId: "",
      sourceInstitution: ""
    }, connectors, "preview")).toMatchObject({
      fundAccountId: expect.any(String),
      sourceInstitution: expect.any(String)
    });
  });
});

const accounts = [{ accountId: "FUND-ALPHA-BROKERAGE", accountCode: "Brokerage", institution: "Alpaca account activity" }];

describe("StatementFetchPanel", () => {
  it("previews provider activity with canonical mapping confidence and stays accessible", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    const { container } = renderWithRouter(
      <StatementFetchPanel accounts={accounts} connectors={connectors} profiles={profiles} services={services} />,
      { initialEntries: ["/accounting/statement-import"] }
    );

    await waitFor(() => expect(screen.getByRole("table", { name: "Statement fetch schedules" })).toBeInTheDocument());
    await user.type(screen.getByLabelText("External account"), "PA3ALPACA01");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-ALPHA-BROKERAGE");
    await user.click(screen.getByRole("button", { name: "Preview remote statement" }));

    await waitFor(() => expect(screen.getByRole("heading", { name: `Preview: ${preview.fileName}` })).toBeInTheDocument());
    expect(screen.getByRole("table", { name: "Statement column mappings" })).toHaveTextContent("Alias");
    expect(services.fetchPreview).toHaveBeenCalledWith(expect.objectContaining({
      connectorId: "alpaca-activity",
      externalAccountId: "PA3ALPACA01",
      fundAccountId: "FUND-ALPHA-BROKERAGE",
      sourceInstitution: "Alpaca account activity",
      sourceKind: "broker",
      datasets: "all"
    }));

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });

  it("edits, saves, runs, and deletes persisted schedules", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    renderWithRouter(
      <StatementFetchPanel accounts={accounts} connectors={connectors} profiles={profiles} services={services} />,
      { initialEntries: ["/accounting/statement-import"] }
    );

    await waitFor(() => expect(screen.getByRole("table", { name: "Statement fetch schedules" })).toBeInTheDocument());
    await user.click(screen.getByRole("button", { name: "Edit schedule alpaca-daily" }));
    expect(screen.getByLabelText("Fund account")).toHaveValue("FUND-ALPHA-BROKERAGE");
    await user.selectOptions(screen.getByLabelText("Statement source"), "custodian");
    await user.click(screen.getByRole("checkbox", { name: "Move to the next period automatically" }));
    await user.click(screen.getByRole("button", { name: "Save fetch schedule" }));
    await waitFor(() => expect(screen.getByText("Statement fetch schedule saved")).toBeInTheDocument());
    expect(services.upsertSchedule).toHaveBeenCalledWith(expect.objectContaining({
      scheduleId: "alpaca-daily",
      connectorId: "alpaca-activity",
      cadenceHours: 24,
      enabled: true,
      periodStart: "2026-07-01",
      periodEnd: "2026-07-31",
      rollForward: true,
      sourceKind: "custodian"
    }));

    await user.click(screen.getByRole("button", { name: "Run schedule alpaca-daily" }));
    await waitFor(() => expect(screen.getByText("Scheduled statement imported")).toBeInTheDocument());
    expect(screen.getByRole("link", { name: /Open reconciliation queue/ })).toHaveAttribute(
      "href",
      "/accounting/reconciliation/match?runId=stmt-run-99"
    );

    await user.click(screen.getByRole("button", { name: "Delete schedule alpaca-daily" }));
    expect(services.deleteSchedule).not.toHaveBeenCalled();
    expect(screen.getByRole("status", { name: "Schedule deletion confirmation" })).toHaveTextContent("Delete confirmation pending for alpaca-daily.");

    await user.click(screen.getByRole("button", {
      name: "Confirm delete schedule alpaca-daily. This permanently removes the fetch schedule."
    }));
    await waitFor(() => expect(screen.queryByRole("table", { name: "Statement fetch schedules" })).not.toBeInTheDocument());
    expect(services.deleteSchedule).toHaveBeenCalledWith("alpaca-daily");
  });

  it("disarms a pending schedule delete when a different schedule is targeted", async () => {
    const user = userEvent.setup();
    const secondSchedule: StatementFetchSchedule = {
      ...schedule,
      scheduleId: "alpaca-monthly",
      cadenceHours: 720
    };
    const services = makeServices();
    services.listSchedules = vi.fn(async () => [schedule, secondSchedule]);
    renderWithRouter(
      <StatementFetchPanel accounts={accounts} connectors={connectors} profiles={profiles} services={services} />,
      { initialEntries: ["/accounting/statement-import"] }
    );

    await waitFor(() => expect(screen.getByRole("table", { name: "Statement fetch schedules" })).toBeInTheDocument());
    await user.click(screen.getByRole("button", { name: "Delete schedule alpaca-daily" }));
    expect(services.deleteSchedule).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Delete schedule alpaca-monthly" }));
    expect(services.deleteSchedule).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Delete schedule alpaca-daily" })).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Schedule deletion confirmation" })).toHaveTextContent("Delete confirmation pending for alpaca-monthly.");

    await user.click(screen.getByRole("button", {
      name: "Confirm delete schedule alpaca-monthly. This permanently removes the fetch schedule."
    }));
    await waitFor(() => expect(services.deleteSchedule).toHaveBeenCalledWith("alpaca-monthly"));
    expect(services.deleteSchedule).toHaveBeenCalledTimes(1);
  });

  describe("fund narrowing", () => {
    const structure = collectScopeStructureOptions({
      entities: [{ entityId: "E-A", name: "Entity A" }, { entityId: "E-B", name: "Entity B" }],
      funds: [{ fundId: "F-1", name: "Fund One", entityIds: ["E-A"] }, { fundId: "F-2", name: "Fund Two", entityIds: ["E-B"] }],
      accounts: [
        { accountId: "FUND-ALPHA-BROKERAGE", displayName: "Fund one brokerage", fundId: "F-1", entityId: "E-A" },
        { accountId: "FUND-BETA-BROKERAGE", displayName: "Fund two brokerage", fundId: "F-2", entityId: "E-B" }
      ]
    });
    const otherFund: StatementFetchSchedule = { ...schedule, scheduleId: "beta-daily", fundAccountId: "FUND-BETA-BROKERAGE" };
    const unfiled: StatementFetchSchedule = { ...schedule, scheduleId: "unfiled-daily", fundAccountId: "UNFILED-ACCOUNT" };
    const renderWithFundScope = (value: FundScopeNarrowingContextValue) => {
      const services = makeServices();
      services.listSchedules = vi.fn(async () => [schedule, otherFund, unfiled]);
      return renderWithRouter(
        <FundScopeNarrowingProvider value={value}>
          <StatementFetchPanel accounts={accounts} connectors={connectors} profiles={profiles} services={services} />
        </FundScopeNarrowingProvider>,
        { initialEntries: ["/accounting/statement-import"] }
      );
    };

    it("lists only the chosen entity's schedules and counts the ones with no recorded entity", async () => {
      renderWithFundScope({ structure, loading: false, entityId: "E-A", fundId: null, names: { entityId: "Entity A" } });

      const table = await screen.findByRole("table", { name: "Statement fetch schedules" });
      await waitFor(() => expect(screen.getByRole("status", { name: "Statement fetch schedules fund scope" })).toHaveTextContent(
        "Narrowed to entity Entity A: showing 1 of 3 statement fetch schedules. 1 with no recorded entity not shown."
      ));
      expect(within(table).getByText("alpaca-daily")).toBeInTheDocument();
      expect(within(table).queryByText("beta-daily")).not.toBeInTheDocument();
      expect(within(table).queryByText("unfiled-daily")).not.toBeInTheDocument();
    });

    it("lists every schedule, with an honest note, when the organization graph is unavailable", async () => {
      renderWithFundScope({ structure: UNAVAILABLE_SCOPE_STRUCTURE, loading: false, entityId: null, fundId: "F-1", names: { fundId: "F-1" } });

      const table = await screen.findByRole("table", { name: "Statement fetch schedules" });
      await waitFor(() => expect(within(table).getByText("unfiled-daily")).toBeInTheDocument());
      expect(within(table).getByText("alpaca-daily")).toBeInTheDocument();
      expect(within(table).getByText("beta-daily")).toBeInTheDocument();
      expect(screen.getByRole("status", { name: "Statement fetch schedules fund scope" })).toHaveTextContent(
        "Not narrowed by entity or fund: the organization structure could not be loaded, so all authorized statement fetch schedules are shown."
      );
    });
  });
});
