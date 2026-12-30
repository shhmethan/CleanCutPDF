using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using CleanCutPDF.App.Services;
using CleanCutPDF.App.ViewModels;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;
using CleanCutPDF.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace CleanCutPDF.App.Tests;

/// <summary>The lock screen's Request a License and the Feedback page, against the real server on this computer.</summary>
public sealed class ServerPagesTests
{
    /// <summary>Lets the app reach the test server only. The published list is read from it, or an older copy while GitHub still hands that out.</summary>
    private sealed class Route(Uri server) : HttpClientHandler
    {
        public string? OldList { get; set; }

        /// <summary>The laptop with the server is closed.</summary>
        public bool ServerIsOff { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == RemoteEndpoints.LicenseList)
            {
                if (OldList is not null)
                {
                    return Task.FromResult(new HttpResponseMessage { Content = new StringContent(OldList) });
                }

                request.RequestUri = new Uri(server, "licenses.json");
            }

            return !ServerIsOff && request.RequestUri!.Authority == server.Authority ? base.SendAsync(request, cancellationToken) : throw new HttpRequestException("Offline (test)");
        }
    }

    private static async Task WithServerAsync(Func<TestHost, Route, HttpClient, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("cleancut-app-server-").FullName;
        // Off the test's window thread, as a real server would be.
        var (app, admin) = await Task.Run(async () =>
        {
            var built = ServerApp.Build(["--Urls=http://127.0.0.1:0", $"--CleanCut:DataDirectory={folder}", "--Logging:LogLevel:Default=None"]);
            await built.StartAsync();
            await built.Services.GetRequiredService<AdminAuth>().SetPasswordAsync("a long test password");
            var client = new HttpClient { BaseAddress = new Uri(built.Urls.Single()) };
            var signedIn = await client.PostAsJsonAsync("admin/api/login", new { password = "a long test password" });
            client.DefaultRequestHeaders.Add(AdminAuth.CsrfHeader, (await signedIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrf").GetString());
            return (built, client);
        });
        try
        {
            var route = new Route(admin.BaseAddress!);
            using var host = new TestHost(route, server: admin.BaseAddress);
            await test(host, route, admin);
        }
        finally
        {
            await Task.Run(async () =>
            {
                await app.StopAsync();
                await app.DisposeAsync();
            });
            Directory.Delete(folder, recursive: true);
        }
    }

    private static Button Button(TestHost host, string text) => host.All<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == text);

    [Fact]
    public Task Requesting_a_license_unlocks_the_app_once_it_is_approved() => HeadlessApp.RunAsync(() => WithServerAsync(async (host, route, admin) =>
    {
        host.Show();
        var license = host.Get<LicenseViewModel>();
        var request = host.Get<LicenseRequestViewModel>();
        await license.InitializeAsync();
        await request.InitializeAsync();
        TestHost.Settle();
        TestHost.Click(Button(host, "Request a License…"));
        Assert.False(Button(host, "Send Request").IsEffectivelyEnabled);
        foreach (var (hint, text) in new[] { ("Your name", "Pat"), ("Email", "pat@example.com"), ("Company", "Smith & Sons") })
        {
            TestHost.Click(host.All<TextBox>().Single(t => t.PlaceholderText == hint));
            host.Type(text);
        }

        host.Shot("license-request");
        TestHost.Click(Button(host, "Send Request"));
        await TestHost.Until(() => request is { IsWaiting: true, IsBusy: false }, "the request");
        Assert.Contains("waiting for approval", request.Message);
        Assert.True(license.IsLocked);
        host.Shot("license-waiting");

        var id = (await admin.GetFromJsonAsync<JsonElement>("admin/api/requests"))[0].GetProperty("id").GetString();
        route.OldList = "{\"licenses\": {}}"; // GitHub's copy is still the old one.
        var issued = await (await admin.PostAsJsonAsync($"admin/api/requests/{id}/approve", new { neverExpires = true })).Content.ReadFromJsonAsync<JsonElement>();
        await request.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("about five minutes", request.Message);
        Assert.True(license.IsLocked);

        route.OldList = null;
        TestHost.Settle(); // The longer message moved the buttons.
        TestHost.Click(Button(host, "Check Now"));
        await TestHost.Until(() => !license.IsLocked && !request.IsBusy, "the license");
        Assert.Equal("Smith & Sons", license.LicensedTo);

        // Renamed on the admin page: the window title follows with the next check.
        Assert.EndsWith("Licensed to Smith & Sons", host.Window!.Title);
        await admin.PostAsJsonAsync("admin/api/licenses/rename", new { keyHash = issued.GetProperty("keyHash").GetString(), name = "New Name LLP" });
        await license.VerifyNowCommand.ExecuteAsync(null);
        TestHost.Settle();
        Assert.EndsWith("Licensed to New Name LLP", host.Window!.Title);

        // The key is replaced and the name changed again: the next start picks both up without anyone doing anything.
        var replaced = await (await admin.PostAsJsonAsync("admin/api/licenses/replace", new { keyHash = issued.GetProperty("keyHash").GetString(), moveApps = true })).Content.ReadFromJsonAsync<JsonElement>();
        var newHash = replaced.GetProperty("keyHash").GetString()!;
        await admin.PostAsJsonAsync("admin/api/licenses/rename", new { keyHash = newHash, name = "Third Name" });
        await license.InitializeAsync();
        await TestHost.Until(() => license.LicensedTo == "Third Name", "the check at the start");
        Assert.False(license.IsLocked);
        Assert.EndsWith("Licensed to Third Name", host.Window!.Title);
        Assert.Contains(newHash, File.ReadAllText(Path.Combine(host.Root, "data", "license.json")));
        Assert.Contains(issued.GetProperty("key").GetString()!, host.Dialogs.Messages.Single());
        var data = Path.Combine(host.Root, "data");
        Assert.False(File.Exists(Path.Combine(data, "license-request.json")));
        Assert.DoesNotContain(issued.GetProperty("key").GetString()!, string.Concat(Directory.GetFiles(data, "*.json").Select(File.ReadAllText)));
    }));

    [Fact]
    public Task A_rejected_request_shows_the_reason_and_can_be_sent_again() => HeadlessApp.RunAsync(() => WithServerAsync(async (host, _, admin) =>
    {
        host.Show();
        await host.Get<LicenseViewModel>().InitializeAsync();
        var request = host.Get<LicenseRequestViewModel>();
        request.OpenFormCommand.Execute(null);
        (request.Name, request.Email, request.Company) = ("Pat", "pat@nowhere", "Smith");
        await request.SendCommand.ExecuteAsync(null);
        Assert.Equal("Enter a valid email address.", request.Message);
        Assert.True(request.IsFormOpen);
        request.Email = "pat@example.com";
        await request.SendCommand.ExecuteAsync(null);
        var id = (await admin.GetFromJsonAsync<JsonElement>("admin/api/requests"))[0].GetProperty("id").GetString();
        await admin.PostAsJsonAsync($"admin/api/requests/{id}/reject", new { text = "Please call the office" });
        await request.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("Please call the office", request.Message);
        Assert.True(request.CanRequest);
        Assert.True(host.Get<LicenseViewModel>().IsLocked);
    }));

    [Fact]
    public Task Requests_and_feedback_written_while_the_server_is_off_wait_and_are_sent_later() => HeadlessApp.RunAsync(() => WithServerAsync(async (host, route, admin) =>
    {
        route.ServerIsOff = true;
        host.Show(AppPage.Feedback);
        var feedback = host.Get<FeedbackViewModel>();
        feedback.Message = "Written on the train";
        await feedback.AddAsync([host.Scan("sample", 1)]);
        await feedback.SendCommand.ExecuteAsync(null);
        Assert.Contains("your message is saved", feedback.Status);
        Assert.Equal(("", 0, 1), (feedback.Message, feedback.Files.Count, feedback.Waiting.Count));
        TestHost.Settle();
        host.Shot("feedback-waiting");

        // Taken back into the form and saved again.
        await feedback.EditWaitingCommand.ExecuteAsync(feedback.Waiting[0]);
        Assert.Equal(("Written on the train", 1, 0), (feedback.Message, feedback.Files.Count, feedback.Waiting.Count));
        feedback.Message += "!";
        await feedback.SendCommand.ExecuteAsync(null);

        await host.Get<LicenseViewModel>().InitializeAsync();
        var request = host.Get<LicenseRequestViewModel>();
        request.OpenFormCommand.Execute(null);
        (request.Name, request.Email, request.Company) = ("Pat", "pat@example.com", "Smith");
        await request.SendCommand.ExecuteAsync(null);
        Assert.True(request.IsWaiting);
        Assert.Contains("is saved", request.Message);
        await request.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("is saved", request.Message);

        route.ServerIsOff = false;
        await feedback.InitializeAsync(); // As at the next start.
        await request.InitializeAsync();
        Assert.Contains("waiting for approval", request.Message);
        Assert.Empty(feedback.Waiting);
        Assert.Contains("was sent", feedback.Status);
        Assert.Equal("Written on the train!", (await admin.GetFromJsonAsync<JsonElement>("admin/api/feedback"))[0].GetProperty("message").GetString());
        Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>("admin/api/requests")).GetArrayLength());

        // Off again before the answer: the request is kept.
        route.ServerIsOff = true;
        await request.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("keeps checking", request.Message);
        Assert.True(request.IsWaiting);
    }));

    [Fact]
    public Task A_reply_is_announced_read_and_kept_while_the_server_is_off() => HeadlessApp.RunAsync(() => WithServerAsync(async (host, route, admin) =>
    {
        host.Show();
        var main = host.Get<MainWindowViewModel>();
        var page = host.Get<FeedbackViewModel>();
        page.Message = "Can the dates be longer?";
        await page.SendCommand.ExecuteAsync(null);
        var item = (await admin.GetFromJsonAsync<JsonElement>("admin/api/feedback"))[0];
        Assert.True(item.GetProperty("canReply").GetBoolean());
        await page.InitializeAsync();
        Assert.False(page.HasUnread);

        var path = $"admin/api/feedback/{item.GetProperty("id").GetString()}/reply";
        Assert.True((await admin.PostAsJsonAsync(path, new { text = "Yes: choose YYYY-MM-DD on the Workspaces page.\nIt is under Field Library." })).IsSuccessStatusCode);
        await page.InitializeAsync(); // As at the next start.
        Assert.True(page.HasUnread);
        TestHost.Settle();
        host.Shot("feedback-reply-banner");
        TestHost.Click(Button(host, "Read Reply"));
        await TestHost.Until(() => !page.HasUnread, "the reply to be read");
        Assert.Equal(AppPage.Feedback, main.SelectedNavigationItem!.Page);
        Assert.Contains(host.All<SelectableTextBlock>(), t => t.IsEffectivelyVisible && t.Text!.StartsWith("Yes: choose", StringComparison.Ordinal));
        host.Shot("feedback-reply");
        Assert.NotEqual(JsonValueKind.Null, (await admin.GetFromJsonAsync<JsonElement>("admin/api/feedback"))[0].GetProperty("replies")[0].GetProperty("deliveredUtc").ValueKind);

        // The next start with the server off: still there, and not new again.
        route.ServerIsOff = true;
        host.Go(AppPage.Inbox);
        await page.InitializeAsync();
        Assert.Equal((1, false), (page.Replies.Count, page.HasUnread));
        await page.DeleteReplyCommand.ExecuteAsync(page.Replies[0]);
        Assert.False(page.HasReplies);
    }));

    [Fact]
    public Task Without_a_server_neither_page_is_offered() => HeadlessApp.RunAsync(async () =>
    {
        using var host = new TestHost();
        host.Show();
        await host.Get<LicenseViewModel>().InitializeAsync();
        TestHost.Settle();
        Assert.True(host.Get<LicenseViewModel>().IsLocked);
        Assert.DoesNotContain(host.All<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Request a License…");
        Assert.DoesNotContain(host.Get<MainWindowViewModel>().NavigationItems, i => i.Page == AppPage.Feedback);
    });

    [Fact]
    public Task Feedback_is_sent_with_a_screenshot_and_a_dropped_file_and_is_kept_when_sending_fails() => HeadlessApp.RunAsync(() => WithServerAsync(async (host, _, admin) =>
    {
        host.Show(AppPage.Feedback);
        var page = host.Get<FeedbackViewModel>();
        TestHost.Click(host.All<TextBox>().Single(t => t.IsEffectivelyVisible && t.AcceptsReturn));
        host.Type("The pink backs stay in");
        await page.PasteScreenshotCommand.ExecuteAsync(null);
        Assert.Contains("no picture on the clipboard", page.Status);
        host.Dialogs.ClipboardPicture = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0];
        TestHost.Click(Button(host, "Paste Screenshot"));
        var note = Path.Combine(host.Root, "photo.png");
        await File.WriteAllTextAsync(note, "\0 not a picture");
        await host.Get<MainWindowViewModel>().ImportDroppedFilesAsync([host.Scan("sample", 1), note, Path.Combine(host.Root, "x.exe")]);
        Assert.Equal(["Screenshot 1.png", "sample.pdf", "photo.png"], page.Files.Select(f => f.Name));
        Assert.Empty(host.Get<DocumentStore>().Documents);
        host.Shot("feedback");

        await page.SendCommand.ExecuteAsync(null);
        Assert.Contains("photo.png", page.Status);
        Assert.Equal(("The pink backs stay in", 3), (page.Message, page.Files.Count));
        TestHost.Settle();
        TestHost.Click(host.All<Button>().Last(b => b.IsEffectivelyVisible && b.Content as string == "Remove"));
        page.Name = "Sam";
        TestHost.Click(Button(host, "Send Feedback"));
        await TestHost.Until(() => !page.IsBusy, "sending");
        Assert.Equal(("Thank you! Your message was sent. If there is a reply, it appears on this page.", "", 0), (page.Status, page.Message, page.Files.Count));
        Assert.Equal("Sam", host.Settings.Current.FeedbackName);

        var received = (await admin.GetFromJsonAsync<JsonElement>("admin/api/feedback"))[0];
        Assert.Equal(("The pink backs stay in", "Sam", 2), (received.GetProperty("message").GetString(), received.GetProperty("name").GetString(), received.GetProperty("attachments").GetArrayLength()));
    }));
}
