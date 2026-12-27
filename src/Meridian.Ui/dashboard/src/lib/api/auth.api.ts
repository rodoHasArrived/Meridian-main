import { apiGetJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { isApiError } from "@/lib/api-errors";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

/**
 * The signed-in operator's username from `GET /api/auth/me`, or `null` when no one is signed in.
 *
 * Use this, not the workstation session's `displayName`, wherever the browser needs to know *who*
 * is operating (client-side recovery keys, per-operator component state). The server fills
 * `displayName` with a desk label ("Meridian Operator", "<strategy> Desk"), so every operator on the
 * same desk shares it. Request bodies should not carry an actor at all: governed write routes take
 * the actor from the authenticated session and overwrite any client-supplied value.
 */
export async function getSignedInUsername(options: ApiRequestOptions = {}): Promise<string | null> {
  return (await getSignedInOperator(options))?.username ?? null;
}

export interface SignedInOperator {
  username: string;
  companyId?: string;
  /** In-memory comparison only. Never send a client-selected actor with a command. */
  identity: string;
  /** No one is signed in; the host lets this browser work without an account and saves nothing personal. */
  isLocalOperator?: boolean;
  canManageCredentials?: boolean;
  canManageProviders?: boolean;
  canManageDirectLending?: boolean;
  /** Null when the host did not report permissions; unknown is not the same as refused. */
  permissionNames?: readonly string[] | null;
}

export async function getSignedInOperator(options: ApiRequestOptions = {}): Promise<SignedInOperator | null> {
  try {
    const caller = await apiGetJson<{ username?: unknown; companyId?: string; role?: string; permissions?: string; permissionNames?: string[]; isLocalOperator?: boolean }>(UI_API_ROUTES.AuthApiMe, { ...options, allowDevelopmentFallback: false });
    const username = typeof caller?.username === "string" ? caller.username.trim() : "";
    if (!username) return null;
    const permissions = Array.isArray(caller.permissionNames) ? [...caller.permissionNames].sort() : caller.permissions;
    return {
      username,
      companyId: caller.companyId,
      isLocalOperator: caller.isLocalOperator === true,
      canManageCredentials: Array.isArray(permissions) && permissions.includes("ManageCredentials"),
      canManageProviders: Array.isArray(permissions) && permissions.includes("ManageProviders"),
      canManageDirectLending: Array.isArray(permissions) && permissions.includes("ManageDirectLending"),
      permissionNames: Array.isArray(permissions) ? permissions : null,
      identity: JSON.stringify([username, caller.companyId, caller.role, permissions])
    };
  } catch (error: unknown) {
    if (isApiError(error) && (error.status === 401 || error.status === 403 || error.status === 404)) return null;
    throw error;
  }
}
