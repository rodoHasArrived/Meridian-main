import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { FamilyOfficeScreen } from "./family-office-screen";
import { PrivateCapitalLifecyclePanel } from "@/features/private-capital-lifecycle/private-capital-lifecycle-panel";
import { buildFamilyOfficeOverviewFixture, FAMILY_OFFICE_FIXTURE_IDS as ids } from "./family-office-screen.mapper.test-fixture";
import { mapFamilyOfficeOverview } from "./family-office-screen.mapper";
import { buildFamilyOfficeScreenViewModel } from "./family-office-screen.view-model";
import type { privateCapitalApi } from "@/features/private-capital-lifecycle/private-capital-records.api";
import type { PrivateCapitalRecords } from "@/types/private-capital.types";

vi.mock("@/features/private-capital-lifecycle/private-capital-records.api", () => ({ privateCapitalApi: {
  records: vi.fn().mockResolvedValue({ commitments: [], snapshots: [], generatedAt: "2026-11-12T00:00:00Z", canManage: false }),
  choices: vi.fn(), register: vi.fn(), preview: vi.fn(), accept: vi.fn()
} }));
afterEach(() => { window.history.replaceState({}, "", "/"); });

function relationshipFixture() {
  const overview = buildFamilyOfficeOverviewFixture();
  overview.ownershipGraph.edges = [
    { edgeId: "legal-trust", sourceNodeId: ids.root, targetNodeId: ids.trust, relationshipType: "Owns", ownershipPercent: 60.125, effectiveFrom: "2026-01-01", effectiveTo: "2027-01-01", sourceDocumentId: "trust-deed-v2" },
    { edgeId: "control-llc", sourceNodeId: ids.root, targetNodeId: ids.llc, relationshipType: "Controls", ownershipPercent: null }
  ];
  return overview;
}

describe("family office retained relationship evidence", () => {
  it("preserves main lifecycle/activity contracts and unrounded legal relationship metadata", () => {
    const overview = relationshipFixture();
    const mapped = mapFamilyOfficeOverview(overview)!;
    const vm = buildFamilyOfficeScreenViewModel(ids.trust, mapped);
    expect(mapped.ownershipGraph).toEqual(overview.ownershipGraph);
    expect(mapped.capitalLifecycle?.commitments).toEqual(overview.capitalCommitments);
    expect(mapped.capitalLifecycle?.activities).toEqual(overview.recentCapitalActivity);
    expect(mapped.ownershipSource?.publicAssets).toEqual(overview.publicAssets);
    expect(vm.ownershipGraph.edges.find(edge => edge.id === "legal-trust")).toMatchObject({ relationshipType: "Owns", ownershipPercent: 60.125, effectiveFrom: "2026-01-01", effectiveTo: "2027-01-01", sourceDocumentId: "trust-deed-v2" });
    expect(vm.ownershipGraph.edges.find(edge => edge.id === "legal-trust")?.label).toContain("60.125%");
    expect(vm.ownershipGraph.edges.filter(edge => edge.relationshipType === "Owns")).toHaveLength(1);
  });

  it("keeps root denomination and structure date independent while withholding mixed-currency child aggregates", async () => {
    const user = userEvent.setup();
    const overview = relationshipFixture();
    overview.baseCurrency = "USD";
    overview.balanceSheet.baseCurrency = "EUR";
    overview.ownershipGraph.asOfDate = "2025-12-31";
    overview.accounts[0].currency = "GBP";
    overview.accounts[1].currency = "JPY";
    overview.ownershipGraph.nodes[1].currency = "GBP";
    const mapped = mapFamilyOfficeOverview(overview)!;
    const vm = buildFamilyOfficeScreenViewModel(ids.trust, mapped);
    expect(vm.ownershipGraph.nodes.find(node => node.id === ids.root)?.value).toBe("85,000,000.00 EUR");
    expect(vm.ownershipGraph.nodes.find(node => node.id === ids.trust)?.value).toBe("See source evidence");
    renderWithRouter(<FamilyOfficeScreen entityStructure={mapped} />);
    expect(screen.getByRole("region", { name: "Selected ownership detail" })).toHaveTextContent("85,000,000.00 EUR");
    expect(screen.getByTestId("family-office-relationship-evidence")).toHaveTextContent("Relationships as of 2025-12-31");
    const graph = screen.getByRole("group", { name: "Family office ownership graph" });
    await user.click(within(graph).getByRole("button", { name: "Inspect ownership node Ridgeline Family Trust" }));
    const inspector = screen.getByRole("region", { name: "Selected ownership detail" });
    expect(inspector).toHaveTextContent("Node currency: GBP");
    expect(inspector).toHaveTextContent("See source evidence");
    expect(inspector).not.toHaveTextContent("$");
    expect(inspector).not.toHaveTextContent("57,000,000");
    overview.balanceSheet.baseCurrency = "";
    overview.ownershipGraph.asOfDate = "";
    const missing = buildFamilyOfficeScreenViewModel(null, mapFamilyOfficeOverview(overview));
    expect(missing.ownershipGraph.nodes.find(node => node.id === ids.root)?.value).toBe("See source evidence");
    expect(missing.ownershipGraph.asOfDate).toBeNull();
  });

  it("keeps source references for missing endpoints and nonownership links in the workbench across graph/table modes", async () => {
    const user = userEvent.setup();
    const overview = relationshipFixture();
    overview.ownershipGraph.edges.push({ edgeId: "missing", sourceNodeId: ids.trust, targetNodeId: "node-not-returned", relationshipType: "Owns" });
    renderWithRouter(<FamilyOfficeScreen entityStructure={mapFamilyOfficeOverview(overview)} />);
    const table = screen.getByRole("table", { name: "Recorded ownership relationships" });
    expect(table).toHaveTextContent("Target endpoint not returned");
    expect(table).not.toHaveTextContent("node-not-returned");
    expect(table).not.toHaveTextContent("legal-trust");
    expect(table).toHaveTextContent("60.125%");
    expect(table).toHaveTextContent("2026-01-01");
    expect(table).toHaveTextContent("Not a legal ownership percentage");
    const evidence = screen.getByTestId("family-office-relationship-evidence");
    await user.click(within(evidence).getByText("Columns", { selector: "summary" }));
    await user.click(within(evidence).getByRole("checkbox", { name: "Target node ID" }));
    await user.click(within(evidence).getByRole("checkbox", { name: "Relationship ID" }));
    expect(screen.getByRole("table", { name: "Recorded ownership relationships" })).toHaveTextContent("node-not-returned");
    expect(screen.getByRole("table", { name: "Recorded ownership relationships" })).toHaveTextContent("legal-trust");
    await user.click(screen.getByRole("button", { name: "Show ownership table fallback" }));
    expect(screen.getByRole("table", { name: "Recorded ownership relationships" })).toHaveTextContent("Controls");
    expect(screen.getByRole("table", { name: "Family office ownership relationship table" })).toBeInTheDocument();
  });
});

