using Avalonia;
using Avalonia.Headless;

// Avalonia has one UI thread per process, and whichever thread asks for it first gets it. A view-model test
// running beside a window test could take it away ("a different thread owns it", about one run in eight).
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace CleanCutPDF.App.Tests;

/// <summary>
/// The real application's styles, templates, and fonts without a visible window,
/// for tests that need real controls, bindings, and keyboard and mouse input.
/// Services are not started here (see <see cref="TestHost"/>), so the user's data is never opened.
/// </summary>
public sealed class HeadlessApp : App
{
    private static readonly Lazy<HeadlessUnitTestSession> Session =
        new(() => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)));

    public override void OnFrameworkInitializationCompleted()
    {
        // Not the base method: it would build the services on the real data folder.
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();

    /// <summary>Runs a test body on the headless UI thread (one shared session for the test run).</summary>
    public static Task RunAsync(Action test) => Session.Value.Dispatch(test, CancellationToken.None);

    public static Task RunAsync(Func<Task> test) => Session.Value.Dispatch(async () =>
    {
        await test();
        return true;
    }, CancellationToken.None);
}
