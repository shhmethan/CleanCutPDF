# CleanCutPDF 2 (C# / .NET 10 / Avalonia 12)

A ground-up rebuild of CleanCutPDF as a responsive, cross-platform (Windows +
macOS) desktop app. The Python application in `../FullApp` remains the working
version and the functional reference; nothing here modifies it or its data.

See [docs/FEATURE_INVENTORY.md](docs/FEATURE_INVENTORY.md) for the full list of
existing features, which phase each one lands in, and the causes of lag in 1.x.

## Build, test, run

```bash
dotnet build CleanCutPDF.sln
dotnet test CleanCutPDF.sln
dotnet run --project src/CleanCutPDF.App
```

PDF paths passed on the command line are imported into the Inbox at startup.

The server for license requests and feedback is separate from the app: see [server/README.md](server/README.md).

Files the app keeps in its data folder: `settings.json`, `workspaces.json`, `sessions.json`,
`export-history.log`, `license.json`, `license-request.json` (while a request waits), `update-cache.json`, `logs/`, and `crash.log`.

Requires the .NET 10 SDK. User data lives in `~/.cleancutpdf-next/`
(`settings.json`, `license.json`, `update-cache.json`, `crash.log`); set
`CLEANCUTPDF_DATA_DIR` to use a different folder for testing. The 1.x folder
`~/.cleancutpdf/` is only ever read.

## Licensing and updates

- **License:** read locally at startup (no network). The online list is checked at
  every start and every hour while the app is open, in the background. A replaced key is taken over by itself. If the server cannot be reached, the app
  keeps working for 30 days after the last successful check. Expiry dates are enforced
  and revocations persist. Only the SHA-256 hash of the key is stored. An existing 1.x
  activation is carried over automatically (read-only).
- **Updates:** checked in the background every time the app opens (or with Check Now),
  using the separate manifest `CleanCutPDF.Avalonia/version.json` on `master1`. An
  available update shows a banner. An installed copy offers **Install Update**: it
  downloads the installer, verifies its SHA-256, installs silently, and reopens (see
  Releasing). A copy run from a build folder only links to the download.

## Releasing (Windows)

1. Bump `<Version>` and `<InformationalVersion>` (major.minor.patch) in `Directory.Build.props` and add the changelog entry in `version.json`.
2. `powershell -ExecutionPolicy Bypass -File packaging\build-installer.ps1 -WriteManifest`
   publishes a self-contained build, builds `packaging\out\CleanCutPDF-<version>-Setup.exe`, and
   writes its SHA-256 and download link into `version.json`.
3. Create a GitHub release with the tag `v<version>` and attach that Setup.exe (the link in
   `version.json` points there).
4. Commit and push, only after the release exists. Installed copies see the new `version.json` on their next start and offer
   **Install Update**.

The installer puts CleanCutPDF in `%LOCALAPPDATA%\Programs\CleanCutPDF` (no administrator prompt),
the same folder and Installed-apps entry as 1.x, so installing 2.x replaces 1.x. User data is not
touched (`~/.cleancutpdf` for 1.x, `~/.cleancutpdf-next` for 2.x).

**Offering 2.x to 1.x users**: CleanCutPDF 1.10.3 reads this `version.json` too and offers the
upgrade only when it contains `"legacy_upgrade": true` together with an installer link and
SHA-256. Leave it `false` until 2.x should replace 1.x everywhere.

**Rehearsing an update without publishing**: serve a folder containing a `version.json` and the
installer from this computer (for example `python -m http.server 8765 --bind 127.0.0.1`), then
start an installed copy with `CLEANCUTPDF_UPDATE_MANIFEST=http://127.0.0.1:8765/version.json`
(for 1.x: `CLEANCUTPDF_UPGRADE_MANIFEST`). Installing with `/S /PORTABLE /D=<folder>` puts a copy
in any folder without shortcuts or an Installed-apps entry.

## Layout

```
CleanCutPDF.Avalonia/
├── CleanCutPDF.sln
├── Directory.Build.props       shared compiler settings and version
├── Directory.Packages.props    central NuGet versions
├── docs/FEATURE_INVENTORY.md
├── src/
│   ├── CleanCutPDF.Core/       UI-free business logic and PDF processing
│   │   ├── Infrastructure/     AppPaths, AtomicFile, CrashLog
│   │   ├── Models/             AppSettings, FileSignature, PdfDocumentInfo, RenderedPage
│   │   ├── Pdf/                PDFium bindings, worker thread, engine, preview cache/service
│   │   └── Services/           settings, legacy-data detection, open-folder shell
│   └── CleanCutPDF.App/        Avalonia UI (MVVM with CommunityToolkit.Mvvm)
│       ├── Services/           dialogs, activity/status bar, theme, navigation, document store
│       ├── ViewModels/
│       ├── Views/
│       └── Styles/
├── server/CleanCutPDF.Server/  license requests, feedback, and the admin page (not part of the app)
└── tests/                      Core.Tests, App.Tests (the real app without a window), Server.Tests
```

