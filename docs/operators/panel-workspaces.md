# Panel Workspaces

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

A **workspace** is a set of panels you arrange, link and save. Open **Strategy → Panel workspaces** in the
browser or the desktop workstation. Panels only read. They cannot place orders, approve or post.

## Research an instrument

1. Under **Start from a template**, start **Instrument research**.
2. In **Instrument finder**, type at least two characters of a name, ticker, CUSIP or ISIN.
3. Choose a result. Price history, contractual terms, issuer, financial events and source evidence
   update together.
4. To see the record as it stood on an earlier day, choose **Set context**, then **As of**, and pick the day.
5. Choose **Save**. The workspace reopens with the same panels, instrument and date.

The other templates cover strategy formulation, portfolio analysis, trading supervision and accounting
investigation. **Empty workspace** starts with no panels.

## Where a panel's context comes from

Each panel shows the context it uses and where it came from.

| Label | Meaning |
| --- | --- |
| A group name, such as **Group A** | Shared by the panels linked to that group |
| **Workspace** | Set for the whole workspace |
| **This panel only** | Set on this panel; group choices do not change it |
| **Not applied** | Set around the panel, but this panel cannot use it. For an account, portfolio or date, the figures are *not* limited by it |
| **Needed** or **Unresolved** | The panel waits until you choose a value |

A choice in one panel reaches only its own group. It does not change the account selected in the
workstation. **Make independent** in a panel's options unlinks it and keeps what it shows now.

## Arrange panels

| To | Mouse | Keyboard |
| --- | --- | --- |
| Move to the next or previous panel | Click it | F6, Shift+F6 |
| Maximize or restore | Maximize button | Alt+Shift+M; Esc restores |
| Move or split | Drag the panel's title or tab | The panel's options menu |
| Resize | Drag the divider | Browser: arrow keys on the divider. Desktop: **Make larger** or **Make smaller** in the panel's options |
| Add a panel | **Add panel** | Command palette: "Add … panel" |

**Reset layout to template** restores the starting arrangement and keeps your context. You can undo it.

On the desktop you can also drag a panel out of the page into its own window. The window is saved with
the workspace and reopens at the same place and size. If that screen is no longer connected, it opens
on one that is. To put the panel back, drag it onto the page or choose **Dock in the main window** in
its options. A maximized window reopens maximized, and still returns to its earlier size.

The browser shows such a panel as a tab in the page and keeps the window for the desktop.

## Save, reopen and share between devices

- Changes you have not saved are kept as a draft on the same device.
- Saved workspaces sync to your Meridian host and appear on your other devices. Offline, they stay on
  the device and are sent later.
- If a workspace changed in two places, both versions are kept. One is named "conflict copy".
- If the host or the signed-in user changes, nothing is sent until you confirm it in the sync message.

## When Meridian asks before opening

| Message | What to do |
| --- | --- |
| It was saved with a different account | Open it with the saved account, or open it and choose an account. Neither changes the workstation's account |
| Part of the saved workspace changed while it was being read | Read the list. The saved copy stays as it is until you save |
| It was saved by a newer version | Update Meridian. The workspace is not changed |
| The saved record no longer exists or is no longer available to you | Choose another record. Meridian does not pick one for you |

## Limits

- 40 saved workspaces, 24 panels in one workspace and 6 groups.
- Price history needs bars stored in Meridian and a ticker recorded for the last day shown.
- An as-of date uses the end of that day, UTC. Terms and issuer details need a host that keeps term
  history. Without it the panel says so and shows nothing for that date.

The design and its limits are recorded in [ADR-038](../adr/038-composable-panel-workspaces.md).
