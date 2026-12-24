import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ConnectionAccountsPanel } from "./settings-connection-accounts-panel";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderConnectionAccount } from "@/types/provider-ownership.types";

const account = (externalAccountId: string, enabled = true, displayName: string | null = null): ProviderConnectionAccount =>
  ({ externalAccountId, displayName, enabled });

const connection = (accounts: ProviderConnectionAccount[] | null, id = "ib-main"): ProviderRoutingConnection =>
  ({ connectionId: id, displayName: id, externalAccountId: "DU-1", accounts } as ProviderRoutingConnection);

const add = (id: string) => {
  fireEvent.change(screen.getByLabelText("IB account to add"), { target: { value: id } });
  fireEvent.click(screen.getByText("Add to list"));
};
const saveButton = () => screen.getByRole("button", { name: "Save accounts" });

describe("ConnectionAccountsPanel", () => {
  it("turns a one-account connection into a list and sends what it replaced", async () => {
    const saved = [account("DU-1"), account("DU-2", true, "Fund B")];
    const save = vi.fn().mockResolvedValue(connection(saved));
    const onChanged = vi.fn();
    render(<ConnectionAccountsPanel displayName="IB" connection={connection(null)} onChanged={onChanged} api={{ save }} />);
    fireEvent.click(screen.getByText("Accounts this login reaches"));

    expect(saveButton()).toBeDisabled();
    expect(screen.queryByLabelText("Remove account DU-1")).toBeNull();
    add(" DU-2 ");
    fireEvent.change(screen.getByLabelText("Name for account DU-2"), { target: { value: " Fund B " } });
    fireEvent.click(saveButton());

    await waitFor(() => expect(onChanged).toHaveBeenCalledOnce());
    expect(save).toHaveBeenCalledWith("ib-main", { accounts: saved, expectedAccounts: [account("DU-1")] });
    expect(screen.getByLabelText("IB accounts status")).toHaveTextContent("Saved. 2 of 2 accounts can sync.");
    expect(saveButton()).toBeDisabled();
  });

  it("does not save a list with every account off, and refuses a duplicate", () => {
    render(<ConnectionAccountsPanel displayName="IB" connection={connection([account("DU-1", false), account("DU-2")])} api={{ save: vi.fn() }} />);
    fireEvent.click(screen.getByText("Accounts this login reaches"));

    add("DU-2");
    expect(screen.getByRole("alert")).toHaveTextContent("Account DU-2 is already listed.");
    fireEvent.click(screen.getByLabelText("Sync account DU-2"));
    expect(saveButton()).toBeDisabled();
  });

  it("keeps the edit when the server refuses a list that changed elsewhere", async () => {
    const save = vi.fn().mockRejectedValue(new Error("The account list changed since it was loaded."));
    render(<ConnectionAccountsPanel displayName="IB" connection={connection([account("DU-1"), account("DU-2")])} api={{ save }} />);
    fireEvent.click(screen.getByText("Accounts this login reaches"));

    fireEvent.click(screen.getByLabelText("Remove account DU-2"));
    fireEvent.click(saveButton());

    expect(await screen.findByRole("alert")).toHaveTextContent("Accounts not saved");
    expect(screen.queryByLabelText("Name for account DU-2")).toBeNull();
    expect(saveButton()).toBeEnabled();
  });

  it("drops unsaved edits when the retained list changes, and when another connection is selected", () => {
    const view = render(<ConnectionAccountsPanel displayName="IB" connection={connection(null)} />);
    fireEvent.click(screen.getByText("Accounts this login reaches"));
    add("DU-9");

    view.rerender(<ConnectionAccountsPanel displayName="IB" connection={connection([account("DU-1"), account("DU-3")])} />);
    expect(screen.queryByLabelText("Name for account DU-9")).toBeNull();
    expect(screen.getByLabelText("Name for account DU-3")).toBeInTheDocument();
    expect(screen.getByLabelText("IB accounts status")).toHaveTextContent("changed elsewhere");

    view.rerender(<ConnectionAccountsPanel displayName="IB" connection={connection(null, "other")} />);
    expect(screen.queryByLabelText("Name for account DU-3")).toBeNull();
    expect(screen.getByLabelText("IB accounts status")).toHaveTextContent("");
  });
});
