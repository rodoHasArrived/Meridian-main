import { describe, expect, it } from "vitest";
import { mapFamilyOfficeOverview } from "@/screens/family-office-screen.mapper";
import {
  FAMILY_OFFICE_FIXTURE_IDS,
  buildFamilyOfficeOverviewFixture,
  coverage
} from "@/screens/family-office-screen.mapper.test-fixture";
import { buildFamilyOfficeScreenViewModel, describeAccountCoverage } from "@/screens/family-office-screen.view-model";

describe("mapFamilyOfficeOverview", () => {
  it("keeps the not-connected state when the server reports no family structure", () => {
    expect(mapFamilyOfficeOverview(null)).toBeNull();
    expect(mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture({ entities: [] }))).toBeNull();
  });

  it("takes consolidated figures from the server balance sheet rather than re-adding the parts", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());
    const root = structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.root);

    // Account equity plus private marks sums to 79M; the balance sheet reports 85M net worth
    // because it also carries holdings the account list does not. The server number wins.
    expect(root?.netWorth).toBe(85_000_000);
    expect(root?.cash).toBe(9_500_000);
    expect(root?.liabilities).toBe(7_000_000);
    expect(root?.unfundedCommitments).toBe(4_250_000);
    expect(root?.reconciliationBreakCount).toBe(3);
  });

  it("rolls child accounts, marks, and commitments up to the entity that owns them", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());
    const trust = structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.trust);
    const llc = structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc);

    expect(trust?.cash).toBe(4_500_000);
    expect(trust?.privateAssetValue).toBe(26_000_000);
    expect(trust?.netWorth).toBe(57_000_000);
    expect(trust?.unfundedCommitments).toBe(4_250_000);
    expect(trust?.reconciliationBreakCount).toBe(0);

    expect(llc?.cash).toBe(5_000_000);
    expect(llc?.privateAssetValue).toBe(0);
    expect(llc?.reconciliationBreakCount).toBe(1);
  });

  it("reports a missing ownership percentage as unmapped instead of zero", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());
    const llc = structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc);
    expect(llc?.ownershipPercent).toBeNull();

    const vm = buildFamilyOfficeScreenViewModel(FAMILY_OFFICE_FIXTURE_IDS.llc, structure);
    expect(vm.ownershipGraph.nodes.find((node) => node.id === FAMILY_OFFICE_FIXTURE_IDS.llc)?.percentage)
      .toBe("See relationships");
  });

  it("counts only the private values the server counted", () => {
    const overview = buildFamilyOfficeOverviewFixture();
    const asset = overview.privateAssets[0];
    const structure = mapFamilyOfficeOverview({ ...overview, privateAssets: [
      { ...asset, privateAssetId: "current", valuationState: "Current", currentValue: 10 },
      { ...asset, privateAssetId: "euro", valuationState: "Current", currentValue: 20, currency: "EUR", isInTotal: false },
      { ...asset, privateAssetId: "unknown", valuationState: "NoValuation", currentValue: 0, isInTotal: false }
    ] });

    expect(structure?.privateAssets.map((row) => [row.valuationStatus, row.value, row.otherCurrencyValue?.amount])).toEqual([
      ["current", 10, undefined], ["current", 0, 20], ["missing-evidence", 0, undefined]
    ]);
    const nodes = buildFamilyOfficeScreenViewModel("euro", structure).ownershipGraph.nodes;
    expect(nodes.find((node) => node.id === "euro")?.value).toBe("EUR 20");
    expect(nodes.find((node) => node.id === "unknown")?.value).toBe("Value needs evidence");
  });

  it("escalates a private mark past its age limit", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());

    expect(structure?.privateAssets).toEqual([
      expect.objectContaining({ assetId: "private-fund-vii", valuationStatus: "stale" })
    ]);
    expect(structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.trust)
      ?.staleValuationWarningCount).toBe(1);
  });

  it("rolls the public asset register up into asset-class exposures, largest first", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());

    expect(structure?.assetClassExposures).toEqual([
      { assetClass: "Public equity", value: 30_000_000 },
      { assetClass: "Fixed income", value: 20_000_000 }
    ]);
  });

  it("keeps balances in another currency out of base-currency figures and names them", () => {
    const overview = buildFamilyOfficeOverviewFixture();
    const structure = mapFamilyOfficeOverview({
      ...overview,
      accounts: overview.accounts.map((account) =>
        account.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc ? { ...account, currency: "EUR" } : account),
      balanceSheet: {
        ...overview.balanceSheet,
        otherCurrencyBalances: [{
          currency: "EUR", accountCount: 1, cashAndEquivalents: 5_000_000, marketableSecurities: 22_000_000,
          accruedIncome: 0, liabilities: 1_000_000
        }]
      }
    });

    expect(structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc)?.cash).toBe(0);
    const netWorth = buildFamilyOfficeScreenViewModel(null, structure).panels
      .find((panel) => panel.id === "total-family-net-worth");
    expect(netWorth?.tone).toBe("warning");
    // 5,000,000 + 22,000,000 - 1,000,000
    expect(netWorth?.detail).toContain("Covers USD only; not converted or included: 26,000,000.00 EUR.");
    expect(buildFamilyOfficeScreenViewModel(null, structure).panels.find((panel) => panel.id === "cash-and-liabilities")?.detail)
      .toContain("5,000,000.00 EUR cash and 1,000,000.00 EUR liabilities");
  });

  it("states how many accounts the total covers beside the total", () => {
    const structure = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture());
    const netWorth = buildFamilyOfficeScreenViewModel(null, structure).panels.find((panel) => panel.id === "total-family-net-worth");

    expect(netWorth?.detail).toContain("2 of 3 accounts included in the total (1 out of date).");
    expect(netWorth?.tone).toBe("warning");
    expect(describeAccountCoverage([])).toBe("No accounts are linked yet.");
    expect(describeAccountCoverage([coverage("a", null, "Included", true)])).toBe("1 of 1 account included in the total.");
    expect(describeAccountCoverage([coverage("a", null, "Included", true), coverage("b", null, "Paper", false)]))
      .toBe("1 of 1 account included in the total. 1 paper account not counted.");

    // A host without coverage makes no claim about it.
    const older = mapFamilyOfficeOverview(buildFamilyOfficeOverviewFixture({ accountCoverage: undefined }));
    expect(buildFamilyOfficeScreenViewModel(null, older).panels[0].detail).not.toContain("accounts included");
  });

  it.each(["DuplicateLink", "Paper"])("leaves %s accounts out of entity roll-ups and exposures", (state) => {
    const overview = buildFamilyOfficeOverviewFixture();
    const structure = mapFamilyOfficeOverview({
      ...overview,
      accountCoverage: [coverage("account-llc", FAMILY_OFFICE_FIXTURE_IDS.llc, state, false)],
      publicAssets: overview.publicAssets.map((asset) =>
        asset.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc ? { ...asset, accountId: "account-llc" } : asset)
    });

    expect(structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.llc)?.cash).toBe(0);
    expect(structure?.assetClassExposures).toEqual([{ assetClass: "Public equity", value: 28_000_000 }]);
  });

  it("lists every holding but gives an account with several one ownership-map entry", () => {
    const overview = buildFamilyOfficeOverviewFixture();
    const [first, second, third] = overview.publicAssets;
    const structure = mapFamilyOfficeOverview({
      ...overview,
      publicAssets: [
        { ...first, accountId: "account-llc", entityId: FAMILY_OFFICE_FIXTURE_IDS.llc },
        { ...second, accountId: "account-llc", marketValue: null },
        { ...third, accountId: "account-trust" }
      ]
    });

    expect(structure?.holdings).toHaveLength(3);
    expect(structure?.publicAssets?.map((asset) => [asset.assetId, asset.displayName, asset.marketValue])).toEqual([
      ["account-holdings:account-llc", "account-llc custody: 2 holdings", 17_000_000],
      ["asset-equity-llc", third.displayName, 2_000_000]
    ]);
    // An unknown value adds nothing to its asset class.
    expect(structure?.assetClassExposures).toContainEqual({ assetClass: "Fixed income", value: 0 });
  });

  it("synthesizes a consolidated root when the graph exposes no family-office entity", () => {
    const overview = buildFamilyOfficeOverviewFixture();
    const structure = mapFamilyOfficeOverview({
      ...overview,
      entities: overview.entities.filter((entity) => entity.entityId !== FAMILY_OFFICE_FIXTURE_IDS.root)
    });
    const root = structure?.entities.find((entity) => entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.root);

    expect(root).toMatchObject({ displayName: "Ridgeline Family Office", netWorth: 85_000_000, liabilities: 7_000_000 });
    expect(structure?.entities).toHaveLength(3);
    // Counted once from the asset register — summing per-entity counts would double
    // count, because each entity's count already includes its descendants.
    expect(root?.staleValuationWarningCount).toBe(1);
  });

  it("terminates on a cyclic ownership link instead of recursing forever", () => {
    const overview = buildFamilyOfficeOverviewFixture();
    const structure = mapFamilyOfficeOverview({
      ...overview,
      entities: overview.entities.map((entity) =>
        entity.entityId === FAMILY_OFFICE_FIXTURE_IDS.root
          ? { ...entity, parentEntityId: FAMILY_OFFICE_FIXTURE_IDS.trust }
          : entity)
    });

    expect(structure?.entities).toHaveLength(3);
  });
});
