import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { getSecurityBondReadiness, type SecurityBondReadiness } from "@/lib/api/security-bond-readiness.api";
import { SecurityBondReadinessPanel } from "./security-bond-readiness-panel";

const request = { securityId: "bond", asOf: "2026-02-01T12:00:00Z", knownAt: "2026-02-03T12:00:00Z", fundProfileId: "Fund A & B" };
const response: SecurityBondReadiness = {
  ...request,
  securityVersion: 3, couponKind: "Floating", termsValidFrom: "2026-01-15T00:00:00Z", termsRecordedAt: "2026-01-16T00:00:00Z",
  workflows: [
    { workflow: "ContractualIncomeProjection", status: "Blocked", code: "HistoricalFixingMissing", reason: "Supply the January SOFR fixing." },
    { workflow: "QuotedValuation", status: "Ready", code: "QuoteEligible", reason: "A fresh quote supports valuation per 100 of face.",
      modelVersion: "v4", evidenceAsOf: "2026-02-01T10:00:00Z" }
  ]
};
function form(load: typeof getSecurityBondReadiness, key = "session-1") {
  return <SecurityBondReadinessPanel key={key} securityId={request.securityId} fundProfileId={request.fundProfileId} load={load} />;
}
function setDates() {
  fireEvent.change(screen.getByLabelText("Economic date (UTC)"), { target: { value: "2026-02-01T12:00" } });
  fireEvent.change(screen.getByLabelText("Knowledge cutoff (UTC)"), { target: { value: "2026-02-03T12:00" } });
}
function stubResult(value: unknown) {
  const fetch = vi.fn().mockImplementation(async () => new Response(JSON.stringify(value), { status: 200, headers: { "Content-Type": "application/json" } }));
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

describe("Bond workflow readiness", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("checks both workflows on demand and drops evidence on a cutoff edit", async () => {
    const load = vi.fn().mockResolvedValue(response);
    render(form(load));
    setDates();
    expect(load).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Check readiness" }));
    expect(await screen.findByText("Revision 3")).toBeInTheDocument();
    expect(load).toHaveBeenCalledWith(request, expect.any(AbortSignal));
    expect(screen.getByText("Blocked")).toBeInTheDocument();
    expect(screen.getByText("Supply the January SOFR fixing.")).toBeInTheDocument();
    expect(screen.getByText("Ready")).toBeInTheDocument();
    expect(screen.getByText(/per 100 of face/)).toBeInTheDocument();
    expect(screen.getByText(/do not authorize trades/)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Economic date (UTC)"), { target: { value: "2026-02-02T12:00" } });
    expect(screen.queryByText("Revision 3")).not.toBeInTheDocument();
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
  });

  it("discards a delayed result after an edit or a switch of session", async () => {
    let finish!: (value: SecurityBondReadiness) => void;
    const load = vi.fn().mockImplementation(() => new Promise(resolve => { finish = resolve; }));
    const { rerender } = render(form(load));
    setDates();
    fireEvent.click(screen.getByRole("button", { name: "Check readiness" }));
    expect(screen.getByRole("status")).toHaveTextContent("Checking");
    fireEvent.change(screen.getByLabelText("Knowledge cutoff (UTC)"), { target: { value: "2026-02-04T12:00" } });
    expect(load.mock.calls[0][1].aborted).toBe(true);
    await act(async () => finish(response));
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Check readiness" }));
    rerender(form(load, "session-2"));
    expect(load.mock.calls[1][1].aborted).toBe(true);
    await act(async () => finish(response));
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
  });

  it("rejects future knowledge and permits retry after a service failure", async () => {
    const load = vi.fn().mockRejectedValueOnce(new Error("Unavailable")).mockResolvedValueOnce(response);
    render(form(load));
    fireEvent.change(screen.getByLabelText("Knowledge cutoff (UTC)"), { target: { value: "2999-02-03T12:00" } });
    fireEvent.click(screen.getByRole("button", { name: "Check readiness" }));
    expect(screen.getByRole("alert")).toHaveTextContent("future");
    expect(load).not.toHaveBeenCalled();
    setDates();
    fireEvent.click(screen.getByRole("button", { name: "Check readiness" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Check unavailable");
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText("Ready")).toBeInTheDocument();
  });

  it("uses the passport route with explicit cutoffs and a safely encoded pricing scope", async () => {
    const fetch = stubResult(response);
    await expect(getSecurityBondReadiness(request)).resolves.toEqual(response);
    const url = new URL(fetch.mock.calls[0][0], "https://example.test");
    expect(url.pathname).toBe("/api/workstation/security-master/securities/bond/passport/bond-readiness");
    expect(Object.fromEntries(url.searchParams)).toEqual({ asOf: request.asOf, knownAt: request.knownAt, fundProfileId: request.fundProfileId });
  });

  it.each([
    { securityId: "other" }, { fundProfileId: null }, { knownAt: request.asOf }, { asOf: request.knownAt },
    { termsRecordedAt: "2026-02-04T00:00:00Z" }, { securityVersion: null }, { workflows: [] },
    { workflows: [response.workflows[0], response.workflows[0]] },
    { workflows: [response.workflows[0], { ...response.workflows[1], evidenceAsOf: request.knownAt }] },
    { workflows: [{ ...response.workflows[0], status: "Ready", evidenceAsOf: "2026-02-04T12:00:00Z" }, response.workflows[1]] },
    { workflows: [response.workflows[0], { ...response.workflows[1], status: "Approved" }] }
  ])("refuses mismatched or incomplete evidence %#", async patch => {
    stubResult({ ...response, ...patch });
    await expect(getSecurityBondReadiness(request)).rejects.toThrow();
  });
});
