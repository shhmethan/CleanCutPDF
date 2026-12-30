using System.Security.Cryptography;
using System.Text.Json;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;

namespace CleanCutPDF.Core.Feedback;

/// <param name="Message">The feedback this answers.</param>
public sealed record FeedbackReply(string Id, string Text, DateTimeOffset SentUtc, string Message, bool IsRead = false);

/// <summary>
/// Answers to feedback sent from this computer. Every message carries the hash of a random secret made
/// here, and only the secret opens the answers, so nobody else can read them. The secret says nothing
/// about the computer or its license. Answers are kept on disk: the server is not always on.
/// </summary>
public sealed class FeedbackReplies(ServerConnection server, AppPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Saved(string Secret, IReadOnlyList<FeedbackReply> Replies);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Saved? _saved;

    /// <summary>Feedback was sent from here before, so an answer can come.</summary>
    public bool CanHaveReplies => _saved is not null;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<FeedbackReply> Items => _saved?.Replies.OrderByDescending(r => r.SentUtc).ToList() ?? [];

    public Task LoadAsync() => LockedAsync(() => Task.FromResult(true));

    /// <summary>Goes with each message. The secret is saved first, so an answer can never come for a secret that was lost.</summary>
    public Task<string> GetSecretHashAsync() => LockedAsync(async () =>
    {
        if (_saved is null)
        {
            await SaveAsync(new Saved(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), []));
        }

        return LicenseService.HashKey(_saved!.Secret);
    });

    /// <summary>Collects new answers. The server hears that they arrived only after they are saved here.</summary>
    /// <returns>How many are new.</returns>
    public Task<int> CheckAsync(CancellationToken cancellationToken = default) => LockedAsync(async () =>
    {
        if (_saved is null)
        {
            return 0;
        }

        var received = await server.SendAsync<List<FeedbackReply>>(HttpMethod.Get, "api/feedback/replies", secret: _saved.Secret,
            cancellationToken: cancellationToken) ?? [];
        if (received.Count == 0)
        {
            return 0;
        }

        var added = received.Where(r => _saved.Replies.All(known => known.Id != r.Id)).Select(r => r with { IsRead = false }).ToList();
        if (added.Count > 0)
        {
            await SaveAsync(_saved with { Replies = [.. _saved.Replies, .. added] });
        }

        try
        {
            await server.SendAsync<object>(HttpMethod.Post, "api/feedback/replies/received",
                ServerConnection.Json(new { ids = received.Select(r => r.Id) }), _saved.Secret, cancellationToken);
        }
        catch (ServerException)
        {
            // It offers them again next time, and they are recognized.
        }

        return added.Count;
    });

    public Task MarkAllReadAsync() => LockedAsync(async () =>
    {
        if (_saved?.Replies.Any(r => !r.IsRead) == true)
        {
            await SaveAsync(_saved with { Replies = _saved.Replies.Select(r => r with { IsRead = true }).ToList() });
        }

        return true;
    });

    public Task RemoveAsync(FeedbackReply reply) => LockedAsync(async () =>
    {
        if (_saved is not null)
        {
            await SaveAsync(_saved with { Replies = _saved.Replies.Where(r => r.Id != reply.Id).ToList() });
        }

        return true;
    });

    /// <summary>One thing at a time, on what is saved.</summary>
    private async Task<T> LockedAsync<T>(Func<Task<T>> work)
    {
        await _gate.WaitAsync();
        try
        {
            if (_saved is null && File.Exists(paths.FeedbackRepliesFile))
            {
                try
                {
                    _saved = JsonSerializer.Deserialize<Saved>(await File.ReadAllTextAsync(paths.FeedbackRepliesFile), JsonOptions)
                        is { Secret.Length: > 0, Replies: not null } saved ? saved : null;
                }
                catch (JsonException)
                {
                    // Damaged: the next message starts a new one.
                }
            }

            return await work();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveAsync(Saved saved)
    {
        paths.EnsureCreated();
        await AtomicFile.WriteAllTextAsync(paths.FeedbackRepliesFile, JsonSerializer.Serialize(saved, JsonOptions));
        _saved = saved;
    }
}
