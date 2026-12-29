import { StrictMode } from "react";
import { fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { SecurityImportPanel } from "./security-import-panel";

const endpoint = "/api/security-master/import/plan";
const row = (sourceRowNumber: number) => ({
  sourceRowNumber, disposition: "Create", primaryIdentifier: "POOL-" + sourceRowNumber,
  issues: [], changedFields: [], candidateSecurityIds: [], matchedSecurityId: null
});
const preview = {
  sourceRowKind: "csvLine", rows: Array.from({ length: 500 }, (_, index) => row(index + 2)),
  parseErrors: ["Missing currency"], parseRefusals: [{ sourceRowNumber: 502, message: "Missing currency" }]
};
const json = (value: unknown, status = 200) => new Response(JSON.stringify(value), {
  status, headers: { "Content-Type": "application/json" }
});
const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));
function select() {
  render(<SecurityImportPanel />);
  fireEvent.click(screen.getByText("Import securities from CSV or JSON"));
  const file = Object.assign(new File(["ticker\nBOND"], "bonds.csv"), { text: vi.fn().mockResolvedValue("ticker\nBOND") });
  fireEvent.change(screen.getByLabelText("Security file"), { target: { files: [file] } });
  click("Preview file");
  return file;
}
afterEach(() => vi.unstubAllGlobals());

describe("Security file review", () => {
  it("keeps source positions and stages the reviewed file once across pagination and filters", async () => {
    const staged = { ...preview, rows: preview.rows.map(item => ({ ...item, pendingRevisionId: "draft-" + item.sourceRowNumber })) };
    const fetch = vi.fn().mockResolvedValueOnce(json(preview)).mockResolvedValueOnce(json(staged));
    vi.stubGlobal("fetch", fetch);
    const file = select();
    expect(await screen.findByText(/501 rows · 500 new · 1 needs review/)).toBeInTheDocument();
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[0][0]).toBe(endpoint);
    expect(JSON.parse(fetch.mock.calls[0][1].body)).toEqual({ fileContent: "ticker\nBOND", fileExtension: ".csv" });
    click("Next rows");
    expect(screen.getByText("POOL-52")).toBeInTheDocument();
    click("Needs review");
    const invalid = screen.getByRole("row", { name: /Missing currency/ });
    expect(within(invalid).getByText("502")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Review new securities as a batch" })).toBeVisible();
    const alternative = screen.getByText("Stage drafts for individual review");
    expect(alternative.parentElement).not.toHaveAttribute("open");
    expect(fetch).toHaveBeenCalledTimes(1);
    fireEvent.click(alternative);
    expect(screen.getByText(/Each new security needs a separate submission and approval/)).toBeVisible();
    expect(fetch).toHaveBeenCalledTimes(1);
    click("Stage 500 individual drafts");
    expect(await screen.findByText(/500 drafts staged/)).toBeInTheDocument();
    expect(screen.getByText("draft-2")).toBeInTheDocument();
    expect(file.text).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[1][0]).toBe(endpoint + "?stageDrafts=true");
    expect(fetch.mock.calls[1][1].body).toBe(fetch.mock.calls[0][1].body);
    expect(screen.queryByRole("button", { name: /Stage (\d+ )?individual draft/ })).toBeNull();
  });

  it("shows individual changes, owner IDs and warnings without a staging action", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(json({ ...preview, rows: [{
      ...row(4), disposition: "AmendProposal", changedFields: ["couponRate"], matchedSecurityId: "existing-id"
    }, { ...row(8), disposition: "Ambiguous", candidateSecurityIds: ["owner-A", "owner-B"] }] })));
    select();
    expect(await screen.findByText(/Changed fields couponRate.*existing-id/)).toBeInTheDocument();
    expect(screen.getByText(/owner-A.*owner-B/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Stage (\d+ )?individual draft/ })).toBeNull();
  });

  it("does not repeat a possibly partial staging request", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(json({ ...preview, rows: [row(2)] })).mockRejectedValueOnce(new Error("timeout")));
    select();
    fireEvent.click(await screen.findByRole("button", { name: "Stage individual draft" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Some drafts may already exist");
    expect(screen.queryByRole("button", { name: /Stage (\d+ )?individual draft/ })).toBeNull();
  });
});

const batchEndpoint = "/api/security-master/import/batches";
const batchId = "abcdabcd-1111-4111-8111-111111111111";
const source = { workflowId: "12342345-5555-4444-8888-777777777777", fundAccountId: "sample-account", brokerSource: "Test",
  periodId: "55555555-5555-4555-8555-555555555555", ledgerBookId: "test-book" };
