using System.Reflection;

namespace CleanCutPDF.Core.Infrastructure;

/// <summary>Online resources used by the app. Everything goes over HTTPS with certificate validation on.</summary>
public static class RemoteEndpoints
{
    /// <summary>Same license list the 1.x app uses (SHA-256 key hash → company, expiry).</summary>
    public static readonly Uri LicenseList = LicenseListOverride()
        ?? new("https://raw.githubusercontent.com/shhmethan/CleanCutPDF/refs/heads/master1/licenses.json");

    /// <summary>
    /// Release manifest for the 2.x app. Deliberately separate from the 1.x
    /// version.json, whose download_url points at the Python executable.
    /// </summary>
    public static readonly Uri UpdateManifest = ManifestOverride()
        ?? new("https://raw.githubusercontent.com/shhmethan/CleanCutPDF/refs/heads/master1/CleanCutPDF.Avalonia/version.json");

    /// <summary>
    /// The CleanCutPDF server for license requests and feedback, or null while there is none.
    /// Set by CleanCutServerUrl in Directory.Build.props; CLEANCUTPDF_SERVER overrides it for testing.
    /// </summary>
    public static readonly Uri? Server = Allowed(Environment.GetEnvironmentVariable("CLEANCUTPDF_SERVER"))
        ?? Allowed(typeof(RemoteEndpoints).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "CleanCutServerUrl")?.Value);

    /// <summary>
    /// CLEANCUTPDF_LICENSE_LIST lets a debug build use the server's local test list.
    /// Release builds ignore it, so an installed copy always checks the real list.
    /// </summary>
    private static Uri? LicenseListOverride() =>
#if DEBUG
        Allowed(Environment.GetEnvironmentVariable("CLEANCUTPDF_LICENSE_LIST"));
#else
        null;
#endif

    /// <summary>
    /// CLEANCUTPDF_UPDATE_MANIFEST points the update check at another manifest,
    /// for rehearsing a release before it is published. Only https, or http on
    /// this computer, is accepted.
    /// </summary>
    private static Uri? ManifestOverride() => Allowed(Environment.GetEnvironmentVariable("CLEANCUTPDF_UPDATE_MANIFEST"));

    /// <summary>https anywhere, or http on this computer only.</summary>
    internal static Uri? Allowed(string? address) =>
        Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var url)
        && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))
            ? url
            : null;

    public static readonly Uri ReleasesPage = new("https://github.com/shhmethan/CleanCutPDF/releases");

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
}
