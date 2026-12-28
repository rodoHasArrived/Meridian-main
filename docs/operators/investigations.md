# Investigations

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

An **investigation** keeps a question you are working on, the pages you used to answer it, figures you
want to check again, and your own notes. Use it when an answer needs several pages, such as a provider difference that reaches
quotes, positions and a reconciliation break, and you want to stop and come back later.

You start and edit investigations in the browser workstation. When the host keeps investigations,
they are saved there for you only, so the desktop workstation (**Settings → Investigations**) and the
read-only assistant tools can read them. On a host that does not, they stay in that browser,
separately for each sign-in name and company, so the next person to sign in there does not see yours.
Browser-kept investigations are not encrypted: anyone who can open that browser profile's stored data
can read them. If you are not signed in, nothing is saved and an investigation lasts only until the
page reloads or someone signs in. On a host that lets a local operator work without signing in, such
as the seeded demo, investigations stay in that browser. Signing in there starts your own separate
list. Either way they are not a record, an approval or shared state, and
they cannot change anything.

## Start and return

1. Press **Ctrl+K** and choose **Open investigations**.
2. Type the question, for example "Why does the AAPL mark differ between providers on 30 Nov?",
   and choose **Start**. The page you are on becomes the first page.
3. On each page that helps, press **Ctrl+K** and choose **Add *page* to investigation**, or open
   the investigation and choose **Add *page***. A page is kept with its scope and filters.
4. To return, open the investigation and choose a page. It reopens with the same scope and filters,
   including when no scope was selected. As with a shared link, your own saved scope is not changed.

Choosing an investigation in the list makes it active; choosing it again clears the active one.
Notes are saved as you type, so closing the dialog in any way keeps them. On the host they are saved
shortly after you stop typing and again when the dialog closes, one save at a time. If the
investigation changed elsewhere, Meridian reads it again and saves your notes over the earlier ones;
pages added elsewhere are kept. If the host still cannot save them, the dialog says so, keeps your text
until the page reloads, and sends it again when you edit it or reopen the dialog. In a browser that cannot
store a change, because its site data is full or blocked, Meridian says **Not saved**: the change is
lost when the page reloads.

In a browser that keeps investigations itself, tabs signed in as the same person show the same
investigations, and a change in one tab appears in the others. The active investigation is shared
too. If two tabs edit the same notes at once, the last change is kept.

## What a reopened page shows, and what changed

A page reopens at its route. It shows the record **as it is now**, which may differ from when you
added it. To look at a record as it stood on an earlier date, use the page's own as-of control, or a
[panel workspace](panel-workspaces.md) with **As of** set.

On a host that keeps investigations, opening an investigation checks each page's record against the
version and state it had when you added the page:

| Shown | Meaning |
| --- | --- |
| **Unchanged** | Same version and state. This does not re-verify the figures behind it. |
| **Changed since added** | The version or state moved, for example a case went from Open to Resolved. |
| **No longer available** | Not found, or no longer visible to you. Nothing else about it is shown. |
| **Not tracked** | The page shows no record the host checks, or none could be read when you added it. |
| **Could not check** | The record's source could not be read now. Nothing is known. |

Three kinds of page are checked: instruments (`/records/instrument/…`), reconciliation cases
(`/accounting/reconciliation?…reconciliationBreak=…`) and report runs (`/reporting/runs/detail?runId=…`).
Each is read with the same permission and scope rules as its own page.

The line above the pages says how many need a second look. Pages that are **Not tracked** or
**Could not check** are counted there as not checked. Only when every page was checked does it say
that no page's record has changed.

## Keep a figure

On a host that keeps investigations, open an amount's passport (the search icon beside it) and choose
**Add to investigation**. This works for trial-balance rows, posted ledger lines and retained report
amounts, including amounts a report states for net asset value. The host reads the amount itself and
keeps the value, currency, as-of time, scope and source address. Brokerage position amounts and figures
without a passport cannot be kept; add the page instead.

Each time you open the investigation, the host reads the source again with your permissions:

| Shown | Meaning |
| --- | --- |
| **Changed** | "Was" and "now" show both amounts, compared exactly. |
| **Unchanged** | The same amount in the same currency and scope. |
| **No longer available** | Not found, or no longer visible to you. |
| **Not checkable** | Read, but the two cannot be compared: another currency, scope or accounting basis, a restated report in which the figure could not be found, or retained evidence that no longer verifies. |
| **Could not check** | The source could not be read now. Nothing is known. |

A trial-balance row is read over every journal posted so far. A report amount follows released
restatements you can read; the check does not mention a restatement you cannot read. A posted line
never changes; the check says when a later journal refers to it.
The desktop does not show kept figures.

## Moving investigations to the host

If you started investigations in a browser before the host kept them, the dialog says how many are
still only in this browser and offers **Move to host**. Each moves with its question, pages and notes;
if one cannot be moved completely, it stays in the browser and the dialog says why. The host may then
already hold part of it. Choose **Move to host** again to finish: Meridian adds what is missing to that
copy and does not make a second one. Notes you wrote on the host copy meanwhile are kept, with the
browser's notes added after them.

## Desktop and assistant tools

- **Desktop:** **Settings → Investigations** lists your investigations, each page with its change
  status, and your notes. **Open selected page in browser** opens the page in the browser
  workstation on the same host. The desktop does not edit investigations.
- **Assistant tools (MCP):** `list_investigations` and `get_investigation_changes` read the same data
  through your session. They change nothing.

## Limits

| Limit | Value | When reached |
| --- | --- | --- |
| Investigations | 12 | **Start** is unavailable; close one first. None is removed for you. |
| Pages in one investigation | 25 | Adding says the investigation is full; remove a page first. |
| Figures in one investigation | 10 | Adding says the investigation is full; remove a figure first. |
| Question | 200 characters | Longer text is cut. |
| Notes | 4,000 characters | Longer text is cut. |

**Close investigation** asks for confirmation and removes only the investigation. No record changes.
On a host that does not keep investigations, clearing this browser's site data removes them, and
another browser or the desktop does not see them.

## Panel workspaces or investigations

| Use | When |
| --- | --- |
| [Panel workspaces](panel-workspaces.md) | Linked read-only panels on one page, for one instrument, portfolio or account, optionally as of a date |
| Investigations | One question that spans several pages and modules, with your notes |
