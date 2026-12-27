/**
 * Strategy → Workspaces: saved arrangements of linked, read-only panels. Panels, templates and
 * context rules come from the registry shared with the desktop workstation.
 */
import { PanelWorkspaceView } from "@/features/panel-workspaces/panel-workspace-view";

export function PanelWorkspaceScreen() {
  return <PanelWorkspaceView />;
}
