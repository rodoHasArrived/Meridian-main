import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { apiGetJson } from "@/lib/api/http-client";
import { getSignedInOperator, getSignedInUsername } from "@/lib/api/auth.api";

vi.mock("@/lib/api/http-client", () => ({ apiGetJson: vi.fn() }));

const get = vi.mocked(apiGetJson);

describe("getSignedInUsername", () => {
  beforeEach(() => get.mockReset());

  it("reads the username from /api/auth/me without a development fixture fallback", async () => {
    get.mockResolvedValueOnce({ username: "  a.chen ", role: "Operator" });
    const controller = new AbortController();
    await expect(getSignedInUsername({ signal: controller.signal })).resolves.toBe("a.chen");
    expect(get).toHaveBeenCalledWith("/api/auth/me", { signal: controller.signal, allowDevelopmentFallback: false });
  });

  it.each([{}, { username: "" }, { username: "   " }, { username: 7 }])("returns null for a missing username %#", async (body) => {
    get.mockResolvedValueOnce(body);
    await expect(getSignedInUsername()).resolves.toBeNull();
  });

  it.each([401, 403, 404])("returns null when no one is signed in (%i)", async (status) => {
    get.mockRejectedValueOnce(new ApiError({ path: "/api/auth/me", status }));
    await expect(getSignedInUsername()).resolves.toBeNull();
  });

  it("propagates other failures", async () => {
    const failure = new ApiError({ path: "/api/auth/me", status: 500 });
    get.mockRejectedValueOnce(failure);
    await expect(getSignedInUsername()).rejects.toBe(failure);
  });
});


it("distinguishes company and permission changes without relying on permission order", async () => {
  const profile = { username: "alice", role: "Operator", companyId: "A", permissionNames: ["Read", "Manage"] };
  get.mockResolvedValueOnce(profile)
    .mockResolvedValueOnce({ ...profile, permissionNames: ["Manage", "Read"] })
    .mockResolvedValueOnce({ ...profile, companyId: "B" })
    .mockResolvedValueOnce({ ...profile, permissionNames: ["Read"] });
  const operator = await getSignedInOperator();
  expect(operator?.username).toBe("alice");
  expect(await getSignedInOperator()).toEqual(operator);
  expect((await getSignedInOperator())?.identity).not.toBe(operator?.identity);
  expect((await getSignedInOperator())?.identity).not.toBe(operator?.identity);
});

it("uses explicit credential permission, independent of the displayed role", async () => {
  get.mockResolvedValueOnce({ username: "reader", role: "Admin", permissionNames: ["ViewData"] })
    .mockResolvedValueOnce({ username: "manager", role: "Operator", permissionNames: ["ManageCredentials"] });
  expect((await getSignedInOperator())?.canManageCredentials).toBe(false);
  expect((await getSignedInOperator())?.canManageCredentials).toBe(true);
});

it("distinguishes provider management from credential access", async () => {
  get.mockResolvedValueOnce({ username: "reader", role: "Admin", permissionNames: ["ViewConfig", "ManageCredentials"] })
    .mockResolvedValueOnce({ username: "manager", permissionNames: ["ManageProviders"] });
  expect((await getSignedInOperator())?.canManageProviders).toBe(false);
  expect((await getSignedInOperator())?.canManageProviders).toBe(true);
});

it("marks a local operator only when the host says that no one signed in", async () => {
  get.mockResolvedValueOnce({ username: "local-operator", role: "Admin", isLocalOperator: true })
    .mockResolvedValueOnce({ username: "alice", role: "Admin" });
  expect((await getSignedInOperator())?.isLocalOperator).toBe(true);
  expect((await getSignedInOperator())?.isLocalOperator).toBe(false);
});
