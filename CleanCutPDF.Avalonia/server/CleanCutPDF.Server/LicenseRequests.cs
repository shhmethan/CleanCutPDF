using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CleanCutPDF.Server;

/// <summary>What the app sends. Anything else in the message (a price, an end date, a status) has nowhere to go and is ignored.</summary>
public sealed record NewLicenseRequest(string? ClientRequestId, string? SecretHash, string? PublicKey, string? Name, string? Email,
    string? Company, string? Note, string? AppVersion);

public sealed record ApproveRequest(string? Expires, bool NeverExpires, string? LicensedTo, string? Message, bool ConfirmDuplicate);

/// <summary>What the requester may see.</summary>
public sealed record PublicRequestStatus(string Id, RequestStatus Status, string Message, DateOnly? Expires, string? SealedKey);

/// <summary>A new key. Later the admin page asks the <see cref="KeyVault"/> for it.</summary>
public sealed record IssuedKey(string Key, string KeyHash);

public sealed class LicenseRequests(StateStore store, ILicenseList list, KeyVault vault, AuditLog audit, ServerOptions options, TimeProvider clock,
    ILogger<LicenseRequests> logger)
{
    // No 0/O, 1/I/L: a key may be read out or typed from paper.
    private const string KeyAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>One license change at a time, including the trip to GitHub.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    // ───── The requester ─────

    public async Task<PublicRequestStatus> SubmitAsync(NewLicenseRequest input, string? address)
    {
        var request = new LicenseRequest
        {
            Id = Input.NewId("LR"),
            ClientRequestId = Input.ClientId(input.ClientRequestId),
            SecretHash = Input.Sha256Hex(input.SecretHash, "The request secret"),
            PublicKey = Input.PublicKey(input.PublicKey),
            Name = Input.Line(input.Name, "Name", 100),
            Email = Input.Email(input.Email),
            Company = Input.Line(input.Company, "Company", 100),
            Note = Input.Text(input.Note, "Note", 1000),
            AppVersion = Input.Line(input.AppVersion, "App version", 40, required: false),
            CreatedUtc = clock.GetUtcNow()
        };

        var (saved, created) = await store.ChangeAsync(state =>
        {
            // Sent twice (a double click, or the first answer was lost): the same request, not a second one.
            if (state.Requests.Find(r => r.ClientRequestId == request.ClientRequestId) is { } existing)
            {
                return Input.SameHash(existing.SecretHash, request.SecretHash) ? (existing, false)
                    : throw new ApiException(409, "conflict", "That request already exists.");
            }

            if (state.Requests.Count(r => r.Status == RequestStatus.Pending) >= options.MaxPendingRequests)
            {
                throw new ApiException(503, "busy", "Too many requests are waiting. Try again later.");
            }

            state.Requests.Add(request);
            return (request, true);
        });
        if (created)
        {
            audit.Write("license.requested", saved.Id, null, address);
        }

        return ToPublic(saved);
    }

    public PublicRequestStatus GetForRequester(string id, string? secret) => ToPublic(FindForRequester(store.Read(), id, secret));

    /// <summary>The app has the key and it works, so the server's sealed copy is thrown away.</summary>
    public Task ConfirmReceivedAsync(string id, string? secret) => store.ChangeAsync(state =>
    {
        var request = FindForRequester(state, id, secret);
        if (request.SealedKey is not null)
        {
            request.SealedKey = null;
            request.DeliveredUtc = clock.GetUtcNow();
        }

        return true;
    });

    private static LicenseRequest FindForRequester(ServerState state, string id, string? secret)
    {
        var request = state.Requests.Find(r => r.Id == id);
        // The same answer for a wrong ID and a wrong secret, so IDs cannot be tried out.
        return request is not null && secret is { Length: <= 200 } && Input.SameHash(request.SecretHash, Input.Hash(secret))
            ? request
            : throw ApiException.NotFound();
    }

    private static PublicRequestStatus ToPublic(LicenseRequest r) =>
        new(r.Id, r.Status, r.MessageToRequester, r.Status == RequestStatus.Approved ? r.Expires : null,
            r.Status == RequestStatus.Approved ? r.SealedKey : null);

    // ───── The admin ─────

    public async Task<IssuedKey> ApproveAsync(string id, ApproveRequest input, string? address)
    {
        var expires = ParseExpiry(input);
        var message = Input.Text(input.Message, "Message", 1000);
        await _gate.WaitAsync();
        try
        {
            var state = store.Read();
            var request = Find(state, id);
            if (request.Status != RequestStatus.Pending)
            {
                throw new ApiException(409, "already_decided", $"This request is already {request.Status.ToString().ToLowerInvariant()}. No key was generated.");
            }

            var licensedTo = Input.Line(string.IsNullOrWhiteSpace(input.LicensedTo) ? request.Company : input.LicensedTo, "Licensed to", 100);
            if (!input.ConfirmDuplicate && ActiveWithSameEmail(state, request) is { } other)
            {
                throw new ApiException(409, "active_license",
                    $"{request.Email} already has an active license ({other.Id}). Approve anyway to give them a second one.");
            }

            var issued = await IssueAsync(request, licensedTo, expires, replaces: null, moveApps: false);
            await store.ChangeAsync(s => Find(s, id).MessageToRequester = message);
            audit.Write("license.approved", id, $"key {issued.KeyHash[..12]}…, expires {expires?.ToString("yyyy-MM-dd") ?? "never"}", address);
            return issued;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A new key for any license, also one that was added by hand. The old key stops working in the same update.</summary>
    /// <param name="moveApps">Apps that already use the license switch to the new key by themselves.</param>
    public async Task<IssuedKey> ReplaceAsync(string? keyHash, bool moveApps, string? address)
    {
        var hash = Input.Sha256Hex(keyHash, "The license hash");
        await _gate.WaitAsync();
        try
        {
            RequireFinished(hash);
            var request = store.Read().Requests.Find(r => r.KeyHash == hash && r.Status == RequestStatus.Approved);
            var issued = request is null
                ? await ReplaceUnrequestedAsync(hash, moveApps)
                : await IssueAsync(request, request.LicensedTo ?? request.Company, request.Expires, hash, moveApps);
            audit.Write("license.replaced", request?.Id,
                $"key {hash[..12]}… replaced by {issued.KeyHash[..12]}…, apps {(moveApps ? "switch by themselves" : "need the new key entered")}", address);
            return issued;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>There is no request to note the change on, but the key is saved before it is published, so it cannot get lost.</summary>
    private async Task<IssuedKey> ReplaceUnrequestedAsync(string hash, bool moveApps)
    {
        var entry = (await ReadListAsync()).FirstOrDefault(l => l.KeyHash == hash) ?? throw ApiException.NotFound();
        var key = NewKey();
        var newHash = Input.Hash(key);
        await vault.SaveAsync(key);
        try
        {
            await PublishAsync(entry with { KeyHash = newHash }, hash, moveApps);
        }
        catch (ApiException error)
        {
            bool published;
            try
            {
                published = (await ReadListAsync()).Any(l => l.KeyHash == newHash);
            }
            catch (ApiException)
            {
                throw new ApiException(502, "unfinished",
                    "The license list could not be reached, so it is not known whether the key was replaced. Refresh the Licenses page once the connection works: it shows the current key.");
            }

            if (!published)
            {
                await vault.RemoveAsync(newHash);
                throw new ApiException(502, "not_published", $"Nothing was changed. {error.Message}");
            }
        }

        await vault.RemoveAsync(hash);
        return new IssuedKey(key, newHash);
    }

    private void RequireFinished(string hash)
    {
        if (store.Read().Requests.Any(r => r.Issue is { } issue && (issue.KeyHash == hash || issue.Replaces == hash)))
        {
            throw new ApiException(409, "unfinished", "This license has an unfinished change. Choose Finish on its request first.");
        }
    }

    public async Task RejectAsync(string id, string? message, string? address)
    {
        var text = Input.Text(message, "Message", 1000);
        await _gate.WaitAsync();
        try
        {
            await store.ChangeAsync(state =>
            {
                var request = Find(state, id);
                if (request.Status != RequestStatus.Pending || request.Issue is not null)
                {
                    throw new ApiException(409, "already_decided", "This request has already been decided or is being approved.");
                }

                request.Status = RequestStatus.Rejected;
                request.DecidedUtc = clock.GetUtcNow();
                request.MessageToRequester = text;
                return true;
            });
            audit.Write("license.rejected", id, null, address);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes any license out of the list, including ones that were added by hand.</summary>
    public async Task RevokeAsync(string? keyHash, string? address)
    {
        var hash = Input.Sha256Hex(keyHash, "The license hash");
        await _gate.WaitAsync();
        try
        {
            RequireFinished(hash);

            var known = (await ReadListAsync()).Any(l => l.KeyHash == hash);
            var request = store.Read().Requests.Find(r => r.KeyHash == hash);
            if (!known && request is not { Status: RequestStatus.Approved })
            {
                throw ApiException.NotFound();
            }

            await PublishAsync(null, hash, moveApps: false);
            await vault.RemoveAsync(hash);
            await store.ChangeAsync(state =>
            {
                foreach (var match in state.Requests.Where(r => r.KeyHash == hash))
                {
                    match.Status = RequestStatus.Revoked;
                    match.DecidedUtc = clock.GetUtcNow();
                    match.SealedKey = null;
                }

                return true;
            });
            audit.Write("license.revoked", request?.Id, $"key {hash[..12]}…", address);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Changes the name an app shows as "Licensed to", also for licenses that were added by hand.</summary>
    public async Task RenameAsync(string? keyHash, string? name, string? address)
    {
        var hash = Input.Sha256Hex(keyHash, "The license hash");
        var licensedTo = Input.Line(name, "Licensed to", 100);
        await _gate.WaitAsync();
        try
        {
            RequireFinished(hash);

            await RequireListedAsync(hash);
            await PublishAsync(token => list.RenameAsync(hash, licensedTo, token));
            var request = await store.ChangeAsync(state =>
            {
                var match = state.Requests.Find(r => r.KeyHash == hash);
                match?.LicensedTo = licensedTo;
                return match;
            });
            audit.Write("license.renamed", request?.Id, $"key {hash[..12]}…, now “{licensedTo}”", address);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ShowKeyAsync(string? keyHash, string? address)
    {
        var hash = Input.Sha256Hex(keyHash, "The license hash");
        var key = await vault.OpenAsync(hash)
            ?? throw new ApiException(404, "key_not_saved", "This key is not saved on the server. If you have it, add it with Add Key.");
        audit.Write("license.key_shown", store.Read().Requests.Find(r => r.KeyHash == hash)?.Id, $"key {hash[..12]}…", address);
        return key;
    }

    /// <summary>Saves a key from before keys were kept. Only the real key of that license is accepted.</summary>
    public async Task AddKeyAsync(string? keyHash, string? key, string? address)
    {
        var hash = Input.Sha256Hex(keyHash, "The license hash");
        var text = Input.Line(key, "License key", 200);
        if (!Input.SameHash(Input.Hash(text), hash))
        {
            throw ApiException.Invalid("That is not the key of this license.");
        }

        await _gate.WaitAsync();
        try
        {
            await RequireListedAsync(hash);
            await vault.SaveAsync(text);
            audit.Write("license.key_saved", store.Read().Requests.Find(r => r.KeyHash == hash)?.Id, $"key {hash[..12]}…", address);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RequireListedAsync(string hash)
    {
        if ((await ReadListAsync()).All(l => l.KeyHash != hash))
        {
            throw ApiException.NotFound();
        }
    }

    /// <summary>
    /// Settles an approval that was cut off (a crash, or GitHub's answer was lost) by looking at the list:
    /// the key is there, so the approval went through, or it is not, so the request is as it was before.
    /// </summary>
    public async Task FinishAsync(string id, string? address)
    {
        await _gate.WaitAsync();
        try
        {
            var request = Find(store.Read(), id);
            if (request.Issue is not null)
            {
                var published = await SettleAsync(request.Id, request.Issue);
                audit.Write("license.settled", id, published ? "the key is in the list" : "the key is not in the list; nothing changed", address);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<string> SetNotesAsync(string id, string? notes) =>
        store.ChangeAsync(state => Find(state, id).AdminNotes = Input.Text(notes, "Notes", 4000));

    public async Task<IReadOnlyList<LicenseEntry>> ReadListAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await list.ReadAsync(timeout.Token);
        }
        catch (Exception error) when (IsListFailure(error))
        {
            logger.LogError(error, "The license list could not be read");
            throw new ApiException(502, "list_unavailable", $"The license list could not be read. {Explain(error)}");
        }
    }

    public LicenseRequest Get(string id) => Find(store.Read(), id);

    public static LicenseRequest? ActiveWithSameEmail(ServerState state, LicenseRequest request) => state.Requests.Find(r =>
        r.Id != request.Id && r.Status == RequestStatus.Approved && r.Email.Equals(request.Email, StringComparison.OrdinalIgnoreCase));

    // ───── Issuing ─────

    private async Task<IssuedKey> IssueAsync(LicenseRequest request, string licensedTo, DateOnly? expires, string? replaces, bool moveApps)
    {
        if (request.Issue is not null)
        {
            throw new ApiException(409, "unfinished", "An earlier approval of this request did not finish. Choose Finish first.");
        }

        var key = NewKey();
        var issue = new PendingIssue(Input.Hash(key), Seal(key, request.PublicKey), expires, licensedTo, replaces, clock.GetUtcNow());

        // Written down first: whatever happens next, the server knows which key may have been published.
        await vault.SaveAsync(key);
        await store.ChangeAsync(state => Find(state, request.Id).Issue = issue);
        try
        {
            await PublishAsync(new LicenseEntry(issue.KeyHash, licensedTo, expires?.ToString("yyyy-MM-dd")), replaces, moveApps);
        }
        catch (ApiException error)
        {
            bool published;
            try
            {
                published = await SettleAsync(request.Id, issue);
            }
            catch (ApiException)
            {
                throw new ApiException(502, "unfinished",
                    "The license list could not be reached, so it is not known whether the license was added. Choose Finish on this request once the connection works.");
            }

            if (!published)
            {
                throw new ApiException(502, "not_published", $"Nothing was changed. {error.Message}");
            }

            return new IssuedKey(key, issue.KeyHash); // Only the answer was lost; the update went through.
        }

        await CompleteAsync(request.Id, issue, published: true);
        return new IssuedKey(key, issue.KeyHash);
    }

    private async Task<bool> SettleAsync(string id, PendingIssue issue)
    {
        var published = (await ReadListAsync()).Any(l => l.KeyHash == issue.KeyHash);
        await CompleteAsync(id, issue, published);
        return published;
    }

    private async Task CompleteAsync(string id, PendingIssue issue, bool published)
    {
        await store.ChangeAsync(state => Complete(Find(state, id), issue, published));
        if ((published ? issue.Replaces : issue.KeyHash) is { } dead)
        {
            await vault.RemoveAsync(dead);
        }
    }

    private bool Complete(LicenseRequest request, PendingIssue issue, bool published)
    {
        request.Issue = null;
        if (published)
        {
            request.Status = RequestStatus.Approved;
            request.DecidedUtc = clock.GetUtcNow();
            request.KeyHash = issue.KeyHash;
            request.SealedKey = issue.SealedKey;
            request.DeliveredUtc = null;
            request.Expires = issue.Expires;
            request.LicensedTo = issue.Company;
        }

        return true;
    }

    private Task PublishAsync(LicenseEntry? add, string? removeHash, bool moveApps) =>
        PublishAsync(token => list.UpdateAsync(add, removeHash, moveApps, token));

    private async Task PublishAsync(Func<CancellationToken, Task> update)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await update(timeout.Token);
        }
        catch (Exception error) when (IsListFailure(error))
        {
            logger.LogError(error, "The license list could not be updated");
            throw new ApiException(502, "list_unavailable", $"The license list could not be updated. {Explain(error)}");
        }
    }

    private static bool IsListFailure(Exception error) =>
        error is HttpRequestException or IOException or JsonException or FormatException or OperationCanceledException or UnauthorizedAccessException
            or InvalidOperationException or KeyNotFoundException;

    private static string Explain(Exception error) => error switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound } =>
            "GitHub refused access: check the token and its permissions.",
        HttpRequestException { StatusCode: not null } => error.Message,
        JsonException => "The file is not in the expected format.",
        _ => "Check the connection and try again."
    };

    private DateOnly? ParseExpiry(ApproveRequest input)
    {
        if (input.NeverExpires)
        {
            return string.IsNullOrEmpty(input.Expires) ? null : throw ApiException.Invalid("Choose an expiration date or “never expires”, not both.");
        }

        if (!DateOnly.TryParseExact(input.Expires, "yyyy-MM-dd", out var date))
        {
            throw ApiException.Invalid("Choose an expiration date, or tick “never expires”.");
        }

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        return date >= today && date <= today.AddYears(20) ? date
            : throw ApiException.Invalid("The expiration date must be between today and 20 years from now.");
    }

    private static LicenseRequest Find(ServerState state, string id) => state.Requests.Find(r => r.Id == id) ?? throw ApiException.NotFound();

    /// <summary>25 random characters: about 123 bits, far beyond guessing.</summary>
    private static string NewKey() => "CCP-" + string.Join('-', Enumerable.Range(0, 5).Select(_ => RandomNumberGenerator.GetString(KeyAlphabet, 5)));

    private static string Seal(string key, string publicKey)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(key), RSAEncryptionPadding.OaepSHA256));
    }
}
