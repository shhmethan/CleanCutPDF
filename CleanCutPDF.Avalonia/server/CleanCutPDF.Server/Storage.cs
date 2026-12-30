using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanCutPDF.Server;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static readonly JsonSerializerOptions Line = new(Options) { WriteIndented = false };
}

public static class PrivateFiles
{
    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Writes through a temporary file, so a crash or power loss leaves the old file or the new one, never half of one.</summary>
    public static async Task WriteAsync(string path, string text)
    {
        CreateFolder(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(text);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

/// <summary>All requests and feedback, in one JSON file. One change at a time; a change that cannot be saved is not kept.</summary>
public sealed class StateStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _file;
    private string _saved;

    public StateStore(ServerOptions options)
    {
        PrivateFiles.CreateFolder(options.Folder);
        _file = Path.Combine(options.Folder, "state.json");
        _saved = File.Exists(_file) ? File.ReadAllText(_file) : "{}";
        _ = Parse(_saved); // A damaged file stops the server here instead of being replaced by an empty one.
    }

    private static ServerState Parse(string json) =>
        JsonSerializer.Deserialize<ServerState>(json, Json.Options) ?? throw new JsonException("state.json is empty.");

    /// <summary>A private copy: changing it changes nothing.</summary>
    public ServerState Read() => Parse(Volatile.Read(ref _saved));

    public async Task<T> ChangeAsync<T>(Func<ServerState, T> change)
    {
        await _gate.WaitAsync();
        try
        {
            var state = Read();
            var result = change(state);
            var json = JsonSerializer.Serialize(state, Json.Options);
            await PrivateFiles.WriteAsync(_file, json);
            Volatile.Write(ref _saved, json);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record AuditEntry(DateTimeOffset WhenUtc, string Action, string? Subject, string? Detail, string? Address);

/// <summary>What was done and when, one JSON object per line, only ever added to. Never contains a license key.</summary>
public sealed class AuditLog(ServerOptions options, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly string _file = Path.Combine(options.Folder, "audit.jsonl");

    public void Write(string action, string? subject = null, string? detail = null, string? address = null)
    {
        var line = JsonSerializer.Serialize(new AuditEntry(clock.GetUtcNow(), action, subject, detail, address), Json.Line);
        lock (_lock)
        {
            PrivateFiles.CreateFolder(options.Folder);
            File.AppendAllText(_file, line + "\n");
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<AuditEntry> Read(int limit)
    {
        lock (_lock)
        {
            return !File.Exists(_file) ? [] : File.ReadLines(_file).TakeLast(limit).Reverse()
                .Select(line => JsonSerializer.Deserialize<AuditEntry>(line, Json.Line)!).ToList();
        }
    }
}
