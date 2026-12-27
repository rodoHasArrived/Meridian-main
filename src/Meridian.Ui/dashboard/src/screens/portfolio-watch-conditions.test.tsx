import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  createPortfolioWatchCondition,
  evaluatePortfolioWatchConditions,
  getPortfolioWatchConditions,
  previewPortfolioWatchCondition,
  restorePortfolioWatchCondition,
  revisePortfolioWatchCondition
} from "@/lib/api/portfolio-watch-conditions.api";
import { PortfolioWatchConditionsPanel } from "@/screens/portfolio-watch-conditions";
import type {
  PortfolioWatchCondition,
  PortfolioWatchConditionCatalog,
  PortfolioWatchConditionRevision,
  PortfolioWatchEvaluation
} from "@/types/portfolio-watch-conditions";

vi.mock("@/lib/api/portfolio-watch-conditions.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/portfolio-watch-conditions.api")>();
  return {
    ...actual,
    getPortfolioWatchConditions: vi.fn(),
    createPortfolioWatchCondition: vi.fn(),
    revisePortfolioWatchCondition: vi.fn(),
    restorePortfolioWatchCondition: vi.fn(),
    archivePortfolioWatchCondition: vi.fn(),
    previewPortfolioWatchCondition: vi.fn(),
    evaluatePortfolioWatchConditions: vi.fn()
  };
});

const metrics: PortfolioWatchConditionCatalog["metrics"] = [
  { metric: "gross-exposure", label: "Gross exposure", unit: "money", description: "Long plus short exposure.", minimumThreshold: 0, maximumThreshold: null, allowsSymbol: false },
  { metric: "symbol-share-of-gross", label: "Share of gross exposure", unit: "percent", description: "One symbol's share.", minimumThreshold: 0, maximumThreshold: 100, allowsSymbol: true }
];

function revision(number: number, threshold: number, reason: string): PortfolioWatchConditionRevision {
  return {
    revision: number, changedBy: "pm@example.test", changedAtUtc: `2026-12-0${number}T09:00:00Z`, reason, restoredFromRevision: null,
    definition: { name: "Apple concentration", metric: "symbol-share-of-gross", comparator: "above", threshold, symbol: "AAPL", action: "flag-for-investigation", note: null }
  };
}

const flagged: PortfolioWatchEvaluation = {
  conditionId: "apple-concentration", revision: 2, state: "flagged", observedValue: 60, threshold: 50, unit: "percent",
  explanation: "AAPL share of gross 60% is above the threshold 50%.", previousState: "clear", changed: true,
  evaluatedBy: "pm@example.test", evaluatedAtUtc: "2026-12-07T10:00:00Z"
};

function condition(overrides: Partial<PortfolioWatchCondition> = {}): PortfolioWatchCondition {
  const v1 = revision(1, 25, "Start");
  const v2 = revision(2, 50, "Mandate allows 50%");
  return {
    conditionId: "apple-concentration", visibility: "personal", owner: "pm@example.test", isArchived: false,
    current: v2, history: [v2, v1], lastEvaluation: null, compatibilityNotes: [], ...overrides
  };
}

function catalog(conditions = [condition()]): PortfolioWatchConditionCatalog {
  return { schemaVersion: 1, metrics, conditions, compatibilityNotes: [], authority: "Flag only." };
}

const limitations = ["A watch condition flags for investigation only. It does not block, size or submit orders and does not change any governed risk limit."];

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getPortfolioWatchConditions).mockResolvedValue(catalog());
});

async function renderLoaded() {
  const view = render(<PortfolioWatchConditionsPanel />);
  await screen.findByRole("list", { name: "Watch conditions" });
  return view;
}

