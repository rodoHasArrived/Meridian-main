import { fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { getSecurityRevisionUsage, type SecurityRevisionUsage } from "@/lib/api/security-revision-usage.api";
import { SecurityRevisionUsagePanel } from "./security-revision-usage-panel";

const usage: SecurityRevisionUsage = {
  securityId: "sec-1", version: 3, truncated: false,
  items: [{ kind: "AccountingProjection", id: "p-1", label: "Coupon accrual, November 2026", asOf: "2026-11-30", status: "Posted", journalEntryId: "je-9", route: "/accounting/ledger?journalEntryId=je-9" }],
  untraced: [{ kind: "OpenLot", reason: "Lots keep no security version." }]
};
const panel = (load: typeof getSecurityRevisionUsage, securityId = "sec-1") => (
  <MemoryRouter><SecurityRevisionUsagePanel securityId={securityId} versions={[1, 3, 3, 2, 0]} load={load} /></MemoryRouter>
);

describe("SecurityRevisionUsagePanel", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("lists the records that used the chosen version beside what it cannot trace", async () => {
    const load = vi.fn().mockResolvedValue(usage);
    render(panel(load));
    expect(load).not.toHaveBeenCalled();
    expect(screen.getAllByRole("option").map((option) => option.textContent)).toEqual(["Choose a version", "Version 3", "Version 2", "Version 1"]);

    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });

    expect(await screen.findByText("1 traced record used version 3.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Coupon accrual, November 2026" })).toHaveAttribute("href", "/accounting/ledger?journalEntryId=je-9");
    expect(screen.getByRole("region", { name: "Not traced" })).toHaveTextContent("Open lot: Lots keep no security version.");
  });

  it("shows the gaps when nothing was traced, and never calls a truncated list complete", async () => {
    const { rerender } = render(panel(vi.fn().mockResolvedValue({ ...usage, items: [] })));
    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });
    expect(await screen.findByText("No traced record used this version.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Not traced" })).toHaveTextContent("Lots keep no security version.");

    rerender(panel(vi.fn().mockResolvedValue({ ...usage, truncated: true })));
    expect(await screen.findByText(/There are more\./)).toBeInTheDocument();
  });

  it("drops the choice when another security is selected", async () => {
    const load = vi.fn().mockResolvedValue(usage);
    const { rerender } = render(panel(load));
    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });
    await screen.findByText("1 traced record used version 3.");
    rerender(panel(load, "sec-2"));
    expect(screen.getByText(/Choose a version to list/)).toBeInTheDocument();
    expect(load).toHaveBeenCalledTimes(1);
  });

  it("requests the revision route and refuses an answer about another revision", async () => {
    const fetchMock = vi.fn().mockImplementation(() => Promise.resolve(new Response(JSON.stringify(usage), { status: 200, headers: { "Content-Type": "application/json" } })));
    vi.stubGlobal("fetch", fetchMock);
    await expect(getSecurityRevisionUsage("sec-1", 3)).resolves.toEqual(usage);
    expect(String(fetchMock.mock.calls[0][0])).toContain("/api/security-master/sec-1/revisions/3/usage");
    await expect(getSecurityRevisionUsage("sec-1", 2)).rejects.toThrow("different revision");
  });
});
