import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { SizeSuggestionPanel } from "@/screens/trading-screen.size-suggestion";
import type { OrderSizeSuggestion, ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderSubmitRequest } from "@/types";

const api = vi.hoisted(() => ({ findPassingOrderSize: vi.fn() }));
vi.mock("@/lib/api/execution-workflows.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/execution-workflows.api")>()), ...api
}));

const blocked = (fingerprint = "one"): ServerOrderPreview => ({
  fingerprint, evaluatedAt: "2026-12-24T14:00:00Z", expiresAt: "2026-12-24T14:00:30Z", canSubmit: false, requiresApproval: false,
  checks: [{ code: "ORDER_NOTIONAL_EXCEEDED", status: "blocked", message: "Too large." }]
});
const request: OrderSubmitRequest = { symbol: "SPY", side: "Buy", type: "Market", quantity: "100", fundAccountId: "acct" };
const found: OrderSizeSuggestion = { status: "Found", requestedQuantity: "100", quantity: "37", isLargest: false, sizesChecked: 8, detail: "A size that passes every rule right now. A larger one may also pass." };

describe("SizeSuggestionPanel", () => {
  beforeEach(() => { api.findPassingOrderSize.mockReset(); });

  it("asks only when pressed, and using the size only hands back the quantity", async () => {
    api.findPassingOrderSize.mockResolvedValue(found);
    const onUse = vi.fn();
    const user = userEvent.setup();
    render(<SizeSuggestionPanel preview={blocked()} buildRequest={() => request} onUse={onUse} />);
    expect(api.findPassingOrderSize).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Find a size that passes" }));
    expect(await screen.findByText("37")).toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveTextContent("A larger one may also pass.");
    await user.click(screen.getByRole("button", { name: "Use this size" }));
    expect(onUse).toHaveBeenCalledExactlyOnceWith("37");
    expect(api.findPassingOrderSize).toHaveBeenCalledWith(request, expect.any(AbortSignal));
  });

  it("offers nothing to use when the server offers none, and says why", async () => {
    api.findPassingOrderSize.mockResolvedValue({ ...found, status: "NotOffered", quantity: null, detail: "A smaller size would not settle this: No price." });
    const user = userEvent.setup();
    render(<SizeSuggestionPanel preview={blocked()} buildRequest={() => request} onUse={vi.fn()} />);
    await user.click(screen.getByRole("button", { name: "Find a size that passes" }));
    expect(await screen.findByText(/No price/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Use this size" })).not.toBeInTheDocument();
  });

  it("drops an answer that belongs to an earlier preview, even one that arrives late", async () => {
    let answer!: (value: OrderSizeSuggestion) => void;
    api.findPassingOrderSize.mockReturnValue(new Promise((resolve) => { answer = resolve; }));
    const user = userEvent.setup();
    const view = render(<SizeSuggestionPanel preview={blocked()} buildRequest={() => request} onUse={vi.fn()} />);
    await user.click(screen.getByRole("button", { name: "Find a size that passes" }));
    view.rerender(<SizeSuggestionPanel preview={blocked("two")} buildRequest={() => request} onUse={vi.fn()} />);
    answer(found);
    await waitFor(() => expect(api.findPassingOrderSize.mock.calls[0]![1].aborted).toBe(true));
    expect(screen.queryByRole("button", { name: "Use this size" })).not.toBeInTheDocument();
  });

  it("is absent while the order can be submitted", () => {
    const { container } = render(<SizeSuggestionPanel preview={{ ...blocked(), canSubmit: true }} buildRequest={() => request} onUse={vi.fn()} />);
    expect(container).toBeEmptyDOMElement();
  });
});
