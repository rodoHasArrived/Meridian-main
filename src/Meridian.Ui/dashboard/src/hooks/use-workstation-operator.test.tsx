import { act, fireEvent, render, screen } from "@testing-library/react";
import { getSignedInOperator } from "@/lib/api/auth.api";
import { OrderRecoveryProvider, useOrderRecovery } from "./order-recovery";
import { ApiError } from "@/lib/api-errors";
import { HOST_RECHECK_INTERVAL_MS, useWorkstationOperator } from "./use-workstation-operator";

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

function Connection() {
  const operator = useWorkstationOperator();
  if (!operator.verificationFailed) return <span>{operator.username ?? "checking"}</span>;
  return <span>{operator.hostUnreachable ? "host unreachable" : "verification failed"}</span>;
}

describe("host outage", () => {
  const caller = { username: "alice", identity: "alice:company-a" };
  const tick = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

  beforeEach(() => {
    vi.useFakeTimers();
    vi.mocked(getSignedInOperator).mockReset();
  });
  afterEach(() => vi.useRealTimers());

  it("asks an unreachable host again by itself and returns when it answers", async () => {
    vi.mocked(getSignedInOperator).mockResolvedValueOnce(caller)
      .mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockRejectedValueOnce(new ApiError({ path: "/api/auth/me", status: 503 }))
      .mockResolvedValue(caller);
    render(<Connection />);
    await tick(0);
    await act(async () => { window.dispatchEvent(new Event("focus")); });
    expect(screen.getByText("host unreachable")).toBeVisible();

    await tick(HOST_RECHECK_INTERVAL_MS);
    expect(screen.getByText("host unreachable")).toBeVisible();
    await tick(HOST_RECHECK_INTERVAL_MS);
    expect(screen.getByText("alice")).toBeVisible();

    const calls = vi.mocked(getSignedInOperator).mock.calls.length;
    await tick(HOST_RECHECK_INTERVAL_MS * 5);
    expect(getSignedInOperator).toHaveBeenCalledTimes(calls);
  });

  it("does not keep asking a host that answered with an error", async () => {
    vi.mocked(getSignedInOperator).mockResolvedValueOnce(caller)
      .mockRejectedValue(new ApiError({ path: "/api/auth/me", status: 500 }));
    render(<Connection />);
    await tick(0);
    await act(async () => { window.dispatchEvent(new Event("focus")); });
    expect(screen.getByText("verification failed")).toBeVisible();
    await tick(HOST_RECHECK_INTERVAL_MS * 3);
    expect(getSignedInOperator).toHaveBeenCalledTimes(2);
  });
});
