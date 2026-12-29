import { describe, expect, it } from "vitest";
import { buildExportStatusResult } from "@/screens/reporting-screen.view-model";
import type { ExportAnalysisResult } from "@/types";

function refusedRedistribution(): ExportAnalysisResult {
  return {
    jobId: "export-rights-1",
    success: false,
    status: "usage-rights-review-required",
    profileId: "r-stats",
    symbols: [],
    filesGenerated: 0,
    totalRecords: 0,
    totalBytes: 0,
    outputDirectory: null,
    durationSeconds: 0,
    error: "Export for redistribution needs review: 1 of 2 source(s) are not established for it.",
    warnings: [],
    files: [],
    timestamp: "2026-12-12T00:00:00Z",
    usageRights: {
      intendedUse: "redistribution",
      status: "review-required",
      isPermitted: false,
      summary: "Export for redistribution needs review: 1 of 2 source(s) are not established for it.",
      remediation: "Confirm the provider's terms, then record the use. Nothing was written.",
      basis: "Operator-entered declarations; not a verified licence.",
      sources: [
        {
          sourceId: "vendor-b",
          outcome: "rights-not-established",
          permittedUses: null,
          declarationBasis: "undeclared",
          fileCount: 1,
          blocking: true,
          detail: "No usage rights are declared."
        },
        {
          sourceId: "vendor-a",
          outcome: "entitled",
          permittedUses: ["redistribution"],
          declarationBasis: "source-declaration",
          fileCount: 3,
          blocking: false,
          detail: "Declared for redistribution."
        }
      ]
    }
  };
}

describe("reporting export usage rights", () => {
  it("shows the intended use, each provider's outcome and the review path when an export is refused", () => {
    const status = buildExportStatusResult("r-stats", "R Statistics", refusedRedistribution());

    expect(status.tone).toBe("danger");
    expect(status.warnings[0]).toBe("Confirm the provider's terms, then record the use. Nothing was written.");
    expect(status.fields).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ label: "Intended use", value: "redistribution" }),
        expect.objectContaining({ label: "Usage rights", tone: "warning" }),
        expect.objectContaining({
          label: "Rights · vendor-b",
          value: "rights-not-established (undeclared) · No usage rights are declared.",
          tone: "warning"
        }),
        expect.objectContaining({ label: "Rights · vendor-a", tone: "muted" })
      ])
    );
  });

  it("adds no rights fields when the host did not assess usage rights", () => {
    const result = { ...refusedRedistribution(), success: true, status: "completed", usageRights: undefined };

    const status = buildExportStatusResult("r-stats", "R Statistics", result);

    expect(status.fields.some((field) => field.label.startsWith("Rights"))).toBe(false);
    expect(status.warnings).toEqual([]);
  });
});
