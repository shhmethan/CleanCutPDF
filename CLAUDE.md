# CleanCutPDF: context for Claude

This repo holds **two apps**:

- **`FullApp/`**: the original CleanCutPDF **1.x** (Python, CustomTkinter, PyPDF2, PyMuPDF), v1.10.1.
  It is the **working production version and the functional reference**. Never modify, rename,
  delete, or overwrite it, its build/installer files, or the root `version.json` (that file feeds
  the 1.x updater, and its `download_url` points at the Python exe).
- **`CleanCutPDF.Avalonia/`**: the **2.x rewrite** in C# / .NET 10 / Avalonia 12, built in tested
  phases. All new work happens here.

Owner: Ethan (law/tax office workflow: scanning batches, splitting at SPLIT HERE sheets, naming
files from client/workspace fields).

## Ground rules from the user (always apply)

- Work directly in the files. Don't paste replacement code into chat, and don't zip.
- **Never commit, push, publish, or upload.** The user pushes. When a phase is done, tell them
  explicitly when it's safe to push and give a commit message. Their convention is
  `Working <version>` (for example `Working 2.0.0`), with **no `Co-Authored-By` line** and no other mention
  of Claude. Give separate `git add CleanCutPDF.Avalonia`, `git commit`, and
  `git push origin master1` commands.
- Version numbers are plain `major.minor.patch` since 2.0.0 (no alpha/preview suffix).
- Before each push: bump `<Version>` and `<InformationalVersion>` in `CleanCutPDF.Avalonia/Directory.Build.props`
  **and** `CleanCutPDF.Avalonia/version.json` (`version`, plus a new changelog entry at the top of
  `changelog`, written as plain-language user-facing notes). The user asks for this every time.
- No destructive changes without approval. Explain before changing or removing files.
- Keep the solution building (0 warnings, 0 errors) and all tests passing after each step.
- Test for real: unit tests, and also run the app and drive it (see Testing). Report problems
  found and fixed honestly.
- Never touch the user's real data: `~/.cleancutpdf/` (1.x, read-only) or `~/.cleancutpdf-next/`
  (2.x) unless that is the point of the task. Use a throwaway data folder for tests.
- A copy of the app is often running from **Visual Studio**. Don't kill it, and build test copies
  to a scratch folder (see Building).

## Current status (latest pushed 2.x release commit: `Working 2.0.0-alpha.8`)

Done and tested:

- **Phase 1**: solution and DI, navigation shell, background PDF engine (PDFium), page preview
  (cache, cancel, prefetch), settings, light/dark theme, crash log.
- **Licensing**: the saved license is checked locally at startup (no network); online check
  at every start and every hour in the background (since 2.0.1); 30-day offline grace; expiry enforced; revocation persists; only the
  key's SHA-256 hash is stored. The 1.x activation is carried over read-only. A lock screen
  appears over the window when the license doesn't allow use.
