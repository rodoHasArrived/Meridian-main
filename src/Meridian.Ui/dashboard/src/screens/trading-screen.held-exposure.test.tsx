import { act, render, screen } from "@testing-library/react";
import { ApiError } from "@/lib/api-errors";
import { HeldExposurePanel } from "./trading-screen.held-exposure";
import { buildHeldExposureView, parseTicketQuantity } from "./trading-screen.held-exposure.view-model";

const exposure = (netQuantity: number, grossQuantity: number, symbol = "ACME") => ({ symbol, netQuantity, grossQuantity });

describe("buildHeldExposureView", () => {
  it("projects the visible net after the order and warns when it adds to a held position", () => {
    const view = buildHeldExposureView(exposure(60, 140), "Buy", 40);
    expect(view.title).toBe("ACME is already held");
    expect(view.rows).toEqual([
      { label: "Net held", value: "+60" },
      { label: "Gross held", value: "140" },
      { label: "Net after this order", value: "+100" }
    ]);
    expect(view).toMatchObject({ tone: "warning", effectText: "This order would add to a position already held." });
  });

  it("distinguishes reducing, flattening and reversing a held position", () => {
    expect(buildHeldExposureView(exposure(60, 60), "Sell", 20).effectText).toBe("This order would reduce the visible net position.");
    expect(buildHeldExposureView(exposure(60, 60), "Sell", 60).effectText).toBe("This order would flatten the visible net position.");
    const reverse = buildHeldExposureView(exposure(60, 60), "Sell", 100);
    expect(reverse).toMatchObject({ tone: "warning", effectText: "This order would reverse the visible net position from +60 to -40." });
  });

  it("states no visible holding without claiming nobody holds it, and offsets as offsets", () => {
    const none = buildHeldExposureView(exposure(0, 0), "Buy", 10);
    expect(none.title).toBe("No visible holding of ACME");
    expect(none.effectText).toBeNull();
    expect(none.scopeText).toContain("not proof that no other fund holds the symbol");
    expect(buildHeldExposureView(exposure(0, 80), "Buy", 10).effectText).toContain("currently offset");
  });

  it("gives no projection for a quantity the operator has not finished typing", () => {
    expect(parseTicketQuantity("")).toBeNull();
    expect(parseTicketQuantity("-5")).toBeNull();
    expect(parseTicketQuantity("abc")).toBeNull();
    expect(parseTicketQuantity(" 25 ")).toBe(25);
    expect(buildHeldExposureView(exposure(60, 60), "Buy", null).rows).toHaveLength(2);
  });
});

describe("HeldExposurePanel", () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  async function settle() {
    await act(async () => { await vi.advanceTimersByTimeAsync(400); });
  }

  it("reads the symbol's holding once the operator pauses and renders nothing for a blank symbol", async () => {
    const load = vi.fn().mockResolvedValue(exposure(60, 140));
    const { rerender, container } = render(<HeldExposurePanel symbol="" side="Buy" quantity="10" loadExposure={load} />);
    expect(container).toBeEmptyDOMElement();

    rerender(<HeldExposurePanel symbol="ACM" side="Buy" quantity="10" loadExposure={load} />);
    rerender(<HeldExposurePanel symbol=" ACME " side="Buy" quantity="10" loadExposure={load} />);
    await settle();

    expect(load).toHaveBeenCalledTimes(1);
    expect(load).toHaveBeenCalledWith("ACME");
    expect(screen.getByText("ACME is already held")).toBeInTheDocument();
    expect(screen.getByText("+70")).toBeInTheDocument();
  });

  it("never shows a holding read for another symbol against this ticket", async () => {
    render(<HeldExposurePanel symbol="ACME" side="Buy" quantity="10" loadExposure={vi.fn().mockResolvedValue(exposure(5, 5, "BETA"))} />);
    await settle();
    expect(screen.getByText("Existing holdings unavailable")).toBeInTheDocument();
    expect(screen.queryByText(/is already held/)).not.toBeInTheDocument();
  });

  it("states a refused or failed read without implying nothing is held", async () => {
    const { rerender } = render(<HeldExposurePanel symbol="ACME" side="Buy" quantity="10"
      loadExposure={vi.fn().mockRejectedValue(new ApiError({ path: "/api/portfolio/symbols/ACME/exposure", status: 403 }))} />);
    await settle();
    expect(screen.getByRole("status")).toHaveTextContent("cannot read portfolio positions");

    rerender(<HeldExposurePanel symbol="BETA" side="Buy" quantity="10"
      loadExposure={vi.fn().mockRejectedValue(new ApiError({ path: "/api/portfolio/symbols/BETA/exposure", status: 503 }))} />);
    await settle();
    expect(screen.getByText(/This is not evidence that nothing is held/)).toBeInTheDocument();
  });
});
