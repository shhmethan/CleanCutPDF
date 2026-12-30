using System.Text.Json;
using CleanCutPDF.Core.Infrastructure;

namespace CleanCutPDF.Core.Feedback;

/// <param name="Problem">Why the server refused it, or null while it only waits for the server to be online.</param>
public sealed record WaitingFeedback(string ClientId, FeedbackKind Kind, string Name, string Message, string AppVersion,
    IReadOnlyList<string> FileNames, DateTimeOffset SavedUtc, string? Problem = null);

/// <summary>
/// Feedback written while the server was off. The server runs on a computer that is not always on, so
/// messages wait here, on disk, until it answers. Sending again never makes a second copy.
/// </summary>
public sealed class FeedbackOutbox(FeedbackClient client, AppPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private string Folder(string clientId) => Path.Combine(paths.OutboxDirectory, Guid.ParseExact(clientId, "N").ToString("N"));

    private Task SaveAsync(WaitingFeedback item) =>
        AtomicFile.WriteAllTextAsync(Path.Combine(Folder(item.ClientId), "message.json"), JsonSerializer.Serialize(item, JsonOptions));

    public async Task AddAsync(FeedbackMessage message, string appVersion)
    {
        var folder = Folder(message.ClientId);
        Directory.CreateDirectory(folder);
        for (var i = 0; i < message.Files.Count; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, $"{i}.bin"), message.Files[i].Content);
        }

        // Last: a message counts only once everything it needs is there.
        await SaveAsync(new WaitingFeedback(message.ClientId, message.Kind, message.Name, message.Message, appVersion,
            message.Files.Select(f => f.Name).ToList(), DateTimeOffset.UtcNow));
    }

    /// <summary>Oldest first.</summary>
    public async Task<IReadOnlyList<WaitingFeedback>> ListAsync()
    {
        var items = new List<WaitingFeedback>();
        foreach (var file in Directory.Exists(paths.OutboxDirectory)
                     ? Directory.GetFiles(paths.OutboxDirectory, "message.json", SearchOption.AllDirectories) : [])
        {
            try
            {
                if (JsonSerializer.Deserialize<WaitingFeedback>(await File.ReadAllTextAsync(file), JsonOptions) is { ClientId: not null, FileNames: not null } item
                    && Path.GetFileName(Path.GetDirectoryName(file)) == item.ClientId)
                {
                    items.Add(item);
                }
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                // One unreadable message must not hold up the others.
            }
        }

        return items.OrderBy(i => i.SavedUtc).ToList();
    }

    public async Task<FeedbackMessage> OpenAsync(WaitingFeedback item)
    {
        var files = new List<FeedbackFile>();
        for (var i = 0; i < item.FileNames.Count; i++)
        {
            files.Add(new FeedbackFile(item.FileNames[i], await File.ReadAllBytesAsync(Path.Combine(Folder(item.ClientId), $"{i}.bin"))));
        }

        return new FeedbackMessage(item.ClientId, item.Kind, item.Name, "", item.Message, files);
    }

    public void Remove(WaitingFeedback item)
    {
        if (Directory.Exists(Folder(item.ClientId)))
        {
            Directory.Delete(Folder(item.ClientId), recursive: true);
        }
    }

    /// <summary>Asks whether the server is on and, if so, sends what waits.</summary>
    /// <returns>How many messages were sent.</returns>
    public async Task<int> SendAllAsync(CancellationToken cancellationToken = default)
    {
        var waiting = (await ListAsync()).Where(i => i.Problem is null).ToList();
        if (waiting.Count == 0 || !await client.IsOnlineAsync(cancellationToken))
        {
            return 0;
        }

        var sent = 0;
        foreach (var item in waiting)
        {
            try
            {
                await client.SendAsync(await OpenAsync(item), item.AppVersion, cancellationToken);
                Remove(item);
                sent++;
            }
            catch (ServerException error) when (error.TryLater)
            {
                break; // Went off again, or is busy.
            }
            catch (ServerException error)
            {
                await SaveAsync(item with { Problem = error.Message });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                await SaveAsync(item with { Problem = "One of its attachments could not be read." });
            }
        }

        return sent;
    }
}
