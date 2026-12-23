import { getHostIdentity, getPersonalWorkspace, savePersonalWorkspaceItem } from "@/lib/api/operator-workstation.api";
import type { WorkspaceSyncRemote } from "@/lib/workspace-sync-engine";

/** Personal workspace items sync with the signed-in operator's host through the personal workspace API. */
export const apiWorkspaceSyncRemote: WorkspaceSyncRemote = {
  getHostIdentity: () => getHostIdentity(),
  list: (since) => getPersonalWorkspace(since),
  put: (itemId, change) => savePersonalWorkspaceItem(itemId, change)
};