- **Updates**: background check **every launch** (user's choice), via
  `CleanCutPDF.Avalonia/version.json` on GitHub raw `master1`. Shows a non-blocking banner with a
  Download link only (no in-app install yet).
- **Diagnostic logging**: `AppLog` writes daily files in `logs/` (14 days kept). Debug entries
  are in memory unless "Detailed logging" is on. `crash.log` includes recent activity. Avalonia
  binding warnings are bridged into the log; transient "Value is null" ones go to Debug.
  Privacy: log file names and actions only, never client names or field values.
- **Phase 2 (Split & Rename)**:
  - SPLIT HERE detection (text, plus a visual fallback for image-only colored sheets), run in the
    background with progress.
  - Part cards with all 7 field types, autofill, Today/auto-today, currency formatting,
    conditional fields (Payment Method → Check Number), notes, and the Aa title-case button.
  - Export: validation, blank-page removal, Make Client Folder, `_2` unique names, 1.x-format
    export history, all-or-nothing on failure/cancel.
  - Inbox folders, bulk workspace changes, the batch workspace prompt, and session
    save/restore with cached detection.
- **Phase 3**:
  - Rename Only and Quick Split pages.
  - Workspaces & Fields editor: create/rename/delete workspaces, client label, summary, filename
    template with token buttons and live preview, field assignment and order, per-workspace
    default, notes, and the custom field library with every 1.x option.
  - Read-only import of 1.x data (Settings › Import), folder shortcuts, client-name suggestions.
- **Phase 4**:
  - Logs page: grouped by day and client, debounced background search, workspace/date filters,
    sort, export to CSV/TSV/TXT/PDF, Print (HTML), Clear Log to the Recycle Bin.
  - Undo Last Export, which moves files to the **Recycle Bin** (user's choice, not permanent
    delete).
  - Zoom window: fit width, Ctrl+scroll 50–500%.
  - SPLIT HERE sheet generator.
  - **Ctrl+Alt+D debug console**: live log viewer, the user's "admin" shortcut from 1.x.

- **Phase 5**:
  - Color themes: `AppSettings.Accent` (Blue/Green/Pink) on top of `Theme` (System/Light/Dark).
    `ThemeService` swaps one merged `ResourceDictionary` in `Application.Resources` (app brushes
    plus the Fluent `SystemAccentColor` ramp), live, with no rebuild.
  - Font family + size: `AppSettings.FontFamily` ("" = Inter) and `FontSize` (11–24, default 14).
    Resources `AppFontFamily`, `AppFontSize`, and `AppFontSizeSmall/Medium/Large/Header/Brand/
    Title/Icon`; no view has a hard-coded `FontSize` any more. Use those resources (or the
    `section-title` / `page-title` / `note` classes) in new XAML.
  - Keyboard shortcuts: `Core/Shortcuts/ShortcutCatalog` (12 actions, 1.x defaults, normalize,
    validate, clean). Only changes are stored, in `AppSettings.Keybinds` (action id → gesture,
    "" = turned off). `KeybindsViewModel` drives Settings (press-to-capture, conflicts, reset,
    Show Keybinds); `MainWindow` matches key presses and `MainWindowViewModel.RunShortcutAsync`
    runs them. Ctrl+Alt+D is fixed. Refused: keys without Ctrl/Alt (except F-keys) and
    Ctrl+A/C/V/X/Y/Z.
  - Reset Settings: `Core/Services/SettingsReset` (6-character code without 0/O/1/I). Copies
    `settings.json` and `workspaces.json` to `backups/reset-<timestamp>/`, then resets both live.
    Kept: keybinds, hidden client names, `LegacyImportedUtc`, `LastUpdateCheckUtc`, license, history,
    sessions, logs.
  - The 1.x importer also maps the accent, font family, font size (1.x 12 ↔ 2.x 14), and
    `keybinds.json`.

- **Phase 6**:
  - Rule the user asked for: opening the designer and saving without changes must leave the
    form looking exactly like the default, and fields that were not moved must not change.
  - Model: `WorkspaceDefinition.Layout` (`Core/Workspaces/WorkspaceLayout.cs`), null = automatic
    stacked form. Tiles are field key → x/y/width/height on a surface that is always 720 wide and
    stands for the full width of a Part. Only body fields have tiles: header toggles
    (`IsHeaderField`) stay in the Part header (`WorkspaceCatalog.LayoutFieldKeys`). `Sync` runs in
    `Normalize` (every save) and in `Resolve`.
  - Designer: Workspaces › Form layout › Design Layout… (`LayoutDesignerWindow` +
    `LayoutDesignerViewModel`). It is drawn like one Part (header, mock fields). Drag to move,
    drag an edge or corner to resize, Snap to Grid, arrow keys move, Shift+arrows resize,
    Ctrl = 1 px, Back to Automatic. `Result()` is null when the tiles are the stacked default
    (`IsStackedFor`), so the workspace stays on Automatic. Use Automatic Layout… removes a layout.
  - Form: `PartViewModel.IsFreeform`; `Controls/FreeformPanel` places fields with
    `FreeformLayout.Arrange`, which treats the design as rows: a tile of the default height (72)
    gets its field's natural height, a taller tile adds the difference, empty bands keep their
    size, hidden conditional fields collapse. A stacked layout is positioned identically to the
    automatic `StackPanel` (`FreeformPanelTests`).
  - 1.x import: `custom_layout` (freeform `elements`, or the first build's `field_positions`
    grid) is converted by `FreeformLayout.FromLegacy`. A 1.x tile for a header field is dropped.

- **Phase 7 (built and tested as `2.0.0-alpha.6`; not pushed until the user says so)**:
  - Packaging: `packaging/build-installer.ps1` publishes self-contained win-x64 and builds the
    NSIS installer (`packaging/CleanCutPDF.nsi`) into `packaging/out/` (git-ignored).
    `-WriteManifest` writes the SHA-256 and release link into `version.json`. Installs per user
    into `%LOCALAPPDATA%\Programs\CleanCutPDF`, the same folder and uninstall key as 1.x (it
    replaces 1.x in place; user data untouched). Switches: `/S`, `/RELAUNCH`, `/PORTABLE`
    (files only: no shortcuts, registry, or uninstaller), `/D=` last and unquoted. It waits for
    a running `CleanCutPDF.exe` to exit. It writes `install.marker` ("registered"/"portable").
  - In-app update: `Core/Updates/UpdateInstaller` (download to `%TEMP%\CleanCutPDFUpdate`,
    SHA-256 required and verified, then run the installer `/S /RELAUNCH /D=<own folder>` and
    quit). No separate updater program. Only copies with `install.marker` self-update; build
    folders show the Download link. `CLEANCUTPDF_UPDATE_MANIFEST` overrides the manifest URL
    (https, or http on loopback) for rehearsals.
  - 1.x handover: the user asked for this change to `FullApp/pdf_splitter.py` (now 1.10.3; 1.10.2 had a broken upgrade window, see below): when
    1.x is up to date it reads the 2.x manifest and, only if `"legacy_upgrade": true` with an
    .exe link and SHA-256, offers the upgrade, downloads and verifies the installer, runs it, and
    closes. Nothing else in `FullApp/` or the root `version.json` was changed; the user builds
    and releases 1.10.2 themselves.
  - Help page (`HelpViewModel`/`HelpView`), tour (`TutorialViewModel`/`TutorialWindow`, not modal,
    navigates to each step's page; `AppSettings.TutorialSeen`), and a one-time first-start offer
    to import 1.x data (`LegacyImportOffered`). Both flags survive Reset Settings.
  - `packaging/build-macos.sh` builds a .app bundle but has never been run.

- **2.0.0-alpha.7 (fixes from the first week of real use; built and tested, not pushed until the user says so)**:
  - Client name box: the `AutoCompleteBox` gets its names through `AsyncPopulator`
    (`ClientSuggestions.PopulateAsync`). Never bind its `ItemsSource` to a list that the
    client-name setter replaces: that re-entered the box while it committed a pick, and the form
    could keep a different name than the box showed (files without the client name).
    `ClientNameBoxTests` drives the real control with keys and clicks.
  - Suggestions come from the export history only (the user's request), newest first;
    `ClientSuggestions` refreshes on `ExportHistory.Changed`. Export-folder subfolders are not used.
  - `ShellService.OpenFolder` opens the folder itself through the shell after
    `NormalizeFolder`. `explorer.exe "<path>"` shows Documents for paths with forward slashes
    (1.x saved `C:/...`) or commas.
  - `WorkspaceCatalog.Revision` + `Upgrade()`: one-time repairs for saved catalogs (run on load
    and on 1.x import). Revision 1 adds `{revoked}` after `{client}` in Accounting when the toggle
    is assigned but the format lacks it. The Workspaces page shows `FilenameNote` for assigned
    fields that are not in the format (`FieldsMissingFromFilename`).
  - Split & Rename: "Open PDFs" list on the left (`OpenDocuments`, Inbox order) replaces the PDF
    drop-down; after Export or Close PDF the next PDF opens (`DocumentStore.Close(openNext: true)`,
    `NextAfter`). Closing from the Inbox does not advance.
  - Sidebar: `AppSettings.SidebarCollapsed`, the ☰ button, `MainWindowViewModel.IsSidebarCollapsed`.
  - `HexToBrushConverter` returns `BindingOperations.DoNothing` for a blank color (UnsetValue
    cleared the themed button colors).

- **2.0.0-alpha.8 (tester requests; built and tested, not pushed until the user says so)**:
  - Client suggestions: `ClientNameIndex.DefaultLimit` = 25 (1.x showed 3); `AutoCompleteBox`
    `MaxDropDownHeight` 280 in AppStyles, so the list scrolls.
  - Hidden client names: `AppSettings.HiddenClientNames` (name → when hidden, local time; kept by
    Reset Settings). `ClientNameIndex` records each name's last export time; a name hidden before
    its last export shows again. The history log is never edited. Hide from Logs (right-click ›
    Stop Suggesting) or Settings › Client name suggestions (`ClientSuggestions.Hide/Unhide`).
  - Logs: rows are `HistoryEntryRow` (checkbox + right-click `ContextMenu`; commands go through
    `Row.Owner` because a ContextMenu is outside the page's visual tree). Ticked rows make Export
    and Print use only those (`LogsViewModel.Chosen`). `IDialogService.CopyTextAsync` puts text on
    the clipboard. 1.x-style Copy was greyed because `SelectableTextBlock` only copies a selection.
  - Date fields: `Controls/CalendarButton` (📅, a Flyout with month "01 January" and year
    ComboBoxes above an Avalonia `Calendar`, whose own arrows still work) bound to
    `TextFieldViewModel.PickedDate`. The Logs date filters use `DateFilterBox` (text + button).
  - Rename Only refill: `Core/Naming/FilenameRecognizer` runs when a PDF is added. Export history
    first (same file name, newest; `Fields:` labels mapped back to keys, booleans → "true"), then
    the filename formats: a backtracking match of the template (dates/amounts must parse, on/off
    fields only match their label, free text ends at the next separator), `agency_description`
    split on known agencies, and only readings whose `Render(BuildTokens(...))` equals the name.
    Without a known client it needs a date or amount plus one more value. `name_2` is tried
    without `_2` first. The note above the form says where the values came from.
  - `System.Security.Cryptography.Pkcs` 10.0.13 is pinned in Core: PDFsharp 6.2.4 brought in
    8.0.1, which got NuGet advisories (NU1902/NU1903) and broke the 0-warning build. PDFsharp is
    only used by the tests now (`TestPdf.cs`); moving it to the test project is a possible cleanup.

- **2.0.2 (built and tested, not pushed until the user says so)**: default font is Corbel for text and headings (tester
  request; Comic Neue headings and `AppDisplayFontFamily` are gone). Corbel is Microsoft's, so it is never bundled:
  `ThemeService.DefaultFontName` falls back to Inter where it is missing. `FontFeatures="+lnum"` on every window gives
  full-height digits. New icon, drawn by `packaging/make-icon.py` (1.x keeps its own). Feedback replies: `Core/Feedback/FeedbackReplies` (`feedback-replies.json`: a random secret per
  data folder and the received replies; only the secret's hash goes with feedback, no license or computer name), server
  `FeedbackBox.ReplyAsync`, `GET /api/feedback/replies`; unread ones show a banner in `MainWindow`. The server has to run
  this version too. Use the `section-title` class for card headings, not hand-set sizes.
- **2.0.1 (built and tested, not pushed until the user says so)**: license check at every start and hourly
  (`LicenseService.RecheckInterval`), so a renamed license shows in the title bar. Replace Key on the admin page works for
  every license; `licenses.json` gets `"replaced": {old hash: new hash}` and the app follows it in `VerifyOnlineAsync`
  (never in `ActivateAsync`: an old key cannot be entered). `PreviousKeyHash` covers GitHub's cached older list.
- **2.0.0 (released 2026-12-30; out of preview; built and tested, not pushed until the user says so)**:
  - Blank pages: `BlankPageDetector` renders in color and also drops blank *colored* pages (the back of a
    pink SPLIT HERE sheet). A Part that would become empty keeps its pages.
  - `Views/FolderShortcutBar` (one shared `FolderShortcutsViewModel`) is on Inbox, Split & Rename, Rename Only,
    and Quick Split, with or without an open PDF.
  - `YYYY-MM-DD` date format. Each Part shows its file name (`PartViewModel.FileNamePreview`).
  - `Controls/ClientNameBox`: puts the cursor back in the box after a mouse pick.
  - `DocumentStore._openWhenReady`: opens a PDF that was still loading when the one before it was finished.
  - Look: warm palettes in `ThemeService`, bundled fonts in `Assets/Fonts` (Caladea, Comic Neue; only
    choices in Settings since 2.0.2). A missing saved font falls back to the default.
  - Workspace sharing: `Core/Workspaces/WorkspaceSharing` (`.ccworkspace` JSON: workspaces and the fields they
    use). Import asks about same names (keep both / replace) and about fields set up differently (keep mine / use
    the file's); labels, defaults, required, and autofill become per-workspace overrides so other workspaces do
    not change; a custom field of another type gets a new key. Backup in `backups/workspaces-*.json`. Import… and
    Export… on the Workspaces page, or drop the file on the window.
  - Server (`server/CleanCutPDF.Server`, ASP.NET Core, see `server/README.md`; not in the installer): license
    requests, feedback with attachments, and the admin site `/admin/`. Keys are stored only as SHA-256 in
    `licenses.json` (local test list by default, or GitHub with a token from `CLEANCUT_GITHUB_TOKEN`); the
    requester's copy is RSA-encrypted to the app's own key. At the user's request the admin page can show keys again:
    `KeyVault` (`keys.json`, encrypted with DPAPI, removed on revoke/replace) and Rename / Add Key on Licenses. Never put that token in the app or the repo.
  - The server runs on the user's laptop only while `server/Start Server.cmd` is open (`start-server.ps1`: Tailscale
    Funnel on the laptop only; users need nothing). `AdminOnThisComputerOnly` (default) makes `/admin` 404 through the
    public address. The app keeps feedback in `outbox/` (`FeedbackOutbox`) and unsent license requests in
    `license-request.json`, asks `GET /api/alive`, and sends when the server is on. An error without a `code` is
    from the tunnel, not our server (`ServerException.TryLater`): never treat it as a real answer.
  - App side: `LicenseRequestClient` (separate from `LicenseService`), `FeedbackClient`, `ServerConnection`. Both
    are hidden while `<CleanCutServerUrl>` in `Directory.Build.props` is blank (set
    on 2026-12-30 to the laptop's Tailscale address; renaming the laptop there breaks it). `CLEANCUTPDF_SERVER` overrides it; `CLEANCUTPDF_LICENSE_LIST` works in debug builds only.
  - License end dates without zeros (`2027-3-31`) are now read; before, they meant "never expires".

Tests: `Core.Tests` (269) + `App.Tests` (73) + `Server.Tests` (45), all passing. `App.Tests` runs one test at a
time (Avalonia has one UI thread per process); `TestHost` runs the whole app on a throwaway folder, and
`CLEANCUTPDF_TEST_SHOTS=<folder>` saves screenshots of every page.
`App.Tests` has `Avalonia.Headless` (plain package; `Avalonia.Headless.XUnit` 12 needs xunit v3):
`HeadlessApp.RunAsync` runs a test body on a windowless UI thread with real controls and input.

### Remaining

- All seven phases are built. Left: code signing (installers are unsigned), and a real macOS build.

## Repository layout (2.x)

```
CleanCutPDF.Avalonia/
  CleanCutPDF.sln, Directory.Build.props (version), Directory.Packages.props (central NuGet versions),
  global.json, version.json (2.x update manifest), README.md, docs/FEATURE_INVENTORY.md
  src/CleanCutPDF.Core/          UI-free logic (no Avalonia references)
    AppInfo.cs                   version (from InformationalVersion), product name
    Diagnostics/AppLog.cs        background file logger, Recent(), EntryWritten event
    Infrastructure/              AppPaths (data dir; CLEANCUTPDF_DATA_DIR override), AtomicFile,
                                 CrashLog, RemoteEndpoints, RecycleBin (SHFileOperation / ~/.Trash)
    Models/                      AppSettings (+FolderShortcut), FileSignature, PageAnalysis, RenderedPage
    Pdf/                         PdfiumNative (P/Invoke), PdfWorkerThread, PdfiumRuntime (ONE shared
                                 PDF thread), PdfEngine (open/render/text/analyze/extract pages/
                                 create documents), PagePreviewCache/Service, SplitDetector,
                                 BlankPageDetector, PdfLayout (+SplitHereTemplate)
    Naming/                      DateFieldFormat, CurrencyFormat, NameCasing, AgencyCodes,
                                 FilenameBuilder (tokens, template, sanitize), PartValues, FieldRules
    Workspaces/                  FieldDefinition, WorkspaceCatalog (1.x defaults), WorkspaceStore
                                 (workspaces.json), WorkspaceEditing (add/rename/delete/merge…)
    Export/                      ExportService (+ExportValidator, ExportHistory), RenameAndQuickSplit
                                 (RenameService, QuickSplitService, ClientNameIndex)
    History/HistoryLog.cs        parse/filter/group/export history, ExportUndo
    Sessions/SessionStore.cs     sessions.json (documents, folders, values per workspace)
    Licensing/, Updates/         LicenseService, UpdateService, AppVersion
    Shortcuts/ShortcutCatalog.cs rebindable actions, 1.x defaults, gesture rules
    Services/                    SettingsService (JSON, debounced atomic saves), LegacyDataLocator,
                                 LegacyImporter (read-only 1.x import), ShellService, SettingsReset
  src/CleanCutPDF.App/           Avalonia 12 UI, MVVM (CommunityToolkit.Mvvm partial properties)
    App.axaml(.cs)               DI registrations, global field/Part DataTemplates, shutdown
                                 (window close is held while saves finish asynchronously)
    Services/                    DocumentStore (open PDFs, folders, detection queue, sessions),
                                 DialogService, ActivityService (status bar), ThemeService,
                                 NavigationService, ToolsService (zoom, template, undo, debug
                                 console), ClientSuggestions, AvaloniaLogBridge, AppLifetimeService
    ViewModels/ (+Editor/)       one VM per page; Editor/WorkspaceFormViewModel is shared by
                                 Split & Rename and Rename Only
    Views/, Controls/, Styles/AppStyles.axaml
  tests/CleanCutPDF.Core.Tests/  xUnit; RawPdf writes exact test PDFs; FakeHttpHandler, FakeClock,
                                 FakeRecycleBin
  tests/CleanCutPDF.App.Tests/   view-model tests (form, autofill, conditions)
```

User data for 2.x: `~/.cleancutpdf-next/`, containing `settings.json`, `workspaces.json`,
`sessions.json`, `export-history.log`, `license.json`, `update-cache.json`, `logs/`, and
`crash.log`.

## Key design decisions

- **PDFium directly** (bblanchon.PDFium.Win32/.macOS) for rendering, text, page analysis,
  splitting (`FPDF_ImportPagesByIndex` + `SaveAsCopy`), and creating PDFs (standard fonts).
  PDFtoImage was rejected because it needs SkiaSharp 4 and Avalonia 12 uses SkiaSharp 3.
  PDFium is not thread-safe, so **one process-wide worker thread** (`PdfiumRuntime`) with
  High/Low priority queues handles everything. Files are read into memory, so they are never
  locked.
- Everything slow is async and cancellable. Detection runs at Low priority so previews stay
  instant, and the document being viewed jumps the detection queue.
- Ported rules match 1.x exactly; this was verified by running the original Python functions
  (extracted with `ast`) side by side. **Intentional differences**:
  - The title-case "Mac" rule was dropped (1.x turned "Machado" into "MacHado").
  - Warnings appear inside the window instead of as popups.
  - If every page of a Part looks blank, all pages are kept.
  - Exports are all-or-nothing.
  - Quick Split asks for a folder when no export folder is set.
  - Rename Only writes history lines.
  - Undo and Clear Log use the Recycle Bin.
  - History export uses the current filters.
  - The filename editor is a text box with token buttons (1.x was drag-and-drop).
  - Custom layouts: 1.x mapped the used tile area onto the Part and scaled heights with the
    width, so tiles could paint over each other, and made header toggles into tiles. 2.x
    stretches only horizontally, sizes rows by their content, and keeps header toggles in
    the header. Imported 1.x layouts are re-fitted to the 720 surface (96 px rows become
    72 px, edges snapped when snap was on).
  - The 1.x debug console's developer stress tests were not carried over.
- Export-history line format is identical to 1.x `full.log` lines, so old and new history read the same.
- Booleans in part values are stored as `"true"`/`"false"` strings.

## Building and testing

- Build: `dotnet build CleanCutPDF.sln` (from `CleanCutPDF.Avalonia/`). Test: `dotnet test CleanCutPDF.sln`.
- If Visual Studio's running copy locks `bin/`, build the app to the scratch folder:
  `dotnet build src/CleanCutPDF.App -o <scratchpad>/appbuild`, then run `<scratchpad>/appbuild/CleanCutPDF.exe`.
- Run against a throwaway profile: set `CLEANCUTPDF_DATA_DIR=<scratch folder>`. Before testing
  exports, make sure that profile's `export_folder` is a scratch folder; the 1.x import sets it
  to the user's real `Downloads\Processed Client Files`.
- PDFs passed on the command line are imported into the Inbox (handy for tests).
- To build and test without touching `bin/` at all, add `--artifacts-path <scratchpad>/art` to
  `dotnet build` / `dotnet test`; the app is then `<scratchpad>/art/bin/CleanCutPDF.App/debug/CleanCutPDF.exe`.
- A screenshot of the test window without bringing it forward: `PrintWindow(hwnd, dc, 2)`. UIA
  `Invoke`, `SelectionItem.Select`, and `WindowPattern.Close` also work while it is minimized.
- UI testing was done with PowerShell UI Automation scripts kept in the session scratchpad:
  `ui.ps1` (select list items, set text, invoke buttons, choose combo items), `shot.ps1`
  (screenshot one window), and `typepath.ps1` (type a path into a file dialog). File dialogs
  don't expose the file-name box via UIA, so type the path with the keyboard (Alt+N).
  - Accessible names: list items use the VM's `ToString()`, inputs use
    `AutomationProperties.Name`, and the zoom buttons are named "Zoom in" / "Zoom out".
  - Lists are virtualized, so off-screen rows can't be found until scrolled to.
  - Owned windows (dialogs, zoom, console) appear under the main window in the UIA tree.

## Environment gotchas (Windows, Git Bash + PowerShell 5.1)

- Never run `python -` or a bare `python` from the Bash tool (it waits on stdin forever); pass a
  script file and add `< /dev/null`.
- **Bash heredocs mangle escapes**: `\n` inside python/C# strings becomes a real newline, and
  apostrophes in comments can break parsing. Write edit scripts to files with the Write tool
  (scratchpad), then run them with `C:/Users/Ethan/IdeaProjects/CleanCutPDF/.venv/Scripts/python.exe <file>`.
- **PowerShell `Get-Content`/`Set-Content` corrupts UTF-8** (emoji/arrows became mojibake once).
  Don't edit source files through PowerShell; use the Write/Edit tools or Python with
  `encoding='utf-8'`.
- Some files are CRLF (`SettingsView.axaml`, `README.md`). Edit scripts should detect and
  preserve line endings.
- Python is in `.venv` at the repo root (it has PyMuPDF, PyPDF2, and Pillow, useful for checking
  parity with 1.x).

- **Fluent theme dictionaries**: Fluent's light brushes resolve resources under the `Default`
  theme key, not `Light`. A runtime `ThemeDictionaries` override keyed `Light` reaches the app's
  own brushes but not built-in controls (check boxes and selection stayed blue). Key the light
  dictionary `ThemeVariant.Default`.
- UI test helper: `ui.ps1` was rewritten in the Phase 5 session scratchpad (actions: windows,
  shot, nav, invoke, focus, combo, settext, keys, focused, names, select, rect, drag; `drag`
  moves the real mouse, and screen pixels are 1.25x app pixels on this display). `keys` refuses
  to send unless the test app is the foreground window: Windows will not bring it forward while
  the user is working in another window, and unguarded keys once went to the user's window.
  When that happens, test through view-models/panels in `App.Tests` and say so. UIA `Invoke` does not move
  keyboard focus, so call `focus` first when the next step sends keys. The `keys` action and
  any clipboard test overwrite the user's clipboard.

## Loose ends to mention or ask about

- 1.x popups must be plain `tk.Toplevel` with `tk`/`ttk` widgets. `ctk.CTkToplevel` and
  `ctk.CTkProgressBar` fail with the user's Pink theme files (no theme entry, KeyError) and a
  CTkToplevel switches the process DPI mode, leaving the TkinterDnD root 85% transparent. That
  broke the 2.x upgrade in 1.10.2. Test 1.x UI changes with the session's `upgrade_harness.py`
  approach (TkinterDnD root + the user's theme file) before a release.
- The root `README.md` now describes CleanCutPDF 2; update its "Latest Version" and example
  installer name with each release.

- Never run the 2.x installer on this computer without `/PORTABLE` and a scratch `/D=`: a normal
  install would replace the user's production 1.x (same folder, shortcuts, and uninstall key).
  The registered (non-portable) install path has therefore not been run here.

- Importing 1.x data into a test profile brings the user's real open PDFs (client files) into
  that profile's Inbox and sets its export folder to the real one. Don't open or export them.

- **`Passkeys.txt` (plaintext license keys) is tracked and public on GitHub.** The user was told to replace those
  keys. Never print, commit, or stage it.
- Release order: create the GitHub release with the installer first, then push `version.json`. Rebuilding the
  installer changes its SHA-256, so always finish with `build-installer.ps1 -WriteManifest`.
- The user's 1.x Accounting filename template is `{client}{revoked}_{agency_description}` (no
  underscore after `{client}`). Flagged as possibly unintended, and not changed.
- Avalonia 12 API notes: `DragEventArgs.DataTransfer.TryGetFiles()`; clipboard
  `using Avalonia.Input.Platform` → `SetTextAsync` extension; `PlaceholderText` replaces the
  obsolete `Watermark`; Window `CanMinimize`/`CanMaximize` exist.
