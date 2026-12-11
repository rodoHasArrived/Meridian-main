# Third-party notices — Meridian.Connectivity.Fix

This product includes software developed by quickfixengine.org (http://www.quickfixengine.org/).

## QuickFIX/n

| Item | Value |
| --- | --- |
| Upstream repository | https://github.com/connamara/quickfixn |
| Packages | `QuickFIXn.Core` 1.14.1, `QuickFIXn.FIX44` 1.14.1 (nuget.org) |
| Upstream tag / commit | `v1.14.1` → `44c111acdb253335fd3c035589795468ff60c400` (from the package's nuspec `<repository commit>`) |
| Published | 2026-06-05 (QuickFIXn.Core 1.14.1 on nuget.org) |
| Package SHA-512 (first 32 hex) | Core `7b0579da4af7cf23fca6e32d2f77c8a5…`, FIX44 `5916f66cd204d4b63a6089d396d9ef1e…` (computed on download 2026-12-08) |
| License | QuickFIX Software License, Version 1.0 (BSD-style with an acknowledgment clause), shipped as `LICENSE` in both packages |
| Copyright | Copyright (c) 2001-2010 quickfixengine.org; Copyright © 2011-2026 QuickFIXn.org |
| Transitive dependencies | `Microsoft.Extensions.Logging.Abstractions` ≥ 8.0.3 (MIT), already centrally pinned at 10.0.15 |
| Integration mechanism | Dependency integration: unmodified binary packages. No upstream source is copied into this repository. |
| Data file | `DataDictionary/FIX44.xml` from the `QuickFIXn.FIX44` package, copied unmodified to the build output |
| Modification status | None |

### Upstream components used

- Session layer: `QuickFix.Transport.SocketInitiator`, `QuickFix.Session` (logon, heartbeats, test
  requests, sequence-number management, gap detection and `ResendRequest`, `PossDupFlag` handling,
  session-level reject), `QuickFix.SessionSettings`/`SettingsDictionary`.
- Persistence: `QuickFix.Store.FileStoreFactory` (sequence numbers and sent messages).
- Parsing and validation: `QuickFix.Message`, `QuickFix.DataDictionary.DataDictionary` with
  `FIX44.xml`, typed `QuickFix.FIX44.*` messages and `QuickFix.Fields` tag constants.
- Application seam: `QuickFix.IApplication` and `QuickFix.DoNotSend` (used to refuse every outbound
  application message).

### License obligations and how they are met

1. *Source redistributions retain the copyright notice*: no QuickFIX/n source is redistributed.
2. *Binary redistributions reproduce the notice*: the packages' `LICENSE` file is restored with
   the package; this notice reproduces the copyright lines and the license name. A release bundle
   that ships `QuickFix.dll` must include this file or the upstream `LICENSE`.
3. *End-user acknowledgment*: the sentence at the top of this file, repeated in
   `docs/reference/third-party-components.md` if that page is present.
4. *No endorsement / naming*: Meridian does not use "QuickFIX" in a product name. The status API
   reports the engine name factually as `QuickFIX/n`.

The license is not OSI-listed by name but is a permissive BSD/Apache-1.1-style license with no
copyleft or patent terms. Independent review of the attribution placement is still required
before any binary distribution.

### Upgrade procedure

1. Choose a release at least two weeks old; read its release notes for session-layer changes
   (sequence handling, `ResetOn*` defaults, logon behaviour).
2. Update both `PackageVersion` entries in `Directory.Packages.props` together, record the new tag,
   commit (from the nuspec) and SHA-512 here.
3. Run `dotnet test tests/Meridian.Connectivity.Fix.Tests`. The loopback suite exercises logon,
   delivery, the outbound refusal and resend-based gap recovery against the upgraded engine;
   `FixDropCopyLoopbackTests.ExecutionReports_FlowIntoActivitySnapshot` pins the engine version
   string and must be updated deliberately.
4. Diff the new `FIX44.xml` against the old one; required-field changes alter which messages the
   session rejects before Meridian sees them.
