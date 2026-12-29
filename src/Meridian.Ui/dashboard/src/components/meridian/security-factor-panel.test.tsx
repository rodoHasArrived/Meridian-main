import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { SecurityFactorPanel } from "./security-factor-panel";

const securityId = "bdb6ef39-f184-4203-926d-b6d608fd22d2";
const observation = {
  securityId, observationId: "4f06de92-b4fa-4650-8550-b886d26c036e",
  factor: 0.861000000001, effectiveDate: "2026-12-01", source: "Trustee",
  recordedBy: "operator", recordedAt: "2026-12-27T14:00:00Z"
};
const path = `/api/security-master/${securityId}/factor-observations`;
const response = (body: unknown, status = 200) => new Response(JSON.stringify(body), {
  status, headers: { "Content-Type": "application/json" }
});
const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));
async function edit(factor = "0.861000000001") {
  render(<SecurityFactorPanel securityId={securityId} />);
  click("Review or record factors");
  fireEvent.change(await screen.findByLabelText("Effective date"), { target: { value: observation.effectiveDate } });
  fireEvent.change(screen.getByLabelText(/Factor \(0/), { target: { value: factor } });
  fireEvent.change(screen.getByLabelText("Source"), { target: { value: observation.source } });
  click("Review observation");
}
afterEach(() => vi.unstubAllGlobals());

describe("Reported pool factors", () => {
  it("reviews dated changes and sends an exact decimal only after confirmation", async () => {
    const fetch = vi.fn().mockResolvedValueOnce(response([{ ...observation, observationId: "previous", factor: 0.95 }]))
      .mockResolvedValueOnce(response({ observation, caseStatus: "Opened" }))
      .mockResolvedValueOnce(response([observation]));
    vi.stubGlobal("fetch", fetch);
    await edit();
    expect(screen.getByText(/latest factor for this date is 0.95/)).toBeInTheDocument();
    expect(fetch).toHaveBeenCalledTimes(1);
    click("Confirm observation");
    expect(await screen.findByText("Restatement case opened.")).toBeInTheDocument();
    expect(fetch.mock.calls[1][0]).toBe(path);
    expect(fetch.mock.calls[1][1]).toMatchObject({ method: "POST" });
    expect(fetch.mock.calls[1][1].body).toContain('"factor":0.861000000001');
    expect(await screen.findByText(observation.observationId)).toBeInTheDocument();
    expect(screen.getByText("0.861000000001")).toBeVisible();
    expect(screen.getByText(VALUE_STATE_LABELS.unavailable)).toBeVisible();
    expect(screen.getByText(formatTimestamp(observation.recordedAt, { precision: "millisecond" })))
      .toHaveAttribute("datetime", observation.recordedAt);
  });

  it("accepts zero, preserves an unconfirmed write across collapse, and recovers by ID without resubmitting", async () => {
    const paid = { ...observation, factor: 0 };
    const fetch = vi.fn().mockResolvedValueOnce(response([]))
      .mockResolvedValueOnce(response({ observation: paid, caseStatus: "Unconfirmed" }, 202))
      .mockResolvedValueOnce(response([paid]))
      .mockResolvedValueOnce(response({ observation: paid, caseStatus: "AlreadyRecorded" }))
      .mockResolvedValueOnce(response([paid]));
    vi.stubGlobal("fetch", fetch);
    await edit("0");
    click("Confirm observation");
    expect(await screen.findByText(/The factor is saved/)).toBeInTheDocument();
    click("Hide factor history");
    click("Review or record factors");
    expect(screen.queryByLabelText("Effective date")).toBeNull();
    click("Recover review case");
    expect(await screen.findByText("Restatement case already recorded.")).toBeInTheDocument();
    expect(fetch.mock.calls.filter(call => call[1].method === "POST").map(call => call[0]))
      .toEqual([path, `${path}/recovery/${paid.observationId}`]);
  });

  it.each(["86.1", "-0.0001", "0.1234567890123", "1e-3"])("rejects invalid factor %s", async factor => {
    const fetch = vi.fn().mockResolvedValueOnce(response([]));
    vi.stubGlobal("fetch", fetch);
    await edit(factor);
    expect(screen.getByRole("alert")).toHaveTextContent("12 decimal places");
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it("keeps history visible but removes the write action when access is refused", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(response([observation])).mockResolvedValueOnce(response({}, 403)));
    await edit();
    click("Confirm observation");
    expect(await screen.findByRole("alert")).toHaveTextContent("ModifySecurityMaster");
    expect(screen.getByText(observation.observationId)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Confirm observation" })).toBeNull();
  });

  it("does not let a transport interruption cause a blind retry", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(response([])).mockRejectedValueOnce(new Error("interrupted"))
      .mockResolvedValueOnce(response([observation])));
    await edit();
    click("Confirm observation");
    expect(await screen.findByRole("alert")).toHaveTextContent("result is unknown");
    expect(await screen.findByText(observation.observationId)).toBeInTheDocument();
    expect(screen.getByText("0.861000000001")).toBeVisible();
    expect(screen.getByText(VALUE_STATE_LABELS.unavailable)).toBeVisible();
    expect(screen.getByText(formatTimestamp(observation.recordedAt, { precision: "millisecond" })))
      .toHaveAttribute("datetime", observation.recordedAt);
    expect(screen.queryByRole("button", { name: "Confirm observation" })).toBeNull();
  });

  it("ignores a late history response from a previous instrument", async () => {
    let finish!: (response: Response) => void;
    const fetch = vi.fn().mockReturnValueOnce(new Promise<Response>(resolve => { finish = resolve; }))
      .mockResolvedValueOnce(response([]));
    vi.stubGlobal("fetch", fetch);
    const { rerender } = render(<SecurityFactorPanel securityId={securityId} />);
    click("Review or record factors");
    rerender(<SecurityFactorPanel securityId="another" />);
    await screen.findByText("No reported factors for this security.");
    finish(response([observation]));
    await waitFor(() => expect(screen.queryByText(observation.observationId)).toBeNull());
    expect(fetch.mock.calls[0][1].signal.aborted).toBe(true);
  });
});
