import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  createAnalyticalClassification,
  getAnalyticalClassificationCatalog,
  getClassifiedExposure,
  previewAnalyticalClassificationChange,
  restoreAnalyticalClassification,
  updateAnalyticalClassification
} from "@/lib/api/analytical-classifications.api";
import { PortfolioClassificationsPanel } from "@/screens/portfolio-classifications";
import type {
  AnalyticalClassificationCatalog,
  AnalyticalClassificationRevision,
  AnalyticalClassificationScheme,
  ClassifiedExposureReport
} from "@/types/analytical-classifications";

vi.mock("@/lib/api/analytical-classifications.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/analytical-classifications.api")>();
  return {
    ...actual,
    getAnalyticalClassificationCatalog: vi.fn(),
    getClassifiedExposure: vi.fn(),
    createAnalyticalClassification: vi.fn(),
    updateAnalyticalClassification: vi.fn(),
    previewAnalyticalClassificationChange: vi.fn(),
    restoreAnalyticalClassification: vi.fn(),
    archiveAnalyticalClassification: vi.fn()
  };
});

function revision(number: number, buckets: string[], assignments: Array<[string, string]>, change = "Revised"): AnalyticalClassificationRevision {
  return {
    revision: number, name: "Growth fund sleeves", description: null, buckets,
    assignments: assignments.map(([symbol, bucket]) => ({ symbol, bucket })),
    changedBy: "pm@example.test", changedAtUtc: `2026-12-0${number}T09:00:00Z`, change
  };
}

const v1 = revision(1, ["Core", "Satellite"], [["AAPL", "Core"]], "Created");
const v2 = revision(2, ["Core", "Satellite", "Hedge"], [["AAPL", "Core"], ["NVDA", "Satellite"], ["SPY", "Hedge"]]);

function scheme(overrides: Partial<AnalyticalClassificationScheme> = {}): AnalyticalClassificationScheme {
  return {
    schemeId: "growth-fund-sleeves", scope: "personal", owner: "pm@example.test", canEdit: true,
    current: v2, history: [v2, v1], compatibilityNotes: [], ...overrides
  };
}

function catalog(schemes = [scheme()]): AnalyticalClassificationCatalog {
  return { schemes, maxBuckets: 50, maxAssignments: 5000, unclassifiedBucket: "Unclassified", reservedNames: ["Asset class"], basis: "Basis." };
}

function bucket(name: string, long: number, short: number, symbols: string[], share: number, isUnclassified = false) {
  return { bucket: name, isUnclassified, longExposure: long, shortExposure: short, grossExposure: long + short, netExposure: long - short, shareOfGross: share, symbols };
}

const report: ClassifiedExposureReport = {
  schemeId: "growth-fund-sleeves", schemeName: "Growth fund sleeves", scope: "personal", schemeRevision: 2,
  asOf: "2026-12-07T14:30:00Z", grossExposure: 37_500, netExposure: 17_500,
  buckets: [
    bucket("Core", 19_000, 0, ["AAPL"], 0.506667),
    bucket("Satellite", 6_000, 0, ["NVDA"], 0.16),
    bucket("Hedge", 0, 10_000, ["SPY"], 0.266667),
    bucket("Unclassified", 2_500, 0, ["TSLA250117C00300000"], 0.066667, true)
  ],
  assignedSymbolsNotHeld: ["META"],
  basis: "Groups the cross-strategy exposure you are authorized to read."
};

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getAnalyticalClassificationCatalog).mockResolvedValue(catalog());
  vi.mocked(getClassifiedExposure).mockResolvedValue(report);
});

async function renderLoaded() {
  const view = render(<PortfolioClassificationsPanel />);
  await screen.findByRole("table", { name: "Exposure grouped by Growth fund sleeves" });
  return view;
}

