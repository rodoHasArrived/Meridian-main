import { describe, expect, it } from "vitest";
import { buildSecurityMasterViewSearch, resolveSecurityMasterView } from "./accounting-screen.route-context";

describe("Security Master view routing", () => {
  it.each([
    ["", "", "attention"],
    ["?fundAccountId=fund-alpha", "", "attention"],
    ["", "#security-master-search", "attention"],
    ["?view=unknown", "", "attention"],
    ["?securityId=sec-1", "", "securities"],
    ["?tab=evidence&bondAction=analytics", "", "securities"],
    ["", "#security-detail-page-title", "securities"],
    ["", "#bond-ladders", "tools"],
    ["?securityId=sec-1", "#bond-ladder-security-sec-1", "tools"],
    ["", "#saved-bond-studies", "tools"],
    ["?rateRepair=queue", "", "tools"],
    ["?rateRepair=queue&rateRepairBatch=batch-1&securityId=sec-1", "", "tools"],
    ["", "#security-rate-repairs", "tools"],
    ["?view=securities&rateRepair=queue", "", "securities"],
    ["?view=attention&securityId=sec-1", "", "attention"]
  ])("opens %s%s in %s", (search, hash, view) => {
    expect(resolveSecurityMasterView(search, hash)).toBe(view);
  });

  it("keeps the rest of the query when the view changes", () => {
    expect(buildSecurityMasterViewSearch("?fundAccountId=fund-alpha&view=tools", "securities")).toBe("?fundAccountId=fund-alpha&view=securities");
  });
});
