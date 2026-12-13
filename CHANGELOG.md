# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.10.2] - 2026-12-13

### Changed
- docs: point Buy Me a Coffee link to profile

## [1.10.1] - 2026-12-12

### Changed
- docs: add Buy Me a Coffee link

## [1.10.0] - 2026-12-11

### Added
- add Debug Kit to the package catalog

## [1.9.0] - 2026-12-05

### Added
- Tools > Wagenheimer > Debug Overlays hides or strips every package overlay at once

## [1.8.0] - 2026-12-05

### Added
- two-row package search and a catalog split into suggested, available and installed
- shared project scan scope for every Wagenheimer checker

## [1.7.0] - 2026-12-01

### Added
- shared project scan scope for every Wagenheimer checker

## [1.6.0] - 2026-11-30

### Added
- automatic versioned releases on every push to main
- make the script conflict fix API-safe
- detect and fix script conflicts with installed Wagenheimer packages
- I2 Localization shortcuts for Secondary Term Cleanup and Google Web Service
- organize Tools/Wagenheimer menu and refresh catalog

### Fixed
- open Localization Toolkit windows by type instead of a missing menu path

## [Unreleased]

### Added
- **Script conflict check** (*Tools ▸ Wagenheimer ▸ Check Script Conflicts...*): finds scripts left in `Assets` that also ship in an installed `com.wagenheimer.*` package — same GUID ("conflicts with ... immutable folder") or same type (CS0433 "exists in both") — and fixes them keeping the package version: moves script references to the package GUID, rewrites serialized enum values whose numbers changed in the package, deletes the copy (or cuts only the duplicated types), adds missing usings, with a backup in `Library/PackageHub/ConflictBackup`. It runs by itself after a Wagenheimer package is installed or updated, when compilation fails with a duplicate-type error, when Unity logs the GUID conflict, and once whenever the installed package set changes
- I2 Localization dashboard shortcuts: Secondary Term Cleanup and Google Web Service
- Script conflict check, API safety: before deleting a copy it lists the members game code uses (`T.X`, `T.instance.X`, `v.X` for variables declared as `T`) that the package type — partial declarations and package base classes included — does not have. Those conflicts are not selected by default and the card says what is missing; fields only the copy declares are listed as data that the assets will lose
- Script conflict check: rewrites `T.instance.X` to `T.X` where the package made `X` static (CS0176), and reimports the package script after a GUID clash (Unity does not bring it back once the Assets copy is gone, leaving the type missing with CS0103)
- Script conflict check: packages can declare that they migrate some types themselves (`package.json` → `"wagenheimer": { "migrations": [{ "types": [...], "menu": "...", "description": "..." }] }`); those conflicts are skipped by the generic fix and the card offers *Run migration*
- Self-heal: on a CS0103/CS0246 compile error (and on startup) package scripts whose GUID still points to a deleted file are reimported

### Changed
- **Tools ▸ Wagenheimer** is organized: Package Hub and Update Progress first, one submenu per package in alphabetical order, website/GitHub links, and *Check for Updates...* last, separated into groups
- catalog: added **Tracking Helper** (`com.wagenheimer.tracking`); removed the archived **I2 Localization Migrator** (installing I2 Localization from the Hub already migrates a legacy `Assets/I2`)
- README: ecosystem table, menu layout and the slot convention for new packages

### Fixed
- Package Updates Progress window no longer throws `NullReferenceException` in `ScrollView.ScrollTo` when it opens
- dashboard shortcuts pointing at renamed menus (Build Pipeline window, Cloud Save tester, Rewired Helper dashboard/setup); added shortcuts for I2 Localization, Tracking and the Rate Control migration assistant
- *Package Updates Progress...* was registered twice (once on a method with a parameter, which Unity rejects)

## [1.5.2] - 2026-11-14

### Fixed
- **Invalid `[MenuItem]` on `PackageUpdateProgressWindow.ShowWindow`**: Unity rejects menu methods with
  parameters (`MenuCommand` is the only one allowed), so opening the editor logged
  "ShowWindow has invalid parameters". The attribute was removed; the menu entry stays in
  `PackageHubWindow.ShowUpdatesProgressMenu`, which also removes the duplicated menu item.

