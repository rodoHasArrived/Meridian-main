# Strategy Drafts and Host Outages

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

The Strategy Builder keeps your unsaved changes as **drafts**. A draft survives a reload, a closed
tab and a host outage, and follows you to your other devices. This page covers the browser
workstation; the desktop app does not keep these drafts yet.

## What a draft is

A draft is your own unsaved copy of a definition, with the saved revision you started from. It is
not a saved definition: other operators do not see it, and no backtest, scan or approval reads it.
Nothing turns a draft into a saved definition except you choosing **Save** or **Save as**.

Drafts are kept separately for each signed-in operator and company. They are stored unencrypted in
the browser profile, like other browser site data. Anyone who can use your operating-system account
can read them, so do not put confidential notes in a definition on a shared computer.

## While you work

- Changes are stored on this browser a moment after you make them. The line under **Save** says so,
  with the time.
- After five quiet seconds they are also sent to the host, so your other devices can open them. If
  the host refuses a draft (too large, or too many are kept there), the page says so and the draft
  stays on this browser.
- Saving the definition finishes the draft and removes it from every device.
- Choosing to discard changes also removes the draft.

If the line says your changes are **not being kept**, either all 20 draft slots are in use or the
browser refused to store more. Save the definition, or use **Download JSON**, before you leave.

Two things are not part of a draft: backtest settings (dates, cash, costs, data basis), and text in
the JSON view that you have not applied yet.

## When the host cannot be reached

The workspace is replaced by **The Meridian host cannot be reached**, with the time the host last
answered. This appears when the browser next checks who is signed in, which it does each time you
return to the tab. Figures, approvals and trading stay hidden, because without the host nobody can
confirm who is signed in or whether a figure is current. The browser asks again every 10 seconds
and reopens the workspace by itself.

**Work on strategy drafts offline** opens an editor for your drafts only. You can edit the form or
the JSON, import and download files. Checking, saving and backtesting need the host.

If you had just submitted an order or an approval when the host stopped answering, its outcome
is unknown. Check its status after the workspace returns, before sending it again. Meridian never
resends one for you.

Limits:

- The page itself comes from the host. You cannot open or reload Meridian while the host is down;
  keep the tab open. Your drafts are still there when you open it again.
- The offline editor needs the builder's code to be loaded already. It is if you have opened the
  Strategy Builder in this tab, or already had drafts when you opened Meridian.

## When the host returns

The Strategy Builder reopens the draft you were working on and compares it with the saved
definition:

| Message | What to do |
| --- | --- |
| which has not changed since | Save as usual. |
| was saved again after these edits started | **Save** is refused, not applied over the newer revision. Reload the latest revision, or keep yours with **Save as**. |
| no longer exists on the host | Keep your edits with **Save as**. |
| The host has not confirmed whether it changed since | The list of saved definitions has not loaded. Saving still checks the revision. |

If your own earlier save reached the host but its answer was lost, saving again reports that the
definition *already holds this version*. Nothing is written twice.

## The same draft on two devices

If both devices changed a draft, both versions are kept. The first one the host accepted keeps the
name, and the other becomes a **(conflict copy)**. Compare them, then discard the one you do not
need. Two tabs in one browser behave the same way: the second tab's changes go into a draft of
their own.

## A different host

Drafts sync with the first host they were sent to. If another installation answers at the same
address, such as a restored copy or a research environment, or the host's declared environment
changes, no drafts are sent. Choose **Sync my drafts with this host** to start using it. That copies
your drafts to it and deletes nothing on the earlier host.

## Related

- [Backtests on a Frozen Dataset](research-working-sets.md)
- [ADR-037: Local-First Personal Workspace and Installation Identity](../adr/037-local-first-personal-workspace-authority.md)
