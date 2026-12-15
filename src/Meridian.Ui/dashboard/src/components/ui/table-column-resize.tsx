import { useRef, useState } from "react";

const MIN = 64;
const MAX = 720;
const clamp = (value: number) => Math.max(MIN, Math.min(MAX, Math.round(value)));

export interface ColumnSizing {
  width?: number;
  tabbable?: boolean;
  onResize: (width: number | undefined) => void;
}

/** The browser can grow past the requested width to keep the full financial value readable. */
export function TableColumnResize({ label, width, tabbable, onResize }: ColumnSizing & { label: string }) {
  const drag = useRef<{ pointer: number; x: number; start: number } | null>(null);
  const [preview, setPreview] = useState<{ size: number; delta: number }>();
  const value = preview?.size ?? width;
  function cancel() {
    drag.current = null;
    setPreview(undefined);
  }
  return (
    <span
      className="table-column-resize"
      role="separator"
      tabIndex={tabbable ? 0 : -1}
      aria-label={`Resize ${label}`}
      aria-orientation="vertical"
      aria-valuemin={0}
      aria-valuemax={MAX}
      aria-valuenow={value ?? 0}
      aria-valuetext={value == null ? "Automatic" : `${value} pixels minimum`}
      title="Drag or use the arrow keys to resize. Double-click or press Home to fit content."
      style={preview == null ? undefined : { transform: `translateX(${preview.delta}px)` }}
      onPointerDown={event => {
        if (event.button !== 0 || drag.current) return;
        const handle = event.currentTarget;
        handle.focus({ preventScroll: true });
        handle.setPointerCapture(event.pointerId);
        drag.current = { pointer: event.pointerId, x: event.clientX, start: handle.parentElement!.getBoundingClientRect().width };
      }}
      onPointerMove={event => {
        const origin = drag.current;
        if (origin?.pointer !== event.pointerId) return;
        const size = clamp(origin.start + event.clientX - origin.x);
        setPreview({ size, delta: size - origin.start });
      }}
      onPointerUp={event => {
        const origin = drag.current;
        if (origin?.pointer !== event.pointerId) return;
        cancel();
        if (event.clientX !== origin.x) onResize(clamp(origin.start + event.clientX - origin.x));
      }}
      onPointerCancel={cancel}
      onLostPointerCapture={cancel}
      onDoubleClick={() => onResize(undefined)}
      onKeyDown={event => {
        if (event.key === "Escape" && drag.current) {
          event.preventDefault();
          event.stopPropagation();
          cancel();
          return;
        }
        if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
        event.preventDefault();
        event.stopPropagation();
        const start = width ?? event.currentTarget.parentElement!.getBoundingClientRect().width;
        const step = event.shiftKey ? 32 : 8;
        onResize(event.key === "Home" ? undefined : event.key === "End" ? MAX
          : clamp(start + (event.key === "ArrowLeft" ? -step : step)));
      }}
    />
  );
}
