using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace CleanCutPDF.Server;

/// <summary>
/// The license keys the admin page can show again: hash → encrypted key, in keys.json. On Windows the encryption is
/// tied to the account the server runs under, so a copy of the folder is useless on another computer.
/// </summary>
public sealed class KeyVault(ServerOptions options, IDataProtectionProvider protection)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IDataProtector _protector = protection.CreateProtector("CleanCutPDF.LicenseKeys.v1");
    private readonly string _file = Path.Combine(options.Folder, "keys.json");

    public static void AddTo(IServiceCollection services, ServerOptions options)
    {
        // A fixed name: the default is the program's folder, and moving the program would lose every key.
        var builder = services.AddDataProtection().SetApplicationName("CleanCutPDF.Server")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.Folder, "protection")));
        if (OperatingSystem.IsWindows())
        {
            builder.ProtectKeysWithDpapi();
        }

        services.AddSingleton<KeyVault>();
    }

    public async Task<IReadOnlySet<string>> HashesAsync() => (await ReadAsync()).Keys.ToHashSet();

    public Task SaveAsync(string key) => ChangeAsync(keys => keys[Input.Hash(key)] = _protector.Protect(key));

    public Task RemoveAsync(string hash) => ChangeAsync(keys => keys.Remove(hash));

    /// <summary>The key, or null when it was never saved here.</summary>
    public async Task<string?> OpenAsync(string hash)
    {
        if (!(await ReadAsync()).TryGetValue(hash, out var sealedKey))
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(sealedKey);
        }
        catch (CryptographicException)
        {
            throw new ApiException(409, "key_locked", "The saved key cannot be opened: it was saved by another Windows account or on another computer.");
        }
    }

    private async Task<Dictionary<string, string>> ReadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await LoadAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ChangeAsync(Action<Dictionary<string, string>> change)
    {
        await _gate.WaitAsync();
        try
        {
            var keys = await LoadAsync();
            change(keys);
            await PrivateFiles.WriteAsync(_file, JsonSerializer.Serialize(keys, Json.Options));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> LoadAsync() => File.Exists(_file)
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(_file)) ?? [] : [];
}
