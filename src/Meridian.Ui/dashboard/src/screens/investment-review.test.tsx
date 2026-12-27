import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { InvestmentReview } from "./investment-review";

afterEach(() => vi.unstubAllGlobals());

it.each(["F", "E", "G", "H", "K"])("%s replays, cancels and discards late evidence", async family => {
  const result = {
    cutoff: "2024-02-29T12:00Z", version: "1",
    snapshot: { scope: { family, account: "A", currency: "USD", instrumentRevision: "asset" },
      revision: 1, policy: "test", source: "source", asOf: "2024-02-29" },
    lines: [{ label: "Reviewed balance", value: "965", unit: "money", evidence: "source" }]
  };
  const response = { ok: true, status: 200, json: async () => result };
  let release = () => {};
  const late = () => new Promise(resolve => { release = () => resolve(response); });
  const request = vi.fn().mockResolvedValueOnce(response).mockImplementationOnce(late)
    .mockResolvedValueOnce(response).mockImplementationOnce(late);
  vi.stubGlobal("fetch", request);
  const view = render(<InvestmentReview key="A" account="A" />);
  fireEvent.click(screen.getByText("Review investment evidence"));
  const form = view.container.querySelector("form")!;
  for (const [name, value] of Object.entries({ family, entity: "entity", instrumentRevision: "asset",
    population: "lot", currency: "USD", asOf: "2024-02-29", cutoff: "2024-02-29T12:00" })) {
    fireEvent.change(form.elements.namedItem(name) as HTMLElement, { target: { value } });
  }
  fireEvent.submit(form);
  expect(await screen.findByText("965")).toBeTruthy();
  expect(screen.getByText("Export full review")).toBeTruthy();
  fireEvent.submit(form);
  fireEvent.click(screen.getByText("Cancel"));
  release();
  expect(request.mock.calls[1][1].signal.aborted).toBe(true);
  fireEvent.submit(form);
  expect(await screen.findByText("965")).toBeTruthy();
  fireEvent.submit(form);
  view.rerender(<InvestmentReview key="B" account="B" />);
  release();
  await waitFor(() => expect(request.mock.calls[3][1].signal.aborted).toBe(true));
  expect(screen.queryByText("965")).toBeNull();
  expect(screen.queryByText("Export full review")).toBeNull();
  for (const [url, options] of request.mock.calls) {
    expect(url).toContain("family=" + family);
    expect(options.cache).toBe("no-store");
    expect(options.method ?? "GET").toBe("GET");
  }
});

it.each(["Next lines", "Export full review", "Selected evidence"])("rechecks the source before %s", async action => {
  const result = {
    cutoff: "2024-02-29T12:00Z", version: "2", ownerVersion: "owner-version",
    snapshot: { scope: { account: "A", currency: "USD", instrumentRevision: "asset", family: "K" },
      revision: 1, policy: "review", source: "source", asOf: "2024-02-29", known: "2024-02-29T12:00Z" },
    lines: Array.from({ length: 26 }, (_, i) => ({ label: "Claim " + i, value: "10", unit: "shares", evidence: "proof" }))
  };
  const request = vi.fn().mockResolvedValueOnce({ ok: true, status: 200, json: async () => result })
    .mockResolvedValueOnce({ ok: true, status: 200, json: async () => ({ ...result, ownerVersion: "replacement" }) });
  vi.stubGlobal("fetch", request);
  const view = render(<InvestmentReview account="A" />);
  fireEvent.click(screen.getByText("Review investment evidence"));
  fireEvent.submit(view.container.querySelector("form")!);
  fireEvent.click(await screen.findByText(action));
  expect(await screen.findByText(/Evidence changed or access is unavailable/)).toBeTruthy();
  expect(screen.queryByText("Claim 0")).toBeNull();
  expect(screen.queryByText("Claim 25")).toBeNull();
  expect(screen.queryByText("Export full review")).toBeNull();
  expect(request).toHaveBeenCalledTimes(2);
});

it.each([
  ["E", "Display basis", "per share", "Next quarter", "3000", "money"],
  ["F", "Book basis", "cost", "Cost unexplained", "-3", "money"],
  ["G", "Show", "maturity", "Contract balloon", "60000", "money"],
  ["H", "Show", "due", "Due 2024-03-01 investment", "50", "money"],
  ["K", "Show", "cover", "Additional calls", "48", "contracts"]
])("%s refreshes evidence for a filtered view", async (family, selector, filter, label, value, unit) => {
  const result = {
    cutoff: "2024-02-29T12:00Z", version: "2", ownerVersion: "verified", documentId: "terms",
    snapshot: { scope: { account: "A", currency: "USD", instrumentRevision: "asset", family },
      revision: 1, policy: "review", source: "source", asOf: "2024-02-29", known: "2024-02-29T12:00Z" },
    lines: [{ label, value, unit, evidence: "line" },
      { label: "Unused", value: "0", unit: "per share", evidence: "other" }]
  };
  const request = vi.fn().mockResolvedValue({ ok: true, status: 200, json: async () => result });
  vi.stubGlobal("fetch", request);
  const view = render(<InvestmentReview account="A" />);
  fireEvent.click(screen.getByText("Review investment evidence"));
  const form = view.container.querySelector("form")!;
  fireEvent.change(form.elements.namedItem("family") as HTMLElement, { target: { value: family } });
  fireEvent.submit(form);
  fireEvent.change(await screen.findByLabelText(selector), { target: { value: filter } });
  await waitFor(() => expect(request).toHaveBeenCalledTimes(2));
  await waitFor(() => expect(screen.queryByText("Checking evidence…")).toBeNull());
  expect(screen.getByText(label)).toBeTruthy();
  expect(screen.getAllByText(value).length).toBeGreaterThan(0);
  expect(screen.getByText(/Reviewed document terms/)).toBeTruthy();
});
