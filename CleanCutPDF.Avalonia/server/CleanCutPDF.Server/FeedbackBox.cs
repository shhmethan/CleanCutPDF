using System.Text;

namespace CleanCutPDF.Server;

public sealed record ReplyForSender(string Id, string Text, DateTimeOffset SentUtc, string Message);

/// <summary>Messages, screenshots, and sample PDFs sent from the app's Feedback page.</summary>
public sealed class FeedbackBox(StateStore store, AuditLog audit, ServerOptions options, TimeProvider clock)
{
    public const int MaxFiles = 5;
    public const long MaxFileBytes = 15 * 1024 * 1024;
    public const long MaxTotalBytes = 40 * 1024 * 1024;

    public const int MaxReplies = 50;

    /// <summary>One at a time, so two large messages cannot both slip under the storage limit.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string AttachmentsFolder => Path.Combine(options.Folder, "attachments");

    public async Task<string> SubmitAsync(IFormCollection form, string? address)
    {
        var clientId = Input.ClientId(form["clientId"]);
        if (!Enum.GetNames<FeedbackKind>().Contains(form["kind"].ToString()))
        {
            throw ApiException.Invalid("Choose what kind of feedback this is.");
        }

        var kind = Enum.Parse<FeedbackKind>(form["kind"].ToString());
        var name = Input.Line(form["name"], "Name", 100, required: false);
        var email = Input.Email(form["email"], required: false);
        var message = Input.Text(form["message"], "Message", 10_000, required: true);
        var version = Input.Line(form["appVersion"], "App version", 40, required: false);
        var replyHash = form["replyHash"].ToString() is { Length: > 0 } hash ? Input.Sha256Hex(hash, "The reply code") : "";
        if (form.Files.Count > MaxFiles)
        {
            throw ApiException.Invalid($"Attach at most {MaxFiles} files.");
        }

        if (form.Files.Any(f => f.Length > MaxFileBytes) || form.Files.Sum(f => f.Length) > MaxTotalBytes)
        {
            throw new ApiException(413, "too_large", "The attachments are too large (15 MB each, 40 MB together).");
        }

        await _gate.WaitAsync();
        string? folder = null;
        try
        {
            var state = store.Read();
            if (state.Feedback.Find(f => f.ClientId == clientId) is { } existing)
            {
                return existing.Id; // Sent again because the first answer was lost.
            }

            var stored = state.Feedback.Sum(f => f.Attachments.Sum(a => a.Size));
            if (state.Feedback.Count >= options.MaxFeedback || stored + form.Files.Sum(f => f.Length) > options.MaxAttachmentStorageBytes)
            {
                throw new ApiException(503, "full", "The feedback box is full. Please tell Ethan another way.");
            }

            var id = Input.NewId("FB");
            var attachments = new List<Attachment>();
            foreach (var file in form.Files)
            {
                using var memory = new MemoryStream();
                await file.CopyToAsync(memory);
                var bytes = memory.ToArray();
                var type = DetectType(bytes) ?? throw ApiException.Invalid($"“{CleanName(file.FileName)}” is not a PDF, PNG, JPEG, or text file.");
                folder = Path.Combine(AttachmentsFolder, id);
                PrivateFiles.CreateFolder(folder);
                // Stored under a number: the sender's file name never becomes a path.
                await File.WriteAllBytesAsync(Path.Combine(folder, $"{attachments.Count}.bin"), bytes);
                attachments.Add(new Attachment(CleanName(file.FileName), type, bytes.Length));
            }

            await store.ChangeAsync(s =>
            {
                s.Feedback.Add(new FeedbackItem
                {
                    Id = id, ClientId = clientId, Kind = kind, Name = name, Email = email, Message = message, AppVersion = version,
                    CreatedUtc = clock.GetUtcNow(), Attachments = attachments, ReplyHash = replyHash
                });
                return true;
            });
            folder = null;
            audit.Write("feedback.received", id, $"{attachments.Count} attachment(s)", address);
            return id;
        }
        finally
        {
            if (folder is not null)
            {
                Directory.Delete(folder, recursive: true); // Nothing is left behind by a message that was not accepted.
            }

            _gate.Release();
        }
    }

