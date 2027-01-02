import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import { SecurityPassportEditorLauncher } from "./security-passport-editor-launcher";
import { SecurityImpactPreview } from "./security-impact-preview";

const receiptId = "a".repeat(64);
const receipt = {
  contentSha256: receiptId, dependencyFingerprint: "b".repeat(64), securityId: "security-a", revisionId: "rev-a", canonicalVersion: 2,
  capturedAt: "2026-09-15T09:00:00Z", asOf: "2026-09-15", books: { completeness: "Partial", basis: "Test book", bookIds: [], issues: [] },
  periods: [], reports: { completeness: "Unavailable", runIds: [], issues: [] }, before: null, after: null, issues: []
};
const term = { termPath: "preferredTerms.dividendRate", referenceField: "dividend_rate", previousValue: "0.0250", proposedValue: "0.035" };
const match = {
  definitionId: "allocation", definitionRevision: "definition-2", evidenceId: "backtest-9", recordedAt: "2026-09-13T10:00:00Z",
  inputs: [{ securityId: receipt.securityId, streamVersion: 2, symbol: "SYN", alias: "pref", termPath: term.termPath,
    referenceField: term.referenceField, sourceValue: "0.025", engineValue: 0.025 }]
};
const lineage = { receiptId, securityId: receipt.securityId, canonicalVersion: 2, changedTerms: [term], matches: [match],
  scannedRecords: 3, unknownRecords: 2, truncated: true };
const source = { ...match, kind: "Backtest", assumptions: { from: "2026-01-01", to: "2026-06-30" },
  definition: { name: "Synthetic allocation" }, backtest: { outcomeFingerprint: "retained-outcome-hash" } };
const lineageRoute = `/api/security-master/impact-previews/${receiptId}/research-lineage`;
const sourceRoute = "/api/workstation/strategy/builder/definitions/allocation/research/evidence/backtest-9";
const historyRoute = `/api/security-master/${receipt.securityId}/published-impacts`;
const published = [{ receiptId, revisionId: receipt.revisionId, canonicalVersion: 2, fieldPath: term.termPath, publishedAt: receipt.capturedAt }];
function setResponses(research: unknown, evidence: unknown = source, status = 200, historicalReceipt = receipt) {
  const fetchMock = vi.fn((url: string, _options: RequestInit) => {
    const payload = url === lineageRoute ? research : url === sourceRoute ? evidence :
      url === historyRoute ? published : url.endsWith("/cash-flow-diff") ? { receiptId, status: "NotBond", periods: [] } : historicalReceipt;
    return Promise.resolve(Response.json(payload, { status: url === lineageRoute ? status : 200 }));
  });
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}
afterEach(() => vi.unstubAllGlobals());

it("opens retained term inputs and the original backtest record from the impact preview using reads only", async () => {
  const user = userEvent.setup();
  const fetch = setResponses(lineage);
  render(<SecurityImpactPreview receiptId={receiptId} />);
  const open = await screen.findByRole("button", { name: "Inspect retained research" });
  expect(fetch.mock.calls.some(([url]) => url === lineageRoute)).toBe(false);
  await user.click(open);
  const record = await screen.findByRole("article", { name: "Research evidence backtest-9" });
  expect(record).toHaveTextContent("Stored 0.025 · Engine input 0.025");
  expect(screen.getByText(/Previous stored value/)).toHaveTextContent("Previous stored value 0.0250 · Proposed 0.035");
  expect(screen.getByText(/3 retained records inspected/)).toHaveTextContent("Records with unknown coverage: 2");
  expect(screen.getByText(/Scan limit reached/)).toBeVisible();
  await user.click(within(record).getByRole("button", { name: "Open retained research evidence" }));
  const detail = await screen.findByRole("region", { name: "Retained backtest record" });
  expect(detail).toHaveTextContent("Synthetic allocation");
  expect(detail).toHaveTextContent("2026-01-01 – 2026-06-30");
  expect(detail).toHaveTextContent("retained-outcome-hash");
  expect(fetch.mock.calls.map(([url]) => url)).toContain(sourceRoute);
  expect(fetch.mock.calls.every(([, options]) => (options.method ?? "GET") === "GET")).toBe(true);
});