describe("PortfolioClassificationsPanel", () => {
  it("shows exposure grouped by the saved classification, with the revision used and unheld assignments", async () => {
    const { container } = await renderLoaded();

    const table = screen.getByRole("table", { name: "Exposure grouped by Growth fund sleeves" });
    expect(within(table).getByRole("row", { name: /Satellite/ })).toHaveTextContent("NVDA");
    expect(within(table).getByRole("row", { name: /Hedge/ })).toHaveTextContent("-10,000");
    expect(within(table).getByRole("row", { name: /Unclassified/ })).toHaveTextContent("TSLA250117C00300000");
    expect(screen.getByText(/grouped by revision 2/)).toBeInTheDocument();
    expect(screen.getByText("Assigned but with no exposure you can read: META.")).toBeInTheDocument();
    expect(getClassifiedExposure).toHaveBeenCalledWith("growth-fund-sleeves", expect.anything());
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("previews a move without saving, then saves against the revision the operator saw", async () => {
    vi.mocked(previewAnalyticalClassificationChange).mockResolvedValue({
      schemeId: "growth-fund-sleeves", currentRevision: 2, revisionConflict: false, before: report,
      after: { ...report, schemeRevision: 3 },
      heldSymbolMoves: [{ symbol: "NVDA", fromBucket: "Satellite", toBucket: "Core", grossExposure: 6_000 }],
      unresolved: ["Covers only the positions you can read now."]
    });
    vi.mocked(updateAnalyticalClassification).mockResolvedValue(scheme({ current: { ...v2, revision: 3 } }));
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Edit classification" }));
    const form = screen.getByRole("form", { name: "Edit Growth fund sleeves" });
    fireEvent.change(within(form).getByLabelText("Symbols, one SYMBOL = Bucket per line"),
      { target: { value: "AAPL = Core\nnvda = core\nSPY = Hedge" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview change" }));

    const preview = await screen.findByRole("region", { name: "Change preview" });
    expect(within(preview).getByRole("list", { name: "Held symbols that change bucket" })).toHaveTextContent("NVDA: Satellite to Core (6,000 gross)");
    expect(updateAnalyticalClassification).not.toHaveBeenCalled();

    fireEvent.click(within(form).getByRole("button", { name: "Save new revision" }));
    await screen.findByText("Saved Growth fund sleeves revision 3. Earlier revisions are kept.");
    expect(updateAnalyticalClassification).toHaveBeenCalledWith("growth-fund-sleeves", {
      expectedRevision: 2,
      name: "Growth fund sleeves",
      description: null,
      buckets: ["Core", "Satellite", "Hedge"],
      assignments: [{ symbol: "AAPL", bucket: "Core" }, { symbol: "NVDA", bucket: "Core" }, { symbol: "SPY", bucket: "Hedge" }]
    });
  });

  it("explains a lost concurrent edit and closes the stale editor", async () => {
    vi.mocked(updateAnalyticalClassification).mockRejectedValue(
      new ApiError({
        path: "/api/portfolio/classifications/growth-fund-sleeves", status: 409,
        responseBody: JSON.stringify({ code: "stale_revision", error: "changed", problems: [] })
      }));
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Edit classification" }));
    const form = screen.getByRole("form", { name: "Edit Growth fund sleeves" });
    fireEvent.change(within(form).getByLabelText("Buckets, one per line"), { target: { value: "Core\nSatellite\nHedge\nCash" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save new revision" }));

    expect(await screen.findByText(/Someone saved a newer revision first/)).toBeInTheDocument();
    expect(screen.queryByRole("form", { name: "Edit Growth fund sleeves" })).not.toBeInTheDocument();
  });

  it("refuses locally detectable problems before calling the server", async () => {
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "New classification" }));
    const form = screen.getByRole("form", { name: "New classification" });
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "Themes" } });
    fireEvent.change(within(form).getByLabelText("Buckets, one per line"), { target: { value: "AI compute" } });
    fireEvent.change(within(form).getByLabelText("Symbols, one SYMBOL = Bucket per line"), { target: { value: "NVDA = Power" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create classification" }));

    const problems = await screen.findByRole("alert", { name: "Fix before saving" });
    expect(problems).toHaveTextContent('NVDA is assigned to "Power", which is not one of the buckets.');
    expect(createAnalyticalClassification).not.toHaveBeenCalled();
  });

  it("restores an earlier revision as a new revision", async () => {
    vi.mocked(restoreAnalyticalClassification).mockResolvedValue(scheme({ current: { ...v1, revision: 3, change: "Restored", restoredFromRevision: 1 } }));
    await renderLoaded();

    const history = screen.getByRole("list", { name: "Growth fund sleeves revision history" });
    fireEvent.click(within(history).getByRole("button", { name: "Restore revision 1" }));

    await screen.findByText("Restored revision 1 as revision 3.");
    expect(restoreAnalyticalClassification).toHaveBeenCalledWith("growth-fund-sleeves", { expectedRevision: 2, fromRevision: 1 });
  });

  it("keeps shared classifications read only without config authority and surfaces compatibility notes", async () => {
    vi.mocked(getAnalyticalClassificationCatalog).mockResolvedValue(catalog([scheme({
      scope: "shared", canEdit: false,
      compatibilityNotes: ['Stored field "weightOverrides" is not used by this version of Meridian. It is kept unchanged and has no effect.']
    })]));
    await renderLoaded();

    expect(screen.queryByRole("button", { name: "Edit classification" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Restore revision/ })).not.toBeInTheDocument();
    expect(screen.getByText("Read only: shared classifications change with config authority.")).toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Compatibility notes" })).toHaveTextContent("weightOverrides");
  });

  it("invites a first classification when none exist", async () => {
    vi.mocked(getAnalyticalClassificationCatalog).mockResolvedValue(catalog([]));
    render(<PortfolioClassificationsPanel />);

    expect(await screen.findByText(/No classifications yet/)).toBeInTheDocument();
    await waitFor(() => expect(getClassifiedExposure).not.toHaveBeenCalled());
  });
});
