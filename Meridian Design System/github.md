repo: rodoHasArrived/Meridian-main
branch: main
path: Meridian Design System

## Source association

This folder in the Meridian monorepo is the canonical line of the design system. `release.json`
declares the package version; `CHANGELOG.md` records what changed after it. There is no separate
upstream to pull from: the earlier 2.0.0 folder this file used to compare against was superseded
when the 4.3.0 package was integrated (PR #3501).

Edit the package here, regenerate its views as described in `CONTRIBUTING.md`, and keep the native
consumers in step:

| Package source | Native consumer | Held in step by |
| --- | --- | --- |
| `assets/brand`, `assets/icons`, `assets/fonts`, `tokens/fonts.css` | `src/Meridian.Ui/dashboard/src/assets`, `src/design-system/fonts.css` | `src/Meridian.Ui/dashboard/scripts/sync-design-system-assets.mjs` |
| `tokens/*.css` | `src/Meridian.Ui/dashboard/src/styles/index.css` | `scripts/check_token_parity.py` |
| `tokens/*.css` (light values) | `src/Meridian.Wpf/Styles/ThemeTokens.xaml`, `src/Meridian.Ui.Services/Services/ColorPalette.cs` | Hand-maintained; `scripts/check_token_parity.py` (pass 6) holds the XAML colours to `tokens/wpf-token-map.json`, and `scripts/check_contrast.py` holds `ColorPalette.cs` to the XAML |
| `assets/fonts` | `src/Meridian.Wpf/Assets/Fonts` | `tests/Meridian.Wpf.Tests/Views/DesignSystemResourceTests.cs` |
| `assets/brand` | `src/Meridian.Wpf/Assets/Brand` | Hand-copied |
| `api/component-contracts.json` | Native React and WPF components | `scripts/generate_families.py`, `docs/COMPONENT_GOVERNANCE.md` |

## History

- 2026-08-11: packaged 3.1.0 imported in full from a local folder.
- 2026-11-02: compared with the monorepo's then-current 2.0.0 folder; nothing pulled, because this line superseded it.
- 4.3.0 integration (PR #3501): this line replaced the monorepo folder and became canonical.
