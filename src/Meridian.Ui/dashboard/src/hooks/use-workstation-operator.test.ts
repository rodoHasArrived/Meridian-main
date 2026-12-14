import { act, renderHook, waitFor } from "@testing-library/react";
import { getSignedInOperator } from "@/lib/api/auth.api";
import { useWorkstationOperator } from "./use-workstation-operator";

vi.mock("@/lib/api/auth.api", () => ({ getSignedInOperator: vi.fn() }));

it("keeps an unresolved order across a verification outage only for the same verified operator", async () => {
  const caller = { username: "alice", identity: "alice:company-a" };
  vi.mocked(getSignedInOperator).mockResolvedValueOnce(caller)
    .mockRejectedValueOnce(new Error("offline")).mockResolvedValueOnce(caller)
    .mockResolvedValueOnce({ ...caller, identity: "alice:company-b" });
  const { result } = renderHook(useWorkstationOperator);
  await waitFor(() => expect(result.current.ready).toBe(true));
  const recovery = result.current.orderRecovery;
  recovery.set("book", { id: "pending", account: "account" });
  await act(async () => { expect(await result.current.verify()).toBe(false); });
  expect(result.current.verificationFailed).toBe(true);
  await act(async () => { await result.current.verify(); });
  expect(result.current.verificationFailed).toBe(false);
  expect(result.current.orderRecovery.get("book")?.id).toBe("pending");
  await act(async () => { await result.current.verify(); });
  expect(result.current.orderRecovery.size).toBe(0);
  expect(result.current.orderRecovery).not.toBe(recovery);
});