    public (string Path, Attachment Info) OpenAttachment(string id, int index)
    {
        var item = Find(store.Read(), id);
        if (index < 0 || index >= item.Attachments.Count)
        {
            throw ApiException.NotFound();
        }

        return (Path.Combine(AttachmentsFolder, item.Id, $"{index}.bin"), item.Attachments[index]);
    }

    public Task UpdateAsync(string id, FeedbackStatus? status, string? notes) => store.ChangeAsync(state =>
    {
        var item = Find(state, id);
        item.Status = status ?? item.Status;
        item.AdminNotes = notes is null ? item.AdminNotes : Input.Text(notes, "Notes", 4000);
        return true;
    });

    public async Task ReplyAsync(string id, string? text, string? address)
    {
        await store.ChangeAsync(state =>
        {
            var item = Find(state, id);
            if (item.ReplyHash.Length == 0)
            {
                throw new ApiException(409, "no_reply", "This message was sent with an older version of CleanCutPDF, which cannot receive replies.");
            }

            if (item.Replies.Count >= MaxReplies)
            {
                throw ApiException.Invalid($"A message can have at most {MaxReplies} replies.");
            }

            item.Replies.Add(new FeedbackReply { Id = Input.NewId("RE"), Text = Input.Text(text, "Reply", 4000, required: true), SentUtc = clock.GetUtcNow() });
            return true;
        });
        audit.Write("feedback.replied", id, null, address);
    }

    /// <summary>What the app with this secret has not collected yet.</summary>
    public IReadOnlyList<ReplyForSender> RepliesFor(string? secret) => OwnedBy(store.Read(), secret)
        .SelectMany(f => f.Replies.Where(r => r.DeliveredUtc is null).Select(r => new ReplyForSender(r.Id, r.Text, r.SentUtc, f.Message)))
        .ToList();

    public async Task ConfirmRepliesAsync(string? secret, IReadOnlyList<string>? ids)
    {
        if (ids is null || !RepliesFor(secret).Any(r => ids.Contains(r.Id)))
        {
            return; // Nothing to write down.
        }

        await store.ChangeAsync(state =>
        {
            foreach (var reply in OwnedBy(state, secret).SelectMany(f => f.Replies).Where(r => r.DeliveredUtc is null && ids.Contains(r.Id)))
            {
                reply.DeliveredUtc = clock.GetUtcNow();
            }

            return true;
        });
    }

    private static IEnumerable<FeedbackItem> OwnedBy(ServerState state, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw ApiException.NotFound();
        }

        var hash = Input.Hash(secret);
        return state.Feedback.Where(f => f.ReplyHash.Length > 0 && Input.SameHash(f.ReplyHash, hash));
    }

    public async Task DeleteAsync(string id, string? address)
    {
        await _gate.WaitAsync();
        try
        {
            var item = Find(store.Read(), id);
            var folder = Path.Combine(AttachmentsFolder, item.Id);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            await store.ChangeAsync(state => state.Feedback.RemoveAll(f => f.Id == id));
            audit.Write("feedback.deleted", id, null, address);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static FeedbackItem Find(ServerState state, string id) => state.Feedback.Find(f => f.Id == id) ?? throw ApiException.NotFound();

    /// <summary>By content, not by name or by what the sender claims.</summary>
    private static string? DetectType(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith("%PDF-"u8))
        {
            return "application/pdf";
        }

        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]))
        {
            return "image/png";
        }

        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return "image/jpeg";
        }

        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return text.Length > 0 && !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? "text/plain" : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string CleanName(string name)
    {
        name = new string(name.Split('/', '\\')[^1].Where(c => !char.IsControl(c) && c is not ('"' or '<' or '>')).ToArray()).Trim();
        return name.Length == 0 ? "attachment" : name.Length > 120 ? name[^120..] : name;
    }
}
