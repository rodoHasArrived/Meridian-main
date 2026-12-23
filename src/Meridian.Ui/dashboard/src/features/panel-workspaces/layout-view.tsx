// Draws the saved arrangement: nested splits with keyboard-operable separators, and tab groups that
// panels can be dragged or moved between.
//
// The same tree is drawn by AvalonDock on the desktop, so nothing here is stored outside it.
import { useId, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { PanelLeftClose, PanelLeftOpen } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Tabs } from "@/components/ui/tabs";
import { cn } from "@/lib/utils";
import { MIN_PANE_SHARE } from "./document";
import type { LayoutNode, SplitNode, TabsNode } from "./model";
import type { Edge } from "./operations";

export type DropZone = Edge | "centre";

export interface LayoutViewProps {
  layout: LayoutNode;
  titleOf(panelId: string): string;
  renderPanel(panelId: string): ReactNode;
  /** The panel being dragged, if any. */
  dragging: string | null;
  onActivate(panelId: string): void;
  onResize(path: number[], sizes: number[]): void;
  onCollapse(tabsId: string, collapsed: boolean): void;
  onDrop(tabsId: string, zone: DropZone): void;
}

export function LayoutView(props: LayoutViewProps) {
  return <NodeView {...props} node={props.layout} path={[]} parent={null} />;
}

type NodeProps = LayoutViewProps & { node: LayoutNode; path: number[]; parent: SplitNode["orientation"] | null };

function NodeView(props: NodeProps) {
  return props.node.type === "tabs" ? <TabsView {...props} node={props.node} /> : <SplitView {...props} node={props.node} />;
}

const KEY_STEP = 0.02;

function SplitView({ node, path, ...rest }: NodeProps & { node: SplitNode }) {
  const containerRef = useRef<HTMLDivElement>(null);
  const [preview, setPreview] = useState<number[] | null>(null);
  const drag = useRef<{ index: number; start: number; sizes: number[]; next: number[] } | null>(null);
  const horizontal = node.orientation === "row";
  const sizes = preview ?? node.sizes;

  const shifted = (from: number[], index: number, delta: number): number[] => {
    const pair = from[index] + from[index + 1];
    const first = Math.min(Math.max(from[index] + delta, MIN_PANE_SHARE), pair - MIN_PANE_SHARE);
    return from.map((size, position) => (position === index ? first : position === index + 1 ? pair - first : size));
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>, index: number) => {
    const back = horizontal ? "ArrowLeft" : "ArrowUp";
    const forward = horizontal ? "ArrowRight" : "ArrowDown";
    const delta = event.key === back ? -KEY_STEP : event.key === forward ? KEY_STEP : event.key === "Home" ? -1 : event.key === "End" ? 1 : null;
    if (delta === null) return;
    event.preventDefault();
    rest.onResize(path, shifted(node.sizes, index, event.shiftKey ? delta * 5 : delta));
  };

  const onPointerDown = (event: PointerEvent<HTMLDivElement>, index: number) => {
    if (event.button !== 0) return;
    event.preventDefault();
    event.currentTarget.focus();
    event.currentTarget.setPointerCapture(event.pointerId);
    drag.current = { index, start: horizontal ? event.clientX : event.clientY, sizes: node.sizes, next: node.sizes };
  };
  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    const current = drag.current;
    const box = containerRef.current?.getBoundingClientRect();
    const length = box ? (horizontal ? box.width : box.height) : 0;
    if (!current || length === 0) return;
    current.next = shifted(current.sizes, current.index, ((horizontal ? event.clientX : event.clientY) - current.start) / length);
    setPreview(current.next);
  };
  const finish = (commit: boolean) => {
    const current = drag.current;
    drag.current = null;
    setPreview(null);
    if (commit && current && current.next !== current.sizes) rest.onResize(path, current.next);
  };

  return (
    <div ref={containerRef} className={cn("flex h-full min-h-0 w-full min-w-0", horizontal ? "flex-row" : "flex-col")}>
      {node.children.map((child, index) => {
        const collapsed = child.type === "tabs" && child.collapsed === true;
        const next = node.children[index + 1];
        const fixed = collapsed || (next?.type === "tabs" && next.collapsed === true);
        return (
          <SplitChild key={childKey(child)}>
            <div className="min-h-0 min-w-0 overflow-hidden" style={collapsed ? { flex: "0 0 auto" } : { flex: `${sizes[index]} 1 0` }}>
              <NodeView {...rest} node={child} path={[...path, index]} parent={node.orientation} />
            </div>
            {next ? (
              <div
                role="separator"
                tabIndex={fixed ? -1 : 0}
                aria-orientation={horizontal ? "vertical" : "horizontal"}
                aria-label={`Resize ${describe(child, rest.titleOf)} and ${describe(next, rest.titleOf)}`}
                aria-valuemin={Math.round(MIN_PANE_SHARE * 100)}
                aria-valuemax={Math.round((sizes[index] + sizes[index + 1] - MIN_PANE_SHARE) * 100)}
                aria-valuenow={Math.round(sizes[index] * 100)}
                aria-disabled={fixed || undefined}
                className={cn(
                  "shrink-0 touch-none bg-border transition-colors hover:bg-[var(--interaction-selected)]",
                  "focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]",
                  horizontal ? "w-1.5 cursor-col-resize" : "h-1.5 cursor-row-resize",
                  fixed && "pointer-events-none"
                )}
                onKeyDown={(event) => onKeyDown(event, index)}
                onPointerDown={(event) => onPointerDown(event, index)}
                onPointerMove={onPointerMove}
                onPointerUp={() => finish(true)}
                onPointerCancel={() => finish(false)}
              />
            ) : null}
          </SplitChild>
        );
      })}
    </div>
  );
}