it("keeps no matches and unreadable records distinct from zero research impact", async () => {
  setResponses({ ...lineage, changedTerms: [], matches: [] });
  render(<SecurityImpactPreview receiptId={receiptId} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  expect(await screen.findByText(/Overall research impact remains unknown/)).toBeVisible();
  expect(screen.getByText(/no supported changed term/)).toBeVisible();
  expect(screen.queryByRole("button", { name: "Open retained research evidence" })).toBeNull();
});

it.each([
  ["foreign receipt", { ...lineage, receiptId: "c".repeat(64) }],
  ["unrelated canonical version", { ...lineage, canonicalVersion: 9 }],
  ["unrelated source term", { ...lineage, changedTerms: [{ ...term, termPath: "maturity" }] }],
  ["unverified input scalar", { ...lineage, changedTerms: [{ ...term, previousValue: "0.075" }] }]
])("rejects %s and leaves research impact unknown", async (_label, response) => {
  setResponses(response);
  render(<SecurityImpactPreview receiptId={receiptId} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Research impact remains unknown");
  expect(screen.queryByRole("article")).toBeNull();
});

it("does not display backtest detail from a different saved revision", async () => {
  setResponses(lineage, { ...source, definitionRevision: "newer-revision" });
  render(<SecurityImpactPreview receiptId={receiptId} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  await userEvent.click(await screen.findByRole("button", { name: "Open retained research evidence" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("could not be verified");
  expect(screen.queryByText("retained-outcome-hash")).toBeNull();
});

it("allows a failed authorized lookup to be retried without changing receipt inspection", async () => {
  const inspected = vi.fn();
  setResponses({}, source, 403);
  render(<SecurityImpactPreview receiptId={receiptId} onInspected={inspected} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Permission to read");
  setResponses(lineage);
  await userEvent.click(screen.getByRole("button", { name: "Retry research lookup" }));
  expect(await screen.findByRole("article")).toBeVisible();
  expect(inspected).toHaveBeenCalledTimes(1);
});

it("reopens a published correction from a fresh instrument passport without a draft or a command", async () => {
  const fetch = setResponses(lineage);
  render(<SecurityPassportEditorLauncher securityId={receipt.securityId} symbol="SYN" loadVersion={async () => 3} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect published corrections" }));
  const correction = await screen.findByRole("button", { name: "preferredTerms.dividendRate · reviewed version 2" });
  await userEvent.click(correction);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  expect(await screen.findByRole("article")).toHaveTextContent("pref (SYN)");
  expect(fetch.mock.calls.map(([url]) => url)).toContain(historyRoute);
  expect(fetch.mock.calls.every(([, opts]) => (opts.method ?? "GET") === "GET")).toBe(true);
  expect(screen.queryByRole("button", { name: "Refresh impact preview" })).toBeNull();
});

it("looks up the reviewed version on demand alongside a published correction, independently of the receipt", async () => {
  const fetch = setResponses(lineage);
  render(<SecurityPassportEditorLauncher securityId={receipt.securityId} symbol="SYN" loadVersion={async () => 3} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect published corrections" }));
  await userEvent.click(await screen.findByRole("button", { name: /reviewed version 2/ }));
  const lookup = await screen.findByRole("button", { name: "Find records that used version 2" });
  expect(fetch.mock.calls.some(([url]) => url.endsWith("/usage"))).toBe(false);
  fetch.mockImplementationOnce(() => Promise.resolve(Response.json({
    securityId: receipt.securityId, version: 2, truncated: false,
    items: [{ kind: "tax-lot", id: "lot", mutationBatchId: "batch", label: "Acquisition · Primary", status: "Posted" }],
    untraced: [{ kind: "price-receipt", reason: "Earlier price receipts are untraced." }]
  })));
  await userEvent.click(lookup);
  const current = within(screen.getByRole("region", { name: "Current revision usage" }));
  expect(await current.findByText("Acquisition · Primary")).toBeVisible();
  expect(current.getByText(/Earlier price receipts are untraced/)).toBeVisible();
  expect(fetch.mock.calls.at(-1)?.[0]).toBe("/api/security-master/security-a/revisions/2/usage");
  expect(fetch.mock.calls.every(([, opts]) => (opts.method ?? "GET") === "GET")).toBe(true);
  const captured = screen.getByRole("region", { name: "Retained edit impact" });
  expect(captured).not.toContainElement(lookup);
  await userEvent.click(current.getByRole("button", { name: "Close usage" }));
  expect(screen.queryByText("Acquisition · Primary")).toBeNull();
  expect(captured).toBeVisible();
});

it("refuses a published receipt for another instrument before showing financial details", async () => {
  setResponses(lineage, source, 200, { ...receipt, securityId: "other-instrument" });
  render(<SecurityPassportEditorLauncher securityId={receipt.securityId} symbol="SYN" loadVersion={async () => 3} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect published corrections" }));
  await userEvent.click(await screen.findByRole("button", { name: /preferredTerms.dividendRate · reviewed version/ }));
  expect(await screen.findByRole("alert")).toHaveTextContent("does not match this correction");
  expect(screen.queryByRole("button", { name: "Inspect retained research" })).toBeNull();
  expect(screen.queryByRole("region", { name: "Current revision usage" })).toBeNull();
});

it("continues the authorized scan and preserves the first page through a failed continuation", async () => {
  const fetch = setResponses({ ...lineage, nextCursor: "next+part" });
  render(<SecurityImpactPreview receiptId={receiptId} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect retained research" }));
  await screen.findByRole("article");
  fetch.mockImplementationOnce(() => Promise.reject(new Error("offline")));
  await userEvent.click(screen.getByRole("button", { name: "Load more records" }));
  await screen.findByRole("alert");
  expect(screen.getByRole("article")).toHaveTextContent(match.evidenceId);
  fetch.mockImplementationOnce(() => Promise.resolve(Response.json({
    ...lineage, matches: [], scannedRecords: 1, unknownRecords: 0, nextCursor: null, truncated: false
  })));
  await userEvent.click(screen.getByRole("button", { name: "Retry loading more records" }));
  expect(await screen.findByText(/4 retained records inspected/)).toHaveTextContent("Records with unknown coverage: 2");
  expect(screen.queryByRole("button", { name: "Load more records" })).toBeNull();
  expect(fetch.mock.calls.at(-1)?.[0]).toBe(lineageRoute + "?cursor=next%2Bpart");
});

it("loads older published corrections without discarding the inspected receipt", async () => {
  const fetch = setResponses(lineage);
  const fullPage = [published[0], ...Array.from({ length: 19 }, (_, index) => ({
    ...published[0], receiptId: String(index).padStart(64, "0"), revisionId: `earlier-${index}`, fieldPath: `Term ${index}`
  }))];
  fetch.mockImplementationOnce(() => Promise.resolve(Response.json(fullPage)));
  render(<SecurityPassportEditorLauncher securityId={receipt.securityId} symbol="SYN" loadVersion={async () => 3} />);
  await userEvent.click(await screen.findByRole("button", { name: "Inspect published corrections" }));
  await userEvent.click(await screen.findByRole("button", { name: /preferredTerms.dividendRate · reviewed version/ }));
  const lookup = await screen.findByRole("button", { name: "Inspect retained research" });
  fetch.mockImplementationOnce(() => Promise.resolve(Response.json([])));
  await userEvent.click(screen.getByRole("button", { name: "Load earlier published corrections" }));
  expect(screen.queryByRole("button", { name: "Load earlier published corrections" })).toBeNull();
  expect(fetch.mock.calls.at(-1)?.[0]).toBe(historyRoute + "?beforeReceiptId=" + fullPage.at(-1)?.receiptId);
  expect(lookup).toBeVisible();
});
