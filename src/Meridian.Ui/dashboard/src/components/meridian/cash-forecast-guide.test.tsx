import { render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it } from "vitest";
import { isMountedWorkstationRoute } from "@/lib/workstation-route-presentation";
import { CashForecastGuide, type CashForecastKind } from "./cash-forecast-guide";

describe("CashForecastGuide", () => {
  it.each<[CashForecastKind, RegExp, string[]]>([
    ["portfolio", /run short of cash on a coming day/, ["Account cash forecast", "Strategy run cash flow", "Fund liquidity"]],
    ["account", /one account's cash add up/, ["Portfolio cash ladder", "Strategy run cash flow", "Fund liquidity"]],
    ["run", /not a live account/, ["Portfolio cash ladder", "Account cash forecast", "Fund liquidity"]],
    ["fund", /pay redemptions and distributions/, ["Portfolio cash ladder", "Account cash forecast", "Strategy run cash flow"]]
  ])("%s says which question it answers and links to the other three", (kind, question, links) => {
    render(<MemoryRouter><CashForecastGuide current={kind} /></MemoryRouter>);
    expect(screen.getByText(question)).toBeVisible();
    const rendered = screen.getAllByRole("link");
    expect(rendered.map(link => link.textContent)).toEqual(links);
    for (const link of rendered) {
      expect(isMountedWorkstationRoute(new URL(link.getAttribute("href")!, "https://host.invalid").pathname)).toBe(true);
    }
  });
});
