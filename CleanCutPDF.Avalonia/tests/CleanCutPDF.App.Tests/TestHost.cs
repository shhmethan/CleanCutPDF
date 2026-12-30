using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CleanCutPDF.App.Services;
using CleanCutPDF.App.ViewModels;
using CleanCutPDF.App.Views;
using CleanCutPDF.Core.Feedback;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;
using CleanCutPDF.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CleanCutPDF.App.Tests;

/// <summary>Records what would have been opened instead of opening Explorer.</summary>
internal sealed class FakeShell : IShellService
{
    public List<string?> Opened { get; } = [];

    public string? OpenFolder(string? folder, string label = "Folder")
    {
        Opened.Add(folder);
        return Directory.Exists(folder) ? null : $"{label} no longer exists:\n\n{folder}";
    }

    public string? OpenUrl(Uri url) => null;
    public string? OpenFile(string path) => null;
}

/// <summary>Answers every question with yes, except "open the folder now?", and records messages.</summary>
internal sealed class FakeDialogs : IDialogService
{
    public List<string> Messages { get; } = [];
    public List<string> Confirmed { get; } = [];

    public Task<IReadOnlyList<string>> PickPdfFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<IReadOnlyList<string>> PickFilesAsync(string title, string typeName, IReadOnlyList<string> extensions) => Task.FromResult(FilesToPick);
    public IReadOnlyList<string> FilesToPick { get; set; } = [];
    public string? SaveTo { get; set; }

    /// <summary>Answers for ChooseAsync, by the start of the option; the suggested one when there are none left.</summary>
    public Queue<string> Choices { get; } = new();
    public byte[]? ClipboardPicture { get; set; }
    public Task<byte[]?> ReadClipboardPictureAsync() => Task.FromResult(ClipboardPicture);
    public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

    public Task ShowMessageAsync(string title, string message)
    {
        Messages.Add($"{title}: {message}");
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", string cancelText = "Cancel")
    {
        Confirmed.Add(title);
        return Task.FromResult(confirmText != "Open Folder");
    }

    public Task<(bool Confirmed, bool DontAskAgain)> ConfirmWithOptOutAsync(string title, string message, string confirmText,
        string optOutText = "Don't show this again") => Task.FromResult((true, false));

    public Task<string?> ChooseAsync(string title, string message, IReadOnlyList<string> options, string? initial,
        string confirmText = "OK") =>
        Task.FromResult(Choices.TryDequeue(out var start) ? options.FirstOrDefault(o => o.StartsWith(start, StringComparison.Ordinal)) : initial);

    public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, string typeName) => Task.FromResult(SaveTo);
    public Task<string?> PromptAsync(string title, string message, string initial = "", string confirmText = "OK") => Task.FromResult<string?>(initial);
    public Task<bool> ConfirmWithCodeAsync(string title, string message, string code, Func<string?, bool> matches, string confirmText) => Task.FromResult(false);
    public Task<bool> ShowLayoutDesignerAsync(LayoutDesignerViewModel designer) => Task.FromResult(false);
    public void ShowTutorial(TutorialViewModel tutorial) { }
    public Task CopyTextAsync(string text) => Task.CompletedTask;
}

/// <summary>No network: every request fails as if the computer were offline.</summary>
internal sealed class OfflineHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("Offline (test)");
}

/// <summary>
/// The whole app (real services, view-models, and main window) on a throwaway
/// data folder, without a network, Explorer, or dialogs. Use inside HeadlessApp.RunAsync.
/// </summary>
internal sealed class TestHost : IDisposable
{
    private readonly ServiceProvider _services;

