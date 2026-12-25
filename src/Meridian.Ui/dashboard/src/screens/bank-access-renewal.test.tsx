import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as workstation from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { renewBankAccess } from "@/lib/api/bank-connections.api";
import { openPlaidLink } from "@/lib/plaid-link";
import { BankAccessRenewal } from "./bank-access-renewal";

vi.mock("@/lib/plaid-link", () => ({ openPlaidLink: vi.fn() }));
vi.mock("@/lib/api", async original => ({ ...await original<typeof workstation>(), apiPostJson: vi.fn(), createPlaidLinkToken: vi.fn() }));

beforeEach(() => vi.resetAllMocks());

describe("BankAccessRenewal", () => {
  it("opens Link for the linked bank, then asks the host to confirm it, and never exchanges a new bank", async () => {
    vi.mocked(workstation.createPlaidLinkToken).mockResolvedValue({ linkToken: "link-1", products: [] });
    vi.mocked(openPlaidLink).mockResolvedValue({ publicToken: "public-1", metadata: {} });
    const onRenewed = vi.fn();
    render(<BankAccessRenewal itemId="item/1" name="First Bank" onRenewed={onRenewed} />);
    fireEvent.click(screen.getByRole("button", { name: "Sign in to bank again: First Bank" }));
    await waitFor(() => expect(onRenewed).toHaveBeenCalledTimes(1));
    expect(workstation.createPlaidLinkToken).toHaveBeenCalledWith({ updateItemId: "item/1" });
    expect(openPlaidLink).toHaveBeenCalledWith("link-1");
    expect(vi.mocked(workstation.apiPostJson).mock.calls).toEqual([["/api/plaid/items/item%2F1/restore-access", { publicToken: "public-1" }]]);
  });

  it("does not confirm access when the sign-in is closed early", async () => {
    vi.mocked(workstation.createPlaidLinkToken).mockResolvedValue({ linkToken: "link-1", products: [] });
    vi.mocked(openPlaidLink).mockRejectedValue(new Error("closed"));
    await expect(renewBankAccess("item-1")).rejects.toThrow("closed");
    expect(workstation.apiPostJson).not.toHaveBeenCalled();
  });

  it("checks access renewed at the bank without opening Link, and says when it is not renewed yet", async () => {
    vi.mocked(workstation.apiPostJson).mockRejectedValue(new ApiError({ path: "/x", status: 409, detail: "The bank has not renewed access yet." }));
    const onRenewed = vi.fn();
    render(<BankAccessRenewal itemId="item-1" name="First Bank" onRenewed={onRenewed} />);
    fireEvent.click(screen.getByRole("button", { name: "Check access: First Bank" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The bank has not renewed access yet.");
    expect(openPlaidLink).not.toHaveBeenCalled();
    expect(workstation.apiPostJson).toHaveBeenCalledWith("/api/plaid/items/item-1/restore-access", {});
    expect(onRenewed).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Check access: First Bank" })).toBeEnabled();
  });
});
