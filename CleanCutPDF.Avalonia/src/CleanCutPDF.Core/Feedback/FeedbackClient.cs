using CleanCutPDF.Core.Infrastructure;

namespace CleanCutPDF.Core.Feedback;

public enum FeedbackKind { Problem, Idea, Question, Other }

/// <summary>A picture, PDF, or text file to send along. The content is read when it is attached.</summary>
public sealed record FeedbackFile(string Name, byte[] Content);

/// <param name="ClientId">Stays the same when sending is tried again, so a message never arrives twice.</param>
public sealed record FeedbackMessage(string ClientId, FeedbackKind Kind, string Name, string Email, string Message, IReadOnlyList<FeedbackFile> Files);

/// <summary>Sends feedback to the CleanCutPDF server, where only the admin can read it.</summary>
public sealed class FeedbackClient(ServerConnection server, FeedbackReplies replies)
{
    // The server enforces the same limits.
    public const int MaxFiles = 5;
    public const long MaxFileBytes = 15 * 1024 * 1024;
    public const long MaxTotalBytes = 40 * 1024 * 1024;
    public const int MaxMessageLength = 10_000;
    public static readonly IReadOnlyList<string> FileTypes = [".png", ".jpg", ".jpeg", ".pdf", ".txt"];

    private sealed record Answer(string Id);

    public bool IsAvailable => server.IsConfigured;

    public Task<bool> IsOnlineAsync(CancellationToken cancellationToken = default) => server.IsOnlineAsync(cancellationToken);

    /// <summary>Why a file cannot be added, or null when it can.</summary>
    public static string? Check(string name, long size, IReadOnlyList<FeedbackFile> already) =>
        !FileTypes.Contains(Path.GetExtension(name).ToLowerInvariant()) ? $"“{name}” cannot be attached. Use a picture (PNG or JPEG), a PDF, or a text file."
        : already.Count >= MaxFiles ? $"You can attach up to {MaxFiles} files."
        : size == 0 ? $"“{name}” is empty."
        : size > MaxFileBytes ? $"“{name}” is larger than 15 MB."
        : already.Sum(f => (long)f.Content.Length) + size > MaxTotalBytes ? "The attachments are larger than 40 MB together."
        : null;

    /// <returns>The number of the message on the server.</returns>
    public async Task<string> SendAsync(FeedbackMessage message, string appVersion, CancellationToken cancellationToken = default)
    {
        var replyHash = "";
        try
        {
            replyHash = await replies.GetSecretHashAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The message matters more than being able to answer it.
        }

        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in new[]
                 {
                     ("clientId", message.ClientId), ("kind", message.Kind.ToString()), ("name", message.Name), ("email", message.Email),
                     ("message", message.Message), ("appVersion", appVersion), ("replyHash", replyHash)
                 })
        {
            form.Add(new StringContent(value), name);
        }

        foreach (var file in message.Files)
        {
            form.Add(new ByteArrayContent(file.Content), "files", file.Name);
        }

        return (await server.SendAsync<Answer>(HttpMethod.Post, "api/feedback", form, cancellationToken: cancellationToken))?.Id
               ?? throw new ServerException("The server's answer was empty. Try again later.");
    }
}
