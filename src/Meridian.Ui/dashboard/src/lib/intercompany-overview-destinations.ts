import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { AgreementOverviewBook, OverviewSectionStatus } from "@/types/intercompany-agreements";

/** Overview sections that have a workstation screen holding their full, actionable list. */
export type OverviewDestinationSection = "profiles" | "accrualSchedules" | "proposals" | "breaks" | "confirmations" | "workItems";

/**
 * Where each agreement-overview section continues in the browser workstation: the Entity operations tab
 * (Accounting → Consolidation) that reads the same source the overview summarised. The overview is
 * read-only; these tabs are where the operator inspects the full list and acts under their own controls.
 */
const DESTINATIONS: Record<OverviewDestinationSection, { entityTab: string; tabLabel: string; asOfParam?: string }> = {
  profiles: { entityTab: "profiles", tabLabel: "Accounting profiles" },
  accrualSchedules: { entityTab: "accrual-schedules", tabLabel: "Accrual schedules" },
  // Aged breaks are listed beside the proposals they belong to on the same tab.
  proposals: { entityTab: "proposals", tabLabel: "Counterpart proposals", asOfParam: "breaksAsOf" },
  breaks: { entityTab: "proposals", tabLabel: "Counterpart proposals", asOfParam: "breaksAsOf" },
  confirmations: { entityTab: "confirmations", tabLabel: "Balance confirmation", asOfParam: "confirmationAsOf" },
  // Agreement cases are the lifecycle work queue inside the obligation monitor.
  workItems: { entityTab: "obligations", tabLabel: "Obligation monitor", asOfParam: "obligationAsOf" }
};

export interface OverviewSectionDestination {
  href: string;
  tabLabel: string;
}

/**
 * The single organization that owns every listed profile, or null when the rows name none or several.
 * Profile rows carry it on the wire (`ResolvedIntercompanyAccountingArrangementDto.OrganizationId`).
 */
export function overviewProfileOrganization(book: Pick<AgreementOverviewBook, "profiles">): string | null {
  const ids = new Set(book.profiles.items.map((item) => item.organizationId ?? item.arrangement.organizationId).filter(Boolean));
  return ids.size === 1 ? [...ids][0]! : null;
}

/**
 * The source tab for one section of one book, or null when following it would only meet the same refusal.
 * A section the operator may not read (NotPermitted), that does not apply (NotApplicable) or whose source is
 * down (Unavailable) gets no link: the overview already states why, and the destination would say the same.
 */
export function overviewSectionDestination(
  section: OverviewDestinationSection,
  status: OverviewSectionStatus,
  book: Pick<AgreementOverviewBook, "ledgerBookId" | "fundProfileId">,
  asOf: string,
  organizationId?: string | null
): OverviewSectionDestination | null {
  if (status.state !== "Available" && status.state !== "Empty") return null;
  if (!book.ledgerBookId || !book.fundProfileId) return null;
  const target = DESTINATIONS[section];
  const query = new URLSearchParams({ entityTab: target.entityTab, ledgerBookId: book.ledgerBookId, fundProfileId: book.fundProfileId });
  if (target.asOfParam && /^\d{4}-\d{2}-\d{2}$/.test(asOf)) query.set(target.asOfParam, asOf);
  // The profiles tab lists one organization's perimeter, not the book's; name the one that owns these profiles.
  if (section === "profiles" && organizationId) query.set("profileOrganizationId", organizationId);
  return { href: `${WORKSTATION_ROUTE_CATALOG.accountingConsolidation}?${query}#entity-operations`, tabLabel: target.tabLabel };
}
