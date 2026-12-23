// Mirrors of Meridian.Contracts.Workstation local-first DTOs (LocalFirstWorkspaceDtos.cs):
// which installation answered, and the operator's personal workspace items exchanged by
// host-assigned revision. Personal workspace items are presentation context, never financial state.

/** Mirror of HostIdentityDto. */
export interface HostIdentity {
  installationId: string;
  /** production | research | demonstration | development | rehearsal | disaster-recovery | unclassified */
  environmentClassification: string;
  environmentDeclared: boolean;
  clonedFromInstallationId?: string | null;
  installationCreatedAt: string;
  applicationVersion: string;
  workspaceSyncProtocolVersion: number;
  observedAt: string;
  /** Fingerprint of the signed-in operator's workspace on this installation. */
  operatorWorkspaceFingerprint?: string | null;
}

/** Mirror of PersonalWorkspaceItemDto. */
export interface PersonalWorkspaceItem {
  itemId: string;
  kind: string;
  revision: number;
  deleted: boolean;
  name?: string | null;
  content?: string | null;
  contentSha256: string;
  updatedAt: string;
  updatedByDeviceId?: string | null;
}

/** Mirror of PersonalWorkspaceSnapshotDto. `since` 0 for a request with since > 0 means "full snapshot". */
export interface PersonalWorkspaceSnapshot {
  installationId: string;
  since: number;
  watermark: number;
  items: PersonalWorkspaceItem[];
  /** Whose items these are, so a client can refuse another operator's. */
  operatorWorkspaceFingerprint?: string | null;
}

/** Mirror of PersonalWorkspaceChangeRequest. */
export interface PersonalWorkspaceChangeRequest {
  changeId: string;
  kind: string;
  baseRevision: number | null;
  deleted: boolean;
  name: string | null;
  content: string | null;
  deviceId: string | null;
  expectedInstallationId: string;
  /** The operator the client believes is signed in; the host refuses the change for any other. */
  expectedOperatorFingerprint?: string | null;
}

export type PersonalWorkspaceChangeOutcome = "applied" | "already-applied" | "conflict" | "wrong-installation" | "wrong-operator";

/** Mirror of PersonalWorkspaceChangeResultDto. */
export interface PersonalWorkspaceChangeResult {
  outcome: PersonalWorkspaceChangeOutcome;
  changeId: string;
  item?: PersonalWorkspaceItem | null;
  watermark: number;
}