## [1.5.1] - 2026-11-13

### Fixed
- **Instant Center Placement & Visual Deferral Before Recompilation**:
  - The update popup window now force-centers in the active Unity editor display (`EditorWindowPlacement.Center`), ensuring it never opens off-center or clipped.
  - Implemented multi-frame staged execution (`ScheduleBatchUpdate`): the window is now fully laid out, rendered, and populated with package cards, badges, and progress bar *before* UPM file writes and Unity script compilation freeze the main thread, eliminating the white/unpainted window bug.
  - Added live status detection for `EditorApplication.isCompiling` so the progress indicator explicitly displays compilation and asset import activity.

## [1.5.0] - 2026-11-12

### Added
- **Visual Real-Time Auto-Update Progress Popup (`PackageUpdateProgressWindow`)**:
  - Dedicated modern modal-like window displaying real-time progress for package updates and auto-updates.
  - Granular, itemized tracking for every package: `Pending` (⏳ Aguardando), `Updating` (🔄 Atualizando com animação), `Verifying` (🔍 Validando integridade), `Success` (✅ Verificado em disco) e `Failed` (❌ Falha com detalhes).
  - Overall progress bar with animated braille spinner and percent completion.
  - Interactive activity log console with real-time UPM and Git operation timestamps and "Copiar Logs" button.
  - "Tentar Novamente (Falhas)" button to re-run only the packages that failed.
  - Menu item `Tools > Wagenheimer > Package Updates Progress...` to monitor or review the latest update session at any time.

### Fixed
- **Domain Reload Queue Drop & Lockfile Hash Invalidation (`PackageUpdateSession`)**:
  - Fixed issue where updating multiple packages sequentially resulted in dropped updates: Unity domain reloads previously wiped in-memory queues, falsely reporting completion.
  - Sessions now persist across Unity domain reloads and assembly recompilations via `UnityEditor.SessionState` and disk backup.
  - Strict disk-level verification: packages are only marked as `Success` after inspecting `package.json` in `PackageCache` or `Packages/` to confirm that the installed version actually matches the target version.
  - Stale git hashes are automatically removed from `Packages/packages-lock.json` before resolution so Unity does not reuse obsolete cached commits.
  - Multiple package updates are now resolved in a single atomic UPM batch pass instead of triggering repeated disruptive recompilations.

## [1.4.0] - 2026-11-02

### Added
- **I2 Localization preflight.** Before installing/updating `com.wagenheimer.i2localization`, the Hub detects a legacy `Assets/I2`, backs it up to `I2MigrationBackup/`, moves `I2Languages` to `Assets/Resources/`, deletes only the old I2 scripts and removes the deprecated `com.wagenheimer.i2localization.migrator` from the manifest. Installing the package over the legacy copy used to break compilation (duplicate `I2.Loc` types) before any script could fix it.

## [1.3.20] - 2026-11-01

### Fixed
- **Modern Responsive Footer & Package Cards**: Completely modernized the footer ("ultima linha") with sleek pill links (`.hub-footer-btn`), high-contrast crisp typography, responsive wrapping (`flexWrap = Wrap.Wrap`), and `flex-shrink: 0` protection against vertical collapse. Overhauled all package cards (`BuildPackageCard`) across installed and catalog tabs with flexible multi-line identity, wrapped badge containers, wrap-safe dashboard shortcuts, and resilient action buttons that never collide, overflow, or clip at any window width.

## [1.3.19] - 2026-11-01

### Fixed
- **Fully responsive and collision-free header**: Completely redesigned the header layout in `PackageHubUIStyle.cs` and `PackageHubCommon.uss`. Fixed Yoga flex shrinking bugs where labels and badges overlapped horizontally and vertically on window resizing. Added `flexShrink = 0` protection to title, badges, links, and action buttons, wrapped badges into a dedicated wrap container with safe margins, aligned flex items to top with wrap safety, and prevented vertical collapse with `flex-shrink: 0` on header containers.

