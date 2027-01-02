import { describe, expect, it } from "vitest";
import { reconciliationSourceKey } from "./reconciliation-source-key";

describe("reconciliationSourceKey", () => {
  const row = { tenantId: "t", companyId: "c", fundAccountId: "a", runId: "2" };

  it("distinguishes an unavailable queue from an empty one", () => {
    expect(reconciliationSourceKey(undefined)).toBe("unverified");
    expect(reconciliationSourceKey([])).toBe("");
  });

  it("preserves every scope dimension and lexical run order without reordering breaks", () => {
    const rows = Object.freeze([row, { ...row, companyId: "C" }, { ...row, tenantId: "T" },
      { ...row, fundAccountId: "b" }, { ...row, runId: "10" }, { ...row }]);
    const expected = "T:c:a:2|t:C:a:2|t:c:a:10|t:c:a:2|t:c:b:2";
    expect(reconciliationSourceKey(rows)).toBe(expected);
    expect(reconciliationSourceKey([...rows].reverse())).toBe(expected);
    expect(reconciliationSourceKey([row])).toBe("t:c:a:2");
  });
});
