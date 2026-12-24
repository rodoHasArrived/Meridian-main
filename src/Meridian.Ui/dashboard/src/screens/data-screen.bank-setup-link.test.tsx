import { fireEvent, render, screen } from "@testing-library/react";
import { Link, MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { BANK_SETUP_ROUTE, useBankSetupLink } from "./data-screen.bank-setup-link";

function Probe({ vm }: { vm: Parameters<typeof useBankSetupLink>[0] }) {
  useBankSetupLink(vm);
  return <Link to={BANK_SETUP_ROUTE}>Restore</Link>;
}
const model = (workstream = "providers") => ({ workstream, openProviderSetup: vi.fn(), updateProviderForm: vi.fn() });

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

  it("does nothing on another data page", () => {
    const vm = model("backfills");
    render(<MemoryRouter initialEntries={["/data/backfills?setup=bank"]}><Probe vm={vm} /></MemoryRouter>);
    expect(vm.openProviderSetup).not.toHaveBeenCalled();
  });
});
