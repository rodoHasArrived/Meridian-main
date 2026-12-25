import { render, screen } from "@testing-library/react";
import { axe } from "jest-axe";
import { expect, it } from "vitest";
import { ComparisonFrame, type ComparisonFrameModel } from "./comparison-frame";

const frame: ComparisonFrameModel = {
  scope: "Alpha Fund", currency: "USD", basis: "Posted ledger",
  current: { name: "Current", label: "Nov 2026", start: "2026-11-01", end: "2026-11-17", state: "not final" },
  prior: { name: "Prior", label: "As of Oct 31, 2026", end: "2026-10-31" }
};
const facts = () => screen.getAllByRole("term").map((term) => [term.textContent, term.nextElementSibling?.textContent]);

it("states the six facts of a comparison", async () => {
  const { container } = render(<ComparisonFrame frame={frame} />);
  expect(screen.getByRole("group", { name: "What is compared" })).toBeInTheDocument();
  expect(facts()).toEqual([
    ["Scope", "Alpha Fund"], ["Currency", "USD"], ["Basis", "Posted ledger"],
    ["Current", "Nov 2026 (2026-11-01 to 2026-11-17) · not final"], ["Prior", "As of Oct 31, 2026"],
    ["Variance", "Current minus prior"]
  ]);
  expect((await axe(container)).violations).toEqual([]);
});

it("shows missing facts as missing", () => {
  render(<ComparisonFrame frame={{ ...frame, currency: null, basis: null, prior: { name: "Prior", label: null } }} />);
  expect(facts()).toEqual(expect.arrayContaining([["Currency", "Not stated"], ["Basis", "Not stated"], ["Prior", "Not available"]]));
});

it("names both sides and the variance after the data, not a fixed Current and Prior", () => {
  render(<ComparisonFrame frame={{ ...frame, current: { name: "Recorded by now", label: "As of Nov 30, 2026" },
    prior: { name: "Recorded by Dec 5, 2026", label: "As of Nov 30, 2026" } }} />);
  expect(facts()).toEqual(expect.arrayContaining([["Recorded by Dec 5, 2026", "As of Nov 30, 2026"], ["Variance", "Recorded by now minus recorded by Dec 5, 2026"]]));
  expect(screen.queryByText("Prior")).toBeNull();
});
