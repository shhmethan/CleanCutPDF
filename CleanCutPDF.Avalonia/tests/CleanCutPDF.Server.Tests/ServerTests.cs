using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CleanCutPDF.Core.Diagnostics;
using CleanCutPDF.Core.Feedback;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;

namespace CleanCutPDF.Server.Tests;

public sealed class ServerTests
{
    private static readonly LicenseRequestDetails Details = new("Pat O'Neil", "pat@example.com", "Smith & Sons", "For the front desk");
    private static object Approve(string? expires = null, bool confirmDuplicate = false) =>
        new { expires, neverExpires = expires is null, confirmDuplicate };

    private static LicenseRequestClient AppFor(ServerHost server, string name = "app") =>
        new(new ServerConnection(new HttpClient(), server.Address), new AppPaths(Path.Combine(server.Folder, "..", Path.GetFileName(server.Folder) + "-" + name)));

    // ───── The whole flow ─────

    [Fact]
    public async Task A_request_is_approved_delivered_and_accepted_by_the_apps_license_check()
    {
        await using var server = await ServerHost.StartAsync();
        var data = new TempFolder();
        var paths = new AppPaths(data.Path, Path.Combine(data.Path, "legacy"));
        var app = new LicenseRequestClient(new ServerConnection(new HttpClient(), server.Address), paths);
        var sent = await app.SubmitAsync(Details, "2.0.0");
        Assert.Equal(LicenseRequestState.Pending, sent.Status);
        Assert.Null(sent.SealedKey);

        await server.SignInAsync();
        var (_, pending) = await server.AdminAsync("requests?status=Pending");
        Assert.Equal(sent.Id, pending[0].GetProperty("id").GetString());
        var expires = DateTime.Now.AddYears(1).ToString("yyyy-MM-dd");
        var (status, issued) = await server.AdminAsync($"requests/{sent.Id}/approve", new { expires, neverExpires = false, licensedTo = "Smith & Sons LLP", message = "Welcome" });
        Assert.Equal(HttpStatusCode.OK, status);
        var key = issued.GetProperty("key").GetString()!;
        Assert.Matches("^CCP(-[2-9A-HJKMNP-Z]{5}){5}$", key);

        // A restarted app picks up where it left off.
        var restarted = new LicenseRequestClient(new ServerConnection(new HttpClient(), server.Address), paths);
        await restarted.LoadAsync();
        var answer = await restarted.CheckAsync();
        Assert.Equal((LicenseRequestState.Approved, "Welcome"), (answer.Status, answer.Message));
        Assert.Equal(key, restarted.OpenKey(answer));

        // The unchanged license check accepts it.
        var licenses = new LicenseService(new HttpClient(new Answer(server.List.Text)), paths, new CrashLog(paths));
        var activated = await licenses.ActivateAsync(key);
        Assert.Equal(LicenseCheckOutcome.Verified, activated.Outcome);
        Assert.Equal(("Smith & Sons LLP", DateOnly.Parse(expires)), (activated.State.Company, activated.State.Expires));

        // Only the hash is kept: not the key, and after delivery not even the sealed copy.
        await restarted.FinishAsync();
        Assert.False(File.Exists(paths.LicenseRequestFile));
        var files = server.AllFiles();
        Assert.DoesNotContain(key, files);
        Assert.DoesNotContain(answer.SealedKey!, files);
        Assert.DoesNotContain(key, server.List.Text);
        Assert.Contains(LicenseService.HashKey(key), server.List.Text);
        foreach (var page in new[] { "requests", $"requests/{sent.Id}", "licenses", "audit" })
        {
            var text = (await server.AdminAsync(page)).Body.GetRawText();
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain("sealedKey", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretHash", text, StringComparison.OrdinalIgnoreCase);
        }

        // Revoked: gone from the list, and the app locks at its next check.
        Assert.Equal(HttpStatusCode.NoContent, (await server.AdminAsync("licenses/revoke", new { keyHash = LicenseService.HashKey(key) })).Status);
        licenses = new LicenseService(new HttpClient(new Answer(server.List.Text)), paths, new CrashLog(paths));
        await licenses.LoadAsync();
        Assert.Equal(LicenseCheckOutcome.Revoked, (await licenses.VerifyOnlineAsync()).Outcome);
        Assert.Equal("Revoked", (await server.AdminAsync($"requests/{sent.Id}")).Body.GetProperty("status").GetString());
        var audit = (await server.AdminAsync("audit")).Body.EnumerateArray().Select(a => a.GetProperty("action").GetString());
        Assert.Equal(["license.revoked", "license.approved", "admin.signed_in", "license.requested"], audit);
    }

    // ───── What the client may not decide ─────

    [Fact]
    public async Task Extra_fields_from_the_client_change_nothing()
    {
        await using var server = await ServerHost.StartAsync();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var response = await server.Http.PostAsJsonAsync("api/requests", new
        {
            clientRequestId = Guid.NewGuid().ToString("N"), secretHash = Input.Hash("s"), publicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()),
            name = "A", email = "a@example.com", company = "C",
            status = "Approved", expires = "2099-01-01", price = 0, licenseType = "Unlimited", isAdmin = true, keyHash = Input.Hash("mine"), id = "LR-1", adminNotes = "x"
        });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pending", body.GetProperty("status").GetString());
        await server.SignInAsync();
        var saved = (await server.AdminAsync("requests")).Body[0];
        Assert.NotEqual("LR-1", saved.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("expires").ValueKind);
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("keyHash").ValueKind);
        Assert.Equal("", saved.GetProperty("adminNotes").GetString());
        Assert.Equal(0, server.List.Updates);
    }

    [Theory]
    [InlineData("name", "")]
    [InlineData("name", "line\nbreak")]
    [InlineData("name", "right\u202Eleft")]
    [InlineData("email", "not-an-address")]
    [InlineData("email", "Pat <pat@example.com>")]
    [InlineData("company", null)]
    [InlineData("publicKey", "AAAA")]
    [InlineData("secretHash", "short")]
    [InlineData("clientRequestId", "../../x")]
    public async Task Bad_input_is_refused(string field, string? value)
    {
        await using var server = await ServerHost.StartAsync();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var fields = new Dictionary<string, string?>
        {
            ["clientRequestId"] = Guid.NewGuid().ToString("N"), ["secretHash"] = Input.Hash("s"),
            ["publicKey"] = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()), ["name"] = "A", ["email"] = "a@example.com", ["company"] = "C"
        };
        fields[field] = value;
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Http.PostAsJsonAsync("api/requests", fields)).StatusCode);
        fields["note"] = new string('x', 20_000);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await server.Http.PostAsJsonAsync("api/requests", fields)).StatusCode);
    }

    [Fact]
    public async Task A_request_can_only_be_read_with_its_secret()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync($"api/requests/{id}")).StatusCode);
        server.Http.DefaultRequestHeaders.Add("X-Request-Secret", "guess");
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync($"api/requests/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync("api/requests/LR-000000000000")).StatusCode);
        app.Forget();
    }

    // ───── Admin access ─────

    [Fact]
    public async Task Every_admin_address_needs_a_sign_in_and_every_change_the_csrf_token()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        app.Forget();
        string[] reads = ["session", "requests", $"requests/{id}", "licenses", "feedback", "feedback/FB-1/attachments/0", "audit"];
        string[] writes = [$"requests/{id}/approve", $"requests/{id}/reject", $"requests/{id}/reissue", $"requests/{id}/finish", $"requests/{id}/notes",
            "licenses/revoke", "feedback/FB-1", "feedback/FB-1/delete", "logout"];
        foreach (var path in reads)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.AdminAsync(path)).Status);
        }

        foreach (var path in writes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.AdminAsync(path, Approve())).Status);
        }

        await server.SignInAsync();
        foreach (var path in writes)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await server.AdminAsync(path, Approve(), csrf: "wrong")).Status);
        }

        // Changing the method does not get around it, and nothing happened.
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await server.AdminAsync($"requests/{id}/approve")).Status);
        Assert.Equal("Pending", (await server.AdminAsync($"requests/{id}")).Body.GetProperty("status").GetString());
        Assert.Equal(0, server.List.Updates);
    }

    [Fact]
    public async Task Sign_in_cookie_is_protected_and_ends_with_time_sign_out_or_a_new_password()
    {
        await using var server = await ServerHost.StartAsync();
        var response = await server.Http.PostAsJsonAsync("admin/api/login", new { password = ServerHost.Password });
        var cookie = response.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ServerHost.Password, server.AllFiles());

        await server.SignInAsync();
        server.Clock.Now += TimeSpan.FromMinutes(29);
        Assert.Equal(HttpStatusCode.OK, (await server.AdminAsync("session")).Status);
        server.Clock.Now += TimeSpan.FromMinutes(31);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.AdminAsync("session")).Status);

        await server.SignInAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await server.AdminAsync("logout", new { })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.AdminAsync("session")).Status);

        await server.SignInAsync();
        await new AdminAuth(new ServerOptions { DataDirectory = server.Folder }, server.Clock).SetPasswordAsync("another long password"); // As the command does, from outside.
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.AdminAsync("session")).Status);
    }

    [Fact]
    public async Task Wrong_passwords_lock_sign_in_for_a_while()
    {
        await using var server = await ServerHost.StartAsync();
        var guesses = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => server.Http.PostAsJsonAsync("admin/api/login", new { password = "guess" + i })));
        Assert.All(guesses, g => Assert.Equal(HttpStatusCode.Unauthorized, g.StatusCode));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await server.Http.PostAsJsonAsync("admin/api/login", new { password = ServerHost.Password })).StatusCode);
        server.Clock.Now += TimeSpan.FromMinutes(16);
        await server.SignInAsync();
    }

    [Fact]
    public async Task The_admin_page_is_served_with_protective_headers_and_no_secrets()
    {
        await using var server = await ServerHost.StartAsync();
        var page = await server.Http.GetAsync("admin/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("script-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        var html = await page.Content.ReadAsStringAsync();
        var script = await server.Http.GetStringAsync("admin/admin.js");
        Assert.DoesNotContain("onclick=", html);
        Assert.DoesNotContain("innerHTML", script);
        foreach (var path in new[] { "state.json", "admin.json", "audit.jsonl", "appsettings.json", "admin/../appsettings.json", "attachments/" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync(path)).StatusCode);
        }

        // A made-up host name (DNS rebinding) is refused.
        using var request = new HttpRequestMessage(HttpMethod.Get, "admin/") { Headers = { Host = "evil.example" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Behind_a_proxy_plain_http_visitors_are_refused_and_https_cookies_are_secure()
    {
        await using var server = await ServerHost.StartAsync(args: ["--CleanCut:BehindProxy=true", "--CleanCut:AdminOnThisComputerOnly=false"]);
        async Task<HttpResponseMessage> Login(string scheme)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "admin/api/login") { Content = JsonContent.Create(new { password = ServerHost.Password }) };
            request.Headers.Add("X-Forwarded-For", "203.0.113.9");
            request.Headers.Add("X-Forwarded-Proto", scheme);
            return await server.Http.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Login("http")).StatusCode);
        Assert.Contains("secure", (await Login("https")).Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("203.0.113.9", server.AllFiles()); // The audit log has the visitor's address, not the proxy's.
    }

    [Theory]
    [InlineData("X-Forwarded-For", "127.0.0.1")]
    [InlineData("x-forwarded-proto", "https")]
    [InlineData("Tailscale-User-Login", "someone")]
    [InlineData("Host", "laptop.example.ts.net")]
    public async Task Through_the_public_address_the_admin_page_does_not_exist_but_the_app_gets_an_answer(string header, string value)
    {
        await using var server = await ServerHost.StartAsync(args: ["--CleanCut:BehindProxy=true", "--AllowedHosts=localhost;127.0.0.1;laptop.example.ts.net"]);
        async Task<HttpStatusCode> Get(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation(header, value);
            return (await server.Http.SendAsync(request)).StatusCode;
        }

        await server.SignInAsync();
        foreach (var path in new[] { "admin", "admin/", "ADMIN/admin.js", "%61dmin/", "admin/api/session", "admin/api/requests", "x/../admin/" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await Get(path));
        }

        Assert.Equal(HttpStatusCode.OK, await Get("api/alive"));
        Assert.Equal(HttpStatusCode.OK, (await server.AdminAsync("session")).Status);
    }

    [Fact]
    public async Task Feedback_written_while_the_server_is_off_is_sent_once_when_it_comes_on()
    {
        using var data = new TempFolder();
        var paths = new AppPaths(data.Path);
        var gate = new Laptop { Mode = "off" };
        await using var server = await ServerHost.StartAsync();
        FeedbackOutbox NewOutbox() => new(new FeedbackClient(new ServerConnection(new HttpClient(gate), server.Address)), paths);
        var outbox = NewOutbox();
        var message = new FeedbackMessage(Guid.NewGuid().ToString("N"), Core.Feedback.FeedbackKind.Problem, "Sam", "", "Offline note", [new FeedbackFile("a.pdf", "%PDF-1.4"u8.ToArray())]);
        await outbox.AddAsync(message, "2.0.0");
        await outbox.AddAsync(message with { ClientId = Guid.NewGuid().ToString("N"), Files = [new FeedbackFile("b.png", "nope\0"u8.ToArray())] }, "2.0.0");
        foreach (var mode in new[] { "off", "tunnel error", "someone else's page" })
        {
            gate.Mode = mode;
            Assert.Equal(0, await outbox.SendAllAsync());
        }

        gate.Mode = "answer lost"; // It arrives, but the app cannot know.
        Assert.Equal(0, await outbox.SendAllAsync());
        gate.Mode = "on";
        outbox = NewOutbox(); // The app was restarted meanwhile.
        Assert.Equal(1, await outbox.SendAllAsync());
        var left = Assert.Single(await outbox.ListAsync());
        Assert.Contains("b.png", left.Problem); // Refused for good: kept and explained, not sent forever.
        Assert.Equal(0, await outbox.SendAllAsync());
        await server.SignInAsync();
        var received = (await server.AdminAsync("feedback")).Body;
        Assert.Equal((1, 1), (received.GetArrayLength(), received[0].GetProperty("attachments").GetArrayLength()));
        outbox.Remove(left);
        Assert.Empty(await outbox.ListAsync());
    }

    /// <summary>The ways a server on a laptop can be missing.</summary>
    private sealed class Laptop : HttpClientHandler
    {
        public string Mode { get; set; } = "on";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Mode == "off")
            {
                throw new HttpRequestException("No route to host");
            }

            if (Mode is "tunnel error" or "someone else's page")
            {
                return new HttpResponseMessage(Mode == "tunnel error" ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent("<html>Nothing here</html>") };
            }

            var response = await base.SendAsync(request, cancellationToken);
            return Mode == "answer lost" && request.Method == HttpMethod.Post ? throw new HttpRequestException("Connection reset") : response;
        }
    }

    // ───── Deciding ─────

    [Fact]
    public async Task Approving_twice_at_once_gives_one_key()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => server.AdminAsync($"requests/{id}/approve", Approve())));
        Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
        Assert.Equal(4, answers.Count(a => a.Status == HttpStatusCode.Conflict));
        Assert.Single(LicenseDocument.Read(server.List.Text));
        Assert.Equal(HttpStatusCode.Conflict, (await server.AdminAsync($"requests/{id}/reject", new { text = "" })).Status);
        app.Forget();
    }

    [Fact]
    public async Task Sending_a_request_twice_keeps_one_and_a_second_license_for_an_email_needs_confirming()
    {
        await using var server = await ServerHost.StartAsync();
        var first = AppFor(server, "one");
        var sent = await Task.WhenAll((await first.SubmitAsync(Details, "2.0.0") is var a ? Task.FromResult(a) : null!), first.SubmitAsync(Details, "2.0.0"));
        Assert.Equal(sent[0].Id, sent[1].Id);
        var second = AppFor(server, "two");
        var other = await second.SubmitAsync(Details with { Email = "PAT@example.com" }, "2.0.0");
        Assert.NotEqual(sent[0].Id, other.Id);

        await server.SignInAsync();
        Assert.Equal(2, (await server.AdminAsync("requests")).Body.GetArrayLength());
        Assert.Equal(sent[0].Id, (await server.AdminAsync($"requests/{other.Id}")).Body.GetProperty("sameEmail")[0].GetProperty("id").GetString());
        await server.AdminAsync($"requests/{sent[0].Id}/approve", Approve());
        var refused = await server.AdminAsync($"requests/{other.Id}/approve", Approve());
        Assert.Equal((HttpStatusCode.Conflict, "active_license"), (refused.Status, refused.Body.GetProperty("code").GetString()));
        Assert.Single(LicenseDocument.Read(server.List.Text));
        Assert.Equal(HttpStatusCode.OK, (await server.AdminAsync($"requests/{other.Id}/approve", Approve(confirmDuplicate: true))).Status);
        first.Forget();
        second.Forget();
    }

    [Fact]
    public async Task Rejecting_tells_the_requester_and_notes_stay_private()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        await server.AdminAsync($"requests/{id}/notes", new { text = "Private remark" });
        Assert.Equal(HttpStatusCode.NoContent, (await server.AdminAsync($"requests/{id}/reject", new { text = "Please call us" })).Status);
        var answer = await app.CheckAsync();
        Assert.Equal((LicenseRequestState.Rejected, "Please call us", null), (answer.Status, answer.Message, app.OpenKey(answer)));
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(answer));
        Assert.Equal(1, (await server.AdminAsync("requests?q=private")).Body.GetArrayLength());
        Assert.Equal(0, (await server.AdminAsync("requests?q=nothing")).Body.GetArrayLength());
        Assert.Equal(HttpStatusCode.Conflict, (await server.AdminAsync($"requests/{id}/approve", Approve())).Status);
        app.Forget();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2020-01-01")]
    [InlineData("2027-3-31")]
    [InlineData("2099-01-01")]
    public async Task The_end_date_has_to_be_chosen_and_sensible(string? expires)
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await server.AdminAsync($"requests/{id}/approve", new { expires, neverExpires = false })).Status);
        Assert.Equal(0, server.List.Updates);
        app.Forget();
    }

    [Fact]
    public async Task Replacing_a_key_swaps_it_in_one_update()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await server.AdminAsync($"requests/{id}/reissue", new { })).Status);
        var old = (await server.AdminAsync($"requests/{id}/approve", Approve())).Body.GetProperty("keyHash").GetString();
        var replaced = (await server.AdminAsync($"requests/{id}/reissue", new { })).Body;
        Assert.Equal(2, server.List.Updates);
        Assert.Equal([replaced.GetProperty("keyHash").GetString()], LicenseDocument.Read(server.List.Text).Select(l => l.KeyHash));
        Assert.NotEqual(old, replaced.GetProperty("keyHash").GetString());
        Assert.Equal(replaced.GetProperty("key").GetString(), app.OpenKey(await app.CheckAsync()));
        app.Forget();
    }

    // ───── When GitHub fails ─────

    [Fact]
    public async Task A_failed_update_leaves_the_request_waiting_and_a_lost_answer_still_approves_it()
    {
        await using var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        server.List.Trouble = "refuse";
        Assert.Equal(HttpStatusCode.BadGateway, (await server.AdminAsync($"requests/{id}/approve", Approve())).Status);
        Assert.Equal("Pending", (await server.AdminAsync($"requests/{id}")).Body.GetProperty("status").GetString());
        Assert.Equal(LicenseRequestState.Pending, (await app.CheckAsync()).Status);

        server.List.Trouble = "lose";
        var (status, issued) = await server.AdminAsync($"requests/{id}/approve", Approve());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(issued.GetProperty("key").GetString(), app.OpenKey(await app.CheckAsync()));
        Assert.Single(LicenseDocument.Read(server.List.Text));
        app.Forget();
    }

    [Theory]
    [InlineData("lose", true)]
    [InlineData("refuse", false)]
    public async Task An_approval_that_was_cut_off_is_settled_after_a_restart(string trouble, bool wasPublished)
    {
        var server = await ServerHost.StartAsync();
        var app = AppFor(server);
        var id = (await app.SubmitAsync(Details, "2.0.0")).Id;
        await server.SignInAsync();
        (server.List.Trouble, server.List.Unreachable) = (trouble, true);
        var cutOff = await server.AdminAsync($"requests/{id}/approve", Approve());
        Assert.Equal((HttpStatusCode.BadGateway, "unfinished"), (cutOff.Status, cutOff.Body.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await server.AdminAsync($"requests/{id}/approve", Approve())).Status); // No second key meanwhile.
        Assert.Equal(HttpStatusCode.Conflict, (await server.AdminAsync($"requests/{id}/reject", new { text = "" })).Status);
        await server.StopAsync();

        (server.List.Trouble, server.List.Unreachable) = (null, false);
        await using var again = await ServerHost.StartAsync(server.Folder, server.List);
        await again.SignInAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await again.AdminAsync($"requests/{id}/finish", new { })).Status);
        var body = (await again.AdminAsync($"requests/{id}")).Body;
        Assert.Equal(wasPublished ? "Approved" : "Pending", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("unfinished").GetBoolean());
        Assert.Equal(wasPublished ? 1 : 0, LicenseDocument.Read(again.List.Text).Count);
        app.Forget();
    }

    [Fact]
    public async Task A_damaged_data_file_stops_the_start_instead_of_losing_everything()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Path, "state.json"), "{ \"requests\": [");
        await Assert.ThrowsAsync<JsonException>(() => ServerHost.StartAsync(folder.Path));
        Assert.Equal("{ \"requests\": [", File.ReadAllText(Path.Combine(folder.Path, "state.json")));
    }

    // ───── Feedback ─────

    [Fact]
    public async Task Feedback_arrives_with_its_files_once_and_can_be_worked_through()
    {
        await using var server = await ServerHost.StartAsync();
        var client = new FeedbackClient(new ServerConnection(new HttpClient(), server.Address));
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2, 3];
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 test");
        var message = new FeedbackMessage(Guid.NewGuid().ToString("N"), Core.Feedback.FeedbackKind.Idea, "Zoë", "",
            "1. Colored backs\n2. <script>alert(1)</script>", [new FeedbackFile("Screenshot é.png", png), new FeedbackFile(@"..\..\evil.pdf", pdf)]);
        var id = await client.SendAsync(message, "2.0.0");
        Assert.Equal(id, await client.SendAsync(message, "2.0.0"));

        await server.SignInAsync();
        var items = (await server.AdminAsync("feedback?status=New")).Body;
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal(message.Message, items[0].GetProperty("message").GetString());
        Assert.Equal(("Zoë", "Idea"), (items[0].GetProperty("name").GetString(), items[0].GetProperty("kind").GetString()));
        Assert.Equal(["Screenshot é.png", "evil.pdf"], items[0].GetProperty("attachments").EnumerateArray().Select(a => a.GetProperty("name").GetString()!));
        Assert.Equal(["0.bin", "1.bin"], Directory.GetFiles(server.Folder, "*.bin", SearchOption.AllDirectories).Select(Path.GetFileName).Order());

        var picture = await server.Http.GetAsync($"admin/api/feedback/{id}/attachments/0");
        Assert.Equal((png.Length, "image/png"), ((await picture.Content.ReadAsByteArrayAsync()).Length, picture.Content.Headers.ContentType!.MediaType));
        var document = await server.Http.GetAsync($"admin/api/feedback/{id}/attachments/1");
        Assert.Equal("attachment", document.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", document.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync($"admin/api/feedback/{id}/attachments/2")).StatusCode);

        await server.AdminAsync($"feedback/{id}", new { status = "Done" });
        await server.AdminAsync($"feedback/{id}", new { notes = "Fixed in 2.0.1" });
        var done = (await server.AdminAsync("feedback?status=Done&q=2.0.1")).Body[0];
        Assert.Equal("Fixed in 2.0.1", done.GetProperty("adminNotes").GetString());
        await server.AdminAsync($"feedback/{id}/delete", new { });
        Assert.Equal(0, (await server.AdminAsync("feedback")).Body.GetArrayLength());
        Assert.Empty(Directory.GetFiles(server.Folder, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Feedback_that_is_empty_disguised_or_too_large_is_refused_without_a_trace()
    {
        await using var server = await ServerHost.StartAsync(args: "--CleanCut:MaxAttachmentStorageBytes=1000");
        var client = new FeedbackClient(new ServerConnection(new HttpClient(), server.Address));
        async Task<int?> Try(string text, params FeedbackFile[] files) => (await Assert.ThrowsAsync<ServerException>(() =>
            client.SendAsync(new FeedbackMessage(Guid.NewGuid().ToString("N"), Core.Feedback.FeedbackKind.Other, "", "", text, files), "2.0.0"))).Status;

        Assert.Equal(400, await Try("   "));
        Assert.Equal(400, await Try("x", new FeedbackFile("good.txt", "fine"u8.ToArray()), new FeedbackFile("photo.png", "MZ\0\0"u8.ToArray())));
        Assert.Equal(400, await Try("x", Enumerable.Range(0, 6).Select(i => new FeedbackFile($"{i}.txt", "a"u8.ToArray())).ToArray()));
        Assert.Equal(413, await Try("x", new FeedbackFile("big.txt", new byte[16 * 1024 * 1024])));
        Assert.Equal(503, await Try("x", new FeedbackFile("full.txt", Encoding.ASCII.GetBytes(new string('a', 1001)))));
        await server.SignInAsync();
        Assert.Equal(0, (await server.AdminAsync("feedback")).Body.GetArrayLength());
        Assert.Empty(Directory.GetFiles(server.Folder, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Submissions_are_limited_per_address()
    {
        await using var server = await ServerHost.StartAsync(args: "--CleanCut:SubmissionsPerHour=3");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await server.Http.PostAsJsonAsync("api/requests", new { })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await server.Http.PostAsJsonAsync("api/requests", new { })).StatusCode);
    }

    // ───── The list file ─────

    [Fact]
    public void Editing_the_list_keeps_everything_else_as_it_is()
    {
        var json = "{\r\n  \"note\": \"keep\",\r\n  \"licenses\": {\r\n    \"" + new string('a', 64) + "\": {\r\n      \"company\": \"O'Brien & Sons\",\r\n      \"expires\": \"2027-3-31\"\r\n    }\r\n  }\r\n}\r\n";
        var added = LicenseDocument.Change(json, new LicenseEntry(new string('b', 64), "New \"Co\"", null), null)!;
        Assert.StartsWith(json[..json.IndexOf("\r\n    }", StringComparison.Ordinal)], added);
        Assert.Equal(json, LicenseDocument.Change(added, null, new string('B', 64)));
        Assert.Null(LicenseDocument.Change(json, null, new string('c', 64)));
        Assert.Throws<JsonException>(() => LicenseDocument.Change("{}", null, new string('c', 64)));
        Assert.Throws<JsonException>(() => LicenseDocument.Change("[]", null, new string('c', 64)));
    }

    [Fact]
    public async Task GitHub_updates_use_the_token_and_retry_when_the_file_changed()
    {
        var github = new FakeGitHub();
        var list = new GitHubLicenseList(new HttpClient(github), new GitHubOptions { Repository = "o/r", Branch = "main" }, "secret-token");
        await list.UpdateAsync(new LicenseEntry(new string('b', 64), "Private Name", "2030-01-01"), null, default);
        Assert.Equal(2, github.Puts.Count); // The first one met a conflict, so the newer file was read and changed instead.
        Assert.Equal(["someone-else", new string('b', 64)], LicenseDocument.Read(github.Text).Select(l => l.KeyHash));
        Assert.All(github.Requests, r => Assert.Equal("Bearer secret-token", r));
        Assert.DoesNotContain("Private Name", github.Puts[1].GetProperty("message").GetString());
        Assert.Equal("main", github.Puts[1].GetProperty("branch").GetString());

        github.Refuse = true;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => list.ReadAsync(default));
        Assert.DoesNotContain("secret-token", error.ToString());
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string Text { get; private set; } = "{\"licenses\": {}}";
        public List<JsonElement> Puts { get; } = [];
        public List<string?> Requests { get; } = [];
        public bool Refuse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Requests.Add(request.Headers.Authorization?.ToString());
            if (Refuse)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage { Content = JsonContent.Create(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(Text)), sha = Input.Hash(Text) }) };
            }

            var put = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Puts.Add(put);
            if (Puts.Count == 1)
            {
                Text = "{\"licenses\": {\"someone-else\": {\"company\": \"Edited by hand\"}}}";
            }

            if (put.GetProperty("sha").GetString() != Input.Hash(Text))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }

            Text = Encoding.UTF8.GetString(Convert.FromBase64String(put.GetProperty("content").GetString()!));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class Answer(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(text, new MediaTypeHeaderValue("application/json")) });
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleancut-server-tests-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
