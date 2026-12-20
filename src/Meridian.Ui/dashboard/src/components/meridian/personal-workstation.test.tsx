import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Link, useLocation } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { PersonalContext, usePersonalWorkstation } from "./personal-workstation";
import { PersonalDrawer } from "./personal-drawer";
import { EntityInspectorProvider, EntityLink } from "./entity-inspector";
import { WorkspaceNav } from "./workspace-nav";
import { preferenceKey } from "@/lib/workstation-personalization";

const session = {};
function Desk({ owner }: { owner: string | null }) {
  const desk = usePersonalWorkstation(owner, true);
  const location = useLocation();
  return <PersonalContext.Provider value={desk}>
    <output>{location.pathname + location.search + location.hash}</output>
    <Link to="/">Home</Link>
    <WorkspaceNav />
    <EntityInspectorProvider sessionIdentity={session} scopeKey="one">
      <EntityLink record={{ kind: "run", id: "private-run", label: "Run ABC", summary: [],
        workspaceHref: "/strategy/promotions?runId=private-run" }} />
    </EntityInspectorProvider>
    <PersonalDrawer scope={{}} />
  </PersonalContext.Provider>;
}

afterEach(() => { localStorage.clear(); vi.restoreAllMocks(); });

it.each(["/", "/today", "/?symbol=AAA", "/#evidence", "/trading/orders"])("honors explicit routes and Home on entry at %s", async route => {
  localStorage.setItem(preferenceKey("alice"), JSON.stringify({ start: "portfolio" }));
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={[route]}><Desk owner="alice" /></MemoryRouter>);
  expect(screen.getByRole("status").textContent).toBe(route === "/" ? "/portfolio" : route);
  await user.click(screen.getByRole("link", { name: "Home" }));
  expect(screen.getByRole("status").textContent).toBe("/");
});

it("uses scoped destinations without storing scope, and separates recent and starred records by operator", async () => {
  const user = userEvent.setup();
  const view = (owner: string) => <MemoryRouter initialEntries={["/trading/orders?symbol=AAA"]}><Desk owner={owner} /></MemoryRouter>;
  const { rerender } = render(view("alice"));
  const open = () => user.click(screen.getByRole("button", { name: "Favorites and recent records" }));
  await open();
  await user.click(screen.getByRole("button", { name: "Favorite Trading / Orders" }));
  await user.keyboard("{Escape}");
  expect(screen.getByRole("link", { name: "Favorite Trading / Orders" }).getAttribute("href")).toContain("symbol=AAA");
  await user.click(screen.getByRole("link", { name: "Inspect Run ABC" }));
  await user.click(screen.getByRole("button", { name: "Favorite this record" }));
  await user.keyboard("{Escape}");
  await open();
  expect(screen.getAllByRole("link", { name: /^Run ABC/ })).toHaveLength(2);
  await user.click(screen.getByRole("button", { name: "Clear recent" }));
  expect(screen.getAllByRole("link", { name: /^Run ABC/ })).toHaveLength(1);
  expect(localStorage.getItem(preferenceKey("alice"))).not.toMatch(/AAA|private-run|Run ABC/);
  rerender(view("bob"));
  await open();
  expect(screen.queryByRole("link", { name: /^Run ABC|Favorite Trading/ })).toBeNull();
});

it("reports unavailable storage while keeping changes usable", async () => {
  vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("quota"); });
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={["/trading/orders"]}><Desk owner="alice" /></MemoryRouter>);
  await user.click(screen.getByRole("button", { name: "Favorites and recent records" }));
  await user.click(screen.getByRole("button", { name: "Favorite Trading / Orders" }));
  await waitFor(() => expect(screen.getByText(/this visit only\.$/)).toBeVisible());
  expect(screen.getByRole("link", { name: "Favorite Trading / Orders" })).toBeVisible();
});
