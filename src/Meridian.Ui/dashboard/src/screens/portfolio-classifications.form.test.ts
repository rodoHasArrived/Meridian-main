import { describe, expect, it } from "vitest";
import { formFromRevision, parseClassificationForm, type ClassificationForm } from "@/screens/portfolio-classifications.form";

const form = (overrides: Partial<ClassificationForm> = {}): ClassificationForm => ({
  name: "Portfolio sleeves",
  description: "",
  scope: "personal",
  bucketsText: "Core\nSatellite\n\nHedge",
  assignmentsText: "nvda = satellite\naapl = Core\nSPY=Hedge",
  ...overrides
});

describe("parseClassificationForm", () => {
  it("canonicalizes symbols and bucket spelling and orders assignments", () => {
    expect(parseClassificationForm(form())).toEqual({
      ok: true,
      value: {
        name: "Portfolio sleeves",
        description: null,
        buckets: ["Core", "Satellite", "Hedge"],
        assignments: [
          { symbol: "AAPL", bucket: "Core" },
          { symbol: "NVDA", bucket: "Satellite" },
          { symbol: "SPY", bucket: "Hedge" }
        ]
      }
    });
  });

  it("lists every problem the editor can detect at once", () => {
    const result = parseClassificationForm(form({
      name: " ",
      bucketsText: "Core\ncore\nUnclassified",
      assignmentsText: "AAPL\nMSFT = Growth\nAAPL = Core\naapl = Satellite"
    }));

    expect(result).toEqual({
      ok: false,
      problems: [
        "Name the classification.",
        'Bucket "core" is listed more than once.',
        '"Unclassified" is where unassigned symbols go; it cannot be a bucket.',
        'Write "AAPL" as SYMBOL = Bucket.',
        'MSFT is assigned to "Growth", which is not one of the buckets.',
        'AAPL is assigned to "Satellite", which is not one of the buckets.'
      ]
    });
  });

  it("round-trips a saved revision through the editor text", () => {
    const revision = {
      revision: 3, name: "Themes", description: "AI build-out", buckets: ["Compute", "Power"],
      assignments: [{ symbol: "NVDA", bucket: "Compute" }, { symbol: "VST", bucket: "Power" }],
      changedBy: "pm@example.test", changedAtUtc: "2026-12-07T09:00:00Z", change: "Revised"
    };

    const parsed = parseClassificationForm(formFromRevision(revision, "personal"));

    expect(parsed).toEqual({
      ok: true,
      value: { name: "Themes", description: "AI build-out", buckets: revision.buckets, assignments: revision.assignments }
    });
  });
});