    public TestHost(HttpMessageHandler? http = null, Action<string>? prepare = null, Uri? server = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "cleancut-app-tests-" + Guid.NewGuid().ToString("N"));
        ExportFolder = Path.Combine(Root, "exports");
        var data = Path.Combine(Root, "data");
        Directory.CreateDirectory(ExportFolder);
        Directory.CreateDirectory(data);
        prepare?.Invoke(data);
        _services = App.ConfigureServices(services =>
        {
            services.AddSingleton(new AppPaths(data, Path.Combine(Root, "legacy")));
            services.AddSingleton<IShellService>(Shell);
            services.AddSingleton<IDialogService>(Dialogs);
            var client = new HttpClient(http ?? new OfflineHandler());
            services.AddSingleton(client);
            services.AddSingleton(sp => new LicenseRequestClient(new ServerConnection(client, server), sp.GetRequiredService<AppPaths>()));
            services.AddSingleton(sp => new FeedbackReplies(new ServerConnection(client, server), sp.GetRequiredService<AppPaths>()));
            services.AddSingleton(sp => new FeedbackClient(new ServerConnection(client, server), sp.GetRequiredService<FeedbackReplies>()));
        });
        _ = Get<MainWindowViewModel>(); // Every page exists before anything is opened, as in the app.
        Settings = Get<ISettingsService>();
        Settings.Update(s =>
        {
            s.ExportFolder = ExportFolder;
            s.CheckUpdatesOnStartup = false;
            s.TutorialSeen = true;
            s.LegacyImportOffered = true;
        });
    }

    public string Root { get; }
    public string ExportFolder { get; }
    public FakeShell Shell { get; } = new();
    public FakeDialogs Dialogs { get; } = new();
    public ISettingsService Settings { get; }
    public MainWindow? Window { get; private set; }

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    /// <summary>Shows the main window without running startup (license, session, updates).</summary>
    public MainWindow Show(AppPage page = AppPage.Inbox, int width = 1280, int height = 800)
    {
        var main = Get<MainWindowViewModel>();
        main.SelectedNavigationItem = main.NavigationItems.First(i => i.Page == page);
        // The real window, for its key handling. Its Opened handler runs startup only when it already has
        // a data context, so that is assigned afterwards.
        var content = Window = new MainWindow();
        content.WindowState = WindowState.Normal;
        content.Width = width;
        content.Height = height;
        content.Show();
        content.DataContext = main;
        Settle();
        return content;
    }

    public void Go(AppPage page)
    {
        Get<NavigationService>().NavigateTo(page);
        Settle();
    }

    /// <summary>Adds PDFs to the Inbox and waits until they are ready to edit.</summary>
    public async Task<IReadOnlyList<DocumentItemViewModel>> OpenAsync(params string[] paths)
    {
        var store = Get<DocumentStore>();
        await store.ImportAsync(paths, "Accounting", "inbox", CancellationToken.None);
        await Until(() => store.Documents.All(d => d.Detection == DetectionState.Done), "SPLIT HERE detection");
        return store.Documents.ToList();
    }

    /// <summary>A scan: each entry is one Part of <c>pages</c> text pages, with SPLIT HERE sheets between them.</summary>
    public string Scan(string name, params int[] pages)
    {
        var contents = new List<string>();
        for (var part = 0; part < pages.Length; part++)
        {
            if (part > 0)
            {
                contents.Add("SPLIT HERE");
            }

            contents.AddRange(Enumerable.Range(1, pages[part]).Select(page => $"{name} document {part + 1} page {page}"));
        }

        return Pdf(name, contents);
    }

    private string Pdf(string name, IReadOnlyList<string> pageTexts)
    {
        var objects = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        var kids = new List<string>();
        foreach (var text in pageTexts)
        {
            var number = objects.Count + 1;
            var stream = $"BT /F1 20 Tf 72 700 Td ({text}) Tj ET";
            kids.Add($"{number} 0 R");
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {number + 1} 0 R >>");
            objects.Add($"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream");
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {kids.Count} >>";
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        offsets.ForEach(offset => pdf.Append($"{offset:D10} 00000 n \n"));
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var path = Path.Combine(Root, name + ".pdf");
        File.WriteAllText(path, pdf.ToString(), Encoding.ASCII);
        return path;
    }

    public static void Settle() => Dispatcher.UIThread.RunJobs();

    /// <summary>Lets background work finish (PDF thread, file writes) until something is true.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            Settle();
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Timed out waiting for: {what}");
    }

    public IEnumerable<T> All<T>() where T : Visual => Window!.GetVisualDescendants().OfType<T>();

    public AutoCompleteBox ClientBox => All<AutoCompleteBox>().Single(b => b.IsEffectivelyVisible);

    public static List<ListBoxItem> Suggestions(AutoCompleteBox box) =>
        box.GetVisualDescendants().OfType<Popup>().First().Child!.GetVisualDescendants().OfType<ListBoxItem>().ToList();

    public void Type(string text)
    {
        foreach (var character in text)
        {
            Window!.KeyTextInput(character.ToString());
            Settle();
        }
    }

    public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window!.KeyPressQwerty(key, modifiers);
        Window!.KeyReleaseQwerty(key, modifiers);
        Settle();
    }

    public static void Click(Control control)
    {
        var root = TopLevel.GetTopLevel(control)!;
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;
        root.MouseMove(point);
        root.MouseDown(point, MouseButton.Left);
        root.MouseUp(point, MouseButton.Left);
        Settle();
    }

    /// <summary>With CLEANCUTPDF_TEST_SHOTS set to a folder, saves what the window looks like (for checking by eye).</summary>
    public void Shot(string name)
    {
        if (Environment.GetEnvironmentVariable("CLEANCUTPDF_TEST_SHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            Settle();
            Window!.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
        }
    }

    public void Dispose()
    {
        if (Window is not null)
        {
            Window.DataContext = null;
            Window.Close();
        }

        Settle();
        _services.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