describe("PortfolioWatchConditionsPanel", () => {
  it("lists saved conditions and checks them on demand, reporting flagged and changed ones", async () => {
    const { container } = await renderLoaded();
    vi.mocked(evaluatePortfolioWatchConditions).mockResolvedValue({ asOf: "2026-12-07T10:00:00Z", results: [flagged], limitations });
    vi.mocked(getPortfolioWatchConditions).mockResolvedValue(catalog([condition({ lastEvaluation: flagged })]));

    const list = screen.getByRole("list", { name: "Watch conditions" });
    expect(within(list).getByText("Share of gross exposure of AAPL above 50%")).toBeInTheDocument();
    expect(within(list).getByText("Not checked")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Check now" }));

    expect(await screen.findByText("Checked 1 condition: 1 flagged, 1 changed since your last check.")).toBeInTheDocument();
    await waitFor(() => expect(within(screen.getByRole("list", { name: "Watch conditions" })).getByText("Changed")).toBeInTheDocument());
    expect(screen.getByText(/does not block, size or submit orders/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("previews a draft against current exposure without saving, then saves a personal condition", async () => {
    await renderLoaded();
    vi.mocked(previewPortfolioWatchCondition).mockResolvedValue({
      definition: { name: "Gross budget", metric: "gross-exposure", comparator: "above", threshold: 1_000_000, symbol: null, action: "flag-for-investigation", note: null },
      unit: "money", state: "clear", observedValue: 750_000, explanation: "Gross exposure 750,000 is not above the threshold 1,000,000.",
      asOf: "2026-12-07T10:00:00Z", limitations
    });
    vi.mocked(createPortfolioWatchCondition).mockResolvedValue(condition({ conditionId: "gross-budget" }));

    fireEvent.click(screen.getByRole("button", { name: "New condition" }));
    const form = screen.getByRole("form", { name: "New watch condition" });
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "Gross budget" } });
    fireEvent.change(within(form).getByLabelText(/Threshold/), { target: { value: "1,000,000" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview against current exposure" }));

    expect(await within(form).findByText("Would be clear now.")).toBeInTheDocument();
    expect(createPortfolioWatchCondition).not.toHaveBeenCalled();

    fireEvent.click(within(form).getByRole("button", { name: "Save condition" }));
    expect(await screen.findByText("Say why you are saving this change.")).toBeInTheDocument();
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Desk budget" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save condition" }));

    await waitFor(() => expect(createPortfolioWatchCondition).toHaveBeenCalledWith({
      visibility: "personal",
      reason: "Desk budget",
      definition: { name: "Gross budget", metric: "gross-exposure", comparator: "above", threshold: 1_000_000, symbol: null, action: "flag-for-investigation", note: null }
    }));
  });

  it("explains a concurrent edit and reloads the newer revision", async () => {
    await renderLoaded();
    vi.mocked(revisePortfolioWatchCondition).mockRejectedValue(new ApiError({
      path: "/api/portfolio/watch-conditions/apple-concentration", status: 409,
      responseBody: JSON.stringify({ code: "stale_revision", error: "changed", problems: [] })
    }));

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    fireEvent.click(screen.getByRole("button", { name: "Edit condition" }));
    const form = screen.getByRole("form", { name: "Edit Apple concentration" });
    fireEvent.change(within(form).getByLabelText(/Threshold/), { target: { value: "40" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Tighter" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save condition" }));

    expect(await screen.findByText(/Someone saved a newer revision first/)).toBeInTheDocument();
    expect(revisePortfolioWatchCondition).toHaveBeenCalledWith("apple-concentration",
      expect.objectContaining({ expectedRevision: 2, reason: "Tighter" }));
    await waitFor(() => expect(getPortfolioWatchConditions).toHaveBeenCalledTimes(2));
  });

  it("restores an earlier revision only with a reason, and says nothing was checked", async () => {
    await renderLoaded();
    vi.mocked(restorePortfolioWatchCondition).mockResolvedValue(condition({ current: { ...revision(3, 25, "Back"), restoredFromRevision: 1 } }));

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    fireEvent.click(screen.getByRole("button", { name: "Restore revision 1" }));
    expect(await screen.findByText("Say why before restoring or archiving.")).toBeInTheDocument();
    expect(restorePortfolioWatchCondition).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Reason for restoring or archiving"), { target: { value: "Back to 25%" } });
    fireEvent.click(screen.getByRole("button", { name: "Restore revision 1" }));

    expect(await screen.findByText("Restored revision 1 as revision 3. Nothing was checked; use Check now.")).toBeInTheDocument();
    expect(restorePortfolioWatchCondition).toHaveBeenCalledWith("apple-concentration", { expectedRevision: 2, revision: 1, reason: "Back to 25%" });
    expect(evaluatePortfolioWatchConditions).not.toHaveBeenCalled();
  });

  it("explains that a condition cannot act on orders when the host refuses the action", async () => {
    await renderLoaded();
    vi.mocked(createPortfolioWatchCondition).mockRejectedValue(new ApiError({
      path: "/api/portfolio/watch-conditions", status: 403,
      responseBody: JSON.stringify({ code: "action_not_permitted", error: "refused", problems: [] })
    }));

    fireEvent.click(screen.getByRole("button", { name: "New condition" }));
    const form = screen.getByRole("form", { name: "New watch condition" });
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "Gross" } });
    fireEvent.change(within(form).getByLabelText(/Threshold/), { target: { value: "10" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Try" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save condition" }));

    expect(await screen.findByText(/Orders and risk limits stay with the governed risk controls/)).toBeInTheDocument();
  });
});
