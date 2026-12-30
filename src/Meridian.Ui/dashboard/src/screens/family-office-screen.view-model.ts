import type { FamilyAccountCoverage, FamilyCurrencyBalance, FamilyOwnershipGraph, FamilyAssetSummary, PrivateAssetSummary, CapitalCommitment, CapitalActivity } from "@/types/family-office.types";
import { formatCurrencyAmount, formatNumber, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

export type FamilyOfficeTone = "default" | "success" | "warning" | "danger";
/**
 * Entity taxonomy exactly as the fund-structure graph reports it (`Trust`, `Fund`,
 * `Account:Custody`, and so on). The value is only grouped and counted, never
 * matched against a fixed set, so the backend vocabulary passes through unmapped
 * rather than being flattened into a client-side approximation.
 */
export type FamilyOfficeEntityType = string;

export interface FamilyOfficeRouteMetadata {
  path: string;
  workspaceLabel: string;
  label: string;
  title: string;
  description: string;
  ariaLabel: string;
  emptyState: string;
  disabledReason: string | null;
}

export interface FamilyOfficePanelViewModel {
  id: string;
  label: string;
  value: string;
  detail: string;
  tone: FamilyOfficeTone;
  emptyState: string;
  ariaLabel: string;
}

export interface FamilyOfficeEntityNode {
  entityId: string;
  displayName: string;
  entityType: FamilyOfficeEntityType;
  parentEntityId: string | null;
  /** Null when the ownership link carries no percentage; rendered as "Unmapped", never as 0%. */
  ownershipPercent: number | null;
  netWorth: number;
  cash: number;
  liabilities: number;
  privateAssetValue: number;
  unfundedCommitments: number;
  reconciliationBreakCount: number;
  staleValuationWarningCount: number;
  detail: string;
}

export interface FamilyOfficeAssetClassExposure {
  assetClass: string;
  value: number;
}

export interface FamilyOfficePrivateAssetSummary {
  assetId: string;
  entityId: string;
  displayName: string;
  assetType: string;
  /** Counted value in the base currency; zero when nothing is counted. */
  value: number;
  otherCurrencyValue?: { amount: number; currency: string };
  valuationStatus: "current" | "stale" | "missing-evidence";
}

export interface FamilyOfficeCommitmentSummary {
  commitmentId: string;
  entityId: string;
  vehicleName: string;
  unfundedAmount: number;
}

export type FamilyOfficeHoldingNode = Pick<FamilyAssetSummary,
  "assetId" | "entityId" | "displayName" | "currency" | "marketValue" | "evidenceCompleteness">;

export interface FamilyOfficeEntityStructure {
  familyOfficeId: string;
  displayName: string;
  baseCurrency: string;
  asOfDate: string;
  entities: FamilyOfficeEntityNode[];
  assetClassExposures: FamilyOfficeAssetClassExposure[];
  privateAssets: FamilyOfficePrivateAssetSummary[];
  commitments: FamilyOfficeCommitmentSummary[];
  ownershipGraph?: FamilyOwnershipGraph;
  /** Ownership-map entries; an account with several positions is one entry. */
  publicAssets?: FamilyOfficeHoldingNode[];
  /** Every position, for the holdings table. */
  holdings?: FamilyAssetSummary[];
  warnings?: string[];
  ownershipSource?: { graph: FamilyOwnershipGraph; publicAssets: FamilyAssetSummary[]; privateAssets: PrivateAssetSummary[] };
  capitalLifecycle?: { commitments: CapitalCommitment[]; activities: CapitalActivity[]; asOfDate: string };
  sourceWarnings?: string[];
  /** The retained household balance and its own denomination, never a child roll-up. */
  consolidatedNetWorth?: { amount: number; currency: string };
  /** One row per visible account; absent when the host does not report coverage. */
  accountCoverage?: FamilyAccountCoverage[];
  /** Balances the household totals leave out because they are held in another currency. */
  otherCurrencyBalances?: FamilyCurrencyBalance[];
}

export interface FamilyOfficeOwnershipNode {
  id: string;
  label: string;
  type: "family" | "entity" | "asset";
  value: string;
  percentage: string;
  detail: string;
  parentId: string | null;
  tone: FamilyOfficeTone;
  rowClassName: string;
  isSelected: boolean;
  expanded: boolean;
  detailPanelId: string;
  selectAriaLabel: string;
  ariaLabel: string;
}

export interface FamilyOfficeOwnershipEdge {
  relationshipType: string;
  ownershipPercent: number | null;
  effectiveFrom?: string | null;
  effectiveTo?: string | null;
  sourceDocumentId?: string | null;
  notes?: string | null;
  id: string;
  fromId: string;
  toId: string;
  label: string;
}

export interface FamilyOfficeOwnershipGraphViewModel {
  title: string;
  description: string;
  ariaLabel: string;
  keyboardInstructions: string;
  tableFallbackLabel: string;
  graphToggleLabel: string;
  tableToggleLabel: string;
  emptyState: string;
  selectedDetailTitle: string;
  selectedDetailEmptyTitle: string;
  selectedNodeId: string | null;
  selectedNode: FamilyOfficeOwnershipNode | null;
  nodes: FamilyOfficeOwnershipNode[];
  edges: FamilyOfficeOwnershipEdge[];
  asOfDate?: string | null;
}

export interface FamilyOfficeScreenViewModel {
  route: FamilyOfficeRouteMetadata;
  notConnected: boolean;
  emptyActionHref: string;
  emptyActionLabel: string;
  statusChips: Array<{ label: string; value: string }>;
  panels: FamilyOfficePanelViewModel[];
  ownershipGraph: FamilyOfficeOwnershipGraphViewModel;
}

const FAMILY_OFFICE_ROUTE_METADATA: FamilyOfficeRouteMetadata = {
  path: WORKSTATION_ROUTE_CATALOG.portfolioFamilyOffice,
  workspaceLabel: "Portfolio",
  label: "Family office",
  title: "Family Office Portfolio",
  description: "Consolidated entity ownership, liquidity, private assets, commitments, and reconciliation exceptions.",
  ariaLabel: "Family office portfolio route",
  emptyState: "Set up family entities and connect portfolio, accounting, and private-asset sources to begin consolidated review.",
  disabledReason: null
};

export const FAMILY_OFFICE_DEMO_ENTITY_STRUCTURE: FamilyOfficeEntityStructure = {
  familyOfficeId: "family-holdco",
  displayName: "Meridian Family HoldCo",
  baseCurrency: "USD",
  asOfDate: "2026-05-29",
  entities: [
    {
      entityId: "family-holdco",
      displayName: "Meridian Family HoldCo",
      entityType: "family-office",
      parentEntityId: null,
      ownershipPercent: 100,
      netWorth: 128_400_000,
      cash: 14_200_000,
      liabilities: 8_700_000,
      privateAssetValue: 42_600_000,
      unfundedCommitments: 11_400_000,
      reconciliationBreakCount: 7,
      staleValuationWarningCount: 4,
      detail: "Consolidated beneficial ownership across family entities."
    },
    {
      entityId: "alpha-trust",
      displayName: "Alpha Family Trust",
      entityType: "trust",
      parentEntityId: "family-holdco",
      ownershipPercent: 42,
      netWorth: 54_100_000,
      cash: 6_100_000,
      liabilities: 1_300_000,
      privateAssetValue: 31_900_000,
      unfundedCommitments: 11_400_000,
      reconciliationBreakCount: 2,
      staleValuationWarningCount: 1,
      detail: "Public markets, cash reserves, and private fund LP interests."
    },
    {
      entityId: "beta-llc",
      displayName: "Beta Holdings LLC",
      entityType: "llc",
      parentEntityId: "family-holdco",
      ownershipPercent: 30,
      netWorth: 38_700_000,
      cash: 2_700_000,
      liabilities: 4_900_000,
      privateAssetValue: 23_600_000,
      unfundedCommitments: 0,
      reconciliationBreakCount: 3,
      staleValuationWarningCount: 3,
      detail: "Operating-company and real-estate holdings with stale-mark warnings."
    },
    {
      entityId: "gamma-foundation",
      displayName: "Gamma Foundation",
      entityType: "foundation",
      parentEntityId: "family-holdco",
      ownershipPercent: 17,
      netWorth: 21_300_000,
      cash: 2_200_000,
      liabilities: 700_000,
      privateAssetValue: 4_600_000,
      unfundedCommitments: 0,
      reconciliationBreakCount: 0,
      staleValuationWarningCount: 0,
      detail: "Restricted charitable assets and investment policy allocations."
    },
    {
      entityId: "direct-accounts",
      displayName: "Direct Family Accounts",
      entityType: "direct-accounts",
      parentEntityId: "family-holdco",
      ownershipPercent: 11,
      netWorth: 14_300_000,
      cash: 3_200_000,
      liabilities: 1_800_000,
      privateAssetValue: 2_500_000,
      unfundedCommitments: 0,
      reconciliationBreakCount: 2,
      staleValuationWarningCount: 0,
      detail: "Personal brokerage, treasury, and liability accounts."
    }
  ],
  assetClassExposures: [
    { assetClass: "Public equity", value: 24_800_000 },
    { assetClass: "Fixed income", value: 18_100_000 },
    { assetClass: "Cash", value: 14_200_000 },
    { assetClass: "Real estate", value: 23_600_000 },
    { assetClass: "Venture", value: 12_400_000 },
    { assetClass: "Private credit", value: 9_600_000 },
    { assetClass: "Operating assets", value: 7_100_000 },
    { assetClass: "Collectibles", value: 3_200_000 },
    { assetClass: "Alternatives", value: 15_400_000 }
  ],
  privateAssets: [
    { assetId: "private-funds", entityId: "alpha-trust", displayName: "Private fund sleeve", assetType: "Private funds", value: 31_900_000, valuationStatus: "missing-evidence" },
    { assetId: "real-estate", entityId: "beta-llc", displayName: "Real estate sleeve", assetType: "Real estate", value: 23_600_000, valuationStatus: "stale" },
    { assetId: "operating-assets", entityId: "gamma-foundation", displayName: "Operating asset sleeve", assetType: "Operating assets", value: 4_600_000, valuationStatus: "current" },
    { assetId: "direct-collectibles", entityId: "direct-accounts", displayName: "Collectibles sleeve", assetType: "Collectibles", value: 2_500_000, valuationStatus: "current" }
  ],
  commitments: [
    { commitmentId: "alpha-pe-2026", entityId: "alpha-trust", vehicleName: "Alpha PE Fund VII", unfundedAmount: 8_600_000 },
    { commitmentId: "alpha-credit-2025", entityId: "alpha-trust", vehicleName: "Alpha Private Credit II", unfundedAmount: 2_800_000 }
  ]
};

export function buildFamilyOfficeScreenViewModel(
  selectedNodeId: string | null = null,
  entityStructure: FamilyOfficeEntityStructure | null = null
): FamilyOfficeScreenViewModel {
  if (!entityStructure) {
    return buildNotConnectedFamilyOfficeScreenViewModel();
  }

  const baseNodes = buildOwnershipNodes(entityStructure);
  const stableSelectedNodeId = selectedNodeId === null ? baseNodes[0]?.id ?? null
    : baseNodes.some((node) => node.id === selectedNodeId) ? selectedNodeId : null;
  const detailPanelId = "family-office-ownership-detail";
  const nodes = baseNodes.map((node) => {
    const selected = node.id === stableSelectedNodeId;
    return {
      ...node,
      rowClassName: ownershipToneRowClassName(node.tone),
      isSelected: selected,
      expanded: selected,
      detailPanelId,
      selectAriaLabel: `Inspect ownership node ${node.label}`,
      ariaLabel: `${node.label}, ${node.type}, value ${node.value}, relationship percentage ${node.percentage}. ${node.detail}`
    };
  });
  const selectedNode = nodes.find((node) => node.id === stableSelectedNodeId) ?? null;

  return {
    route: FAMILY_OFFICE_ROUTE_METADATA,
    notConnected: false,
    emptyActionHref: "/accounting/entity-setup",
    emptyActionLabel: "Set up family entities",
    statusChips: [
      { label: "Source", value: entityStructure.displayName },
      { label: "As of", value: entityStructure.asOfDate }
    ],
    panels: buildFamilyOfficePanels(entityStructure),
    ownershipGraph: {
      title: "Ownership graph",
      description: `${entityStructure.ownershipGraph?.asOfDate ? `Ownership structure as of ${entityStructure.ownershipGraph.asOfDate}.` : "Retained relationships; the ownership structure date was not supplied."} Solid arrows indicate legal ownership; dashed arrows show other relationships and asset associations. Percentages describe individual links, not economic exposure.`,
      ariaLabel: "Family office ownership graph",
      keyboardInstructions: "Use Arrow keys, Home, and End to move between ownership nodes. Press Enter or Space to inspect the focused node. Use the table view for a dense accessible fallback.",
      tableFallbackLabel: "Family office ownership table fallback",
      graphToggleLabel: "Show ownership graph",
      tableToggleLabel: "Show ownership table fallback",
      emptyState: "No ownership graph data is available yet. Map entities and beneficial owners before graph review.",
      selectedDetailTitle: "Selected ownership detail",
      selectedDetailEmptyTitle: "No ownership node selected",
      selectedNodeId: stableSelectedNodeId,
      selectedNode,
      nodes,
      asOfDate: entityStructure.ownershipGraph?.asOfDate || null,
      edges: buildOwnershipEdges(entityStructure)
    }
  };
}

export function selectAdjacentFamilyOfficeNode(
  currentNodeId: string | null,
  direction: "next" | "previous" | "first" | "last",
  entityStructure: FamilyOfficeEntityStructure | null = null
): string | null {
  if (!entityStructure) {
    return null;
  }

  const nodeOrder = buildOwnershipNodes(entityStructure).map((node) => node.id);
  if (nodeOrder.length === 0) {
    return null;
  }

  const currentIndex = nodeOrder.findIndex((nodeId) => nodeId === currentNodeId);
  const safeIndex = currentIndex >= 0 ? currentIndex : 0;

  switch (direction) {
    case "first":
      return nodeOrder[0];
    case "last":
      return nodeOrder[nodeOrder.length - 1];
    case "previous":
      return nodeOrder[Math.max(0, safeIndex - 1)];
    case "next":
      return nodeOrder[Math.min(nodeOrder.length - 1, safeIndex + 1)];
  }
}

function buildNotConnectedFamilyOfficeScreenViewModel(): FamilyOfficeScreenViewModel {
  return {
    route: {
      ...FAMILY_OFFICE_ROUTE_METADATA,
      disabledReason: FAMILY_OFFICE_ROUTE_METADATA.emptyState
    },
    notConnected: true,
    emptyActionHref: "/accounting/entity-setup",
    emptyActionLabel: "Set up family entities",
    statusChips: [
      { label: "Source", value: "Not connected" },
      { label: "As of", value: VALUE_STATE_LABELS.unavailable }
    ],
    panels: [],
    ownershipGraph: {
      title: "Ownership graph",
      description: "Connect entity setup before using household ownership graph review.",
      ariaLabel: "Family office ownership graph",
      keyboardInstructions: "Ownership graph controls become available after entity setup is connected.",
      tableFallbackLabel: "Family office ownership table fallback",
      graphToggleLabel: "Show ownership graph",
      tableToggleLabel: "Show ownership table fallback",
      emptyState: "No family-office entity setup is connected.",
      selectedDetailTitle: "Selected ownership detail",
      selectedDetailEmptyTitle: "No ownership node selected",
      selectedNodeId: null,
      selectedNode: null,
      nodes: [],
      edges: []
    }
  };
}

function buildFamilyOfficePanels(entityStructure: FamilyOfficeEntityStructure): FamilyOfficePanelViewModel[] {
  const root = entityStructure.entities.find((entity) => entity.entityId === entityStructure.familyOfficeId) ?? entityStructure.entities[0] ?? null;
  const totalNetWorth = root?.netWorth ?? sum(entityStructure.entities.map((entity) => entity.netWorth));
  const totalCash = root?.cash ?? sum(entityStructure.entities.map((entity) => entity.cash));
  const totalLiabilities = root?.liabilities ?? sum(entityStructure.entities.map((entity) => entity.liabilities));
  const privateAssetValue = root?.privateAssetValue ?? sum(entityStructure.privateAssets.map((asset) => asset.value));
  const unfundedCommitments = root?.unfundedCommitments ?? sum(entityStructure.commitments.map((commitment) => commitment.unfundedAmount));
  const breakCount = root?.reconciliationBreakCount ?? sum(entityStructure.entities.map((entity) => entity.reconciliationBreakCount));
  const staleWarningCount = root?.staleValuationWarningCount
    ?? entityStructure.privateAssets.filter((asset) => asset.valuationStatus !== "current").length;
  const otherCurrencyNote = describeOtherCurrencies(entityStructure, (balance) =>
    formatOtherCurrency(balance.cashAndEquivalents + balance.marketableSecurities + balance.accruedIncome - balance.liabilities, balance));
  const otherCashNote = describeOtherCurrencies(entityStructure, (balance) =>
    `${formatOtherCurrency(balance.cashAndEquivalents, balance)} cash and ${formatOtherCurrency(balance.liabilities, balance)} liabilities`);
  const coverage = entityStructure.accountCoverage;
  const coverageNote = coverage ? ` ${describeAccountCoverage(coverage)}` : "";
  const coverageNeedsReview = coverage?.some((row) => row.state !== "Included" && row.state !== "Paper") ?? false;
  const entityKinds = uniqueCount(entityStructure.entities.map((entity) => entity.entityType));

  const panels: Omit<FamilyOfficePanelViewModel, "ariaLabel">[] = [
    {
      id: "total-family-net-worth",
      label: "Total family net worth",
      value: formatCurrencyAmount(totalNetWorth, entityStructure.baseCurrency, { compact: true }),
      detail: `Consolidated ${entityStructure.displayName} NAV after liabilities and unfunded commitments as of ${entityStructure.asOfDate}.${coverageNote}${otherCurrencyNote}`,
      tone: otherCurrencyNote || coverageNeedsReview ? "warning" : "success",
      emptyState: "No household NAV feed has been connected."
    },
    {
      id: "entity-breakdown",
      label: "Entity breakdown",
      value: formatCountLabel(entityStructure.entities.length, "entity", "entities"),
      detail: `${formatCountLabel(entityKinds, "entity type", "entity types")} across trusts, holding companies, operating LLCs, foundations, and direct accounts mapped to beneficial owners.`,
      tone: entityStructure.entities.length > 0 ? "default" : "warning",
      emptyState: "No ownership entities have been mapped."
    },
    {
      id: "asset-class-breakdown",
      label: "Asset-class breakdown",
      value: formatCountLabel(entityStructure.assetClassExposures.length, "class", "classes"),
      detail: entityStructure.assetClassExposures.map((exposure) => exposure.assetClass).join(", ") || "No asset-class taxonomy is available.",
      tone: entityStructure.assetClassExposures.length > 0 ? "default" : "warning",
      emptyState: "No asset-class taxonomy is available."
    },
    {
      id: "cash-and-liabilities",
      label: "Cash and liabilities",
      value: `${formatCurrencyAmount(totalCash, entityStructure.baseCurrency, { compact: true })} / ${formatCurrencyAmount(totalLiabilities, entityStructure.baseCurrency, { compact: true })}`,
      detail: `Available cash and short-term liabilities across custody, treasury, and operating accounts.${otherCashNote}`,
      tone: totalLiabilities > 0 || otherCashNote ? "warning" : "success",
      emptyState: "Cash and liability ledgers have not been reconciled."
    },
    {
      id: "private-assets",
      label: "Private assets",
      value: formatCurrencyAmount(privateAssetValue, entityStructure.baseCurrency, { compact: true }),
      detail: `${formatCountLabel(entityStructure.privateAssets.length, "private asset")} tied to the entity structure. Only documented values are counted.`,
      tone: staleWarningCount > 0 ? "warning" : "success",
      emptyState: "No private asset register is available."
    },
    {
      id: "unfunded-commitments",
      label: "Unfunded commitments",
      value: formatCurrencyAmount(unfundedCommitments, entityStructure.baseCurrency, { compact: true }),
      detail: `${formatCountLabel(entityStructure.commitments.length, "capital commitment")} across private funds and direct investment side letters.`,
      tone: unfundedCommitments > 0 ? "danger" : "success",
      emptyState: "Commitment schedule is unavailable."
    },
    {
      id: "unresolved-reconciliation-breaks",
      label: "Unresolved reconciliation breaks",
      value: formatCountLabel(breakCount, "break"),
      detail: "Custody, capital-call, and private valuation differences requiring operator resolution.",
      tone: breakCount > 0 ? "danger" : "success",
      emptyState: "No reconciliation queue has loaded."
    },
    {
      id: "stale-valuation-warnings",
      label: "Stale valuation warnings",
      value: formatCountLabel(staleWarningCount, "warning"),
      detail: "Private assets with no documented value, or a value more than 100 days old.",
      tone: staleWarningCount > 0 ? "warning" : "success",
      emptyState: "No stale valuation policy data has loaded."
    }
  ];

  return panels.map((panel) => ({
    ...panel,
    ariaLabel: `${panel.label}: ${panel.value}. ${panel.detail}`
  }));
}

function buildOwnershipNodes(entityStructure: FamilyOfficeEntityStructure): Array<Omit<FamilyOfficeOwnershipNode, "rowClassName" | "isSelected" | "expanded" | "detailPanelId" | "selectAriaLabel" | "ariaLabel">> {
  const source = entityStructure.ownershipGraph?.nodes;
  const entities = source ? source.map((node) => ({
    id: node.nodeId, label: node.displayName,
    type: (node.entityId ?? node.nodeId) === entityStructure.familyOfficeId ? "family" as const : "entity" as const,
    value: (node.entityId ?? node.nodeId) === entityStructure.familyOfficeId
      ? recordedHouseholdValue(entityStructure.consolidatedNetWorth) : "See source evidence",
    percentage: "See relationships",
    detail: `${node.nodeType}. Retained structure node; legal ownership is recorded on relationships.${node.currency ? ` Node currency: ${node.currency}.` : ""}`,

    parentId: null, tone: "default" as FamilyOfficeTone
  })) : entityStructure.entities.map((entity) => ({
    id: entity.entityId, label: entity.displayName,
    type: entity.parentEntityId === null ? "family" as const : "entity" as const,
    value: formatCurrencyAmount(entity.netWorth, entityStructure.baseCurrency, { compact: true }), percentage: "Unmapped",
    detail: entity.detail, parentId: entity.parentEntityId, tone: entityTone(entity)
  }));
  const privateNodes = entityStructure.privateAssets.map((asset) => ({
    id: asset.assetId, label: asset.displayName, type: "asset" as const,
    value: asset.valuationStatus === "missing-evidence" ? "Value needs evidence"
      : asset.otherCurrencyValue ? `${asset.otherCurrencyValue.currency} ${formatNumber(asset.otherCurrencyValue.amount)}` : formatCurrencyAmount(asset.value, entityStructure.baseCurrency, { compact: true }),
    percentage: "Association only", detail: `${asset.assetType} associated with ${entityDisplayName(entityStructure, asset.entityId)}. This association does not establish legal title.`,
    parentId: asset.entityId, tone: asset.valuationStatus === "current" ? "default" as const : "warning" as const
  }));
  const publicNodes = (entityStructure.publicAssets ?? []).map((asset) => ({
    id: asset.assetId, label: asset.displayName, type: "asset" as const,
    value: asset.marketValue == null ? "Value not reported" : `${asset.currency} ${formatNumber(asset.marketValue)}`, percentage: "Association only",
    detail: `Recorded account/entity association. ${asset.evidenceCompleteness} evidence; this does not establish legal title.`,
    parentId: asset.entityId, tone: "default" as const
  }));
  const unique = new Map([...entities, ...privateNodes, ...publicNodes].map((node) => [node.id, node]));
  return [...unique.values()];
}

function buildOwnershipEdges(entityStructure: FamilyOfficeEntityStructure): FamilyOfficeOwnershipEdge[] {
  const names = new Map(buildOwnershipNodes(entityStructure).map((node) => [node.id, node.label]));
  const retained = entityStructure.ownershipGraph?.edges.map((edge) => ({
    id: edge.edgeId, fromId: edge.sourceNodeId, toId: edge.targetNodeId,
    relationshipType: edge.relationshipType, ownershipPercent: edge.ownershipPercent ?? null,
    effectiveFrom: edge.effectiveFrom, effectiveTo: edge.effectiveTo, notes: edge.notes,
    sourceDocumentId: edge.sourceDocumentId,
    label: `${names.get(edge.sourceNodeId) ?? "Unavailable endpoint"} → ${names.get(edge.targetNodeId) ?? "Unavailable endpoint"}: ${edge.relationshipType}${edge.ownershipPercent == null ? " · percentage unrecorded" : ` · ${formatPercent(edge.ownershipPercent)}`}`
  })) ?? entityStructure.entities.filter((entity) => entity.parentEntityId !== null).map((entity) => ({
    id: `${entity.parentEntityId}-${entity.entityId}`, fromId: entity.parentEntityId!, toId: entity.entityId,
    relationshipType: "Association", ownershipPercent: null,
    label: `${entityDisplayName(entityStructure, entity.parentEntityId)} → ${entity.displayName}: hierarchy association; legal relationship unrecorded`
  }));
  const associations = [...entityStructure.privateAssets, ...(entityStructure.publicAssets ?? []).map((asset) => ({ ...asset, assetId: asset.assetId }))].map((asset) => ({
    id: `association:${asset.entityId}:${asset.assetId}`, fromId: asset.entityId, toId: asset.assetId,
    relationshipType: "AssetAssociation", ownershipPercent: null,
    label: `${asset.displayName} is associated with ${entityDisplayName(entityStructure, asset.entityId)}; legal title unconfirmed`
  }));
  return [...retained, ...associations];
}

/** "7 of 9 accounts included in the total", with the partial and out-of-date ones called out. */
export function describeAccountCoverage(coverage: readonly FamilyAccountCoverage[]): string {
  if (coverage.length === 0) {
    return "No accounts are linked yet.";
  }

  // Paper money is not part of the household, so it is not counted as a gap in the total.
  const real = coverage.filter((row) => row.state !== "Paper");
  const paper = coverage.length - real.length;
  const included = coverage.filter((row) => row.isInTotal);
  const cashOnly = included.filter((row) => row.state === "CashOnly").length;
  const stale = included.filter((row) => row.isStale).length;
  const notes = [
    cashOnly > 0 ? `${cashOnly} with cash only` : "",
    stale > 0 ? `${stale} out of date` : ""
  ].filter(Boolean);
  return `${included.length} of ${pluralizeCount(real.length, "account")} included in the total${notes.length > 0 ? ` (${notes.join(", ")})` : ""}.${paper > 0 ? ` ${pluralizeCount(paper, "paper account")} not counted.` : ""}`;
}

/** Names balances the base-currency totals leave out, in their own currency; empty when there are none. */
function describeOtherCurrencies(
  entityStructure: FamilyOfficeEntityStructure,
  describe: (balance: FamilyCurrencyBalance) => string
): string {
  const balances = entityStructure.otherCurrencyBalances ?? [];
  if (balances.length === 0) {
    return "";
  }

  return ` Covers ${entityStructure.baseCurrency} only; not converted or included: ${balances.map(describe).join(", ")}.`;
}

function formatOtherCurrency(amount: number, balance: FamilyCurrencyBalance): string {
  return `${formatNumber(amount, { minimumFractionDigits: 2, maximumFractionDigits: 2 })} ${balance.currency}`;
}

function recordedHouseholdValue(balance: FamilyOfficeEntityStructure["consolidatedNetWorth"]): string {
  return balance?.currency?.trim() && Number.isFinite(balance.amount)
    ? `${formatNumber(balance.amount, { minimumFractionDigits: 2, maximumFractionDigits: 20 })} ${balance.currency}`
    : "See source evidence";
}

function entityTone(entity: FamilyOfficeEntityNode): FamilyOfficeTone {
  if (entity.reconciliationBreakCount > 0 && entity.unfundedCommitments > 0) return "danger";
  if (entity.staleValuationWarningCount > 0 || entity.liabilities > 0) return "warning";
  return entity.parentEntityId === null ? "success" : "default";
}

function ownershipToneRowClassName(tone: FamilyOfficeTone): string {
  switch (tone) {
    case "success":
      return "border-success/30 bg-success/5";
    case "warning":
      return "border-warning/30 bg-warning/5";
    case "danger":
      return "border-danger/30 bg-danger/5";
    default:
      return "";
  }
}

function entityDisplayName(entityStructure: FamilyOfficeEntityStructure, entityId: string | null): string {
  return entityStructure.entities.find((entity) => entity.entityId === entityId)?.displayName ?? "Unmapped entity";
}

/** Input is already in percent units (42.5 -> "42.5%"). For fractions use `formatRatioAsPercent`. */
function formatPercent(value: number | null): string {
  if (value === null || !Number.isFinite(value)) {
    return "Unmapped";
  }

  return `${value}%`;
}

function formatCountLabel(count: number, singular: string, plural = `${singular}s`): string {
  return pluralizeCount(count, singular, { plural });
}

function uniqueCount(values: string[]): number {
  return new Set(values).size;
}

function sum(values: number[]): number {
  return values.reduce((total, value) => total + value, 0);
}
