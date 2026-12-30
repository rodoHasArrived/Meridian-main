import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import fixture from "../../../../../tests/fixtures/workstation/security-conflict-review.json";
import { ApiError } from "@/lib/api-errors";
import {
  workstationSecurityMasterInstrumentPassportEndpoint, workstationSecurityMasterTrustSnapshotEndpoint
} from "@/lib/workstation-endpoints";
import type { InstrumentPassport, SecurityMasterConflictAssessment, SecurityMasterTrustSnapshot } from "@/types";
import type { SecurityMasterDrillInServices, SecurityMasterServices } from "./accounting-screen.security-master";
import { SecurityMasterBulkReview } from "./security-master-bulk-review";
import { useSecurityConflictQueue } from "./security-master-conflict-queue";
import { matchesSelection, useSecurityReviewEvidence } from "./security-master-review-evidence";

const { securityId, fundProfileId } = fixture;

function snapshot(fund: string, rows = fixture.rows): SecurityMasterTrustSnapshot {
  const assessments: SecurityMasterConflictAssessment[] = rows.map(row => ({
    conflict: {
      conflictId: row.conflictId, securityId, fieldPath: "Identifiers.Primary", conflictKind: "IdentifierMismatch",
      providerA: "golden-edm", valueA: "BRK-B", providerB: "vendor", valueB: "BRK/B",
      detectedAt: "2026-08-04T12:00:00Z", status: "Open"
    },
    currentWinningValue: "BRK-B", challengerValue: "BRK/B", currentWinningSource: "golden-edm",
    challengerSource: "vendor", recommendation: "DismissAsEquivalent", recommendedResolution: "Dismiss",
    recommendedWinner: "golden-edm", impactSeverity: "None", impactSummary: "", impactDetail: "",
    isBulkEligible: row.isBulkEligible, bulkIneligibilityReason: row.bulkIneligibilityReason
  }));
  return {
    securityId, retrievedAtUtc: "2026-08-04T12:00:00Z", conflictAssessments: assessments,
    downstreamImpact: { fundProfileId: fund, isScoped: true }
  };
}

function clients() {
  const read = vi.fn<SecurityMasterDrillInServices["getTrustSnapshot"]>().mockResolvedValue(snapshot(fundProfileId));
  const passport = vi.fn<SecurityMasterDrillInServices["getInstrumentPassport"]>().mockResolvedValue({ securityId } as InstrumentPassport);
  const apply = vi.fn<NonNullable<SecurityMasterServices["resolveBulk"]>>().mockResolvedValue(fixture.result);
  const getConflicts = vi.fn<SecurityMasterServices["getConflicts"]>().mockResolvedValue([]);
  const resolveConflict = vi.fn<SecurityMasterServices["resolveConflict"]>();
  const services: SecurityMasterServices = {
    getIdentity: vi.fn(), search: vi.fn(), getConflicts, resolveConflict, resolveBulk: apply
  };
  const drillIn: SecurityMasterDrillInServices = {
    getTrustSnapshot: read, getInstrumentPassport: passport, getCorporateActions: vi.fn(),
    getTradingParameters: vi.fn(), getReferenceDataCoverage: vi.fn()
  };
  function Review({ fund = fundProfileId, operator = "operator-a" }: { fund?: string; operator?: string }) {
    const scope = { operator, fundProfileId: fund, sessionKey: operator };
    const key = JSON.stringify([securityId, scope]);
    const evidence = useSecurityReviewEvidence(true, securityId, scope, drillIn);
    const queue = useSecurityConflictQueue(true, key, scope, services, evidence.trustSnapshot, evidence.refreshEvidence);
    return (
      <>
        {evidence.trustSnapshotLoading && <p>Loading selection</p>}
        {evidence.trustSnapshotError && <p role="alert">{evidence.trustSnapshotError.summary}</p>}
        {evidence.instrumentPassportError && <p role="alert">{evidence.instrumentPassportError.summary}</p>}
        <button onClick={() => void queue.resolveConflict(fixture.rows[0].conflictId, "Dismiss", "Equivalent")}>Dismiss</button>
        <button onClick={() => void queue.refreshConflicts()}>Refresh conflicts</button>
        <SecurityMasterBulkReview key={key} review={queue.bulkReview} />
      </>
    );
  }
  return { read, passport, apply, getConflicts, resolveConflict, Review };
}

