import { render, screen, within } from "@testing-library/react";
import { formatTimestamp } from "@/lib/format";
import type { PromotionEvaluationResult, PromotionRecord, PromotionThesisLink } from "@/types";
import { PromotionGovernanceEvidence } from "./strategy-screen.promotion-governance-panel";
import {
  buildCoolingOffView,
  buildPromotionThesisViews,
  formatWait,
  parseTimeSpan
} from "./strategy-screen.promotion-governance";
import { buildLiveAuthorizationFields, buildPromotionHistoryDetail } from "./strategy-screen.view-model";

const activeWait = {
  period: "1.00:00:00",
  revisionFirstSeenAt: "2026-12-24T08:00:00Z",
  endsAt: "2026-12-25T08:00:00Z",
  remaining: "05:07:30.1234567",
  strategyArtifactId: "sa1-abc",
  isActive: true
};

const thesis: PromotionThesisLink = {
  thesisId: "th-1", title: "Short-horizon reversal in liquid ETFs", relation: "candidate-version",
  rationale: "Liquidity providers are paid to absorb imbalances.", invalidatedBy: "Net returns at or below zero after costs.",
  expectedSign: "positive", status: "open", latestConclusion: null, candidateCount: 2, withdrawnCandidateCount: 1,
  backtestsOfCandidateVersions: 14, otherBacktestsOfCandidateStrategies: 3,
  trialStatement: "3 versions were put forward under this thesis and 17 backtests were run."
};

function evaluation(overrides: Partial<PromotionEvaluationResult> = {}): PromotionEvaluationResult {
  return {
    runId: "run-paper-7", strategyId: "strat-1", strategyName: "Reversal", sourceMode: "paper", targetMode: "live",
    isEligible: true, sharpeRatio: 1.2, maxDrawdownPercent: 0.08, totalReturn: 0.05, reason: "Eligible", found: true, ready: true,
    coolingOff: activeWait, theses: [thesis], ...overrides
  };
}

describe("cooling-off", () => {
  it("reads .NET TimeSpan text and states waits in hours and minutes", () => {
    expect(parseTimeSpan("1.00:00:00")).toBe(86_400_000);
    expect(parseTimeSpan("05:07:30.5")).toBe(((5 * 60 + 7) * 60 + 30.5) * 1000);
    expect(parseTimeSpan("-00:01:00")).toBe(-60_000);
    expect(parseTimeSpan("tomorrow")).toBeNull();
    expect(parseTimeSpan(null)).toBeNull();
    expect(formatWait(86_400_000)).toBe("1d 0h");
    expect(formatWait(((5 * 60 + 7) * 60 + 30) * 1000)).toBe("5h 08m");
    expect(formatWait(1_000)).toBe("1m");
  });

  it("shows a running wait as blocked until its end, with the time remaining when evaluated", () => {
    const view = buildCoolingOffView(activeWait, "live")!;
    expect(view.severity).toBe("blocked");
    expect(view.label).toBe(`Cooling off until ${formatTimestamp("2026-12-25T08:00:00Z")}`);
    expect(view.detail).toContain("Approval is refused until then (5h 08m remaining when evaluated).");
    expect(view.detail).toContain("Strategy revision sa1-abc was first run");
    expect(view.detail).toContain("Live promotions wait 1d 0h after every change of the strategy.");
  });

  it("shows an elapsed wait as clear, says when no wait is configured for live, and shows nothing for paper", () => {
    const elapsed = buildCoolingOffView({ ...activeWait, remaining: "00:00:00", isActive: false, strategyArtifactId: null }, "live")!;
    expect(elapsed).toMatchObject({ severity: "ready", label: "Cooling-off elapsed" });
    expect(elapsed.detail).toContain("This strategy revision was first run");
    expect(buildCoolingOffView(null, "Live")).toEqual({
      severity: "info", label: "No cooling-off", detail: "This host applies no cooling-off wait to live promotions."
    });
    expect(buildCoolingOffView(null, "paper")).toBeNull();
    expect(buildCoolingOffView(undefined, null)).toBeNull();
  });

  it("reads the ordinal mode an older host wrote instead of throwing", () => {
    expect(buildCoolingOffView(null, 2)).toMatchObject({ severity: "info", label: "No cooling-off" });
    expect(buildCoolingOffView(null, 1)).toBeNull();
    expect(() => buildCoolingOffView(null, { mode: "live" })).not.toThrow();
  });

  it("renders the review for an evaluation whose modes arrive as ordinals", () => {
    const ordinal = evaluation({ coolingOff: null, theses: [] }) as unknown as Record<string, unknown>;
    ordinal.sourceMode = 1;
    ordinal.targetMode = 2;
    render(<PromotionGovernanceEvidence evaluation={ordinal as unknown as PromotionEvaluationResult} />);
    expect(screen.getByRole("status", { name: "Cooling-off" })).toHaveTextContent("No cooling-off");
  });
});

