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
    Task UpdateAsync(LicenseEntry? add, string? removeHash, CancellationToken cancellationToken);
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

    /// <summary>The new text, or null when nothing changes.</summary>
    public static string? Change(string json, LicenseEntry? add, string? removeHash)
    {
        var root = Parse(json);
        var licenses = Licenses(root);
        var changed = false;
        foreach (var key in licenses.Select(l => l.Key).Where(k => k.Equals(removeHash, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            changed |= licenses.Remove(key);
        }

        if (add is not null && !licenses.ContainsKey(add.KeyHash))
        {
            var entry = new JsonObject { ["company"] = add.Company };
            if (add.Expires is not null)
            {
                entry["expires"] = add.Expires;
            }

            licenses[add.KeyHash] = entry;
            changed = true;
        }

        // Same line endings as before, so GitHub shows only the license that changed.
        return changed ? (root.ToJsonString(Indented) + (json.EndsWith('\n') ? "\n" : "")).ReplaceLineEndings(json.Contains("\r\n") ? "\r\n" : "\n") : null;
    }

    private static string? Value(JsonNode? entry, string name) =>
        entry is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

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

    public async Task UpdateAsync(LicenseEntry? add, string? removeHash, CancellationToken cancellationToken)
    {
        if (LicenseDocument.Change(await ReadTextAsync(cancellationToken), add, removeHash) is { } changed)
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

    public async Task UpdateAsync(LicenseEntry? add, string? removeHash, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (text, sha) = await FetchAsync(cancellationToken);
            if (LicenseDocument.Change(text, add, removeHash) is not { } changed)
            {
                return;
            }

            using var request = Request(HttpMethod.Put, Url);
            // The history of the list is public, so no names go into the message.
            request.Content = JsonContent.Create(new
            {
                message = add is null ? "Remove a license" : removeHash is null ? "Add a license" : "Replace a license",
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
