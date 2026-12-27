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