function capitalClient(): typeof privateCapitalApi {
  const evidence = { vaultId: "vault", documentId: "doc", contentHash: "a".repeat(64) };
  const commitments = [
    { commitmentId: "usd", holderEntityId: "holder", vehicleSecurityId: "pe", vehicleName: "US PE Fund", strategy: "Private equity", vintageYear: 2024, currency: "USD", sourceReference: "statement", evidence, createdAt: "2026-11-01T00:00:00Z", createdBy: "operator" },
    { commitmentId: "eur", holderEntityId: "holder", vehicleSecurityId: "credit", vehicleName: "Euro Credit II", strategy: "Credit", vintageYear: null, currency: "EUR", sourceReference: "statement", evidence, createdAt: "2026-11-01T00:00:00Z", createdBy: "operator" }
  ];
  const data: PrivateCapitalRecords = { commitments, generatedAt: "2026-11-12T00:00:00Z", canManage: false,
    snapshots: commitments.map(record => ({ snapshotId: `snapshot:${record.commitmentId}`, commitmentId: record.commitmentId,
      asOfDate: "2026-09-30", navValuationDate: null, commitmentAmount: "1000000.000000000001", calledAmount: "600000", unfundedAmount: "500000", cumulativeDistributions: "200000", navAmount: "0", sourceReference: "statement", evidence, recordedAt: "2026-11-01T00:00:00Z", recordedBy: "operator" })) };
  return { records: vi.fn().mockResolvedValue(data), choices: vi.fn(), register: vi.fn(), preview: vi.fn(), accept: vi.fn() };
}

describe("private-capital retained record filters", () => {
  it("combines filters without changing selected evidence, financial strings or mutation state", async () => {
    const user = userEvent.setup();
    const api = capitalClient();
    renderWithRouter(<PrivateCapitalLifecyclePanel api={api} />);
    const table = await screen.findByRole("table", { name: "Private-capital lifecycle USD" });
    expect(table).toHaveTextContent("1,000,000.000000000001");
    await user.click(within(table).getByRole("button", { name: "US PE Fund" }));
    await user.selectOptions(screen.getByRole("combobox", { name: "Currency" }), "EUR");
    expect(screen.queryByRole("table", { name: "Private-capital lifecycle USD" })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Selected commitment evidence" })).toHaveTextContent("Selected commitment is outside these filters");
    await user.selectOptions(screen.getByRole("combobox", { name: "Strategy" }), "Private equity");
    expect(screen.getByText(/No retained commitments match these filters/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Clear capital filters" }));
    await user.selectOptions(screen.getByRole("combobox", { name: "Vintage" }), "Vintage unavailable");
    expect(screen.getByRole("table", { name: "Private-capital lifecycle EUR" })).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Private-capital lifecycle USD" })).not.toBeInTheDocument();
    expect(api.records).toHaveBeenCalledTimes(1);
    expect(api.register).not.toHaveBeenCalled();
    expect(api.preview).not.toHaveBeenCalled();
    expect(api.accept).not.toHaveBeenCalled();
  });

  it("restores explicit filters on browser history events without fabricating records", async () => {
    const user = userEvent.setup();
    renderWithRouter(<PrivateCapitalLifecyclePanel api={capitalClient()} />);
    await screen.findByRole("table", { name: "Private-capital lifecycle EUR" });
    await user.selectOptions(screen.getByRole("combobox", { name: "Currency" }), "USD");
    window.history.replaceState({}, "", "/?pcCurrency=EUR&pcStrategy=Credit");
    window.dispatchEvent(new PopStateEvent("popstate"));
    expect(await screen.findByRole("table", { name: "Private-capital lifecycle EUR" })).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Private-capital lifecycle USD" })).not.toBeInTheDocument();
  });
});
