using System.Text.Json;
using CleanCutPDF.Core.Diagnostics;
using CleanCutPDF.Core.Export;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;
using CleanCutPDF.Core.Models;
using CleanCutPDF.Core.Naming;
using CleanCutPDF.Core.Pdf;
using CleanCutPDF.Core.Services;
using CleanCutPDF.Core.Updates;
using CleanCutPDF.Core.Workspaces;

namespace CleanCutPDF.Core.Tests;

/// <summary>Requests for 2.0.0: colored blank backs, YYYY-MM-DD, license end dates, version numbers.</summary>
public sealed class Release200Tests : IAsyncDisposable
{
    private const string Pink = "1 0.804 0.843 rg 0 0 612 792 re f ";

    /// <summary>
    /// The back of a scanned pink SPLIT HERE sheet, with what a real scan has: the front's letters
    /// showing through faintly, dust, dark flecks along the edge, and slightly uneven lighting.
    /// </summary>
    private const string PinkBack = Pink +
        "0.99 0.77 0.82 rg 0 0 612 200 re f 0.985 0.79 0.82 rg 180 385 250 34 re f " +
        "0.2 0.2 0.2 rg 170 768 1.5 1.5 re f 288 383 1.5 1.5 re f 330 600 1 1 re f 610 350 2 5 re f 610 170 2 5 re f 610 500 2 9 re f";

    private readonly TempDirectory _temp = new();
    private readonly PdfiumEngine _engine = new();
    private readonly AppPaths _paths;
    private readonly AppLog _log;

    public Release200Tests()
    {
        _paths = new AppPaths(Path.Combine(_temp.Path, "data"), Path.Combine(_temp.Path, "legacy"));
        _log = new AppLog(_paths);
    }

    [Theory]
    [InlineData("white", "", true)]
    [InlineData("pink back of a separator", PinkBack, true)]
    [InlineData("yellow", "1 0.9 0.3 rg 0 0 612 792 re f", true)]
    [InlineData("pale pink", "1 0.88 0.9 rg 0 0 612 792 re f", true)]
    [InlineData("green", "0.6 0.95 0.6 rg 0 0 612 792 re f", true)]
    [InlineData("colored separator front", RawPdf.ColoredSeparatorWithoutText, false)]
    [InlineData("white page with a drawing", RawPdf.SmallBox, false)]
    [InlineData("pink page with a text layer", Pink + "0 0 0 rg BT /F1 12 Tf 72 700 Td (Receipt) Tj ET", false)]
    [InlineData("pink page with a small logo", Pink + "0.1 0.2 0.6 rg 500 720 40 30 re f", false)]
    [InlineData("pink page with a pale panel", Pink + "1 1 1 rg 72 300 300 200 re f", false)]
    [InlineData("pink page with one scanned line of writing",
        Pink + "0 0 0 rg 72 700 4 9 re f 80 700 4 9 re f 88 700 4 9 re f 96 700 4 9 re f 104 700 4 9 re f 112 700 4 9 re f 120 700 4 9 re f", false)]
    [InlineData("pink ruled form", Pink + "0.3 0.3 0.3 rg 40 100 530 1.5 re f 40 200 530 1.5 re f 40 300 530 1.5 re f 40 400 530 1.5 re f 40 500 530 1.5 re f", false)]
    [InlineData("half pink, half white", "1 0.804 0.843 rg 0 0 612 396 re f", false)]
    [InlineData("black page", "0 0 0 rg 0 0 612 792 re f", false)]
    public async Task Blank_pages_of_any_paper_color(string what, string content, bool blank)
    {
        var path = RawPdf.Write(_temp.Path, "page.pdf", content);
        Assert.True(blank == await new BlankPageDetector(_engine).IsBlankAsync(path, 0), what);
    }

    [Fact]
    public async Task A_colored_page_with_an_annotation_is_kept()
    {
        var path = RawPdf.Write(_temp.Path, "note.pdf", PinkBack);
        var pdf = await File.ReadAllTextAsync(path);
        // Same length, so the file's offsets stay right: /Resources is replaced by an inline annotation.
        var resources = "/Resources << /Font << /F1 3 0 R >> >>";
        Assert.Contains(resources, pdf);
        await File.WriteAllTextAsync(path, pdf.Replace(resources, "/Annots [<</Subtype/Text/Rect[9 9 9 9]>>]".PadRight(resources.Length)[..resources.Length]));
        await using var copy = File.OpenRead(path);

        Assert.Equal(1, (await _engine.AnalyzePageAsync(path, 0, PdfWorkPriority.High)).AnnotationCount);
        Assert.False(await new BlankPageDetector(_engine).IsBlankAsync(path, 0));
    }

    /// <summary>1 [2 separator] [3 its pink back] 4 [5 blank] 6 [7 separator] [8 only a pink back]</summary>
    private string DuplexScan() => RawPdf.Write(_temp.Path, "duplex.pdf",
        RawPdf.Text("First document"), RawPdf.ColoredSeparatorWithoutText, PinkBack,
        RawPdf.Text("Second document page 1"), RawPdf.Blank, RawPdf.Text("Second document page 2"),
        RawPdf.Text("SPLIT HERE", 48, 150, 400), PinkBack);

