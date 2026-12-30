import { act, fireEvent, render, renderHook, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { OrderRecoveryProvider } from "@/hooks/order-recovery";
import { checkedTicket } from "@/test/order-ticket";
import { submitOrder } from "@/lib/api";
import { ServerOrderPreviewPanel } from "./trading-screen.server-preview";
import { useOrderTicketViewModel } from "./trading-screen.view-model";
import type { ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderResult } from "@/types";

function deferredResponse() {
  let resolve!: (response: Response) => void;
  const promise = new Promise<Response>(done => { resolve = done; });
  return { promise, resolve };
}

const account = "8c6b0029-9422-4961-ad61-a0ab6cbb242d";
function preview(canSubmit = true): ServerOrderPreview {
  return { fingerprint: "request-1", evaluatedAt: new Date().toISOString(), expiresAt: new Date(Date.now() + 30_000).toISOString(),
    canSubmit, requiresApproval: false, estimatedNotional: 100, estimatedFees: null,
    checks: [{ code: "TEST", status: canSubmit ? "passed" : "blocked", message: "Current account evidence checked." }] };
}
describe("authoritative ticket preview", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("prevents submission before a successful preview and keeps the preview client ID for submit", async () => {
    const submitOrder = vi.fn().mockResolvedValue({ success: true, orderId: "accepted", reason: null });
    const previewOrder = vi.fn(checkedTicket);
    const services = { submitOrder, previewOrder };
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(submitOrder).not.toHaveBeenCalled();
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(submitOrder).toHaveBeenCalledTimes(1);
    expect(submitOrder.mock.calls[0][0].clientOrderId).toBe(previewOrder.mock.calls[0][0].clientOrderId);
    expect(submitOrder.mock.calls[0][0].previewRevision).toBe("review-v1");
    expect(submitOrder.mock.calls[0][0].sessionIntent).toBe("RegularOnly");
  });
  it("does not promote failed checks into a submittable order", async () => {
    const services = { submitOrder: vi.fn(), previewOrder: vi.fn().mockResolvedValue(preview(false)) };
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview).not.toBeNull());
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(services.submitOrder).not.toHaveBeenCalled();
    expect(result.current.canSubmit).toBe(false);
  });
  it.each([
    { status: 429, body: null, message: "Too many requests were sent at once." },
    { status: 400, body: { success: false, errorMessage: "Order quantity exceeds the limit." }, message: "Order quantity exceeds the limit." },
    { status: 503, body: { type: "https://meridian.io/errors/execution-pre-dispatch-unavailable", detail: "Order management system is not active." }, message: "Order management system is not active." }
  ])("allows a newly previewed order after a definitive $status refusal", async ({ status, body, message }) => {
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(new Response(body && JSON.stringify(body), { status }))
      .mockResolvedValueOnce(new Response(JSON.stringify({ success: true, orderId: "accepted" }), { status: 201 }));
    vi.stubGlobal("fetch", fetchMock);
    const previewOrder = vi.fn(checkedTicket);
    const services = { submitOrder, previewOrder };
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(result.current.errorText).toContain(message);
    expect(result.current.serverPreviewError).toBeNull();

    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    expect(previewOrder.mock.calls[1][0].clientOrderId).not.toBe(previewOrder.mock.calls[0][0].clientOrderId);
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(result.current.orderId).toBe("accepted");
  });

  it.each([
    { status: 502, body: null },
    { status: 503, body: null },
    { status: 504, body: null },
    { status: 201, body: "{}" }
  ])("holds a submission with an uncertain HTTP $status outcome", async ({ status, body }) => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(body, { status })));
    const services = { submitOrder, previewOrder: vi.fn(checkedTicket) };
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(result.current.serverPreviewError).toContain("unconfirmed");
    expect(result.current.canSubmit).toBe(false);
  });

  it.each([
    { scope: "the same account", newAccount: account },
    { scope: "another account", newAccount: "53bf0251-17f6-4fb7-8dbe-6fb4966e2749" }
  ])("isolates an unconfirmed submission when the draft changes in $scope", async ({ newAccount }) => {
    let rejectSubmission!: (error: Error) => void;
    const submission = new Promise<OrderResult>((_, reject) => { rejectSubmission = reject; });
    const services = { submitOrder: vi.fn().mockReturnValue(submission), previewOrder: vi.fn(checkedTicket) };
    const { result, rerender } = renderHook(({ fundAccountId }) => useOrderTicketViewModel({ services, fundAccountId }),
      { initialProps: { fundAccountId: account.toUpperCase() } });
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    let pending!: Promise<void>;
    act(() => { pending = result.current.submitOrder(); });
    const submitted = services.submitOrder.mock.calls[0][0];

    if (newAccount !== account) {
      rerender({ fundAccountId: newAccount });
      expect(result.current.controls.symbol.value).toBe("");
    }
    act(() => {
      result.current.openTicket();
      result.current.updateField("symbol", "SPY");
      result.current.updateField("quantity", "2");
    });
    await waitFor(() => expect(services.previewOrder).toHaveBeenLastCalledWith(expect.objectContaining({ fundAccountId: newAccount, quantity: "2" }), expect.anything()));
    expect(services.previewOrder.mock.lastCall?.[0].clientOrderId).not.toBe(submitted.clientOrderId);
    await act(async () => { rejectSubmission(new Error("Acknowledgement lost")); await pending; });
    if (newAccount !== account) {
      expect(result.current.serverPreviewError).toBeNull();
      expect(result.current.errorText).toBeNull();
      expect(result.current.orderId).toBeNull();
      expect(result.current.controls.quantity.value).toBe("2");
      expect(services.submitOrder).toHaveBeenCalledTimes(1);
      rerender({ fundAccountId: account });
      expect(result.current.controls.quantity.value).toBe("");
    }
    expect(result.current.serverPreviewError).toContain(submitted.clientOrderId);

    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(services.submitOrder).toHaveBeenCalledTimes(1);
    expect(result.current.canSubmit).toBe(false);

    const fetchMock = vi.fn()
      .mockResolvedValueOnce(new Response(null, { status: 404 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({ orderId: submitted.clientOrderId,
        accountId: "53bf0251-17f6-4fb7-8dbe-6fb4966e2749", status: "Filled" })))
      .mockResolvedValueOnce(new Response(JSON.stringify({ orderId: submitted.clientOrderId,
        accountId: submitted.fundAccountId, status: "Filled" })));
    vi.stubGlobal("fetch", fetchMock);
    await act(async () => result.current.refreshServerPreview());
    expect(fetchMock).toHaveBeenCalledWith(`/api/execution/journal/orders/${submitted.clientOrderId}?accountId=${submitted.fundAccountId}`, expect.anything());
    expect(result.current.serverPreviewError).toContain(submitted.clientOrderId);
    expect(result.current.journalFeedback?.state).toBe("failed");
    expect(result.current.serverPreviewError).toContain("No journal record found");
    await act(async () => result.current.refreshServerPreview());
    expect(result.current.serverPreviewError).toContain(submitted.clientOrderId);
    expect(result.current.orderId).toBeNull();
    expect(result.current.serverPreviewError).toContain("could not verify");
    expect(result.current.canSubmit).toBe(false);
    await act(async () => result.current.refreshServerPreview());
    await waitFor(() => expect(result.current.orderId).toBe(submitted.clientOrderId));
  });
  it.each(["Filled", "Rejected", "Cancelled", "Expired", "Interrupted"])("keeps the hold through checks until a matching %s outcome", async status => {
    const services = { submitOrder: vi.fn().mockRejectedValue(new Error("Lost reply")), previewOrder: vi.fn(checkedTicket) };
    const refresh = vi.fn().mockRejectedValue(new Error("Refresh failed"));
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account, onOrderAccepted: refresh }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    await act(async () => result.current.submitOrder());
    const id = services.submitOrder.mock.calls[0][0].clientOrderId;
    const response = (orderId: string, value: string, scope = "local-paper:paper") => new Response(JSON.stringify({
      orderId, accountId: account, status: value, scope, events: value === "Interrupted" ? [{ kind: "PaperOrderInterrupted" }] : []
    }));
    const pending = deferredResponse();
    const fetchMock = vi.fn().mockReturnValueOnce(pending.promise)
      .mockRejectedValueOnce(new Error("Network failed"))
      .mockResolvedValueOnce(response("another-order", status))
      .mockResolvedValueOnce(response(id, "Interrupted", "broker:paper:one"))
      .mockResolvedValueOnce(response(id, status));
    vi.stubGlobal("fetch", fetchMock);
    act(() => { result.current.refreshServerPreview(); result.current.refreshServerPreview(); });
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(result.current.journalFeedback?.state).toBe("loading");
    expect(result.current.statusAnnouncement).toContain("Checking the journal");
    expect(result.current.canSubmit).toBe(false);
    await act(async () => pending.resolve(response(id, "PartiallyFilled")));
    expect(result.current.journalFeedback?.state).toBe("nonterminal");
    expect(result.current.statusAnnouncement).toContain("PartiallyFilled");
    expect(result.current.statusAnnouncement).toContain("Do not resubmit");
    expect(result.current.acknowledgement.disabled).toBe(true);
    await act(async () => result.current.refreshServerPreview());
    expect(result.current.statusAnnouncement).toContain("Journal lookup failed");
    await act(async () => result.current.refreshServerPreview());
    expect(result.current.statusAnnouncement).toContain("could not verify");
    expect(result.current.controls.symbol.value).toBe("SPY");
    expect(refresh).not.toHaveBeenCalled();
    await act(async () => result.current.refreshServerPreview());
    expect(result.current.journalFeedback?.state).toBe("nonterminal");
    expect(result.current.canSubmit).toBe(false);
    await act(async () => result.current.refreshServerPreview());
    expect(result.current.journalFeedback?.state).toBe("terminal");
    expect(result.current.statusAnnouncement).toContain(`${id}: ${status}`);
    expect(result.current.phase).toBe(status === "Filled" ? "submitted" : status === "Interrupted" ? "interrupted" : "error");
    expect(result.current.controls.symbol.value).toBe("");
    expect(result.current.canSubmit).toBe(false);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(services.submitOrder).toHaveBeenCalledTimes(1);
    act(() => result.current.updateField("symbol", "MSFT"));
    expect(result.current.journalFeedback).toBeNull();
  });

  it("discards a delayed terminal response after closing a ticket", async () => {
    const services = { submitOrder: vi.fn().mockRejectedValue(new Error("Lost reply")), previewOrder: vi.fn(checkedTicket) };
    const { result } = renderHook(() => useOrderTicketViewModel({ services, fundAccountId: account }));
    act(() => { result.current.openTicket(); result.current.updateField("symbol", "SPY"); result.current.updateField("quantity", "1"); });
    await waitFor(() => expect(result.current.serverPreview?.canSubmit).toBe(true));
    act(() => result.current.setAcknowledged(true));
    await act(async () => result.current.submitOrder());
    const id = services.submitOrder.mock.calls[0][0].clientOrderId;
    const pending = deferredResponse();
    vi.stubGlobal("fetch", vi.fn().mockReturnValue(pending.promise));
    act(() => result.current.refreshServerPreview());
    act(() => result.current.closeTicket());
    act(() => result.current.openTicket());
    await act(async () => pending.resolve(new Response(JSON.stringify({ orderId: id, accountId: account, status: "Filled" }))));
    expect(result.current.journalFeedback?.state).toBe("unconfirmed");
    expect(result.current.statusAnnouncement).toContain(id);
    expect(result.current.canSubmit).toBe(false);
  });

  it("recovers the original journal identity after the account workspace remounts", async () => {
    const services = {
      submitOrder: vi.fn().mockRejectedValue(new TypeError("Connection lost")),
      previewOrder: vi.fn(checkedTicket)
    };
    function Harness({ fundAccountId }: { fundAccountId: string }) {
      const ticket = useOrderTicketViewModel({ services, fundAccountId });
      return <>
        <button onClick={() => {
          ticket.openTicket();
          ticket.updateField("symbol", "MSFT");
          ticket.updateField("quantity", "1");
        }}>Draft</button>
        <button disabled={ticket.acknowledgement.disabled} onClick={() => ticket.setAcknowledged(true)}>Review</button>
        <button disabled={!ticket.canSubmit} onClick={() => void ticket.submitOrder()}>Submit</button>
        <ServerOrderPreviewPanel journal={ticket.journalFeedback} preview={ticket.serverPreview} error={ticket.serverPreviewError}
          loading={ticket.serverPreviewLoading} expired={ticket.serverPreviewExpired} sessionIntent={ticket.sessionIntent}
          onSessionIntent={ticket.setSessionIntent} onRefresh={ticket.refreshServerPreview} />
      </>;
    }
    const workspace = (id: string) => (
      <OrderRecoveryProvider><Harness key={id} fundAccountId={id} /></OrderRecoveryProvider>
    );
    const { rerender } = render(workspace(account));
    fireEvent.click(screen.getByText("Draft"));
    await waitFor(() => expect(screen.getByText("Review")).toBeEnabled());
    fireEvent.click(screen.getByText("Review"));
    fireEvent.click(screen.getByText("Submit"));
    await screen.findByText(/unconfirmed/);
    const { clientOrderId } = services.submitOrder.mock.calls[0][0];
    expect(screen.getByRole("status")).toHaveTextContent(clientOrderId);
    rerender(workspace("53bf0251-17f6-4fb7-8dbe-6fb4966e2749"));
    expect(screen.getByRole("status")).not.toHaveTextContent(clientOrderId);
    expect(screen.queryByText("Check journal")).not.toBeInTheDocument();
    rerender(workspace(account));
    expect(screen.getByRole("status")).toHaveTextContent(clientOrderId);
    expect(screen.getByText("Submit")).toBeDisabled();
    const pending = deferredResponse();
    const fetchMock = vi.fn().mockReturnValueOnce(pending.promise)
      .mockResolvedValueOnce(new Response(null, { status: 403 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({ orderId: clientOrderId, accountId: account, status: "Filled" })));
    vi.stubGlobal("fetch", fetchMock);
    fireEvent.click(screen.getByText("Check journal"));
    expect(screen.getByRole("status")).toHaveTextContent("Checking the journal");
    expect(screen.getByRole("button", { name: /Checking journal/ })).toBeDisabled();
    await act(async () => pending.resolve(new Response(JSON.stringify({ orderId: clientOrderId, accountId: account, status: "Working" }))));
    expect(screen.getByRole("status")).toHaveTextContent("Working");
    fireEvent.click(screen.getByText("Check journal"));
    await waitFor(() => expect(screen.getByRole("status")).toHaveTextContent("Journal lookup failed"));
    expect(screen.getByText("Submit")).toBeDisabled();
    fireEvent.click(screen.getByText("Check journal"));
    await waitFor(() => expect(screen.getByRole("status")).toHaveTextContent(`Retained outcome for ${clientOrderId}: Filled`));
    expect(screen.queryByText("Check journal")).not.toBeInTheDocument();
    expect(fetchMock).toHaveBeenCalledWith(`/api/execution/journal/orders/${clientOrderId}?accountId=${account}`, expect.anything());
    expect(services.submitOrder).toHaveBeenCalledTimes(1);
  });

  it("does not present legacy numeric amounts or quotes as current exact impact evidence", () => {
    const legacy = { ...preview(), estimatedFees: 850.5, reference: {
      price: 132.131, source: "Mock quote", observedAt: "2026-11-30T21:00:00Z"
    } };
    render(<ServerOrderPreviewPanel preview={legacy} error={null} loading={false} expired={false}
      sessionIntent="RegularOnly" onSessionIntent={vi.fn()} onRefresh={vi.fn()} />);
    expect(screen.getByRole("region", { name: "Authoritative order checks" })).not.toHaveTextContent(/100|850|132/);
  });

  it("distinguishes unknown fees and expired checks", () => {
    render(<ServerOrderPreviewPanel preview={preview()} error={null} loading={false} expired sessionIntent="RegularOnly" onSessionIntent={vi.fn()} onRefresh={vi.fn()} />);
    expect(screen.getByText("Unknown")).toBeVisible();
    expect(screen.getByRole("status")).toHaveTextContent("Preview expired");
  });
});
