# Contract Migration Notes

**Status:** canonical
**Owner:** core-team
**Reviewed:** 2026-12-25

One file per change that could break a client of a shared contract. The
[Contract Compatibility Matrix](../contract-compatibility-matrix.md) says which changes need a note
and keeps the notes written before this directory existed.

Add `<date>-<short-name>.md`, for example `2026-12-25-retire-old-route.md`:

```markdown
# Retire the old route

**Status:** canonical
**Owner:** core-team
**Reviewed:** 2026-12-25

- 2026-12-25: Removed `UiApiRoutes.OldRoute`. Clients call `UiApiRoutes.NewRoute` instead; the
  request and response are unchanged.
```

The list item with the date is what `scripts/check_contract_compatibility_gate.py` looks for. Never
edit a note after it merges; add a new one that corrects it.

Notes used to be appended to one list in the matrix. Every new note landed on the same line, so any
two open pull requests with a note conflicted.