async function openReview() {
  const preview = await screen.findByRole("button", { name: "Review eligible conflicts" });
  await waitFor(() => expect(preview).toBeEnabled());
  fireEvent.click(preview);
  return screen.findByRole("button", { name: "Apply eligible resolutions" });
}

describe("Security Master scoped conflict review", () => {
  it("binds both reads to the selected fund and preserves unscoped routes", () => {
    for (const endpoint of [workstationSecurityMasterTrustSnapshotEndpoint, workstationSecurityMasterInstrumentPassportEndpoint]) {
      const path = endpoint(securityId);
      expect(path).not.toContain("?");
      const scoped = new URL(endpoint(securityId, " fund-a & b "), "http://localhost");
      expect(scoped.pathname).toBe(path);
      expect(scoped.searchParams.get("fundProfileId")).toBe("fund-a & b");
    }
  });

  it.each(["usage", "model", "entitlement"])("rejects both embedded and separate passports carrying foreign %s evidence", async field => {
    const { read, passport, Review } = clients();
    const wrong = {
      securityId,
      usage: { isScoped: true, fundProfileId: field === "usage" ? "foreign" : fundProfileId },
      operatingModel: {
        securityId, fundProfileId: field === "model" ? "foreign" : fundProfileId,
        entitlementApplicability: [{ fundProfileId: field === "entitlement" ? "foreign" : fundProfileId }]
      }
    } as InstrumentPassport;
    read.mockResolvedValue({ ...snapshot(fundProfileId), instrumentPassport: wrong });
    passport.mockResolvedValue(wrong);
    render(<Review />);
    expect(await screen.findByText(/Trust snapshot did not match/)).toBeVisible();
    expect(await screen.findByText(/Instrument passport did not match/)).toBeVisible();
    expect(screen.queryByRole("button", { name: "Review eligible conflicts" })).not.toBeInTheDocument();
  });

  it("directs an entirely ineligible selection to individual review without a bulk action", async () => {
    const { read, apply, Review } = clients();
    read.mockResolvedValue(snapshot(fundProfileId, [fixture.rows[1]]));
    render(<Review />);
    expect(await screen.findByText(/This conflict requires individual review/)).toBeVisible();
    expect(screen.getByText(/Manual review required for this field/)).toBeVisible();
    expect(screen.queryByText(/qualify for bulk resolution/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review eligible conflicts" })).not.toBeInTheDocument();
    expect(apply).not.toHaveBeenCalled();
  });

  it("shows the shared eligibility and reasons, confirms once, then reads new evidence", async () => {
    const { read, passport, apply, Review } = clients();
    read.mockResolvedValueOnce(snapshot(fundProfileId)).mockResolvedValue(snapshot(fundProfileId, [fixture.rows[1]]));
    render(<Review />);
    expect(await screen.findByText(/2 of 3 conflicts qualify/)).toBeVisible();
    expect(screen.getByText(/Manual review required for this field/)).toBeVisible();
    for (const call of [read, passport]) {
      expect(call).toHaveBeenCalledWith(securityId, expect.objectContaining({ fundProfileId, signal: expect.any(AbortSignal) }));
    }
    const confirm = await openReview();
    expect(apply).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText(/Resolution note/), { target: { value: " reviewed " } });
    fireEvent.click(confirm);
    fireEvent.click(confirm);
    expect(await screen.findByText(/1 of 2 requested conflict.*1 skipped/)).toBeVisible();
    expect(screen.getByText("The winning value changed after preview.")).toBeVisible();
    expect(apply).toHaveBeenCalledTimes(1);
    expect(apply).toHaveBeenCalledWith({
      conflictIds: [fixture.rows[0].conflictId, fixture.rows[2].conflictId],
      resolvedBy: "operator-a", reason: "reviewed", fundProfileId
    }, { signal: expect.any(AbortSignal) });
    await waitFor(() => expect(read).toHaveBeenCalledTimes(2));
    expect(passport).toHaveBeenCalledTimes(2);
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    expect(await screen.findByText(/This conflict requires individual review/)).toBeVisible();
  });

  it("cancels queue reads and individual decisions when the active operator changes", async () => {
    const { read, getConflicts, resolveConflict, Review } = clients();
    getConflicts.mockReturnValueOnce(new Promise(() => {}));
    let complete!: (value: SecurityMasterConflictAssessment["conflict"]) => void;
    resolveConflict.mockReturnValueOnce(new Promise(resolve => { complete = resolve; }));
    const view = render(<Review />);
    view.rerender(<Review operator="operator-b" />);
    expect(getConflicts.mock.calls[0][0]?.signal?.aborted).toBe(true);
    expect(await screen.findByText(/2 of 3 conflicts qualify/)).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
    expect(resolveConflict).toHaveBeenCalledWith(expect.objectContaining({ resolvedBy: "operator-b" }),
      expect.objectContaining({ signal: expect.any(AbortSignal) }));
    view.rerender(<Review operator="operator-c" />);
    expect(resolveConflict.mock.calls[0][1]?.signal?.aborted).toBe(true);
    await act(async () => complete(snapshot(fundProfileId).conflictAssessments![0].conflict));
    expect(read).toHaveBeenCalledTimes(3);
    expect(await screen.findByText(/2 of 3 conflicts qualify/)).toBeVisible();
  });

  it("leaves an unauthorized decision open without showing raw error details", async () => {
    const { apply, Review, read } = clients();
    apply.mockRejectedValue(new ApiError({ status: 403, path: "/conflicts", detail: "private reason" }));
    render(<Review />);
    fireEvent.click(await openReview());
    expect(await screen.findByText(/Permission denied/)).toBeVisible();
    expect(screen.queryByText(/private reason/)).toBeNull();
    expect(read).toHaveBeenCalledTimes(1);
  });

  it("rejects a late, duplicate or wrong-fund read and supports explicit refresh", async () => {
    const { read, passport, Review } = clients();
    let complete!: (value: SecurityMasterTrustSnapshot) => void;
    read.mockReturnValueOnce(new Promise(resolve => { complete = resolve; }))
      .mockResolvedValueOnce(snapshot("fund-beta", [fixture.rows[1]]));
    const view = render(<Review />);
    expect(screen.getByText("Loading selection")).toBeVisible();
    view.rerender(<Review fund="fund-beta" />);
    expect(read.mock.calls[0][1].signal.aborted).toBe(true);
    expect(passport.mock.calls[0][1].signal.aborted).toBe(true);
    await act(async () => complete(snapshot(fundProfileId)));
    expect(await screen.findByText(/This conflict requires individual review/)).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Refresh conflicts" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("did not match");
    expect(screen.queryByText(/qualify for bulk/)).toBeNull();
    expect(matchesSelection(snapshot(fundProfileId, [fixture.rows[0], fixture.rows[0]]), securityId, fundProfileId)).toBe(false);
  });

  it("cancels a pending submission on scope change and ignores a late receipt", async () => {
    const { read, apply, Review } = clients();
    let complete!: (value: typeof fixture.result) => void;
    apply.mockReturnValue(new Promise(resolve => { complete = resolve; }));
    const view = render(<Review />);
    fireEvent.click(await openReview());
    read.mockResolvedValue(snapshot("fund-beta", [fixture.rows[1]]));
    view.rerender(<Review fund="fund-beta" />);
    expect(apply.mock.calls[0][1]?.signal?.aborted).toBe(true);
    await act(async () => complete(fixture.result));
    expect(await screen.findByText(/This conflict requires individual review/)).toBeVisible();
    expect(screen.queryByText(/1 of 2 requested/)).toBeNull();
    expect(read).toHaveBeenCalledTimes(2);
  });
});
