namespace CleanCutPDF.Server;

public enum RequestStatus { Pending, Approved, Rejected, Revoked }

public enum FeedbackStatus { New, InProgress, Done }

public enum FeedbackKind { Problem, Idea, Question, Other }

/// <summary>A key that has been generated but is not confirmed to be in the license list yet.</summary>
public sealed record PendingIssue(string KeyHash, string SealedKey, DateOnly? Expires, string Company, string? Replaces, DateTimeOffset StartedUtc);

/// <summary>A license request. The license key itself is not in here (see KeyVault), only its hash and a copy only the requester can open.</summary>
public sealed class LicenseRequest
{
    public required string Id { get; init; }
    public required string ClientRequestId { get; init; }
    public required string SecretHash { get; init; }
    public required string PublicKey { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
    public required string Company { get; init; }
    public string Note { get; init; } = "";
    public string AppVersion { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }

    public RequestStatus Status { get; set; }
    public DateTimeOffset? DecidedUtc { get; set; }
    public DateOnly? Expires { get; set; }

    /// <summary>The name in the license list. The admin can correct what the requester typed.</summary>
    public string? LicensedTo { get; set; }
    public string? KeyHash { get; set; }
    public string? SealedKey { get; set; }
    public DateTimeOffset? DeliveredUtc { get; set; }
    public PendingIssue? Issue { get; set; }

    /// <summary>Shown to the requester.</summary>
    public string MessageToRequester { get; set; } = "";

    /// <summary>Only shown to the admin.</summary>
    public string AdminNotes { get; set; } = "";
}

public sealed record Attachment(string Name, string ContentType, long Size);

/// <summary>An answer to feedback, waiting until the sender's app collects it.</summary>
public sealed class FeedbackReply
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public DateTimeOffset SentUtc { get; init; }
    public DateTimeOffset? DeliveredUtc { get; set; }
}

public sealed class FeedbackItem
{
    public required string Id { get; init; }
    public required string ClientId { get; init; }
    public FeedbackKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Email { get; init; } = "";
    public required string Message { get; init; }
    public string AppVersion { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public List<Attachment> Attachments { get; init; } = [];
    public FeedbackStatus Status { get; set; }

    /// <summary>The hash of a secret only the sender's app has; it collects the replies. Blank from versions before 2.0.2.</summary>
    public string ReplyHash { get; init; } = "";
    public List<FeedbackReply> Replies { get; init; } = [];
    public string AdminNotes { get; set; } = "";
}

public sealed class ServerState
{
    public List<LicenseRequest> Requests { get; init; } = [];
    public List<FeedbackItem> Feedback { get; init; } = [];
}

/// <summary>An error with a message that is safe to show to the caller.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static ApiException Invalid(string message) => new(400, "invalid", message);
    public static ApiException NotFound() => new(404, "not_found", "That item was not found.");
}
