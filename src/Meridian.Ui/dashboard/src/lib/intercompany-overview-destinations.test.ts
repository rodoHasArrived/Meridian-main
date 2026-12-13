import { describe, expect, it } from "vitest";
import { overviewSectionDestination } from "./intercompany-overview-destinations";
import type { OverviewSectionStatus } from "@/types/intercompany-agreements";

const status = (state: OverviewSectionStatus["state"]): OverviewSectionStatus =>
  ({ state, totalCount: 0, isTruncated: false, reason: null, sourceRoute: "/api/ledger/intercompany/proposals" });
const book = { ledgerBookId: "book a/1", fundProfileId: "fund-a" };

describe("overviewSectionDestination", () => {
  it("routes aged breaks to the proposals tab that lists them and encodes the book scope", () => {
    expect(overviewSectionDestination("breaks", status("Available"), book, "2026-11-30")).toEqual({
      href: "/accounting/consolidation?entityTab=proposals&ledgerBookId=book+a%2F1&fundProfileId=fund-a#entity-operations",
      tabLabel: "Counterpart proposals"
    });
  });

  it("carries the overview date only to tabs that read one, and only when it is a calendar date", () => {
    expect(overviewSectionDestination("accrualSchedules", status("Empty"), book, "2026-11-30")?.href).not.toContain("AsOf");
    expect(overviewSectionDestination("workItems", status("Available"), book, "2026-11-30")?.href).toContain("obligationAsOf=2026-11-30");
    expect(overviewSectionDestination("confirmations", status("Available"), book, "not-a-date")?.href).not.toContain("confirmationAsOf");
  });

  it.each(["NotPermitted", "NotApplicable", "Unavailable"] as const)("offers no destination for %s sections", (state) => {
    expect(overviewSectionDestination("profiles", status(state), book, "2026-11-30")).toBeNull();
  });

  it("offers no destination without the book's fund profile, which the Entity operations scope requires", () => {
    expect(overviewSectionDestination("proposals", status("Available"), { ledgerBookId: "book-a", fundProfileId: "" }, "2026-11-30")).toBeNull();
  });
});
