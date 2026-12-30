using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using CleanCutPDF.App.Services;
using CleanCutPDF.App.ViewModels;
using CleanCutPDF.App.ViewModels.Editor;
using CleanCutPDF.App.Views;
using CleanCutPDF.Core.Models;
using CleanCutPDF.Core.Services;

namespace CleanCutPDF.App.Tests;

/// <summary>Folder shortcuts, the sidebar, and working through the Inbox, on the real pages.</summary>
public sealed class PagesTests
{
    // ───── Folder shortcuts ─────

    [Fact]
    public Task Shortcuts_are_on_all_four_pages_with_no_pdf_open_and_open_the_exact_folder() => HeadlessApp.RunAsync(async () =>
    {
        using var host = new TestHost();
        var client = Directory.CreateDirectory(Path.Combine(host.Root, "Client, Smith (2026) O'Brien")).FullName;
        var missing = Path.Combine(host.Root, "Moved away");
        host.Settings.Update(s =>
        {
            s.FolderShortcuts.Add(new FolderShortcut { Path = client, Label = "Smith", Icon = "⭐", Color = "#C0392B" });
            s.FolderShortcuts.Add(new FolderShortcut { Path = missing, Label = "Old", Icon = "📌" });
        });
        var window = host.Show(AppPage.Inbox, 1100, 700);
        foreach (var page in new[] { AppPage.Inbox, AppPage.SplitRename, AppPage.RenameOnly, AppPage.QuickSplit })
        {
            host.Go(page);
            var bar = host.All<FolderShortcutBar>().Single(b => b.IsEffectivelyVisible);
            var buttons = bar.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(3, buttons.Count);
            var smith = buttons[1];
            Assert.Equal("Open folder Smith", ControlAutomationPeer.CreatePeerForElement(smith).GetName());
            var text = string.Concat(smith.GetVisualDescendants().OfType<TextBlock>().SelectMany(t => t.Inlines ?? []).OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
            Assert.Contains("⭐", text);
            Assert.Contains("Smith", text);
            Assert.Equal(Color.Parse("#C0392B"), Assert.IsAssignableFrom<ISolidColorBrush>(smith.Background).Color);
            Assert.Equal(client, ToolTip.GetTip(smith));

            // Top right, inside the window.
            foreach (var button in buttons)
            {
                var corner = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value;
                Assert.InRange(corner.X, 500, 1100);
                Assert.InRange(corner.Y, 0, 130);
            }

            host.Shell.Opened.Clear();
            TestHost.Click(smith);
            await TestHost.Until(() => host.Shell.Opened.Count == 1, "the folder");
            Assert.Equal(client, host.Shell.Opened.Single());
            var before = host.Dialogs.Messages.Count;
            TestHost.Click(buttons[2]);
            await TestHost.Until(() => host.Dialogs.Messages.Count == before + 1, "the error");
            Assert.Contains(missing, host.Dialogs.Messages[^1]);
            TestHost.Click(buttons[0]);
            await TestHost.Until(() => host.Shell.Opened.Count == 3, "the output folder");
            Assert.Equal(host.ExportFolder, host.Shell.Opened[^1]);
        }
    });

    // ───── Sidebar ─────

    [Fact]
    public Task Sidebar_collapses_to_named_icons_keeps_the_page_and_is_remembered() => HeadlessApp.RunAsync(async () =>
    {
        using var host = new TestHost();
        host.Show(AppPage.Logs);
        var main = host.Get<MainWindowViewModel>();
        var toggle = host.All<Button>().Single(b => b.Content as string == "☰");
        List<ListBoxItem> Rows() => host.All<ListBox>().Single(l => l.Classes.Contains("nav")).GetVisualDescendants().OfType<ListBoxItem>().ToList();
        List<TextBlock> Titles() => Rows().Select(r => r.GetVisualDescendants().OfType<TextBlock>().Last()).ToList();
        Assert.All(Titles(), t => Assert.True(t.IsEffectivelyVisible));

        TestHost.Click(toggle);
        Assert.True(host.Settings.Current.SidebarCollapsed);
        Assert.Equal(AppPage.Logs, main.SelectedNavigationItem!.Page);
        Assert.Equal(main.NavigationItems.Count, Rows().Count);
        for (var i = 0; i < Rows().Count; i++)
        {
            var row = Rows()[i];
            Assert.False(Titles()[i].IsEffectivelyVisible);
            Assert.True(row.Bounds.Width <= 62);
            Assert.True(row.GetVisualDescendants().OfType<TextBlock>().First().IsEffectivelyVisible);
            Assert.Equal(main.NavigationItems[i].Title, ControlAutomationPeer.CreatePeerForElement(row).GetName());
            Assert.Equal(main.NavigationItems[i].Title, row.GetVisualDescendants().OfType<Control>().Select(ToolTip.GetTip).First(t => t is not null));
            TestHost.Click(row);
            Assert.Equal(main.NavigationItems[i], main.SelectedNavigationItem);
            Assert.True(main.IsSidebarCollapsed);
        }

        await host.Settings.FlushAsync();
        var paths = new Core.Infrastructure.AppPaths(Path.Combine(host.Root, "data"));
        Assert.Contains("\"sidebar_collapsed\": true", await File.ReadAllTextAsync(paths.SettingsFile));
        TestHost.Click(toggle);
        Assert.All(Titles(), t => Assert.True(t.IsEffectivelyVisible));
        Assert.False(host.Settings.Current.SidebarCollapsed);
        Assert.Equal(main.NavigationItems[^1], main.SelectedNavigationItem);
    });

    // ───── Inbox workflow ─────

    [Fact]
    public Task Each_export_opens_the_next_pdf_with_its_own_values_until_none_are_left() => HeadlessApp.RunAsync(async () =>
    {
        using var host = new TestHost();
        host.Show(AppPage.SplitRename);
        var documents = await host.OpenAsync(host.Scan("one", 1), host.Scan("two", 1, 1), host.Scan("three", 1));
        var store = host.Get<DocumentStore>();
        var page = host.Get<SplitRenameViewModel>();
        var other = page.WorkspaceNames.First(w => w != "Accounting");

        // Something is already typed into the second PDF, in another workspace.
        store.ActiveDocument = documents[1];
        await TestHost.Until(() => page.IsFormReady, "the form");
        page.SelectedWorkspace = other;
        page.ClientName = "Second Client";
        TestHost.Settle();
        var field = page.Parts[1].Fields.OfType<TextFieldViewModel>().First();
        field.Text = "Kept";

        store.ActiveDocument = documents[0];
        await TestHost.Until(() => page.Document == documents[0] && page.IsFormReady, "the first PDF");
        Assert.Equal("Accounting", page.SelectedWorkspace);
        async Task ExportAsync(string client)
        {
            page.ClientName = client;
            foreach (var text in page.Parts.SelectMany(p => p.Fields).OfType<TextFieldViewModel>().Where(f => f.Text.Length == 0))
            {
                text.Text = text.IsDate ? "8/5/2026" : "1";
            }

            TestHost.Settle();
            await page.ExportCommand.ExecuteAsync(null);
            TestHost.Settle();
            Assert.Empty(host.Dialogs.Messages);
        }

        await ExportAsync("First Client");
        Assert.Equal(documents[1], store.ActiveDocument);
        Assert.Equal((other, "Second Client"), (page.SelectedWorkspace, page.ClientName));
        Assert.Equal("Kept", page.Parts[1].Fields.OfType<TextFieldViewModel>().First().Text);
        await ExportAsync("Second Client");
        Assert.Equal(documents[2], store.ActiveDocument);
        Assert.Equal(("Accounting", ""), (page.SelectedWorkspace, page.ClientName));
        await ExportAsync("Third Client");

        Assert.Null(store.ActiveDocument);
        Assert.Empty(store.Documents);
        Assert.False(page.HasDocument);
        Assert.Contains(host.All<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == page.EmptyHint);
        Assert.Equal(4, Directory.GetFiles(host.ExportFolder, "*.pdf", SearchOption.AllDirectories).Length);
        host.Shot("empty-split-rename");
    });

    // ───── Sharing workspaces ─────

    [Fact]
    public Task A_workspace_exported_on_one_computer_is_imported_on_another() => HeadlessApp.RunAsync(async () =>
    {
        var file = Path.Combine(Path.GetTempPath(), $"cleancut-share-{Guid.NewGuid():N}.ccworkspace");
        try
        {
            using (var sender = new TestHost())
            {
                sender.Show(AppPage.Workspaces);
                sender.Get<WorkspacesViewModel>().FilenameTemplate = "{date}_{client}";
                sender.Dialogs.SaveTo = file;
                sender.Shot("workspaces-share");
                TestHost.Click(sender.All<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Export…"));
                await TestHost.Until(() => sender.Dialogs.Messages.Count == 1, "the export");
                Assert.DoesNotContain("Legal", await File.ReadAllTextAsync(file));
            }

            using var receiver = new TestHost();
            receiver.Show(AppPage.Workspaces);
            var page = receiver.Get<WorkspacesViewModel>();
            var documents = await receiver.OpenAsync(receiver.Scan("open", 1));
            receiver.Dialogs.FilesToPick = [file];
            receiver.Dialogs.Choices.Enqueue("no such option"); // Cancelled at the question: nothing changes.
            await page.ImportWorkspacesCommand.ExecuteAsync(null);
            Assert.Equal(["Accounting", "Legal"], page.WorkspaceNames);
            Assert.Empty(receiver.Dialogs.Messages);

            TestHost.Click(receiver.All<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Import…"));
            await TestHost.Until(() => receiver.Dialogs.Messages.Count == 1, "the import");
            Assert.Equal("Accounting (2)", page.SelectedWorkspaceName);
            Assert.Equal("{date}_{client}", page.FilenameTemplate);
            Assert.Contains("Accounting (2)", receiver.Get<SplitRenameViewModel>().WorkspaceNames);

            // Dropped on another page, replacing this time.
            receiver.Go(AppPage.Inbox);
            receiver.Dialogs.Choices.Enqueue("Replace");
            await receiver.Get<MainWindowViewModel>().ImportDroppedFilesAsync([file]);
            Assert.Equal((AppPage.Workspaces, "Accounting"), (receiver.Get<MainWindowViewModel>().SelectedNavigationItem!.Page, page.SelectedWorkspaceName));
            Assert.Equal("{date}_{client}", page.FilenameTemplate);
            Assert.Equal("Accounting", documents[0].Workspace);

            await File.WriteAllTextAsync(file, "something else");
            await page.ImportWorkspacesCommand.ExecuteAsync(null);
            Assert.Contains("not a CleanCutPDF workspace file", receiver.Dialogs.Messages[^1]);
        }
        finally
        {
            File.Delete(file);
        }
    });

    // ───── Looks ─────

    [Theory]
    [InlineData("", null)]
    [InlineData("Caladea", "Caladea")]
    [InlineData("Comic Neue", "Comic Neue")]
    [InlineData("Inter", "Inter")]
    [InlineData("A font nobody has", null)]
    public Task The_fonts_really_used_are_the_chosen_ones(string saved, string? expected) => HeadlessApp.RunAsync(() =>
    {
        using var host = new TestHost();
        var text = expected ?? ThemeService.DefaultFontName; // Corbel, or Inter on a computer without it.
        host.Settings.Update(s => s.FontFamily = saved);
        host.Show(AppPage.Help);
        string Drawn(TextBlock block) => new Typeface(block.FontFamily, block.FontStyle, block.FontWeight).GlyphTypeface.FamilyName;
        var blocks = host.All<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
        Assert.Equal(text, Drawn(blocks.First(t => t.Classes.Contains("tip"))));
        Assert.StartsWith(text, Drawn(blocks.First(t => t.Classes.Contains("page-title")))); // "Inter SemiBold" is a face of Inter.
        Assert.Equal(text, Drawn(blocks.First(t => t.Text == "Show the Tour")));
    });

    [Fact]
    public Task Every_page_draws_in_every_theme_with_readable_text() => HeadlessApp.RunAsync(async () =>
    {
        using var host = new TestHost(server: new Uri("http://127.0.0.1:9/"));
        host.Settings.Update(s => s.FolderShortcuts.Add(new FolderShortcut { Path = host.Root, Label = "Clients", Icon = "⭐", Color = "#2E8B57" }));
        host.Show(AppPage.Inbox, 1280, 800);
        await host.OpenAsync(host.Scan("Scan of the Smith file", 2, 1, 1), host.Scan("Another scan", 1));
        host.Get<DocumentStore>().ActiveDocument = host.Get<DocumentStore>().Documents[0];
        await TestHost.Until(() => host.Get<SplitRenameViewModel>().IsFormReady, "the form");
        host.Get<SplitRenameViewModel>().ClientName = "Smith John";
        foreach (var (theme, accent) in new[] { (AppThemeMode.Light, AppAccent.Blue), (AppThemeMode.Dark, AppAccent.Blue), (AppThemeMode.Light, AppAccent.Pink), (AppThemeMode.Dark, AppAccent.Green), (AppThemeMode.Light, AppAccent.Green), (AppThemeMode.Dark, AppAccent.Pink) })
        {
            host.Settings.Update(s => (s.Theme, s.Accent) = (theme, accent));
            TestHost.Settle();
            foreach (var background in new[] { "AppBackground", "SidebarBackground", "CardBackground" })
            {
                Contrast(host, "AccentText", background);
            }

            foreach (var item in accent == AppAccent.Blue ? host.Get<MainWindowViewModel>().NavigationItems : host.Get<MainWindowViewModel>().NavigationItems.Take(2))
            {
                host.Go(item.Page);
                host.Shot($"{theme}-{accent}-{item.Page}");
            }
        }
    });

    /// <summary>Every visible line of text against the page color, and one brush against another (WCAG AA: 4.5).</summary>
    private static void Contrast(TestHost host, string text, string background)
    {
        var window = host.Window!;
        Color Resource(string key)
        {
            Assert.True(window.TryFindResource(key, window.ActualThemeVariant, out var found), key);
            return Assert.IsAssignableFrom<ISolidColorBrush>(found).Color;
        }

        var back = Resource(background);
        Check(Resource(text), 1, text);
        foreach (var block in host.All<TextBlock>().Where(t => t.IsEffectivelyVisible && t.IsEffectivelyEnabled && t.Classes.Contains("muted")))
        {
            Check(Assert.IsAssignableFrom<ISolidColorBrush>(block.Foreground).Color, block.Opacity, $"“{block.Text}”");
        }

        void Check(Color front, double opacity, string what)
        {
            opacity *= front.A / 255.0;
            double Blend(byte f, byte b) => (f * opacity) + (b * (1 - opacity));
            var (a, b) = (Luminance(Blend(front.R, back.R), Blend(front.G, back.G), Blend(front.B, back.B)), Luminance(back.R, back.G, back.B));
            var ratio = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            Assert.True(ratio >= 4.5, $"{what} on {background} in {window.ActualThemeVariant}: {ratio:N1}");
        }

        static double Luminance(double red, double green, double blue)
        {
            static double Part(double value) => value / 255 <= 0.04045 ? value / 255 / 12.92 : Math.Pow(((value / 255) + 0.055) / 1.055, 2.4);
            return (0.2126 * Part(red)) + (0.7152 * Part(green)) + (0.0722 * Part(blue));
        }
    }
}
