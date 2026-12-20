import { useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { ArrowDown, ArrowUp, Star } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Drawer, DrawerBody } from "@/components/ui/drawer";
import { Select } from "@/components/ui/select";
import { move, normalizeArrangement, ordered, type InspectorLayout } from "@/lib/workstation-personalization";
import type { WorkspaceKey } from "@/types";
import type { AppShellOperatingScopeInput } from "@/app-shell.operating-scope";
import { buildWorkspaceNavViewModel } from "./workspace-nav.view-model";
import { recordKey, usePersonalDesk, type RecordShortcut } from "./personal-workstation";

function Moves({ name, index, count, shift }: { name: string; index: number; count: number; shift: (by: number) => void }) {
  return <div className="flex gap-1">
    <Button size="sm" variant="ghost" aria-label={`Move ${name} up`} disabled={index === 0} onClick={() => shift(-1)}><ArrowUp className="size-4" /></Button>
    <Button size="sm" variant="ghost" aria-label={`Move ${name} down`} disabled={index === count - 1} onClick={() => shift(1)}><ArrowDown className="size-4" /></Button>
  </div>;
}

function Records({ items }: { items: RecordShortcut[] }) {
  const desk = usePersonalDesk()!;
  return <ul className="divide-y divide-border">
    {items.map(item => {
      const active = desk.starred.some(link => recordKey(link) === recordKey(item));
      return <li key={recordKey(item)} className="flex items-center justify-between gap-2 py-1">
        <Link className="min-w-0 break-all underline-offset-2 hover:underline" to={item.workspaceHref} onClick={() => {
          desk.visit(item);
          desk.setPanel(null);
        }}>{item.label}<span className="block text-xs text-muted-foreground">{item.kind} · {item.id}</span></Link>
        <Button size="sm" variant="ghost" aria-pressed={active} aria-label={`Favorite record ${item.label}`} onClick={() => desk.toggleRecord(item)}>
          <Star className="size-4" fill={active ? "currentColor" : "none"} />
        </Button>
      </li>;
    })}
  </ul>;
}

