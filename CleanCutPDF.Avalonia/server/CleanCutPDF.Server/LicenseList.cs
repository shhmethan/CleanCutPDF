using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CleanCutPDF.Server;

public sealed record LicenseEntry(string KeyHash, string? Company, string? Expires);

/// <summary>The published licenses.json: the list every copy of CleanCutPDF checks its license against.</summary>
public interface ILicenseList
{
    string Description { get; }
    Task<IReadOnlyList<LicenseEntry>> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Applies all of the changes in one update. Adding what is there or removing what is gone changes nothing.</summary>
    Task UpdateAsync(LicenseEntry? add, string? removeHash, bool moveApps, CancellationToken cancellationToken);

    /// <summary>Changes only the "Licensed to" name. The key and the end date stay as they are.</summary>
    Task RenameAsync(string keyHash, string company, CancellationToken cancellationToken);
}

/// <summary>Reading and editing the file's text. Entries this server did not write are kept as they are.</summary>
public static class LicenseDocument
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping // "O'Brien & Sons" stays readable.
    };

    public static IReadOnlyList<LicenseEntry> Read(string json) => Licenses(Parse(json))
        .Select(entry => new LicenseEntry(entry.Key.ToLowerInvariant(), Value(entry.Value, "company"), Value(entry.Value, "expires"))).ToList();

    /// <summary>
    /// The new text, or null when nothing changes. Adding and removing together replaces a key: the entry keeps
    /// its place, name, and end date.
    /// </summary>
    /// <param name="moveApps">
    /// Notes in "replaced" which key took over, so that apps with the old key switch by themselves (CleanCutPDF 2.0.1
    /// and later; others ignore it). The old key cannot be entered any more either way.
    /// </param>
    public static string? Change(string json, LicenseEntry? add, string? removeHash, bool moveApps = false)
    {
        var root = Parse(json);
        var licenses = Licenses(root);
        if (add is not null && licenses.ContainsKey(add.KeyHash))
        {
            return null;
        }

        var place = licenses.Count;
        JsonNode? entry = null;
        var old = licenses.Select(l => l.Key).FirstOrDefault(k => k.Equals(removeHash, StringComparison.OrdinalIgnoreCase));
        if (old is not null)
        {
            place = licenses.IndexOf(old);
            entry = licenses[old];
            licenses.Remove(old);
            MoveApps(root, old, moveApps ? add?.KeyHash : null);
        }

        if (add is not null)
        {
            if (entry is null)
            {
                entry = new JsonObject { ["company"] = add.Company };
                if (add.Expires is not null)
                {
                    entry["expires"] = add.Expires;
                }
            }

            licenses.Insert(place, add.KeyHash, entry);
        }

        return old is not null || add is not null ? Write(root, json) : null;
    }

    /// <summary>Apps that would have switched to the old key go on to the new one, or nowhere when there is none.</summary>
    private static void MoveApps(JsonObject root, string old, string? to)
    {
        var replaced = root["replaced"] as JsonObject ?? [];
        foreach (var from in replaced.Select(r => r.Key).Where(k => old.Equals(Text(replaced[k]), StringComparison.OrdinalIgnoreCase)).ToList())
        {
            replaced.Remove(from);
            if (to is not null)
            {
                replaced[from] = to;
            }
        }

        if (to is not null)
        {
            replaced[old] = to;
        }

        if (replaced.Count == 0)
        {
            root.Remove("replaced");
        }
        else if (replaced.Parent is null)
        {
            root["replaced"] = replaced;
        }
    }

    /// <summary>The new text, or null when nothing changes.</summary>
    public static string? Rename(string json, string keyHash, string company)
    {
        var root = Parse(json);
        var entry = Licenses(root).FirstOrDefault(l => l.Key.Equals(keyHash, StringComparison.OrdinalIgnoreCase)).Value as JsonObject
            ?? throw new JsonException("The license is not in the list.");
        if (Value(entry, "company") == company)
        {
            return null;
        }

        entry["company"] = company;
        return Write(root, json);
    }

    // Same line endings as before, so GitHub shows only the license that changed.
    private static string Write(JsonObject root, string json) =>
        (root.ToJsonString(Indented) + (json.EndsWith('\n') ? "\n" : "")).ReplaceLineEndings(json.Contains("\r\n") ? "\r\n" : "\n");

    private static string? Value(JsonNode? entry, string name) =>
        entry is JsonObject o ? Text(o[name]) : null;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    // Never guesses: an unexpected file is an error, not an empty list that would replace every license.
    private static JsonObject Parse(string json) => JsonNode.Parse(json) as JsonObject ?? throw new JsonException("The license list is not a JSON object.");

    private static JsonObject Licenses(JsonObject root) => root["licenses"] as JsonObject ?? throw new JsonException("The license list has no \"licenses\" section.");
}