## Responsiveness design

| Problem in 1.x | Approach here |
|---|---|
| PDF work on the UI thread | All PDFium calls run on one dedicated background thread (`PdfWorkerThread`); the UI only awaits tasks |
| Preview re-opens the PDF per page | Document handles stay open (LRU of 6); the file is read once into memory, so it is never locked |
| Re-rendering pages already seen | `PagePreviewCache`: LRU of rendered pages bounded at 192 MB, keyed by file signature so edits invalidate it |
| Stale work piling up while paging quickly | Each new render cancels the previous one; cancelled queue items never start |
| Waiting for the next page | Neighbouring pages are prefetched at low priority; user requests always jump the queue |
| Blocking startup | Window shows first; settings and other startup work load asynchronously |
| Theme change rebuilds the UI | Theme variant swapped in place |
| License + version downloads block every launch | Saved license checked locally with a background check at every start; update check runs every launch in the background |

PDFium is process-global and not thread-safe, so the process shares exactly one
PDF thread (`PdfiumRuntime`).

## Libraries

| Package | Purpose | License |
|---|---|---|
| Avalonia 12, Avalonia.Desktop, Themes.Fluent, Fonts.Inter | UI | MIT |
| CommunityToolkit.Mvvm | MVVM source generators | MIT |
| Microsoft.Extensions.DependencyInjection | Composition | MIT |
| bblanchon.PDFium.Win32 / .macOS | Native PDFium: rendering and text extraction | Apache-2.0 / BSD |
| PDFsharp 6 | Writing split PDFs (Phase 2) | MIT |
| xUnit | Tests | Apache-2.0 |
| Caladea, Comic Neue (`src/CleanCutPDF.App/Assets/Fonts`) | Optional fonts (the default, Corbel, comes with Windows and is not shipped) | SIL OFL 1.1 (license texts beside the fonts) |

PDFtoImage was considered but rejected: it requires SkiaSharp 4.x while
Avalonia 12 ships SkiaSharp 3.x.

## Phases

1. **Shell & architecture** (done): solution, DI, navigation (Inbox, Split & Rename,
   Rename Only, Settings), async import with drag and drop, background preview with
   cache/cancel/prefetch, settings persistence, theme switching, crash log, tests.
   Also done: **licensing** (local at startup; online check at every start and hourly in the background;
   30-day offline grace; carries over the 1.x activation) and **update checks** (every
   launch, in the background).
2. **Split & Rename core** (done): diagnostic logging (daily log files, crash reports with
   recent activity, UI binding problems recorded); SPLIT HERE detection (text + image-only
   separator sheets) in the background with progress; Part cards with all seven field types,
   autofill, Today/auto-today, currency formatting, conditional fields (Payment Method → Check
   Number), notes, Aa title case; export with validation, blank-page removal, client folders,
   non-overwriting names, and the 1.x export-history format; Inbox folders, bulk workspace
   changes, batch workspace prompt; session save/restore with cached detection.
3. **Rename Only, Quick Split, workspace editing** (done): Rename Only (copies or in place,
   name shown before renaming); Quick Split (dated folder, 4 filename orders); Workspaces &
   Fields editor (create/rename/delete workspaces, client label, summary, filename format with
   token buttons and live preview, field assignment/order, per-workspace defaults, notes, custom
   field library with every 1.x option); read-only import of 1.x data; folder shortcuts;
   client-name suggestions from the export history.
4. **Logs and tools** (done): Logs page (grouped by day and client, search, workspace and
   date filters, sorting, export to CSV/TSV/Text/PDF, Print, Clear Log to the Recycle Bin);
   Undo Last Export (files go to the Recycle Bin/Trash); zoom window (fit to width, Ctrl+scroll
   50-500%); printable SPLIT HERE sheet; debug console (Ctrl+Alt+D) showing every log entry live.
5. **Personalization** (done): color palettes (Blue, Green, Pink in light or dark) and font
   family/size, all applied live; rebindable keyboard shortcuts (1.x defaults, press-to-capture,
   conflict checks, reset, Show Keybinds); Reset Settings (type a code; settings, workspaces, and
   custom fields return to defaults after a backup; license, history, sessions, and shortcuts are
   kept); the 1.x import also brings theme, font, and shortcuts.
6. **Workspace Layout Designer** (done): drag and resize field tiles on a grid (mouse or
   keyboard, optional snap), saved per workspace; the form places fields by their tiles and
   moves fields down rather than overlapping when content needs more height; Use Automatic
   Layout restores the stacked form; 1.x custom layouts are imported.
7. **Tutorial, help, packaging, in-app updates** (done on Windows): Help page; first-start tour;
   first-start offer to import 1.x data; NSIS installer (`packaging/build-installer.ps1`); the app
   updates itself (download, SHA-256 check, silent install, reopen) with no separate updater
   program; CleanCutPDF 1.10.3 can upgrade itself to 2.x. A macOS bundle script exists
   (`packaging/build-macos.sh`) but has never been run.