export function PersonalDrawer({ scope }: { scope: AppShellOperatingScopeInput }) {
  const desk = usePersonalDesk()!;
  const { pathname, search } = useLocation();
  const [chosen, choose] = useState<WorkspaceKey | null>(null);
  if (!desk.panel) return null;
  const nav = buildWorkspaceNavViewModel(pathname, undefined, search, scope);
  const { arrangement, favorites, starred, recent, arrange } = desk;
  const items = ordered(nav.items, arrangement.order, item => item.key);
  const workspace = nav.items.find(item => item.key === (chosen ?? nav.activeWorkspaceKey)) ?? items[0]!;
  const key = workspace.key;
  const pages = ordered(workspace.railSubItems, arrangement.pages[key], page => page.destination);
  const catalog = nav.items.flatMap(item => item.subItems.map(page => ({ ...page, title: item.label + " / " + page.label })));
  const selected = catalog.find(page => page.active);
  const pinned = ordered(catalog.filter(page => favorites.includes(page.destination)), favorites, page => page.destination);
  const close = () => desk.setPanel(null);
  const options = nav.items.map(item => <option key={item.key} value={item.key}>{item.label}</option>);
  const favorite = (page: typeof catalog[number], prefix = "Favorite") => {
    const active = favorites.includes(page.destination);
    return <Button size="sm" variant="ghost" aria-pressed={active} aria-label={`${prefix} ${page.title}`} onClick={() => desk.togglePage(page.destination)}>
      <Star className="size-4" fill={active ? "currentColor" : "none"} />
    </Button>;
  };
  return <Drawer open title="My workstation" onClose={close} className="max-w-[32rem]">
    <DrawerBody className="space-y-4 text-sm">
      <div role="group" aria-label="Personalization" className="flex flex-wrap gap-2">
        <Button size="sm" variant={desk.panel === "favorites" ? "default" : "outline"} aria-pressed={desk.panel === "favorites"} onClick={() => desk.setPanel("favorites")}>Favorites &amp; recent</Button>
        <Button size="sm" variant={desk.panel === "arrange" ? "default" : "outline"} aria-pressed={desk.panel === "arrange"} onClick={() => desk.setPanel("arrange")}>Arrange workspace</Button>
      </div>
      {desk.temporary && <p role="status">Preferences are available for this visit only.</p>}
      {desk.panel === "favorites" ? <>
        {selected && <div className="flex items-center justify-between gap-2 rounded-md border border-border p-2">
          <div><div className="text-xs text-muted-foreground">Current destination</div>{selected.title}</div>{favorite(selected)}
        </div>}
        <section className="space-y-2">
          <h3 className="font-semibold">Favorite destinations</h3>
          <p className="text-xs text-muted-foreground">Pages open with your current operating scope. Star a destination to pin it in navigation.</p>
          <ul className="divide-y divide-border">{pinned.map((page, index) =>
            <li key={page.destination} className="flex items-center gap-1 py-1">
              <Link className="flex-1 hover:underline" to={page.route} onClick={close}>{page.title}</Link>
              <Moves name={page.title} index={index} count={pinned.length} shift={by => desk.update({ favorites: move(favorites, index, by) })} />
              {favorite(page, "Unpin")}
            </li>)}</ul>
          <details><summary className="cursor-pointer font-medium">All destinations</summary>
            {nav.items.map(item => <details key={item.key} className="pl-3 pt-2">
              <summary className="cursor-pointer">{item.label}</summary>
              {catalog.filter(page => item.subItems.some(sub => sub.destination === page.destination)).map(page =>
                <div className="flex items-center justify-between pl-3" key={page.destination}>{page.label}{favorite(page, "Toggle favorite")}</div>)}
            </details>)}
          </details>
        </section>
        <section className="space-y-2 border-t border-border pt-3">
          <h3 className="font-semibold">Favorite records</h3>
          <p className="text-xs text-muted-foreground">Record shortcuts last for this visit only. Open a record inspector to add one.</p>
          <Records items={starred} />
          <div className="flex items-center justify-between">
            <h3 className="font-semibold">Recently visited records</h3>
            {recent.length > 0 && <Button size="sm" variant="outline" onClick={desk.clearRecent}>Clear recent</Button>}
          </div>
          {recent.length ? <Records items={recent} /> : <p className="text-muted-foreground">No records inspected yet.</p>}
        </section>
      </> : <>
        <label className="grid gap-1 font-medium">Starting workspace
          <Select value={desk.preferences.start ?? ""} onChange={event => desk.update({ start: event.target.value as WorkspaceKey || null })}>
            <option value="">Today</option>{options}
          </Select>
        </label>
        <p className="text-xs text-muted-foreground">Applies on the next launch. Today and direct links stay available.</p>
        <div className="flex items-center justify-between">
          <h3 className="font-semibold">Workspace order</h3>
          <Button size="sm" variant="outline" aria-pressed={arrangement.compact} onClick={() => arrange({ compact: !arrangement.compact })}>Compact rail</Button>
        </div>
        <ol className="divide-y divide-border">{items.map((item, index) =>
          <li key={item.key} className="flex items-center justify-between">
            {item.label}<Moves name={item.label} index={index} count={items.length} shift={by => arrange({ order: move(arrangement.order, index, by) })} />
          </li>)}</ol>
        <label className="grid gap-1 font-medium">Arrange pages in
          <Select value={key} onChange={event => choose(event.target.value as WorkspaceKey)}>{options}</Select>
        </label>
        <ol className="divide-y divide-border">{pages.map((page, index) =>
          <li key={page.destination} className="flex items-center justify-between">
            {page.label}<Moves name={page.label} index={index} count={pages.length} shift={by => arrange({
              pages: { ...arrangement.pages, [key]: move(pages.map(p => p.destination), index, by) }
            })} />
          </li>)}</ol>
        <label className="grid gap-1 font-medium">Desktop inspector in {workspace.label}
          <Select value={arrangement.inspectors[key] ?? "standard"} onChange={event => arrange({
            inspectors: { ...arrangement.inspectors, [key]: event.target.value as InspectorLayout }
          })}>
            <option value="standard">Standard</option><option value="wide">Wide</option><option value="below">Below the work list</option>
          </Select>
        </label>
        <p className="text-xs text-muted-foreground">Applies to shared workbenches with an inspector. Save a named arrangement under Views → Saved layouts.</p>
        <Button size="sm" variant="outline" onClick={() => desk.arrange(normalizeArrangement())}>Reset arrangement</Button>
      </>}
    </DrawerBody>
  </Drawer>;
}