describe("linked theses", () => {
  it("states the relation, expectation and how much was tried, counting withdrawn versions as trials", () => {
    const [view] = buildPromotionThesisViews([thesis]);
    expect(view).toMatchObject({
      relation: "This run's strategy version was put forward under it",
      status: "Open; no conclusion recorded",
      expectation: "Expects a net return above zero",
      trials: "2 version(s) put forward · 1 withdrawn (still trials) · 14 backtest(s) of those versions · 3 of other versions of the same strategies"
    });
    const [concluded] = buildPromotionThesisViews([{ ...thesis, status: "concluded", latestConclusion: "supported-so-far", expectedSign: null, withdrawnCandidateCount: 0 }]);
    expect(concluded!.status).toBe("Concluded; latest conclusion: Supported so far");
    expect(concluded!.expectation).toBeNull();
    expect(concluded!.trials).not.toContain("withdrawn");
    expect(buildPromotionThesisViews(null)).toEqual([]);
  });
});

describe("PromotionGovernanceEvidence", () => {
  it("shows the blocked wait and the linked thesis with its trial count", () => {
    render(<PromotionGovernanceEvidence evaluation={evaluation()} />);
    const section = screen.getByRole("region", { name: "Cooling-off and investment theses" });

    expect(within(section).getByRole("status", { name: "Cooling-off" })).toHaveTextContent("Cooling off until");
    const item = within(within(section).getByRole("list", { name: "Investment theses this run was researched under" }))
      .getByRole("listitem", { name: "Short-horizon reversal in liquid ETFs" });
    expect(item).toHaveTextContent("Trials: 2 version(s) put forward");
    expect(item).toHaveTextContent("Invalidated by: Net returns at or below zero after costs.");
    expect(item).toHaveTextContent("3 versions were put forward under this thesis and 17 backtests were run.");
  });

  it("says no thesis is linked, and shows no cooling-off line for a paper promotion", () => {
    render(<PromotionGovernanceEvidence evaluation={evaluation({ targetMode: "paper", coolingOff: null, theses: [] })} />);
    expect(screen.getByText("No investment thesis is linked to this run. A thesis is never required to promote.")).toBeInTheDocument();
    expect(screen.queryByRole("status", { name: "Cooling-off" })).not.toBeInTheDocument();
  });
});

describe("live grant on the promotion history detail", () => {
  const record = {
    promotionId: "promo-1", strategyId: "strat-1", strategyName: "Reversal", sourceRunType: "paper", targetRunType: "live",
    promotedAt: "2026-12-01T00:00:00Z", decision: "Approved",
    liveAuthorizationStatus: { state: "Active" },
    liveAuthorization: {
      fundAccountId: "53bf0251-17f6-4fb7-8dbe-6fb4966e2749", allowedSymbols: ["AAPL", "MSFT"], maxOrderNotional: 1200,
      maxGrossExposure: 25000, currency: "USD", expiresAt: "2027-01-02T00:00:00Z"
    }
  } as unknown as PromotionRecord;

  it("shows the run capital budget the grant set, and says so when it set none", () => {
    expect(buildLiveAuthorizationFields(record)).toEqual([
      { label: "Live authorization", value: "AAPL, MSFT · USD 1,200 per order · expires 2027-01-02T00:00:00Z · Active" },
      { label: "Run capital budget", value: "USD 25,000 gross exposure (holdings at mark plus working opening orders)" }
    ]);
    const unbudgeted = { ...record, liveAuthorization: { ...record.liveAuthorization!, maxGrossExposure: null } } as PromotionRecord;
    expect(buildLiveAuthorizationFields(unbudgeted)[1]!.value).toBe("None set: the run is limited by the per-order ceiling and account controls");
    expect(buildPromotionHistoryDetail(record).fields.map((field) => field.label)).toContain("Run capital budget");
  });

  it("adds nothing for a promotion without a live grant", () => {
    const paper = { ...record, targetRunType: "paper", liveAuthorization: null } as PromotionRecord;
    expect(buildLiveAuthorizationFields(paper)).toEqual([]);
    expect(buildPromotionHistoryDetail(paper).fields.map((field) => field.label)).not.toContain("Run capital budget");
  });
});
