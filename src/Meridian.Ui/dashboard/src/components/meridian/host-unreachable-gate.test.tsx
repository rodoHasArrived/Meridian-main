import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { MemoryRouter, useLocation } from "react-router-dom";
import { beforeAll, beforeEach, expect, it, vi } from "vitest";
import { strategyDraftOwner } from "@/lib/strategy-draft-storage";
import { readStrategyDrafts } from "@/screens/strategy-builder-drafts.store";
import { HostUnreachableGate, importStrategyBuilder } from "./host-unreachable-gate";

const fetchSpy = vi.fn(async () => { throw new TypeError("Failed to fetch"); });

function Route() {
  return <output aria-label="route">{useLocation().pathname}</output>;
}

function renderGate(username: string | null) {
  const verify = vi.fn(async () => false);
  const view = render(
    <MemoryRouter initialEntries={["/trading"]}>
      <HostUnreachableGate operator={{ username, companyId: "company-a", lastVerifiedAt: username ? "2026-12-23T14:02:00Z" : null, verify }} />
      <Route />
    </MemoryRouter>
  );
  return { verify, ...view };
}

// The gate loads this screen lazily. Loading it here keeps a slow module load out of the time a query waits.
beforeAll(async () => { await importStrategyBuilder(); }, 30_000);

beforeEach(() => {
  window.localStorage.clear();
  window.sessionStorage.clear();
  fetchSpy.mockClear();
  vi.stubGlobal("fetch", fetchSpy);
});

it("lets the last confirmed operator work on strategy drafts without contacting the host", async () => {
  const user = userEvent.setup();
  const { container, verify } = renderGate("alice");
  expect(screen.getByRole("alert")).toHaveTextContent(/cannot be reached.*last answered at.*Figures, approvals and trading stay hidden/);

  await user.click(screen.getByRole("button", { name: "Work on strategy drafts offline" }));
  fireEvent.change(await screen.findByLabelText("Name", { selector: "#sb-name" }), { target: { value: "Offline idea" } });

  expect(await screen.findByText(/Your changes are kept on this browser/)).toBeInTheDocument();
  expect(readStrategyDrafts(strategyDraftOwner("alice", "company-a")!, window.localStorage).map((draft) => draft.name)).toEqual(["Offline idea"]);
  expect(screen.queryByRole("button", { name: "Save" })).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /Run research backtest/ })).not.toBeInTheDocument();
  expect(fetchSpy).not.toHaveBeenCalled();
  expect(screen.getByLabelText("route")).toHaveTextContent("/strategy/builder");
  expect((await axe(container)).violations).toEqual([]);

  await user.click(screen.getByRole("button", { name: "Try again now" }));
  expect(verify).toHaveBeenCalledTimes(1);
});

it("offers no drafts when nobody was confirmed as signed in", () => {
  renderGate(null);
  expect(screen.queryByRole("button", { name: "Work on strategy drafts offline" })).not.toBeInTheDocument();
});
