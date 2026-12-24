import { fireEvent, render, screen } from "@testing-library/react";
import { matchPath, MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import appSource from "@/app.tsx?raw";
import { getSecurityRevisionUsage, type SecurityRevisionUsage } from "@/lib/api/security-revision-usage.api";
import { SecurityRevisionUsagePanel } from "./security-revision-usage-panel";

// What SecurityRevisionUsageReader returns: dashed kinds, and an API route on certified reports only.
const reportId = "3f0c2a52-6f0e-4a5b-9d1e-5a4f2f1f0c11";
const usage: SecurityRevisionUsage = {
  securityId: "sec-1", version: 3, truncated: false,
  items: [
    { kind: "accounting-event-projection", id: "p-1:1:4", label: "InterestAccrual event", asOf: "2026-11-30", status: "Posted", journalEntryId: "je-9", route: null },
    { kind: "certified-report", id: `${reportId}:2`, label: "Report for 2026-11", asOf: "2026-12-04T10:00:00Z", status: "Published", journalEntryId: "je-9", route: `/api/fund-structure/report-packs/${reportId}` }
  ],
  untraced: [
    { kind: "tax-lot", reason: "Tax lots do not record the security version they were opened or relieved under." },
    { kind: "backtest-run", reason: "2 backtests recorded no security versions." },
    { kind: "backtest-run", reason: "Only the 500 most recent backtests were searched." }
  ]
};
const panel = (load: typeof getSecurityRevisionUsage, securityId = "sec-1", versions = [1, 3, 3, 2, 0]) => (
  <MemoryRouter><SecurityRevisionUsagePanel securityId={securityId} versions={versions} load={load} /></MemoryRouter>
);

describe("SecurityRevisionUsagePanel", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("lists the records that used the chosen version beside what it cannot trace", async () => {
    const load = vi.fn().mockResolvedValue(usage);
    render(panel(load));
    expect(load).not.toHaveBeenCalled();
    expect(screen.getAllByRole("option").map((option) => option.textContent)).toEqual(["Choose a version", "Version 3", "Version 2", "Version 1"]);

    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });

    expect(await screen.findByText("2 traced records used version 3.")).toBeInTheDocument();
    expect(screen.getByText("InterestAccrual event").closest("a")).toBeNull();
    const gaps = screen.getByRole("region", { name: "Not traced" });
    expect(gaps).toHaveTextContent("Tax lot: Tax lots do not record the security version");
    expect(gaps).toHaveTextContent("2 backtests recorded no security versions.");
    expect(gaps).toHaveTextContent("Only the 500 most recent backtests were searched.");
  });

  it("links a certified report to a screen the app routes, never to the API route", async () => {
    render(panel(vi.fn().mockResolvedValue(usage)));
    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });

    const href = (await screen.findByRole("link", { name: "Report for 2026-11" })).getAttribute("href")!;

    expect(href).toBe(`/reporting/evidence?subjectKind=report-pack&subjectId=${reportId}`);
    const routes = [...appSource.matchAll(/<Route path="([^"]+)"/g)].map((match) => match[1]).filter((path) => path !== "*" && !path.endsWith("/*"));
    expect(routes.some((path) => matchPath(path, href.split("?")[0]) !== null)).toBe(true);
    expect(routes.some((path) => matchPath(path, usage.items[1].route!) !== null)).toBe(false);
  });

  it("says when older versions are missing from the list, and reads one that is entered", async () => {
    const load = vi.fn().mockImplementation((_: string, version: number) => Promise.resolve({ ...usage, version }));
    render(panel(load, "sec-1", [120, 119, 118]));

    expect(screen.getByText("The list shows 3 of 120 versions.")).toBeInTheDocument();
    const older = screen.getByLabelText("Other version");
    fireEvent.change(older, { target: { value: "121" } });
    expect(screen.getByRole("button", { name: "Show version" })).toBeDisabled();
    fireEvent.change(older, { target: { value: "40" } });
    fireEvent.click(screen.getByRole("button", { name: "Show version" }));

    expect(await screen.findByText("2 traced records used version 40.")).toBeInTheDocument();
    expect(load).toHaveBeenCalledWith("sec-1", 40, expect.any(AbortSignal));
    expect(screen.getByLabelText("Revision")).toHaveDisplayValue("Version 40");
  });

  it("shows the gaps when nothing was traced, and never calls a truncated list complete", async () => {
    const { rerender } = render(panel(vi.fn().mockResolvedValue({ ...usage, items: [] })));
    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });
    expect(await screen.findByText("No traced record used this version.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Not traced" })).toHaveTextContent("Tax lots do not record");

    rerender(panel(vi.fn().mockResolvedValue({ ...usage, truncated: true })));
    expect(await screen.findByText(/There are more\./)).toBeInTheDocument();
  });

  it("drops the choice when another security is selected", async () => {
    const load = vi.fn().mockResolvedValue(usage);
    const { rerender } = render(panel(load));
    fireEvent.change(screen.getByLabelText("Revision"), { target: { value: "3" } });
    await screen.findByText("2 traced records used version 3.");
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