## [1.3.18] - 2026-10-26

### Fixed
- The private-repository fallback is now synchronous (~1 s). Polling the background task through
  `EditorApplication.delayCall` never delivered the result, so private packages stayed stuck on
  "checking".

## [1.3.17] - 2026-10-26

### Fixed
- The private-repository tag fallback delivered its result from a background thread, so the update
  check never completed. The git process still runs off the main thread, but the result is polled
  and applied on the editor thread.

## [1.3.16] - 2026-10-26

### Fixed
- **Update checks for private repositories.** `raw.githubusercontent.com` answers 404 without a token,
  so packages like the private I2 Localization fork could never be checked. When the raw
  `package.json` cannot be read, the Hub now lists the repository tags with the system `git`
  (the same credentials UPM uses) and picks the highest one. Release notes stay empty for those
  repositories, but the version comparison and the one-click update work.

## [1.3.15] - 2026-10-26

### Added
- **I2 Localization Migrator** in the catalog (category **Localization**), so a
  project that still has the legacy `Assets/I2` can install the one-time
  migration assistant straight from the Hub, next to the package it installs.

## [1.3.14] - 2026-10-26

### Added
- **I2 Localization (private)** in the catalog (`com.wagenheimer.i2localization`), so the private
  I2 fork gets the same version check and one-click update as every other Wagenheimer package.
  The repository is private and requires a licensed I2 Localization seat.

### Changed
- The category filter chips are now built from the catalog instead of a hardcoded list, so new
  categories (such as **Localization**) show up without touching the window code.

## [1.3.13] - 2026-10-26

### Fixed
- **Migration banner layout**: the amber Google/EDM4U banner no longer squeezes the text next to
  the buttons. Text and actions are now stacked vertically, and `CreateIconLabel` lets its text
  child wrap, so the title/subtitle cannot be drawn on top of each other (or of the buttons).
- **Migration never clearing**: `CleanScopedRegistries` now finds the `scopedRegistries` property by
  bracket matching instead of a regex that required a trailing comma, so a registry block at the end
  of `manifest.json`, with nested objects, or with non-Google scopes is handled correctly. The
  rewritten manifest is validated before writing, Unity is told to re-import it before resolving,
  and the migration re-runs diagnosis afterwards. If the edit did not stick, the action now reports
  the actual remaining issues instead of showing "Migration Complete" while the banner stays.
- Added a **Dismiss** action (session-only) to the migration banner for projects that intentionally
  keep their scoped registries.

## [1.3.8] - 2026-10-08

### Fixed
- fix(editor): removed the unsupported `:last-child` selector from `PackageHubCommon.uss` (Unity logged `Unknown pseudo class "last-child"` on every import); metric cards now use symmetric margins.

## [1.3.7] - 2026-10-08

### Added
- feat(editor): `EditorWindowPlacement` (`EnsureOnScreen`, `Center`, pure `ComputeVisibleRect`) so package dashboards never open off-screen (disconnected monitor / invalid saved position). Shared by the Wagenheimer packages instead of per-package copies.

## [1.3.6] - 2026-10-05

### Documentation
- Added `AGENTS.md` documenting the UI Toolkit leading-icon convention (`ApplyIconText`/`CreateIconLabel`), with its required `.meta` file.

## [1.3.5] - 2026-10-05

### Fixed
- **Leading icons overlapping button/link text**: an inline emoji in a UI Toolkit `Button.text` draws wider than it measures on Windows, so the label ran over the icon (e.g. "heck Updates" over the update glyph). A leading icon is now split into its own element with a reserved `min-width` for buttons, header links, section titles and the live "Installing..." button.

## [1.3.3] - 2026-09-28

### Fixed
- **Header/banner overlap at narrow window widths**: the header's top row, title row, action-button row,
  and the Google Dependency migration banner used `FlexDirection.Row` with no wrapping, so shrinking the
  Package Hub window clipped and overlapped elements instead of reflowing them. Added `flexWrap = Wrap.Wrap`
  (with matching `flexShrink`/margins) to all four.
