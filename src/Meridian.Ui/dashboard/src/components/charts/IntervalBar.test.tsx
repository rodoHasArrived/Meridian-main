import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { IntervalBar, intervalBarDomain } from "./IntervalBar";

describe("IntervalBar", () => {
  it("always keeps zero inside the drawn range", () => {
    const [min, max] = intervalBarDomain(0.002, 0.01);
    expect(min).toBeLessThan(0);
    expect(max).toBeGreaterThan(0.01);
    const [low, high] = intervalBarDomain(-0.03, -0.01);
    expect(low).toBeLessThan(-0.03);
    expect(high).toBeGreaterThan(0);
    expect(intervalBarDomain(0, 0)).toEqual([-0.08, 0.08]);
  });

  it("draws the interval, the mean and the zero rule, and says whether the interval clears zero", () => {
    const { container, rerender } = render(
      <IntervalBar accessibleData="shown-in-page" ariaLabel="Mean trade return with its 95% interval" low={0.002} high={0.01} mean={0.006} valueFmt={(value) => `${value * 100}%`} />
    );
    expect(screen.getByRole("img", { name: "Mean trade return with its 95% interval" })).toBeInTheDocument();
    const range = container.querySelector("[data-interval-range]")!;
    const zero = container.querySelector("[data-interval-zero]")!;
    const mean = container.querySelector("[data-interval-mean]")!;
    expect(range.getAttribute("data-interval-range")).toBe("above-zero");
    // Zero sits left of the interval, and the mean inside it.
    expect(Number(zero.getAttribute("x1"))).toBeLessThan(Number(range.getAttribute("x1")));
    expect(Number(mean.getAttribute("cx"))).toBeGreaterThan(Number(range.getAttribute("x1")));
    expect(Number(mean.getAttribute("cx"))).toBeLessThan(Number(range.getAttribute("x2")));
    expect(screen.getByText("mean 0.6%")).toBeInTheDocument();

    rerender(<IntervalBar accessibleData="shown-in-page" low={-0.004} high={0.01} mean={0.003} />);
    expect(container.querySelector("[data-interval-range]")!.getAttribute("data-interval-range")).toBe("straddles-zero");
    rerender(<IntervalBar accessibleData="shown-in-page" low={-0.02} high={-0.01} mean={-0.015} />);
    expect(container.querySelector("[data-interval-range]")!.getAttribute("data-interval-range")).toBe("below-zero");
  });
});
