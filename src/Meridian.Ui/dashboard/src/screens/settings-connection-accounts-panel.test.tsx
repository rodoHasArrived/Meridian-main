import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ConnectionAccountsPanel } from "./settings-connection-accounts-panel";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderConnectionAccount, ProviderConnectionAccountDiscovery, ProviderConnectionDiscoveredAccount } from "@/types/provider-ownership.types";

const connection = (accounts: ProviderConnectionAccount[] | null = null, id = "ib"): ProviderRoutingConnection =>
  ({ connectionId: id, providerFamilyId: "ibkr", displayName: "IB main", connectionType: "Brokerage", tenantId: "tenant-a",
    externalAccountId: "DU-1", credentialEnvironment: "paper", enabled: true, accounts } as ProviderRoutingConnection);

const account = (id: string, overrides: Partial<ProviderConnectionDiscoveredAccount> = {}): ProviderConnectionDiscoveredAccount => ({
  externalAccountId: id, displayName: null, isConnectionAccount: false, listed: false, enabled: false, reported: true,
  reportedStatus: "active", currency: "USD", ...overrides
});

const own = account("DU-1", { isConnectionAccount: true, listed: true, enabled: true });

const found = (overrides: Partial<ProviderConnectionAccountDiscovery> = {}): ProviderConnectionAccountDiscovery => ({
  connectionId: "ib", status: "Found", detail: "The login reaches 3 accounts.", checkedAt: "2026-12-24T10:00:00Z",
  accounts: [own, account("DU-2", { displayName: "Second" }), account("DU-3")], ...overrides
});

const sync = (id: string) => screen.getByRole("checkbox", { name: `Sync account ${id}`, hidden: true });
const button = (name: string) => screen.getByRole("button", { name, hidden: true });

describe("connection accounts panel", () => {
  it("asks the provider only when told to, then saves the chosen accounts under the same connection", async () => {
    const discover = vi.fn().mockResolvedValue(found());
    const save = vi.fn().mockImplementation(async (_id: string, request: { accounts: ProviderConnectionAccount[] }) => connection(request.accounts));
    const onChanged = vi.fn();
    render(<ConnectionAccountsPanel displayName="IB" connection={connection()} onChanged={onChanged} api={{ discover, save }} />);

    expect(discover).not.toHaveBeenCalled();
    expect(sync("DU-1")).toBeChecked();
    fireEvent.click(button("Find accounts"));
    await waitFor(() => expect(sync("DU-2")).not.toBeChecked());
    expect(button("Save accounts")).toBeDisabled();

    fireEvent.click(sync("DU-2"));
    fireEvent.click(button("Save accounts"));

    await waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1));
    expect(save).toHaveBeenCalledWith("ib", {
      accounts: [
        { externalAccountId: "DU-1", displayName: null, enabled: true },
        { externalAccountId: "DU-2", displayName: "Second", enabled: true }
      ],
      expectedAccounts: [{ externalAccountId: "DU-1", displayName: null, enabled: true }]
    });
    expect(screen.getByLabelText("IB account list status")).toHaveTextContent("Account sync is on for 2 of 2 listed accounts.");
    const table = screen.getByRole("table", { name: "Accounts on IB main", hidden: true });
    expect(within(table).getByRole("row", { name: /DU-2/, hidden: true })).toHaveTextContent("Listed, sync on");
    expect(within(table).getByRole("row", { name: /DU-3/, hidden: true })).toHaveTextContent("Not listed");
    expect(button("Save accounts")).toBeDisabled();
  });

  it("keeps an account that is turned off on the list, and never turns off the last one", async () => {
    const accounts = [{ externalAccountId: "DU-1", displayName: null, enabled: true }, { externalAccountId: "DU-2", displayName: null, enabled: true }];
    const save = vi.fn().mockImplementation(async (_id: string, request: { accounts: ProviderConnectionAccount[] }) => connection(request.accounts));
    render(<ConnectionAccountsPanel displayName="IB" connection={connection(accounts)} api={{ save }} />);

    fireEvent.click(sync("DU-1"));
    fireEvent.click(sync("DU-2"));
    expect(button("Save accounts")).toBeDisabled();
    fireEvent.click(sync("DU-1"));
    fireEvent.click(button("Save accounts"));

    await waitFor(() => expect(save).toHaveBeenCalledWith("ib", { accounts: [accounts[0], { ...accounts[1], enabled: false }], expectedAccounts: accounts }));
    expect(await screen.findByText(/sync is on for 1 of 2 listed accounts/)).toBeInTheDocument();
  });

  it("says why nothing was read and offers no other account", async () => {
    const discover = vi.fn().mockResolvedValue(found({ status: "DifferentLogin", detail: "This login does not reach the account.", accounts: [{ ...own, reported: null }] }));
    render(<ConnectionAccountsPanel displayName="IB" connection={connection()} api={{ discover }} />);
    fireEvent.click(button("Find accounts"));

    expect(await screen.findByText("This login does not reach the account.")).toBeInTheDocument();
    expect(screen.getAllByRole("checkbox", { hidden: true })).toHaveLength(1);
    expect(screen.getByRole("table", { name: "Accounts on IB main", hidden: true })).toHaveTextContent("Not checked");
  });

  it("keeps the choice when a save is refused", async () => {
    const save = vi.fn().mockRejectedValue(new Error("The account list changed since it was shown."));
    render(<ConnectionAccountsPanel displayName="IB" connection={connection()} api={{ discover: vi.fn().mockResolvedValue(found()), save }} />);
    fireEvent.click(button("Find accounts"));
    await waitFor(() => expect(sync("DU-3")).toBeInTheDocument());
    fireEvent.click(sync("DU-3"));
    fireEvent.click(button("Save accounts"));

    expect(await screen.findByText("Account list not saved")).toBeInTheDocument();
    expect(sync("DU-3")).toBeChecked();
  });

  it("still says the list is saved when the page cannot refresh afterwards", async () => {
    const save = vi.fn().mockImplementation(async (_id: string, request: { accounts: ProviderConnectionAccount[] }) => connection(request.accounts));
    const onChanged = vi.fn().mockRejectedValue(new Error("offline"));
    render(<ConnectionAccountsPanel displayName="IB" connection={connection()} onChanged={onChanged} api={{ discover: vi.fn().mockResolvedValue(found()), save }} />);
    fireEvent.click(button("Find accounts"));
    await waitFor(() => expect(sync("DU-2")).toBeInTheDocument());
    fireEvent.click(sync("DU-2"));
    fireEvent.click(button("Save accounts"));

    expect(await screen.findByText(/^Account list saved\./)).toBeInTheDocument();
    await waitFor(() => expect(onChanged).toHaveBeenCalled());
    expect(screen.queryByText("Account list not saved")).not.toBeInTheDocument();
  });

  it("drops an answer for a connection that is no longer selected", async () => {
    let answer: (value: ProviderConnectionAccountDiscovery) => void = () => undefined;
    const discover = vi.fn().mockReturnValue(new Promise<ProviderConnectionAccountDiscovery>(resolve => { answer = resolve; }));
    const { rerender } = render(<ConnectionAccountsPanel displayName="IB" connection={connection()} api={{ discover }} />);
    fireEvent.click(button("Find accounts"));
    rerender(<ConnectionAccountsPanel displayName="IB" connection={connection(null, "other")} api={{ discover }} />);
    answer(found());

    await waitFor(() => expect(button("Find accounts")).toBeEnabled());
    expect(screen.queryByRole("checkbox", { name: "Sync account DU-2", hidden: true })).toBeNull();
  });
});