function SplitChild({ children }: { children: ReactNode }) {
  return <>{children}</>;
}

function TabsView({ node, parent, titleOf, renderPanel, dragging, onActivate, onCollapse, onDrop }: NodeProps & { node: TabsNode }) {
  const contentId = useId();
  const [zone, setZone] = useState<DropZone | null>(null);
  const names = node.panelIds.map(titleOf).join(", ");
  const canCollapse = parent !== null;

  if (node.collapsed) {
    return (
      <div className={cn("flex h-full items-start gap-1 bg-secondary/40 p-1", parent === "row" ? "flex-col" : "flex-row items-center")}>
        <Button type="button" size="icon" variant="ghost" aria-expanded={false} aria-label={`Expand ${names}`} title={`Expand ${names}`} onClick={() => onCollapse(node.id, false)}>
          <PanelLeftOpen className="h-4 w-4" aria-hidden="true" />
        </Button>
        <span className={cn("truncate text-xs text-muted-foreground", parent === "row" && "[writing-mode:vertical-rl]")}>{names}</span>
      </div>
    );
  }

  const canSplit = dragging !== null && !(node.panelIds.length === 1 && node.panelIds[0] === dragging);
  return (
    <div className="relative flex h-full min-h-0 min-w-0 flex-col" data-tab-group={node.id}>
      <div className="flex shrink-0 items-center bg-secondary/40">
        <Tabs
          className="min-w-0 flex-1 overflow-x-auto [&_[role=tab]]:px-2.5 [&_[role=tab]]:py-1.5 [&_[role=tablist]]:flex-nowrap [&_[role=tablist]]:border-b-0"
          tabs={node.panelIds.map((id) => ({ id, label: titleOf(id), panelId: contentId }))}
          value={node.activePanelId}
          onValueChange={onActivate}
        />
        {canCollapse ? (
          <Button type="button" size="icon" variant="ghost" aria-expanded aria-label={`Collapse ${names}`} title={`Collapse ${names}`} onClick={() => onCollapse(node.id, true)}>
            <PanelLeftClose className="h-4 w-4" aria-hidden="true" />
          </Button>
        ) : null}
      </div>
      <div id={contentId} role="tabpanel" aria-label={titleOf(node.activePanelId)} className="min-h-0 flex-1">{renderPanel(node.activePanelId)}</div>
      {dragging !== null ? (
        <div
          className="absolute inset-0 z-10"
          data-drop-target={node.id}
          onDragOver={(event) => {
            event.preventDefault();
            const box = event.currentTarget.getBoundingClientRect();
            setZone(dropZoneAt((event.clientX - box.left) / box.width, (event.clientY - box.top) / box.height, canSplit));
          }}
          onDragLeave={() => setZone(null)}
          onDrop={(event) => {
            event.preventDefault();
            if (zone) onDrop(node.id, zone);
            setZone(null);
          }}
        >
          {zone ? <div aria-hidden="true" className={cn("pointer-events-none absolute border-2 border-[var(--interaction-selected)] bg-[var(--blue-a10)]", ZONE_CLASSES[zone])} /> : null}
        </div>
      ) : null}
    </div>
  );
}

const ZONE_CLASSES: Record<DropZone, string> = {
  left: "inset-y-0 left-0 w-1/2",
  right: "inset-y-0 right-0 w-1/2",
  top: "inset-x-0 top-0 h-1/2",
  bottom: "inset-x-0 bottom-0 h-1/2",
  centre: "inset-0"
};

/** Outer quarters split the group; the middle adds a tab. `x` and `y` run from 0 to 1. */
export function dropZoneAt(x: number, y: number, canSplit: boolean): DropZone {
  if (!canSplit) return "centre";
  const distances: [Edge, number][] = [["left", x], ["right", 1 - x], ["top", y], ["bottom", 1 - y]];
  const [edge, distance] = distances.sort((left, right) => left[1] - right[1])[0];
  return distance < 0.25 ? edge : "centre";
}

/** A node keeps its key while panels move elsewhere, so unrelated panels are not remounted. */
function childKey(node: LayoutNode): string {
  return node.type === "tabs" ? node.id : `split-${firstTabsId(node)}`;
}

function firstTabsId(node: LayoutNode): string {
  return node.type === "tabs" ? node.id : firstTabsId(node.children[0]);
}

function describe(node: LayoutNode, titleOf: (panelId: string) => string): string {
  return node.type === "tabs" ? titleOf(node.activePanelId) : describe(node.children[0], titleOf);
}
