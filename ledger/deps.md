# Dependency upgrades ledger (scheduled "deps" task)

## Batches

| Date | PR | Packages and versions | PR state |
|---|---|---|---|
| 2026-11-25 | [#3745](https://github.com/rodoHasArrived/Meridian-main/pull/3745) (`claude/deps-20261125`) | NuGet: FSharp.Core 11.0.101, Microsoft.CodeAnalysis.CSharp.Scripting 5.12.0, Microsoft.Extensions.TimeProvider.Testing 10.11.1, Microsoft.NET.Test.Sdk 18.12.0, coverlet.collector 10.1.1, ModelContextProtocol(+AspNetCore) 1.4.2, Npgsql 10.0.4, OTel Exporter.Console 1.15.3 / Instrumentation.AspNetCore 1.15.2 / Instrumentation.Http 1.15.1, Polly(+Extensions) 8.9.1, QuestPDF 2025.7.4, Skender.Stock.Indicators 2.7.3, Swashbuckle.AspNetCore 10.3.1, System.Security.Cryptography.ProtectedData 9.0.23, Testcontainers.PostgreSql 4.17.0, TngTech.ArchUnitNET(+xUnit) 0.13.5, Websocket.Client 5.5.1, ZstdSharp.Port 0.8.8. npm: @types/node 26.6.10, @types/react 19.3.2, lucide-react 1.80.0, react-router-dom 7.18.7, typescript-eslint ^8.74.0 | merged 2026-11-25 (Swashbuckle later reverted to 10.2.3 by merge 1350ab0f) |
| 2026-12-01 | [#3880](https://github.com/rodoHasArrived/Meridian-main/pull/3880) (`claude/amazing-fermi-66rstl`) | NuGet: Swashbuckle.AspNetCore 10.3.1 (re-apply), SSH.NET 2026.0.1, System.Threading.Channels 10.0.15, System.Net.Http.Json 10.0.15, System.Drawing.Common 8.0.34, System.Net.Http.WinHttpHandler 8.0.3, System.Formats.Asn1 8.0.2, System.Security.Cryptography.Pkcs 8.0.2, Microsoft.IdentityModel.* + System.IdentityModel.Tokens.Jwt 6.36.0. npm: lucide-react 1.85.0, cross-spawn 7.1.2 (lockfile, GHSA-ghv9-86vm-4v8m critical) | draft, open; build green, 27/28 CI test projects green (RepoEditToolsTests x9 fail identically on main in container), dashboard build/lint/test green |

## Deferred or failing

| Package | Version | Reason / error summary | Date | Status |
|---|---|---|---|---|
| Microsoft.Extensions.* / Microsoft.AspNetCore.{Mvc.Testing,TestHost,OpenApi} | 10.0.15 | Exact pins guarded by tests/scripts/test_central_package_versions.py; already latest 10.0.x | 2026-12-01 | held (pinned) |
| System.Text.Json, System.IO.Pipelines | 10.0.15 avail | Guarded exact pins at 10.0.7 | 2026-12-01 | held (pinned) |
| Snappier | 1.3.3 avail | Guarded exact pin at 1.3.1 | 2026-12-01 | held (pinned) |
| QuantConnect Lean | — | Guarded pin 2.5.17414 | 2026-11-25 | held (pinned) |
| Castle.Core / Moq | — | Moq removed (#3825); test keeps Castle.Core < 5.2 (castleproject/Core#684) | 2026-12-01 | held |
| OpenTelemetry core family | 1.21.0 | Six minors; Prometheus.AspNetCore 1.14.0-beta.1 must move to 1.21.0-beta.1 together; 1.21 drops net8/net9. OpenTelemetry.Api already 1.21.0 on main (#3815) while core is 1.15.3. Dependabot #3875-3877 open | 2026-12-01 | deferred (needs reviewed move) |
| Parquet.Net | 5.6.1 | Storage/durability path; wants Parquet round-trip evidence | 2026-12-01 | deferred (not failing) |
| ZstdSharp.Port | 0.9.1 | 0.x minor (zstd 1.6.0 port) | 2026-12-01 | deferred |
| WPF-only: Dirkster.AvalonDock 4.72.1/4.74.1, ScottPlot.WPF 5.0.56/5.1.59, MaterialDesignThemes/Colors 5.2.1/5.4.0, LiveChartsCore.SkiaSharpView.WPF 2.0.5/2.2.0 | — | Meridian.Wpf builds as net10.0 stub on Linux; cannot validate in this runner | 2026-12-01 | deferred (needs Windows lane) |
| global.json SDK | 10.0.100 | Only 10.0.100 installed in runner | 2026-12-01 | unchanged |

No package has failed build or tests so far.

## Major upgrades available

| Package | Current | Latest major | Breaking changes | Affected areas | Effort | Last checked |
|---|---|---|---|---|---|---|
| .NET 11 family (M.E.*, ASP.NET Core, TimeProvider.Testing, ProtectedData) | 10.0.x | 11.0.x | net11/SDK 11; Microsoft.OpenApi 3.x; IHost.RunAsync throws on BackgroundService failure; empty config strings override; restore no longer uses higher global-folder versions | whole solution (TFM) | High | 2026-12-01 |
| Npgsql | 10.0.4 | 11.0.0 | needs M.E. >=11; DI package merged; multiplexing + large-object APIs removed; pool metric labels | storage, ledger, Postgres | Medium (blocked on M.E. 11) | 2026-12-01 |
| Serilog.Extensions.Logging / Settings.Configuration | 10.x | 11.0.0 | dependency bump to M.E. 11 only | logging | Low (blocked) | 2026-12-01 |
| Swashbuckle.AspNetCore | 10.3.1 | 11.0.1 | net10/net11 only; Microsoft.OpenApi v3 (IOpenApiMediaType, Schema.Examples, OpenApiXml NodeType); Redoc 3 (ES-module index.html, options removed, telemetry on); anyOf multi-response on net11. Guide: docs/migrating-to-v11.md | HTTP host OpenAPI | Medium | 2026-12-01 (new) |
| xunit.v3 | 3.2.2 | 4.0.3 | new collection/class/method orderers; ParallelizeTestCollections etc. obsolete -> ParallelMode; MTP v1 removed; extensibility signatures; Xunit.Runners removed; report switches renamed | all test projects | Medium | 2026-12-01 (new) |
| xunit.runner.visualstudio | 3.1.5 | 4.0.1 | pairs with xUnit v3 4.x | test discovery | Low-Medium | 2026-12-01 |
| Microsoft.IdentityModel.* / System.IdentityModel.Tokens.Jwt | 6.36.0 | 8.23.0 | 7.x: STJ replaces Newtonsoft, ValidateTokenAsync, JwtPayload Exp/Iat obsolete, sub claim arrays rejected; 8.x: drops net461, KeyVaultExtensions removed; family must share version | transitive security overrides only (Microsoft.Data.SqlClient) | Low-Medium | 2026-12-01 (new) |
| Dirkster.AvalonDock | 4.72.0 | 5.1.0 | DTO serialization (IXmlSerializable removed; v4 layouts load); themes/serializers split packages; obsolete API removed; AddDockLayoutService builder | WPF docking/layout | Medium | 2026-12-01 (new) |
| System.ServiceModel.Primitives | 4.10.3 | 10.1.0 | WCF client 10.x line | transitive override only | Low | 2026-12-01 (new) |
| Parquet.Net | 5.5.0 | 6.1.0 | untyped DataColumn/column APIs removed; typed ReadOnlyMemory writers; async-dispose only (3rd-party, unconfirmed) | storage/archival | Medium-High | 2026-12-01 |
| Sharpino | 4.9.4 | 7.0.5 | async refreshable cache; optimistic-lock stored procs; fail-fast Evolve + correlation_id DB patch; 7.0.5 needs Npgsql 11 on net11 | F# event sourcing, PG schema | High | 2026-12-01 |
| NSubstitute | 5.3.0 | 6.2.0 | net8/netstandard2.0 only; obsolete APIs removed (Dependabot #3818 closed) | tests | Low-Medium | 2026-12-01 |
| FsUnit.xUnit | 7.1.1 | 8.0.0 | drops net6, MTP v2 | F# tests | Low | 2026-12-01 |
| npm typescript | 5.9.3 | 7.0.2 | 6.0 deprecations become errors; strict default; no programmatic API until 7.1 (typescript-eslint) | dashboard build/lint | Medium-High (via 6.0) | 2026-12-01 |
| Landed since last run (removed from list) | — | — | ModelContextProtocol 2.4.0 (#3817), System.Reactive 7.0.0 (#3823), QuestPDF 2026.9.2 (#3819), jsdom 31.0.1, @testing-library/jest-dom 8.0.0, System.CommandLine 3.0.0 (#3791) | — | — | 2026-12-01 |

## Notes
- Regenerate the dashboard lockfile with npm 11 (`npx -y npm@11.21.3 install`); runner npm 10 strips `libc` metadata.
- regen in the container needs `python3 -m pip install jsonschema` and root `npm ci --ignore-scripts` (@viz-js/viz); UML step needs Docker (advisory, fails).
- Meridian.Tests RepoEditToolsTests (9 tests, "Plan file not found inside repository root") fail on unmodified main in the container — environment, not deps.
- 2026-12-01: `dotnet list package --vulnerable --include-transitive` clean; `npm audit` reported cross-spawn 7.0.6 critical (GHSA-ghv9-86vm-4v8m), fixed in #3880. ledger/security.md did not exist.

## Run log
- 2026-11-25: first recorded run. Opened draft PR #3745 (22 NuGet entries, 5 npm). Validation green; nothing reverted.
- 2026-12-01: #3745 merged. Opened draft PR #3880 (14 NuGet entries incl. IdentityModel family, 2 npm incl. critical cross-spawn advisory). Nothing reverted; WPF-only packages deferred.