- **`Packages/packages-lock.json` corruption from the Google migration**: `GoogleDependencyManager.CleanLockfileEntries`
  used a non-greedy `\{.*?\}` regex to strip each Google package's lockfile block, which stopped at the
  *first* `}` — the nested empty `"dependencies": {}` object's closing brace, not the entry's own — silently
  truncating every migrated entry into invalid JSON. Replaced with a brace-depth-aware `RemoveJsonEntry` that
  finds the entry's true matching closing brace.

## [1.3.2] - 2026-09-28

### Fixed
- **Compile error `CS0103: RefreshData`**: `BuildGoogleMigrationBanner()` was calling `RefreshData()` which does not exist. Replaced with the correct `RefreshPackages(true)`.

## [1.3.1] - 2026-09-28

### Fixed
- **Committed `.meta` files**: Included missing `GoogleDependencyManager.cs.meta` file required for Unity UPM package importer to compile the script when pulled via git.

## [1.3.0] - 2026-09-28

### Added
- **Google & EDM4U Dependency Manager (`GoogleDependencyManager`)**: Complete diagnostic, verification, migration, and update module for Google Play Review, Play Core, Play Common, and External Dependency Manager (EDM4U).
- **Automated Migration from Scoped Registries**: Automatically detects and migrates packages from OpenUPM/Scoped Registries to verified, official Git URLs, cleanly removing Scoped Registries to permanently eliminate Unity "unverified package" security warnings.
- **Migration & Health Banner in Hub Window**: Added a prominent amber action banner at the top of the Package Hub window when RateControl is detected with unverified registries or missing Google dependencies, allowing one-click migration.
- **Maintenance & Force Update Controls**: New card in "Settings & Maintenance" tab showing Google dependencies health badge and a button to strip lockfile cache and pull latest commits directly from GitHub.
- **Silent Background Health Check**: Extended `PackageHubAutoChecker` to quietly warn in console if RateControl dependencies require migration.

## [1.2.1] - 2026-09-25

### Added
- **Dynamic Braille Activity Spinners**: Update and Check for Updates buttons now feature high-frequency, zero-GC animated braille spinners (`⠋ ⠙ ⠹ ⠸ ⠼ ⠴ ⠦ ⠧ ⠇ ⠏`) ticking via `EditorApplication.update` for instantaneous visual feedback.
- **Real-Time Header Progress Bar**: Added an animated, smoothly transitioning progress bar across the top header displaying live batch status (e.g. `Updating (1 of 3): Cloud Save • 33%`) and indeterminate scanning pulses.
- **Interactive Card Installation States**: Package cards actively being installed or updated now immediately light up with glowing amber borders, an active `[ ⠋ INSTALLING... ]` pill badge, and busy disabled action buttons.
- **Zero-Latency UI Reaction**: Update and install actions immediately refresh the header and card views on the exact millisecond of click without awaiting asynchronous network or package resolution callbacks.

## [1.2.0] - 2026-09-25

### Added
- **Relative Release Timestamps**: Package cards now display human-readable release recency badges (e.g. `1 day 2 hours ago`, `2 hours ago`, `3 days ago`) parsed directly from local package changelogs, filesystem metadata, and remote GitHub commit APIs.
- **Clock Recency Badge**: Polished `🕒 {relTime}` pill badge seamlessly styled into each package card's header row.

### Fixed
- **Metric Cards Overlap Resolved**: Enforced fixed `height: 58px`, `flexDirection = FlexDirection.Column`, `flexShrink = 0`, and explicit vertical alignment across both inline C# styles and USS, completely preventing counter values and labels from collapsing or overlapping at any window size.
- **100% English Compliance**: Replaced all remaining Portuguese headers and copy (`"Sobre Cezar Wagenheimer & Ecosystem"`, README author profile) with fluent, professional English.
- **Responsive README Table**: Streamlined 4-column tooling matrix table that prevents horizontal overflow on GitHub and markdown viewports.

## [1.1.0] - 2026-09-25

