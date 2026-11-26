# NuGet feed support for the extension manager

## Context

The post-merge extension manager (`Settings → Extensions`) lists packs from a single hand-rolled index: `extensions.json` attached to this fork's GitHub release, fetched by `Editor/ExtensionPackages/ExtensionCatalog.cs` with SHA-256-pinned downloads. The packs are already valid NuGet packages (`packageType TixlOperatorPackage`, payload under `tixl/`). Goal: additionally list and install TiXL operator packages **from NuGet feeds** — nuget.org built in, user-added feeds persisted in Settings — so third parties can publish TiXL extensions without touching our index (the vvvv ecosystem model). Scope confirmed with user: feed-backed catalog only (no dependency restore, no publish pipeline), built-in + custom feeds, "latest compatible" version resolution.

## Design

**Source model.** `ExtensionCatalog.State.Extensions` becomes a merge of three source kinds, each yielding the same `Extension` records:
1. Release index (today's `extensions.json`, unchanged behavior, canonical).
2. Built-in nuget.org (V3 protocol via `NuGet.Protocol` 7.6.0, matching the existing `NuGet.Configuration` 7.6.0 in Core.csproj:30).
3. User feeds (`FeedSettings`, persisted `nugetFeeds.json`; HTTP(S) anonymous + local folder feeds; per-source errors never fail the whole page).

Dedup by package Id: release index wins, then feeds in settings order; overlaps logged. `Extension` record gains a `Source` label (null = release index) shown on feed cards, plus `Version` already exists for display.

**Discovery & compatibility convention.** A feed lists packages via its search resource with query `tags:tixl` (nuget.org search syntax), then **client-side** filters: search hit's `packageTypes` must contain `TixlOperatorPackage` and tags must contain `tixl-{major}.{minor}` (e.g. `tixl-4.4`), derived from `Program.Version` — this is the "latest compatible" gate, one search request per feed. Stable releases only (no prereleases), matching today's behavior. For local folder feeds (no search resource): enumerate `*.nupkg`, read identity via the existing nuspec parsing (`ReadPackageIdentity`), apply the same filters. Remote feeds without a search resource (e.g. GitHub Packages): skipped with a per-source notice. Version selection: latest stable version from the search result's version list.

**Integrity.** Feed downloads verify SHA-512 against the package hash from the feed's registration/catalog metadata (NuGet's native verification); feeds that don't provide a hash (folder feeds = user's own files) fall back to staging-time validation only. All existing stage-time gates stay unchanged: `packageType` check, zip-slip guard, `TryLoadReleaseInfo` (`OperatorPackage.json`), editor major/minor match — so an incompatible feed package still cannot stage.

**Publishing convention (packer).** `Installer/pack-extensions.py` additionally writes tags `tixl` and `tixl-{major}.{minor}` into the nuspec (version from `Tixl.props`), so future nuget.org uploads are discoverable. No publishing automation in this change.

**Security model.** Unchanged in kind: installing a feed package = loading third-party DLLs, same as the existing "Install from File" path. Custom feeds are user-added; no credential support in v1 (401/403 → per-source error message).

## Changes

**New — `Editor/ExtensionPackages/FeedSettings.cs`**
`sealed class FeedSettings : Settings<FeedSettings.ConfigData>` (pattern: `Core/Settings/AiModelPaths.cs`), file `nugetFeeds.json`, singleton `Instance`. `ConfigData` holds `List<string> FeedUrls`. Env override `TIXL_NUGET_FEEDS` (semicolon-separated URLs/paths, pattern: `TIXL_OVERRIDE_VERSION_ID` in Core/Settings/FileLocations.cs:104) merged after settings feeds.

**New — `Editor/ExtensionPackages/NuGetFeedCatalog.cs`**
Feed access layer using `NuGet.Protocol` (`SourceRepository`, `SearchResource`, `PackageMetadataResource`, `FindPackageByIdResource` — download + local-folder enumeration). API roughly:
- `Task<IReadOnlyList<Extension>> ListAsync(uri, sourceLabel, log)` → search/tags/packageType/compat-tag filter, dedup-capable list.
- `Task<string> DownloadAsync(extension, targetPath, log)` → `FindPackageByIdResource` download, SHA-512 verify when metadata provides it; local folder feeds stream the file.
Feed-agnostic: works for nuget.org and folder feeds; v3-without-search → source notice.

**Modified — `Editor/ExtensionPackages/ExtensionCatalog.cs`**
- `LoadIndexAsync` → gather release index + nuget.org + custom feeds concurrently (`Task.WhenAll`), merge with dedup, per-source error capture in `CatalogState` (new `SourceErrors` list shown as muted lines; 404 "no release for this version" stays non-fatal as today).
- `Extension` record: add `Source` (string, null for release index).
- `StageChangesAsync`: branch download by source — release index → existing `DownloadVerifiedAsync`; feed → `NuGetFeedCatalog.DownloadAsync`. Everything downstream (staging, pending.json, restart) untouched.
- Replace `Program.Version` with `RuntimeAssemblies.Version` (same value, drops the Editor `Program` dependency — needed so ExtensionCatalog sources stay linkable into Core.Tests).

**Modified — `Editor.csproj`**: `<PackageReference Include="NuGet.Protocol" Version="7.6.0" />`.

**Modified — `Editor/Gui/Windows/ExtensionsSettingsPanel.cs`**
- Feeds section under the extension list: shows built-in nuget.org (fixed, first), custom feeds with add/remove (text field + list), persisted via `FeedSettings`; changing it triggers `ExtensionCatalog.Reload()`.
- Cards for feed entries: small source label ("nuget.org" / feed URL host), version shown where release-index cards show size.
- Per-source status lines when a source fails ("nuget.org unreachable" muted/attention-colored), Retry button unchanged.

**Modified — `Installer/pack-extensions.py`**: nuspec tags gain `tixl` + `tixl-{major}.{minor}` (major/minor from the TixlVersion it already parses).

**Docs**: `.agentic/EXTENSIONS.md` + `.tests-manual/extensions-install.md`: feed discovery/compatibility tag convention, `TIXL_NUGET_FEEDS`, folder-feed testing recipe.

**Tests (Core.Tests, linked-source pattern per existing csproj comments)**
Link `ExtensionCatalog.cs`, `InstalledExtensions.cs`, `FeedSettings.cs`, `NuGetFeedCatalog.cs` into `Core.Tests.csproj` (+ NuGet.Protocol reference there). Pure-logic tests: compatibility-tag filtering, packageType filter, dedup precedence (release index > feeds in order), latest-stable version selection, nuspec identity/platform parsing, pending JSON round-trip. No HTTP mocking infra exists — network paths verified manually (below).

## Out of scope (explicit)

Dependency restore for packs, publishing automation to nuget.org, authenticated feeds, GitHub-Packages-style feeds without search.

## Verification

1. `dotnet build Editor/Editor.csproj -c Release` + `dotnet test Core.Tests` — all green, Lib/Editor compile clean.
2. Unit tests cover the merge/filter/dedup logic; run them.
3. Manual, per `.tests-manual/extensions-install.md` additions:
   - Live: editor Release build, Extensions page shows release-index packs as today + nuget.org source line (currently likely "no matching packages" — fine).
   - Folder feed: pack one extension with the updated packer, add its folder as a custom feed (or `TIXL_NUGET_FEEDS=path`), verify card appears with version + source label, install → restart → loads (existing flow), shows "Installed".
   - Offline/failure: kill network or point a feed at a dead URL — page still loads from remaining sources, per-source error line appears.
4. Rebuild a real release pack (`pack-extensions.py`) and confirm the new tags land in the nuspec.