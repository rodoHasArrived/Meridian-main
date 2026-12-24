import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ProviderAccountLookup } from "./provider-account-lookup";
import type { ProviderCredentialFieldMetadata } from "@/types";

const fields: ProviderCredentialFieldMetadata[] = [
  { name: "KeyId", label: "Key ID", required: true, inputKind: "Password" },
  { name: "SecretKey", label: "Secret key", required: true, inputKind: "Password" }
];
const result = { providerId: "alpaca", status: "Verified" as const, message: "Belongs to PA-9.", environment: "paper", externalAccountId: "PA-9" };

function enter() {
  fireEvent.change(screen.getByLabelText("Account lookup Key ID"), { target: { value: "key" } });
  fireEvent.change(screen.getByLabelText("Account lookup Secret key"), { target: { value: "synthetic-secret" } });
}
const find = () => screen.getByRole("button", { name: "Find account", hidden: true });

describe("provider account lookup", () => {
  it("hands back the account and the credentials that found it, then clears them", async () => {
    const lookUp = vi.fn().mockResolvedValue(result);
    const onFound = vi.fn();
    render(<ProviderAccountLookup providerId="alpaca" environment="paper" fields={fields} onFound={onFound} lookUp={lookUp} />);
    expect(find()).toBeDisabled();
    enter();
    fireEvent.click(find());

    await waitFor(() => expect(onFound).toHaveBeenCalledWith("PA-9", { KeyId: "key", SecretKey: "synthetic-secret" }));
    expect(lookUp).toHaveBeenCalledWith({ providerId: "alpaca", environment: "paper", credentials: { KeyId: "key", SecretKey: "synthetic-secret" } }, expect.anything());
    expect(screen.getByLabelText("Account lookup Secret key")).toHaveValue("");
    expect(screen.getByLabelText("Account lookup Secret key")).toHaveAttribute("type", "password");
  });

  it("shows a refusal and fills in nothing", async () => {
    const onFound = vi.fn();
    render(<ProviderAccountLookup providerId="alpaca" environment="paper" fields={fields} onFound={onFound}
      lookUp={vi.fn().mockResolvedValue({ ...result, status: "Rejected", message: "The provider refused these credentials.", externalAccountId: null })} />);
    enter();
    fireEvent.click(find());

    expect(await screen.findByText("The provider refused these credentials.")).toBeInTheDocument();
    expect(onFound).not.toHaveBeenCalled();
  });

  it("drops an answer when the environment changed while it was being looked up", async () => {
    let answer: (value: typeof result) => void = () => undefined;
    const lookUp = vi.fn().mockReturnValue(new Promise<typeof result>(resolve => { answer = resolve; }));
    const onFound = vi.fn();
    const { rerender } = render(<ProviderAccountLookup providerId="alpaca" environment="paper" fields={fields} onFound={onFound} lookUp={lookUp} />);
    enter();
    fireEvent.click(find());
    rerender(<ProviderAccountLookup providerId="alpaca" environment="live" fields={fields} onFound={onFound} lookUp={lookUp} />);
    answer(result);
    fireEvent.click(screen.getByRole("checkbox", { name: /live provider account/, hidden: true }));

    await waitFor(() => expect(find()).toBeEnabled());
    expect(onFound).not.toHaveBeenCalled();
  });

  it("sends live credentials only after the operator confirms they are live, and asks again after a change", async () => {
    const lookUp = vi.fn().mockResolvedValue({ ...result, environment: "live" });
    const props = { providerId: "alpaca", fields, onFound: vi.fn(), lookUp };
    const { rerender } = render(<ProviderAccountLookup {...props} environment="live" />);
    enter();
    expect(find()).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { name: /live provider account/, hidden: true }));
    expect(find()).toBeEnabled();
    rerender(<ProviderAccountLookup {...props} environment="paper" />);
    expect(screen.queryByRole("checkbox", { hidden: true })).not.toBeInTheDocument();
    rerender(<ProviderAccountLookup {...props} environment="live" />);
    expect(find()).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { hidden: true }));
    fireEvent.click(find());
    await waitFor(() => expect(lookUp).toHaveBeenCalledTimes(1));
  });
});