### Added
- **Modern UI Toolkit Remake**: Complete redesign using Unity's UI Toolkit (Nova UI) matching the modern dark design system across UnityUtils, UnityBuildPipeline, and UnityRateControl.
- **Automatic Dashboard Launcher**: Dedicated 1-click launcher system (`PackageDashboardLauncher`) for all installed packages. Automatically detects and opens dashboards (`UnityUtilsHubWindow`, `BuildPipelineWindow`, `RateControlHubWindow`, `IAPHelperDashboardWindow`, `CloudSaveSetupWindow`, `LevelPlaySetupWindow`, `RewiredHelperSetupWindow`, and secondary tool windows).
- **Quick Launch Dashboards Bar**: Instant 1-click launch chips right at the top of the Installed Packages tab for immediate navigation.
- **Dedicated "About Cezar Wagenheimer & Ecosystem" Tab**: Rich developer bio, architectural philosophy (Zero Boilerplate, Commercial Battle-Tested, Modular & Decoupled, Continuous Automation), and complete interactive ecosystem catalog directory.
- **Live Metrics Counter Bar**: Live counters for Installed in Project, Up to Date, Updates Available, and Active Dashboards Ready.
- **Category Filter & Search Toolbar**: Fast live text search with category filter chips (Core Tools, Monetization, Build & CI, Storage & Cloud, Engagement, Input).

## [1.0.5] - 2026-09-20

### Fixed
- The window could open fully off-screen after a monitor change, resolution switch or corrupted layout: it appeared to "open" with no error but was never visible. Every entry point now re-centers it on the main editor window when its saved position no longer overlaps the editor.
- A package discovery failure on window enable no longer leaves the window blank - it is logged as a warning instead of throwing.
- Header textures are released and nulled on disable, and the styles rebuild correctly if the window is re-enabled.

### Changed
- The footer version is read from the installed package instead of a hardcoded string.

## [1.0.4] - 2026-09-18

### Added
- Added `Tools > Wagenheimer > Visit wagenheimer.com ↗` and `GitHub Repositories ↗` menu shortcuts with priority separation.

## [1.0.3] - 2026-09-18

### Fixed
- Fixed raw `<b>` HTML tag rendering in header installed badge by enabling `richText = true` across badge styles.
- Polished vertical and horizontal alignment of header titles, links, badges, and action buttons.

## [1.0.2] - 2026-09-18

### Fixed
- Fixed header clipping and vanishing content in docked/nested window contexts by refactoring from manual area rects to structured vertical layout container.
- Fixed `<b>` HTML tag not rendering bold in Settings tab by using dedicated styled card headers.
- Fixed startup toggle label getting truncated in Settings tab.

### Added
- Prominent website links to `wagenheimer.com` in header subtitle and footer toolbar.
- Dedicated "About & Links" section in Settings with direct links to `https://wagenheimer.com` and GitHub profile.

## [1.0.1] - 2026-09-18

### Fixed
- Added Unity `.meta` files for all folders, scripts, and assets to resolve immutable UPM PackageCache imports.

## [1.0.0] - 2026-09-18

### Added
- **Unified Package Hub Window**: Modern slate UI in `Tools > Wagenheimer > Package Hub` (and `Tools > Wagenheimer > Check for Updates...`).
- **Dynamic Package Discovery**: Automatically scans project for all `com.wagenheimer.*` packages via `UnityEditor.PackageManager.PackageInfo`.
- **Parallel Remote Update Checker**: Concurrently polls remote GitHub repositories for latest tags, versions, and multi-version changelog diffs.
- **Rich Multi-Version Changelogs**: Formats release notes with color-coded tags (`✦ Added`, `✔ Fixed`, `⚡ Changed`) and markdown bullet points.
- **One-Click Package Updates & Installs**: Triggers seamless updates and installs through Unity Package Manager (`Client.Add`).
- **Update All in Batch**: Consecutively updates all outdated Wagenheimer packages with a single click.
- **Package Ecosystem Catalog**: Built-in discovery browser to explore and install other Wagenheimer packages into the active project.
- **Discreet Background Auto-Checker**: Daily background check on editor startup that consolidates notifications without interrupting developer workflow.

