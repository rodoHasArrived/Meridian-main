import { act, fireEvent, render, screen } from "@testing-library/react";
import { getSignedInOperator } from "@/lib/api/auth.api";
import { OrderRecoveryProvider, useOrderRecovery } from "./order-recovery";
import { useWorkstationOperator } from "./use-workstation-operator";

vi.mock("@/lib/api/auth.api", () => ({ getSignedInOperator: vi.fn() }));

function Ticket() {
  const { retain, unconfirmed } = useOrderRecovery("book");
  return <button onClick={() => retain("pending")}>{unconfirmed?.id ?? "new ticket"}</button>;
}

function Workspace() {
  const operator = useWorkstationOperator();
  return (
    <OrderRecoveryProvider key={operator.generation}>
      {operator.verificationFailed ? <span>unverified</span> : operator.ready && <Ticket />}
    </OrderRecoveryProvider>
  );
}

it("keeps an unresolved order across a verification outage only for the same verified operator", async () => {
  const caller = { username: "alice", identity: "alice:company-a" };
  vi.mocked(getSignedInOperator).mockResolvedValueOnce(caller)
    .mockRejectedValueOnce(new Error("offline")).mockResolvedValueOnce(caller)
    .mockResolvedValueOnce({ ...caller, identity: "alice:company-b" });
  render(<Workspace />);
  fireEvent.click(await screen.findByText("new ticket"));
  expect(screen.getByText("pending")).toBeVisible();
  const verify = () => act(async () => { window.dispatchEvent(new Event("focus")); });
  await verify();
  expect(screen.getByText("unverified")).toBeVisible();
  expect(screen.queryByRole("button")).not.toBeInTheDocument();
  await verify();
  expect(screen.getByText("pending")).toBeVisible();
  await verify();
  expect(screen.getByText("new ticket")).toBeVisible();
});
