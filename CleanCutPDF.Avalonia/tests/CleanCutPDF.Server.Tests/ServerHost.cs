using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace CleanCutPDF.Server.Tests;

/// <summary>A license list that can be made to fail before or after the change is made.</summary>
internal sealed class FakeList : ILicenseList
{
    public string Text { get; set; } = "{\n  \"licenses\": {}\n}\n";
    public int Updates { get; private set; }

    /// <summary>"refuse": nothing is changed. "lose": it is changed but the answer is lost.</summary>
    public string? Trouble { get; set; }
    public bool Unreachable { get; set; }
    public string Description => "test";

    public async Task<IReadOnlyList<LicenseEntry>> ReadAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Unreachable ? throw new HttpRequestException("down") : LicenseDocument.Read(Text);
    }

    public Task UpdateAsync(LicenseEntry? add, string? removeHash, bool moveApps, CancellationToken cancellationToken) =>
        ChangeAsync(text => LicenseDocument.Change(text, add, removeHash, moveApps), cancellationToken);

    public Task RenameAsync(string keyHash, string company, CancellationToken cancellationToken) =>
        ChangeAsync(text => LicenseDocument.Rename(text, keyHash, company), cancellationToken);

    private async Task ChangeAsync(Func<string, string?> change, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken); // Long enough for a second click to overlap.
        if (Trouble != "refuse" && change(Text) is { } changed)
        {
            Text = changed;
            Updates++;
        }

        if (Trouble is not null)
        {
            throw new HttpRequestException("down");
        }
    }
}

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The real server on a free port of this computer, with a throwaway data folder.</summary>
internal sealed class ServerHost : IAsyncDisposable
{
    public const string Password = "correct horse battery";
    private string? _csrf;

    private ServerHost(string folder, WebApplication app, FakeList list, TestClock clock)
    {
        (Folder, App, List, Clock) = (folder, app, list, clock);
        Address = new Uri(app.Urls.Single());
        Http = NewClient();
    }

    public string Folder { get; }
    public WebApplication App { get; }
    public FakeList List { get; }
    public TestClock Clock { get; }
    public Uri Address { get; }
    public HttpClient Http { get; }

    public HttpClient NewClient(bool cookies = true) => new(new HttpClientHandler { UseCookies = cookies, AllowAutoRedirect = false }) { BaseAddress = Address };

    public static async Task<ServerHost> StartAsync(string? folder = null, FakeList? list = null, params string[] args)
    {
        folder ??= Path.Combine(Path.GetTempPath(), "cleancut-server-tests-" + Guid.NewGuid().ToString("N"));
        list ??= new FakeList();
        var clock = new TestClock();
        var app = ServerApp.Build(
            ["--Urls=http://127.0.0.1:0", $"--CleanCut:DataDirectory={folder}", "--CleanCut:SubmissionsPerHour=200", "--Logging:LogLevel:Default=None", .. args],
            services => services.AddSingleton<ILicenseList>(list).AddSingleton<TimeProvider>(clock));
        await app.StartAsync();
        var auth = app.Services.GetRequiredService<AdminAuth>();
        if (!auth.IsSetUp)
        {
            await auth.SetPasswordAsync(Password);
        }

        return new ServerHost(folder, app, list, clock);
    }

    public async Task SignInAsync()
    {
        var response = await Http.PostAsJsonAsync("admin/api/login", new { password = Password });
        response.EnsureSuccessStatusCode();
        _csrf = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrf").GetString();
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> AdminAsync(string path, object? body = null, string? csrf = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "admin/api/" + path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
            request.Headers.Add(AdminAuth.CsrfHeader, csrf ?? _csrf ?? "");
        }

        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    public string AllFiles() => string.Join('\n', Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    public async Task StopAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await StopAsync();
        Directory.Delete(Folder, recursive: true);
    }
}
