using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Logging;
using CleanCutPDF.App.Services;
using CleanCutPDF.App.ViewModels;
using CleanCutPDF.Core.Export;

namespace CleanCutPDF.App.Tests;

/// <summary>Collects Avalonia warnings about the client-name box (the log line the user reported came from here).</summary>
internal sealed class ClientBoxWarnings : ILogSink, IDisposable
{
    private readonly ILogSink? _previous = Logger.Sink;

    public ClientBoxWarnings() => Logger.Sink = this;

    public List<string> Lines { get; } = [];

    public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] values)
    {
        var line = $"{area}: {messageTemplate} {string.Join(" ", values)} ({source?.GetType().Name})";
        if (line.Contains("AutoCompleteBox") || line.Contains("ClientName"))
        {
            Lines.Add(line);
        }
    }

    public void Dispose() => Logger.Sink = _previous;
}

/// <summary>
/// The client-name box on the real Split &amp; Rename and Rename Only pages: what it shows,
/// what the document holds, the file name preview, and the exported file must always agree.
/// </summary>
public sealed class ClientNamePagesTests
{
    private static readonly string[] Known = ["Smith", "Smith John", "Smith John Trust", "Asmar Inc", "Garcia Maria"];

    private static async Task<TestHost> HostAsync()
    {
        var host = new TestHost(prepare: data => File.WriteAllLines(Path.Combine(data, "export-history.log"),
            Known.Select(name => $"[2026-10-01 09:00:00] Workspace: Accounting | Client: {name} | File: a.pdf")));
        await host.Get<ClientSuggestions>().RefreshAsync();
        return host;
    }

    private static void Pick(TestHost host, string how)
    {
        switch (how.Split(':'))
        {
            case ["mouse", var index]:
                TestHost.Click(TestHost.Suggestions(host.ClientBox)[int.Parse(index)]);
                break;
            case ["keys", var count, var commit]:
                for (var i = 0; i < int.Parse(count); i++)
                {
                    host.Press(PhysicalKey.ArrowDown);
                }

                host.Press(commit == "tab" ? PhysicalKey.Tab : PhysicalKey.Enter);
                break;
        }
    }

    [Theory]
    [InlineData("mouse:1", "Smith John")]
    [InlineData("mouse:3", "Asmar Inc")]
    [InlineData("keys:2:enter", "Smith John")]
    [InlineData("keys:3:tab", "Smith John Trust")]
    public Task Split_and_Rename_uses_the_picked_name_everywhere(string how, string expected) => HeadlessApp.RunAsync(async () =>
    {
        using var warnings = new ClientBoxWarnings();
        using var host = await HostAsync();
        var documents = await host.OpenAsync(host.Scan("a", 1, 2), host.Scan("b", 1));
        host.Get<DocumentStore>().ActiveDocument = documents[0];
        host.Show(AppPage.SplitRename);
        var page = host.Get<SplitRenameViewModel>();

        host.ClientBox.Focus();
        host.Type("sm");
        Pick(host, how);

        void Agree(string name)
        {
            Assert.Equal(name, host.ClientBox.Text);
            Assert.Equal(name, page.ClientName);
            Assert.Equal(name, documents[0].ClientName);
            // The file name uses the name in title case, as the export does.
            Assert.All(page.Parts, part => Assert.StartsWith(name + "_", part.FileNamePreview, StringComparison.OrdinalIgnoreCase));
            Assert.All(page.Parts, part => Assert.Contains(host.All<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == "Saves as: " + part.FileNamePreview));
        }

        Agree(expected);

        // Typing after picking goes on from the picked name.
        if (how.EndsWith("tab"))
        {
            host.All<TextBox>().First(t => t.Text == expected).Focus();
            host.Press(PhysicalKey.ArrowRight); // Tab left the box; coming back selects the text.
        }

        host.Type("s");
        Agree(expected + "s");
        host.Press(PhysicalKey.Backspace);
        Agree(expected);

        // Another PDF shows its own name, not this one, and this one is still there on the way back.
        page.SwitcherSelection = documents[1];
        TestHost.Settle();
        Assert.Equal("", host.ClientBox.Text ?? "");
        Assert.Equal("", documents[1].ClientName);
        Assert.False(host.ClientBox.IsDropDownOpen);
        page.SwitcherSelection = documents[0];
        TestHost.Settle();
        Agree(expected);

        var previews = page.Parts.Select(p => p.FileNamePreview).ToList();
        await page.ExportCommand.ExecuteAsync(null);

        var exported = Directory.GetFiles(Path.Combine(host.ExportFolder, expected)).Select(Path.GetFileName).ToHashSet();
        // Both Parts have the same values, so the second file gets _2.
        Assert.Equal(new HashSet<string?> { previews[0], previews[1].Replace(".pdf", "_2.pdf") }, exported);
        Assert.Empty(warnings.Lines);
    });

