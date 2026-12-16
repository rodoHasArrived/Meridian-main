import { act, renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { buildCoverageGapsModel, useCoverageGapsPanel } from "./data-screen.coverage-gaps.view-model";
import type { SecurityMasterQualityReport, SecurityMasterQualityViolation } from "@/types";

function violation(overrides: Partial<SecurityMasterQualityViolation> = {}): SecurityMasterQualityViolation {
  return {
    ruleId: "RC001",
    ruleName: "Unmastered Active Symbol",
    category: "RefreshControl",
    securityId: "9c2f6f6e-0000-0000-0000-000000000001",
    fieldPath: "symbol.GME",
    message: "Symbol 'GME' is active in configured-streaming, canonical-symbol-registry but has no resolvable security-master record.",
    severity: "Error",
    detectedAt: "2026-07-05T12:00:00Z",
    ...overrides
  };
}

function report(violations: SecurityMasterQualityViolation[]): SecurityMasterQualityReport {
  return {
    runAt: "2026-07-05T12:00:00Z",
    securitiesScanned: 10,
    violationCount: violations.length,
    violations
  };
}

describe("buildCoverageGapsModel", () => {
  it("keeps only RC001 violations, extracts the symbol and reporting sources", () => {
    const model = buildCoverageGapsModel(
      report([
        violation(),
        violation({
          ruleId: "MA001",
          ruleName: "Missing Maturity Date",
          fieldPath: "assetSpecificTerms.maturity",
          message: "Bond securities require a maturity date."
        })
      ])
    );

    const row = model.rows[0];
    expect(model.rows).toHaveLength(1);
    expect(row.symbol).toBe("GME");
    expect(row.sourcesLabel).toBe("configured-streaming, canonical-symbol-registry");
    expect(model.summary).toContain("1 active symbol");
    expect(model.runAtLabel).toBe("Jul 5, 2026, 12:00 UTC");
  });

  it("sorts gaps alphabetically and scopes the zero count to the retained report", () => {
    const populated = buildCoverageGapsModel(
      report([
        violation({ fieldPath: "symbol.ZZZQ", message: "Symbol 'ZZZQ' is active in ledger-positions but has no resolvable security-master record." }),
        violation({ fieldPath: "symbol.AMC", message: "Symbol 'AMC' is active in configured-streaming but has no resolvable security-master record." })
      ])
    );
    const empty = buildCoverageGapsModel(report([]));

    expect(populated.rows.map((row) => row.symbol)).toEqual(["AMC", "ZZZQ"]);
    expect(empty.rows).toHaveLength(0);
    expect(empty.summary).toBe("No active symbol gaps were listed in this report.");
  });
});

describe("retained coverage report after a monitoring change", () => {
  it.each([
    { runAt: "2026-02-30T00:00:00Z" }, { runAt: "2026-01-01" }, { runAt: null },
    { runAt: "2026-01-01T00:00:00+14:01" }, report([violation({ ruleId: "rc001" })]),
    { violationCount: 1 }, { securitiesScanned: -1 }, { violations: null },
    report([violation({ ruleId: "" })]), report([violation({ fieldPath: null })]),
    report([violation({ fieldPath: "symbol." })]), report([violation({ fieldPath: "account.GME" })]),
    report([violation(), violation({ fieldPath: "symbol.gme" })])
  ])("never reports all clear or exposes actions from an invalid snapshot (%j)", (override) => {
    expect(() => buildCoverageGapsModel({ ...report([]), ...override } as SecurityMasterQualityReport)).toThrow();
  });

  it("accepts the maximum DateTimeOffset offset and preserves the UTC date of the report", () => {
    const snapshot = { ...report([]), runAt: "2026-07-06T02:00:00.1234567+14:00" };
    expect(buildCoverageGapsModel(snapshot).runAtLabel).toBe("Jul 5, 2026, 12:00 UTC");
  });

  it.each(["success", "failure"])("ignores a late %s after a newer report refresh", async (outcome) => {
    let finish!: () => void;
    const pending = new Promise<SecurityMasterQualityReport>((resolve, reject) => {
      finish = () => outcome === "success" ? resolve(report([])) : reject(new Error("Old error"));
    });
    const fetchReport = vi.fn().mockReturnValueOnce(pending).mockResolvedValueOnce(report([violation()]));
    const { result } = renderHook(() => useCoverageGapsPanel(fetchReport));
    await act(async () => result.current.refresh());
    await act(async () => finish());
    expect(result.current.model?.rows.map(row => row.symbol)).toEqual(["GME"]);
    expect(result.current.error).toBeNull();
    expect(result.current.loading).toBe(false);
  });

  it("discards the previous coverage claim on refresh failure and supports a fresh retry", async () => {
    const fetchReport = vi.fn().mockResolvedValueOnce(report([])).mockRejectedValueOnce(new Error("Offline"))
      .mockResolvedValueOnce(report([violation()]));
    const { result } = renderHook(() => useCoverageGapsPanel(fetchReport));
    await waitFor(() => expect(result.current.model?.rows).toEqual([]));
    await act(async () => result.current.refresh());
    expect(result.current.model).toBeNull();
    expect(result.current.error).toBeTruthy();
    await act(async () => result.current.refresh());
    expect(result.current.model?.rows[0]?.symbol).toBe("GME");
    expect(result.current.error).toBeNull();
  });
});