const review = (state: string, id = batchId) => ({
  batchId: id, maker: "maker", fileSha256: "a".repeat(64), reviewSha256: (state === "Draft" ? "b" : "c").repeat(64),
  unstagedRows: [], accounting: { ...source, fundProfileId: "sample-fund" },
  rows: [{ sourceRowNumber: 2, revisionId: "revision-2", workflowId: "workflow-2", state, actor: "maker",
    security: { securityId: "security-2", assetClass: "Equity", commonTerms: { displayName: "Listing", currency: "USD" },
      identifiers: [{ value: "POOL-2" }], assetSpecificTerms: { exchange: "NYSE" } } }]
});

describe("Import batch review", () => {
  it("keeps individual staging opt-in if there is no accounting close for the file", async () => {
    const plan = { ...preview, rows: [row(2), row(3)], parseErrors: [], parseRefusals: [] };
    const fetch = vi.fn().mockResolvedValueOnce(json(plan)).mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json({ ...plan, rows: plan.rows.map(r => ({ ...r, pendingRevisionId: "draft-" + r.sourceRowNumber })) }));
    vi.stubGlobal("fetch", fetch);
    select();
    fireEvent.click(await screen.findByRole("button", { name: "Review new securities as a batch" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("No close workflow");
    expect(screen.queryByRole("button", { name: "Stage batch" })).toBeNull();
    const individual = screen.getByText("Stage drafts for individual review");
    expect(individual.parentElement).not.toHaveAttribute("open");
    expect(fetch).toHaveBeenCalledTimes(2);
    fireEvent.click(individual);
    click("Stage 2 individual drafts");
    expect(await screen.findByText(/2 drafts staged/)).toBeInTheDocument();
    expect(fetch.mock.calls[2][0]).toBe(endpoint + "?stageDrafts=true");
    expect(fetch).toHaveBeenCalledTimes(3);
  });

  it("binds the exact file to a book, excludes warnings and changes, then submits only the reviewed drafts", async () => {
    const plan = { ...preview, rows: [row(2), { ...row(3), issues: [{ severity: "Warning", code: "Check", message: "Confirm manually" }] },
      { ...row(4), disposition: "AmendProposal" }] };
    const fetch = vi.fn().mockResolvedValueOnce(json(plan)).mockResolvedValueOnce(json([source]))
      .mockImplementationOnce(async (_path, options) => json({
        plan: { ...plan, rows: [{ ...row(2), pendingRevisionId: "revision-2" }, ...plan.rows.slice(1)] },
        review: review("Draft", JSON.parse(options.body).batchId)
      }))
      .mockImplementationOnce(async (path: string) => json(review("Submitted", path.split("/").at(-2))));
    vi.stubGlobal("fetch", fetch);
    const file = select();
    fireEvent.click(await screen.findByRole("button", { name: "Review new securities as a batch" }));
    fireEvent.click(await screen.findByRole("button", { name: "Stage batch" }));
    expect(await screen.findByText(/1 revision · 1 draft/)).toBeInTheDocument();
    const { batchId: id, ...body } = JSON.parse(fetch.mock.calls[2][1].body);
    expect(body).toEqual({ sourceWorkflowId: source.workflowId, fileContent: "ticker\nBOND", fileExtension: ".csv", eligibleRows: [2] });
    expect(file.text).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[2][0]).toEqual(batchEndpoint);
    expect(screen.queryByRole("button", { name: /Stage (\d+ )?individual draft/ })).toBeNull();
    expect(screen.getByRole("link", { name: /Link for the independent reviewer/ }))
      .toHaveAttribute("href", "/workstation/accounting/security-master?securityImportBatch=" + id);
    fireEvent.change(screen.getByLabelText("Independent reviewer"), { target: { value: "checker" } });
    fireEvent.change(screen.getByLabelText("Review reason"), { target: { value: "Verified issue" } });
    click("Submit 1 draft");
    expect(await screen.findByText(/1 submitted · 0 approved/)).toBeInTheDocument();
    expect(fetch.mock.calls[3][0]).toBe(batchEndpoint + "/" + id + "/submit");
    expect(JSON.parse(fetch.mock.calls[3][1].body)).toEqual({ reviewer: "checker", rationale: "Verified issue", expectedReviewSha256: "b".repeat(64) });
    expect(screen.getByLabelText("Review reason")).toHaveValue("");
  });

  it("only links to a verified review and clears the link when the batch field changes", async () => {
    const fetch = vi.fn().mockResolvedValueOnce(json(review("Submitted"))).mockResolvedValueOnce(json(review("Submitted")));
    vi.stubGlobal("fetch", fetch);
    window.history.replaceState(null, "", "?securityImportBatch=" + batchId.toUpperCase());
    try {
      render(<SecurityImportPanel />);
      const link = { name: "Link for the independent reviewer" };
      expect(await screen.findByRole("link", link))
        .toHaveAttribute("href", "/workstation/accounting/security-master?securityImportBatch=" + batchId);
      const input = screen.getByLabelText("Batch ID");
      fireEvent.change(input, { target: { value: batchId + "&extra=1" } });
      expect(screen.queryByRole("link", link)).toBeNull();
      expect(screen.getByRole("button", { name: "Load batch" })).toBeDisabled();
      expect(fetch).toHaveBeenCalledTimes(1);

      fireEvent.change(input, { target: { value: "11111111-2222-4333-8444-555555555555" } });
      click("Load batch");
      expect(await screen.findByRole("alert")).toBeVisible();
      expect(screen.queryByRole("link", link)).toBeNull();
      expect(screen.queryByRole("button", { name: "Approve 1 submitted" })).toBeNull();
    } finally {
      window.history.replaceState(null, "", "/");
    }
  });

  it("loads an independent review, locks stale actions and keeps approval separate from publication", async () => {
    window.history.replaceState(null, "", "?securityImportBatch=" + batchId);
    try {
      const fetch = vi.fn().mockResolvedValueOnce(json(review("Submitted"))).mockResolvedValueOnce(json({ detail: "Changed" }, 409))
        .mockResolvedValueOnce(json(review("Submitted"))).mockResolvedValueOnce(json(review("Approved")))
        .mockResolvedValueOnce(json(review("Published")));
      vi.stubGlobal("fetch", fetch);
      const panel = render(<StrictMode><SecurityImportPanel /></StrictMode>);
      expect(await screen.findByText(/1 submitted · 0 approved/)).toBeVisible();
      panel.rerender(<StrictMode><SecurityImportPanel /></StrictMode>);
      expect(fetch).toHaveBeenCalledTimes(1);
      expect(fetch.mock.calls[0][0]).toBe(batchEndpoint + "/" + batchId);
      expect(fetch.mock.calls[0][1].cache).toBe("no-store");
      fireEvent.click(screen.getByText("POOL-2 · Listing"));
      expect(screen.getByText(/"exchange": "NYSE"/)).toBeVisible();
      fireEvent.change(screen.getByLabelText("Review reason"), { target: { value: "Matched evidence" } });
      click("Approve 1 submitted");
      expect(await screen.findByRole("alert")).toHaveTextContent(/Reload the batch/);
      expect(screen.getByRole("button", { name: "Approve 1 submitted" })).toBeDisabled();
      click("Reload batch");
      fireEvent.change(await screen.findByLabelText("Review reason"), { target: { value: "Rechecked" } });
      click("Approve 1 submitted");
      expect(await screen.findByText(/1 approved · 0 published/)).toBeInTheDocument();
      expect(fetch).toHaveBeenCalledTimes(4);
      click("Publish 1 approved");
      expect(await screen.findByText(/1 published/)).toBeInTheDocument();
      expect(fetch.mock.calls[4][0]).toBe(batchEndpoint + "/" + batchId + "/publish");
    } finally {
      window.history.replaceState(null, "", "/");
    }
  });
});

it("resumes the same reviewed file after a lost staging response and a partial reload", async () => {
  let id = "";
  const plan = { ...preview, rows: [row(2), row(3)] };
  const fetch = vi.fn().mockResolvedValueOnce(json(plan)).mockResolvedValueOnce(json([source]))
    .mockImplementationOnce(async (_path, options) => {
      id = JSON.parse(options.body).batchId;
      throw new Error("timeout");
    }).mockImplementationOnce(async () => json({ ...review("Draft", id), unstagedRows: [3] }))
    .mockImplementationOnce(async () => {
      const batch = review("Draft", id);
      const second = { ...batch.rows[0], revisionId: "revision-3", sourceRowNumber: 3 };
      return json({ plan: { ...plan, rows: plan.rows.map(r => ({ ...r, pendingRevisionId: "revision-" + r.sourceRowNumber })) },
        review: { ...batch, rows: [...batch.rows, second] } });
    });
  vi.stubGlobal("fetch", fetch);
  select();
  fireEvent.click(await screen.findByRole("button", { name: "Review new securities as a batch" }));
  fireEvent.click(await screen.findByRole("button", { name: "Stage batch" }));
  expect(await screen.findByRole("alert")).toBeInTheDocument();
  click("Load batch");
  fireEvent.click(await screen.findByRole("button", { name: "Retry remaining rows" }));
  expect(await screen.findByText(/2 revisions · 2 drafts/)).toBeInTheDocument();
  expect(fetch.mock.calls[2][1].body).toBe(fetch.mock.calls[4][1].body);
});
