using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CleanCutPDF.Core.Infrastructure;

namespace CleanCutPDF.Core.Licensing;

public enum LicenseRequestState { Pending, Approved, Rejected, Revoked }

public sealed record LicenseRequestDetails(string Name, string Email, string Company, string Note);

public sealed record LicenseRequestStatus(string Id, LicenseRequestState Status, string? Message, DateOnly? Expires, string? SealedKey);

/// <summary>
/// Asks for a license and collects the key once it is approved. It decides nothing: whether a key
/// is valid is only ever up to <see cref="LicenseService"/> and the published license list.
///
/// The key comes back encrypted for a key pair made on this computer for this one request, so
/// neither the server's files nor anyone who learns the request number can read it.
/// </summary>
public sealed class LicenseRequestClient(ServerConnection server, AppPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <param name="Id">Null until the server has confirmed the request.</param>
    private sealed record SavedRequest(string? Id, string ClientRequestId, string Secret, string PrivateKey, LicenseRequestDetails Details);

    private SavedRequest? _saved;

    public bool IsAvailable => server.IsConfigured;

    /// <summary>The number to mention when asking about the request, once it has been sent.</summary>
    public string? RequestId => _saved?.Id;

    /// <summary>What was typed for a request that is waiting or was never confirmed.</summary>
    public LicenseRequestDetails? Details => _saved?.Details;

    public async Task LoadAsync()
    {
        try
        {
            _saved = File.Exists(paths.LicenseRequestFile)
                ? JsonSerializer.Deserialize<SavedRequest>(await File.ReadAllTextAsync(paths.LicenseRequestFile), JsonOptions)
                : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            _saved = null; // A new request can be sent.
        }
    }

    public async Task<LicenseRequestStatus> SubmitAsync(LicenseRequestDetails details, string appVersion, CancellationToken cancellationToken = default)
    {
        // The same details again (the answer to the first try was lost): the server recognizes it as the same request.
        if (_saved is null || _saved.Details != details)
        {
            using var rsa = RSA.Create(3072);
            _saved = new SavedRequest(null, Guid.NewGuid().ToString("N"), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()), details);
        }

        await SaveAsync(); // Before sending, so an approval can never arrive for a request this computer forgot.
        string publicKey;
        using (var rsa = OpenPrivateKey(_saved))
        {
            publicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        }

        var status = await server.SendAsync<LicenseRequestStatus>(HttpMethod.Post, "api/requests", ServerConnection.Json(new
        {
            _saved.ClientRequestId, SecretHash = LicenseService.HashKey(_saved.Secret), PublicKey = publicKey,
            details.Name, details.Email, details.Company, details.Note, appVersion
        }), cancellationToken: cancellationToken) ?? throw new ServerException("The server's answer was empty. Try again later.");
        _saved = _saved with { Id = status.Id };
        await SaveAsync();
        return status;
    }

    public async Task<LicenseRequestStatus> CheckAsync(CancellationToken cancellationToken = default)
    {
        var saved = _saved is { Id: not null } ? _saved : throw new InvalidOperationException("No request has been sent.");
        return await server.SendAsync<LicenseRequestStatus>(HttpMethod.Get, $"api/requests/{saved.Id}", secret: saved.Secret,
            cancellationToken: cancellationToken) ?? throw new ServerException("The server's answer was empty. Try again later.");
    }

    /// <summary>The license key from an approved request, or null when the server no longer has it.</summary>
    public string? OpenKey(LicenseRequestStatus status)
    {
        if (_saved is null || status is not { Status: LicenseRequestState.Approved, SealedKey: { } sealedKey })
        {
            return null;
        }

        try
        {
            using var rsa = OpenPrivateKey(_saved);
            return Encoding.UTF8.GetString(rsa.Decrypt(Convert.FromBase64String(sealedKey), RSAEncryptionPadding.OaepSHA256));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>After the key works: the server throws its copy away and this computer forgets the request.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        var saved = _saved;
        Forget();
        if (saved?.Id is not null)
        {
            await server.SendAsync<object>(HttpMethod.Post, $"api/requests/{saved.Id}/received", secret: saved.Secret, cancellationToken: cancellationToken);
        }
    }

    public void Forget()
    {
        _saved = null;
        File.Delete(paths.LicenseRequestFile);
    }

    private static RSA OpenPrivateKey(SavedRequest saved)
    {
        var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(saved.PrivateKey), out _);
        return rsa;
    }

    private Task SaveAsync()
    {
        paths.EnsureCreated();
        return AtomicFile.WriteAllTextAsync(paths.LicenseRequestFile, JsonSerializer.Serialize(_saved, JsonOptions));
    }
}
