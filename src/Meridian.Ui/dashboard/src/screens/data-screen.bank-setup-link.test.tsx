import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Link, MemoryRouter, useLocation } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import * as templateApi from "@/lib/api/provider-connection-templates.api";
import { DataScreen } from "@/screens/data-screen";
import { renderWithRouter } from "@/test/render";
import { BANK_SETUP_ROUTE, useBankSetupLink } from "./data-screen.bank-setup-link";

function Address() {
  const { pathname, search } = useLocation();
  return <output aria-label="Address">{pathname + search}</output>;
}
function Probe({ vm }: { vm: Parameters<typeof useBankSetupLink>[0] }) {
  useBankSetupLink(vm);
  return <><Link to={BANK_SETUP_ROUTE}>Restore</Link><Address /></>;
}
const model = (workstream = "providers") => ({ workstream, providerSetupOpen: false, openProviderSetup: vi.fn(), updateProviderForm: vi.fn() });

describe("useBankSetupLink", () => {
  it("opens the bank form when linked to, and again when the link is followed again", () => {
    const vm = model();
    render(<MemoryRouter initialEntries={["/data/providers"]}><Probe vm={vm} /></MemoryRouter>);
    expect(vm.openProviderSetup).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("link", { name: "Restore" }));
    expect(vm.openProviderSetup).toHaveBeenCalledTimes(1);
    expect(vm.updateProviderForm).toHaveBeenLastCalledWith("kind", "plaid");
    fireEvent.click(screen.getByRole("link", { name: "Restore" }));
    expect(vm.openProviderSetup).toHaveBeenCalledTimes(2);
  });

  it("drops only its own parameter once used", () => {
    const vm = model();
    render(<MemoryRouter initialEntries={["/data/providers?setup=bank&focus=plaid"]}><Probe vm={vm} /></MemoryRouter>);
    expect(vm.openProviderSetup).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText("Address")).toHaveTextContent("/data/providers?focus=plaid");
  });

  it("does nothing on another data page", () => {
    const vm = model("backfills");
    render(<MemoryRouter initialEntries={["/data/backfills?setup=bank"]}><Probe vm={vm} /></MemoryRouter>);
    expect(vm.openProviderSetup).not.toHaveBeenCalled();
    expect(screen.getByLabelText("Address")).toHaveTextContent("/data/backfills?setup=bank");
  });
});

it("shows the bank form from the link, then the usual connection choices from Add provider", async () => {
  const user = userEvent.setup();
  const templates = vi.spyOn(templateApi, "listConnectionTemplates").mockResolvedValue([]);
  try {
    renderWithRouter(<><DataScreen data={{ metrics: [], providers: [], backfills: [], exports: [] }} /><Address /></>,
      { initialEntries: [BANK_SETUP_ROUTE] });
    expect(await screen.findByRole("dialog", { name: "Configure provider" })).toBeVisible();
    expect(screen.getByLabelText("Address")).toHaveTextContent(/^\/data\/providers$/);
    await user.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    await user.click(screen.getByRole("button", { name: "Add a provider connection" }));
    expect(await screen.findByRole("dialog", { name: "Add provider connection" })).toBeVisible();
  } finally {
    templates.mockRestore();
  }
});
