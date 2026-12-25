import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ConnectionRoutingStatus } from "./connection-routing-status";
import type { ProviderConnectionBinding, ProviderConnectionCapabilityReport, ProviderConnectionCapabilityRow, ProviderConnectionRouting } from "@/types/provider-ownership.types";

const row = (capability: string, overrides: Partial<ProviderConnectionCapabilityRow> = {}) =>
  ({ capability, state: "NotBound", reason: "No enabled binding.", canBind: true, bindNote: "Ranked last.", ...overrides }) as ProviderConnectionCapabilityRow;
const report = (state: ProviderConnectionRouting["state"], capabilities: ProviderConnectionCapabilityRow[], overrides: Partial<ProviderConnectionCapabilityReport> = {}) =>
  ({ connectionId: "vendor-a", displayName: "Vendor A", capabilities, routing: { state, summary: `${state} summary.` }, ...overrides }) as ProviderConnectionCapabilityReport;
const unrouted = report("NotRouted", [row("HistoricalBars"), row("SymbolSearch"),
  row("OrderExecution", { canBind: false, bindNote: "Setup does not route it." })]);

describe("connection routing status", () => {
  it("says a saved connection is not routed and routes only the chosen capabilities", async () => {
    const bind = vi.fn().mockResolvedValue(report("Bound", [row("HistoricalBars", { state: "Configured", canBind: false })]));
    const onChanged = vi.fn();
    const load = vi.fn().mockResolvedValue([report("Bound", [], { source: "IntegrationManifest" }), unrouted]);
    render(<ConnectionRoutingStatus connectionId="VENDOR-A" onChanged={onChanged} api={{ load, bind }} />);

    expect(await screen.findByText("Saved, not routed")).toBeInTheDocument();
    expect(screen.queryByRole("checkbox", { name: "Order execution" })).toBeNull();
    expect(screen.getByText(/Setup does not route it/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("checkbox", { name: "Symbol search" }));
    fireEvent.click(screen.getByRole("button", { name: "Route to this connection" }));

    await waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1));
    expect(bind).toHaveBeenCalledWith("VENDOR-A", ["HistoricalBars"]);
    expect(screen.getByText("Bound.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Route to this connection" })).toBeNull();
  });

  const binding = (overrides: Partial<ProviderConnectionBinding> = {}): ProviderConnectionBinding => ({ bindingId: "b-1", capability: "HistoricalBars",
    enabled: true, priority: 110, limit: null, notes: "Added from connection setup by operator-1.", canRemove: true, removeNote: "Nothing else is bound.", ...overrides });
  const bound = report("Bound", [row("HistoricalBars", { state: "Configured", canBind: false })], { bindings: [
    binding(), binding({ bindingId: "b-2", capability: "OrderExecution", canRemove: false, removeNote: "Part of order handling." })] });

  it("removes a binding only after saying what that does", async () => {
    const unbind = vi.fn().mockResolvedValue({ ...unrouted, bindings: [] });
    const onChanged = vi.fn();
    render(<ConnectionRoutingStatus connectionId="vendor-a" onChanged={onChanged} api={{ load: vi.fn().mockResolvedValue([bound]), unbind }} />);

    expect(await screen.findByText("Added from connection setup by operator-1.", { selector: "li:first-child span" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Remove binding for Order execution" })).toBeNull();
    expect(screen.getByText("Part of order handling.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Remove binding for Historical bars" }));
    expect(screen.getByText("Nothing else is bound.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Keep it" }));
    expect(screen.queryByText("Nothing else is bound.")).toBeNull();
    expect(unbind).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Remove binding for Historical bars" }));
    fireEvent.click(screen.getByRole("button", { name: "Remove binding" }));
    await waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1));
    expect(unbind).toHaveBeenCalledWith("vendor-a", "b-1");
    expect(screen.getByText("Saved, not routed")).toBeInTheDocument();
    expect(screen.queryByText("Current bindings")).toBeNull();
  });

  it("keeps the binding listed when removing it is refused", async () => {
    render(<ConnectionRoutingStatus connectionId="vendor-a" api={{ load: vi.fn().mockResolvedValue([bound]), unbind: vi.fn().mockRejectedValue(new Error("refused")) }} />);
    fireEvent.click(await screen.findByRole("button", { name: "Remove binding for Historical bars" }));
    fireEvent.click(screen.getByRole("button", { name: "Remove binding" }));

    expect(await screen.findByText("Routing not changed")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Remove binding for Historical bars" })).toBeInTheDocument();
  });

  it("reads the routing again when the revision changes", async () => {
    const load = vi.fn().mockResolvedValueOnce([unrouted]).mockResolvedValue([bound]);
    const api = { load };
    const { rerender } = render(<ConnectionRoutingStatus connectionId="vendor-a" api={api} />);
    await screen.findByText("Saved, not routed");
    rerender(<ConnectionRoutingStatus connectionId="vendor-a" revision={1} api={api} />);
    expect(await screen.findByText("Bound.")).toBeInTheDocument();
  });

  it("keeps the unrouted state when the request is refused", async () => {
    const bind = vi.fn().mockRejectedValue(new Error("refused"));
    render(<ConnectionRoutingStatus connectionId="vendor-a" api={{ load: vi.fn().mockResolvedValue([unrouted]), bind }} />);
    fireEvent.click(await screen.findByRole("button", { name: "Route to this connection" }));

    expect(await screen.findByText("Routing not changed")).toBeInTheDocument();
    expect(screen.getByText("Saved, not routed")).toBeInTheDocument();
  });

  it("does not guess when the routing cannot be read, and can try again", async () => {
    const load = vi.fn().mockRejectedValueOnce(new Error("down")).mockResolvedValue([unrouted]);
    render(<ConnectionRoutingStatus connectionId="vendor-a" api={{ load }} />);
    expect(await screen.findByText("Whether this connection is routed could not be read.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Check routing again" }));
    expect(await screen.findByText("Saved, not routed")).toBeInTheDocument();
  });
});
