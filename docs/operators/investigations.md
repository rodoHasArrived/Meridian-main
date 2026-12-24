# Investigations

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

An **investigation** keeps a question you are working on, the pages you used to answer it, and your
own notes. Use it when an answer needs several pages, such as a provider difference that reaches
quotes, positions and a reconciliation break, and you want to stop and come back later.

Investigations are in the browser workstation. They are kept in this browser, separately for each
sign-in name and company, so the next person to sign in here does not see yours. They are not
encrypted: anyone who can open this browser profile's stored data can read them. If you are not
signed in, nothing is saved and an investigation lasts only until the page reloads or someone signs
in. They are not a record, an approval or shared state, and they cannot change anything.

## Start and return

1. Press **Ctrl+K** and choose **Open investigations**.
2. Type the question, for example "Why does the AAPL mark differ between providers on 30 Nov?",
   and choose **Start**. The page you are on becomes the first page.
3. On each page that helps, press **Ctrl+K** and choose **Add *page* to investigation**, or open
   the investigation and choose **Add *page***. A page is kept with its scope and filters.
4. To return, open the investigation and choose a page. It reopens with the same scope and filters,
   including when no scope was selected. As with a shared link, your own saved scope is not changed.

Choosing an investigation in the list makes it active; choosing it again clears the active one.
Notes are saved as you type, so closing the dialog in any way keeps them. If the browser cannot store
a change, because its site data is full or blocked, Meridian says **Not saved**: the change is lost
when the page reloads.

Tabs signed in as the same person show the same investigations, and a change in one tab appears in
the others. The active investigation is shared too. If two tabs edit the same notes at once, the
last change is kept.

## What a reopened page shows

A page reopens at its route. It shows the record **as it is now**, which may differ from when you
added it: a break may since be resolved, or a value revised. To look at a record as it stood on an
earlier date, use the page's own as-of control, or a [panel workspace](panel-workspaces.md) with
**As of** set.

## Limits

| Limit | Value | When reached |
| --- | --- | --- |
| Investigations | 12 | **Start** is unavailable; close one first. None is removed for you. |
| Pages in one investigation | 25 | Adding says the investigation is full; remove a page first. |
| Question | 200 characters | Longer text is cut. |
| Notes | 4,000 characters | Longer text is cut. |

**Close investigation** asks for confirmation and removes only the investigation. No record changes.
Clearing this browser's site data, or using another browser or the desktop workstation, shows no
investigations, because they are not stored on the host.

## Panel workspaces or investigations

| Use | When |
| --- | --- |
| [Panel workspaces](panel-workspaces.md) | Linked read-only panels on one page, for one instrument, portfolio or account, optionally as of a date |
| Investigations | One question that spans several pages and modules, with your notes |