    [Theory]
    [InlineData("mouse:1", "Smith John")]
    [InlineData("keys:1:enter", "Smith")]
    public Task Rename_Only_uses_the_picked_name_everywhere(string how, string expected) => HeadlessApp.RunAsync(async () =>
    {
        using var warnings = new ClientBoxWarnings();
        using var host = await HostAsync();
        host.Show(AppPage.RenameOnly);
        var page = host.Get<RenameOnlyViewModel>();
        await page.AddFilesAsync([host.Scan("first", 1), host.Scan("second", 1)]);
        TestHost.Settle();
        var (first, second) = (page.Files[0], page.Files[1]);

        host.ClientBox.Focus();
        host.Type("sm");
        Pick(host, how);

        Assert.Equal(expected, host.ClientBox.Text);
        Assert.Equal(expected, page.ClientName);
        Assert.Equal(expected, first.ClientName);
        Assert.StartsWith($"Will be saved as: {expected}_", page.ProposedName);

        page.SelectedFile = second;
        TestHost.Settle();
        Assert.Equal("", host.ClientBox.Text ?? "");
        Assert.Equal("", second.ClientName);
        Assert.DoesNotContain(expected, page.ProposedName);
        page.SelectedFile = first;
        TestHost.Settle();
        Assert.Equal(expected, host.ClientBox.Text);

        await page.RenameCommand.ExecuteAsync(null);
        Assert.StartsWith(expected + "_", Path.GetFileName(Assert.Single(Directory.GetFiles(host.ExportFolder))));
        Assert.Empty(warnings.Lines);
    });

    /// <summary>
    /// Other things change while the list is open: the history refreshes, the list narrows under the
    /// highlighted row, the PDF changes. None of it may raise "Index was out of range" or mix up names.
    /// </summary>
    [Fact]
    public Task The_box_survives_changes_while_its_list_is_open() => HeadlessApp.RunAsync(async () =>
    {
        using var warnings = new ClientBoxWarnings();
        using var host = await HostAsync();
        var documents = await host.OpenAsync(host.Scan("a", 1), host.Scan("b", 1));
        documents[1].ClientName = "Garcia Maria";
        var store = host.Get<DocumentStore>();
        store.ActiveDocument = documents[0];
        host.Show(AppPage.SplitRename);
        var page = host.Get<SplitRenameViewModel>();

        for (var round = 0; round < 5; round++)
        {
            host.ClientBox.Focus();
            host.Press(PhysicalKey.A, RawInputModifiers.Control);
            host.Type("sm");
            Assert.True(host.ClientBox.IsDropDownOpen);
            host.Press(PhysicalKey.ArrowDown);
            host.Press(PhysicalKey.ArrowDown);

            // An export elsewhere adds a name while a suggestion is highlighted.
            await host.Get<ExportHistory>().AppendAsync(
                [$"[2026-10-0{round + 2} 09:00:00] Workspace: Accounting | Client: Smyth {round} | File: a.pdf"]);
            await host.Get<ClientSuggestions>().RefreshAsync();
            TestHost.Settle();

            host.Press(PhysicalKey.A, RawInputModifiers.Control);
            host.Type("smith john t");
            host.Press(PhysicalKey.ArrowDown);
            Assert.Equal(host.ClientBox.Text, page.ClientName);

            store.ActiveDocument = documents[1];
            TestHost.Settle();
            Assert.Equal("Garcia Maria", host.ClientBox.Text);
            Assert.Equal("Garcia Maria", page.ClientName);
            Assert.StartsWith("Garcia Maria_", page.Parts[0].FileNamePreview);

            store.ActiveDocument = documents[0];
            TestHost.Settle();
            Assert.Equal(documents[0].ClientName, host.ClientBox.Text);
            Assert.StartsWith("Smith John T", documents[0].ClientName, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("Garcia Maria", documents[1].ClientName);
        Assert.Empty(warnings.Lines);
    });

    [Fact]
    public Task The_Revoked_switch_shows_in_the_file_name_right_away() => HeadlessApp.RunAsync(async () =>
    {
        using var host = await HostAsync();
        var documents = await host.OpenAsync(host.Scan("a", 1, 1));
        documents[0].ClientName = "client name";
        host.Get<DocumentStore>().ActiveDocument = documents[0];
        host.Show(AppPage.SplitRename);
        var part = host.Get<SplitRenameViewModel>().Parts[0];
        part.Field("agency")!.Value = "F";
        part.Field("date")!.Value = "8/5/2026";
        TestHost.Settle();
        Assert.Equal("Client Name_FTB POA_8-05-2026.pdf", part.FileNamePreview);

        var toggle = host.All<ToggleSwitch>().First(t => t.IsEffectivelyVisible);
        TestHost.Click(toggle);

        Assert.True(toggle.IsChecked);
        Assert.Equal("Client Name_Revoked_FTB POA_8-05-2026.pdf", part.FileNamePreview);
        host.Shot("split-rename");
        part.Field("date")!.Value = "13/45/2026";
        Assert.Contains("valid date", part.FileNamePreview);
    });
}
