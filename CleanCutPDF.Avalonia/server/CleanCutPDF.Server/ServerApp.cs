using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace CleanCutPDF.Server;

public static class ServerApp
{
    private const long SmallBody = 16 * 1024;

    public static WebApplicationBuilder CreateBuilder(string[] args) => WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory // appsettings.json and wwwroot sit beside the program, wherever it is started from.
    });

    public static ServerOptions ReadOptions(IConfiguration configuration) =>
        configuration.GetSection("CleanCut").Get<ServerOptions>() ?? new ServerOptions();

    /// <param name="overrides">Lets tests replace the clock and the license list.</param>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? overrides = null)
    {
        var builder = CreateBuilder(args);
        var options = ReadOptions(builder.Configuration);
        var services = builder.Services;
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = SmallBody;
        });
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<StateStore>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<AdminAuth>();
        KeyVault.AddTo(services, options);
        services.AddSingleton<LicenseRequests>();
        services.AddSingleton<FeedbackBox>();
        services.AddSingleton(CreateLicenseList(options));
        services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(allowIntegerValues: false));
        });
        services.Configure<FormOptions>(form =>
        {
            form.MultipartBodyLengthLimit = FeedbackBox.MaxTotalBytes + 1024 * 1024;
            form.ValueLengthLimit = 64 * 1024;
            form.ValueCountLimit = 20;
        });
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = 429;
            limiter.OnRejected = (context, token) => new ValueTask(context.HttpContext.Response.WriteAsJsonAsync(
                new { code = "slow_down", error = "Too many attempts from this address. Try again later." }, token));
            AddLimit(limiter, "submit", options.SubmissionsPerHour, TimeSpan.FromHours(1));
            AddLimit(limiter, "status", options.StatusChecksPerMinute, TimeSpan.FromMinutes(1));
        });
        overrides?.Invoke(services);

        var app = builder.Build();
        _ = app.Services.GetRequiredService<StateStore>(); // An unreadable data file stops the start, not the first request.
        app.Logger.LogInformation("Data folder: {Folder}. License list: {List}. Admin password set: {Set}", options.Folder,
            app.Services.GetRequiredService<ILicenseList>().Description, app.Services.GetRequiredService<AdminAuth>().IsSetUp);

        if (options.AdminOnThisComputerOnly)
        {
            app.Use(KeepAdminLocalAsync); // Before the proxy's headers are taken off the request.
        }

        if (options.BehindProxy)
        {
            // Only a proxy on this computer is believed (the middleware's default).
            app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
        }

        app.Use(ProtectAsync);
        app.UseRateLimiter();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        MapPublic(app);
        MapAdmin(app);
        return app;
    }

    private static ILicenseList CreateLicenseList(ServerOptions options)
    {
        if (options.Publisher.Equals("File", StringComparison.OrdinalIgnoreCase))
        {
            return new FileLicenseList(options);
        }

        if (!options.Publisher.Equals("GitHub", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("CleanCut:Publisher must be File or GitHub.");
        }

        var token = Environment.GetEnvironmentVariable(GitHubOptions.TokenVariable);
        return string.IsNullOrWhiteSpace(token)
            ? throw new InvalidOperationException($"Set the {GitHubOptions.TokenVariable} environment variable to use the GitHub license list.")
            : new GitHubLicenseList(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options.GitHub, token.Trim());
    }

    private static void AddLimit(RateLimiterOptions limiter, string policy, int permits, TimeSpan window) =>
        limiter.AddPolicy(policy, context => RateLimitPartition.GetFixedWindowLimiter(Address(context),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window }));

    private static string Address(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>
    /// A tunnel or proxy on this computer also connects from 127.0.0.1, but it passes on the public host name
    /// and adds forwarding headers, which a browser on this computer does not.
    /// </summary>
    private static Task KeepAdminLocalAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/admin"))
        {
            var host = context.Request.Host.Host;
            var local = context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
                && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)))
                && !context.Request.Headers.Keys.Any(k => k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("Tailscale-", StringComparison.OrdinalIgnoreCase) || k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase));
            if (!local)
            {
                context.Response.StatusCode = 404;
                return Task.CompletedTask;
            }
        }

        return next(context);
    }

    /// <summary>Security headers, HTTPS for everyone but this computer, and errors that never show internals.</summary>
    private static async Task ProtectAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        if (context.Request.IsHttps)
        {
            headers.StrictTransportSecurity = "max-age=31536000";
        }
        else if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { code = "https_required", error = "This server only answers over HTTPS." });
            return;
        }

        try
        {
            await next(context);
        }
        catch (Exception error) when (!context.Response.HasStarted)
        {
            var (status, code, message) = error switch
            {
                ApiException e => (e.Status, e.Code, e.Message),
                BadHttpRequestException { StatusCode: 413 } => (413, "too_large", "That is too large to send."),
                BadHttpRequestException e => (e.StatusCode, "invalid", "The request could not be read."),
                InvalidDataException or JsonException => (400, "invalid", "The request could not be read."),
                _ => (500, "error", "Something went wrong on the server. Details are in its log.")
            };
            if (status == 500)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CleanCutPDF.Server")
                    .LogError(error, "{Method} {Path} failed", context.Request.Method, context.Request.Path);
            }

            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(new { code, error = message });
        }
    }

    // ───── For the app ─────

    private sealed record ReceivedReplies(List<string>? Ids);

    private static void MapPublic(WebApplication app)
    {
        // The app asks this while something waits to be sent.
        app.MapGet("/api/alive", () => new { online = true, message = "Hey, I'm online now. Talk to me." }).RequireRateLimiting("status");
        app.MapPost("/api/requests", (NewLicenseRequest input, LicenseRequests requests, HttpContext context) =>
            requests.SubmitAsync(input, Address(context))).RequireRateLimiting("submit");
        app.MapGet("/api/requests/{id}", (string id, LicenseRequests requests, HttpContext context) =>
            requests.GetForRequester(id, context.Request.Headers["X-Request-Secret"])).RequireRateLimiting("status");
        app.MapPost("/api/requests/{id}/received", async (string id, LicenseRequests requests, HttpContext context) =>
        {
            await requests.ConfirmReceivedAsync(id, context.Request.Headers["X-Request-Secret"]);
            return Results.NoContent();
        }).RequireRateLimiting("status");

        app.MapPost("/api/feedback", async (HttpContext context, FeedbackBox box) =>
        {
            if (!context.Request.HasFormContentType)
            {
                throw ApiException.Invalid("The request could not be read.");
            }

            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = FeedbackBox.MaxTotalBytes + 1024 * 1024;
            return Results.Json(new { id = await box.SubmitAsync(await context.Request.ReadFormAsync(), Address(context)) });
        }).RequireRateLimiting("submit");

        app.MapGet("/api/feedback/replies", (FeedbackBox box, HttpContext context) =>
            box.RepliesFor(context.Request.Headers["X-Request-Secret"])).RequireRateLimiting("status");
        app.MapPost("/api/feedback/replies/received", async (ReceivedReplies input, FeedbackBox box, HttpContext context) =>
        {
            await box.ConfirmRepliesAsync(context.Request.Headers["X-Request-Secret"], input.Ids);
            return Results.NoContent();
        }).RequireRateLimiting("status");

        // Lets a debug build of the app check keys against the local test list. The real list is on GitHub.
        if (app.Services.GetRequiredService<ILicenseList>() is FileLicenseList local)
        {
            app.MapGet("/licenses.json", async (CancellationToken token) => Results.Text(await local.ReadTextAsync(token), "application/json"));
        }
    }

    // ───── For the admin ─────

    private sealed record SignIn(string? Password);
    private sealed record TextInput(string? Text);
    private sealed record LicenseInput(string? KeyHash);
    private sealed record ReplaceInput(string? KeyHash, bool MoveApps);
    private sealed record RenameInput(string? KeyHash, string? Name);
    private sealed record KeyInput(string? KeyHash, string? Key);
    private sealed record FeedbackChange(FeedbackStatus? Status, string? Notes);

    private static void MapAdmin(WebApplication app)
    {
        app.MapPost("/admin/api/login", async (SignIn input, AdminAuth auth, AuditLog audit, HttpContext context) =>
        {
            try
            {
                var (token, csrf) = await auth.SignInAsync(input.Password, Address(context));
                context.Response.Cookies.Append(AdminAuth.Cookie, token, new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, Path = "/admin", IsEssential = true
                });
                audit.Write("admin.signed_in", address: Address(context));
                return new { csrf };
            }
            catch (ApiException error) when (error.Code == "wrong_password")
            {
                audit.Write("admin.wrong_password", address: Address(context));
                throw;
            }
        });

        // Every route below goes through this check on the server; the page itself has no secrets and no say in it.
        var admin = app.MapGroup("/admin/api").AddEndpointFilter(async (call, next) =>
        {
            var context = call.HttpContext;
            var csrf = context.RequestServices.GetRequiredService<AdminAuth>().Check(context.Request.Cookies[AdminAuth.Cookie], isUse: !context.Request.Headers.ContainsKey("X-Background"))
                       ?? throw new ApiException(401, "signed_out", "Sign in first.");
            if (!HttpMethods.IsGet(context.Request.Method) && !Input.SameHash(csrf, context.Request.Headers[AdminAuth.CsrfHeader].ToString()))
            {
                throw new ApiException(403, "csrf", "The page is out of date. Reload it and try again.");
            }

            return await next(call);
        });

        admin.MapGet("/session", (HttpContext context, AdminAuth auth, ILicenseList list, StateStore store) =>
        {
            var state = store.Read();
            return new
            {
                csrf = auth.Check(context.Request.Cookies[AdminAuth.Cookie], isUse: false),
                list = list.Description,
                pending = state.Requests.Count(r => r.Status == RequestStatus.Pending),
                newFeedback = state.Feedback.Count(f => f.Status == FeedbackStatus.New)
            };
        });
        admin.MapPost("/logout", (HttpContext context, AdminAuth auth) =>
        {
            auth.SignOut(context.Request.Cookies[AdminAuth.Cookie]);
            context.Response.Cookies.Delete(AdminAuth.Cookie, new CookieOptions { Path = "/admin" });
            return Results.NoContent();
        });

        admin.MapGet("/requests", async (StateStore store, KeyVault vault, RequestStatus? status, string? q) =>
        {
            var saved = await vault.HashesAsync();
            var state = store.Read();
            return state.Requests.Where(r => status is null || r.Status == status)
                .Where(r => Matches(q, r.Id, r.Name, r.Email, r.Company, r.LicensedTo, r.Note, r.AdminNotes, r.KeyHash))
                .OrderByDescending(r => r.CreatedUtc).Select(r => Describe(state, r, saved));
        });
        admin.MapGet("/requests/{id}", async (string id, StateStore store, KeyVault vault, LicenseRequests requests) =>
            Describe(store.Read(), requests.Get(id), await vault.HashesAsync()));
        admin.MapPost("/requests/{id}/approve", (string id, ApproveRequest input, LicenseRequests requests, HttpContext context) =>
            requests.ApproveAsync(id, input, Address(context)));
        admin.MapPost("/requests/{id}/finish", async (string id, LicenseRequests requests, HttpContext context) =>
        {
            await requests.FinishAsync(id, Address(context));
            return Results.NoContent();
        });
        admin.MapPost("/requests/{id}/reject", async (string id, TextInput input, LicenseRequests requests, HttpContext context) =>
        {
            await requests.RejectAsync(id, input.Text, Address(context));
            return Results.NoContent();
        });
        admin.MapPost("/requests/{id}/notes", async (string id, TextInput input, LicenseRequests requests) =>
        {
            await requests.SetNotesAsync(id, input.Text);
            return Results.NoContent();
        });

        admin.MapGet("/licenses", async (LicenseRequests requests, StateStore store, KeyVault vault) =>
        {
            var saved = await vault.HashesAsync();
            var licenses = await requests.ReadListAsync();
            var state = store.Read();
            return licenses.Select(l => new { l.KeyHash, l.Company, l.Expires, keySaved = saved.Contains(l.KeyHash), requestId = state.Requests.Find(r => r.KeyHash == l.KeyHash)?.Id });
        });
        admin.MapPost("/licenses/replace", (ReplaceInput input, LicenseRequests requests, HttpContext context) =>
            requests.ReplaceAsync(input.KeyHash, input.MoveApps, Address(context)));
        admin.MapPost("/licenses/rename", async (RenameInput input, LicenseRequests requests, HttpContext context) =>
        {
            await requests.RenameAsync(input.KeyHash, input.Name, Address(context));
            return Results.NoContent();
        });
        // POST, so that a key is never handed out without the CSRF token.
        admin.MapPost("/licenses/show-key", async (LicenseInput input, LicenseRequests requests, HttpContext context) =>
            new { key = await requests.ShowKeyAsync(input.KeyHash, Address(context)) });
        admin.MapPost("/licenses/add-key", async (KeyInput input, LicenseRequests requests, HttpContext context) =>
        {
            await requests.AddKeyAsync(input.KeyHash, input.Key, Address(context));
            return Results.NoContent();
        });
        admin.MapPost("/licenses/revoke", async (LicenseInput input, LicenseRequests requests, HttpContext context) =>
        {
            await requests.RevokeAsync(input.KeyHash, Address(context));
            return Results.NoContent();
        });

        admin.MapGet("/feedback", (StateStore store, FeedbackStatus? status, string? q) => store.Read().Feedback
            .Where(f => status is null || f.Status == status)
            .Where(f => Matches(q, [f.Id, f.Name, f.Email, f.Message, f.AdminNotes, .. f.Replies.Select(r => r.Text)]))
            .OrderByDescending(f => f.CreatedUtc)
            .Select(f => new { f.Id, f.Kind, f.Name, f.Email, f.Message, f.AppVersion, f.CreatedUtc, f.Status, f.AdminNotes, f.Attachments, f.Replies, canReply = f.ReplyHash.Length > 0 }));
        admin.MapGet("/feedback/{id}/attachments/{index:int}", (string id, int index, FeedbackBox box, HttpContext context) =>
        {
            var (path, info) = box.OpenAttachment(id, index);
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            // Pictures can be shown on the page; everything else is only ever downloaded.
            return info.ContentType.StartsWith("image/", StringComparison.Ordinal)
                ? Results.File(path, info.ContentType)
                : Results.File(path, info.ContentType, info.Name);
        });
        admin.MapPost("/feedback/{id}", async (string id, FeedbackChange input, FeedbackBox box) =>
        {
            await box.UpdateAsync(id, input.Status, input.Notes);
            return Results.NoContent();
        });
        admin.MapPost("/feedback/{id}/reply", async (string id, TextInput input, FeedbackBox box, HttpContext context) =>
        {
            await box.ReplyAsync(id, input.Text, Address(context));
            return Results.NoContent();
        });
        admin.MapPost("/feedback/{id}/delete", async (string id, FeedbackBox box, HttpContext context) =>
        {
            await box.DeleteAsync(id, Address(context));
            return Results.NoContent();
        });

        admin.MapGet("/audit", (AuditLog audit) => audit.Read(1000));
    }

    /// <summary>For the admin page. The sealed key, the requester's secret, and the encryption key stay on the server.</summary>
    private static object Describe(ServerState state, LicenseRequest r, IReadOnlySet<string> savedKeys) => new
    {
        r.Id, r.Name, r.Email, r.Company, r.Note, r.AppVersion, r.CreatedUtc, r.Status, r.DecidedUtc, r.Expires, r.LicensedTo, r.KeyHash,
        r.DeliveredUtc, r.MessageToRequester, r.AdminNotes,
        keySaved = r.KeyHash is not null && savedKeys.Contains(r.KeyHash),
        unfinished = r.Issue is not null,
        sameEmail = state.Requests.Where(o => o.Id != r.Id && o.Email.Equals(r.Email, StringComparison.OrdinalIgnoreCase))
            .Select(o => new { o.Id, o.Status })
    };

    private static bool Matches(string? search, params string?[] values) =>
        string.IsNullOrWhiteSpace(search) || values.Any(v => v?.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) == true);
}