    [Fact]
    public async Task Export_and_Quick_Split_leave_out_the_back_of_a_separator_and_report_its_page()
    {
        var path = DuplexScan();
        var ranges = (await new SplitDetector(_engine).DetectAsync(path)).Ranges;
        Assert.Equal("1-1,3-6,8-8", string.Join(",", ranges));

        var workspace = WorkspaceCatalog.CreateDefault().Resolve("Accounting");
        var result = await new ExportService(_engine, new ExportHistory(_paths), _log).ExportAsync(new ExportRequest(path, workspace,
            "Smith", ranges.Select(r => new PartInput(r, new PartValues())).ToList(), Path.Combine(_temp.Path, "out"), false, true));
        Assert.Equal([3, 5], result.Files[1].SkippedPages);
        Assert.Equal(2, (await _engine.OpenAsync(result.Files[1].Path)).PageCount);
        Assert.Contains("Second document page 1", await _engine.ExtractPageTextAsync(result.Files[1].Path, 0));
        Assert.Contains("Skipped: [3, 5]", result.HistoryLines[1]);

        // A Part with nothing else in it is never emptied.
        Assert.Empty(result.Files[2].SkippedPages);
        Assert.Contains("Skipped: None", result.HistoryLines[2]);

        var quick = await new QuickSplitService(_engine, _log).SplitAsync(path, _temp.Path, QuickSplitOrders.PartOnly, true);
        Assert.Equal([3, 5], quick.Files[1].SkippedPages);
        Assert.Empty(quick.Files[2].SkippedPages);
    }

    // ───── YYYY-MM-DD ─────

    [Fact]
    public async Task Iso_dates_work_from_the_field_to_the_file_name()
    {
        const string iso = "YYYY-MM-DD";
        Assert.Contains(iso, FieldDefinition.DateFormats);
        var store = new WorkspaceStore(_paths);
        store.Catalog.Fields["date"].DateFormat = iso;
        store.Catalog.Fields["date"].AutoToday = true;
        await store.SaveAsync();
        var again = new WorkspaceStore(_paths);
        await again.LoadAsync();
        var workspace = again.Catalog.Resolve("Accounting");
        var field = workspace.Field("date")!;
        Assert.Equal(iso, field.DateFormat);
        Assert.Equal("2026-08-05", FieldRules.InitialValue(field, new DateOnly(2026, 8, 5)));

        foreach (var typed in new[] { "2026-08-05", "8/5/2026", "080526", "2026.8.5" })
        {
            var values = new PartValues { ["revoked"] = "true", ["agency"] = "F", ["description"] = "POA", ["date"] = typed };
            Assert.Equal("Client Name_Revoked_FTB POA_2026-08-05",
                FilenameBuilder.Render(workspace.FilenameTemplate, FilenameBuilder.BuildTokens(workspace, "Client Name", values)));
            Assert.True(ExportValidator.Check(workspace, [new PartInput(new PageRange(0, 0), values)], new DateOnly(2026, 8, 5)).CanExport);
        }

        Assert.False(DateFieldFormat.TryParse("2026-13-05", out _));
        Assert.False(DateFieldFormat.TryParse("2026-02-30", out _));
    }

    [Fact]
    public async Task Iso_dates_survive_the_1x_import()
    {
        Directory.CreateDirectory(_paths.LegacyDataDirectory);
        await File.WriteAllTextAsync(Path.Combine(_paths.LegacyDataDirectory, "settings.json"), """
        {
          "custom_fields": {"filed": {"label": "Filed", "type": "date", "date_format": "YYYY-MM-DD"}},
          "workspaces": {"Accounting": {"filename_template": "{client}_{filed}", "field_keys": ["filed"], "permanent": true}}
        }
        """);
        var import = await new LegacyImporter(_paths).ReadAsync();
        Assert.Equal("YYYY-MM-DD", import.Catalog!.Resolve("Accounting").Field("filed")!.DateFormat);
    }

    // ───── Licenses ─────

    [Theory]
    [InlineData("2027-3-31", "2027-03-31", LicenseCheckOutcome.Verified)]
    [InlineData("2027-3-31", "2027-04-01", LicenseCheckOutcome.Expired)]
    [InlineData("2027-03-31", "2027-04-01", LicenseCheckOutcome.Expired)]
    public async Task An_end_date_typed_without_zeros_is_enforced(string expires, string today, LicenseCheckOutcome expected)
    {
        var http = new FakeHttpHandler();
        http.Respond(RemoteEndpoints.LicenseList, JsonSerializer.Serialize(new
        {
            licenses = new Dictionary<string, object> { [LicenseService.HashKey("KEY")] = new { company = "Test", expires } }
        }));
        var service = new LicenseService(new HttpClient(http), _paths, new CrashLog(_paths), new FakeClock(DateTimeOffset.Parse(today + "T12:00:00Z")));
        await service.LoadAsync();
        Assert.Equal(expected, (await service.ActivateAsync("KEY")).Outcome);
    }

    // ───── Version ─────

    [Fact]
    public void The_version_is_major_minor_patch_and_newer_than_every_alpha()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppInfo.Version);
        Assert.True(AppVersion.Parse(AppInfo.Version) > AppVersion.Parse("2.0.0-alpha.8"));
        Assert.True(AppVersion.Parse("2.0.1") > AppVersion.Parse("2.0.0"));
        Assert.True(AppVersion.Parse("2.10.0") > AppVersion.Parse("2.9.9"));
    }

    // ───── Opening folders ─────

    [Theory]
    [InlineData(@"C:\Users\Ethan\Documents\Files to be Processed")]
    [InlineData(@"C:\Users\Ethan\Documents\Client, Smith")]
    [InlineData(@"C:\Users\Ethan\Documents\Tax Files (2026)")]
    [InlineData(@"C:\Users\Ethan\Documents\O'Brien & Sons\")]
    [InlineData("C:/Users/Ethan/Documents/Client, Smith/")]
    public void Folder_paths_reach_the_shell_exactly(string path) =>
        Assert.Equal(path.Replace('/', '\\').TrimEnd('\\') + "\\", ShellService.NormalizeFolder(path));

    public async ValueTask DisposeAsync()
    {
        _engine.Dispose();
        await _log.DisposeAsync();
        _temp.Dispose();
    }
}
