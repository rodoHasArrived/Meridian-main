import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import {
  buildOperatingScopeFromSearch,
  operatingScopeApplicabilityForRoute,
  operatingScopeDimensionsForRoute,
  STRATEGY_RUN_LEDGER_RUN_SELECT_ID
} from "@/app-shell.operating-scope";
import { OperatingScopeBar } from "@/components/meridian/operating-scope-bar";

describe("OperatingScopeBar", () => {
  it("shrinks to All authorized scopes, never None or four empty fields, when nothing is set", () => {
    render(<OperatingScopeBar operatingScope={buildOperatingScopeFromSearch("")} onEditOperatingScope={vi.fn()} />);

    const bar = screen.getByRole("button", { name: "Operating scope: All authorized scopes" });
    expect(bar).toHaveTextContent(/^Scope All authorized scopes$/);
    expect(within(bar).getByText("All authorized scopes").closest("[title]")).toHaveAttribute(
      "title",
      "Not narrowed: covers everything you are authorized to see, and each screen's default date range"
    );
    expect(bar).toHaveAttribute("aria-haspopup", "dialog");
    expect(bar).not.toHaveTextContent(/none|no scope selected/i);
  });

  it("prints set dimensions in order and opens the scope picker", async () => {
    const user = userEvent.setup();
    const onEdit = vi.fn();
    render(
      <OperatingScopeBar
        operatingScope={buildOperatingScopeFromSearch("?fundAccountId=fund-1&symbol=MSFT&provider=Alpaca&from=2026-05-01&to=2026-05-15")}
        onEditOperatingScope={onEdit}
      />
    );

    const bar = screen.getByRole("button", {
      name: "Operating scope: Account fund-1, Subject MSFT, Provider Alpaca, Period 2026-05-01 to 2026-05-15"
    });
    // Only the fields that are set are listed.
    expect(bar).toHaveTextContent(/^Scope Account fund-1 › Subject MSFT › Provider Alpaca › Period 2026-05-01 to 2026-05-15$/);

    await user.click(bar);
    expect(onEdit).toHaveBeenCalledTimes(1);
  });

  it("mutes a carried dimension the screen does not filter by and says so", () => {
    render(
      <OperatingScopeBar
        operatingScope={buildOperatingScopeFromSearch("?fundAccountId=fund-1&symbol=MSFT")}
        onEditOperatingScope={vi.fn()}
        scopeDimensionsInEffect={["symbol", "provider", "window"]}
      />
    );

    const bar = screen.getByRole("button", { name: "Operating scope: Account fund-1 Retained, Subject MSFT" });
    expect(bar).toHaveAccessibleDescription("Applied on this screen: Subject MSFT. Retained for other screens: Account fund-1.");
    expect(within(bar).getByText("fund-1").closest("[title]")).toHaveAttribute("title", "Account: carried, but not applied on this screen");
    expect(within(bar).getByText("MSFT").closest("[title]")).toHaveAttribute("title", "Subject: applied here");
  });

  it("visibly labels retained and unavailable scope on the current-session Orders blotter", () => {
    const route = "/trading/orders?symbol=ZZTEST&asOf=2026-04-28&fundAccountId=invalid-account";
    render(<OperatingScopeBar
      operatingScope={buildOperatingScopeFromSearch(route.split("?")[1])}
      scopeDimensionsInEffect={operatingScopeDimensionsForRoute(route)}
      scopeApplicability={operatingScopeApplicabilityForRoute(route)}
    />);
    const bar = screen.getByRole("group", { name: /^Operating scope:/ });
    expect(within(bar).getAllByText("Retained")).toHaveLength(2);
    expect(within(bar).getByText("Not available")).toBeVisible();
    expect(bar).toHaveAccessibleName("Operating scope: Account invalid-account Not available, Subject ZZTEST Retained, Period as of 2026-04-28 Retained");
    expect(bar).toHaveAccessibleDescription(/Retained for other screens: Subject ZZTEST, Period as of 2026-04-28. Scope unavailable: Account invalid-account/);
  });

  it("renders a static, still labelled bar without an opener", () => {
    render(<OperatingScopeBar operatingScope={buildOperatingScopeFromSearch("")} />);

    expect(screen.queryByRole("button")).toBeNull();
    expect(screen.getByRole("group", { name: "Operating scope: All authorized scopes" })).toBeInTheDocument();
  });

  it("prints entity and fund names when known and keeps a retained fund visible but muted", () => {
    render(
      <OperatingScopeBar
        operatingScope={buildOperatingScopeFromSearch("?entityId=entity-1&fundId=fund-9&from=2026-11-01&to=2026-11-14")}
        onEditOperatingScope={vi.fn()}
        scopeDimensionsInEffect={["entityId", "fundAccountId", "window"]}
        valueLabels={{ entityId: "Meridian Holdings LP", fundId: "Growth Fund I" }}
      />
    );

    const bar = screen.getByRole("button", {
      name: "Operating scope: Entity Meridian Holdings LP, Fund Growth Fund I Retained, Period 2026-11-01 to 2026-11-14"
    });
    expect(within(bar).getByText("Growth Fund I").closest("[title]")).toHaveAttribute("title", "Fund: carried, but not applied on this screen");
    expect(bar).toHaveAccessibleDescription(
      "Applied on this screen: Entity Meridian Holdings LP, Period 2026-11-01 to 2026-11-14. Retained for other screens: Fund Growth Fund I."
    );
  });

  it("shows Entity and Fund applied on a fund-narrowing route once the organization graph is loaded", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=entity-1&fundId=fund-9");
    const { rerender } = render(
      <OperatingScopeBar
        operatingScope={scope}
        onEditOperatingScope={vi.fn()}
        scopeDimensionsInEffect={operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: true })}
        valueLabels={{ fundId: "Growth Fund I" }}
      />
    );

    let bar = screen.getByRole("button", { name: /^Operating scope:/ });
    expect(within(bar).getByText("Growth Fund I").closest("[title]")).toHaveAttribute("title", "Fund: applied here");
    expect(bar).not.toHaveAttribute("aria-describedby");

    // Without the graph (permission-limited operator) the screen shows every row, so the bar keeps
    // Entity and Fund retained.
    rerender(
      <OperatingScopeBar
        operatingScope={scope}
        onEditOperatingScope={vi.fn()}
        scopeDimensionsInEffect={operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: false })}
      />
    );
    bar = screen.getByRole("button", { name: /^Operating scope:/ });
    expect(within(bar).getByText("fund-9").closest("[title]")).toHaveAttribute("title", "Fund: carried, but not applied on this screen");
    expect(bar).toHaveAccessibleDescription(
      "No selected scope dimensions apply on this screen. Retained for other screens: Entity entity-1, Fund fund-9."
    );
  });

  it("states a required run beside the bar and moves focus to the screen's run selector", async () => {
    const user = userEvent.setup();
    const onEdit = vi.fn();
    const route = "/strategy/run-ledger";
    render(<>
      <OperatingScopeBar
        operatingScope={buildOperatingScopeFromSearch("")}
        onEditOperatingScope={onEdit}
        scopeApplicability={operatingScopeApplicabilityForRoute(route)}
      />
      <label htmlFor={STRATEGY_RUN_LEDGER_RUN_SELECT_ID}>Strategy run</label>
      <input id={STRATEGY_RUN_LEDGER_RUN_SELECT_ID} />
    </>);

    const region = screen.getByRole("region", { name: "Operating scope bar" });
    expect(within(region).getByText("Run required for Run ledger")).toBeVisible();
    await user.click(within(region).getByRole("button", { name: "Choose run: Run required for Run ledger" }));
    // The picker cannot choose a run; the action lands where one can be chosen.
    expect(screen.getByRole("textbox", { name: "Strategy run" })).toHaveFocus();
    expect(onEdit).not.toHaveBeenCalled();
  });

  it("states an unavailable account beside the bar with a Review scope action", () => {
    const route = "/trading/orders?fundAccountId=invalid-account";
    render(<OperatingScopeBar
      operatingScope={buildOperatingScopeFromSearch(route.split("?")[1])}
      onEditOperatingScope={vi.fn()}
      scopeApplicability={operatingScopeApplicabilityForRoute(route)}
    />);

    const region = screen.getByRole("region", { name: "Operating scope bar" });
    expect(within(region).getByText("Selected account unavailable")).toBeVisible();
    expect(within(region).getByRole("button", { name: "Review scope: Selected account unavailable" })).toBeInTheDocument();
    expect(within(region).getByText("invalid-account").closest(".operating-scope-bar-segment"))
      .toHaveClass("operating-scope-bar-segment-unavailable");
  });

  it("says an account is required to trade and leaves the action to the inline account picker", () => {
    const { rerender } = render(<OperatingScopeBar
      operatingScope={buildOperatingScopeFromSearch("")}
      onEditOperatingScope={vi.fn()}
      accountRequiredTo="trade"
      accountPicker={<button type="button">Choose account</button>}
    />);

    const region = screen.getByRole("region", { name: "Operating scope bar" });
    expect(within(region).getByText("Account required to trade")).toBeVisible();
    expect(within(region).queryByRole("button", { name: /^Select account/ })).toBeNull();

    // Without an inline picker the bar offers its own action.
    rerender(<OperatingScopeBar operatingScope={buildOperatingScopeFromSearch("")} onEditOperatingScope={vi.fn()} accountRequiredTo="trade" />);
    expect(screen.getByRole("button", { name: "Select account: Account required to trade" })).toBeInTheDocument();

    // `all` spans every account, so it does not satisfy the need for one.
    rerender(<OperatingScopeBar operatingScope={buildOperatingScopeFromSearch("?fundAccountId=ALL")} onEditOperatingScope={vi.fn()} accountRequiredTo="trade" />);
    expect(screen.getByText("Account required to trade")).toBeVisible();

    // Once an account is in scope the requirement is met.
    rerender(<OperatingScopeBar operatingScope={buildOperatingScopeFromSearch("?fundAccountId=fund-1")} onEditOperatingScope={vi.fn()} accountRequiredTo="trade" />);
    expect(screen.queryByText("Account required to trade")).toBeNull();
  });
});
