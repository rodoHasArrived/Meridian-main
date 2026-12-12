import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { DeclarativeConnectorQuality } from "./data-quality-watch.declarative";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

it("reads retained health once per mount and inspects only the exact selected receipt", async () => {
  const signal = { code: "shape-drift", severity: "warning", detail: "Required field missing", receiptId: "receipt-2" };
  const get = vi.fn(async (input: RequestInfo | URL) => {
    const path = String(input);
    if (path.endsWith("/health")) return Response.json({ evidenceRetained: true, instances: [{
      instanceId: "prices", status: "degraded", lastAdmittedUtc: "2026-11-03T15:00:00Z",
      unverifiableEntries: 0, signals: [signal, signal]
    }] });
    if (path.endsWith("/prices/receipts")) return Response.json({ receipts: [
      { receiptId: "receipt-1", instanceId: "prices", instanceRevision: "unrelated-revision" },
      { receiptId: "receipt-2", instanceId: "prices", instanceRevision: "selected-revision",
        definitionRevision: "definition-2", requestedSymbol: "SPY", outcome: "rejected",
        rowsAdmitted: 0, receivedAtUtc: "2026-11-04T15:00:00Z" }
    ] });
    throw new Error(`Unexpected request ${path}`);
  });
  vi.stubGlobal("fetch", get);

  const opened = render(<DeclarativeConnectorQuality />);
  expect(await screen.findByText("Provider response changed")).toBeTruthy();
  expect(get).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole("button", { name: "Inspect receipt" }));
  expect(await screen.findByText("selected-revision")).toBeTruthy();
  expect(screen.queryByText("unrelated-revision")).toBeNull();

  opened.unmount();
  render(<DeclarativeConnectorQuality />);
  expect(await screen.findAllByText("Provider response changed")).toHaveLength(1);
  await waitFor(() => expect(get).toHaveBeenCalledTimes(3));
  const readMethods = get.mock.calls.map(([input]) => input instanceof Request ? input.method : "GET");
  expect(readMethods).toEqual(["GET", "GET", "GET"]);
});

it("reports restricted connector evidence without offering an outage retry", async () => {
  vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(null, { status: 403 })));
  render(<DeclarativeConnectorQuality />);
  expect(await screen.findByText("Connector evidence requires provider configuration access.")).toBeTruthy();
  expect(screen.queryByRole("button", { name: "Retry loading connector health" })).toBeNull();
});