/// <summary>A licenses.json in the server's data folder, for trying everything out without touching the real list.</summary>
public sealed class FileLicenseList(ServerOptions options) : ILicenseList
{
    private string File => Path.Combine(options.Folder, "licenses.json");

    public string Description => $"local test list ({File})";

    public async Task<string> ReadTextAsync(CancellationToken cancellationToken) =>
        System.IO.File.Exists(File) ? await System.IO.File.ReadAllTextAsync(File, cancellationToken) : "{\"licenses\": {}}\n";

    public async Task<IReadOnlyList<LicenseEntry>> ReadAsync(CancellationToken cancellationToken) =>
        LicenseDocument.Read(await ReadTextAsync(cancellationToken));

    public Task UpdateAsync(LicenseEntry? add, string? removeHash, bool moveApps, CancellationToken cancellationToken) =>
        ChangeAsync(text => LicenseDocument.Change(text, add, removeHash, moveApps), cancellationToken);

    public Task RenameAsync(string keyHash, string company, CancellationToken cancellationToken) =>
        ChangeAsync(text => LicenseDocument.Rename(text, keyHash, company), cancellationToken);

    private async Task ChangeAsync(Func<string, string?> change, CancellationToken cancellationToken)
    {
        if (change(await ReadTextAsync(cancellationToken)) is { } changed)
        {
            await PrivateFiles.WriteAsync(File, changed);
        }
    }
}

/// <summary>The real list, changed through GitHub's contents API with a token that only the server has.</summary>
public sealed class GitHubLicenseList(HttpClient http, GitHubOptions options, string token) : ILicenseList
{
    private const int Attempts = 4;

    public string Description => $"GitHub: {options.Repository}/{options.Path} ({options.Branch})";

    private Uri Url => new($"https://api.github.com/repos/{options.Repository}/contents/{options.Path}");

    public async Task<IReadOnlyList<LicenseEntry>> ReadAsync(CancellationToken cancellationToken) =>
        LicenseDocument.Read((await FetchAsync(cancellationToken)).Text);

    // The history of the list is public, so no names go into the messages.
    public Task UpdateAsync(LicenseEntry? add, string? removeHash, bool moveApps, CancellationToken cancellationToken) =>
        ChangeAsync(add is null ? "Remove a license" : removeHash is null ? "Add a license" : "Replace a license",
            text => LicenseDocument.Change(text, add, removeHash, moveApps), cancellationToken);

    public Task RenameAsync(string keyHash, string company, CancellationToken cancellationToken) =>
        ChangeAsync("Rename a license", text => LicenseDocument.Rename(text, keyHash, company), cancellationToken);

    private async Task ChangeAsync(string message, Func<string, string?> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (text, sha) = await FetchAsync(cancellationToken);
            if (change(text) is not { } changed)
            {
                return;
            }

            using var request = Request(HttpMethod.Put, Url);
            request.Content = JsonContent.Create(new
            {
                message,
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes(changed)),
                sha, // GitHub refuses the update if the file changed since it was read.
                branch = options.Branch
            });
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            if (response.StatusCode is not HttpStatusCode.Conflict || attempt == Attempts)
            {
                throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} to the license list update.", null, response.StatusCode);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
        }
    }

    private async Task<(string Text, string Sha)> FetchAsync(CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, new Uri($"{Url}?ref={Uri.EscapeDataString(options.Branch)}"));
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} when reading the license list.", null, response.StatusCode);
        }

        var file = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return (Encoding.UTF8.GetString(Convert.FromBase64String(file.GetProperty("content").GetString()!.Replace("\n", ""))),
            file.GetProperty("sha").GetString()!);
    }

    private HttpRequestMessage Request(HttpMethod method, Uri url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("CleanCutPDF-Server");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return request;
    }
}
