using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace CleanCutPDF.Server;

/// <summary>
/// The admin's password and sign-ins. The password is only stored as a slow salted hash (PBKDF2); a sign-in is a random
/// token in a cookie that page scripts cannot read, plus a second token that every change has to send in a header.
/// </summary>
public sealed class AdminAuth(ServerOptions options, TimeProvider clock)
{
    public const string Cookie = "cleancut_admin";
    public const string CsrfHeader = "X-CSRF-Token";
    public const int MinimumPasswordLength = 12;
    private const int Iterations = 600_000;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AbsoluteLimit = TimeSpan.FromHours(12);
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);

    private sealed record PasswordFile(string Salt, string Hash, int Iterations);

    private sealed record Session(string Csrf, string PasswordHash, DateTimeOffset Started, DateTimeOffset LastUsed);

    private sealed record Failures(int Count, DateTimeOffset Last);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, Failures> _failures = new();
    private readonly SemaphoreSlim _hashing = new(2, 2); // A flood of sign-ins cannot use up the processor.

    private string PasswordPath => Path.Combine(options.Folder, "admin.json");

    public bool IsSetUp => File.Exists(PasswordPath);

    public async Task SetPasswordAsync(string password)
    {
        if (password.Length < MinimumPasswordLength)
        {
            throw ApiException.Invalid($"The password needs at least {MinimumPasswordLength} characters.");
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        await PrivateFiles.WriteAsync(PasswordPath,
            JsonSerializer.Serialize(new PasswordFile(Convert.ToBase64String(salt), Convert.ToBase64String(Derive(password, salt, Iterations)), Iterations), Json.Options));
    }

    public async Task<(string Token, string Csrf)> SignInAsync(string? password, string address)
    {
        var now = clock.GetUtcNow();
        if (_failures.TryGetValue(address, out var failures))
        {
            if (now - failures.Last >= Lockout)
            {
                _failures.TryRemove(address, out _);
            }
            else if (failures.Count >= options.LoginAttempts)
            {
                throw new ApiException(429, "locked", "Too many wrong passwords. Try again in 15 minutes.");
            }
        }

        var saved = ReadPassword() ?? throw new ApiException(503, "not_set_up", "No admin password is set. Run the server once with “set-password”.");

        // Counted before checking, so many guesses sent at the same moment do not get around the limit.
        _failures.AddOrUpdate(address, new Failures(1, now), (_, f) => new Failures(f.Count + 1, now));
        await _hashing.WaitAsync();
        bool correct;
        try
        {
            correct = password is { Length: > 0 and <= 1000 } && CryptographicOperations.FixedTimeEquals(
                Derive(password, Convert.FromBase64String(saved.Salt), saved.Iterations), Convert.FromBase64String(saved.Hash));
        }
        finally
        {
            _hashing.Release();
        }

        if (!correct)
        {
            throw new ApiException(401, "wrong_password", "That password is not right.");
        }

        _failures.TryRemove(address, out _);
        foreach (var old in _sessions.Where(s => !IsCurrent(s.Value, saved)).ToList())
        {
            _sessions.TryRemove(old);
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _sessions[Input.Hash(token)] = new Session(csrf, saved.Hash, now, now);
        return (token, csrf);
    }

    /// <summary>The session's CSRF token, or null when not signed in. Changing the password ends every session.</summary>
    /// <param name="isUse">False for the page's own look for news, which must not keep a forgotten session open.</param>
    public string? Check(string? token, bool isUse = true)
    {
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(Input.Hash(token), out var session))
        {
            return null;
        }

        if (!IsCurrent(session, ReadPassword()))
        {
            _sessions.TryRemove(Input.Hash(token), out _);
            return null;
        }

        if (isUse)
        {
            _sessions.TryUpdate(Input.Hash(token), session with { LastUsed = clock.GetUtcNow() }, session);
        }

        return session.Csrf;
    }

    public void SignOut(string? token)
    {
        if (!string.IsNullOrEmpty(token))
        {
            _sessions.TryRemove(Input.Hash(token), out _);
        }
    }

    private bool IsCurrent(Session session, PasswordFile? password)
    {
        var now = clock.GetUtcNow();
        return password?.Hash == session.PasswordHash && now - session.LastUsed < IdleLimit && now - session.Started < AbsoluteLimit;
    }

    private PasswordFile? ReadPassword() =>
        IsSetUp ? JsonSerializer.Deserialize<PasswordFile>(File.ReadAllText(PasswordPath), Json.Options) : null;

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
}
